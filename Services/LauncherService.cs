using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using BoxLauncher.Helpers;

namespace BoxLauncher.Services;

public enum LaunchOutcome
{
    /// <summary>已通过 runas 提权启动（用户已确认 UAC）。</summary>
    Started,

    /// <summary>用户在 UAC 弹窗中点了取消。</summary>
    Cancelled,

    /// <summary>其他启动失败。</summary>
    Failed,
}

/// <summary>以管理员身份启动 BOX：启动器自身保持普通权限，只有 BOX 通过 runas 提权。</summary>
public static class LauncherService
{
    public static LaunchOutcome StartBox(string exePath, out string error)
    {
        error = "";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppPaths.DownloadDir,
                UseShellExecute = true,
                Verb = "runas", // 通过系统 UAC 以管理员身份运行
            };
            Process.Start(psi);
            LogService.Info($"已启动：{Path.GetFileName(exePath)}");
            return LaunchOutcome.Started;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // 1223 = ERROR_CANCELLED：用户在 UAC 弹窗选择“否”
        {
            LogService.Info("用户取消了 UAC 提权，已取消启动。");
            return LaunchOutcome.Cancelled;
        }
        catch (Win32Exception ex)
        {
            error = $"启动失败（系统错误码 {ex.NativeErrorCode}），请确认 BOX 文件未被占用或被安全软件拦截后重试。";
            LogService.Error("启动 BOX 失败", ex);
            return LaunchOutcome.Failed;
        }
        catch (Exception ex)
        {
            error = FriendlyError.ToMessage(ex);
            LogService.Error("启动 BOX 失败", ex);
            return LaunchOutcome.Failed;
        }
    }
}
