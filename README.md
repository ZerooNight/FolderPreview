# 資料夾預覽（FolderPreview）

C# / WPF 資料夾縮圖預覽元件，模仿檔案總管的縮圖檢視。核心是可重用的
[`ThumbnailGridControl`](Controls/ThumbnailGridControl.cs)，`MainWindow` 只是示範外殼。

![功能] 縮圖與檔案總管完全一致（同一套 Shell 縮圖快取）、10 萬個項目不卡頓、
自然排序、長路徑、矩形框選。

## 建置與執行

需要 .NET 8 SDK（本機安裝於 `%USERPROFILE%\.dotnet`）：

```powershell
dotnet build -c Release
.\bin\Release\net8.0-windows\FolderPreview.exe [初始資料夾路徑]
```

## 架構

```
Controls/ThumbnailGridControl.cs   虛擬化縮圖網格（核心元件）
Services/ThumbnailLoader.cs        非同步載入佇列（worker 執行緒 + LIFO + 取消）
Services/ThumbnailCache.cs         LRU 快取（以記憶體用量為上限）
Interop/ShellThumbnail.cs          Win32 Shell API 縮圖擷取
Sorting/FileEntrySorter.cs         排序（含 StrCmpLogicalW 自然排序）
Models/FileEntry.cs                項目中繼資料
```

### 需求 → 實作對照

| 需求 | 實作方式 |
|---|---|
| Win32 API 取得檔案總管縮圖 | `SHCreateItemFromParsingName` + `IShellItemImageFactory.GetImage`（IID `bcc18b79-ba16-442f-80c4-8a59c30c463b`）。讀取的是系統 thumbcache，圖片/影片/文件縮圖與檔案總管一致，無縮圖的類型自動退回圖示。HBITMAP 以 `GetDIBits` 轉 BGRA 保留 alpha（`CreateBitmapSourceFromHBitmap` 會黑底），轉出後即 `Freeze()` 供跨執行緒使用 |
| 只渲染可視區域 | 完全虛擬化：固定格子尺寸 → 捲動位置換算項目索引是 O(1)。實際 UI 元素只有「可視區 + 上下一列緩衝」（約 < 100 個），捲出去的格子進物件池回收重用，UI 元素數量與資料夾大小無關 |
| 非同步渲染、高速捲動不卡 | 縮圖由固定數量背景 worker 載入（CPU 核心數/2，2–4 條），主執行緒只做貼圖。高速捲動時 50ms debounce 延後發請求（連續捲動時不發），已捲離畫面的請求即時 `CancellationToken` 取消；已在快取的縮圖捲動中同步顯示 |
| Throttle 防記憶體爆炸 | 三層：① LRU 快取以「估計位元組數」為上限（預設 256 MB），超過自動淘汰最舊；② worker 數量固定，解碼並發受限；③ 請求佇列只含目前實體化格子的請求，天然有界。實測 22,000 個檔案重度捲動後 working set 穩定在 ~180 MB |
| 多種排序 + 自然排序 | `shlwapi!StrCmpLogicalW`（與檔案總管同一函式，`img2` < `img10`）。名稱/修改日期/大小/類型 × 遞增遞減，資料夾永遠在前，同值以名稱自然排序決勝 |
| 長路徑 | manifest 宣告 `longPathAware`；.NET 8 檔案列舉原生支援長路徑；Shell 縮圖依序嘗試原始路徑 → `\\?\` 延伸路徑 → 8.3 短路徑（實測 572 字元路徑正常顯示縮圖） |
| 矩形選取 | 空白處拖曳出現半透明藍色框（與檔案總管同色），框到的項目「即時」高亮；選取判定用格子幾何計算，不做視覺樹 hit-test，10 萬項目也 O(可視格數)。支援 Ctrl 框選（XOR）、拖到邊緣自動捲動 |

### 其他互動

- 單擊選取、Ctrl 加減選、Shift 範圍選、`Ctrl+A` 全選、`Esc` 取消選取
- 雙擊資料夾 → 在程式內前往；雙擊檔案 → 以預設程式開啟
- 導覽列 ← / → / ↑（上一頁 / 下一頁 / 上一層），快速鍵 `Alt+←` `Alt+→` `Alt+↑`、`Backspace` 上一頁；歷史只記錄成功載入的資料夾
- 滑鼠懸停顯示名稱/修改日期/大小工具提示
- 工具列可調縮圖尺寸（64–256px，變更後以新尺寸重新載入）
- 高 DPI：Per-Monitor V2，縮圖以實體像素請求，高 DPI 螢幕不模糊

### 黑底縮圖防護

Windows 縮圖快取有個已知問題：透明圖片的縮圖有時會被快取成不帶 alpha 的格式，
透明區域被合成到黑底（檔案總管本身也會出現）。本程式的防護：當「副檔名支援透明
（png/gif/webp/ico/tif/bmp）而 shell 回傳的點陣圖沒有 alpha」時，改用 WIC 直接解碼
原始檔重建縮圖。為避免不透明 PNG（如螢幕截圖）每張都重新解碼，會先只讀檔頭確認
來源真的帶 alpha 通道才走這條路。

### 效能備註

- 列舉與排序都在背景執行緒，10 萬項目 UI 不凍結；排序中途切資料夾會被取消。
- 縮圖快取鍵含「路徑 + 尺寸 + 檔案修改時間」，檔案更新後不會拿到舊縮圖。
- 載入失敗的檔案記入失敗清單不重試，避免壞檔造成無限迴圈。
