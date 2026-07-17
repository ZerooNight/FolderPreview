using System.Runtime.InteropServices;
using FolderPreview.Models;

namespace FolderPreview.Sorting;

public enum SortMode
{
    NameAscending,
    NameDescending,
    DateAscending,
    DateDescending,
    SizeAscending,
    SizeDescending,
    Type,
}

public static class FileEntrySorter
{
    /// <summary>自然排序：與檔案總管相同（"img2" 排在 "img10" 前面）。</summary>
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string psz1, string psz2);

    public static int NaturalCompare(string a, string b) => StrCmpLogicalW(a, b);

    public static Comparison<FileEntry> GetComparison(SortMode mode)
    {
        return mode switch
        {
            SortMode.NameAscending  => (a, b) => FoldersFirst(a, b) ?? StrCmpLogicalW(a.Name, b.Name),
            SortMode.NameDescending => (a, b) => FoldersFirst(a, b) ?? StrCmpLogicalW(b.Name, a.Name),
            SortMode.DateAscending  => (a, b) => FoldersFirst(a, b) ?? Chain(a.LastWriteTime.CompareTo(b.LastWriteTime), a, b),
            SortMode.DateDescending => (a, b) => FoldersFirst(a, b) ?? Chain(b.LastWriteTime.CompareTo(a.LastWriteTime), a, b),
            SortMode.SizeAscending  => (a, b) => FoldersFirst(a, b) ?? Chain(a.Length.CompareTo(b.Length), a, b),
            SortMode.SizeDescending => (a, b) => FoldersFirst(a, b) ?? Chain(b.Length.CompareTo(a.Length), a, b),
            SortMode.Type           => (a, b) => FoldersFirst(a, b) ?? Chain(string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase), a, b),
            _ => (a, b) => StrCmpLogicalW(a.Name, b.Name),
        };
    }

    /// <summary>資料夾永遠排在檔案前面；兩者同類時回傳 null 交給後續比較。</summary>
    private static int? FoldersFirst(FileEntry a, FileEntry b)
    {
        if (a.IsDirectory != b.IsDirectory)
            return a.IsDirectory ? -1 : 1;
        return null;
    }

    /// <summary>主要鍵相同時以名稱自然排序作為決勝鍵，確保排序穩定可預期。</summary>
    private static int Chain(int primary, FileEntry a, FileEntry b)
        => primary != 0 ? primary : StrCmpLogicalW(a.Name, b.Name);
}
