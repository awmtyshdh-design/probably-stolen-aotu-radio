using System;
using System.Collections;
using UnityEngine;

namespace AotuRadio
{
    /// <summary>模组入口：读节目表、拉起播放器与每帧 ticker、注册快捷键与 F9 调试按钮。</summary>
    public class AotuRadioMod : IMod
    {
        public const string ModId = "aotu_radio";

        internal static AotuRadioMod Instance;

        internal ModLog Log;
        internal ModManifest Manifest;
        internal RadioLibrary Library;
        internal RadioPlayer Player;
        internal KeyCode Hotkey = KeyCode.F7;

        const string PrefHotkey = "aotu_radio.hotkey";
        const string PrefVolume = "aotu_radio.volume";
        const string PrefCache = "aotu_radio.cache";

        public void Init(ModManifest manifest)
        {
            Instance = this;
            Manifest = manifest;
            Log = new ModLog(manifest);
        }

        public void OnEnable()
        {
            try
            {
                LoadLibrary();
            }
            catch (Exception e)
            {
                Log.Error("节目表载入失败: " + e);
                if (Library == null) Library = new RadioLibrary();
            }

            try
            {
                bool cache = PlayerPrefs.GetInt(PrefCache, 1) == 1;
                Player = new RadioPlayer(Log, PlayerPrefs.GetFloat(PrefVolume, 0.7f), cache);

                RadioTicker.Create(this);
                RegisterOptions();

                Log.Log("深空电台就绪，快捷键 " + Hotkey);
            }
            catch (Exception e)
            {
                Log.Error("初始化失败: " + e);
            }

            try
            {
                if (ModHelper.ModDataFileExists(ModId, SelfTestFlag))
                    Log.Log("自检: flag 存在（等 Ticker 第一帧启动）");
            }
            catch (Exception) { }
        }

        /// <summary>由 Ticker 第一帧调用（此时 mod 已登记，ModHelper 才可用）。</summary>
        internal void MaybeSelfTest()
        {
            try
            {
                if (!ModHelper.ModDataFileExists(ModId, SelfTestFlag)) return;
                Log.Log("自检: 发现 flag，启动");
                ModHelper.StartCoroutine(ModId, SelfTest());
            }
            catch (Exception e) { Log.Warning("自检启动失败: " + e.Message); }
        }

        /// <summary>由 Ticker 第一帧调用：ModData 里如果有同步缓存，优先用它（比 DLL 内嵌快照新）。</summary>
        internal void MaybeLoadCache()
        {
            try { RadioSync.TryLoadCache(this); }
            catch (Exception e) { Log.Warning("节目表缓存加载失败: " + e.Message); }
        }

        /// <summary>调试入口：ModData 里放个 sync.flag 就在启动后跑一次同步（和点「刷新节目表」等价）。</summary>
        internal void MaybeSyncOnce()
        {
            try
            {
                if (!ModHelper.ModDataFileExists(ModId, "sync.flag")) return;
                ModHelper.DeleteModDataFile(ModId, "sync.flag");
                Log.Log("自检: 发现 sync.flag，启动节目表同步");
                RadioSync.Start(this);
            }
            catch (Exception e) { Log.Warning("同步启动失败: " + e.Message); }
        }

        /// <summary>
        /// 续播：上次听到的那一期（按音频地址在节目表里找，期数变了也不会错位），
        /// 打开电台窗口时调用一次，直接从那一段接着放。已经听过结尾的会从头开始。
        /// </summary>
        internal bool TryResume(out int stationIdx, out int episodeIdx)
        {
            stationIdx = -1;
            episodeIdx = -1;
            try
            {
                if (Player == null || Player.State != RadioPlayer.Stage.Idle) return false;

                RadioPlayer.ResumePoint rp = RadioPlayer.LoadResume();
                if (rp == null || string.IsNullOrEmpty(rp.url)) return false;

                if (Library == null || Library.stations == null) return false;

                for (int i = 0; i < Library.stations.Length; i++)
                {
                    Station st = Library.stations[i];
                    if (st == null || st.episodes == null) continue;

                    for (int j = 0; j < st.episodes.Length; j++)
                    {
                        Episode ep = st.episodes[j];
                        if (ep == null || ep.u != rp.url) continue;

                        Log.Log("续播: " + rp.title + " 从 " + ((int)rp.pos) + "s 继续（上次 " + rp.at + "）");
                        Player.Play(st, j, rp.pos);
                        stationIdx = i;
                        episodeIdx = j;
                        return true;
                    }
                }

                Log.Log("续播: 上次那期不在当前节目表里了，忽略");
                return false;
            }
            catch (Exception e)
            {
                Log.Warning("续播失败: " + e.Message);
                return false;
            }
        }

        // ---------------------------------------------------------------- 自检（仅在 ModData 里放了 selftest.flag 时触发）
        const string SelfTestFlag = "selftest.flag";

        IEnumerator SelfTest()
        {
            Log.Log("自检: 开始");
            yield return new WaitForSeconds(2f);

            yield return TestKind("m4a");
            yield return new WaitForSeconds(1f);
            yield return TestKind("mp3");

            Player.StopPlay();
            try { ModHelper.DeleteModDataFile(ModId, SelfTestFlag); } catch { }
            Log.Log("自检: 结束");
        }

