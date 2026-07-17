using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using FolderPreview.Models;
using FolderPreview.Services;

namespace FolderPreview.Controls;

/// <summary>
/// 虛擬化縮圖網格。
///
/// 效能設計：
///  - 完全虛擬化：不管清單有 10 萬或 100 萬個項目，實際存在的 UI 元素
///    只有「可視區 + 上下各一列緩衝」的縮圖格（通常 &lt; 100 個），
///    捲出畫面的格子立刻回收進物件池重複使用，不重建視覺樹。
///  - 固定格子尺寸，捲動位置 → 項目索引為 O(1) 數學運算，無需逐項測量。
///  - 縮圖非同步載入：格子先顯示佔位底色，縮圖由背景 worker 取得後回填。
///  - 捲動 Throttle：高速捲動期間以 debounce 延後發出縮圖請求，
///    停下來才載入目前畫面；已捲走的請求即時取消。已快取的縮圖
///    在捲動中同步顯示（不用等）。
///
/// 互動：
///  - 單擊選取、Ctrl 加減選、Shift 範圍選取、Ctrl+A 全選、Esc 取消選取。
///  - 空白處拖曳出現矩形選取框（與檔案總管相同的即時框選），
///    拖到邊緣會自動捲動。
///  - 雙擊觸發 <see cref="ItemActivated"/>。
/// </summary>
public sealed class ThumbnailGridControl : Grid
{
    private const double PadX = 8;
    private const double PadY = 8;
    private const int BufferRows = 1;
    private const double LabelHeight = 30;

