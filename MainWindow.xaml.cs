using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using FolderPreview.Models;
using FolderPreview.Services;
using FolderPreview.Sorting;
using Microsoft.Win32;

namespace FolderPreview;

public partial class MainWindow : Window
{
    private enum NavKind { New, Back, Forward }

    private List<FileEntry> _master = new();
    private CancellationTokenSource? _loadCts;
    private readonly DispatcherTimer _cacheStatTimer;
    private readonly DispatcherTimer _sizeSliderDebounce;

    // 導覽歷史（僅記錄成功載入的資料夾）
    private readonly Stack<string> _backStack = new();
    private readonly Stack<string> _forwardStack = new();
    private string? _currentFolder;

    public MainWindow()
    {
        InitializeComponent();

        ThumbGrid.SelectionChanged += (_, _) => UpdateStatus();
        ThumbGrid.ItemActivated += (_, item) =>
        {
            // 雙擊資料夾 → 在程式內前往；雙擊檔案 → 用預設程式開啟
            if (item.IsDirectory)
                _ = NavigateAsync(item.Path, NavKind.New);
            else
                OpenItem(item);
        };

        // 檔案總管風格快速鍵：Alt+← 上一頁、Alt+→ 下一頁、Alt+↑ 上一層、Backspace 上一頁
        KeyDown += (_, e) =>
        {
            bool alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (alt && key == Key.Left) { GoBack(); e.Handled = true; }
            else if (alt && key == Key.Right) { GoForward(); e.Handled = true; }
            else if (alt && key == Key.Up) { GoUp(); e.Handled = true; }
            else if (key == Key.Back && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
            { GoBack(); e.Handled = true; }
        };

        _cacheStatTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _cacheStatTimer.Tick += (_, _) =>
            CacheText.Text = $"縮圖快取 {ThumbnailCache.Instance.TotalBytes / 1024.0 / 1024.0:0.#} MB（{ThumbnailCache.Instance.Count} 張）";
        _cacheStatTimer.Start();

        _sizeSliderDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _sizeSliderDebounce.Tick += (_, _) =>
        {
            _sizeSliderDebounce.Stop();
            ThumbGrid.ThumbnailSize = SizeSlider.Value;
        };

        Loaded += (_, _) =>
        {
            // 可用命令列參數指定初始資料夾：FolderPreview.exe <路徑>
            var args = Environment.GetCommandLineArgs();
            string initial = args.Length > 1 && Directory.Exists(args[1])
                ? args[1]
                : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            PathBox.Text = initial;
            _ = NavigateAsync(initial, NavKind.New);
        };
    }

    private void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            _ = NavigateAsync(PathBox.Text.Trim(), NavKind.New);
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "選擇要預覽的資料夾" };
        if (Directory.Exists(PathBox.Text.Trim()))
            dialog.InitialDirectory = PathBox.Text.Trim();
        if (dialog.ShowDialog(this) == true)
            _ = NavigateAsync(dialog.FolderName, NavKind.New);
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) => GoBack();
    private void ForwardButton_Click(object sender, RoutedEventArgs e) => GoForward();
    private void UpButton_Click(object sender, RoutedEventArgs e) => GoUp();

    private void GoBack()
    {
        if (_backStack.Count > 0)
            _ = NavigateAsync(_backStack.Peek(), NavKind.Back);
    }

    private void GoForward()
    {
        if (_forwardStack.Count > 0)
            _ = NavigateAsync(_forwardStack.Peek(), NavKind.Forward);
    }

    private void GoUp()
    {
        var parent = _currentFolder is null ? null : Path.GetDirectoryName(_currentFolder);
        if (!string.IsNullOrEmpty(parent))
            _ = NavigateAsync(parent, NavKind.New);
    }

    private void UpdateNavButtons()
    {
        BackButton.IsEnabled = _backStack.Count > 0;
        ForwardButton.IsEnabled = _forwardStack.Count > 0;
        UpButton.IsEnabled = _currentFolder is not null
            && !string.IsNullOrEmpty(Path.GetDirectoryName(_currentFolder));
    }

    private void SortBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _master.Count == 0) return;
        _ = ResortAsync();
    }

    private void SizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        // 拖曳滑桿時 debounce，避免每個 pixel 都重建版面
        _sizeSliderDebounce.Stop();
        _sizeSliderDebounce.Start();
    }

    private SortMode CurrentSortMode => (SortMode)SortBox.SelectedIndex;

    private async Task NavigateAsync(string path, NavKind kind)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        StatusText.Text = "載入中…";
        var mode = CurrentSortMode;

        try
        {
            var list = await Task.Run(() =>
            {
                var dir = new DirectoryInfo(path);
                if (!dir.Exists)
                    throw new DirectoryNotFoundException($"找不到資料夾：{path}");

                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
                };

                var result = new List<FileEntry>();
                foreach (var info in dir.EnumerateFileSystemInfos("*", options))
                {
                    cts.Token.ThrowIfCancellationRequested();
                    bool isDir = (info.Attributes & FileAttributes.Directory) != 0;
                    result.Add(new FileEntry
                    {
                        Path = info.FullName,
                        Name = info.Name,
                        IsDirectory = isDir,
                        Length = isDir ? 0 : (info as FileInfo)?.Length ?? 0,
                        LastWriteTime = info.LastWriteTime,
                        Extension = isDir ? "" : info.Extension,
                    });
                }

                result.Sort(FileEntrySorter.GetComparison(mode));
                return result;
            }, cts.Token);

            if (cts.Token.IsCancellationRequested) return;

            // 只有成功載入才更新歷史，載入失敗不會弄亂上一頁/下一頁
            switch (kind)
            {
                case NavKind.New:
                    if (_currentFolder is not null &&
                        !string.Equals(_currentFolder, path, StringComparison.OrdinalIgnoreCase))
                    {
                        _backStack.Push(_currentFolder);
                        _forwardStack.Clear();
                    }
                    break;
                case NavKind.Back:
                    _backStack.Pop();
                    if (_currentFolder is not null) _forwardStack.Push(_currentFolder);
                    break;
                case NavKind.Forward:
                    _forwardStack.Pop();
                    if (_currentFolder is not null) _backStack.Push(_currentFolder);
                    break;
            }
            _currentFolder = path;
            PathBox.Text = path;
            UpdateNavButtons();

            _master = list;
            ThumbGrid.SetItems(list);
            UpdateStatus();
        }
        catch (OperationCanceledException)
        {
            // 使用者切換了資料夾，忽略
        }
        catch (Exception ex)
        {
            StatusText.Text = $"載入失敗：{ex.Message}";
        }
    }

    private async Task ResortAsync()
    {
        var mode = CurrentSortMode;
        var snapshot = _master;
        var sorted = await Task.Run(() =>
        {
            var copy = new List<FileEntry>(snapshot);
            copy.Sort(FileEntrySorter.GetComparison(mode));
            return copy;
        });

        if (!ReferenceEquals(snapshot, _master)) return; // 期間換過資料夾
        _master = sorted;
        ThumbGrid.SetItems(sorted);
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        int total = ThumbGrid.ItemCount;
        int selected = ThumbGrid.SelectionCount;
        StatusText.Text = selected > 0
            ? $"共 {total:N0} 個項目，已選取 {selected:N0} 個"
            : $"共 {total:N0} 個項目";
    }

    private static void OpenItem(FileEntry item)
    {
        try
        {
            Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
        }
        catch
        {
            // 無關聯程式等情況，忽略
        }
    }
}
