using System.IO;

namespace BoxLauncher.Services;

/// <summary>所有路径都相对启动器所在目录，整个文件夹可以随拷随用。</summary>
public static class AppPaths
{
    /// <summary>启动器所在目录（单文件发布后即 exe 所在目录）。</summary>
    public static string BaseDir { get; } = AppContext.BaseDirectory.TrimEnd('\\', '/');

    /// <summary>下载目录：固定为启动器目录下的 download 子目录。</summary>
    public static string DownloadDir => Path.Combine(BaseDir, "download");

    /// <summary>临时目录：下载中的临时文件放这里，成功后改名移动到 download。</summary>
    public static string TempDir => Path.Combine(BaseDir, "temp");

    /// <summary>日志目录。</summary>
    public static string LogDir => Path.Combine(BaseDir, "logs");

    /// <summary>配置文件路径。</summary>
    public static string ConfigPath => Path.Combine(BaseDir, "config.json");

    /// <summary>桌面目录（首次使用时用于查找已有卡密）。</summary>
    public static string DesktopDir => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public static void EnsureCreated()
    {
        try
        {
            Directory.CreateDirectory(BaseDir);
            Directory.CreateDirectory(DownloadDir);
            Directory.CreateDirectory(TempDir);
            Directory.CreateDirectory(LogDir);
        }
        catch
        {
            // 目录创建失败不在这里抛出，后续具体操作失败时会给出中文提示
        }
    }
}
