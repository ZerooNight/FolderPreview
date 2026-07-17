using System.Windows.Media.Imaging;

namespace FolderPreview.Services;

/// <summary>
/// 縮圖 LRU 快取。以「估計記憶體用量」為上限自動淘汰最久未使用的縮圖，
/// 這是避免 10 萬張圖塞爆記憶體的第一道 Throttle：不管資料夾多大，
/// 快取佔用永遠不超過 MaxBytes。
/// </summary>
internal sealed class ThumbnailCache
{
    public static ThumbnailCache Instance { get; } = new();

    private sealed class Entry
    {
        public required string Key;
        public required BitmapSource Bitmap;
        public required long Bytes;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new();
    private readonly LinkedList<Entry> _lru = new(); // 頭 = 最新，尾 = 最舊
    private long _totalBytes;

    /// <summary>快取上限（預設 256 MB，約可容納數千張 128px 縮圖）。</summary>
    public long MaxBytes { get; set; } = 256L * 1024 * 1024;

    public long TotalBytes { get { lock (_lock) return _totalBytes; } }
    public int Count { get { lock (_lock) return _map.Count; } }

    public bool TryGet(string key, out BitmapSource bitmap)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }
        bitmap = null!;
        return false;
    }

    public void Add(string key, BitmapSource bitmap)
    {
        long bytes = (long)bitmap.PixelWidth * bitmap.PixelHeight * 4;
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _totalBytes -= existing.Value.Bytes;
                _lru.Remove(existing);
                _map.Remove(key);
            }

            var node = _lru.AddFirst(new Entry { Key = key, Bitmap = bitmap, Bytes = bytes });
            _map[key] = node;
            _totalBytes += bytes;

            while (_totalBytes > MaxBytes && _lru.Last is { } oldest)
            {
                _totalBytes -= oldest.Value.Bytes;
                _map.Remove(oldest.Value.Key);
                _lru.RemoveLast();
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _map.Clear();
            _lru.Clear();
            _totalBytes = 0;
        }
    }
}
