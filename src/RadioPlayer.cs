using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Networking;

namespace AotuRadio
{
    /// <summary>
    /// 电台播放器
    ///   mp3   ：UnityWebRequestMultimedia(MPEG) 流式解码 + 后台缓存
    ///   m4a   ：Media Foundation 直接流式解 PCM（见 MfAudio.cs），灌进 AudioClip.Create(stream:true)
    /// 播放对象挂在 DontDestroyOnLoad 上，切场景不断。
    /// </summary>
    public class RadioPlayer : IDisposable
    {
        public enum Stage { Idle, Loading, Playing, Paused, Failed }
        enum Backend { None, Clip, Stream }

        readonly ModLog log;
        readonly GameObject host;
        readonly AudioSource source;

        Backend backend = Backend.None;
        UnityWebRequest request;
        AudioClip clip;

        MfAudio mf;
        AudioClip streamClip;

        float startedAt;
        bool loadedFromCache;
        int token;

        // 续播：pendingSeek 在流就绪后一次性跳到上次的位置；resumeAcc 控制落盘频率
        float pendingSeek;
        float resumeAcc;
        int resumeWrites;

        const string KeyUrl = "aotu_radio.resume.url";
        const string KeyPos = "aotu_radio.resume.pos";
        const string KeyDur = "aotu_radio.resume.dur";
        const string KeyTitle = "aotu_radio.resume.title";
        const string KeyStation = "aotu_radio.resume.station";
        const string KeyAt = "aotu_radio.resume.at";

        public Stage State { get; private set; }
        public string Error { get; private set; }
        public Station Station { get; private set; }
        public int Index { get; private set; }
        public string NowTitle { get; private set; }
        public float Duration { get; private set; }
        public float Position { get; private set; }
        public float Progress { get; private set; }
        public float Volume = 0.7f;
        public bool CacheEnabled = true;

        public double BufferedSeconds { get { return mf != null ? mf.BufferedSeconds : 0; } }
        public int Underruns { get { return mf != null ? mf.Underruns : 0; } }
        public string MfError { get { return mf != null ? mf.LastError : ""; } }

        /// <summary>节目表同步后，同一期在新数组里的下标变了：只改 index，不重开流。</summary>
        internal void Retarget(int newIndex)
        {
            if (newIndex >= 0) Index = newIndex;
        }

        public RadioPlayer(ModLog log, float volume, bool cacheEnabled)
        {
            this.log = log;
            Volume = Mathf.Clamp01(volume);
            CacheEnabled = cacheEnabled;

            State = Stage.Idle;
            Error = "";
            NowTitle = "";
            Index = -1;

            host = new GameObject("AotuRadio.Audio");
            UnityEngine.Object.DontDestroyOnLoad(host);
            source = host.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = false;
            source.spatialBlend = 0f;
            source.volume = Volume;
        }

        // ---------------------------------------------------------------- 播放控制

        public void Play(Station station, int index)
        {
            Play(station, index, 0f);
        }

        /// <summary>startAt &gt; 0 时，流就绪后直接跳到该秒数（续播用）。</summary>
        public void Play(Station station, int index, float startAt)
        {
            if (station == null || station.episodes == null) return;
            if (index < 0 || index >= station.episodes.Length) return;

            if (Station == station && Index == index)
            {
                if (State == Stage.Paused) { Resume(); return; }
                if (State == Stage.Playing) return;
            }

            StopInternal();

            Station = station;
            Index = index;
            var ep = station.episodes[index];
            NowTitle = ep.t ?? "";
            Duration = ep.s;
            Position = 0f;
            Progress = 0f;
            Error = "";
            State = Stage.Loading;
            startedAt = Time.realtimeSinceStartup;
            loadedFromCache = false;
            pendingSeek = startAt > 1f ? startAt : 0f;
            resumeAcc = 0f;

            log.Log("开始播放: " + NowTitle + " (" + ep.f + ")");
            token++;
            ModHelper.StartCoroutine(AotuRadioMod.ModId, StreamRoutine(ep, token));
        }

