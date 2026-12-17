using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.UI
{
    /// <summary>
    /// 姓氏详情窗口：点开某个姓氏，查看历史名人、国王/太守统计。
    ///
    /// 复用宗法制 UiWindow.OpenReader 外壳，风格与主列表一致。
    /// 关键信息：
    ///   - 顶部：在世人口、出过多少国王/皇帝/太守/都尉
    ///   - 列表：每个人物一行，标注【在世】/【故去】，标出身份（帝王/国王/太守/都尉）
    ///   - 2026-12-19：名人加入都尉；**在世**人物整行可点 → 选中并定位到该人物（同原版「定位」）。
    /// </summary>
    internal static class SurnameDetailWindow
    {
        private const float DesignWidth = 860f;
        private const float DesignHeight = 700f;

        private const float HeaderHeight = 76f;
        private const float RowHeight = 38f;
        private const float FooterHeight = 36f;
        private const float LeftPad = 22f;
        private const float RightPad = 22f;
        private const int PageSize = 13;

        private static object _window;
        private static RectTransform _content;
        private static SurnameDetail.Result _data;
        private static int _page;

        public static bool IsOpen { get { return _window != null; } }

        public static void Open(Transform pAnchor, string pSurname)
        {
            if (!UiBridge.IsAvailable || pAnchor == null) return;

            Close();

            _window = UiBridge.OpenReader(pAnchor, "姓氏：" + pSurname, DesignWidth, DesignHeight, OnClosed);
            if (_window == null)
            {
                ExtLog.Warn("SurnameDetailWindow: 窗口创建失败");
                return;
            }

            _content = UiBridge.Content(_window);
            if (_content == null)
            {
                Close();
                return;
            }

            _data = SurnameDetail.Collect(pSurname);
            _page = 0;
            Render();
        }

        private static void OnClosed()
        {
            _window = null;
            _content = null;
            _data = null;
        }

        public static void Close()
        {
            try
            {
                if (_window is MonoBehaviour mb && mb != null)
                    UnityEngine.Object.Destroy(mb.gameObject);
            }
            catch { }
            _window = null;
            _content = null;
            _data = null;
        }

        private static void Render()
        {
            if (_content == null || _data == null) return;
            UiBridge.Clear(_content);

            float y = 0f;
            RenderSummary(ref y);
            RenderHeader(ref y);
            y = RenderRows(y);
            RenderFooter(y);
        }

        private static void RenderSummary(ref float pY)
        {
            SurnameDetail.Result d = _data;

            // 在世人口：亮白大字
            string stats = $"在世 {d.living} 人";
            UiBridge.TextAt(_content, stats, 23, TextAnchor.MiddleLeft, UiBridge.ColorText,
                LeftPad, pY, 260f, 34f, true);

            float x = LeftPad + 270f;
            AddStat(ref x, pY, "帝王", d.emperorPersons, UiBridge.ColorGold);
            AddStat(ref x, pY, "国王", d.rulerPersons, UiBridge.ColorOrange);
            AddStat(ref x, pY, "太守", d.lordshipPersons, UiBridge.ColorCyan);
            AddStat(ref x, pY, "都尉", d.generalshipPersons, UiBridge.ColorAlive);
            AddStat(ref x, pY, "名人", d.notables.Count, UiBridge.ColorText);

            pY += 40f;

            // 人次说明
            string detail = $"历代合计：称帝 {d.emperorCount} 次 · 为王 {d.rulerCount} 任 · 任太守 {d.lordshipCount} 次 · 任都尉 {d.generalshipCount} 任";
            UiBridge.TextAt(_content, detail, 14, TextAnchor.MiddleLeft, UiBridge.ColorMuted,
                LeftPad, pY, DesignWidth - LeftPad - RightPad, 22f);

            pY += 28f;
        }

        private static void AddStat(ref float pX, float pY, string pLabel, int pValue, Color pColor)
        {
            Text lt = UiBridge.TextAt(_content, pLabel, 14, TextAnchor.MiddleLeft, UiBridge.ColorMuted,
                pX, pY + 6f, 40f, 22f);
            if (lt != null) lt.raycastTarget = false;

            Text vt = UiBridge.TextAt(_content, pValue.ToString(), 22, TextAnchor.MiddleLeft, pColor,
                pX + 42f, pY, 70f, 30f, true);
            if (vt != null) { vt.raycastTarget = false; vt.fontStyle = FontStyle.Bold; }

            pX += 96f;
        }

        private static void RenderHeader(ref float pY)
        {
            UiBridge.Hairline(_content, LeftPad, pY, DesignWidth - LeftPad - RightPad, UiBridge.ColorGold);
            pY += 6f;

            const int size = 14;
            Color hc = UiBridge.ColorGold;
            AddCell("姓名", 0f, pY, 200f, size, hc);
            AddCell("状态", 205f, pY, 80f, size, hc);
            AddCell("身份", 290f, pY, 180f, size, hc);
            AddCell("历任概况", 480f, pY, 320f, size, hc);

            pY += HeaderHeight - 24f;
            UiBridge.Hairline(_content, LeftPad, pY, DesignWidth - LeftPad - RightPad, UiBridge.ColorGold);
            pY += 8f;
        }

        private static float RenderRows(float pY)
        {
            List<SurnameDetail.Notable> list = _data.notables;

            if (list.Count == 0)
            {
                UiBridge.TextAt(_content,
                    "未找到这个姓氏的历史人物记录。\n（可能该姓氏尚未出过国王或太守）",
                    17, TextAnchor.MiddleCenter, UiBridge.ColorMuted,
                    LeftPad, pY + 50f, DesignWidth - LeftPad - RightPad, 80f);
                return pY + 150f;
            }

            int start = _page * PageSize;
            int end = Mathf.Min(start + PageSize, list.Count);

            for (int i = start; i < end; i++)
            {
                SurnameDetail.Notable n = list[i];
                bool alt = ((i - start) % 2) == 1;

                if (alt)
                {
                    Image bg = UiBridge.Hairline(_content, LeftPad, pY,
                        DesignWidth - LeftPad - RightPad,
                        new Color(0f, 0f, 0f, 0.04f));
                    if (bg != null)
                    {
                        bg.rectTransform.sizeDelta = new Vector2(DesignWidth - LeftPad - RightPad, RowHeight - 4f);
                        bg.raycastTarget = false;   // 2026-12-19：别挡住整行点击
                    }
                }

                float ty = pY + 7f;

                // 姓名：亮白
                AddCell(n.name ?? "—", 0f, ty, 200f, 18, UiBridge.ColorText);

                // 在世/故去
                string status = n.alive ? "在世" : "故去";
                Color statusColor = n.alive ? UiBridge.ColorAlive : UiBridge.ColorMuted;
                AddCell(status, 205f, ty, 80f, 15, statusColor);

                // 身份
                string role = BuildRole(n);
                Color roleColor = n.wasEmperor ? UiBridge.ColorGold
                    : n.reignCount > 0 ? UiBridge.ColorOrange
                    : n.lordshipCount > 0 ? UiBridge.ColorCyan
                    : n.generalshipCount > 0 ? UiBridge.ColorAlive
                    : UiBridge.ColorMuted;
                AddCell(role, 290f, ty, 180f, 15, roleColor);

                // 概况
                string info = BuildInfo(n);
                AddCell(info, 480f, ty, 320f, 13, UiBridge.ColorMuted);

                // 2026-12-19：在世名人整行可点 → 定位到该人物（故去者不可点）
                if (n.alive) AddRowClickZone(i, pY, n);

                pY += RowHeight;
            }

            return pY;
        }

        private static string BuildRole(SurnameDetail.Notable n)
        {
            if (n.wasEmperor) return "帝王";
            if (n.reignCount > 0)
                return n.reignCount > 1 ? $"国王×{n.reignCount}" : "国王";
            var roles = new List<string>();
            if (n.lordshipCount > 0) roles.Add(n.lordshipCount > 1 ? $"太守×{n.lordshipCount}" : "太守");
            if (n.generalshipCount > 0) roles.Add(n.generalshipCount > 1 ? $"都尉×{n.generalshipCount}" : "都尉");
            return roles.Count > 0 ? string.Join("·", roles.ToArray()) : "—";
        }

        private static string BuildInfo(SurnameDetail.Notable n)
        {
            var parts = new List<string>();

            if (n.titles != null && n.titles.Count > 0)
                parts.Add(string.Join("、", n.titles.ToArray()));

            if (n.cities != null && n.cities.Count > 0)
            {
                string cities = string.Join("、", n.cities.ToArray());
                parts.Add("任 " + cities + (n.lordshipCount > n.cities.Count ? " 等" : ""));
            }

            if (n.armies != null && n.armies.Count > 0)
            {
                string armies = string.Join("、", n.armies.ToArray());
                parts.Add("都尉 " + armies + (n.generalshipCount > n.armies.Count ? " 等" : ""));
            }

            if (n.reignCount > 0 && n.lordshipCount > 0)
                parts.Add($"王{n.reignCount}/守{n.lordshipCount}");

            return parts.Count > 0 ? string.Join(" · ", parts.ToArray()) : "—";
        }

        private static void RenderFooter(float pY)
        {
            float fy = DesignHeight - FooterHeight;

            UiBridge.Hairline(_content, LeftPad, fy - 8f,
                DesignWidth - LeftPad - RightPad, UiBridge.ColorLine);

            int total = _data.notables.Count;
            int pages = Mathf.Max(1, Mathf.CeilToInt(total / (float)PageSize));

            UiBridge.TextAt(_content, $"共 {total} 位 · 第 {_page + 1}/{pages} 页 · 点在世人物可定位",
                14, TextAnchor.MiddleLeft, UiBridge.ColorMuted, LeftPad, fy, 420f, 26f);

            float bx = DesignWidth - RightPad - 76f;
            UiBridge.Plate(_content, "btn_next", "下一页", bx, fy, 76f, 26f,
                delegate { if (_page + 1 < pages) { _page++; Render(); } },
                UiBridge.ColorText, 14f);

            bx -= 84f;
            UiBridge.Plate(_content, "btn_prev", "上一页", bx, fy, 76f, 26f,
                delegate { if (_page > 0) { _page--; Render(); } },
                UiBridge.ColorText, 14f);
        }

        // ═══════════ 2026-12-19：在世名人整行点击 → 选中 + 定位（仿 原版/简报「定位」）═══════════

        private static void AddRowClickZone(int pRowIndex, float pY, SurnameDetail.Notable pNotable)
        {
            try
            {
                var go = new GameObject("surname_row_click_" + pRowIndex, typeof(RectTransform));
                go.transform.SetParent(_content, false);

                RectTransform rt = go.GetComponent<RectTransform>();
                rt.anchorMin = new Vector2(0f, 1f);
                rt.anchorMax = new Vector2(0f, 1f);
                rt.pivot = new Vector2(0f, 1f);
                rt.anchoredPosition = new Vector2(LeftPad, -pY);
                rt.sizeDelta = new Vector2(DesignWidth - LeftPad - RightPad, RowHeight);

                Image img = go.AddComponent<Image>();
                img.color = new Color(1f, 1f, 1f, 0.02f);
                img.raycastTarget = true;

                Button btn = go.AddComponent<Button>();
                btn.targetGraphic = img;
                btn.transition = Selectable.Transition.ColorTint;
                ColorBlock colors = btn.colors;
                colors.normalColor = new Color(1f, 1f, 1f, 0.02f);
                colors.highlightedColor = new Color(0.72f, 0.62f, 0.32f, 0.22f);   // 金色悬停
                colors.pressedColor = new Color(0.72f, 0.62f, 0.32f, 0.36f);
                colors.selectedColor = new Color(1f, 1f, 1f, 0.02f);
                colors.disabledColor = new Color(1f, 1f, 1f, 0f);
                colors.colorMultiplier = 1f;
                colors.fadeDuration = 0.08f;
                btn.colors = colors;

                long actorId = pNotable.actorId;
                string nm = pNotable.name;
                btn.onClick.AddListener(delegate { LocateActor(actorId, nm); });

                // 放最底层（文字 raycastTarget 已关），整行都能点到
                go.transform.SetAsFirstSibling();
            }
            catch (Exception e) { ExtLog.Debug("SurnameDetailWindow.AddRowClickZone: " + e.Message); }
        }

        /// <summary>在世名人 → 选中该人物并把镜头定位过去（同 WorldBriefingWindow.LocateLivingActor 的做法）。</summary>
        private static void LocateActor(long pActorId, string pName)
        {
            try
            {
                Actor live = null;
                try
                {
                    if (World.world != null && World.world.units != null) live = World.world.units.get(pActorId);
                }
                catch { live = null; }

                if (live == null || live.data == null || live.isRekt() || !live.isAlive())
                {
                    WorldTip.showNowTop("该人物已不在世，无法定位。", false);
                    return;
                }

                try { SelectedUnit.clear(); SelectedUnit.select(live, true); } catch { }
                try { if (World.world != null) World.world.locatePosition(live.current_position); } catch { }

                string nm = !string.IsNullOrEmpty(pName) ? pName : (live.data.name ?? string.Empty);
                WorldTip.showNowTop("已定位至 " + nm, false);

                // 关掉详情 + 列表窗口，让玩家直接看到地图上的人（同 军史「定位」）
                Close();
                try { ScrollWindow.hideAllEvent(); } catch { }
            }
            catch (Exception e) { ExtLog.Debug("SurnameDetailWindow.LocateActor: " + e.Message); }
        }

        private static void AddCell(string pText, float pX, float pY, float pW,
                                     int pSize, Color pColor)
        {
            Text t = UiBridge.TextAt(_content, pText, pSize, TextAnchor.MiddleLeft,
                pColor, LeftPad + pX, pY, pW, RowHeight - 6f);
            // 文字不接收点击，避免挡住其它控件
            if (t != null) t.raycastTarget = false;
        }
    }
}
