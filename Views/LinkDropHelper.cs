using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;

namespace SteamLuaManager.Views;

// 拖入的 Steam 链接提取：兼容浏览器 URL 拖拽（UniformResourceLocatorW / text/x-moz-url）、
// 纯文本、HTML 片段与 .url/.txt 文件拖拽；只提取含 /app/<id> 的链接或纯 AppID 行，去重保序。
// 仅服务于“链接入库”新功能，不参与其他界面的拖拽行为。
internal static class LinkDropHelper
{
    // 尾部用负向断言挡住下一个 http：浏览器把多个链接挤在一行时，
    // 允许跨过去会把整串吞成一个匹配，只认得出第一个 AppID
    private static readonly Regex AppUrlRegex = new(
        @"https?://(?:(?!https?://)[^\s""'<>])+?/app/\d+(?:(?!https?://)[^\s""'<>])*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool HasLinkData(IDataObject data)
    {
        try
        {
            foreach (var format in data.GetFormats())
            {
                if (format is "UniformResourceLocatorW" or "UniformResourceLocator"
                    or "text/x-moz-url" or "text/html" or "HTML Format"
                    || format == DataFormats.UnicodeText || format == DataFormats.Text
                    || format == DataFormats.StringFormat || format == DataFormats.FileDrop)
                    return true;
            }
        }
        catch { }
        return false;
    }

    public static void SetCopyIfLinkData(DragEventArgs e)
    {
        if (HasLinkData(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    /// <summary>提取可解析出 AppID 的链接行（保留原始链接文本，去重保序）。</summary>
    public static List<string> ExtractLinkLines(IDataObject data)
    {
        var texts = new List<string>();
        void AddText(string? s)
        {
            if (!string.IsNullOrWhiteSpace(s)) texts.Add(s!);
        }
        string? ReadString(string format)
        {
            try
            {
                if (!data.GetDataPresent(format)) return null;
                return data.GetData(format) switch
                {
                    string s => s,
                    MemoryStream ms => ReadStream(ms, format),
                    _ => null
                };
            }
            catch { return null; }
        }
        static string ReadStream(MemoryStream ms, string format)
        {
            var bytes = ms.ToArray();
            // URL 宽字符格式与 moz-url 都是 UTF-16；窄字符 URL 按 UTF-8 读
            var enc = format is "UniformResourceLocatorW" or "text/x-moz-url"
                ? Encoding.Unicode
                : Encoding.UTF8;
            return enc.GetString(bytes).TrimEnd('\0');
        }

        AddText(ReadString("UniformResourceLocatorW"));
        AddText(ReadString("UniformResourceLocator"));
        AddText(ReadString("text/x-moz-url"));
        AddText(ReadString(DataFormats.UnicodeText));
        AddText(ReadString(DataFormats.Text));
        AddText(ReadString("text/html"));
        AddText(ReadString(DataFormats.Html));

        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files)
            {
                foreach (var file in files)
                {
                    try
                    {
                        var ext = Path.GetExtension(file).ToLowerInvariant();
                        if (ext is ".url" or ".txt" && new FileInfo(file).Length < 1024 * 1024)
                            AddText(File.ReadAllText(file));
                    }
                    catch { }
                }
            }
        }
        catch { }

        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in texts)
        {
            foreach (Match m in AppUrlRegex.Matches(text))
            {
                if (seen.Add(m.Value)) lines.Add(m.Value);
            }
            // 纯 AppID 行（拖一段多行数字文本）
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim().TrimEnd('\0');
                if (line.Length > 0 && line.All(char.IsDigit) && seen.Add(line))
                    lines.Add(line);
            }
        }
        return lines;
    }
}
