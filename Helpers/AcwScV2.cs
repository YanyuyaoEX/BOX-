using System.Text;
using System.Text.RegularExpressions;

namespace BoxLauncher.Helpers;

/// <summary>
/// 蓝奏云页面（含下载域名）会返回一段前端校验脚本：var arg1='...'，需按固定置换表和密钥
/// 计算出 acw_sc__v2 这个 cookie 后重新请求，才能拿到真正的页面内容。
/// 这里按公开的 acw_sc__v2 算法实现，并且仅在页面确实返回校验脚本时才触发。
/// </summary>
public static class AcwScV2
{
    // 置换表：把 arg1 的第 Pos[z] 个字符放到第 z 位
    private static readonly int[] Pos =
    {
        15, 35, 29, 24, 33, 16, 1, 38, 10, 9, 19, 31, 40, 27, 22, 23, 25, 13, 6, 11,
        39, 18, 20, 8, 14, 21, 32, 26, 2, 30, 7, 4, 17, 5, 3, 28, 34, 37, 12, 36,
    };

    private const string Key = "3000176000856006061501533003690027800375";

    private static readonly Regex Arg1Regex = new(
        @"arg1\s*=\s*['""]([0-9A-Fa-f]{16,128})['""]",
        RegexOptions.Compiled);

    /// <summary>判断响应是否为 acw_sc__v2 校验页，并取出 arg1。</summary>
    public static bool TryExtractArg1(string? html, out string arg1)
    {
        arg1 = "";
        if (string.IsNullOrEmpty(html)) return false;
        var m = Arg1Regex.Match(html);
        if (!m.Success) return false;
        arg1 = m.Groups[1].Value;
        return true;
    }

    /// <summary>由 arg1 计算 acw_sc__v2 的 cookie 值；失败时返回空字符串。</summary>
    public static string Compute(string arg1)
    {
        try
        {
            var q = new char[Pos.Length];
            for (var i = 0; i < q.Length; i++) q[i] = '0';
            for (int x = 0; x < arg1.Length; x++)
            {
                char ch = arg1[x];
                for (int z = 0; z < Pos.Length; z++)
                {
                    if (Pos[z] == x + 1) q[z] = ch;
                }
            }

            var u = new string(q);
            var len = Math.Min(u.Length, Key.Length);
            var sb = new StringBuilder(len / 2);
            for (int i = 0; i + 1 < len; i += 2)
            {
                var a = Convert.ToInt32(u.Substring(i, 2), 16);
                var b = Convert.ToInt32(Key.Substring(i, 2), 16);
                sb.Append((a ^ b).ToString("x2"));
            }
            return sb.ToString();
        }
        catch
        {
            return "";
        }
    }
}
