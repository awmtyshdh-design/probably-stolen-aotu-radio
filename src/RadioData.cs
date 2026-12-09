using System;

namespace AotuRadio
{
    /// <summary>一期节目。字段名与 data/channels.json 保持一致（短名以缩小文件体积）。</summary>
    [Serializable]
    public class Episode
    {
        public string t;   // 标题
        public string d;   // 发布日期 yyyy-MM-dd
        public int s;      // 时长（秒）
        public string u;   // 音频直链（CDN，无需鉴权）
        public string f;   // 格式：mp3 / m4a
        public long p;     // 播放量
        public int vip;    // 1 = 平台标记为会员专享（音频直链同样可播）
    }

    [Serializable]
    public class Station
    {
        public int id;
        public string name;
        public string about;
        public string cover;
        public Episode[] episodes = new Episode[0];
    }

    [Serializable]
    public class RadioLibrary
    {
        public string generated;
        public string source;
        public Station[] stations = new Station[0];
    }
}