        /// <summary>m4a：MF 流式解码，预缓冲 1 秒即开声，之后前台每帧续泵。</summary>
        IEnumerator StreamRoutine(Episode ep, int my)
        {
            mf = new MfAudio();
            if (!mf.Open(ep.u))
            {
                string why = mf.LastError;
                mf.Dispose(); mf = null;

                if (ep.f == "mp3")
                {
                    // mp3 万一 MF 不认，退回 UnityWebRequest（会等整期下载，但至少能播）
                    log.Warning("MF 打不开这期 mp3，退回 UnityWebRequest: " + why);
                    yield return LoadRoutine(ep, my);
                    yield break;
                }

                Fail("MF 打开失败: " + why);
                yield break;
            }

            const double preBuffer = 1.0;
            float deadline = Time.realtimeSinceStartup + 20f;

            while (mf.BufferedSeconds < preBuffer && !mf.EndOfStream)
            {
                if (my != token) { mf.Dispose(); mf = null; yield break; }
                mf.Pump(preBuffer, 12);
                Progress = Mathf.Clamp01((float)(mf.BufferedSeconds / preBuffer));
                if (Time.realtimeSinceStartup > deadline)
                {
                    string why = mf.LastError;
                    mf.Dispose(); mf = null;
                    Fail("缓冲超时（20 秒没拿到数据）" + (string.IsNullOrEmpty(why) ? "" : ": " + why));
                    yield break;
                }
                yield return null;
            }

            if (my != token) { if (mf != null) { mf.Dispose(); mf = null; } yield break; }

            float spent = Time.realtimeSinceStartup - startedAt;
            log.Log("流式就绪: " + mf.SampleRate + "Hz/" + mf.Channels + "ch, 缓冲 "
                + mf.BufferedSeconds.ToString("F1") + "s, 用时 " + spent.ToString("F2") + "s");

            int rate = mf.SampleRate;
            float dur = Duration > 1f ? Duration : 0f;
            int lengthSamples = dur > 0f ? (int)((dur + 15f) * rate) : rate * 10800;  // 没时长就给 3 小时

            streamClip = AudioClip.Create("aotu_stream", lengthSamples, mf.Channels, rate, true, PcmCallback);
            backend = Backend.Stream;
            source.clip = streamClip;
            source.volume = Volume;
            source.Play();

            State = Stage.Playing;
            startedAt = Time.realtimeSinceStartup;
            Progress = 0f;

            if (pendingSeek > 1f)
            {
                double t = pendingSeek;
                if (Duration > 2f) t = Math.Min(t, Duration - 2.0);
                mf.Seek(t);
                Position = (float)t;
                log.Log("续播跳转: " + ((int)t) + "s / " + ((int)Duration) + "s");
            }
            pendingSeek = 0f;
            SaveResume();
        }

        /// <summary>音频线程回调：从 MF 环形缓冲里取 PCM。</summary>
        void PcmCallback(float[] data)
        {
            var m = mf;
            if (m == null) { Array.Clear(data, 0, data.Length); return; }
            m.ReadPcm(data);
        }

        IEnumerator LoadRoutine(Episode ep, int my)
        {
            Progress = 0f;
            string cacheName = CacheName(ep);

            string url = ep.u;
            if (CacheEnabled)
            {
                try
                {
                    if (ModHelper.ModDataFileExists(AotuRadioMod.ModId, cacheName))
                    {
                        url = FileUrl(cacheName);
                        loadedFromCache = true;
                    }
                }
                catch (Exception e) { log.Warning("检查缓存失败: " + e.Message); }
            }

            yield return PlayClipRoutine(url, my);

            if (my != token) yield break;

            if (CacheEnabled && !loadedFromCache && State != Stage.Failed)
            {
                ModHelper.StartCoroutine(AotuRadioMod.ModId, CacheRoutine(ep, cacheName));
            }
        }

        IEnumerator PlayClipRoutine(string url, int my)
        {
            backend = Backend.Clip;
            UnityWebRequest req = UnityWebRequestMultimedia.GetAudioClip(url, AudioType.MPEG);
            request = req;
            var handler = req.downloadHandler as DownloadHandlerAudioClip;
            if (handler != null) handler.streamAudio = true;

            yield return req.SendWebRequest();

            if (my != token) yield break;

            if (req.result != UnityWebRequest.Result.Success)
            {
                Fail(req.error);
                yield break;
            }

            clip = DownloadHandlerAudioClip.GetContent(req);
            if (clip == null || clip.length <= 0.01f)
            {
                Fail("音频解码失败（可能是 CDN 返回了错误内容）");
                yield break;
            }

            Duration = clip.length;
            source.clip = clip;
            source.volume = Volume;
            source.Play();
            State = Stage.Playing;
            startedAt = Time.realtimeSinceStartup;

            if (pendingSeek > 1f)
            {
                float t = Mathf.Min(pendingSeek, Mathf.Max(0.1f, clip.length - 2f));
                source.time = t;
                Position = t;
                log.Log("续播跳转: " + ((int)t) + "s / " + ((int)clip.length) + "s");
            }
            pendingSeek = 0f;
            SaveResume();
        }

