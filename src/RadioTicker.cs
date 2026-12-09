using UnityEngine;
using UnityEngine.UI;

namespace AotuRadio
{
    /// <summary>每帧驱动：快捷键、播放进度、窗口重建。</summary>
    public class RadioTicker : MonoBehaviour
    {
        static RadioTicker instance;

        AotuRadioMod mod;
        float acc;

        public static void Create(AotuRadioMod m)
        {
            if (instance != null) { instance.mod = m; return; }

            var go = new GameObject("AotuRadio.Ticker");
            Object.DontDestroyOnLoad(go);
            instance = go.AddComponent<RadioTicker>();
            instance.mod = m;
        }

        void Update()
        {
            AotuRadioMod m = mod;
            if (m == null || m.Player == null) return;

            if (!IsTyping() && !KeyBindHelper.SuppressHotkeys && Input.GetKeyDown(m.Hotkey))
            {
                RadioWindow.Toggle(m);
            }

            m.Player.Tick();

            if (RadioWindow.RebuildPending) RadioWindow.TickRebuild(m);

            acc += Time.unscaledDeltaTime;
            if (acc >= 0.25f)
            {
                acc = 0f;
                RadioWindow.Refresh(m);
            }

            if (!selfTestChecked)
            {
                selfTestChecked = true;
                m.MaybeSelfTest();
                m.MaybeLoadCache();
                m.MaybeSyncOnce();
            }

            // 节目表同步（协程）跑完：应用新数据并重建列表
            if (RadioSync.Pump(m)) RadioWindow.RequestRebuild();
        }

        bool selfTestChecked;

        /// <summary>在输入框里打字时不要抢按键。</summary>
        static bool IsTyping()
        {
            var es = UnityEngine.EventSystems.EventSystem.current;
            if (es == null) return false;
            GameObject selected = es.currentSelectedGameObject;
            if (selected == null) return false;
            return selected.GetComponent<InputField>() != null;
        }
    }
}
