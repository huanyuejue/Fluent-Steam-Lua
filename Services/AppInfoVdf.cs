using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SteamLuaManager.Services;

/// <summary>
/// 解析 Steam 的 appinfo 缓存（V40/V41 单文件与 V42 分片目录）。
/// V40：key 为内联 null 结尾字符串；V41/V42：key 为 u32 索引，映射到字符串表。
/// V42 起 Steam 把单个 appinfo.vdf 拆成 appcache\appinfo\appinfo_XX.vdf 的多个分片。
/// </summary>
public static class AppInfoVdf
{
    private const uint MagicV40 = 0x07564428;
    private const uint MagicV41 = 0x07564429;
    private const uint MagicV42 = 0x0756442A;
    private const int ShardHeaderSize = 44;
    private const int EntryMetadataSize = 60;
    private const int MaxDepth = 64;

    public sealed record AppEntry(uint AppId, string? Type, string? Name)
    {
        public string? ChineseName { get; init; }
    }

    // 跨服务共享缓存：同一文件同 mtime 直接复用，调用方拿到的是浅拷贝，各自过滤互不影响
    private static readonly object _cacheLock = new();
    private static string? _cachedPath;
    private static DateTime _cachedMtime;
    private static long _cachedLength;
    private static List<AppEntry>? _cachedEntries;

    /// <summary>
    /// 给出当前 appinfo 缓存的位置：新版 Steam 拆成了分片目录，旧版是单个文件，
    /// 两者都可能存在。找不到返回 null。
    /// </summary>
    public static string? ResolvePath(string steamPath)
    {
        var shardDir = Path.Combine(steamPath, "appcache", "appinfo");
        if (Directory.Exists(shardDir)) return shardDir;
        var legacyFile = Path.Combine(steamPath, "appcache", "appinfo.vdf");
        return File.Exists(legacyFile) ? legacyFile : null;
    }

    public static List<AppEntry> Parse(string path, string? language = null)
    {
        language ??= LocalizationService.Instance.CurrentLanguage;
        DateTime mtime;
        long length;
        try
        {
            if (Directory.Exists(path))
            {
                // 分片各自独立写入，目录时间戳不随文件内容变化，按文件汇总一个签名
                mtime = DateTime.MinValue;
                length = 0;
                foreach (var file in Directory.EnumerateFiles(path, "appinfo_*.vdf"))
                {
                    var fi = new FileInfo(file);
                    length += fi.Length;
                    if (fi.LastWriteTime > mtime) mtime = fi.LastWriteTime;
                }
            }
            else
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return new List<AppEntry>();
                mtime = fi.LastWriteTime;
                length = fi.Length;
            }
        }
        catch
        {
            return new List<AppEntry>();
        }
        lock (_cacheLock)
        {
            if (_cachedEntries != null && _cachedPath == path && _cachedMtime == mtime && _cachedLength == length)
                return SelectNames(_cachedEntries, language);
        }

