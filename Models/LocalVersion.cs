namespace BoxLauncher.Models;

/// <summary>download 目录中的本地版本。</summary>
public sealed class LocalVersion
{
    /// <summary>文件名，例如 BOX一1217.exe。</summary>
    public string FileName { get; set; } = "";

    /// <summary>exe 的完整路径。</summary>
    public string ExePath { get; set; } = "";

    /// <summary>从文件名解析出的日期。</summary>
    public DateTime Date { get; set; }
}
