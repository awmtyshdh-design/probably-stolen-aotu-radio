using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AotuRadio
{
    /// <summary>
    /// 极简 JSON 解析器（只为本 mod 的 channels.json 服务）。
    /// 不用 UnityEngine.JsonUtility：0.46D 上它对这份 290 KB 的嵌套数组静默返回空对象
    /// （不抛异常，stations 直接是默认值），查不出原因；自己解析可离线单测，行为确定。
    /// </summary>
    public static class MiniJson
    {
        public static RadioLibrary ParseLibrary(string json)
        {
            object root = Parse(json);
            var lib = new RadioLibrary();
            var map = root as Dictionary<string, object>;
            if (map == null) return lib;

            lib.generated = Str(map, "generated");
            lib.source = Str(map, "source");

            var list = List(map, "stations");
            if (list == null) return lib;

            var stations = new List<Station>();
            for (int i = 0; i < list.Count; i++)
            {
                var sm = list[i] as Dictionary<string, object>;
                if (sm == null) continue;

                var st = new Station();
                st.id = (int)Num(sm, "id");
                st.name = Str(sm, "name");
                st.about = Str(sm, "about");
                st.cover = Str(sm, "cover");

                var eps = List(sm, "episodes");
                var arr = new List<Episode>();
                if (eps != null)
                {
                    for (int j = 0; j < eps.Count; j++)
                    {
                        var em = eps[j] as Dictionary<string, object>;
                        if (em == null) continue;
                        var ep = new Episode();
                        ep.t = Str(em, "t");
                        ep.d = Str(em, "d");
                        ep.s = (int)Num(em, "s");
                        ep.u = Str(em, "u");
                        ep.f = Str(em, "f");
                        ep.p = (long)Num(em, "p");
                        ep.vip = (int)Num(em, "vip");
                        arr.Add(ep);
                    }
                }
                st.episodes = arr.ToArray();
                stations.Add(st);
            }

            lib.stations = stations.ToArray();
            return lib;
        }

        static string Str(Dictionary<string, object> m, string key)
        {
            object v;
            if (!m.TryGetValue(key, out v) || v == null) return "";
            return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        static double Num(Dictionary<string, object> m, string key)
        {
            object v;
            if (!m.TryGetValue(key, out v) || v == null) return 0;
            if (v is double) return (double)v;
            double d;
            if (v is string && double.TryParse((string)v, NumberStyles.Any, CultureInfo.InvariantCulture, out d)) return d;
            return 0;
        }

        static List<object> List(Dictionary<string, object> m, string key)
        {
            object v;
            if (!m.TryGetValue(key, out v)) return null;
            return v as List<object>;
        }

        public static object Parse(string json)
        {
            int i = 0;
            object v = ParseValue(json, ref i);
            return v;
        }

        static void Ws(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r') { i++; continue; }
                break;
            }
        }

        static object ParseValue(string s, ref int i)
        {
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException("JSON 意外结束");

            char c = s[i];
            if (c == '{') return ParseObject(s, ref i);
            if (c == '[') return ParseArray(s, ref i);
            if (c == '"') return ParseString(s, ref i);
            if (c == 't' && i + 3 < s.Length && s.Substring(i, 4) == "true") { i += 4; return true; }
            if (c == 'f' && i + 4 < s.Length && s.Substring(i, 5) == "false") { i += 5; return false; }
            if (c == 'n' && i + 3 < s.Length && s.Substring(i, 4) == "null") { i += 4; return null; }
            return ParseNumber(s, ref i);
        }

        static Dictionary<string, object> ParseObject(string s, ref int i)
        {
            var map = new Dictionary<string, object>();
            i++; // {
            Ws(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return map; }

            while (i < s.Length)
            {
                Ws(s, ref i);
                string key = ParseString(s, ref i);
                Ws(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new FormatException("缺少冒号，位置 " + i);
                i++;
                object val = ParseValue(s, ref i);
                map[key] = val;
                Ws(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == '}') { i++; break; }
                throw new FormatException("对象解析异常，位置 " + i);
            }
            return map;
        }

        static List<object> ParseArray(string s, ref int i)
        {
            var list = new List<object>();
            i++; // [
            Ws(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return list; }

            while (i < s.Length)
            {
                object val = ParseValue(s, ref i);
                list.Add(val);
                Ws(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == ']') { i++; break; }
                throw new FormatException("数组解析异常，位置 " + i);
            }
            return list;
        }

        static string ParseString(string s, ref int i)
        {
            if (s[i] != '"') throw new FormatException("期望字符串，位置 " + i);
            i++;
            var sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }

                if (i >= s.Length) break;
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
                        if (i + 4 <= s.Length)
                        {
                            sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                            i += 4;
                        }
                        break;
                    default: sb.Append(e); break;
                }
            }
            throw new FormatException("字符串未闭合");
        }

        static double ParseNumber(string s, ref int i)
        {
            int start = i;
            while (i < s.Length)
            {
                char c = s[i];
                if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') { i++; continue; }
                break;
            }
            if (i == start) throw new FormatException("无法解析数字，位置 " + start);
            return double.Parse(s.Substring(start, i - start), NumberStyles.Any, CultureInfo.InvariantCulture);
        }
    }
}
