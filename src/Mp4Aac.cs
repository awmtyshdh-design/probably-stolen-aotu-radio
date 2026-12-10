using System;
using System.Collections.Generic;

namespace AotuRadio
{
    /// <summary>
    /// 极简 MP4 解析：只为一个目的服务——从 moov 里取出 AAC 解码配置（AudioSpecificConfig）
    /// 和逐帧的字节位置表，让播放器能只按需要的字节区间去拉数据，而不是整期下载。
    ///
    /// 支持 stco / co64 / stsc / stsz / stts。不支持分片 MP4、编辑列表、多个音频轨。
    /// 播客 CDN 输出的是普通 M4A（ftyp 后紧跟 moov），实测 6/6 样本如此。
    /// </summary>
    public class Mp4Aac
    {
        public byte[] DecoderSpecificInfo;
        public int SampleRate = 44100;
        public int Channels = 2;
        public int FrameSamples = 1024;
        public double Duration;
        public long[] Offsets;
        public int[] Sizes;
        public string Error = "";

        public int FrameCount { get { return Sizes == null ? 0 : Sizes.Length; } }

        /// <summary>单帧时长（秒）。AAC-LC 固定 1024 采样。</summary>
        public double FrameDuration
        {
            get { return SampleRate > 0 ? (double)FrameSamples / SampleRate : 1024.0 / 44100.0; }
        }

        // ---------------------------------------------------------------- 入口

        /// <summary>解析从文件头开始的 length 字节。</summary>
        public bool Parse(byte[] data, int length)
        {
            if (data == null || length < 16) { Error = "头部数据不足"; return false; }

            int pos = 0;
            while (pos + 8 <= length)
            {
                long size = ReadU32(data, pos);
                int type = ReadI32(data, pos + 4);
                int header = 8;

                if (size == 1)
                {
                    if (pos + 16 > length) break;
                    size = (long)ReadU64(data, pos + 8);
                    header = 16;
                }
                else if (size == 0)
                {
                    size = length - pos;
                }

                if (size < header) break;

                if (type == FourCC("moov"))
                {
                    int body = pos + header;
                    int bodyLen = (int)Math.Min(size - header, length - body);
                    return ParseMoov(data, body, bodyLen);
                }

                pos += (int)size;
            }

            Error = "前 " + length + " 字节内没有 moov（该文件的 moov 可能在尾部）";
            return false;
        }

        // ---------------------------------------------------------------- moov / trak / mdia

        bool ParseMoov(byte[] d, int start, int len)
        {
            int p = start, end = start + len;
            while (p + 8 <= end)
            {
                long size = ReadU32(d, p);
                int type = ReadI32(d, p + 4);
                if (size < 8) break;
                int body = p + 8;
                int bodyLen = (int)Math.Min(size - 8, end - body);

                if (type == FourCC("trak"))
                {
                    if (ParseTrak(d, body, bodyLen)) return true;   // 第一个能解出来的音轨就用它
                }

                p += (int)size;
            }
            Error = "moov 里没有可用的音频轨";
            return false;
        }

        bool ParseTrak(byte[] d, int start, int len)
        {
            int p = start, end = start + len;
            while (p + 8 <= end)
            {
                long size = ReadU32(d, p);
                int type = ReadI32(d, p + 4);
                if (size < 8) break;
                int body = p + 8;
                int bodyLen = (int)Math.Min(size - 8, end - body);

                if (type == FourCC("mdia"))
                {
                    string err;
                    bool ok = ParseMdia(d, body, bodyLen, out err);
                    if (ok) return true;
                    if (!string.IsNullOrEmpty(err)) Error = err;
                }

                p += (int)size;
            }
            return false;
        }

        bool ParseMdia(byte[] d, int start, int len, out string err)
        {
            err = "";
            int p = start, end = start + len;
            bool isSound = false;
            int stblStart = -1, stblLen = 0;

            while (p + 8 <= end)
            {
                long size = ReadU32(d, p);
                int type = ReadI32(d, p + 4);
                if (size < 8) break;
                int body = p + 8;
                int bodyLen = (int)Math.Min(size - 8, end - body);

                if (type == FourCC("hdlr") && bodyLen >= 12)
                {
                    int handler = ReadI32(d, body + 8);        // version/flags(4) + pre_defined(4) + handler_type(4)
                    isSound = handler == FourCC("soun");
                }
                else if (type == FourCC("minf"))
                {
                    int mp = body, mend = body + bodyLen;
                    while (mp + 8 <= mend)
                    {
                        long ms = ReadU32(d, mp);
                        int mt = ReadI32(d, mp + 4);
                        if (ms < 8) break;
                        if (mt == FourCC("stbl"))
                        {
                            stblStart = mp + 8;
                            stblLen = (int)Math.Min(ms - 8, mend - stblStart);
                            break;
                        }
                        mp += (int)ms;
                    }
                }

                p += (int)size;
            }

            if (!isSound) return false;
            if (stblStart < 0) { err = "音轨缺 stbl"; return false; }

            string e;
            bool ok = ParseStbl(d, stblStart, stblLen, out e);
            if (!ok) err = e;
            return ok;
        }