        /// <summary>每帧调用：续泵缓冲、刷新进度、自动连播。</summary>
        public void Tick()
        {
            if (State == Stage.Playing)
            {
                if (backend == Backend.Stream && mf != null)
                {
                    mf.Pump(10.0, 6);                      // 目标 10 秒缓冲，每帧最多 6ms
                    Position = (float)mf.PositionSeconds;
                    if (Duration > 0.5f) Progress = Mathf.Clamp01(Position / Duration);

                    if (mf.EndOfStream && mf.BufferedSeconds <= 0 && !source.isPlaying
                        && Time.realtimeSinceStartup - startedAt > 1.5f)
                    {
                        Next();
                    }
                }
                else if (backend == Backend.Clip)
                {
                    Position = source.time;
                    if (!source.isPlaying && Time.realtimeSinceStartup - startedAt > 1.5f)
                    {
                        Next();
                    }
                }
            }
            else if (State == Stage.Loading && backend == Backend.Stream && mf != null)
            {
                mf.Pump(2.0, 6);                            // 预缓冲阶段也别闲着
            }

            // 播放中每 5 秒记一次进度：关游戏 / 崩溃后都能接着听
            if (State == Stage.Playing || State == Stage.Paused)
            {
                resumeAcc += Time.unscaledDeltaTime;
                if (resumeAcc >= 5f)
                {
                    resumeAcc = 0f;
                    SaveResume();
                }
            }
        }

        public void TogglePause()
        {
            if (State == Stage.Playing) Pause();
            else if (State == Stage.Paused) Resume();
        }

        public void Pause()
        {
            if (State != Stage.Playing) return;
            source.Pause();
            State = Stage.Paused;
            SaveResume();
        }

        public void Resume()
        {
            if (State != Stage.Paused) return;
            source.UnPause();
            State = Stage.Playing;
        }

        public void StopPlay()
        {
            StopInternal();
            State = Stage.Idle;
            Position = 0f;
            Duration = 0f;
            Progress = 0f;
        }

        public void Next()
        {
            if (Station == null || Station.episodes == null || Station.episodes.Length == 0) return;
            int next = Index + 1;
            if (next >= Station.episodes.Length) next = 0;
            Play(Station, next);
        }

        public void Prev()
        {
            if (Station == null || Station.episodes == null || Station.episodes.Length == 0) return;
            int prev = Index - 1;
            if (prev < 0) prev = Station.episodes.Length - 1;
            Play(Station, prev);
        }

        /// <summary>相对拖动进度（秒）。</summary>
        public void Seek(float delta)
        {
            if (State != Stage.Playing && State != Stage.Paused) return;

            if (backend == Backend.Stream && mf != null)
            {
                double target = Math.Max(0.0, mf.PositionSeconds + delta);
                if (Duration > 0.5f) target = Math.Min(target, Duration - 1.0);
                mf.Seek(target);
                Position = (float)target;
            }
            else if (backend == Backend.Clip && clip != null)
            {
                float target = Mathf.Clamp(source.time + delta, 0f, Mathf.Max(0.1f, clip.length - 0.3f));
                source.time = target;
                Position = target;
            }
        }

        public void SetVolume(float v)
        {
            Volume = Mathf.Clamp01(v);
            source.volume = Volume;
        }

        // ---------------------------------------------------------------- 续播记录

        public class ResumePoint
        {
            public string url;
            public string title;
            public string at;
            public int stationId;
            public float pos;
            public float dur;
        }

        /// <summary>把「正在听哪一期、听到第几秒」写进 PlayerPrefs（30 秒才真正落盘）。</summary>
        public void SaveResume()
        {
            try
            {
                if (Station == null || Station.episodes == null || Index < 0 || Index >= Station.episodes.Length) return;

                Episode ep = Station.episodes[Index];
                float pos = Position;
                if (Duration > 0.5f && pos > Duration - 15f) pos = 0f;   // 已经听到结尾，下次从头

                PlayerPrefs.SetString(KeyUrl, ep.u ?? "");
                PlayerPrefs.SetString(KeyTitle, ep.t ?? "");
                PlayerPrefs.SetInt(KeyStation, Station.id);
                PlayerPrefs.SetFloat(KeyPos, pos < 0f ? 0f : pos);
                PlayerPrefs.SetFloat(KeyDur, Duration);
                PlayerPrefs.SetString(KeyAt, DateTime.Now.ToString("yyyy-MM-dd HH:mm"));

                resumeWrites++;
                if (resumeWrites >= 6) { resumeWrites = 0; PlayerPrefs.Save(); }
            }
            catch (Exception e) { log.Warning("保存续播进度失败: " + e.Message); }
        }

