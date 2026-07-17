using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FolderPreview.Interop;

/// <summary>
/// 透過 Win32 Shell API（IShellItemImageFactory）取得與檔案總管一致的縮圖。
/// 縮圖來源是系統的 thumbcache，圖片/影片/文件的縮圖與檔案總管完全相同，
/// 沒有縮圖的檔案類型會自動退回檔案圖示。
/// </summary>
internal static class ShellThumbnail
{
    #region Win32 interop

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, SIIGBF flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx, cy;
        public SIZE(int x, int y) { cx = x; cy = y; }
    }

    [Flags]
    private enum SIIGBF
    {
        ResizeToFit   = 0x00,
        BiggerSizeOk  = 0x01,
        MemoryOnly    = 0x02,
        IconOnly      = 0x04,
        ThumbnailOnly = 0x08,
        InCacheOnly   = 0x10,
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? factory);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int c, out BITMAP bm);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines,
        byte[] lpvBits, ref BITMAPINFOHEADER lpbmi, uint usage);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetShortPathName(string lpszLongPath, char[] lpszShortPath, uint cchBuffer);

    private static readonly Guid IID_IShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    #endregion

    /// <summary>可能帶透明度的圖片格式（用於黑底縮圖救援判斷）。</summary>
    private static readonly HashSet<string> TransparencyCapable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".gif", ".webp", ".ico", ".tif", ".tiff", ".bmp",
    };

    /// <summary>
    /// 取得縮圖。失敗回傳 null。可在任意 MTA 執行緒呼叫（供背景 worker 使用）。
    /// </summary>
    public static BitmapSource? GetThumbnail(string path, int sizePx)
    {
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            var factory = CreateFactoryWithLongPathFallback(path);
            if (factory is null)
                return null;

            int hr = factory.GetImage(new SIZE(sizePx, sizePx), SIIGBF.ResizeToFit, out hBitmap);
            Marshal.ReleaseComObject(factory);
            if (hr != 0 || hBitmap == IntPtr.Zero)
                return null;

            var bmp = HBitmapToBitmapSource(hBitmap, out bool hadAlpha);

            // Windows 縮圖快取的已知問題：透明圖片有時被快取成不帶 alpha 的格式，
            // 透明區域被合成到黑底（檔案總管本身也會出現黑底縮圖）。
            // 偵測到「格式支援透明但回傳點陣圖沒有 alpha」時，改用 WIC 解碼原始檔重建縮圖。
            if (bmp is not null && !hadAlpha && HasTransparencyCapableExtension(path))
            {
                var rescued = DecodeFileDirectly(path, sizePx);
                if (rescued is not null)
                    return rescued;
            }

            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero)
                DeleteObject(hBitmap);
        }
    }

    private static bool HasTransparencyCapableExtension(string path)
    {
        int dot = path.LastIndexOf('.');
        return dot >= 0 && TransparencyCapable.Contains(path[dot..]);
    }

    /// <summary>
    /// 用 WIC 直接解碼圖片檔（保證 alpha 正確），僅在懷疑快取黑底時使用。
    /// 先只讀檔頭確認來源真的帶 alpha 通道——不帶（例如 PNG24、不透明截圖）就
    /// 回傳 null 沿用 shell 縮圖，避免對每張 PNG 都做完整解碼。
    /// </summary>
    private static BitmapSource? DecodeFileDirectly(string path, int sizePx)
    {
        try
        {
            // FileStream 走 .NET 的長路徑處理
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // CacheOption.None：此時只解碼檔頭取得格式，尚未解碼像素
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.None, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0)
                return null;
            var frame = decoder.Frames[0];
            if (frame.PixelWidth == 0 || frame.PixelHeight == 0)
                return null;

            var fmt = frame.Format;
            bool sourceHasAlpha =
                fmt == PixelFormats.Bgra32 || fmt == PixelFormats.Pbgra32 ||
                fmt == PixelFormats.Rgba64 || fmt == PixelFormats.Prgba64 ||
                fmt == PixelFormats.Rgba128Float || fmt == PixelFormats.Prgba128Float ||
                (frame.Palette?.Colors.Any(c => c.A < 255) ?? false); // GIF/PNG8 透明色
            if (!sourceHasAlpha)
                return null;

            double scale = Math.Min((double)sizePx / frame.PixelWidth, (double)sizePx / frame.PixelHeight);
            BitmapSource result = scale < 1
                ? new TransformedBitmap(frame, new ScaleTransform(scale, scale))
                : frame;

            // WriteableBitmap 建構時強制解碼並複製成縮圖尺寸的獨立點陣圖（在串流關閉前完成）
            var converted = new WriteableBitmap(new FormatConvertedBitmap(result, PixelFormats.Bgra32, null, 0));
            converted.Freeze();
            return converted;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 長路徑支援：一般路徑直接解析；超過 MAX_PATH 時依序嘗試
    /// 原始路徑（系統開啟 LongPathsEnabled 時可用）→ \\?\ 延伸路徑 → 8.3 短路徑。
    /// </summary>
    private static IShellItemImageFactory? CreateFactoryWithLongPathFallback(string path)
    {
        foreach (var candidate in PathCandidates(path))
        {
            var iid = IID_IShellItemImageFactory;
            if (SHCreateItemFromParsingName(candidate, IntPtr.Zero, ref iid, out var factory) == 0 && factory is not null)
                return factory;
        }
        return null;
    }

    private static IEnumerable<string> PathCandidates(string path)
    {
        yield return path;

        if (path.Length < 250 || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            yield break;

        string extended = path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
        yield return extended;

        var buffer = new char[1024];
        uint len = GetShortPathName(extended, buffer, (uint)buffer.Length);
        if (len > 0 && len < buffer.Length)
        {
            string shortPath = new(buffer, 0, (int)len);
            if (shortPath.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
                shortPath = @"\\" + shortPath[8..];
            else if (shortPath.StartsWith(@"\\?\", StringComparison.Ordinal))
                shortPath = shortPath[4..];
            yield return shortPath;
        }
    }

    /// <summary>
    /// HBITMAP → BitmapSource。不用 Imaging.CreateBitmapSourceFromHBitmap，
    /// 因為它會丟失 alpha 通道導致圖示出現黑底；改用 GetDIBits 取原始 BGRA 像素。
    /// 產出的 BitmapSource 已 Freeze，可跨執行緒傳遞。
    /// hadAlpha 回報來源是否帶有效 alpha 通道（供黑底縮圖救援判斷）。
    /// </summary>
    private static BitmapSource? HBitmapToBitmapSource(IntPtr hBitmap, out bool hadAlpha)
    {
        hadAlpha = false;
        if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), out BITMAP bm) == 0)
            return null;

        int width = bm.bmWidth;
        int height = Math.Abs(bm.bmHeight);
        if (width <= 0 || height <= 0)
            return null;

        int stride = width * 4;
        var pixels = new byte[stride * height];

        var bmi = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height, // top-down
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        };

        IntPtr hdc = CreateCompatibleDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref bmi, 0) == 0)
                return null;
        }
        finally
        {
            DeleteDC(hdc);
        }

        // 24bpp 來源經 GetDIBits 轉 32bpp 後 alpha 全為 0，視為不透明補上 255；
        // 有任何非零 alpha 則視為帶透明度的 32bpp（圖示、PNG 縮圖）。
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0) { hadAlpha = true; break; }
        }
        if (!hadAlpha)
        {
            for (int i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;
        }

        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }
}