        // ---------------------------------------------------------------- stbl

        bool ParseStbl(byte[] d, int start, int len, out string err)
        {
            err = "";
            int p = start, end = start + len;

            int[] sizes = null;
            long[] chunkOffsets = null;
            int[,] stsc = null;
            int stscCount = 0;
            long totalSamples = 0;

            while (p + 8 <= end)
            {
                long size = ReadU32(d, p);
                int type = ReadI32(d, p + 4);
                if (size < 8) break;
                int body = p + 8;
                int bodyLen = (int)Math.Min(size - 8, end - body);

                if (type == FourCC("stsd"))
                {
                    if (!ParseStsd(d, body, bodyLen))
                    {
                        err = string.IsNullOrEmpty(Error) ? "stsd 里没有 AAC 配置" : Error;
                        return false;
                    }
                }
                else if (type == FourCC("stsz"))
                {
                    int sampleSize = (int)ReadU32(d, body + 4);
                    int count = (int)ReadU32(d, body + 8);
                    sizes = new int[count];
                    if (sampleSize != 0)
                    {
                        for (int i = 0; i < count; i++) sizes[i] = sampleSize;
                    }
                    else
                    {
                        for (int i = 0; i < count; i++) sizes[i] = (int)ReadU32(d, body + 12 + i * 4);
                    }
                }
                else if (type == FourCC("stco") || type == FourCC("co64"))
                {
                    int count = (int)ReadU32(d, body + 4);
                    chunkOffsets = new long[count];
                    bool wide = type == FourCC("co64");
                    for (int i = 0; i < count; i++)
                        chunkOffsets[i] = wide ? (long)ReadU64(d, body + 8 + i * 8) : (long)ReadU32(d, body + 8 + i * 4);
                }
                else if (type == FourCC("stsc"))
                {
                    stscCount = (int)ReadU32(d, body + 4);
                    stsc = new int[stscCount, 2];
                    for (int i = 0; i < stscCount; i++)
                    {
                        stsc[i, 0] = (int)ReadU32(d, body + 8 + i * 12);      // first_chunk (1-based)
                        stsc[i, 1] = (int)ReadU32(d, body + 12 + i * 12);     // samples_per_chunk
                    }
                }
                else if (type == FourCC("stts"))
                {
                    int count = (int)ReadU32(d, body + 4);
                    for (int i = 0; i < count; i++)
                    {
                        long sc = ReadU32(d, body + 8 + i * 8);
                        totalSamples += sc;
                    }
                }

                p += (int)size;
            }

            if (sizes == null || sizes.Length == 0) { err = "缺 stsz"; return false; }
            if (chunkOffsets == null) { err = "缺 stco/co64"; return false; }

            // 展开成逐帧绝对偏移
            Offsets = new long[sizes.Length];
            int sample = 0;
            for (int c = 0; c < chunkOffsets.Length && sample < sizes.Length; c++)
            {
                int perChunk = SamplesPerChunk(stsc, stscCount, c + 1);
                long off = chunkOffsets[c];
                for (int i = 0; i < perChunk && sample < sizes.Length; i++)
                {
                    Offsets[sample] = off;
                    off += sizes[sample];
                    sample++;
                }
            }
            Sizes = sizes;

            if (totalSamples > 0 && SampleRate > 0)
                Duration = (double)totalSamples / SampleRate;
            else if (SampleRate > 0)
                Duration = (double)sizes.Length * FrameSamples / SampleRate;

            return true;
        }

        static int SamplesPerChunk(int[,] stsc, int count, int chunkIndex)
        {
            if (stsc == null || count == 0) return 0;
            int result = stsc[0, 1];
            for (int i = 0; i < count; i++)
            {
                if (stsc[i, 0] <= chunkIndex) result = stsc[i, 1];
                else break;
            }
            return result;
        }

        // ---------------------------------------------------------------- stsd → mp4a → esds → ASC

