using System;
using System.Collections;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace AotuRadio
{
    /// <summary>
    /// 电台播放器
    ///   mp3   ：Unity 内置 MPEG 解码 + 边下边播（FileSink 先落临时文件，撒 3MB 就开声）
    ///   m4a   ：纯托管 AAC 流式解码（见 AacAudio.cs），按字节区间拉流，灌进 AudioClip.Create(stream:true)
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

        AacAudio audio;
        AudioClip streamClip;

        // mp3 边下边播的状态：clipPartial=播的是"先下好的一段"；
        // clipHasFull=完整文件已落盘；swapping=正在换完整文件；
        // pendingSeekWhileStreaming=目标位置超出已下载段，等补齐再跳
        bool clipPartial;
        bool clipHasFull;
        bool swapping;
        float clipWaitAcc;
        float pendingSeekWhileStreaming;
        string clipPartPath;
        string clipLivePath;
        string clipFullPath;

        float startedAt;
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

        public double BufferedSeconds { get { return audio != null ? audio.BufferedSeconds : 0; } }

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
            pendingSeek = startAt > 1f ? startAt : 0f;
            resumeAcc = 0f;

            log.Log("开始播放: " + NowTitle + " (" + ep.f + ")");
            token++;

            // mp3 走边下边播；m4a 走纯托管 AAC 流式解码
            if (ep.f == "mp3") ModHelper.StartCoroutine(AotuRadioMod.ModId, LoadRoutine(ep, token));
            else ModHelper.StartCoroutine(AotuRadioMod.ModId, StreamRoutine(ep, token));
        }

        /// <summary>m4a：纯托管 AAC 流式解码（AacAudio），预缓冲约 1 秒即开声。</summary>
        IEnumerator StreamRoutine(Episode ep, int my)
        {
            audio = new AacAudio(ep.u);

            yield return audio.OpenRoutine();

            if (my != token) { audio.Dispose(); audio = null; yield break; }

            if (!audio.Ready)
            {
                string why = audio.LastError;
                audio.Dispose(); audio = null;
                Fail("打开失败: " + why);
                yield break;
            }

            const double preBuffer = 1.0;
            float deadline = Time.realtimeSinceStartup + 20f;

            while (audio.BufferedSeconds < preBuffer && !audio.EndOfStream)
            {
                if (my != token) { audio.Dispose(); audio = null; yield break; }
                audio.Pump(preBuffer, 8);
                Progress = Mathf.Clamp01((float)(audio.BufferedSeconds / preBuffer));
                if (Time.realtimeSinceStartup > deadline)
                {
                    string why = audio.LastError;
                    audio.Dispose(); audio = null;
                    Fail("缓冲超时（20 秒没拿到数据）" + (string.IsNullOrEmpty(why) ? "" : ": " + why));
                    yield break;
                }
                yield return null;
            }

            if (my != token) { if (audio != null) { audio.Dispose(); audio = null; } yield break; }

            float spent = Time.realtimeSinceStartup - startedAt;
            log.Log("流式就绪: " + audio.SampleRate + "Hz/" + audio.Channels + "ch, 缓冲 "
                + audio.BufferedSeconds.ToString("F1") + "s, 用时 " + spent.ToString("F2") + "s");

            int rate = audio.SampleRate;
            float dur = Duration > 1f ? Duration : (float)audio.Duration;
            if (dur > 1f) Duration = dur;
            int lengthSamples = dur > 0f ? (int)((dur + 15f) * rate) : rate * 10800;  // 没时长就给 3 小时

            streamClip = AudioClip.Create("aotu_stream", lengthSamples, audio.Channels, rate, true, PcmCallback);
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
                audio.Seek(t);
                Position = (float)t;
                log.Log("续播跳转: " + ((int)t) + "s / " + ((int)Duration) + "s");
            }
            pendingSeek = 0f;
            SaveResume();

            // 网络协程：播放期间按需补齐后续数据块，直到切台/停止
            ModHelper.StartCoroutine(AotuRadioMod.ModId, audio.NetRoutine());
        }

        /// <summary>音频线程回调：从环形缓冲里取 PCM。</summary>
        void PcmCallback(float[] data)
        {
            var a = audio;
            if (a == null) { Array.Clear(data, 0, data.Length); return; }
            a.ReadPcm(data);
        }

        /// <summary>mp3：整包已缓存的直接播本地文件，否则交给 ClipCore 边下边播。</summary>
        IEnumerator LoadRoutine(Episode ep, int my)
        {
            Progress = 0f;
            string url = ep.u;

            if (CacheEnabled)
            {
                try
                {
                    string cacheName = CacheName(ep);
                    if (ModHelper.ModDataFileExists(AotuRadioMod.ModId, cacheName))
                        url = FileUrl(cacheName);
                }
                catch (Exception e) { log.Warning("检查缓存失败: " + e.Message); }
            }

            yield return PlayClipRoutine(url, my);
        }

        /// <summary>外壳：把播放协程里的任何异常转成可见的失败状态，而不是让协程静默死掉。</summary>
        IEnumerator PlayClipRoutine(string url, int my)
        {
            IEnumerator inner = ClipCore(url, my);
            while (true)
            {
                object cur;
                try
                {
                    if (!inner.MoveNext()) yield break;
                    cur = inner.Current;
                }
                catch (Exception e)
                {
                    try { if (request != null) { request.Dispose(); request = null; } } catch { }
                    Fail("播放异常: " + e.Message);
                    yield break;
                }
                yield return cur;
            }
        }

        IEnumerator ClipCore(string url, int my)
        {
            backend = Backend.Clip;
            clipPartial = false;
            clipHasFull = false;
            swapping = false;
            clipWaitAcc = 0f;
            pendingSeekWhileStreaming = 0f;

            bool remote = url.StartsWith("http", StringComparison.OrdinalIgnoreCase);

            if (!remote)
            {
                // 本地缓存：整读一个文件，直接就能播
                yield return OpenLocal(url, my, 0f);
                yield break;
            }

            // 网络 mp3：先下 3MB 就开声（约 3 分钟音频），后台补齐后无缝换完整文件
            string folder = ModHelper.GetModDataFolder(AotuRadioMod.ModId).Replace('\\', '/').TrimEnd('/');
            string key = "ep_" + Fnv(url);
            clipPartPath = folder + "/" + key + ".part";
            clipLivePath = folder + "/" + key + ".live.mp3";
            clipFullPath = folder + "/" + key + ".mp3";     // 正式缓存名，和 CacheName() 一致

            FileStream fs = null;
            FileSink sink = null;
            UnityWebRequest req = null;

            try
            {
                CleanupStaleTemp(clipPartPath, clipLivePath);

                fs = new FileStream(clipPartPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536);
                sink = new FileSink(fs);
                req = new UnityWebRequest(url, "GET");
                req.downloadHandler = sink;
                request = req;
                req.SendWebRequest();

                long firstTarget = 3L * 1024 * 1024;
                float dlStart = Time.realtimeSinceStartup;
                long total = -1;

                while (!req.isDone && sink.Written < firstTarget)
                {
                    if (my != token) yield break;
                    string e0 = NetError(req);
                    if (e0 != null) { Fail(e0); yield break; }

                    if (total <= 0) total = ParseLen(req.GetResponseHeader("Content-Length"));

                    // 续播点比较深时，首段要一路下到那个位置，否则开声几秒就断
                    if (total > 0 && Duration > 1f && pendingSeek > 1f)
                    {
                        long need = (long)(total * Math.Min(0.98, pendingSeek / Duration)) + (2L * 1024 * 1024);
                        if (need > firstTarget) firstTarget = need;
                    }

                    Progress = total > 0
                        ? Mathf.Clamp01((float)sink.Written / total * 0.2f)
                        : Mathf.Clamp01((float)sink.Written / firstTarget * 0.2f);

                    if (Time.realtimeSinceStartup - dlStart > 25f) break;   // 太慢就先用手上这点开声
                    yield return null;
                }

                if (my != token) yield break;
                string e1 = NetError(req);
                if (e1 != null) { Fail(e1); yield break; }
                if (sink.Written < 65536) { Fail("缓冲超时（没收到音频数据）"); yield break; }

                try { fs.Flush(); } catch { }

                float spent = Time.realtimeSinceStartup - dlStart;
                log.Log("mp3 首段就绪: " + (sink.Written / 1024) + " KB, 用时 " + spent.ToString("F2") + "s");

                // 复制一份"现场文件"去播，part 继续被写，互不干扰
                string copyErr = null;
                try { File.Copy(clipPartPath, clipLivePath, true); }
                catch (Exception e) { copyErr = e.Message; }
                if (copyErr != null) { Fail("写临时文件失败: " + copyErr); yield break; }

                yield return OpenLocal(clipLivePath, my, pendingSeek);
                if (my != token) yield break;
                if (State != Stage.Playing) yield break;

                // 后台把剩下的一次下完
                while (!req.isDone)
                {
                    if (my != token) yield break;
                    if (req.result != UnityWebRequest.Result.InProgress && req.result != UnityWebRequest.Result.Success)
                    {
                        log.Warning("下载中断: " + req.error);
                        yield break;
                    }
                    yield return null;
                }
                if (my != token) yield break;
                if (req.result != UnityWebRequest.Result.Success)
                {
                    log.Warning("下载未完成: " + req.error);
                    yield break;
                }

                try { fs.Flush(); fs.Close(); fs = null; } catch { }

                try
                {
                    if (File.Exists(clipFullPath)) File.Delete(clipFullPath);
                    File.Move(clipPartPath, clipFullPath);
                    clipHasFull = true;
                    log.Log("mp3 完整文件就绪: " + (new FileInfo(clipFullPath).Length / 1024) + " KB");
                }
                catch (Exception e) { log.Warning("整理下载文件失败: " + e.Message); }
            }
            finally
            {
                try { if (sink != null) sink.Dispose(); } catch { }
                try { if (fs != null) fs.Close(); } catch { }
                try { if (req != null && !ReferenceEquals(req, request)) req.Dispose(); } catch { }
            }
        }

        /// <summary>把响应体直接写进文件的下载器（DownloadHandlerScript 在下载过程中就能拿到字节）。</summary>
        class FileSink : DownloadHandlerScript
        {
            readonly FileStream fs;
            public long Written;

            public FileSink(FileStream fs) : base(new byte[65536])
            {
                this.fs = fs;
            }

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (data == null || dataLength <= 0) return false;
                try
                {
                    fs.Write(data, 0, dataLength);
                    Written += dataLength;
                    return true;
                }
                catch { return false; }
            }

            protected override void CompleteContent()
            {
                try { fs.Flush(); } catch { }
            }
        }

        static string NetError(UnityWebRequest req)
        {
            if (req == null) return null;
            switch (req.result)
            {
                case UnityWebRequest.Result.ConnectionError:
                case UnityWebRequest.Result.ProtocolError:
                case UnityWebRequest.Result.DataProcessingError:
                    return string.IsNullOrEmpty(req.error) ? "网络错误" : req.error;
                default:
                    return null;
            }
        }

        static long ParseLen(string s)
        {
            long v;
            if (!string.IsNullOrEmpty(s) && long.TryParse(s, out v) && v > 0) return v;
            return -1;
        }

        /// <summary>删掉本期的临时文件（.part / .live），顺带清掉别的期残留的临时文件。</summary>
        void CleanupStaleTemp(string myPart, string myLive)
        {
            try
            {
                if (File.Exists(myPart)) File.Delete(myPart);
                if (File.Exists(myLive)) File.Delete(myLive);

                string folder = ModHelper.GetModDataFolder(AotuRadioMod.ModId);
                if (string.IsNullOrEmpty(folder) || !System.IO.Directory.Exists(folder)) return;

                foreach (string p in System.IO.Directory.GetFiles(folder, "ep_*"))
                {
                    if (p.EndsWith(".part") || p.EndsWith(".live.mp3"))
                    {
                        try { File.Delete(p); } catch { }
                    }
                }
            }
            catch { }
        }

        /// <summary>打开一个本地 mp3 文件播放（可以是还没下完的半截文件）。</summary>
        IEnumerator OpenLocal(string path, int my, float seekTo)
        {
            string u = path;
            if (!u.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                && !u.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                u = "file:///" + u.Replace('\\', '/').TrimStart('/');
            }

            UnityWebRequest r = UnityWebRequestMultimedia.GetAudioClip(u, AudioType.MPEG);
            request = r;
            yield return r.SendWebRequest();

            if (my != token) yield break;
            if (r.result != UnityWebRequest.Result.Success) { Fail(string.IsNullOrEmpty(r.error) ? "打开本地文件失败" : r.error); yield break; }

            clip = DownloadHandlerAudioClip.GetContent(r);
            if (clip == null || clip.length <= 0.01f) { Fail("音频解码失败（文件可能不完整）"); yield break; }

            clipPartial = true;
            if (Duration <= 1f) Duration = clip.length;
            if (seekTo > 0.5f) pendingSeek = seekTo;

            BeginClip(my);
        }

        /// <summary>换成下好的完整文件，并从当前听的位置接着播。</summary>
        IEnumerator SwapToFull()
        {
            if (swapping || string.IsNullOrEmpty(clipFullPath) || !File.Exists(clipFullPath)) yield break;
            swapping = true;

            int my = token;
            float at = Position + 0.3f;
            float hold = pendingSeekWhileStreaming;

            UnityWebRequest r = null;
            AudioClip c = null;
            try
            {
                string u = "file:///" + clipFullPath.Replace('\\', '/').TrimStart('/');
                r = UnityWebRequestMultimedia.GetAudioClip(u, AudioType.MPEG);
                yield return r.SendWebRequest();

                if (my != token) { swapping = false; yield break; }
                if (r.result != UnityWebRequest.Result.Success)
                {
                    log.Warning("换完整文件失败: " + r.error);
                    swapping = false;
                    yield break;
                }

                c = DownloadHandlerAudioClip.GetContent(r);
                if (c == null || c.samples <= 0)
                {
                    log.Warning("完整文件解码失败");
                    swapping = false;
                    yield break;
                }

                AudioClip old = clip;
                bool wasPlaying = State == Stage.Playing;

                source.Stop();
                try { if (request != null && !ReferenceEquals(request, r)) request.Dispose(); } catch { }
                request = r;
                clip = c;
                clipPartial = false;
                clipHasFull = false;
                Duration = c.length;

                float target = hold > 1f ? hold : at;
                float finalT = Mathf.Clamp(target, 0.1f, Mathf.Max(0.1f, c.length - 0.5f));
                source.clip = c;
                source.time = finalT;
                Position = finalT;      // 别回读 source.time：换 clip 的当帧它还是 0
                if (wasPlaying) source.Play();
                pendingSeekWhileStreaming = 0f;
                startedAt = Time.realtimeSinceStartup;

                if (old != null) { try { UnityEngine.Object.Destroy(old); } catch { } }
                try { if (File.Exists(clipLivePath)) File.Delete(clipLivePath); } catch { }

                log.Log("换完整文件: " + ((int)Position) + "s / " + ((int)Duration) + "s");
            }
            finally
            {
                swapping = false;
            }
        }

        /// <summary>半截文件播到头、还没下完：拿最新下载内容再续一段。</summary>
        IEnumerator RelayFromPart()
        {
            if (swapping || string.IsNullOrEmpty(clipPartPath) || !File.Exists(clipPartPath)) yield break;
            swapping = true;

            int my = token;
            float at = Position;

            string err = null;
            try
            {
                File.Copy(clipPartPath, clipLivePath, true);
            }
            catch (Exception e) { err = e.Message; }

            if (err != null)
            {
                log.Warning("续接失败: " + err);
                swapping = false;
                yield break;
            }

            log.Log("续接缓冲: 从 " + ((int)at) + "s 接着播");
            swapping = false;
            yield return OpenLocal(clipLivePath, my, at + 0.4f);
        }

        /// <summary>clip 就绪后统一走这里：挂上、开播、处理续播跳转。</summary>
        void BeginClip(int my)
        {
            if (my != token) return;

            source.clip = clip;
            source.volume = Volume;
            source.Play();
            State = Stage.Playing;
            startedAt = Time.realtimeSinceStartup;
            Progress = 0f;

            if (pendingSeek > 1f)
            {
                float limit = Duration > 2f ? Duration - 2f : Mathf.Max(0.1f, clip.length - 2f);
                float t = Mathf.Min(pendingSeek, limit);

                // 播的是"先下好的一段"，目标位置超出这段：先记下，等完整文件到位再跳（见 Tick）
                if (clipPartial && clip.length > 1f && t > clip.length - 5f)
                {
                    pendingSeekWhileStreaming = t;
                    Position = 0f;
                    log.Log("续播点 " + ((int)t) + "s 尚未缓冲，先从头播，边下边跳");
                }
                else
                {
                    source.time = Mathf.Max(0.1f, t);
                    Position = t;
                    log.Log("续播跳转: " + ((int)t) + "s / " + ((int)Duration) + "s");
                }
            }
            pendingSeek = 0f;
            SaveResume();
        }

        /// <summary>每帧调用：续泵缓冲、刷新进度、自动连播。</summary>
        public void Tick()
        {
            if (State == Stage.Playing)
            {
                if (backend == Backend.Stream && audio != null)
                {
                    audio.Pump(10.0, 6);                      // 目标 10 秒缓冲，每帧最多 6ms
                    Position = (float)audio.PositionSeconds;
                    if (Duration > 0.5f) Progress = Mathf.Clamp01(Position / Duration);

                    if (audio.EndOfStream && audio.BufferedSeconds <= 0 && !source.isPlaying
                        && Time.realtimeSinceStartup - startedAt > 1.5f)
                    {
                        Next();
                    }
                }
                else if (backend == Backend.Clip)
                {
                    Position = source.time;

                    // 完整文件已下好、又播到"半截文件"的尾巴了：换完整文件继续
                    if (clipPartial && clipHasFull && !swapping && clip != null
                        && clip.length > 1f && Position > clip.length - 20f)
                    {
                        ModHelper.StartCoroutine(AotuRadioMod.ModId, SwapToFull());
                    }

                    if (State == Stage.Playing && !source.isPlaying
                        && Time.realtimeSinceStartup - startedAt > 1.0f)
                    {
                        bool unfinished = Duration > 1f && Position < Duration - 1.5f;
                        if (unfinished)
                        {
                            clipWaitAcc += Time.unscaledDeltaTime;
                            if (clipWaitAcc > 0.5f)
                            {
                                clipWaitAcc = 0f;
                                // 半截文件播到头、完整文件又没好：拿最新下载进度再续一段
                                if (clipPartial && !swapping && clip != null && clip.length > 1f
                                    && Position >= clip.length - 0.8f)
                                {
                                    ModHelper.StartCoroutine(AotuRadioMod.ModId, RelayFromPart());
                                }
                                else
                                {
                                    source.Play();
                                }
                            }
                        }
                        else
                        {
                            Next();
                        }
                    }
                    else
                    {
                        clipWaitAcc = 0f;
                    }

                    // 续播点当初没缓冲到，数据够了补跳一次
                    if (pendingSeekWhileStreaming > 1f && clip != null
                        && clip.length > pendingSeekWhileStreaming + 5f)
                    {
                        float t = Mathf.Min(pendingSeekWhileStreaming,
                            Duration > 2f ? Duration - 2f : clip.length - 2f);
                        source.time = Mathf.Max(0.1f, t);
                        Position = t;
                        log.Log("缓冲到位，补跳转: " + ((int)t) + "s / " + ((int)Duration) + "s");
                        pendingSeekWhileStreaming = 0f;
                    }

                    if (Duration > 0.5f) Progress = Mathf.Clamp01(Position / Duration);
                }
            }
            else if (State == Stage.Loading && backend == Backend.Stream && audio != null)
            {
                audio.Pump(2.0, 6);                            // 预缓冲阶段也别闲着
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

            if (backend == Backend.Stream && audio != null)
            {
                double target = Math.Max(0.0, audio.PositionSeconds + delta);
                if (Duration > 0.5f) target = Math.Min(target, Duration - 1.0);
                audio.Seek(target);
                Position = (float)target;
            }
            else if (backend == Backend.Clip && clip != null)
            {
                float total = Duration > 1f ? Duration : clip.length;
                float target = Mathf.Clamp(source.time + delta, 0f, Mathf.Max(0.1f, total - 0.3f));

                if (clipPartial && clip.length > 1f && target > clip.length - 3f)
                {
                    pendingSeekWhileStreaming = target;
                    log.Log("目标 " + ((int)target) + "s 还没缓冲到，等下载");
                    return;
                }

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

        /// <summary>把「正在听哪一期、听到第几秒」写进 PlayerPrefs（每 5 秒一次，30 秒才真正落盘）。</summary>
        public void SaveResume()
        {
            try
            {
                if (Station == null || Station.episodes == null || Index < 0 || Index >= Station.episodes.Length) return;

                Episode ep = Station.episodes[Index];
                float pos = Position;
                if (float.IsNaN(pos) || float.IsInfinity(pos) || pos < 0f) pos = 0f;   // 换 clip 的瞬间可能拿到脏值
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

        // ---------------------------------------------------------------- 清理 / 缓存

        void StopInternal()
        {
            token++;
            try
            {
                if (request != null) { request.Dispose(); request = null; }
                source.Stop();
                source.clip = null;
                clipPartial = false;
                clipHasFull = false;
                clipWaitAcc = 0f;
                pendingSeekWhileStreaming = 0f;
                // 半截文件播着播着被切了：把临时文件清掉，别在 ModData 里攒垃圾
                try { if (!string.IsNullOrEmpty(clipLivePath) && File.Exists(clipLivePath)) File.Delete(clipLivePath); } catch { }
                try { if (!string.IsNullOrEmpty(clipPartPath) && File.Exists(clipPartPath)) File.Delete(clipPartPath); } catch { }
                if (clip != null) { UnityEngine.Object.Destroy(clip); clip = null; }
                if (streamClip != null) { UnityEngine.Object.Destroy(streamClip); streamClip = null; }
                if (audio != null) { audio.Dispose(); audio = null; }
            }
            catch (Exception e) { log.Warning("停止播放时出错: " + e.Message); }
            backend = Backend.None;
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