        var result = ParseUncached(path);
        lock (_cacheLock)
        {
            _cachedPath = path;
            _cachedMtime = mtime;
            _cachedLength = length;
            _cachedEntries = result;
        }
        return SelectNames(result, language);
    }

    private static List<AppEntry> SelectNames(List<AppEntry> entries, string language) =>
        entries.Select(e => LocalizationService.IsChinese(language) && !string.IsNullOrWhiteSpace(e.ChineseName)
            ? e with { Name = e.ChineseName } : e).ToList();

    private static List<AppEntry> ParseUncached(string path)
    {
        if (Directory.Exists(path))
        {
            var shardResult = new List<AppEntry>();
            foreach (var file in Directory.EnumerateFiles(path, "appinfo_*.vdf"))
            {
                try { ParseShard(file, shardResult); }
                catch { /* 单个分片损坏不影响其它分片 */ }
            }
            return shardResult;
        }

        var result = new List<AppEntry>();
        if (!File.Exists(path)) return result;

        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        if (fs.Length < 16) return result;

        var magic = ReadU32(fs);
        ReadU32(fs);
        if (magic != MagicV40 && magic != MagicV41) return result;

        List<string>? strings = null;
        if (magic == MagicV41)
        {
            var tableOffset = ReadI64(fs);
            strings = ReadStringTable(fs, tableOffset);
        }

        fs.Position = 16;
        while (fs.Position + 8 <= fs.Length)
        {
            var appId = ReadU32(fs);
            if (appId == 0) break;

            var size = ReadU32(fs);
            if (size < EntryMetadataSize || fs.Position + size > fs.Length) break;

            var entryEnd = fs.Position + size;
            fs.Position += EntryMetadataSize;

            var payloadLen = entryEnd - fs.Position;
            if (payloadLen <= 0)
            {
                fs.Position = entryEnd;
                continue;
            }

            var payload = ReadBytes(fs, payloadLen);
            var (type, name, chineseName) = ParsePayload(payload, strings);

            result.Add(new AppEntry(appId, type, name) { ChineseName = chineseName });
            fs.Position = entryEnd;
        }

        return result;
    }

    // V42 分片：头 44 字节后依次是索引、字符串表和 payload 区。
    // 索引每条 16 字节头 + summary；payload 前 20 字节是哈希，之后才是和 V41 同款的 KV 数据。
    private static void ParseShard(string path, List<AppEntry> result)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length < ShardHeaderSize) return;

        var magic = ReadU32(fs);
        ReadU32(fs);                                // universe
        if (magic != MagicV42) return;

        ReadU32(fs);                                // 分片序号
        ReadU32(fs);                                // 分片总数
        var appCount = ReadU32(fs);
        var indexSize = ReadU32(fs);
        var stringCount = ReadU32(fs);
        var stringTableSize = ReadU32(fs);
        ReadU32(fs);                                // payload 区大小
        ReadU32(fs);                                // 索引与字符串表的校验和
        ReadU32(fs);                                // 头部校验和

        var indexOffset = fs.Position;
        var stringTableOffset = indexOffset + indexSize;
        var dataStart = stringTableOffset + stringTableSize;
        if (indexSize == 0 || appCount == 0 || (long)appCount * 16 > indexSize ||
            stringTableOffset > fs.Length || dataStart > fs.Length) return;

        fs.Position = stringTableOffset;
        var strings = ReadStringTable(fs, stringCount);

        fs.Position = indexOffset;
        for (var i = 0; i < appCount; i++)
        {
            var appId = ReadU32(fs);
            var dataOffset = ReadU32(fs);
            var dataSize = ReadU32(fs);
            var summarySize = ReadU32(fs);
            var nextEntry = fs.Position + summarySize;

            var payloadStart = dataStart + dataOffset + 20;   // 跳过二进制数据哈希
            var payloadLength = (long)dataSize - 20;
            if (payloadLength > 0 && payloadStart + payloadLength <= fs.Length)
            {
                fs.Position = payloadStart;
                var payload = ReadBytes(fs, payloadLength);
                var (type, name, chineseName) = ParsePayload(payload, strings);
                result.Add(new AppEntry(appId, type, name) { ChineseName = chineseName });
            }

            fs.Position = nextEntry;
        }
    }

    private static (string? Type, string? Name, string? ChineseName) ParsePayload(byte[] payload, List<string>? strings)
    {
        using var ms = new MemoryStream(payload);
        if (ms.Length < 1) return (null, null, null);

        var rootType = ms.ReadByte();
        var rootName = ReadKey(ms, strings);
        if (rootType == -1 || rootName == null) return (null, null, null);

        var root = new Node { Name = rootName, Children = ReadChildren(ms, strings, 0) };
        if (root.Children == null) return (null, null, null);

        string? type = null;
        string? name = null;
        string? zhName = null;
        string? enName = null;

        foreach (var child in root.Children)
        {
            if (child.Children == null) continue;

            if (string.Equals(child.Name, "common", StringComparison.OrdinalIgnoreCase))
            {
                type = FindValue(child.Children, "type");
                name = FindValue(child.Children, "name");

                // V42 把多语言名字挪进了 common.name_localized，语言名直接作 key
                var localized = FindChild(child.Children, "name_localized");
                if (localized?.Children != null)
                {
                    enName = FindValue(localized.Children, "english");
                    zhName = FindValue(localized.Children, "schinese")
                        ?? FindValue(localized.Children, "tchinese");
                }
            }
            else if (string.Equals(child.Name, "localization", StringComparison.OrdinalIgnoreCase))
            {
                var english = FindChild(child.Children, "english");
                if (english?.Children != null) enName = FindValue(english.Children, "name");
                var zh = FindChild(child.Children, "schinese") ?? FindChild(child.Children, "tchinese");
                if (zh?.Children != null)
                {
                    zhName = FindValue(zh.Children, "name");
                }
            }
        }

        return (type, string.IsNullOrWhiteSpace(enName) ? name : enName, zhName);
    }

    private static Node? FindChild(List<Node> children, string key)
    {
        foreach (var child in children)
        {
            if (string.Equals(child.Name, key, StringComparison.OrdinalIgnoreCase))
            {
                return child;
            }
        }
        return null;
    }

    private static string? FindValue(List<Node> children, string key)
    {
        foreach (var child in children)
        {
            if (string.Equals(child.Name, key, StringComparison.OrdinalIgnoreCase) &&
                child.Value is string value)
            {
                return value;
            }
        }
        return null;
    }

    private static List<Node>? ReadChildren(Stream s, List<string>? strings, int depth)
    {
        if (depth > MaxDepth) return null;

        var children = new List<Node>();
        while (true)
        {
            var type = s.ReadByte();
            if (type < 0) return null;
            if (type == 8) break;

            var name = ReadKey(s, strings);
            if (name == null) return null;
            var node = new Node { Name = name };
            switch (type)
            {
                case 0:
                    node.Children = ReadChildren(s, strings, depth + 1);
                    if (node.Children == null) return null;
                    break;
                case 1:
                    node.Value = ReadNullString(s);
                    if (node.Value == null) return null;
                    break;
                case 2:
                    node.Value = ReadU32(s);
                    break;
                case 3:
                    node.Value = ReadF32(s);
                    break;
                case 4:
                case 6:
                    node.Value = ReadU32(s);
                    break;
                case 7:
                    node.Value = ReadU64(s);
                    break;
                default:
                    return null;
            }
            children.Add(node);
        }
        return children;
    }

    private static string? ReadKey(Stream s, List<string>? strings)
    {
        if (strings != null)
        {
            var index = ReadU32(s);
            return index < (uint)strings.Count ? strings[(int)index] : null;
        }
        return ReadNullString(s);
    }

    // V42 的字符串个数写在分片头里，没有 V41 那种前置计数
    private static List<string> ReadStringTable(Stream s, uint count)
    {
        var result = new List<string>((int)Math.Min(count, 1_000_000));
        for (var i = 0u; i < count && s.Position < s.Length; i++)
        {
            var value = ReadNullString(s);
            if (value == null) break;
            result.Add(value);
        }
        return result;
    }

    private static List<string> ReadStringTable(Stream s, long offset)
    {
        var result = new List<string>();
        if (offset <= 0 || offset >= s.Length) return result;

        s.Position = offset;
        var count = ReadU32(s);
        for (int i = 0; i < count && s.Position < s.Length; i++)
        {
            var value = ReadNullString(s);
            if (value == null) break;
            result.Add(value);
        }
        return result;
    }

    private static string? ReadNullString(Stream s)
    {
        var buffer = new MemoryStream();
        int b;
        while ((b = s.ReadByte()) > 0)
        {
            buffer.WriteByte((byte)b);
        }
        return b < 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static uint ReadU32(Stream s)
    {
        var data = new byte[4];
        s.Read(data, 0, 4);
        return BitConverter.ToUInt32(data, 0);
    }

    private static long ReadI64(Stream s)
    {
        var data = new byte[8];
        s.Read(data, 0, 8);
        return BitConverter.ToInt64(data, 0);
    }

    private static ulong ReadU64(Stream s)
    {
        var data = new byte[8];
        s.Read(data, 0, 8);
        return BitConverter.ToUInt64(data, 0);
    }

    private static float ReadF32(Stream s)
    {
        var data = new byte[4];
        s.Read(data, 0, 4);
        return BitConverter.ToSingle(data, 0);
    }

    private static byte[] ReadBytes(Stream s, long count)
    {
        var data = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = s.Read(data, read, (int)(count - read));
            if (n <= 0) break;
            read += n;
        }
        if (read < count) Array.Resize(ref data, read);
        return data;
    }

    private sealed class Node
    {
        public string Name = "";
        public List<Node>? Children;
        public object? Value;
    }
}