        IEnumerator TestKind(string kind)
        {
            Station st = null;
            int idx = -1;
            if (Library != null && Library.stations != null)
            {
                foreach (Station s in Library.stations)
                {
                    if (s == null || s.episodes == null) continue;
                    for (int i = 0; i < s.episodes.Length; i++)
                    {
                        if (s.episodes[i] != null && s.episodes[i].f == kind) { st = s; idx = i; break; }
                    }
                    if (st != null) break;
                }
            }
            if (st == null) { Log.Error("自检: 没有 " + kind + " 节目，跳过"); yield break; }

            Log.Log("自检[" + kind + "]: 播 " + st.episodes[idx].t.Substring(0, Math.Min(18, st.episodes[idx].t.Length)) + "…");
            float t0 = Time.realtimeSinceStartup;
            Player.Play(st, idx);

            while (Time.realtimeSinceStartup - t0 < 25f
                   && Player.State != RadioPlayer.Stage.Playing
                   && Player.State != RadioPlayer.Stage.Failed)
            {
                yield return null;
            }

            Log.Log("自检[" + kind + "]: 状态=" + Player.State + " 用时=" + (Time.realtimeSinceStartup - t0).ToString("F2")
                + "s 位置=" + Player.Position.ToString("F1") + " 缓冲=" + Player.BufferedSeconds.ToString("F1")
                + " 错误=" + Player.Error + " mf=" + Player.MfError);

            yield return new WaitForSeconds(8f);

            Log.Log("自检[" + kind + "]: 8 秒后 状态=" + Player.State + " 位置=" + Player.Position.ToString("F1")
                + " 缓冲=" + Player.BufferedSeconds.ToString("F1") + " 欠载=" + Player.Underruns);
        }

        public void OnDisable()
        {
            try { ModHelper.RemoveGameOptions(ModId); } catch (Exception e) { Log.Warning("移除选项失败: " + e.Message); }
            try { RadioWindow.Close(); } catch { }
            if (Player != null) { Player.Dispose(); Player = null; }
        }

        void LoadLibrary()
        {
            string json = ReadChannelsJson();
            if (string.IsNullOrEmpty(json))
            {
                Log.Error("找不到 channels.json（内嵌资源与 mod 文件都读不到），电台列表为空");
                Library = new RadioLibrary();
                return;
            }

            try
            {
                Library = MiniJson.ParseLibrary(json);
            }
            catch (Exception e)
            {
                Log.Error("channels.json 解析失败: " + e);
                Library = new RadioLibrary();
            }

            int episodes = 0;
            if (Library != null && Library.stations != null)
            {
                foreach (Station s in Library.stations)
                {
                    if (s.episodes != null) episodes += s.episodes.Length;
                }
            }
            Log.Log("节目表载入: " + (Library != null && Library.stations != null ? Library.stations.Length : 0)
                + " 个电台 / " + episodes + " 期（json " + json.Length + " 字符）");
        }

        /// <summary>
        /// 优先读编进 DLL 的 resources（channels.json 290 KB，随 DLL 一起走，不依赖 mod 文件夹结构），
        /// 读不到再退回 ModHelper 的 mod 文件读取（0.46D 上 ModHelper.ReadModFileText 会因 Mods 列表里还查不到自己而抛 Unknown mod）。
        /// </summary>
        static string ReadChannelsJson()
        {
            try
            {
                System.Reflection.Assembly asm = typeof(AotuRadioMod).Assembly;
                using (System.IO.Stream st = asm.GetManifestResourceStream("AotuRadio.data.channels.json"))
                {
                    if (st != null)
                    {
                        using (System.IO.StreamReader sr = new System.IO.StreamReader(st, System.Text.Encoding.UTF8))
                        {
                            return sr.ReadToEnd();
                        }
                    }
                }
            }
            catch (Exception) { }

            try { return ModHelper.ReadModFileText(ModId, "data/channels.json"); }
            catch (Exception) { return null; }
        }

        void RegisterOptions()
        {
            Hotkey = (KeyCode)PlayerPrefs.GetInt(PrefHotkey, (int)KeyCode.F7);

            ModHelper.AddGameOptionKeyBind(ModId, ModHelper.OPTION_SECTION_KEYBIND, "open_radio",
                () => "打开 / 关闭 深空电台",
                () => Hotkey,
                k =>
                {
                    Hotkey = k;
                    PlayerPrefs.SetInt(PrefHotkey, (int)k);
                    Log.Log("快捷键改为 " + k);
                });

            ModHelper.AddDebugFunction(ModId, ModHelper.DEBUG_CATEGORY_SPECIAL, "深空电台", () => RadioWindow.Toggle(this));
        }

        internal void SaveVolume(float v)
        {
            PlayerPrefs.SetFloat(PrefVolume, v);
        }

        internal void SaveCache(bool on)
        {
            PlayerPrefs.SetInt(PrefCache, on ? 1 : 0);
        }
    }
}
