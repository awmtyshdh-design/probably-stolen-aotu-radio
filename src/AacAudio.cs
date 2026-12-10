using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Networking;

namespace AotuRadio
{
    /// <summary>
    /// 纯托管 AAC 播放器，替代原来基于 Windows Media Foundation 的 MfAudio。
    ///
    /// 数据流：
    ///   HTTP Range 请求按 256 KB 的块拉取 m4a → 按 moov 里的帧表切出每一帧 →
    ///   SharpJaad 的 AAC-LC 解码器解成 16bit PCM → 写入环形缓冲 → AudioClip 的 PCM 回调取走。
    ///
    /// 为什么这么做：Unity 内置音频管线不认 AAC，Media Foundation 虽然能用但要声明 native 能力，
    /// 而 native 自游戏下个版本起会被直接拒绝激活。全托管实现没有任何外部依赖。
    ///
    /// 实测解码速度约 34 倍实时（每帧 0.68 ms），主线程按预算泵完全够用。
    /// </summary>
    public class AacAudio : IDisposable
    {
        const int HeadBytes = 1024 * 1024;          // 首包取 1 MB，足够覆盖 moov（实测约 570 KB）
        const int BlockSize = 256 * 1024;            // 块大小，也是 Range 请求粒度
        const double AheadSeconds = 120.0;           // 手里常备多少秒的压缩数据

        readonly string url;
        Mp4Aac mp4;
        SharpJaad.AAC.Decoder decoder;
        SharpJaad.AAC.SampleBuffer sample;

        readonly Dictionary<long, byte[]> blocks = new Dictionary<long, byte[]>();
        readonly object blockGate = new object();
        long fileLength = -1;
        long fetchCursor;
        int fetchErrors;

        bool headerLoaded;
        bool disposed;
        bool eos;
        string lastError = "";

        byte[] ring;
        int ringRead, ringWrite, ringCount;
        readonly object ringGate = new object();

        int nextFrame;
        long playedFrames;
        int underruns;

        byte[] scratch = new byte[8192];

        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        public int BitsPerSample { get; private set; }

        public bool Ready { get { return headerLoaded; } }
        public bool EndOfStream { get { return eos; } }
        public string LastError { get { return lastError; } }
        public int Underruns { get { return underruns; } }
        public double Duration { get { return mp4 != null ? mp4.Duration : 0.0; } }
        public int FrameCount { get { return mp4 != null ? mp4.FrameCount : 0; } }
        public int FetchErrors { get { return fetchErrors; } }
        public double FrameDuration { get { return mp4 != null ? mp4.FrameDuration : 1024.0 / 44100.0; } }

        public double BufferedSeconds
        {
            get
            {
                int bps = BytesPerSecond;
                if (bps <= 0) return 0;
                lock (ringGate) return (double)ringCount / bps;
            }
        }

        public double PositionSeconds
        {
            get { return SampleRate > 0 ? (double)playedFrames / SampleRate : 0.0; }
        }

        int BytesPerSecond { get { return SampleRate * Channels * (BitsPerSample / 8); } }

        public AacAudio(string url)
        {
            this.url = url;
        }

        // ---------------------------------------------------------------- 打开：先取头部，解析 moov