        bool ParseStsd(byte[] d, int start, int len)
        {
            int p = start + 8;                       // version/flags(4) + entry_count(4)
            int end = start + len;

            if (p + 8 > end) { Error = "stsd 太短"; return false; }

            int entrySize = (int)ReadU32(d, p);
            int format = ReadI32(d, p + 4);
            if (entrySize < 8) { Error = "stsd 条目大小异常"; return false; }

            if (format != FourCC("mp4a")) { Error = "音轨不是 mp4a（" + FourCCName(format) + "）"; return false; }

            // AudioSampleEntry：8 字节 box 头 + 28 字节固定字段，之后才是 esds 之类的子 box
            int child = p + 36;
            int entryEnd = p + entrySize;
            if (child > entryEnd) { Error = "mp4a 条目太短"; return false; }

            while (child + 8 <= entryEnd)
            {
                long size = ReadU32(d, child);
                int type = ReadI32(d, child + 4);
                if (size < 8) break;

                if (type == FourCC("esds"))
                {
                    return ParseEsds(d, child + 8, (int)Math.Min(size - 8, entryEnd - child - 8));
                }

                child += (int)size;
            }

            Error = "mp4a 里没有 esds";
            return false;
        }

        bool ParseEsds(byte[] d, int start, int len)
        {
            int p = start + 4;      // 跳过 version/flags
            int end = start + len;

            // ES_Descriptor
            if (p >= end || d[p] != 0x03) { Error = "esds 结构异常"; return false; }
            p++;
            int esLen;
            p = ReadDescriptorLength(d, p, end, out esLen);
            p += 2;                 // ES_ID
            if (p >= end) { Error = "esds 截断"; return false; }

            int flags = d[p++];
            if ((flags & 0x80) != 0) p += 2;        // streamDependenceFlag
            if ((flags & 0x40) != 0) { p = ReadDescriptorLength(d, p, end, out esLen); p += esLen; }
            if ((flags & 0x20) != 0) p += 2;        // OCRstreamFlag

            // DecoderConfigDescriptor
            if (p >= end || d[p] != 0x04) { Error = "esds 缺 DecoderConfig"; return false; }
            p++;
            int dcLen;
            p = ReadDescriptorLength(d, p, end, out dcLen);
            p += 13;                                // objectType(1)+streamType(1)+bufferSize(3)+maxBitrate(4)+avgBitrate(4)

            // DecoderSpecificInfo
            if (p >= end || d[p] != 0x05) { Error = "esds 缺 DecoderSpecificInfo"; return false; }
            p++;
            int dsiLen;
            p = ReadDescriptorLength(d, p, end, out dsiLen);
            if (p + dsiLen > end || dsiLen <= 0) { Error = "DecoderSpecificInfo 越界"; return false; }

            DecoderSpecificInfo = new byte[dsiLen];
            Buffer.BlockCopy(d, p, DecoderSpecificInfo, 0, dsiLen);

            return ApplyAsc(DecoderSpecificInfo);
        }

        static int ReadDescriptorLength(byte[] d, int p, int end, out int value)
        {
            value = 0;
            for (int i = 0; i < 4 && p < end; i++)
            {
                byte b = d[p++];
                value = (value << 7) | (b & 0x7F);
                if ((b & 0x80) == 0) break;
            }
            return p;
        }

        /// <summary>解析 AudioSpecificConfig：5bit objectType + 4bit 采样率索引 + 4bit 声道配置。</summary>
        bool ApplyAsc(byte[] asc)
        {
            if (asc == null || asc.Length < 2) { Error = "ASC 太短"; return false; }

            int bits = (asc[0] << 8) | asc[1];
            int objectType = (bits >> 11) & 0x1F;
            int sfIndex = (bits >> 7) & 0x0F;
            int chConfig = (bits >> 3) & 0x0F;

            int[] rates = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };

            if (sfIndex == 0x0F)
            {
                // 显式采样率：24 bit
                SampleRate = ((bits & 0x7F) << 17) | (asc[2] << 9) | (asc[3] << 1) | ((asc[4] >> 7) & 1);
            }
            else if (sfIndex < rates.Length)
            {
                SampleRate = rates[sfIndex];
            }
            else
            {
                Error = "采样率索引非法: " + sfIndex;
                return false;
            }

            Channels = chConfig == 0 ? 2 : chConfig;
            FrameSamples = 1024;
            return true;
        }

        // ---------------------------------------------------------------- 小工具

        static int FourCC(string s)
        {
            return (s[0] << 24) | (s[1] << 16) | (s[2] << 8) | s[3];
        }

        static string FourCCName(int v)
        {
            return new string(new[]
            {
                (char)((v >> 24) & 0xFF), (char)((v >> 16) & 0xFF),
                (char)((v >> 8) & 0xFF), (char)(v & 0xFF)
            });
        }

        static uint ReadU32(byte[] d, int p)
        {
            return (uint)((d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3]);
        }

        static int ReadI32(byte[] d, int p)
        {
            return (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3];
        }

        static ulong ReadU64(byte[] d, int p)
        {
            return ((ulong)ReadU32(d, p) << 32) | ReadU32(d, p + 4);
        }
    }
}
