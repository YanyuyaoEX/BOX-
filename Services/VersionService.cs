using System.IO;
using System.Text.RegularExpressions;
using BoxLauncher.Models;

namespace BoxLauncher.Services;

/// <summary>版本文件命名规则与版本新旧比较。</summary>
public static class VersionService
{
    /// <summary>
    /// 合法的 BOX 主程序文件名：BOX一 + 4 位 MMDD + 可选修订后缀 + .exe。
    /// 例：BOX一1217.exe、BOX一1217-B.exe（同一天的热修版）、BOX一1217-B2.exe；BOX一脱机.exe 等其他文件一律忽略。
    /// </summary>
    public static readonly Regex ExeNameRegex = new(@"^BOX一\d{4}(?:-[A-Za-z0-9]+)*\.exe$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>合法的卡密文件名：与 exe 同名同目录，即 BOX一MMDD.exe.lic / BOX一MMDD-B.exe.lic。</summary>
    public static readonly Regex LicNameRegex = new(@"^BOX一\d{4}(?:-[A-Za-z0-9]+)*\.exe\.lic$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PartsRegex = new(@"^BOX一(\d{2})(\d{2})(?:-([A-Za-z0-9]+(?:-[A-Za-z0-9]+)*))?\.exe$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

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

    /// <summary>取文件名里的修订后缀（BOX一1217-B.exe → B）；没有后缀返回空串。</summary>
    public static string GetRevision(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return "";
        var m = PartsRegex.Match(fileName);
        if (!m.Success || !m.Groups[3].Success) return "";
        return m.Groups[3].Value;
    }

    /// <summary>修订后缀的排序键：无后缀(基础版) &lt; B &lt; C … &lt; B2 …（逐段比较，数字按数值比）。</summary>
    private static int CompareRevision(string? a, string? b)
    {
        var pa = SplitRevision(a);
        var pb = SplitRevision(b);
        var n = Math.Max(pa.Count, pb.Count);
        for (var i = 0; i < n; i++)
        {
            var hasA = i < pa.Count;
            var hasB = i < pb.Count;
            if (!hasA && !hasB) break;
            if (!hasA) return -1; // 基础版排在最前
            if (!hasB) return 1;
            int na, nb;
            var aNum = int.TryParse(pa[i], out na);
            var bNum = int.TryParse(pb[i], out nb);
            if (aNum && bNum)
            {
                if (na != nb) return na.CompareTo(nb);
            }
            else if (aNum != bNum)
            {
                return aNum ? 1 : -1; // 数字段排在字母段之后
            }
            else
            {
                var c = string.CompareOrdinal(pa[i].ToUpperInvariant(), pb[i].ToUpperInvariant());
                if (c != 0) return c;
            }
        }
        return 0;
    }

    private static List<string> SplitRevision(string? rev)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(rev)) return list;
        var cur = "";
        foreach (var c in rev)
        {
            if (c == '-')
            {
                if (cur.Length > 0) { list.Add(cur); cur = ""; }
                continue;
            }
            if (cur.Length > 0 && char.IsDigit(c) != char.IsDigit(cur[cur.Length - 1]))
            {
                list.Add(cur);
                cur = "";
            }
            cur += c;
        }
        if (cur.Length > 0) list.Add(cur);
        return list;
    }

    /// <summary>按“日期 + 修订后缀”比较两个文件名，返回 &gt;0 表示 a 更新。</summary>
    public static int CompareVersions(string? a, string? b)
    {
        DateTime da, db;
        var okA = TryParseDate(a, out da);
        var okB = TryParseDate(b, out db);
        if (okA && okB)
        {
            var c = da.CompareTo(db);
            if (c != 0) return c;
        }
        var rc = CompareRevision(GetRevision(a), GetRevision(b));
        if (rc != 0) return rc;
        return string.CompareOrdinal(a, b);
    }

    /// <summary>candidate 是否比 reference 更新（同日比较修订后缀）。</summary>
    public static bool IsNewer(string? candidate, string? reference) => CompareVersions(candidate, reference) > 0;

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
        var c = CompareVersions(a.FileName, b.FileName);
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

    /// <summary>candidate 文件名是否比 reference 文件名旧（用于清理旧版本文件；支持跨年与同日修订后缀）。</summary>
    public static bool IsOlderThan(string? candidateFile, string? referenceFile)
    {
        DateTime cd, rd;
        if (TryParseDate(candidateFile, out cd) && TryParseDate(referenceFile, out rd))
        {
            if (IsCrossYearRollover(cd, rd)) return true;   // 候选是 12 月、参照是 1 月 → 候选是上一年的，更旧
            if (IsCrossYearRollover(rd, cd)) return false;  // 参照是 12 月、候选是 1 月 → 候选是下一年的，更新
        }
        return CompareVersions(candidateFile, referenceFile) < 0;
    }
}
