using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AotuRadio
{
    /// <summary>
    /// 用 Windows 自带的 Media Foundation 直接解 AAC（.lrn.m4a）：从 https URL 流式读 PCM，灌进 AudioClip。
    /// 为什么绕开 VideoPlayer：Unity 的 VideoPlayer 对「纯音频的远端 mp4」一律 cannot play url；
    /// 为什么绕开 UnityWebRequestMultimedia：它在 Windows 上不支持 AAC，而且必须整段下载完才出声。
    ///
    /// 线程模型：ReadSample 在主线程 Tick 里按时间预算泵；PCMReaderCallback 在音频线程只做环形缓冲拷贝。
    /// </summary>
    public class MfAudio : IDisposable
    {
        // ---- Media Foundation 常量 ----
        const uint MF_VERSION = 0x00020070;
        const uint MFSTARTUP_FULL = 0;
        const uint MF_SOURCE_READER_FIRST_AUDIO_STREAM = 0xFFFFFFFD;
        const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;

        static Guid MFMediaType_Audio = new Guid("73647561-0000-0010-8000-00AA00389B71");
        static Guid MFAudioFormat_PCM = new Guid("00000001-0000-0010-8000-00AA00389B71");
        static Guid MF_MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        static Guid MF_MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        static Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        static Guid MF_MT_AUDIO_NUM_CHANNELS = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a");
        static Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");

        [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
        static extern void MFStartup(uint version, uint flags);

        [DllImport("mfreadwrite.dll", ExactSpelling = true, PreserveSig = false, CharSet = CharSet.Unicode)]
        static extern void MFCreateSourceReaderFromURL(string url, IMFAttributes attributes, out IMFSourceReader reader);

        [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
        static extern void MFCreateMediaType(out IMFMediaType type);

        static bool mfStarted;

        // ---------------------------------------------------------------- COM 接口
        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
        interface IMFAttributes
        {
            [PreserveSig] int GetItem(ref Guid key, IntPtr value);
            [PreserveSig] int GetItemType(ref Guid key, out int type);
            [PreserveSig] int CompareItem(ref Guid key, IntPtr value, out bool result);
            [PreserveSig] int Compare(IMFAttributes theirs, int match, out bool result);
            [PreserveSig] int GetUINT32(ref Guid key, out uint value);
            [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
            [PreserveSig] int GetDouble(ref Guid key, out double value);
            [PreserveSig] int GetGUID(ref Guid key, out Guid value);
            [PreserveSig] int GetStringLength(ref Guid key, out uint length);
            [PreserveSig] int GetString(ref Guid key, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder value, uint size, IntPtr length);
            [PreserveSig] int GetAllocatedString(ref Guid key, out IntPtr value, out uint length);
            [PreserveSig] int GetBlobSize(ref Guid key, out uint size);
            [PreserveSig] int GetBlob(ref Guid key, [Out] byte[] value, uint size, IntPtr blobSize);
            [PreserveSig] int GetAllocatedBlob(ref Guid key, out IntPtr value, out uint size);
            [PreserveSig] int GetUnknown(ref Guid key, ref Guid riid, out IntPtr value);
            [PreserveSig] int SetItem(ref Guid key, IntPtr value);
            [PreserveSig] int DeleteItem(ref Guid key);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid key, uint value);
            [PreserveSig] int SetUINT64(ref Guid key, ulong value);
            [PreserveSig] int SetDouble(ref Guid key, double value);
            [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
            [PreserveSig] int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
            [PreserveSig] int SetBlob(ref Guid key, byte[] value, uint size);
            [PreserveSig] int SetUnknown(ref Guid key, [MarshalAs(UnmanagedType.IUnknown)] object value);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetItemByIndex(uint index, out Guid key, IntPtr value);
            [PreserveSig] int CopyAllItems(IMFAttributes dest);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
        interface IMFMediaType : IMFAttributes { }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
        interface IMFSourceReader
        {
            [PreserveSig] int GetStreamSelection(uint index, out bool selected);
            [PreserveSig] int SetStreamSelection(uint index, bool selected);
            [PreserveSig] int GetNativeMediaType(uint index, uint typeIndex, out IMFMediaType type);
            [PreserveSig] int GetCurrentMediaType(uint index, out IMFMediaType type);
            [PreserveSig] int SetCurrentMediaType(uint index, IntPtr reserved, IMFMediaType type);
            [PreserveSig] int SetCurrentPosition(ref Guid format, IntPtr position);
            [PreserveSig] int ReadSample(uint index, uint flags, out uint actualStream, out uint flagsOut, out long timestamp, out IMFSample sample);
            [PreserveSig] int Flush(uint index);
            [PreserveSig] int GetServiceForStream(uint index, ref Guid service, ref Guid riid, out IntPtr obj);
            [PreserveSig] int GetPresentationAttribute(uint index, ref Guid attribute, IntPtr value);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
        interface IMFSample
        {
            [PreserveSig] int GetItem(ref Guid key, IntPtr value);
            [PreserveSig] int GetItemType(ref Guid key, out int type);
            [PreserveSig] int CompareItem(ref Guid key, IntPtr value, out bool result);
            [PreserveSig] int Compare(IMFAttributes theirs, int match, out bool result);
            [PreserveSig] int GetUINT32(ref Guid key, out uint value);
            [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
            [PreserveSig] int GetDouble(ref Guid key, out double value);
            [PreserveSig] int GetGUID(ref Guid key, out Guid value);
            [PreserveSig] int GetStringLength(ref Guid key, out uint length);
            [PreserveSig] int GetString(ref Guid key, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder value, uint size, IntPtr length);
            [PreserveSig] int GetAllocatedString(ref Guid key, out IntPtr value, out uint length);
            [PreserveSig] int GetBlobSize(ref Guid key, out uint size);
            [PreserveSig] int GetBlob(ref Guid key, [Out] byte[] value, uint size, IntPtr blobSize);
            [PreserveSig] int GetAllocatedBlob(ref Guid key, out IntPtr value, out uint size);
            [PreserveSig] int GetUnknown(ref Guid key, ref Guid riid, out IntPtr value);
            [PreserveSig] int SetItem(ref Guid key, IntPtr value);
            [PreserveSig] int DeleteItem(ref Guid key);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid key, uint value);
            [PreserveSig] int SetUINT64(ref Guid key, ulong value);
            [PreserveSig] int SetDouble(ref Guid key, double value);
            [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
            [PreserveSig] int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
            [PreserveSig] int SetBlob(ref Guid key, byte[] value, uint size);
            [PreserveSig] int SetUnknown(ref Guid key, [MarshalAs(UnmanagedType.IUnknown)] object value);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetItemByIndex(uint index, out Guid key, IntPtr value);
            [PreserveSig] int CopyAllItems(IMFAttributes dest);
            [PreserveSig] int GetSampleFlags(out uint flags);
            [PreserveSig] int SetSampleFlags(uint flags);
            [PreserveSig] int GetSampleTime(out long time);
            [PreserveSig] int SetSampleTime(long time);
            [PreserveSig] int GetSampleDuration(out long duration);
            [PreserveSig] int SetSampleDuration(long duration);
            [PreserveSig] int GetBufferCount(out uint count);
            [PreserveSig] int GetBufferByIndex(uint index, out IMFMediaBuffer buffer);
            [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
            [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);
            [PreserveSig] int RemoveBufferByIndex(uint index);
            [PreserveSig] int RemoveAllBuffers();
            [PreserveSig] int GetTotalLength(out uint length);
            [PreserveSig] int CopyToBuffer(IMFMediaBuffer buffer);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045FA593-8799-42b8-BC8D-8968C6453507")]
        interface IMFMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr buffer, out uint maxLength, out uint currentLength);
            [PreserveSig] int Unlock();
            [PreserveSig] int GetCurrentLength(out uint length);
            [PreserveSig] int SetCurrentLength(uint length);
            [PreserveSig] int GetMaxLength(out uint length);
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        struct PropVariant
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public long hVal;
        }

        // ---------------------------------------------------------------- 状态

        IMFSourceReader reader;
        readonly object gate = new object();

        byte[] ring;            // 环形缓冲（PCM 16bit interleaved）
        int ringRead, ringWrite, ringCount;
        bool eos;
        bool disposed;

        long playedFrames;      // 已交给音频线程的帧数（用于进度 / seek 定位）
        int underruns;
        string lastError = "";

        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        public int BitsPerSample { get; private set; }
        public bool EndOfStream { get { return eos; } }
        public string LastError { get { return lastError; } }

        public double BufferedSeconds
        {
            get
            {
                int bps = BytesPerSecond;
                if (bps <= 0) return 0;
                lock (gate) return (double)ringCount / bps;
            }
        }

        public double PositionSeconds
        {
            get { return SampleRate > 0 ? (double)playedFrames / SampleRate : 0; }
        }

        int BytesPerSecond { get { return SampleRate * Channels * (BitsPerSample / 8); } }
        int BytesPerFrame { get { return Channels * (BitsPerSample / 8); } }

        // ---------------------------------------------------------------- 打开 / 关闭

        public bool Open(string url)
        {
            try
            {
                if (!mfStarted) { MFStartup(MF_VERSION, MFSTARTUP_FULL); mfStarted = true; }

                MFCreateSourceReaderFromURL(url, null, out reader);

                IMFMediaType pcm;
                MFCreateMediaType(out pcm);
                Guid major = MFMediaType_Audio, sub = MFAudioFormat_PCM;
                pcm.SetGUID(ref MF_MT_MAJOR_TYPE, ref major);
                pcm.SetGUID(ref MF_MT_SUBTYPE, ref sub);
                int hr = reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, IntPtr.Zero, pcm);
                if (hr != 0) { lastError = "设置 PCM 输出失败 hr=0x" + hr.ToString("x8"); return false; }

                IMFMediaType cur;
                reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, out cur);
                uint rate = GetU32(cur, MF_MT_AUDIO_SAMPLES_PER_SECOND);
                uint ch = GetU32(cur, MF_MT_AUDIO_NUM_CHANNELS);
                uint bits = GetU32(cur, MF_MT_AUDIO_BITS_PER_SAMPLE);
                if (rate == 0 || ch == 0 || bits == 0) { lastError = "读不到音频格式"; return false; }

                SampleRate = (int)rate;
                Channels = (int)ch;
                BitsPerSample = (int)bits;

                int ringBytes = BytesPerSecond * 12;   // 12 秒环形缓冲
                ring = new byte[ringBytes];
                return true;
            }
            catch (Exception e)
            {
                lastError = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        // ---------------------------------------------------------------- 泵数据（主线程）

        /// <summary>把缓冲补到 targetSeconds，最多花 budgetMs 毫秒，避免卡主线程。</summary>
        public void Pump(double targetSeconds, int budgetMs)
        {
            if (disposed || reader == null || ring == null) return;
            if (eos && ringCount >= ring.Length) return;

            var sw = Stopwatch.StartNew();
            while (!eos && BufferedSeconds < targetSeconds)
            {
                if (sw.ElapsedMilliseconds > budgetMs) break;
                if (!ReadOneSample()) break;
            }
        }

        bool ReadOneSample()
        {
            uint actual, flags;
            long ts;
            IMFSample sample;
            int hr;
            try { hr = reader.ReadSample(MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0, out actual, out flags, out ts, out sample); }
            catch (Exception e) { lastError = e.Message; eos = true; return false; }

            if (hr != 0) { lastError = "ReadSample hr=0x" + hr.ToString("x8"); eos = true; return false; }
            if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0) { eos = true; return false; }
            if (sample == null) return true;

            IMFMediaBuffer buf = null;
            try
            {
                if (sample.ConvertToContiguousBuffer(out buf) != 0) return true;

                IntPtr p;
                uint max, cur;
                if (buf.Lock(out p, out max, out cur) != 0) return true;
                try
                {
                    if (cur > 0)
                    {
                        if (scratch == null || scratch.Length < cur) scratch = new byte[cur];
                        Marshal.Copy(p, scratch, 0, (int)cur);
                        WriteRing(scratch, (int)cur);
                    }
                }
                finally { buf.Unlock(); }
                return true;
            }
            catch (Exception e) { lastError = e.Message; return false; }
            finally
            {
                if (buf != null) Marshal.ReleaseComObject(buf);
                Marshal.ReleaseComObject(sample);
            }
        }

        void WriteRing(byte[] data, int len)
        {
            lock (gate)
            {
                if (len > ring.Length)                        // 异常大包：只留最新的一段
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

        byte[] scratch;

        // ---------------------------------------------------------------- 音频线程

        /// <summary>PCMReaderCallback 里调用（音频线程）：把环形缓冲里的 16bit PCM 转成 float 填满 data。</summary>
        public void ReadPcm(float[] data)
        {
            int bpf = BytesPerFrame;
            if (bpf <= 0 || ring == null) { Array.Clear(data, 0, data.Length); return; }

            int needBytes = data.Length * 2;        // data 是 float 交错采样，每采样 2 字节 PCM
            int gotSamples = 0;

            lock (gate)
            {
                int availBytes = Math.Min(ringCount, needBytes);
                int totalSamples = availBytes / 2;   // 16bit 采样点数

                int dst = 0;
                int remaining = totalSamples;
                while (remaining > 0)
                {
                    int contig = (ring.Length - ringRead) / 2;      // 环形缓冲尾部还能连续读多少个采样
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

                gotSamples = totalSamples;
                if (gotSamples > 0) playedFrames += gotSamples / Channels;
                else underruns++;
            }

            for (int i = gotSamples; i < data.Length; i++) data[i] = 0f;   // 欠载补静音
        }

        // ---------------------------------------------------------------- 定位

        public void Seek(double seconds)
        {
            if (disposed || reader == null) return;
            long hundredNs = (long)(Math.Max(0, seconds) * 10000000.0);

            IntPtr pv = Marshal.AllocHGlobal(24);
            try
            {
                var v = new PropVariant();
                v.vt = 20;          // VT_I8
                v.hVal = hundredNs;
                Marshal.StructureToPtr(v, pv, false);
                Guid none = Guid.Empty;
                reader.SetCurrentPosition(ref none, pv);
            }
            catch (Exception e) { lastError = "seek 失败: " + e.Message; }
            finally { Marshal.FreeHGlobal(pv); }

            lock (gate) { ringCount = 0; ringRead = 0; ringWrite = 0; }
            eos = false;
            playedFrames = (long)(Math.Max(0, seconds) * SampleRate);
        }

        public int Underruns { get { return underruns; } }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { if (reader != null) { reader.Flush(MF_SOURCE_READER_FIRST_AUDIO_STREAM); Marshal.ReleaseComObject(reader); } }
            catch { }
            reader = null;
            ring = null;
        }

        static uint GetU32(IMFMediaType t, Guid key)
        {
            uint v;
            if (t.GetUINT32(ref key, out v) != 0) return 0;
            return v;
        }
    }
}
