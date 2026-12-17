using System.IO;
using System.Text;

namespace BoxLauncher.Services;

/// <summary>简单文件日志，只用于排查问题，任何写日志失败都不会影响主流程。</summary>
public static class LogService
{
    private static readonly object Gate = new();
    private static string? _logFile;

    public static void Init()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            _logFile = Path.Combine(AppPaths.LogDir, $"launcher-{DateTime.Now:yyyyMMdd}.log");
        }
        catch
        {
            _logFile = null;
        }
    }

    public static void Info(string message) => Write("信息", message);

    public static void Warn(string message) => Write("警告", message);

    public static void Error(string message, Exception? ex = null)
        => Write("错误", ex == null ? message : $"{message}：{ex.GetType().Name}：{ex.Message}{Environment.NewLine}{ex}");

    private static void Write(string level, string message)
    {
        try
        {
            if (_logFile == null) Init();
            if (_logFile == null) return;
            lock (Gate)
            {
                File.AppendAllText(_logFile,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {message}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch
        {
            // 日志失败时保持静默
        }
    }
}
