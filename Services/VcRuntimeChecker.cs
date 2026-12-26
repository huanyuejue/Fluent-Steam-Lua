using Microsoft.Win32;

namespace SteamLuaManager.Services;

// 云存档重定向的 cloud_redirect.dll 动态链接 VC++ 运行库（vcruntime140 / msvcp140 等），
// 读注册表里已安装的 Microsoft Visual C++ 2015-2022 x64 运行库版本，与内置 DLL 的最低要求比对
public static class VcRuntimeChecker
{
    // 内置 cloud_redirect.dll 由 MSVC 14.52 工具集链接（PE 链接器版本 14.52），
    // 运行库低于该版本时可能缺少 DLL 导入的导出符号
    public static readonly Version MinimumVersion = new(14, 52);

    // 微软官方 Microsoft Visual C++ 2015-2022 Redistributable (x64) 下载短链
    public const string DownloadUrl = "https://aka.ms/vs/17/release/vc_redist.x64.exe";

    private const string RuntimeKey = @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\X64";

    public sealed record VcRuntimeInfo(bool Installed, string Version);

    private static VcRuntimeInfo? _cached;

    // 进程内只读一次注册表：运行期间重复进页面沿用上次结果，不再读注册表
    public static VcRuntimeInfo CheckOnce() => _cached ??= Check();

    public static VcRuntimeInfo Check()
    {
        try
        {
            // 程序是 64 位进程，用 64 位视图读，避免 WOW6432Node 重定向
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(RuntimeKey);
            if (key == null) return new VcRuntimeInfo(false, "");
            if (key.GetValue("Installed") is not int installed || installed != 1)
                return new VcRuntimeInfo(false, "");
            var version = key.GetValue("Version") as string ?? "";
            return new VcRuntimeInfo(MeetsMinimum(version), version);
        }
        catch
        {
            return new VcRuntimeInfo(false, "");
        }
    }

    // 注册表 Version 形如 v14.52.37025.00，去掉前缀后按版本比较
    public static bool MeetsMinimum(string? versionText)
    {
        var text = (versionText ?? "").Trim().TrimStart('v', 'V');
        return Version.TryParse(text, out var version) && version >= MinimumVersion;
    }
}
