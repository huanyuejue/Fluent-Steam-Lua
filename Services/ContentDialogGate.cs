using System.Threading;
using System.Threading.Tasks;
using iNKORE.UI.WPF.Modern.Controls;

namespace SteamLuaManager.Services;

/// <summary>
/// 全局串行化 ContentDialog 的打开。
/// iNKORE 的 ContentDialog 同一时刻只允许一个处于打开状态，并发/重入调用
/// （双击按钮、启动自检与手动检查撞车等）会抛 InvalidOperationException，
/// 未捕获时直接崩进程。这里用异步信号量排队：等待过程不阻塞 UI 线程，
/// 前一个对话框关闭后，排队的对话框依次弹出。
/// </summary>
public static class ContentDialogGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        await Gate.WaitAsync().ConfigureAwait(true);
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            Gate.Release();
        }
    }
}
