using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;

namespace SteamLuaManager.Services;

// 注册表编辑器打开指定位置要绕一下：命令行传路径会被当成 .reg 导入，新版地址栏只能手动粘贴。
// regedit 自己会把上次停留的位置写在 Regedit\LastKey 里，启动时读它跳到那个键，所以先改这个值再启动。
public static class RegistryEditorLocator
{
    private const string RegeditSettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit";

    public static bool TryOpen(string keyPath, out string? error)
    {
        error = null;
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RegeditSettingsPath))
            {
                if (key == null)
                {
                    error = L.Get("Auth_OpenRegistryFailed");
                    return false;
                }

                key.SetValue("LastKey", LastKeyPrefix(key) + "\\" + keyPath, RegistryValueKind.String);
            }

            // 已经开着的 regedit 只会被聚焦到旧窗口，不会读新的 LastKey；先关掉再启动
            foreach (var process in Process.GetProcessesByName("regedit"))
            {
                using (process)
                {
                    try { process.Kill(); } catch { }
                    try { process.WaitForExit(2000); } catch { }
                }
            }

            Process.Start(new ProcessStartInfo("regedit.exe") { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    // LastKey 带本地化的根名（中文系统是 计算机\，英文是 Computer\），直接沿用当前值的前缀
    private static string LastKeyPrefix(RegistryKey key)
    {
        var existing = key.GetValue("LastKey") as string;
        if (!string.IsNullOrEmpty(existing))
        {
            var i = existing.IndexOf('\\');
            if (i > 0)
            {
                var prefix = existing[..i];
                // 万一存进来的 LastKey 没带本地化根名（直接是 HKEY_ 开头），不能把它当前缀
                if (!prefix.StartsWith("HKEY_", StringComparison.OrdinalIgnoreCase)) return prefix;
            }
        }
        return CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "计算机" : "Computer";
    }
}