        public IEnumerator OpenRoutine()
        {
            lastError = "";

            UnityWebRequest req = UnityWebRequest.Get(url);
            req.SetRequestHeader("Range", "bytes=0-" + (HeadBytes - 1));
            req.SetRequestHeader("User-Agent", "okhttp/4.9.0");
            req.timeout = 20;

            yield return req.SendWebRequest();

            if (disposed) { req.Dispose(); yield break; }

            bool ok = req.result == UnityWebRequest.Result.Success || req.responseCode == 206;
            if (!ok)
            {
                lastError = "取头部失败: " + req.error + " (HTTP " + req.responseCode + ")";
                req.Dispose();
                yield break;
            }

            byte[] head = req.downloadHandler != null ? req.downloadHandler.data : null;
            string cr = req.GetResponseHeader("Content-Range");
            req.Dispose();

            if (head == null || head.Length < 1024)
            {
                lastError = "头部数据为空";
                yield break;
            }

            fileLength = ParseContentRange(cr);

            // 头部按块切分放进缓存，后面就不用重复请求这一段
            int blockCount = (head.Length + BlockSize - 1) / BlockSize;
            for (int b = 0; b < blockCount; b++)
            {
                int off = b * BlockSize;
                int len = Math.Min(BlockSize, head.Length - off);
                byte[] chunk = new byte[len];
                Buffer.BlockCopy(head, off, chunk, 0, len);
                blocks[b * (long)BlockSize] = chunk;
            }
            fetchCursor = (long)blockCount * BlockSize;

            mp4 = new Mp4Aac();
            if (!mp4.Parse(head, head.Length))
            {
                lastError = "MP4 解析失败: " + mp4.Error;
                yield break;
            }
            if (mp4.DecoderSpecificInfo == null || mp4.FrameCount == 0)
            {
                lastError = "没有可解码的音轨";
                yield break;
            }

            try
            {
                decoder = new SharpJaad.AAC.Decoder(mp4.DecoderSpecificInfo);
                sample = new SharpJaad.AAC.SampleBuffer();
                sample.SetBigEndian(false);
            }
            catch (Exception e)
            {
                lastError = "解码器初始化失败: " + e.Message;
                yield break;
            }

            SampleRate = mp4.SampleRate;
            BitsPerSample = 16;
            Channels = mp4.Channels;

            ring = new byte[Math.Max(BytesPerSecond * 12, 1024 * 1024)];   // 12 秒环形缓冲

            // 先解两帧，确认实际输出声道数（单声道源解出来是双声道）
            for (int i = 0; i < 2 && i < mp4.FrameCount; i++)
            {
                if (!HasFrame(i)) break;
                DecodeOne(i);
            }
            if (sample != null && sample.Channels > 0) Channels = sample.Channels;

            headerLoaded = true;
        }

        static long ParseContentRange(string cr)
        {
            // 形如 "bytes 0-1048575/40036017"
            if (string.IsNullOrEmpty(cr)) return -1;
            int slash = cr.LastIndexOf('/');
            if (slash < 0 || slash + 1 >= cr.Length) return -1;
            long v;
            if (long.TryParse(cr.Substring(slash + 1).Trim(), out v)) return v;
            return -1;
        }

        // ---------------------------------------------------------------- 网络：按需补齐后续块

        public IEnumerator NetRoutine()
        {
            int idle = 0;
            while (!disposed)
            {
                if (headerLoaded && !eos && NeedsMoreData())
                {
                    long start = fetchCursor;
                    if (fileLength > 0 && start >= fileLength) { yield return null; continue; }

                    long end = start + BlockSize - 1;
                    if (fileLength > 0 && end >= fileLength) end = fileLength - 1;

                    UnityWebRequest req = UnityWebRequest.Get(url);
                    req.SetRequestHeader("Range", "bytes=" + start + "-" + end);
                    req.SetRequestHeader("User-Agent", "okhttp/4.9.0");
                    req.timeout = 25;

                    yield return req.SendWebRequest();

                    if (disposed) { req.Dispose(); yield break; }

                    if (req.result == UnityWebRequest.Result.Success || req.responseCode == 206)
                    {
                        byte[] data = req.downloadHandler != null ? req.downloadHandler.data : null;
                        if (data != null && data.Length > 0)
                        {
                            lock (blockGate) { blocks[start] = data; }
                            fetchCursor = end + 1;
                            idle = 0;
                        }
                        else { fetchErrors++; }
                    }
                    else
                    {
                        fetchErrors++;
                        lastError = "取数据块失败: " + req.error;
                        idle++;
                        req.Dispose();
                        yield return new WaitForSecondsRealtime(Mathf.Min(2f, 0.3f * idle));   // 退避，别打爆 CDN
                        continue;
                    }
                    req.Dispose();
                }
                else
                {
                    idle = 0;
                    yield return null;
                }
            }
        }

