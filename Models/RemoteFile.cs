namespace BoxLauncher.Models;

/// <summary>网盘文件夹中的一个文件（只保留启动器需要的字段）。</summary>
public sealed class RemoteFile
{
    /// <summary>文件名，例如 BOX一1217.exe。</summary>
    public required string Name { get; init; }

    /// <summary>蓝奏云文件 ID，例如 i5xgu4k2fv5i。</summary>
    public required string Id { get; init; }

    /// <summary>文件详情页地址。</summary>
    public string DetailUrl { get; init; } = "";

    /// <summary>页面显示的大小文字，例如 41.2 M。</summary>
    public string Size { get; init; } = "";

    /// <summary>页面显示的更新时间文字。</summary>
    public string TimeText { get; init; } = "";

    /// <summary>从文件名解析出的日期。</summary>
    public DateTime Date { get; init; }

    /// <summary>文件名中的 MMDD 是否可解析为合法日期。</summary>
    public bool HasValidDate { get; init; }
}
