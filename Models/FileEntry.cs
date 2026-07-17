namespace FolderPreview.Models;

/// <summary>資料夾內單一項目的中繼資料（列舉時一次取齊，排序/顯示不再碰檔案系統）。</summary>
public sealed class FileEntry
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public bool IsDirectory { get; init; }
    public long Length { get; init; }
    public DateTime LastWriteTime { get; init; }
    public string Extension { get; init; } = "";
}
