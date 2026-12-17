using System.Text.RegularExpressions;

namespace BoxLauncher.Helpers;

/// <summary>
/// 从蓝奏云页面内嵌的 JS 片段中提取两类信息（不执行任何脚本，只做文本解析）：
/// 1) 简单的变量赋值 var x = '...' / var x = 1；
/// 2) $.ajax({ url: '...', data: { ... } }) 里的请求地址和表单参数（参数值可以是字面量，也可以引用前面的变量）。
/// 设计上对页面小幅改版（空格、换行、引号风格、参数顺序）保持容忍。
/// </summary>
public static class JsPageParser
{
    // 变量赋值：只取“第一次出现”的值，避免被条件分支里的同名变量（如 if(...){ var kdns = 0; }）覆盖
    private static readonly Regex AssignRegex = new(
        @"(?<![.\w$])(?:var|let|const)?\s*([A-Za-z_$][\w$]*)\s*=\s*(?:'([^']*)'|""([^""]*)""|([A-Za-z_$][\w$]*|-?\d+))\s*[;,)]",
        RegexOptions.Compiled);

    private static readonly Regex EntryRegex = new(
        @"(['""]?)([A-Za-z_$][\w$]*)\1\s*:\s*(?:'([^']*)'|""([^""]*)""|([A-Za-z_$][\w$]*)|(-?\d+))",
        RegexOptions.Compiled);

    /// <summary>收集页面里简单的 JS 变量赋值（同名变量保留第一次出现的值）。</summary>
    public static Dictionary<string, string> CollectAssignments(string? html)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(html)) return dict;
        foreach (Match m in AssignRegex.Matches(html))
        {
            var name = m.Groups[1].Value;
            if (dict.ContainsKey(name)) continue;
            string value;
            if (m.Groups[2].Success) value = m.Groups[2].Value;
            else if (m.Groups[3].Success) value = m.Groups[3].Value;
            else value = m.Groups[4].Value;
            dict[name] = value;
        }
        return dict;
    }

    /// <summary>
    /// 查找包含指定关键字的 ajax 调用：返回请求地址（页面内的相对/绝对地址）与解析后的 data 参数表。
    /// 多个关键字按传入顺序优先匹配。
    /// </summary>
    public static (string Url, Dictionary<string, string> Data)? FindAjaxCall(string? html, params string[] urlKeywords)
    {
        if (string.IsNullOrEmpty(html) || urlKeywords == null || urlKeywords.Length == 0) return null;
        var vars = CollectAssignments(html);

        foreach (var kw in urlKeywords)
        {
            if (string.IsNullOrEmpty(kw)) continue;
            var urlPattern = @"url\s*:\s*['""]([^'""]*" + Regex.Escape(kw) + @"[^'""]*)['""]";
            var urlMatch = Regex.Match(html, urlPattern);
            if (!urlMatch.Success) continue;

            var from = urlMatch.Index + urlMatch.Length;
            var windowLen = Math.Min(2000, html.Length - from);
            if (windowLen <= 0) continue;
            var window = html.Substring(from, windowLen);

            var dataMatch = Regex.Match(window, @"data\s*:\s*\{");
            if (!dataMatch.Success) continue;

            var braceStart = from + dataMatch.Index + dataMatch.Length - 1;
            var block = ExtractBraceBlock(html, braceStart);
            if (block == null) continue;

            var data = ParseObjectLiteral(block, vars);
            var url = urlMatch.Groups[1].Value.Trim();
            if (url.Length == 0 || data.Count == 0) continue;
            return (url, data);
        }
        return null;
    }

    /// <summary>从 openBraceIndex 处的 { 开始找到配对的 }，返回中间内容（跳过引号内的括号）。</summary>
    private static string? ExtractBraceBlock(string html, int openBraceIndex)
    {
        var depth = 0;
        var quote = '\0';
        for (int i = openBraceIndex; i < html.Length; i++)
        {
            var c = html[i];
            if (quote != '\0')
            {
                if (c == '\\') { i++; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c == '\'' || c == '"') { quote = c; continue; }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return html.Substring(openBraceIndex + 1, i - openBraceIndex - 1);
            }
        }
        return null;
    }

    /// <summary>解析 { 'k': 'v', 'k2': 1, 'k3': 变量名 } 形式的对象字面量，标识符按变量表求值，求值失败的项跳过。</summary>
    private static Dictionary<string, string> ParseObjectLiteral(string body, Dictionary<string, string> vars)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in EntryRegex.Matches(body))
        {
            var key = m.Groups[2].Value;
            string? value = null;
            if (m.Groups[3].Success) value = m.Groups[3].Value;
            else if (m.Groups[4].Success) value = m.Groups[4].Value;
            else if (m.Groups[6].Success) value = m.Groups[6].Value;
            else if (m.Groups[5].Success && vars.TryGetValue(m.Groups[5].Value, out var v)) value = v;

            if (value != null) data[key] = value;
        }
        return data;
    }
}
