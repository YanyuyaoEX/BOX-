using System.Globalization;
using System.IO;
using BoxLauncher.Helpers;
using BoxLauncher.Models;

namespace BoxLauncher.Services;

public enum CheckState
{
    /// <summary>网盘里没有符合 BOX一MMDD.exe 的文件。</summary>
    NoRemoteFile,

    /// <summary>本地已经是最新。</summary>
    UpToDate,

    /// <summary>发现更新版本（或首次使用无本地版本），可以下载。</summary>
    NewerAvailable,

    /// <summary>云端版本比本地旧且不属于跨年，需要用户确认后才下载。</summary>
    OlderNeedsConfirm,

    /// <summary>检查失败（网络、解析等）。</summary>
    Failed,

    /// <summary>用户取消。</summary>
    Cancelled,
}

public sealed class CheckResult
{
    public CheckState State { get; init; }
    public RemoteFile? Remote { get; init; }
    public LocalVersion? Local { get; init; }
    public string Message { get; init; } = "";
}

public enum DownloadState
{
    Success,
    Cancelled,
    Failed,
}

public sealed class DownloadResult
{
    public DownloadState State { get; init; }
    public string Message { get; init; } = "";
    public string? NewExePath { get; init; }
    public bool LicenseMigrated { get; init; }
}

/// <summary>把“检查更新 / 下载 / 卡密迁移”串成可复用的步骤，界面层只负责展示状态和弹窗。</summary>
public sealed class UpdateService
{
    private readonly LanzouClient _lanzou;

    public UpdateService(LanzouClient lanzou)
    {
        _lanzou = lanzou;
    }

