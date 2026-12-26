using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace DevBridge.Core
{
    /// <summary>
    /// Hardened zero-dependency JSON parser and serializer for DevBridge HTTP payloads.
    /// Guards against malformed token infinite loops, deep nesting crashes, and reference cycles.
    /// </summary>
    public static class MiniJson
    {
        public const int MaxDepth = 32;

        private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();

            public new bool Equals(object x, object y) => ReferenceEquals(x, y);

            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        public static Dictionary<string, object> ParseObject(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            }

            object val = Parse(json);
            if (val == null)
            {
                return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            }
            if (val is Dictionary<string, object> dict)
            {
                return dict;
            }
            throw new FormatException("Expected top-level JSON object.");
        }

        public static object Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            int idx = 0;
            object val = ParseValue(json, ref idx, 0);
            SkipWs(json, ref idx);
            if (idx != json.Length)
            {
                throw new FormatException($"Unexpected trailing character '{json[idx]}' at index {idx}.");
            }
            return val;
        }

        public static string Stringify(object obj, int initialCapacity = 256)
        {
            if (initialCapacity < 64) initialCapacity = 64;
            StringBuilder sb = new StringBuilder(initialCapacity);
            HashSet<object> activeContainers = new HashSet<object>(ReferenceEqualityComparer.Instance);
            WriteValue(sb, obj, 0, activeContainers);
            return sb.ToString();
        }

        public static string GetString(Dictionary<string, object> dict, string key, string fallback = "")
        {
            if (dict != null && dict.TryGetValue(key, out object v) && v != null)
            {
                return Convert.ToString(v, CultureInfo.InvariantCulture) ?? fallback;
            }
            return fallback;
        }

        public static bool TryGetDouble(Dictionary<string, object> dict, string key, out double val)
        {
            val = 0.0;
            if (dict == null || !dict.TryGetValue(key, out object v) || v == null)
            {
                return false;
            }
            if (v is double d) { val = d; return !double.IsNaN(val) && !double.IsInfinity(val); }
            if (v is float f) { val = f; return !double.IsNaN(val) && !double.IsInfinity(val); }
            if (v is long l) { val = l; return true; }
            if (v is int i) { val = i; return true; }
            if (v is uint ui) { val = ui; return true; }
            if (v is ulong ul) { val = ul; return true; }
            if (v is decimal m) { val = (double)m; return true; }
            string s = Convert.ToString(v, CultureInfo.InvariantCulture);
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val))
            {
                return !double.IsNaN(val) && !double.IsInfinity(val);
            }
            return false;
        }

        public static int GetInt(Dictionary<string, object> dict, string key, int fallback)
        {
            if (!TryGetDouble(dict, key, out double d))
            {
                return fallback;
            }
            double rounded = Math.Round(d);
            if (rounded < int.MinValue || rounded > int.MaxValue)
            {
                throw new OverflowException($"Integer parameter '{key}' is out of Int32 range.");
            }
            return (int)rounded;
        }

        public static long GetLong(Dictionary<string, object> dict, string key, long fallback)
        {
            if (dict != null && dict.TryGetValue(key, out object v) && v != null)
            {
                if (v is long l) return l;
                if (v is int i) return i;
                if (v is string s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                {
                    return parsed;
                }
            }
            if (!TryGetDouble(dict, key, out double d))
            {
                return fallback;
            }
            double rounded = Math.Round(d);
            if (rounded < long.MinValue || rounded > long.MaxValue)
            {
                throw new OverflowException($"Integer parameter '{key}' is out of Int64 range.");
            }
            return (long)rounded;
        }

        public static bool GetBool(Dictionary<string, object> dict, string key, bool fallback)
        {
            if (dict != null && dict.TryGetValue(key, out object v) && v != null)
            {
                if (v is bool b) return b;
                if (bool.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out bool parsed)) return parsed;
            }
            return fallback;
        }

        public static List<string> GetStringList(Dictionary<string, object> dict, string key)
        {
            if (dict != null && dict.TryGetValue(key, out object v) && v is List<object> list)
            {
                List<string> result = new List<string>(list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] != null)
                    {
                        result.Add(Convert.ToString(list[i], CultureInfo.InvariantCulture));
                    }
                }
                return result;
            }
            return null;
        }

        public static List<Dictionary<string, object>> GetObjectList(Dictionary<string, object> dict, string key)
        {
            if (dict != null && dict.TryGetValue(key, out object v) && v is List<object> list)
            {
                List<Dictionary<string, object>> result = new List<Dictionary<string, object>>(list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is Dictionary<string, object> item)
                    {
                        result.Add(item);
                    }
                    else
                    {
                        throw new FormatException($"Expected object element in array '{key}' at index {i}.");
                    }
                }
                return result;
            }
            return null;
        }

        public static Dictionary<string, object> GetObject(Dictionary<string, object> dict, string key)
        {
            if (dict != null && dict.TryGetValue(key, out object v) && v is Dictionary<string, object> child)
            {
                return child;
            }
            return null;
        }

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                {
                    i++;
                }
                else
                {
                    break;
                }
            }
        }

        private static object ParseValue(string s, ref int i, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new FormatException($"JSON nesting depth exceeded maximum of {MaxDepth}.");
            }
            SkipWs(s, ref i);
            if (i >= s.Length)
            {
                throw new FormatException($"Unexpected end of JSON input at index {i}.");
            }

            char c = s[i];
            if (c == '{') return ParseObj(s, ref i, depth + 1);
            if (c == '[') return ParseArr(s, ref i, depth + 1);
            if (c == '"') return ParseStr(s, ref i);
            if (c == 't' && MatchLiteral(s, ref i, "true")) return true;
            if (c == 'f' && MatchLiteral(s, ref i, "false")) return false;
            if (c == 'n' && MatchLiteral(s, ref i, "null")) return null;
            if (c == '-' || (c >= '0' && c <= '9')) return ParseNum(s, ref i);

            throw new FormatException($"Unexpected token '{c}' at index {i}.");
        }

        private static bool MatchLiteral(string s, ref int i, string literal)
        {
            if (i + literal.Length > s.Length) return false;
            for (int k = 0; k < literal.Length; k++)
            {
                if (s[i + k] != literal[k]) return false;
            }
            i += literal.Length;
            return true;
        }

        private static Dictionary<string, object> ParseObj(string s, ref int i, int depth)
        {
            Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            i++; // '{'
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == '}')
            {
                i++;
                return map;
            }

            while (i < s.Length)
            {
                int iterStart = i;
                SkipWs(s, ref i);
                if (i >= s.Length || s[i] != '"')
                {
                    throw new FormatException($"Expected quoted object key at index {i}.");
                }
                string key = ParseStr(s, ref i);
                SkipWs(s, ref i);
                if (i >= s.Length || s[i] != ':')
                {
                    throw new FormatException($"Expected ':' after object key '{key}' at index {i}.");
                }
                i++; // ':'
                object val = ParseValue(s, ref i, depth);
                map[key] = val;

                SkipWs(s, ref i);
                if (i >= s.Length)
                {
                    throw new FormatException($"Unterminated JSON object at index {i}.");
                }
                if (s[i] == ',')
                {
                    i++;
                    SkipWs(s, ref i);
                    if (i >= s.Length || s[i] == '}')
                    {
                        throw new FormatException($"Trailing comma or EOF in JSON object at index {i}.");
                    }
                }
                else if (s[i] == '}')
                {
                    i++;
                    return map;
                }
                else
                {
                    throw new FormatException($"Expected ',' or '}}' in JSON object at index {i}, got '{s[i]}'.");
                }

                if (i <= iterStart)
                {
                    throw new FormatException($"Parser failed to advance at index {i}.");
                }
            }

            throw new FormatException("Unterminated JSON object.");
        }

        private static List<object> ParseArr(string s, ref int i, int depth)
        {
            List<object> list = new List<object>();
            i++; // '['
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ']')
            {
                i++;
                return list;
            }

            while (i < s.Length)
            {
                int iterStart = i;
                list.Add(ParseValue(s, ref i, depth));
                SkipWs(s, ref i);
                if (i >= s.Length)
                {
                    throw new FormatException($"Unterminated JSON array at index {i}.");
                }
                if (s[i] == ',')
                {
                    i++;
                    SkipWs(s, ref i);
                    if (i >= s.Length || s[i] == ']')
                    {
                        throw new FormatException($"Trailing comma or EOF in JSON array at index {i}.");
                    }
                }
                else if (s[i] == ']')
                {
                    i++;
                    return list;
                }
                else
                {
                    throw new FormatException($"Expected ',' or ']' in JSON array at index {i}, got '{s[i]}'.");
                }

                if (i <= iterStart)
                {
                    throw new FormatException($"Parser failed to advance at index {i}.");
                }
            }

            throw new FormatException("Unterminated JSON array.");
        }

        private static string ParseStr(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != '"')
            {
                throw new FormatException($"Expected '\"' at index {i}.");
            }
            i++;
            StringBuilder sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"')
                {
                    return sb.ToString();
                }
                if (c < 0x20)
                {
                    throw new FormatException($"Unescaped control character in JSON string at index {i - 1}.");
                }
                if (c == '\\')
                {
                    if (i >= s.Length)
                    {
                        throw new FormatException("Unterminated escape sequence in JSON string.");
                    }
                    char e = s[i++];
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
                            if (i + 4 > s.Length || !int.TryParse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp))
                            {
                                throw new FormatException($"Invalid \\u escape at index {i}.");
                            }
                            sb.Append((char)cp);
                            i += 4;
                            break;
                        default:
                            throw new FormatException($"Invalid escape character '\\{e}' at index {i - 1}.");
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            throw new FormatException("Unterminated JSON string.");
        }

        private static double ParseNum(string s, ref int i)
        {
            int start = i;
            if (i < s.Length && s[i] == '-') i++;
            if (i >= s.Length || s[i] < '0' || s[i] > '9')
            {
                throw new FormatException($"Invalid JSON number at index {start}.");
            }
            if (s[i] == '0')
            {
                i++;
                if (i < s.Length && s[i] >= '0' && s[i] <= '9')
                {
                    throw new FormatException($"Leading zero in JSON number at index {start}.");
                }
            }
            else
            {
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
            }

            if (i < s.Length && s[i] == '.')
            {
                i++;
                int fracStart = i;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                if (i == fracStart)
                {
                    throw new FormatException($"Invalid fractional part in JSON number at index {start}.");
                }
            }

            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                i++;
                if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                int expStart = i;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                if (i == expStart)
                {
                    throw new FormatException($"Invalid exponent in JSON number at index {start}.");
                }
            }

            string sub = s.Substring(start, i - start);
            if (!double.TryParse(sub, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                || double.IsNaN(d) || double.IsInfinity(d))
            {
                throw new FormatException($"Invalid JSON number '{sub}' at index {start}.");
            }
            return d;
        }

        private static void WriteValue(StringBuilder sb, object v, int depth, HashSet<object> activeContainers)
        {
            if (v == null) { sb.Append("null"); return; }
            if (v is bool b) { sb.Append(b ? "true" : "false"); return; }
            if (v is string s) { WriteStr(sb, s); return; }
            if (v is int i) { sb.Append(i.ToString(CultureInfo.InvariantCulture)); return; }
            if (v is long l) { sb.Append(l.ToString(CultureInfo.InvariantCulture)); return; }
            if (v is uint ui) { sb.Append(ui.ToString(CultureInfo.InvariantCulture)); return; }
            if (v is ulong ul) { sb.Append(ul.ToString(CultureInfo.InvariantCulture)); return; }
            if (v is short sh) { sb.Append(sh.ToString(CultureInfo.InvariantCulture)); return; }
            if (v is ushort ush) { sb.Append(ush.ToString(CultureInfo.InvariantCulture)); return; }
            if (v is byte by) { sb.Append(by.ToString(CultureInfo.InvariantCulture)); return; }
            if (v is sbyte sby) { sb.Append(sby.ToString(CultureInfo.InvariantCulture)); return; }
            if (v is decimal m) { sb.Append(m.ToString(CultureInfo.InvariantCulture)); return; }
            if (v is float f)
            {
                if (float.IsNaN(f) || float.IsInfinity(f)) { sb.Append("null"); return; }
                sb.Append(f.ToString("G9", CultureInfo.InvariantCulture));
                return;
            }
            if (v is double d)
            {
                if (double.IsNaN(d) || double.IsInfinity(d)) { sb.Append("null"); return; }
                sb.Append(d.ToString("G17", CultureInfo.InvariantCulture));
                return;
            }

            if (depth >= MaxDepth)
            {
                throw new InvalidOperationException($"JSON serialization depth exceeded maximum of {MaxDepth}.");
            }

            if (v is IDictionary dict)
            {
                if (!activeContainers.Add(dict))
                {
                    throw new InvalidOperationException("Cyclic dictionary detected during JSON serialization.");
                }
                try
                {
                    sb.Append('{');
                    bool first = true;
                    foreach (DictionaryEntry e in dict)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteStr(sb, Convert.ToString(e.Key, CultureInfo.InvariantCulture) ?? string.Empty);
                        sb.Append(':');
                        WriteValue(sb, e.Value, depth + 1, activeContainers);
                    }
                    sb.Append('}');
                }
                finally
                {
                    activeContainers.Remove(dict);
                }
                return;
            }

            if (v is IEnumerable list)
            {
                if (!activeContainers.Add(list))
                {
                    throw new InvalidOperationException("Cyclic collection detected during JSON serialization.");
                }
                try
                {
                    sb.Append('[');
                    bool first = true;
                    foreach (object item in list)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteValue(sb, item, depth + 1, activeContainers);
                    }
                    sb.Append(']');
                }
                finally
                {
                    activeContainers.Remove(list);
                }
                return;
            }

            WriteStr(sb, Convert.ToString(v, CultureInfo.InvariantCulture) ?? string.Empty);
        }

        private static void WriteStr(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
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
                        if (c < 0x20)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
