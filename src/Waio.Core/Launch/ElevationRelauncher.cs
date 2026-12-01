using System.ComponentModel;
using System.Diagnostics;

namespace Waio.Core.Launch;

/// <summary>
/// 重新启动自己(ADR-0004 §4):用户以普通权限启动时请求 UAC 提权后重启;以及用户手动"重启 WAIO"。
/// 新实例带 <c>--relaunched</c>,会等本实例退出、释放单实例守卫后再接手。
/// </summary>
public static class ElevationRelauncher
{
    private const int ErrorCancelled = 1223; // 用户在 UAC 弹窗里点了"否"

    /// <returns>true = 已发起提权实例;false = 用户拒绝了 UAC。其他失败抛异常。</returns>
    public static bool TryRelaunchElevated(string exePath, string? arguments = null)
    {
        try
        {
            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true, Verb = "runas", Arguments = arguments ?? "" })?.Dispose();
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return false;
        }
    }

    /// <summary>
    /// 以<b>当前同样的权限</b>启动一个新实例(不走 ShellExecute,直接继承本进程的令牌,不弹 UAC)。
    /// 调用方随后应正常退出。启动失败抛异常。
    /// </summary>
    public static void Relaunch(string exePath, string arguments)
    {
        Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = false, Arguments = arguments })?.Dispose();
    }
}
