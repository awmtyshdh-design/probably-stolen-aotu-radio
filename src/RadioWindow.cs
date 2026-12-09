using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace AotuRadio
{
    /// <summary>
    /// 独立电台窗口（挂在 LAYER_OVERLAY 上，切场景不消失）。
    /// 改电台 / 翻页 / 改搜索词时只置一个标记，由 RadioTicker 在下一帧重建窗口，
    /// 避免在按钮回调里销毁正在处理的 UI。
    /// </summary>
    public static class RadioWindow
    {
        const string WinId = "aotu_radio.main";
        const string Title = "深空电台：可能是凹凸宇宙";
        const int PageSize = 7;

        // 窗口尺寸与字号：字放大，笔画多的汉字才不糊成一片
        const float WinW = 1240f, WinH = 620f;
        const float RowH = 48f;        // 自己拼的行高，比游戏按钮高，26 号字才放得下
        const float RowW = 900f;
        const float FontRow = 20f;     // 列表行
        const float FontBtn = 20f;     // 底部控制按钮
        const float FontLabel = 20f;   // 状态栏、页码
        const float FontBig = 26f;     // 正在播的标题

        static CustomUIWindow window;
        static bool open;
        static bool rebuildPending;
        static bool placedLogged;
        static int stationIndex;
        static int page;
        static string keyword = "";

        // 节目（凹凸电波 / TSP怪奇档案 / 热辣BB机…）：-1 表示正停在「选节目」页
        static int programSel = -1;

        // 窗口位置：记住用户拖到的位置，重建时沿用，不再每帧强行摆位
        static bool hasPos;
        static Vector2 lastPos;

        const int CoverCols = 4;
        const float CoverCell = 178f;

        // 节目选择页右上角的「刷新节目表」按钮（文字随同步进度变）
        static CustomUIElement btnSync;
        static string syncLabel = "";

        // 续播：本会话只自动接一次，别每次都把用户正在听的打断
        static bool resumeTried;

        // 当前页的列表行 + 「正在播哪一行」的高亮状态
        static Station currentStation;
        static readonly List<int> rowIndexes = new List<int>();
        static readonly List<Episode> rowEpisodes = new List<Episode>();
        static int highlighted = -2;

        public static bool RebuildPending { get { return rebuildPending; } }

        /// <summary>正在显示节目选择页（封面网格）。</summary>
        public static bool OnProgramPage { get { return open && programSel < 0; } }

        public static void RequestRebuild() { if (open) rebuildPending = true; }

        public static void Toggle(AotuRadioMod mod)
        {
            if (open) Close();
            else Build(mod);
        }

        public static void Close()
        {
            open = false;
            rebuildPending = false;
            if (window != null)
            {
                try { window.Close(); } catch { }
                window = null;
            }
        }

        public static void TickRebuild(AotuRadioMod mod)
        {
            rebuildPending = false;
            if (open) Build(mod);
        }

        public static void Build(AotuRadioMod mod)
        {
            if (CustomUIManager.Instance == null) return;

            RadioLibrary lib = mod.Library;
            if (lib == null || lib.stations == null || lib.stations.Length == 0)
            {
                CustomUIManager.Window(WinId, Title, CustomUIManager.LAYER_OVERLAY)
                    .SetSize(560, 220)
                    .AddWarning("节目表没有加载成功：检查 mod 目录下的 data/channels.json，F8 控制台里有具体报错。")
                    .AddCloseButton(() => Close())
                    .Show();
                open = true;
                return;
            }

            if (stationIndex < 0 || stationIndex >= lib.stations.Length) stationIndex = 0;
            if (programSel >= lib.stations.Length) programSel = -1;

            // 续播（本会话只续一次）：顺带把列表定位到那一期，打开就能看见在播的行
            if (!resumeTried)
            {
                resumeTried = true;
                try
                {
                    int rsi, rei;
                    if (mod.TryResume(out rsi, out rei) && rsi >= 0)
                    {
                        programSel = rsi;
                        page = rei / PageSize;
                        keyword = "";
                    }
                }
                catch { }
            }

            bool programMode = programSel < 0;                  // -1：正在「选节目」页
            Station station = programMode ? null : lib.stations[programSel];
            currentStation = station;
            highlighted = -2;
            btnSync = null;


            var b = CustomUIManager.Window(WinId, Title, CustomUIManager.LAYER_OVERLAY)
                .SetSize(WinW, WinH)
                .SetDraggable(true)
                .SetCloseOnEscape(true)
                .OnClose(() => { open = false; window = null; });

            // 只有第一次打开才自动摆位，之后沿用（拖动后会被记住，重建也不跳回去）
            if (hasPos)
            {
                b.SetPosition(lastPos);
            }
            else
            {
                b.Center();
                b.SetPosition(new Vector2(-321f, 210f));
            }

            // ── 顶部：节目列表页只显示提示；进了节目才有返回条和搜索框
            if (programMode)
            {
                b.BeginRow();
                b.AddLabel("选一个节目听（共 " + lib.stations.Length + " 档）");
                Big(b, FontLabel);
                b.AddFlexibleSpace();
                b.AddButton(RadioSync.ButtonLabel(), () => RadioSync.Start(mod));
                Big(b, FontBtn);
                btnSync = b.Last;
                if (btnSync != null)
                {
                    btnSync.SetPreferredSize(150f, 30f);
                    btnSync.SetTooltip("从凹凸宇宙拉最新一期（不用重装 mod）");
                }
                syncLabel = RadioSync.ButtonLabel();
                b.End();
            }
            else
            {
                b.BeginRow();
                b.AddButton("« 节目列表", () => { programSel = -1; page = 0; keyword = ""; rebuildPending = true; });
                Big(b, FontLabel);
                b.AddSpace(10);
                b.AddLabel(station.name + "（" + (station.episodes != null ? station.episodes.Length : 0) + " 期）");
                Big(b, FontLabel);
                b.AddFlexibleSpace();
                b.End();

                b.BeginRow();
                b.AddInput("搜索标题…", keyword, v =>
                {
                    string nv = v ?? "";
                    if (nv == keyword) return;
                    keyword = nv;
                    page = 0;
                    rebuildPending = true;
                });
                Big(b, FontLabel);
                if (b.Last != null) b.Last.SetPreferredSize(0f, 40f);
                b.End();
            }

            // ── 中间：节目列表（9 档，不进滚动容器）或节目内的单期列表
            List<int> items = programMode ? null : FilteredIndexes(station);
            int total = programMode ? lib.stations.Length : items.Count;
            int pages = Math.Max(1, (total + PageSize - 1) / PageSize);
            if (page >= pages) page = pages - 1;
            if (page < 0) page = 0;

            b.AddSpace(8);
            if (!programMode) b.BeginScroll(268);   // 节目页直接堆在纵向布局里，实测放进滚动容器点不动
            rowIndexes.Clear();
            rowEpisodes.Clear();

            if (programMode)
            {
                // 节目选择：用节目封面图当按钮，4 列 × 2 行（8 档刚好排满），整行居中
                int count = lib.stations.Length;
                for (int rowStart = 0; rowStart < count; rowStart += CoverCols)
                {
                    b.BeginRow();
                    b.AddFlexibleSpace();
                    for (int c = 0; c < CoverCols; c++)
                    {
                        int i = rowStart + c;
                        if (i >= count) { b.AddSpace(CoverCell); continue; }
                        if (c > 0) b.AddSpace(10);

                        int si = i;
                        Station st = lib.stations[i];
                        int cnt = st.episodes != null ? st.episodes.Length : 0;
                        Sprite cover = CoverCache.Get(st.id);

                        b.AddIconButton(cover, CoverCell - 8f, () =>
                        {
                            programSel = si;
                            page = 0;
                            keyword = "";
                            rebuildPending = true;
                        }, null, "cov_" + i);
                        CustomUIElement el = b.Last;
                        if (el != null)
                        {
                            el.SetTooltip(st.name + "（" + cnt + " 期）");
                            if (el.image != null) el.image.preserveAspect = true;
                        }
                    }
                    b.AddFlexibleSpace();
                    b.End();
                    b.AddSpace(10);
                }
            }
            else
            {
                if (items.Count == 0)
                {
                    b.AddLabel("没有匹配的节目");
                    Big(b, FontLabel);
                }
                int from = page * PageSize;
                int to = Math.Min(items.Count, from + PageSize);
                for (int i = from; i < to; i++)
                {
                    Episode ep = station.episodes[items[i]];
                    int index = items[i];
                    rowIndexes.Add(index);
                    rowEpisodes.Add(ep);
                    // 只能用游戏自带的按钮行：面板不收子元素、标签搬进去也不渲染，实测走不通
                    b.AddButton(RowLabel(ep), () => mod.Player.Play(station, index), id: RowId(index));
                    Big(b, FontRow);
                    if (b.Last != null)
                    {
                        b.Last.SetTooltip(ep.t);                                   // 万一还长，鼠标悬停看全文
                        b.Last.SetPreferredSize(WinW - 56f, 32f);                  // 各行等宽铺满，文字居中
                    }
                }
            }
            if (!programMode) b.End();

            if (!programMode && pages > 1)
            {
                b.BeginRow();
                b.AddButton("« 上一页", () => { if (page > 0) { page--; rebuildPending = true; } });
                Big(b, FontLabel);
                b.AddLabel("第 " + (page + 1) + " / " + pages + " 页 · 共 " + items.Count + " 期");
                Big(b, FontLabel);
                b.AddButton("下一页 »", () => { if (page < pages - 1) { page++; rebuildPending = true; } });
                Big(b, FontLabel);
                b.AddFlexibleSpace();
                b.AddButton("随机一期", () =>
                {
                    List<int> all = FilteredIndexes(station);
                    if (all.Count == 0) return;
                    mod.Player.Play(station, all[UnityEngine.Random.Range(0, all.Count)]);
                });
                Big(b, FontLabel);
                b.End();
            }

            // ── 底部：播放状态栏（状态 · 时间 · 标题 + 进度条）与一排最常用的控制
            b.AddSpace(4);
            Big(b, FontLabel);

            b.BeginRow();
            b.AddLabel("未播放", "status");
            Big(b, FontBig);
            b.AddSpace(18);
            b.AddLabel("", "time");
            Big(b, FontBig);
            b.AddFlexibleSpace();
            b.End();

            b.AddLabel("从上面挑一期开始", "nowtitle");
            Big(b, FontLabel);
            b.AddLabel(BarText(0f, 20), "progressbar");
            Big(b, FontLabel);

            b.BeginRow();
            b.AddButton("播放/暂停", () => mod.Player.TogglePause());
            Big(b, FontBtn);
            b.AddButton("上一集", () => mod.Player.Prev());
            Big(b, FontBtn);
            b.AddButton("下一集", () => mod.Player.Next());
            Big(b, FontBtn);
            b.AddButton("«30s", () => mod.Player.Seek(-30f));
            Big(b, FontBtn);
            b.AddButton("30s»", () => mod.Player.Seek(30f));
            Big(b, FontBtn);
            b.AddButton("音量-", () => { mod.Player.SetVolume(mod.Player.Volume - 0.1f); mod.SaveVolume(mod.Player.Volume); });
            Big(b, FontBtn);
            b.AddButton("音量+", () => { mod.Player.SetVolume(mod.Player.Volume + 0.1f); mod.SaveVolume(mod.Player.Volume); });
            Big(b, FontBtn);
            b.End();

            window = b.Show();
            open = true;
            rebuildPending = false;

            // Show 之后再定尺寸/居中，builder 上的设置会被内容自适应盖掉
            try
            {
                window.SetSize(WinW, WinH);

                var rt = window.Rect;
                var prt = rt != null && rt.parent != null ? rt.parent as RectTransform : null;
                mod.Log.Log("窗口 rect=" + (rt != null ? rt.rect.width + "x" + rt.rect.height : "?")
                    + " anchored=" + (rt != null ? rt.anchoredPosition.ToString() : "?")
                    + " layer=" + (prt != null ? prt.rect.width + "x" + prt.rect.height : "?")
                    + " scale=" + (rt != null ? rt.lossyScale.x.ToString("F2") : "?"));
            }
            catch (Exception e) { mod.Log.Warning("窗口定位失败: " + e.Message); }

            Refresh(mod);
        }

        /// <summary>每 0.25 秒刷新播放状态栏。</summary>
        public static void Refresh(AotuRadioMod mod)
        {
            if (!open || window == null || mod.Player == null) return;

            // 窗口位置会被内容自适应反复改，每轮刷新重新摆正一次
            try { lastPos = window.Rect.anchoredPosition; hasPos = true; }
            catch { }

            if (!placedLogged)
            {
                placedLogged = true;
                try
                {
                    var v = new Vector3[4];
                    window.Rect.GetWorldCorners(v);
                    mod.Log.Log("摆放后 left=" + v[0].x.ToString("F0") + " top=" + v[1].y.ToString("F0")
                        + " w=" + (v[3].x - v[0].x).ToString("F0")
                        + " screen=" + Screen.width + "x" + Screen.height
                        + " anchored=" + window.Rect.anchoredPosition.ToString());
                }
                catch { }
            }

            RadioPlayer p = mod.Player;
            float frac = p.Duration > 0.5f ? Mathf.Clamp01(p.Position / p.Duration) : 0f;

            // 同步按钮上的进度文字（SetText 会重置字号，改完补回 20 号）
            if (btnSync != null)
            {
                string want = RadioSync.ButtonLabel();
                if (want != syncLabel)
                {
                    syncLabel = want;
                    try { btnSync.SetText(want); Font(btnSync, FontBtn); } catch { }
                }
            }

            string status, time = "", title = "";
            Color color = ColorLabel;

            switch (p.State)
            {
                case RadioPlayer.Stage.Loading:
                    status = "缓冲 " + Mathf.RoundToInt(Mathf.Clamp01(p.Progress) * 100f) + "%";
                    title = Trim(p.NowTitle, 60);
                    frac = Mathf.Clamp01(p.Progress) * 0.03f;
                    break;

                case RadioPlayer.Stage.Playing:
                    status = "播放中";
                    time = Mmss((int)p.Position) + " / " + DurationLabel((int)p.Duration);
                    title = Trim(p.NowTitle, 60);
                    color = ColorOk;
                    break;

                case RadioPlayer.Stage.Paused:
                    status = "已暂停";
                    time = Mmss((int)p.Position) + " / " + DurationLabel((int)p.Duration);
                    title = Trim(p.NowTitle, 60);
                    break;

                case RadioPlayer.Stage.Failed:
                    status = "播放失败";
                    title = Trim(p.Error, 34);
                    color = ColorBad;
                    break;

                default:
                    status = "未播放";
                    title = p.Index >= 0 ? Trim(p.NowTitle, 60) : "从上面挑一期开始";
                    break;
            }

            var s = window.Get("status");
            if (s != null) { s.SetText(status); s.SetTextColor(color); }

            var t = window.Get("time");
            if (t != null) t.SetText(time);

            var n = window.Get("nowtitle");
            if (n != null) n.SetText(title);

            var pb = window.Get("progressbar");
            if (pb != null) pb.SetText(BarText(p.State == RadioPlayer.Stage.Loading ? Mathf.Clamp01(p.Progress) * 0.05f : frac, 20));

            // 早期版本试过的原生 ProgressBar 已弃用（这套皮肤不渲染），别再去 Get 它，
            // 否则 CustomUI 每秒打一行 "has no element 'progress'" 污染日志。

            UpdateHighlight(mod);
        }

        /// <summary>按钮宽度=文字宽度，尾部补空格把行撑满窗口，字就自然从左边起排。</summary>
        static string PadRow(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            float w = 0f;
            for (int i = 0; i < s.Length; i++) w += s[i] < 128 ? 0.55f : 1f;
            int pad = (int)((58f - w) / 0.46f);
            if (pad <= 0) return s;
            return s + new string(' ', pad);
        }

        static string RowId(int index) { return "row_" + index; }

        static string RowTextId(int index) { return "rowtxt_" + index; }

        /// <summary>给行面板补一块可见底色（面板本身没有图，白色 Image 叠一层半透明即可）。</summary>
        static void StyleRow(CustomUIElement el)
        {
            if (el == null || el.root == null) return;
            try
            {
                var img = el.image;
                if (img == null)
                {
                    img = el.root.GetComponent<UnityEngine.UI.Image>();
                    if (img == null) img = el.root.AddComponent<UnityEngine.UI.Image>();
                    el.image = img;
                }
                if (img != null)
                {
                    img.raycastTarget = true;
                    img.color = ColorRowBg;
                }
            }
            catch { }
        }

        /// <summary>把标签搬进行面板里铺满（面板不会自动收子元素，得手动设锚点），这样文字压在底色上、行高自定义。</summary>
        static void AttachIntoRow(CustomUIElement row, CustomUIElement label)
        {
            if (row == null || row.root == null || label == null || label.text == null) return;
            try
            {
                var rt = label.text.rectTransform;
                rt.SetParent(row.root.transform, false);
                rt.anchorMin = new Vector2(0f, 0f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.offsetMin = new Vector2(12f, 0f);
                rt.offsetMax = new Vector2(-12f, 0f);

                label.text.enableWordWrapping = false;
                label.text.overflowMode = TextOverflowModes.Ellipsis;
                label.text.alignment = TextAlignmentOptions.Left;
            }
            catch { }
        }

        /// <summary>标签默认不裁字，会把整行撑出窗口；这里固定宽度 + 省略号。</summary>
        static void FitLabel(CustomUIElement el, float width)
        {
            if (el == null || el.text == null) return;
            try
            {
                el.text.enableWordWrapping = false;
                el.text.overflowMode = TextOverflowModes.Ellipsis;
                el.text.alignment = TextAlignmentOptions.Left;
                el.text.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, width);
            }
            catch { }
        }

        /// <summary>把窗口摆到父画布正中：量一次四角算出偏差，按方向修正一次，方向错了就翻号。</summary>
        static void PlaceCentered(CustomUIWindow w, float wu, float hu)
        {
            var rt = w.Rect;
            var prt = rt != null && rt.parent != null ? rt.parent as RectTransform : null;
            if (rt == null || prt == null) return;

            float s = rt.lossyScale.x;
            if (s <= 0f) s = 1f;

            var c = new Vector3[4];
            var pc = new Vector3[4];
            rt.GetWorldCorners(c);
            prt.GetWorldCorners(pc);

            // 画布(1920x1080)比真实视口大，按父画布居中会被推出屏幕，所以对着「屏幕」居中
            float wpx = c[3].x - c[0].x;
            float hpx = c[1].y - c[0].y;
            if (wpx <= 1f || hpx <= 1f) { wpx = wu * s; hpx = hu * s; }
            float targetLeft = (Screen.width - wpx) * 0.5f;
            float targetTop = (Screen.height + hpx) * 0.5f;   // 世界坐标原点在左下

            Vector2 pos = rt.anchoredPosition;
            float dx = (c[0].x - targetLeft) / s;
            float dy = (c[1].y - targetTop) / s;
            float err1 = Math.Abs(c[0].x - targetLeft) + Math.Abs(c[1].y - targetTop);

            rt.anchoredPosition = new Vector2(pos.x + dx, pos.y + dy);
            rt.GetWorldCorners(c);
            float err2 = Math.Abs(c[0].x - targetLeft) + Math.Abs(c[1].y - targetTop);

            if (err2 > err1) rt.anchoredPosition = new Vector2(pos.x - dx, pos.y - dy);
        }

        /// <summary>面板不是按钮，自己给它挂一个 Button 才能点。CustomUIElement.button 是公开字段，直接塞进去。</summary>
        static void MakeClickable(CustomUIElement el, Action onClick)
        {
            if (el == null || onClick == null) return;
            try
            {
                if (el.button == null && el.root != null)
                {
                    var btn = el.root.GetComponent<UnityEngine.UI.Button>();
                    if (btn == null) btn = el.root.AddComponent<UnityEngine.UI.Button>();
                    if (btn.targetGraphic == null)
                    {
                        UnityEngine.UI.Graphic g = el.image != null
                            ? (UnityEngine.UI.Graphic)el.image
                            : el.root.GetComponent<UnityEngine.UI.Graphic>();
                        if (g != null)
                        {
                            g.raycastTarget = true;
                            btn.targetGraphic = g;
                        }
                    }
                    el.button = btn;
                }
                el.OnClick(onClick);
            }
            catch { }
        }

        /// <summary>把「正在播的那一期」在列表里标出来：前面加 ▶、文字变绿、底色压绿。</summary>
        static void UpdateHighlight(AotuRadioMod mod)
        {
            RadioPlayer p = mod.Player;

            int target = -1;
            if (currentStation != null && p.Station == currentStation
                && (p.State == RadioPlayer.Stage.Playing
                    || p.State == RadioPlayer.Stage.Paused
                    || p.State == RadioPlayer.Stage.Loading))
            {
                target = p.Index;
            }

            if (target == highlighted) return;
            highlighted = target;

            for (int i = 0; i < rowIndexes.Count; i++)
            {
                int idx = rowIndexes[i];
                var el = window.Get(RowId(idx));
                if (el == null) continue;

                bool on = idx == target;
                try
                {
                    el.SetText((on ? "▶ " : "") + RowLabel(rowEpisodes[i]));
                    if (el.text != null) el.text.alignment = TextAlignmentOptions.Left;   // SetText 会把对齐重置成居中
                    el.SetTextColor(on ? Color.white : ColorPlain);
                    el.SetImageColor(on ? ColorRowOn : Color.white);
                    Font(el, FontRow);
                }
                catch { }
            }
        }

        /// <summary>把刚加进来的元素放大到指定字号。</summary>
        static void Big(CustomUIBuilder b, float size)
        {
            if (b == null) return;
            Font(b.Last, size);
        }

        static void Font(CustomUIElement el, float size)
        {
            if (el == null) return;
            try
            {
                if (el.text != null)
                {
                    el.text.enableAutoSizing = false;
                    el.text.fontSize = size;
                }
                if (el.dropdown != null)
                {
                    if (el.dropdown.captionText != null)
                    {
                        el.dropdown.captionText.enableAutoSizing = false;
                        el.dropdown.captionText.fontSize = size;
                    }
                    if (el.dropdown.itemText != null)
                    {
                        el.dropdown.itemText.enableAutoSizing = false;
                        el.dropdown.itemText.fontSize = size;
                    }
                }
                if (el.input != null)
                {
                    if (el.input.textComponent != null)
                    {
                        el.input.textComponent.enableAutoSizing = false;
                        el.input.textComponent.fontSize = size;
                        el.input.textComponent.alignment = TextAlignmentOptions.Left;   // 竖直居中，别顶在输入框上沿
                    }
                    TMP_Text ph = el.input.placeholder as TMP_Text;
                    if (ph != null)
                    {
                        ph.enableAutoSizing = false;
                        ph.fontSize = size;
                        ph.alignment = TextAlignmentOptions.Left;
                    }
                }
            }
            catch { }
        }

        /// <summary>纯文字进度条——CustomUI 的 ProgressBar 在这套皮肤里不显示，用 [====----] 保证看得见。</summary>
        static string BarText(float frac, int width)
        {
            frac = Mathf.Clamp01(frac);
            int filled = Mathf.RoundToInt(frac * width);

            var sb = new System.Text.StringBuilder(width + 8);
            sb.Append('[');
            for (int i = 0; i < width; i++) sb.Append(i < filled ? '=' : '-');
            sb.Append("] ");
            float pct = frac * 100f;
            sb.Append(pct > 0f && pct < 1f ? pct.ToString("0.0") : Mathf.RoundToInt(pct).ToString());
            sb.Append('%');
            return sb.ToString();
        }

        static readonly Color ColorOk = new Color(0.298f, 0.749f, 0.416f);
        static readonly Color ColorBad = new Color(0.851f, 0.282f, 0.247f);
        static readonly Color ColorLabel = new Color(0.78f, 0.78f, 0.78f);
        static readonly Color ColorPlain = new Color(0.02f, 0.02f, 0.02f);   // 普通行：近黑，压在米色按钮上才看得清
        static readonly Color ColorRowOn = new Color(0.16f, 0.42f, 0.22f);
        static readonly Color ColorRowBg = new Color(0.93f, 0.90f, 0.84f, 0.92f);   // 行底色：米白，半透明压住背景

        static List<int> FilteredIndexes(Station station)
        {
            var res = new List<int>();
            if (station.episodes == null) return res;

            string q = (keyword ?? "").Trim();
            for (int i = 0; i < station.episodes.Length; i++)
            {
                Episode ep = station.episodes[i];
                if (ep == null) continue;
                if (q.Length == 0 || (ep.t != null && ep.t.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    res.Add(i);
                }
            }
            return res;
        }

        static string RowLabel(Episode ep)
        {
            string title = Trim(ep.t, 60);
            return title + "   " + ShortDate(ep.d);
        }

        /// <summary>粗估文字宽度：全角按 1、半角按 0.5，用来算补多少空格。</summary>
        static float TextWidth(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0f;
            float w = 0f;
            for (int i = 0; i < s.Length; i++) w += s[i] < 128 ? 0.5f : 1f;
            return w;
        }

        /// <summary>列表里只留 月-日，省地方。</summary>
        static string ShortDate(string d)
        {
            if (string.IsNullOrEmpty(d)) return "  --  ";
            if (d.Length >= 10) return d.Substring(5, 5).Replace('/', '-');
            return d;
        }

        /// <summary>列表里的时长：数据里没给就显示 --:--，不要显示 00:00 误导。</summary>
        static string DurationLabel(int seconds)
        {
            if (seconds <= 0) return "--:--";
            return Mmss(seconds);
        }

        static string Mmss(int seconds)
        {
            if (seconds < 0) seconds = 0;
            return (seconds / 60).ToString("00") + ":" + (seconds % 60).ToString("00");
        }

        static string Trim(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }


    }
}
