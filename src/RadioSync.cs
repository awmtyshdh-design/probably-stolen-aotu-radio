using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace AotuRadio
{
    /// <summary>
    /// 运行时同步节目表：直接打官方 itemsByCast 接口（和 App 同一套 header），
    /// 把每档最新一期列表拉回来覆盖内存数据，再写一份 ModData 缓存。
    /// 下次启动先读缓存（比 DLL 内嵌的静态快照新），没网也不丢。
    ///
    /// 网络走 UnityWebRequest + ModHelper 协程：
    ///   - 不阻塞主线程（SendWebRequest 是异步的）；
    ///   - 不用 new Thread —— 那个在「Capabilities」里算 threads，
    ///     属于被废弃的能力（新版本游戏会直接拒绝加载）。
    /// </summary>
    public static class RadioSync
    {
        public const string ApiUrl = "https://api.aotuyuzhou.com/api/v1.broadcast_api/itemsByCast";
        public const string CacheFile = "channels.cache.json";
        const string ApiAgent = "android";
        const string ApiVersion = "1.7.47";

        static bool running;
        static int doneCount;
        static int totalCount;
        static bool finished;
        static string lastMessage = "";
        static string lastError = "";
        static Dictionary<int, Episode[]> fresh;

        /// <summary>正在跑同步（按钮据此显示进度）。</summary>
        public static bool Running { get { return running; } }
        public static string Message { get { return lastMessage; } }

        public static string ButtonLabel()
        {
            if (running) return "同步中 " + doneCount + "/" + totalCount;
            return "刷新节目表";
        }

        // ---------------------------------------------------------------- 对外入口

        public static void Start(AotuRadioMod mod)
        {
            if (running) return;
            if (mod == null || mod.Library == null || mod.Library.stations == null) return;

            int n = mod.Library.stations.Length;
            if (n == 0) return;

            var ids = new int[n];
            for (int i = 0; i < n; i++) ids[i] = mod.Library.stations[i].id;

            totalCount = n;
            doneCount = 0;
            finished = false;
            fresh = null;
            lastError = "";
            lastMessage = "同步中";
            running = true;

            mod.Log.Log("节目表同步：开始（" + n + " 档）");
            try { ModHelper.StartCoroutine(AotuRadioMod.ModId, Work(ids)); }
            catch (Exception e)
            {
                running = false;
                finished = true;
                lastError = e.Message;
                lastMessage = "同步失败";
                mod.Log.Warning("同步启动失败: " + e.Message);
            }
        }

        /// <summary>主线程每帧调用；拿到结果就应用并返回 true（调用方负责重建窗口）。</summary>
        public static bool Pump(AotuRadioMod mod)
        {
            if (!finished) return false;

            finished = false;
            bool changed = false;

            if (fresh != null && fresh.Count > 0 && mod != null && mod.Library != null
                && mod.Library.stations != null)
            {
                RadioLibrary lib = mod.Library;
                int applied = 0;

                for (int i = 0; i < lib.stations.Length; i++)
                {
                    Station st = lib.stations[i];
                    if (st == null) continue;

                    Episode[] eps;
                    if (!fresh.TryGetValue(st.id, out eps) || eps == null || eps.Length == 0) continue;

                    // 这一档正在播：按音频地址把播放器的 index 重新对上新数组，别让高亮跳到别的期
                    if (mod.Player != null && mod.Player.Station == st && mod.Player.Index >= 0
                        && st.episodes != null && mod.Player.Index < st.episodes.Length)
                    {
                        string url = st.episodes[mod.Player.Index].u;
                        for (int k = 0; k < eps.Length; k++)
                        {
                            if (eps[k] != null && eps[k].u == url) { mod.Player.Retarget(k); break; }
                        }
                    }

                    st.episodes = eps;
                    applied++;
                    changed = true;
                }

                if (changed)
                {
                    lastMessage = "已更新 " + applied + " 档";
                    SaveCache(mod, lib);
                }
            }

            fresh = null;

            if (lastMessage.Length == 0) lastMessage = "同步失败";
            mod.Log.Log("节目表同步：" + lastMessage
                + (lastError.Length > 0 ? "；失败 " + lastError : ""));

            return changed;
        }

        // ---------------------------------------------------------------- 协程

        static IEnumerator Work(int[] ids)
        {
            var res = new Dictionary<int, Episode[]>(ids.Length);
            var fails = new StringBuilder();
            int ok = 0;

            for (int i = 0; i < ids.Length; i++)
            {
                yield return FetchOne(ids[i], res, fails, ok);
                ok = res.Count;
                doneCount = i + 1;
            }

            fresh = res;
            lastMessage = ok == ids.Length ? "已更新 " + ok + " 档" : "部分更新 " + ok + "/" + ids.Length;
            if (fails.Length > 0) lastError = fails.ToString();
            if (ok == 0) lastMessage = "同步失败";

            running = false;
            finished = true;
        }

        static IEnumerator FetchOne(int castId, Dictionary<int, Episode[]> res, StringBuilder fails, int okBefore)
        {
            byte[] payload = Encoding.UTF8.GetBytes("cast_id=" + castId.ToString(CultureInfo.InvariantCulture));

            var www = new UnityWebRequest(ApiUrl, "POST");
            www.uploadHandler = new UploadHandlerRaw(payload);
            www.downloadHandler = new DownloadHandlerBuffer();
            www.SetRequestHeader("Content-Type", "application/x-www-form-urlencoded");
            www.SetRequestHeader("agent", ApiAgent);
            www.SetRequestHeader("version", ApiVersion);
            // 接口会把 Unity 默认的 UA 当爬虫挡掉（UnityPlayer/... 直接 403），换成 App 的
            www.SetRequestHeader("User-Agent", "okhttp/4.9.0");
            www.timeout = 20;

            yield return www.SendWebRequest();

            string err = null;
            Episode[] eps = null;

            if (www.result != UnityWebRequest.Result.Success)
            {
                err = www.error;
            }
            else
            {
                try { eps = ParseItems(www.downloadHandler.text); }
                catch (Exception e) { err = e.Message; }
            }

            www.Dispose();

            if (err != null)
            {
                if (fails.Length > 0) fails.Append(", ");
                fails.Append(castId).Append(':').Append(err);
            }
            else if (eps != null && eps.Length > 0)
            {
                res[castId] = eps;
            }
        }

        static Episode[] ParseItems(string json)
        {
            object root = MiniJson.Parse(json);
            var m = root as Dictionary<string, object>;
            if (m == null) throw new FormatException("响应不是 JSON 对象");

            var data = Get(m, "data") as Dictionary<string, object>;
            if (data == null) throw new FormatException("响应缺少 data");

            var items = Get(data, "items") as Dictionary<string, object>;
            if (items == null) throw new FormatException("响应缺少 items");

            var arr = Get(items, "data") as List<object>;
            if (arr == null) throw new FormatException("响应缺少节目数组");

            var list = new List<Episode>(arr.Count);
            for (int i = 0; i < arr.Count; i++)
            {
                var it = arr[i] as Dictionary<string, object>;
                if (it == null) continue;
                if (ToLong(it, "is_vip") == 1) continue;          // VIP 一律不要

                string url = ToStr(it, "play_url");
                if (string.IsNullOrEmpty(url)) continue;

                var ep = new Episode();
                ep.t = ToStr(it, "name");
                ep.d = StampToDate(ToLong(it, "createtime"));
                ep.s = (int)ToLong(it, "time");
                ep.u = url;
                ep.f = url.IndexOf(".mp3", StringComparison.OrdinalIgnoreCase) >= 0 ? "mp3" : "m4a";
                ep.p = ToLong(it, "play_count");
                ep.vip = 0;
                list.Add(ep);
            }
            return list.ToArray();
        }

        static object Get(Dictionary<string, object> m, string key)
        {
            object v;
            return m.TryGetValue(key, out v) ? v : null;
        }

        static string ToStr(Dictionary<string, object> m, string key)
        {
            object v = Get(m, key);
            if (v == null) return "";
            return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        static long ToLong(Dictionary<string, object> m, string key)
        {
            object v = Get(m, key);
            if (v == null) return 0;
            if (v is double) return (long)(double)v;
            if (v is bool) return (bool)v ? 1 : 0;
            long n;
            if (v is string && long.TryParse((string)v, NumberStyles.Any, CultureInfo.InvariantCulture, out n)) return n;
            return 0;
        }

        static string StampToDate(long sec)
        {
            if (sec <= 0) return "";
            var t = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(sec).ToLocalTime();
            return t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        // ---------------------------------------------------------------- 缓存

        public static void SaveCache(AotuRadioMod mod, RadioLibrary lib)
        {
            try
            {
                string json = Serialize(lib);
                ModHelper.WriteModDataFileText(AotuRadioMod.ModId, CacheFile, json);
                mod.Log.Log("节目表缓存已写入（" + json.Length + " 字符）");
            }
            catch (Exception e)
            {
                mod.Log.Warning("节目表缓存写入失败: " + e.Message);
            }
        }

        /// <summary>Ticker 首帧调用（OnEnable 里 ModHelper 还查不到自己）。有缓存就覆盖内嵌快照的期数。</summary>
        public static bool TryLoadCache(AotuRadioMod mod)
        {
            try
            {
                if (!ModHelper.ModDataFileExists(AotuRadioMod.ModId, CacheFile)) return false;

                string json = ModHelper.ReadModDataFileText(AotuRadioMod.ModId, CacheFile);
                if (string.IsNullOrEmpty(json)) return false;

                RadioLibrary cached = MiniJson.ParseLibrary(json);
                if (cached == null || cached.stations == null || cached.stations.Length == 0) return false;

                // 只取期数；电台名称/封面仍用 DLL 内嵌的（封面资源按 id 打包）
                if (mod.Library == null || mod.Library.stations == null) return false;

                int used = 0;
                for (int i = 0; i < mod.Library.stations.Length; i++)
                {
                    Station cur = mod.Library.stations[i];
                    if (cur == null) continue;

                    for (int j = 0; j < cached.stations.Length; j++)
                    {
                        Station c = cached.stations[j];
                        if (c == null || c.id != cur.id || c.episodes == null || c.episodes.Length == 0) continue;
                        cur.episodes = c.episodes;
                        used++;
                        break;
                    }
                }

                int episodes = 0;
                for (int i = 0; i < mod.Library.stations.Length; i++)
                {
                    Station s = mod.Library.stations[i];
                    if (s != null && s.episodes != null) episodes += s.episodes.Length;
                }

                mod.Log.Log("节目表缓存：应用 " + used + " 档 / " + episodes + " 期（抓取于 "
                    + (cached.generated ?? "?") + "）");
                return used > 0;
            }
            catch (Exception e)
            {
                mod.Log.Warning("节目表缓存读取失败: " + e.Message);
                return false;
            }
        }

        public static string Serialize(RadioLibrary lib)
        {
            var sb = new StringBuilder(340000);
            sb.Append("{\"generated\":\"")
              .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
              .Append("\",\"source\":\"aotu-sync\",\"stations\":[");

            if (lib != null && lib.stations != null)
            {
                for (int i = 0; i < lib.stations.Length; i++)
                {
                    Station st = lib.stations[i];
                    if (st == null) continue;
                    if (i > 0) sb.Append(',');

                    sb.Append("{\"id\":").Append(st.id.ToString(CultureInfo.InvariantCulture)).Append(",\"name\":");
                    Esc(sb, st.name);
                    sb.Append(",\"about\":");
                    Esc(sb, st.about);
                    sb.Append(",\"cover\":");
                    Esc(sb, st.cover);
                    sb.Append(",\"episodes\":[");

                    if (st.episodes != null)
                    {
                        for (int j = 0; j < st.episodes.Length; j++)
                        {
                            Episode ep = st.episodes[j];
                            if (ep == null) continue;
                            if (j > 0) sb.Append(',');

                            sb.Append("{\"t\":");
                            Esc(sb, ep.t);
                            sb.Append(",\"d\":");
                            Esc(sb, ep.d);
                            sb.Append(",\"s\":").Append(ep.s.ToString(CultureInfo.InvariantCulture));
                            sb.Append(",\"u\":");
                            Esc(sb, ep.u);
                            sb.Append(",\"f\":");
                            Esc(sb, ep.f);
                            sb.Append(",\"p\":").Append(ep.p.ToString(CultureInfo.InvariantCulture));
                            sb.Append(",\"vip\":").Append(ep.vip.ToString(CultureInfo.InvariantCulture));
                            sb.Append('}');
                        }
                    }

                    sb.Append("]}");
                }
            }

            sb.Append("]}");
            return sb.ToString();
        }

        static void Esc(StringBuilder sb, string s)
        {
            sb.Append('"');
            if (s != null)
            {
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c == '"') sb.Append("\\\"");
                    else if (c == '\\') sb.Append("\\\\");
                    else if (c == '\n') sb.Append("\\n");
                    else if (c == '\r') sb.Append("\\r");
                    else if (c == '\t') sb.Append("\\t");
                    else if (c < ' ') sb.Append(' ');
                    else sb.Append(c);
                }
            }
            sb.Append('"');
        }
    }
}