        /// <summary>读上次的续播点；没有或是 15 天前的就当没有。</summary>
        public static ResumePoint LoadResume()
        {
            try
            {
                string url = PlayerPrefs.GetString(KeyUrl, "");
                if (string.IsNullOrEmpty(url)) return null;

                string at = PlayerPrefs.GetString(KeyAt, "");
                if (at.Length > 0)
                {
                    DateTime t;
                    if (DateTime.TryParse(at, out t) && (DateTime.Now - t).TotalDays > 15) return null;
                }

                var rp = new ResumePoint();
                rp.url = url;
                rp.title = PlayerPrefs.GetString(KeyTitle, "");
                rp.at = at;
                rp.stationId = PlayerPrefs.GetInt(KeyStation, 0);
                rp.pos = PlayerPrefs.GetFloat(KeyPos, 0f);
                rp.dur = PlayerPrefs.GetFloat(KeyDur, 0f);
                return rp;
            }
            catch { return null; }
        }

        /// <summary>彻底忘掉续播点（清缓存 / 用户主动要重来）。</summary>
        public static void ClearResume()
        {
            try
            {
                PlayerPrefs.DeleteKey(KeyUrl);
                PlayerPrefs.DeleteKey(KeyTitle);
                PlayerPrefs.DeleteKey(KeyPos);
                PlayerPrefs.DeleteKey(KeyDur);
                PlayerPrefs.DeleteKey(KeyAt);
                PlayerPrefs.Save();
            }
            catch { }
        }

        // ---------------------------------------------------------------- 清理 / 缓存

        void StopInternal()
        {
            token++;
            try
            {
                if (request != null) { request.Dispose(); request = null; }
                source.Stop();
                source.clip = null;
                if (clip != null) { UnityEngine.Object.Destroy(clip); clip = null; }
                if (streamClip != null) { UnityEngine.Object.Destroy(streamClip); streamClip = null; }
                if (mf != null) { mf.Dispose(); mf = null; }
            }
            catch (Exception e) { log.Warning("停止播放时出错: " + e.Message); }
            backend = Backend.None;
        }

        IEnumerator CacheRoutine(Episode ep, string name)
        {
            using (var req = UnityWebRequest.Get(ep.u))
            {
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    log.Warning("缓存失败: " + req.error);
                    yield break;
                }
                byte[] data = req.downloadHandler != null ? req.downloadHandler.data : null;
                if (data == null || data.Length == 0) yield break;
                try
                {
                    ModHelper.WriteModDataFileBytes(AotuRadioMod.ModId, name, data);
                    log.Log("已缓存: " + name + " (" + (data.Length / 1024) + " KB)");
                }
                catch (Exception e) { log.Warning("写缓存失败: " + e.Message); }
            }
        }

        public int ClearCache()
        {
            int removed = 0;
            try
            {
                List<string> files = ModHelper.ListModDataFiles(AotuRadioMod.ModId);
                if (files != null)
                {
                    foreach (string f in files)
                    {
                        if (string.IsNullOrEmpty(f) || !f.StartsWith("ep_")) continue;
                        ModHelper.DeleteModDataFile(AotuRadioMod.ModId, f);
                        removed++;
                    }
                }
            }
            catch (Exception e) { log.Warning("清理缓存失败: " + e.Message); }
            return removed;
        }

        static string CacheName(Episode ep)
        {
            return "ep_" + Fnv(ep.u ?? "") + "." + (ep.f == "m4a" ? "mp4" : "mp3");
        }

        static string Fnv(string s)
        {
            uint h = 2166136261u;
            for (int i = 0; i < s.Length; i++) { h ^= s[i]; h *= 16777619u; }
            return h.ToString("x8");
        }

        static string FileUrl(string name)
        {
            string folder = ModHelper.GetModDataFolder(AotuRadioMod.ModId).Replace('\\', '/').TrimEnd('/');
            string full = folder + "/" + name;
            return full.StartsWith("/") ? "file://" + full : "file:///" + full;
        }

        void Fail(string message)
        {
            Error = message ?? "未知错误";
            State = Stage.Failed;
            log.Error("播放失败: " + Error);
        }

        public void Dispose()
        {
            SaveResume();
            try { PlayerPrefs.Save(); } catch { }
            StopInternal();
            try { if (host != null) UnityEngine.Object.Destroy(host); }
            catch { }
            State = Stage.Idle;
        }
    }
}
