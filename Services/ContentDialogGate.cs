using System.Threading;
using System.Threading.Tasks;
using iNKORE.UI.WPF.Modern.Controls;

namespace SteamLuaManager.Services;

// 所有 ContentDialog 都从这里排队打开：iNKORE 的 ContentDialog 同一时刻只允许一个处于打开状态，
// 并发调用（双击按钮、启动自检与手动检查撞车等）会抛 InvalidOperationException，没接住就崩进程。
// 用异步信号量排队，前一个关掉才弹下一个，等待期间不占 UI 线程
public static class ContentDialogGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        await Gate.WaitAsync();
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
