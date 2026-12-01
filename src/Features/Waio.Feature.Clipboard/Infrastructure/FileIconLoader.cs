using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Waio.Feature.Clipboard.Infrastructure;

internal sealed record IconPixels(int Width, int Height, byte[] Bgra);

internal sealed record FileIconResult(string CacheKey, bool IsDirectory, IconPixels? Pixels);

/// <summary>
/// 专用 STA 后台线程上的文件图标加载器:Shell 的图标接口要求 STA,放在 UI 线程会卡界面。
/// </summary>
internal sealed class FileIconLoader : IDisposable
{
    private readonly BlockingCollection<Action> _queue = [];
    private readonly Thread _thread;

    public FileIconLoader()
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "waio-clip-icons",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public Task<FileIconResult> LoadAsync(string path, int size)
    {
        var tcs = new TaskCompletionSource<FileIconResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add(() =>
            {
                try
                {
                    tcs.TrySetResult(FileIcons.Load(path, size));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            tcs.TrySetCanceled();
        }

        return tcs.Task;
    }

    public void Dispose() => _queue.CompleteAdding();

    private void Run()
    {
        _ = CoInitializeEx(0, 2 /* COINIT_APARTMENTTHREADED */);
        try
        {
            foreach (var work in _queue.GetConsumingEnumerable())
            {
                work();
            }
        }
        finally
        {
            CoUninitialize();
            _queue.Dispose();
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
}