    /// <summary>检查更新：读取文件夹页 → 取列表最顶部的匹配文件作为云端最新版本 → 与本地比较。</summary>
    public async Task<CheckResult> CheckAsync(AppConfig config, CancellationToken ct)
    {
        try
        {
            var files = await _lanzou.GetFolderFilesAsync(config.FolderUrl, config.FolderPassword, ct).ConfigureAwait(true);

            // 页面中最新版排在列表最顶部：按接口返回顺序取第一个匹配 BOX一\d{4}\.exe 的文件
            var remote = files.FirstOrDefault(f => VersionService.IsExeName(f.Name));
            if (remote == null)
            {
                return new CheckResult
                {
                    State = CheckState.NoRemoteFile,
                    Message = "网盘文件夹里没有找到符合 BOX一MMDD.exe 命名的文件。",
                };
            }

            var local = VersionService.GetCurrentLocal(AppPaths.DownloadDir);

            // 首次使用：本地还没有任何版本
            if (local == null)
            {
                return new CheckResult
                {
                    State = CheckState.NewerAvailable,
                    Remote = remote,
                    Message = $"首次使用：云端最新版为 {remote.Name}，准备下载…",
                };
            }

            // 同名 → 已是最新
            if (string.Equals(local.FileName, remote.Name, StringComparison.OrdinalIgnoreCase))
            {
                return new CheckResult
                {
                    State = CheckState.UpToDate,
                    Remote = remote,
                    Local = local,
                    Message = $"已是最新版本（{remote.Name}）。",
                };
            }

            // 日期相同但修订后缀不同（如 BOX一1217-B.exe 比 BOX一1217.exe 新）：按修订号比较
            if (remote.HasValidDate && local.Date == remote.Date)
            {
                if (VersionService.IsNewer(remote.Name, local.FileName))
                {
                    return new CheckResult
                    {
                        State = CheckState.NewerAvailable,
                        Remote = remote,
                        Local = local,
                        Message = $"发现新版本：{remote.Name}（本地 {local.FileName}），准备下载…",
                    };
                }
                return new CheckResult
                {
                    State = CheckState.OlderNeedsConfirm,
                    Remote = remote,
                    Local = local,
                    Message = $"云端最新版（{remote.Name}）的修订号早于本地当前版本（{local.FileName}），可能网盘尚未更新或发生了版本回退。",
                };
            }

            // 云端更新（含跨年：本地 12 月、云端 1 月）
            if (!remote.HasValidDate || VersionService.IsRemoteNewer(local.Date, remote.Date))
            {
                var hint = VersionService.IsCrossYearRollover(local.Date, remote.Date) ? "（跨年新版本）" : "";
                return new CheckResult
                {
                    State = CheckState.NewerAvailable,
                    Remote = remote,
                    Local = local,
                    Message = $"发现新版本{hint}：{remote.Name}（本地 {local.FileName}），准备下载…",
                };
            }

            // 云端日期早于本地且不属于跨年：不自动下载，交给界面弹窗确认
            return new CheckResult
            {
                State = CheckState.OlderNeedsConfirm,
                Remote = remote,
                Local = local,
                Message = $"云端最新版（{remote.Name}）的日期早于本地当前版本（{local.FileName}），可能网盘尚未更新或发生了版本回退。",
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new CheckResult { State = CheckState.Cancelled, Message = "已取消检查。" };
        }
        catch (Exception ex)
        {
            LogService.Error("检查更新失败", ex);
            return new CheckResult { State = CheckState.Failed, Message = FriendlyError.ToMessage(ex) };
        }
    }

    /// <summary>
    /// 下载云端版本并完成卡密迁移：
    /// 先下载到 temp 临时文件 → 校验非空且是 PE 可执行文件 → 改名移动到 download →
    /// 复制旧 .lic 为新 exe 同名 .lic → 确认新 .lic 生成后才删除旧版 exe / .lic。
    /// 任一环节失败：删除临时文件，保留旧版本不动。
    /// </summary>
    public async Task<DownloadResult> DownloadAndMigrateAsync(
        RemoteFile remote,
        LocalVersion? previous,
        IProgress<DownloadProgress>? progress,
        Action<string>? reportStage,
        CancellationToken ct)
    {
        var tempFile = Path.Combine(AppPaths.TempDir, remote.Name + ".downloading");
        var finalPath = Path.Combine(AppPaths.DownloadDir, remote.Name);

        try
        {
            Directory.CreateDirectory(AppPaths.TempDir);
            Directory.CreateDirectory(AppPaths.DownloadDir);
            SafeDelete(tempFile);

            reportStage?.Invoke($"正在解析下载地址：{remote.Name}…");
            var directUrl = await _lanzou.ResolveDirectUrlAsync(remote, ct).ConfigureAwait(true);

            reportStage?.Invoke($"正在下载 {remote.Name}…");
            await _lanzou.DownloadToFileAsync(directUrl, remote.DetailUrl, tempFile, progress, ct).ConfigureAwait(true);

            // 校验临时文件：存在、大于 0、且是 Windows 可执行文件（MZ 头）
            var fi = new FileInfo(tempFile);
            if (!fi.Exists || fi.Length == 0)
                throw new LauncherException("下载得到的文件为空，请重试。");
            if (!LooksLikeExeFile(tempFile))
                throw new LauncherException("下载得到的文件不是有效的 Windows 可执行文件（可能被网盘风控拦截），已丢弃。");

            // 校验通过后才改名为正式文件名（覆盖同名旧文件）
            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(tempFile, finalPath);
            LogService.Info($"下载完成：{remote.Name}（{fi.Length} 字节）");

            // 卡密迁移
            reportStage?.Invoke("下载完成，正在迁移卡密…");
            var previousExe = previous?.ExePath;
            var licSource = LicenseService.FindLicForMigration(AppPaths.DownloadDir, previousExe);
            if (licSource == null)
            {
                // 首次使用：桌面与 download 目录里找现成卡密
                licSource = LicenseService.CopyNewestLicOnDesktopOrDownload(AppPaths.DownloadDir, out var from);
                if (licSource != null) LogService.Info($"首次使用：已从{from}复制卡密到 download 目录");
            }

            var sizeText = FormatMb(fi.Length);
            if (licSource != null)
            {
                LicenseService.MigrateAndCleanup(licSource, previousExe, finalPath);
                return new DownloadResult
                {
                    State = DownloadState.Success,
                    NewExePath = finalPath,
                    LicenseMigrated = true,
                    Message = $"下载完成：{remote.Name}（{sizeText}），卡密已迁移为 {remote.Name}.lic，旧版本已清理。",
                };
            }

            return new DownloadResult
            {
                State = DownloadState.Success,
                NewExePath = finalPath,
                LicenseMigrated = false,
                Message = $"下载完成：{remote.Name}（{sizeText}）。未找到旧卡密（.lic），请点击“手动导入卡密”，或启动后在 BOX 中重新输入卡密。",
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SafeDelete(tempFile);
            return new DownloadResult
            {
                State = DownloadState.Cancelled,
                Message = "已取消下载，临时文件已清理，旧版本保持不变。",
            };
        }
        catch (Exception ex)
        {
            SafeDelete(tempFile);
            LogService.Error($"下载或迁移失败：{remote.Name}", ex);
            return new DownloadResult
            {
                State = DownloadState.Failed,
                Message = FriendlyError.ToMessage(ex),
            };
        }
    }

    private static bool LooksLikeExeFile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var b1 = fs.ReadByte();
            var b2 = fs.ReadByte();
            return b1 == 'M' && b2 == 'Z';
        }
        catch
        {
            return false;
        }
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            LogService.Warn($"清理临时文件失败：{path}：{ex.Message}");
        }
    }

    public static string FormatMb(long bytes)
        => (bytes / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
}
