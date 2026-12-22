using System.Runtime.InteropServices;

namespace SteamLuaManager.Services;

/// <summary>
/// --cloud760-worker 子进程入口：加载指定的 cloud_redirect.dll，调用其导出的
/// CloudRedirect_CliMain。stdout 输出的就是 CR 的 JSON，父进程按规则解析。
/// 界面进程本身不加载 hook DLL。
/// </summary>
internal static class Cloud760CliWorker
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CloudRedirectCliMain(int argc, IntPtr argv);

    public static int Run(string[] args)
    {
        if (args.Length < 4) return 2;
        var dllPath = args[1];
        var module = LoadLibraryW(dllPath);
        if (module == IntPtr.Zero) return 3;
        try
        {
            var proc = GetProcAddress(module, "CloudRedirect_CliMain");
            if (proc == IntPtr.Zero) return 4;
            var main = Marshal.GetDelegateForFunctionPointer<CloudRedirectCliMain>(proc);
            // CR 的 CLI 入口要求 argv[1] == "--cli"，后面才是命令和参数。
            var argvStrings = new List<string> { "SteamLuaManager", "--cli" };
            argvStrings.AddRange(args.Skip(2));

            var allocated = new List<IntPtr>();
            var argv = Marshal.AllocHGlobal(IntPtr.Size * (argvStrings.Count + 1));
            try
            {
                for (var i = 0; i < argvStrings.Count; i++)
                {
                    // CR 的 CLI 边界按 UTF-8 解码 argv；这里若用 ANSI，含中文的
                    // TEMP/Steam 路径会直接报 "must be absolute local paths"。
                    var str = Marshal.StringToCoTaskMemUTF8(argvStrings[i]);
                    allocated.Add(str);
                    Marshal.WriteIntPtr(argv, i * IntPtr.Size, str);
                }
                Marshal.WriteIntPtr(argv, argvStrings.Count * IntPtr.Size, IntPtr.Zero);
                return main(argvStrings.Count, argv);
            }
            finally
            {
                foreach (var p in allocated) Marshal.FreeCoTaskMem(p);
                Marshal.FreeHGlobal(argv);
            }
        }
        finally
        {
            FreeLibrary(module);
        }
    }
}