    private static readonly Brush SelectedBg = Freeze(new SolidColorBrush(Color.FromRgb(0xCC, 0xE8, 0xFF)));
    private static readonly Brush SelectedBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x99, 0xD1, 0xFF)));
    private static readonly Brush HoverBg = Freeze(new SolidColorBrush(Color.FromRgb(0xE5, 0xF3, 0xFF)));
    private static readonly Brush PlaceholderBg = Freeze(new SolidColorBrush(Color.FromRgb(0xF0, 0xF2, 0xF5)));
    private static readonly Brush BandFill = Freeze(new SolidColorBrush(Color.FromArgb(0x40, 0x33, 0x99, 0xFF)));
    private static readonly Brush BandStroke = Freeze(new SolidColorBrush(Color.FromRgb(0x33, 0x99, 0xFF)));

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    private sealed class Tile
    {
        public required Border Root;
        public required Border Placeholder;
        public required Image Img;
        public required TextBlock Label;
        public int Index = -1;
        public FileEntry? Item;
        public string? Key;
        public CancellationTokenSource? Cts;
        public bool NeedsLoad;
        public bool Hover;
    }

    private readonly Canvas _host = new() { ClipToBounds = true, Background = Brushes.Transparent };
    private readonly Canvas _overlay = new() { ClipToBounds = true, IsHitTestVisible = false };
    private readonly ScrollBar _vbar = new() { Orientation = Orientation.Vertical };
    private readonly Rectangle _band = new()
    {
        Fill = BandFill,
        Stroke = BandStroke,
        StrokeThickness = 1,
        Visibility = Visibility.Collapsed,
        SnapsToDevicePixels = true,
    };

    private IReadOnlyList<FileEntry> _items = Array.Empty<FileEntry>();
    private readonly Dictionary<int, Tile> _realized = new();
    private readonly Stack<Tile> _pool = new();
    private readonly List<int> _recycleScratch = new();

    private readonly HashSet<int> _selection = new();
    private int _anchor = -1;

    private double _offset;
    private int _cols = 1;
    private int _rows;
    private double _extent;
    private bool _syncingScrollBar;

    // 矩形選取
    private bool _dragging;
    private Point _dragOriginContent;
    private HashSet<int> _dragBase = new();
    private bool _dragCtrl;
    private readonly DispatcherTimer _autoScrollTimer;

    // 縮圖載入 debounce
    private readonly DispatcherTimer _loadTimer;
    private DateTime _lastFlush = DateTime.MinValue;

    private double _thumbnailSize = 112;

    public ThumbnailGridControl()
    {
        Focusable = true;
        FocusVisualStyle = null;
        Background = Brushes.White;

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        SetColumn(_host, 0);
        SetColumn(_overlay, 0);
        SetColumn(_vbar, 1);
        Children.Add(_host);
        Children.Add(_overlay);
        Children.Add(_vbar);
        _overlay.Children.Add(_band);

        _host.SizeChanged += (_, _) => UpdateRealization();
        _vbar.ValueChanged += (_, e) =>
        {
            if (!_syncingScrollBar)
                SetOffset(e.NewValue);
        };

        _loadTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
        _loadTimer.Tick += (_, _) => { _loadTimer.Stop(); FlushLoads(); };

        _autoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        _autoScrollTimer.Tick += (_, _) => AutoScrollTick();

        _host.MouseLeftButtonDown += OnHostMouseDown;
        _host.MouseMove += OnHostMouseMove;
        _host.MouseLeftButtonUp += OnHostMouseUp;
    }

    #region 公開 API

    /// <summary>縮圖尺寸（DIP）。變更後既有快取以新尺寸鍵重新載入。</summary>
    public double ThumbnailSize
    {
        get => _thumbnailSize;
        set
        {
            value = Math.Clamp(value, 48, 512);
            if (Math.Abs(value - _thumbnailSize) < 0.5) return;
            _thumbnailSize = value;
            RecycleAll();
            UpdateRealization();
        }
    }

    public int ItemCount => _items.Count;
    public int SelectionCount => _selection.Count;

    public IReadOnlyList<FileEntry> SelectedItems
    {
        get
        {
            var list = new List<FileEntry>(_selection.Count);
            foreach (int i in _selection)
                if (i < _items.Count) list.Add(_items[i]);
            return list;
        }
    }

    public event EventHandler? SelectionChanged;
    public event EventHandler<FileEntry>? ItemActivated;

    /// <summary>設定顯示項目（已排序的清單）。捲動位置歸零、選取清空。</summary>
    public void SetItems(IReadOnlyList<FileEntry> items)
    {
        _items = items;
        _offset = 0;
        _anchor = -1;
        _selection.Clear();
        RecycleAll();
        UpdateRealization();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SelectAll()
    {
        _selection.Clear();
        for (int i = 0; i < _items.Count; i++) _selection.Add(i);
        RefreshSelectionVisuals();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSelection()
    {
        if (_selection.Count == 0) return;
        _selection.Clear();
        RefreshSelectionVisuals();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    #endregion

    #region 版面/虛擬化

    private double CellWidth => _thumbnailSize + 28;
    private double CellHeight => _thumbnailSize + 24 + LabelHeight;

    private void SetOffset(double value)
    {
        double max = Math.Max(0, _extent - _host.ActualHeight);
        value = Math.Clamp(value, 0, max);
        if (Math.Abs(value - _offset) < 0.01) return;
        _offset = value;
        UpdateRealization();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        SetOffset(_offset - e.Delta);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.A && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            ClearSelection();
            e.Handled = true;
        }
    }

    private void UpdateRealization()
    {
        double vw = _host.ActualWidth, vh = _host.ActualHeight;
        if (vw <= 0 || vh <= 0) return;

        int count = _items.Count;
        _cols = Math.Max(1, (int)((vw - PadX * 2) / CellWidth));
        _rows = (count + _cols - 1) / _cols;
        _extent = PadY * 2 + _rows * CellHeight;

        double maxOffset = Math.Max(0, _extent - vh);
        _offset = Math.Clamp(_offset, 0, maxOffset);
        SyncScrollBar(vh, maxOffset);

        int start = 0, endExcl = 0;
        if (count > 0)
        {
            int firstRow = Math.Max(0, (int)((_offset - PadY) / CellHeight) - BufferRows);
            int lastRow = Math.Min(_rows - 1, (int)((_offset - PadY + vh) / CellHeight) + BufferRows);
            start = firstRow * _cols;
            endExcl = Math.Min(count, (lastRow + 1) * _cols);
        }

        _recycleScratch.Clear();
        foreach (var kv in _realized)
            if (kv.Key < start || kv.Key >= endExcl)
                _recycleScratch.Add(kv.Key);
        foreach (int idx in _recycleScratch)
            RecycleTile(idx);

        bool anyNeedsLoad = false;
        for (int i = start; i < endExcl; i++)
        {
            if (!_realized.TryGetValue(i, out var tile))
            {
                tile = RentTile();
                _realized[i] = tile;
                AssignTile(tile, i);
            }
            if (tile.NeedsLoad) anyNeedsLoad = true;
            PositionTile(tile, i);
        }

        if (anyNeedsLoad)
            ScheduleLoadFlush();

        if (_dragging)
            UpdateBandFromMouse(Mouse.GetPosition(_host));
    }

    private void SyncScrollBar(double viewport, double maxOffset)
    {
        _syncingScrollBar = true;
        try
        {
            _vbar.Minimum = 0;
            _vbar.Maximum = maxOffset;
            _vbar.ViewportSize = viewport;
            _vbar.SmallChange = 48;
            _vbar.LargeChange = viewport;
            _vbar.Value = _offset;
            _vbar.Visibility = maxOffset > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _syncingScrollBar = false;
        }
    }

    private Tile RentTile()
    {
        if (_pool.Count > 0)
        {
            var t = _pool.Pop();
            t.Root.Visibility = Visibility.Visible;
            return t;
        }
        return CreateTile();
    }

    private Tile CreateTile()
    {
        var img = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var placeholder = new Border
        {
            Background = PlaceholderBg,
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(12),
        };

        var imgHost = new Grid();
        imgHost.Children.Add(placeholder);
        imgHost.Children.Add(img);

        var label = new TextBlock
        {
            FontSize = 11,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = LabelHeight,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 0, 0),
        };
        TextOptions.SetTextFormattingMode(label, TextFormattingMode.Display);

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(LabelHeight + 4) });
        SetRow(imgHost, 0);
        SetRow(label, 1);
        layout.Children.Add(imgHost);
        layout.Children.Add(label);

        var root = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4),
            Child = layout,
            SnapsToDevicePixels = true,
        };

        var tile = new Tile { Root = root, Placeholder = placeholder, Img = img, Label = label };
        root.Tag = tile;
        root.MouseEnter += (_, _) => { tile.Hover = true; UpdateTileVisual(tile); };
        root.MouseLeave += (_, _) => { tile.Hover = false; UpdateTileVisual(tile); };

        _host.Children.Add(root);
        return tile;
    }

    private void AssignTile(Tile tile, int index)
    {
        var item = _items[index];
        tile.Index = index;
        tile.Item = item;
        tile.Label.Text = item.Name;
        tile.Root.ToolTip = BuildToolTip(item);

        string key = MakeKey(item);
        tile.Cts?.Cancel();
        tile.Cts = null;
        tile.Key = key;

        if (ThumbnailCache.Instance.TryGet(key, out var cached))
        {
            tile.Img.Source = cached;
            tile.Placeholder.Visibility = Visibility.Collapsed;
            tile.NeedsLoad = false;
        }
        else
        {
            tile.Img.Source = null;
            tile.Placeholder.Visibility = Visibility.Visible;
            tile.NeedsLoad = !ThumbnailLoader.Instance.HasFailed(key);
        }

        UpdateTileVisual(tile);
    }

    private void PositionTile(Tile tile, int index)
    {
        int row = index / _cols, col = index % _cols;
        tile.Root.Width = CellWidth - 8;
        tile.Root.Height = CellHeight - 8;
        Canvas.SetLeft(tile.Root, PadX + col * CellWidth + 4);
        Canvas.SetTop(tile.Root, PadY + row * CellHeight + 4 - _offset);
    }

    private void RecycleTile(int index)
    {
        if (!_realized.Remove(index, out var tile)) return;
        tile.Cts?.Cancel();
        tile.Cts = null;
        tile.Key = null;
        tile.Item = null;
        tile.Index = -1;
        tile.NeedsLoad = false;
        tile.Hover = false;
        tile.Img.Source = null;               // 釋放對點陣圖的參考，快取可自由淘汰
        tile.Root.ToolTip = null;
        tile.Root.Visibility = Visibility.Collapsed;
        _pool.Push(tile);
    }

    private void RecycleAll()
    {
        _recycleScratch.Clear();
        _recycleScratch.AddRange(_realized.Keys);
        foreach (int idx in _recycleScratch)
            RecycleTile(idx);
    }

    private static string BuildToolTip(FileEntry item)
    {
        return item.IsDirectory
            ? $"{item.Name}\n修改日期：{item.LastWriteTime:yyyy/MM/dd HH:mm}"
            : $"{item.Name}\n修改日期：{item.LastWriteTime:yyyy/MM/dd HH:mm}\n大小：{FormatSize(item.Length)}";
    }

    public static string FormatSize(long bytes)
    {
        return bytes switch
        {
            >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
            >= 1L << 20 => $"{bytes / (double)(1L << 20):0.##} MB",
            >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} KB",
            _ => $"{bytes} B",
        };
    }

    #endregion

    #region 縮圖載入（debounce + 取消）

    private int ThumbPixelSize()
    {
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        return Math.Max(32, (int)Math.Ceiling(_thumbnailSize * scale));
    }

    private string MakeKey(FileEntry item)
        => $"{item.Path}|{ThumbPixelSize()}|{item.LastWriteTime.Ticks}";

    private void ScheduleLoadFlush()
    {
        // 高速捲動時 debounce 不斷重置，等停下來才真正發請求；
        // 但最久 250ms 強制發一次，中速捲動時畫面不會一直空白。
        if ((DateTime.UtcNow - _lastFlush).TotalMilliseconds > 250)
        {
            _loadTimer.Stop();
            FlushLoads();
            return;
        }
        _loadTimer.Stop();
        _loadTimer.Start();
    }

    private void FlushLoads()
    {
        _lastFlush = DateTime.UtcNow;
        int sizePx = ThumbPixelSize();

        // 由大索引到小索引 enqueue，LIFO 佇列會先處理畫面上方的項目
        foreach (var kv in _realized.OrderByDescending(k => k.Key))
        {
            var tile = kv.Value;
            if (!tile.NeedsLoad || tile.Key is null || tile.Item is null)
                continue;

            tile.NeedsLoad = false;
            tile.Cts = new CancellationTokenSource();
            ThumbnailLoader.Instance.Enqueue(new ThumbnailLoader.Request
            {
                Key = tile.Key,
                Path = tile.Item.Path,
                SizePx = sizePx,
                Token = tile.Cts.Token,
                Dispatcher = Dispatcher,
                Callback = OnThumbnailReady,
            });
        }
    }

    private void OnThumbnailReady(string key, BitmapSource? bitmap)
    {
        foreach (var tile in _realized.Values)
        {
            if (tile.Key != key) continue;
            if (bitmap is not null)
            {
                tile.Img.Source = bitmap;
                tile.Placeholder.Visibility = Visibility.Collapsed;
            }
            // bitmap == null：載入失敗，保留佔位底色
            return;
        }
    }

    #endregion

    #region 選取（單擊 / Ctrl / Shift / 矩形框選）

    /// <summary>把視口座標換算成項目索引；點在格子邊緣空隙或格子外回傳 -1。</summary>
    private int HitTestIndex(Point viewportPoint)
    {
        double x = viewportPoint.X - PadX;
        double y = viewportPoint.Y + _offset - PadY;
        if (x < 0 || y < 0) return -1;

        int col = (int)(x / CellWidth);
        int row = (int)(y / CellHeight);
        if (col >= _cols) return -1;

        int idx = row * _cols + col;
        if (idx < 0 || idx >= _items.Count) return -1;

        // 只把格子內縮 4px 的區域視為可點擊，其餘算空白（可起始框選）
        double lx = x - col * CellWidth, ly = y - row * CellHeight;
        if (lx < 4 || lx > CellWidth - 4 || ly < 4 || ly > CellHeight - 4) return -1;
        return idx;
    }

    private void OnHostMouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        var pos = e.GetPosition(_host);
        int idx = HitTestIndex(pos);

        if (e.ClickCount == 2)
        {
            if (idx >= 0 && _items[idx] is { } it)
                ItemActivated?.Invoke(this, it);
            return;
        }

        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        if (idx >= 0)
        {
            if (ctrl)
            {
                if (!_selection.Remove(idx)) _selection.Add(idx);
                _anchor = idx;
            }
            else if (shift && _anchor >= 0)
            {
                _selection.Clear();
                int lo = Math.Min(_anchor, idx), hi = Math.Max(_anchor, idx);
                for (int i = lo; i <= hi; i++) _selection.Add(i);
            }
            else
            {
                _selection.Clear();
                _selection.Add(idx);
                _anchor = idx;
            }
            RefreshSelectionVisuals();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            // 空白處：開始矩形框選
            _dragging = true;
            _dragCtrl = ctrl;
            _dragOriginContent = new Point(pos.X, pos.Y + _offset);
            _dragBase = ctrl ? new HashSet<int>(_selection) : new HashSet<int>();
            if (!ctrl && _selection.Count > 0)
            {
                _selection.Clear();
                RefreshSelectionVisuals();
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
            _host.CaptureMouse();
            _autoScrollTimer.Start();
        }
    }

    private void OnHostMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        UpdateBandFromMouse(e.GetPosition(_host));
    }

    private void OnHostMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        _autoScrollTimer.Stop();
        _host.ReleaseMouseCapture();
        _band.Visibility = Visibility.Collapsed;
    }

    private void AutoScrollTick()
    {
        if (!_dragging) return;
        var pos = Mouse.GetPosition(_host);
        double vh = _host.ActualHeight;
        double delta = 0;
        if (pos.Y < 0) delta = Math.Max(pos.Y * 0.5, -60);
        else if (pos.Y > vh) delta = Math.Min((pos.Y - vh) * 0.5, 60);
        if (delta != 0)
            SetOffset(_offset + delta); // UpdateRealization 內會重算框選
    }

    private void UpdateBandFromMouse(Point viewportPos)
    {
        double contentWidth = PadX * 2 + _cols * CellWidth;
        double cx = Math.Clamp(viewportPos.X, 0, Math.Max(0, Math.Min(_host.ActualWidth, contentWidth)));
        double cy = Math.Clamp(viewportPos.Y + _offset, 0, Math.Max(_extent, _host.ActualHeight));

        var rect = new Rect(_dragOriginContent, new Point(cx, cy));

        _band.Visibility = Visibility.Visible;
        Canvas.SetLeft(_band, rect.X);
        Canvas.SetTop(_band, rect.Y - _offset);
        _band.Width = rect.Width;
        _band.Height = rect.Height;

        var rectSel = ComputeRectSelection(rect);
        HashSet<int> newSel;
        if (_dragCtrl)
        {
            // Ctrl 框選 = 與原選取做 XOR（和檔案總管一致）
            newSel = new HashSet<int>(_dragBase);
            foreach (int i in rectSel)
                if (!newSel.Remove(i)) newSel.Add(i);
        }
        else
        {
            newSel = rectSel;
        }

        if (!newSel.SetEquals(_selection))
        {
            _selection.Clear();
            foreach (int i in newSel) _selection.Add(i);
            RefreshSelectionVisuals();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private HashSet<int> ComputeRectSelection(Rect contentRect)
    {
        var set = new HashSet<int>();
        if (_items.Count == 0 || _cols == 0 || _rows == 0) return set;

        int c0 = Math.Max(0, (int)((contentRect.Left - PadX) / CellWidth));
        int c1 = Math.Min(_cols - 1, (int)((contentRect.Right - PadX) / CellWidth));
        int r0 = Math.Max(0, (int)((contentRect.Top - PadY) / CellHeight));
        int r1 = Math.Min(_rows - 1, (int)((contentRect.Bottom - PadY) / CellHeight));

        for (int r = r0; r <= r1; r++)
        {
            for (int c = c0; c <= c1; c++)
            {
                int idx = r * _cols + c;
                if (idx >= _items.Count) continue;
                var cell = new Rect(PadX + c * CellWidth + 4, PadY + r * CellHeight + 4,
                                    CellWidth - 8, CellHeight - 8);
                if (cell.IntersectsWith(contentRect))
                    set.Add(idx);
            }
        }
        return set;
    }

    private void RefreshSelectionVisuals()
    {
        foreach (var tile in _realized.Values)
            UpdateTileVisual(tile);
    }

    private void UpdateTileVisual(Tile tile)
    {
        if (tile.Index >= 0 && _selection.Contains(tile.Index))
        {
            tile.Root.Background = SelectedBg;
            tile.Root.BorderBrush = SelectedBorder;
        }
        else if (tile.Hover)
        {
            tile.Root.Background = HoverBg;
            tile.Root.BorderBrush = Brushes.Transparent;
        }
        else
        {
            tile.Root.Background = Brushes.Transparent;
            tile.Root.BorderBrush = Brushes.Transparent;
        }
    }

    #endregion
}
