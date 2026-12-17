using System.IO;
using System.Text.RegularExpressions;
using BoxLauncher.Models;

namespace BoxLauncher.Services;

/// <summary>版本文件命名规则与版本新旧比较。</summary>
public static class VersionService
{
    /// <summary>合法的 BOX 主程序文件名：BOX一 + 4 位 MMDD + .exe（其他文件如 BOX一脱机.exe 一律忽略）。</summary>
    public static readonly Regex ExeNameRegex = new(@"^BOX一\d{4}\.exe$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>合法的卡密文件名：与 exe 同名同目录，即 BOX一MMDD.exe.lic。</summary>
    public static readonly Regex LicNameRegex = new(@"^BOX一\d{4}\.exe\.lic$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PartsRegex = new(@"^BOX一(\d{2})(\d{2})\.exe$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsExeName(string? name) => !string.IsNullOrEmpty(name) && ExeNameRegex.IsMatch(name);

    public static bool IsLicName(string? name) => !string.IsNullOrEmpty(name) && LicNameRegex.IsMatch(name);

    /// <summary>从 BOX一1217.exe.lic 取回 BOX一1217.exe；不符合命名返回 null。</summary>
    public static string? StripToExeName(string? licFileName)
    {
        if (string.IsNullOrEmpty(licFileName)) return null;
        if (!licFileName.EndsWith(".lic", StringComparison.OrdinalIgnoreCase)) return null;
        return licFileName.Substring(0, licFileName.Length - 4);
    }

    /// <summary>从文件名解析 MMDD 日期；跨年时自动推断年份（1 月初把 12 月的文件归到上一年）。</summary>
    public static bool TryParseDate(string? fileName, out DateTime date)
    {
        date = DateTime.MinValue;
        if (string.IsNullOrEmpty(fileName)) return false;

        var m = PartsRegex.Match(fileName);
        if (!m.Success) return false;

        var mm = int.Parse(m.Groups[1].Value);
        var dd = int.Parse(m.Groups[2].Value);
        if (mm < 1 || mm > 12 || dd < 1 || dd > 31) return false;

        var now = DateTime.Now;
        var year = now.Year;
        if (mm > now.Month + 1) year -= 1; // 例如 1 月看到 1230 → 去年 12 月 30 日

        try
        {
            date = new DateTime(year, mm, dd);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false; // 例如 0230 这种不存在的日期
        }
    }

    /// <summary>取 download 目录中日期最新的合法版本（作为“本地当前版本”）。</summary>
    public static LocalVersion? GetCurrentLocal(string downloadDir)
    {
        try
        {
            if (!Directory.Exists(downloadDir)) return null;
            LocalVersion? best = null;
            foreach (var path in Directory.EnumerateFiles(downloadDir, "*.exe", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(path);
                if (!IsExeName(name)) continue;
                if (!TryParseDate(name, out var date)) date = DateTime.MinValue;
                var v = new LocalVersion { FileName = name, ExePath = path, Date = date };
                if (best == null || CompareLocal(v, best) > 0) best = v;
            }
            return best;
        }
        catch (Exception ex)
        {
            LogService.Warn("扫描 download 目录失败：" + ex.Message);
            return null;
        }
    }

    private static int CompareLocal(LocalVersion a, LocalVersion b)
    {
        var c = a.Date.CompareTo(b.Date);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.FileName, b.FileName);
        if (c != 0) return c;
        try { return File.GetLastWriteTimeUtc(a.ExePath).CompareTo(File.GetLastWriteTimeUtc(b.ExePath)); }
        catch { return 0; }
    }

    /// <summary>跨年判定：本地为 12 月、云端为 1 月时，云端视为更新（而不是更旧）。</summary>
    public static bool IsCrossYearRollover(DateTime local, DateTime remote)
        => local.Month == 12 && remote.Month == 1;

    /// <summary>云端日期是否比本地新（支持跨年）。</summary>
    public static bool IsRemoteNewer(DateTime local, DateTime remote)
        => IsCrossYearRollover(local, remote) || remote > local;

    /// <summary>云端日期早于本地，且不属于跨年回绕——按规则不自动下载，需用户确认。</summary>
    public static bool IsRemoteOlderWithoutRollover(DateTime local, DateTime remote)
        => remote < local && !IsCrossYearRollover(local, remote);

    /// <summary>candidate 是否比 reference 旧（用于清理旧版本文件，支持跨年判断）。</summary>
    public static bool IsOlderThan(DateTime candidate, DateTime reference)
    {
        if (IsCrossYearRollover(candidate, reference)) return true;   // 候选是 12 月、参照是 1 月 → 候选是上一年的，更旧
        if (IsCrossYearRollover(reference, candidate)) return false;  // 参照是 12 月、候选是 1 月 → 候选是下一年的，更新
        return candidate < reference;
    }
}
