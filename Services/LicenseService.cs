using System.IO;

namespace BoxLauncher.Services;

/// <summary>
/// 卡密（.lic）相关操作。卡密只在本地做文件名匹配与复制，不读取内容、不上传任何服务器、不在界面展示。
/// 安全顺序：先复制出新卡密并确认其存在且非空，之后才允许删除旧版 exe 和旧版 .lic。
/// </summary>
public static class LicenseService
{
    /// <summary>与 exe 同名、同目录的 .lic 路径。</summary>
    public static string LicPathFor(string exePath) => exePath + ".lic";

    public static bool ExistsAndNonEmpty(string? path)
    {
        try
        {
            return !string.IsNullOrEmpty(path) && File.Exists(path) && new FileInfo(path).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>指定 exe 是否已有可用的同名卡密。</summary>
    public static bool HasLicFor(string exePath) => ExistsAndNonEmpty(LicPathFor(exePath));

    /// <summary>download 目录中是否存在任一合法命名的卡密。</summary>
    public static bool AnyLicInDownload(string downloadDir)
    {
        return FindNewestLicInFolder(downloadDir, "download 目录") != null;
    }

    /// <summary>
    /// 找出可迁移给新版使用的旧卡密：
    /// 优先当前版本的同名 .lic；否则取 download 目录中日期最新的合法 .lic。
    /// </summary>
    public static string? FindLicForMigration(string downloadDir, string? currentExePath)
    {
        if (!string.IsNullOrEmpty(currentExePath))
        {
            var own = LicPathFor(currentExePath);
            if (ExistsAndNonEmpty(own)) return own;
        }
        return FindNewestLicInFolder(downloadDir, "download 目录");
    }

    /// <summary>在目录顶层查找日期最新且非空的合法 .lic（^BOX一\d{4}\.exe\.lic$）。</summary>
    private static string? FindNewestLicInFolder(string dir, string label)
    {
        try
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            string? best = null;
            var bestDate = DateTime.MinValue;
            var bestWrite = DateTime.MinValue;

            foreach (var f in Directory.EnumerateFiles(dir, "*.lic", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(f);
                if (!VersionService.IsLicName(name) || !ExistsAndNonEmpty(f)) continue;

                var exeName = VersionService.StripToExeName(name);
                var date = VersionService.TryParseDate(exeName, out var d) ? d : DateTime.MinValue;
                DateTime write;
                try { write = File.GetLastWriteTimeUtc(f); } catch { write = DateTime.MinValue; }

                if (best == null || date > bestDate || (date == bestDate && write > bestWrite))
                {
                    best = f;
                    bestDate = date;
                    bestWrite = write;
                }
            }
            return best;
        }
        catch (Exception ex)
        {
            LogService.Warn($"扫描{label}失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 首次使用：在桌面与 download 目录中查找匹配 ^BOX一\d{4}\.exe\.lic$ 的文件，取日期最新的复制到 download 目录（保留原名）。
    /// 返回 download 目录中的目标路径；找不到返回 null。sourceLabel 为“桌面”或“download 目录”。
    /// </summary>
    public static string? CopyNewestLicOnDesktopOrDownload(string downloadDir, out string sourceLabel)
    {
        sourceLabel = "";
        try
        {
            Directory.CreateDirectory(downloadDir);

            var candidates = new List<(string Path, DateTime Date, bool InDownload)>();

            void Collect(string dir, bool inDownload)
            {
                try
                {
                    if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                    foreach (var f in Directory.EnumerateFiles(dir, "*.lic", SearchOption.TopDirectoryOnly))
                    {
                        var name = Path.GetFileName(f);
                        if (!VersionService.IsLicName(name) || !ExistsAndNonEmpty(f)) continue;
                        var exeName = VersionService.StripToExeName(name);
                        var date = VersionService.TryParseDate(exeName, out var d) ? d : DateTime.MinValue;
                        candidates.Add((f, date, inDownload));
                    }
                }
                catch (Exception ex)
                {
                    LogService.Warn($"扫描目录失败（{dir}）：{ex.Message}");
                }
            }

            Collect(downloadDir, true);
            Collect(AppPaths.DesktopDir, false);
            if (candidates.Count == 0) return null;

            // 日期最新优先；日期相同时优先已经在 download 目录里的
            var best = candidates
                .OrderByDescending(c => c.Date)
                .ThenByDescending(c => c.InDownload)
                .First();

            var target = Path.Combine(downloadDir, Path.GetFileName(best.Path));
            if (!string.Equals(Path.GetFullPath(best.Path), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(best.Path, target, true);
                sourceLabel = "桌面";
            }
            else
            {
                sourceLabel = "download 目录";
            }

            return ExistsAndNonEmpty(target) ? target : null;
        }
        catch (Exception ex)
        {
            LogService.Warn("查找已有卡密失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>启动时本地缺少 .lic 的兜底：尝试从桌面/download 目录找一份复制过来；成功返回 true。</summary>
    public static bool RestoreFromDesktopIfMissing(string downloadDir, out string message)
    {
        message = "";
        if (AnyLicInDownload(downloadDir)) return false;

        var dest = CopyNewestLicOnDesktopOrDownload(downloadDir, out var from);
        if (dest == null)
        {
            message = "未在桌面或 download 目录中找到可用的卡密文件（.lic）。";
            return false;
        }

        message = $"已从{from}找到卡密并复制到 download 目录：{Path.GetFileName(dest)}";
        LogService.Info(message);
        return true;
    }

    /// <summary>手动导入卡密：把用户选择的 .lic 复制为“当前 exe 同名 .lic”。</summary>
    public static void ImportLic(string sourceLic, string targetExePath)
    {
        if (!ExistsAndNonEmpty(sourceLic))
            throw new LauncherException("所选卡密文件为空或无法读取。");

        var target = LicPathFor(targetExePath);
        var src = Path.GetFullPath(sourceLic);
        var dst = Path.GetFullPath(target);
        if (!string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(src, dst, true);
        }

        if (!ExistsAndNonEmpty(target))
            throw new LauncherException("卡密导入失败：目标文件未生成，请检查 download 目录的写入权限。");

        LogService.Info($"已手动导入卡密：{src} -> {dst}");
    }

    /// <summary>
    /// 卡密迁移：把 sourceLic 复制为“新 exe 同名 .lic”，确认新卡密已生成后，才清理旧版 exe、旧版 .lic，
    /// 以及 download 目录中比新版更旧的其他版本 exe 与对应 .lic。任何删除失败只记日志、不中断流程。
    /// </summary>
    public static void MigrateAndCleanup(string sourceLic, string? previousExePath, string newExePath)
    {
        if (!ExistsAndNonEmpty(sourceLic))
            throw new LauncherException("未找到可迁移的旧卡密文件（.lic），已保留旧版本。");

        var targetLic = LicPathFor(newExePath);
        var src = Path.GetFullPath(sourceLic);
        var dst = Path.GetFullPath(targetLic);

        if (!string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(src, dst, true);
        }

        // 必须确认新卡密真实生成后，才允许删除任何旧文件
        if (!ExistsAndNonEmpty(targetLic))
            throw new LauncherException("卡密迁移失败：新卡密文件未生成，已保留旧版本与旧卡密。");

        LogService.Info($"卡密迁移成功：{src} -> {dst}");

        // 1) 删除上一个当前版本（如果与新版不同）
        if (!string.IsNullOrEmpty(previousExePath))
        {
            var prev = Path.GetFullPath(previousExePath);
            var next = Path.GetFullPath(newExePath);
            if (!string.Equals(prev, next, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(prev, "旧版主程序");
                TryDelete(LicPathFor(prev), "旧版卡密");
            }
        }

        // 2) 清理 download 目录中比新版更旧的其他版本及其卡密
        var downloadDir = Path.GetDirectoryName(Path.GetFullPath(newExePath));
        if (downloadDir == null || !VersionService.TryParseDate(Path.GetFileName(newExePath), out var newDate)) return;

        try
        {
            foreach (var f in Directory.EnumerateFiles(downloadDir, "*.exe", SearchOption.TopDirectoryOnly).ToList())
            {
                var name = Path.GetFileName(f);
                if (!VersionService.IsExeName(name)) continue;
                if (string.Equals(Path.GetFullPath(f), Path.GetFullPath(newExePath), StringComparison.OrdinalIgnoreCase)) continue;
                if (!VersionService.TryParseDate(name, out var d)) continue;
                if (!VersionService.IsOlderThan(d, newDate)) continue;

                TryDelete(f, "更旧版本主程序");
                TryDelete(LicPathFor(f), "更旧版本卡密");
            }
        }
        catch (Exception ex)
        {
            LogService.Warn("清理旧版本文件时出错：" + ex.Message);
        }
    }

    private static void TryDelete(string path, string label)
    {
        try
        {
            if (!File.Exists(path)) return;
            // 只处理启动器自己管理的文件，绝不删除匹配规则之外的文件
            var name = Path.GetFileName(path);
            if (!VersionService.IsExeName(name) && !VersionService.IsLicName(name)) return;
            File.Delete(path);
            LogService.Info($"已清理{label}：{name}");
        }
        catch (Exception ex)
        {
            LogService.Warn($"清理{label}失败（可能正被占用，不影响使用）：{Path.GetFileName(path)}：{ex.Message}");
        }
    }
}