        bool NeedsMoreData()
        {
            if (mp4 == null || nextFrame >= mp4.FrameCount) return false;

            long need = (long)(mp4.Offsets[nextFrame] + BytesPerSecond * AheadSeconds);
            if (fileLength > 0 && need > fileLength) need = fileLength;

            long have = 0;
            lock (blockGate) { have = fetchCursor; }
            return have < need;
        }

        /// <summary>跳到某个块的起点重新下载（seek 之后调用）。</summary>
        void ResetFetchCursor(long bytePos)
        {
            if (bytePos < 0) bytePos = 0;
            long aligned = (bytePos / BlockSize) * BlockSize;
            fetchCursor = aligned;
        }

        // ---------------------------------------------------------------- 解码（主线程，按预算）

        public void Pump(double targetSeconds, int budgetMs)
        {
            if (!headerLoaded || decoder == null || disposed || ring == null) return;

            int bps = BytesPerSecond;
            if (bps <= 0) return;

            Stopwatch sw = Stopwatch.StartNew();
            while (nextFrame < mp4.FrameCount)
            {
                int buffered;
                lock (ringGate) buffered = ringCount;
                if ((double)buffered / bps >= targetSeconds) break;
                if (sw.ElapsedMilliseconds > budgetMs) break;
                if (!HasFrame(nextFrame)) break;          // 数据还没下载到，等网络协程

                DecodeOne(nextFrame);
            }

            if (nextFrame >= mp4.FrameCount && !eos) eos = true;
        }

        bool HasFrame(int i)
        {
            if (mp4 == null || i < 0 || i >= mp4.FrameCount) return false;
            byte[] buf; int off, len;
            return TryGetFrame(i, out buf, out off, out len);
        }

        bool TryGetFrame(int i, out byte[] buf, out int offset, out int len)
        {
            buf = null; offset = 0; len = 0;

            long off = mp4.Offsets[i];
            int size = mp4.Sizes[i];
            if (size <= 0) { len = 0; return false; }
            if (size > scratch.Length) scratch = new byte[size];

            long b0 = off / BlockSize;
            long b1 = (off + size - 1) / BlockSize;

            if (b0 == b1)
            {
                byte[] blk;
                lock (blockGate)
                {
                    if (!blocks.TryGetValue(b0 * BlockSize, out blk)) return false;
                }
                int local = (int)(off - b0 * BlockSize);
                if (local + size > blk.Length) return false;
                buf = blk; offset = local; len = size;
                return true;
            }

            // 跨块：拼到 scratch
            int written = 0;
            for (long b = b0; b <= b1; b++)
            {
                byte[] blk;
                lock (blockGate)
                {
                    if (!blocks.TryGetValue(b * BlockSize, out blk)) return false;
                }
                int from = (int)(Math.Max(off, b * BlockSize) - b * BlockSize);
                int to = (int)(Math.Min(off + size, (b + 1) * BlockSize) - b * BlockSize);
                if (to > blk.Length) to = blk.Length;
                if (to <= from) continue;
                int n = Math.Min(to - from, size - written);
                Buffer.BlockCopy(blk, from, scratch, written, n);
                written += n;
                if (written >= size) break;
            }
            if (written < size) return false;

            buf = scratch; offset = 0; len = size;
            return true;
        }

        void DecodeOne(int i)
        {
            byte[] buf; int off, len;
            if (!TryGetFrame(i, out buf, out off, out len)) { nextFrame = i + 1; return; }

            try
            {
                decoder.DecodeFrame(buf, off, len, sample);
                byte[] pcm = sample.Data;
                if (pcm != null && pcm.Length > 0) WriteRing(pcm, pcm.Length);
            }
            catch (Exception e)
            {
                if (string.IsNullOrEmpty(lastError)) lastError = "解码第 " + i + " 帧失败: " + e.Message;
            }

            nextFrame = i + 1;
        }

