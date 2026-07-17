using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FolderPreview.Interop;

namespace FolderPreview.Services;

/// <summary>
/// 非同步縮圖載入器。
///
/// Throttle 設計（避免高速捲動卡頓 / 記憶體爆炸）：
///  1. 固定數量的背景 worker（同時解碼數受限，Win32 呼叫不會無限并發）。
///  2. 每筆請求帶 CancellationToken——縮圖格被回收（捲出畫面）時立即取消，
///     worker 取到已取消的請求直接跳過，不做白工。
///  3. 佇列採 LIFO：最新請求（= 目前畫面上的）優先處理，捲動後舊請求自然沉底。
///  4. 完成的縮圖進入 <see cref="ThumbnailCache"/>（LRU、記憶體上限）。
/// </summary>
internal sealed class ThumbnailLoader
{
    public static ThumbnailLoader Instance { get; } = new();

    public sealed class Request
    {
        public required string Key;
        public required string Path;
        public required int SizePx;
        public required CancellationToken Token;
        public required Dispatcher Dispatcher;
        public required Action<string, BitmapSource?> Callback;
    }

    private readonly object _lock = new();
    private readonly List<string> _stack = new();                 // LIFO 佇列（存 key）
    private readonly Dictionary<string, Request> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly HashSet<string> _failed = new();             // 失敗過的不重試，避免壞檔案造成迴圈

    private ThumbnailLoader()
    {
        int workers = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        for (int i = 0; i < workers; i++)
        {
            var t = new Thread(WorkerLoop) { IsBackground = true, Name = $"ThumbWorker{i}" };
            t.Start();
        }
    }

    public bool HasFailed(string key)
    {
        lock (_lock) return _failed.Contains(key);
    }

    public void Enqueue(Request request)
    {
        lock (_lock)
        {
            if (_failed.Contains(request.Key))
                return;
            // 同一 key 重複請求：更新為最新的（舊的 token 已被取消）
            _pending[request.Key] = request;
            _stack.Add(request.Key);
        }
        _signal.Release();
    }

    private void WorkerLoop()
    {
        while (true)
        {
            _signal.Wait();

            Request? req = null;
            lock (_lock)
            {
                // LIFO：從尾端取最新請求
                while (_stack.Count > 0)
                {
                    string key = _stack[^1];
                    _stack.RemoveAt(_stack.Count - 1);
                    if (_pending.Remove(key, out var r))
                    {
                        if (r.Token.IsCancellationRequested)
                            continue; // 已捲出畫面，丟棄
                        req = r;
                        break;
                    }
                    // key 已被其他 worker 處理，繼續找
                }
            }
            if (req is null)
                continue;

            BitmapSource? bmp = null;
            try
            {
                bmp = ShellThumbnail.GetThumbnail(req.Path, req.SizePx);
            }
            catch
            {
                // 保持 null，走失敗路徑
            }

            if (bmp is not null)
            {
                ThumbnailCache.Instance.Add(req.Key, bmp);
            }
            else
            {
                lock (_lock) _failed.Add(req.Key);
            }

            if (!req.Token.IsCancellationRequested)
            {
                var r = req;
                var result = bmp;
                r.Dispatcher.BeginInvoke(DispatcherPriority.Background,
                    () => r.Callback(r.Key, result));
            }
        }
    }
}
