using System;
using System.Collections.Generic;
using UnityEngine;

namespace AotuRadio
{
    /// <summary>
    /// 节目封面。像素风封面已经按 c_<id>.png 编进 DLL 资源，运行时解码成 Sprite 并缓存，
    /// 不再联网、也不再需要磁盘缓存。
    /// </summary>
    public static class CoverCache
    {
        static readonly Dictionary<int, Sprite> cache = new Dictionary<int, Sprite>();
        static Sprite blank;

        public static Sprite Get(int stationId)
        {
            Sprite s;
            if (cache.TryGetValue(stationId, out s)) return s;

            try
            {
                var asm = typeof(CoverCache).Assembly;
                using (var st = asm.GetManifestResourceStream("AotuRadio.covers.c_" + stationId + ".png"))
                {
                    if (st == null)
                    {
                        Debug.LogWarning("[AotuRadio] 缺少封面资源: c_" + stationId + ".png");
                        return Blank;
                    }

                    var buf = new byte[st.Length];
                    int read = 0;
                    while (read < buf.Length)
                    {
                        int n = st.Read(buf, read, buf.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }

                    var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    tex.LoadImage(buf);
                    tex.wrapMode = TextureWrapMode.Clamp;
                    tex.filterMode = FilterMode.Bilinear;   // 原始封面：正常缩放，别做成像素块
                    var sp = Sprite.Create(tex, new Rect(0f, 0f, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f);
                    cache[stationId] = sp;
                    return sp;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AotuRadio] 封面读取失败: " + stationId + " / " + e.Message);
                return Blank;
            }
        }

        /// <summary>灰底占位图：资源缺失时也不至于画出默认关闭图标。</summary>
        public static Sprite Blank
        {
            get
            {
                if (blank != null) return blank;
                var t = new Texture2D(4, 4, TextureFormat.RGBA32, false);
                var px = new Color32[16];
                for (int i = 0; i < px.Length; i++) px[i] = new Color32(150, 150, 150, 90);
                t.SetPixels32(px);
                t.Apply();
                blank = Sprite.Create(t, new Rect(0f, 0f, 4f, 4f), new Vector2(0.5f, 0.5f), 100f);
                return blank;
            }
        }
    }
}