        // ---------------------------------------------------------------- 环形缓冲

        void WriteRing(byte[] data, int len)
        {
            lock (ringGate)
            {
                if (len > ring.Length)
                {
                    int drop = len - ring.Length;
                    Buffer.BlockCopy(data, drop, ring, 0, ring.Length);
                    ringRead = 0; ringWrite = 0; ringCount = ring.Length;
                    return;
                }

                int off = 0;
                while (off < len)
                {
                    int space = ring.Length - ringCount;
                    if (space <= 0) break;
                    int chunk = Math.Min(space, Math.Min(len - off, ring.Length - ringWrite));
                    Buffer.BlockCopy(data, off, ring, ringWrite, chunk);
                    ringWrite = (ringWrite + chunk) % ring.Length;
                    ringCount += chunk;
                    off += chunk;
                }
            }
        }

        /// <summary>音频线程调用：把环形缓冲里的 16bit PCM 转成 float 填满 data。</summary>
        public void ReadPcm(float[] data)
        {
            if (ring == null || Channels <= 0) { Array.Clear(data, 0, data.Length); return; }

            int got = 0;
            lock (ringGate)
            {
                int needSamples = Math.Min(data.Length, ringCount / 2);
                int remaining = needSamples;
                int dst = 0;

                while (remaining > 0)
                {
                    int contig = (ring.Length - ringRead) / 2;
                    if (contig <= 0) { ringRead = 0; contig = ring.Length / 2; }
                    int take = Math.Min(remaining, contig);
                    for (int i = 0; i < take; i++)
                    {
                        int o = ringRead + i * 2;
                        short s = (short)(ring[o] | (ring[o + 1] << 8));
                        data[dst++] = s / 32768f;
                    }
                    ringRead = (ringRead + take * 2) % ring.Length;
                    ringCount -= take * 2;
                    remaining -= take;
                }

                got = needSamples;
                // 进度以「真正被音频线程取走」的采样计，而不是解码进度，避免进度条超前
                if (got > 0) playedFrames += got / Channels;
                else underruns++;
            }

            for (int i = got; i < data.Length; i++) data[i] = 0f;
        }

        // ---------------------------------------------------------------- 定位

        public void Seek(double seconds)
        {
            if (!headerLoaded || mp4 == null) return;
            if (seconds < 0) seconds = 0;

            double fd = mp4.FrameDuration;
            int target = (int)(seconds / fd);
            if (target > mp4.FrameCount - 1) target = mp4.FrameCount - 1;
            if (target < 0) target = 0;

            // 往前退两帧，消掉 MDCT 重叠窗口的影响
            nextFrame = Math.Max(0, target - 2);

            lock (ringGate) { ringRead = 0; ringWrite = 0; ringCount = 0; }

            playedFrames = (long)(target * (double)mp4.FrameSamples);

            long keepFrom = (mp4.Offsets[nextFrame] / BlockSize) * BlockSize - BlockSize;
            if (keepFrom < 0) keepFrom = 0;

            lock (blockGate)
            {
                List<long> drop = null;
                foreach (long k in blocks.Keys)
                {
                    if (k < keepFrom || k > mp4.Offsets[nextFrame] + (long)(BytesPerSecond * 5))
                    {
                        if (drop == null) drop = new List<long>();
                        drop.Add(k);
                    }
                }
                if (drop != null) for (int i = 0; i < drop.Count; i++) blocks.Remove(drop[i]);
            }

            ResetFetchCursor(mp4.Offsets[nextFrame]);
            eos = false;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            decoder = null;
            sample = null;
            lock (blockGate) blocks.Clear();
            ring = null;
        }
    }
}
