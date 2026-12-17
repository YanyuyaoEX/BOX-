using System.Globalization;
using System.Text;

namespace BoxLauncher.Helpers;

/// <summary>
/// 极简 JSON 解析/转义（零依赖，.NET Framework 4.8 没有 System.Text.Json）。
/// 解析结果：对象 → Dictionary&lt;string, object&gt;，数组 → List&lt;object&gt;，字符串 → string，
/// 整数 → long，小数 → double，布尔 → bool，null → null。
/// </summary>
public static class MiniJson
{
    public static object Parse(string json)
    {
        if (json == null) throw new FormatException("JSON 为空");
        var p = new Reader(json);
        var value = p.ReadValue();
        p.SkipWhite();
        if (!p.End) throw new FormatException("JSON 末尾有多余内容");
        return value;
    }

    /// <summary>把字符串安全地写成带引号的 JSON 字符串字面量。</summary>
    public static string Quote(string value)
    {
        if (value == null) return "null";
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private struct Reader
    {
        private readonly string _s;
        private int _i;

        public Reader(string s)
        {
            _s = s;
            _i = 0;
        }

        public bool End => _i >= _s.Length;

        public void SkipWhite()
        {
            while (_i < _s.Length && (_s[_i] == ' ' || _s[_i] == '\t' || _s[_i] == '\r' || _s[_i] == '\n')) _i++;
        }

        public object ReadValue()
        {
            SkipWhite();
            if (End) throw new FormatException("JSON 意外结束");
            var c = _s[_i];
            switch (c)
            {
                case '{': return ReadObject();
                case '[': return ReadArray();
                case '"': return ReadString();
                case 't':
                    Expect("true");
                    return true;
                case 'f':
                    Expect("false");
                    return false;
                case 'n':
                    Expect("null");
                    return null;
                default:
                    return ReadNumber();
            }
        }

        private void Expect(string word)
        {
            if (_i + word.Length > _s.Length || string.CompareOrdinal(_s, _i, word, 0, word.Length) != 0)
                throw new FormatException("JSON 字面量无法识别");
            _i += word.Length;
        }

        private Dictionary<string, object> ReadObject()
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            _i++; // {
            SkipWhite();
            if (!End && _s[_i] == '}')
            {
                _i++;
                return dict;
            }
            while (true)
            {
                SkipWhite();
                if (End || _s[_i] != '"') throw new FormatException("JSON 对象的键必须是字符串");
                var key = ReadString();
                SkipWhite();
                if (End || _s[_i] != ':') throw new FormatException("JSON 对象缺少冒号");
                _i++;
                dict[key] = ReadValue();
                SkipWhite();
                if (End) throw new FormatException("JSON 对象未闭合");
                if (_s[_i] == ',')
                {
                    _i++;
                    continue;
                }
                if (_s[_i] == '}')
                {
                    _i++;
                    return dict;
                }
                throw new FormatException("JSON 对象格式错误");
            }
        }

        private List<object> ReadArray()
        {
            var list = new List<object>();
            _i++; // [
            SkipWhite();
            if (!End && _s[_i] == ']')
            {
                _i++;
                return list;
            }
            while (true)
            {
                list.Add(ReadValue());
                SkipWhite();
                if (End) throw new FormatException("JSON 数组未闭合");
                if (_s[_i] == ',')
                {
                    _i++;
                    continue;
                }
                if (_s[_i] == ']')
                {
                    _i++;
                    return list;
                }
                throw new FormatException("JSON 数组格式错误");
            }
        }

        private string ReadString()
        {
            _i++; // opening quote
            var sb = new StringBuilder();
            while (true)
            {
                if (End) throw new FormatException("JSON 字符串未闭合");
                var c = _s[_i++];
                if (c == '"') return sb.ToString();
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                if (End) throw new FormatException("JSON 转义不完整");
                var e = _s[_i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (_i + 4 > _s.Length) throw new FormatException("JSON Unicode 转义不完整");
                        var hex = _s.Substring(_i, 4);
                        _i += 4;
                        sb.Append((char)Convert.ToInt32(hex, 16));
                        break;
                    default:
                        throw new FormatException("JSON 转义字符无法识别");
                }
            }
        }

        private object ReadNumber()
        {
            var start = _i;
            while (_i < _s.Length)
            {
                var c = _s[_i];
                if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') _i++;
                else break;
            }
            if (_i == start) throw new FormatException("JSON 值无法识别");
            var token = _s.Substring(start, _i - start);
            long l;
            if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out l)) return l;
            double d;
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
            throw new FormatException("JSON 数字无法识别");
        }
    }
}
