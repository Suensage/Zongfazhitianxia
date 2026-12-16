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
    ///   - 顶部：在世人口、出过多少国王/皇帝/太守
    ///   - 列表：每个人物一行，标注【在世】/【故去】，标出身份（帝王/国王/太守）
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
            AddStat(ref x, pY, "名人", d.notables.Count, UiBridge.ColorText);

            pY += 40f;

            // 人次说明
            string detail = $"历代合计：称帝 {d.emperorCount} 次 · 为王 {d.rulerCount} 任 · 任太守 {d.lordshipCount} 次";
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

            pX += 122f;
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
                    if (bg != null) bg.rectTransform.sizeDelta =
                        new Vector2(DesignWidth - LeftPad - RightPad, RowHeight - 4f);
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
                    : UiBridge.ColorMuted;
                AddCell(role, 290f, ty, 180f, 15, roleColor);

                // 概况
                string info = BuildInfo(n);
                AddCell(info, 480f, ty, 320f, 13, UiBridge.ColorMuted);

                pY += RowHeight;
            }

            return pY;
        }

        private static string BuildRole(SurnameDetail.Notable n)
        {
            if (n.wasEmperor) return "帝王";
            if (n.reignCount > 0)
                return n.reignCount > 1 ? $"国王×{n.reignCount}" : "国王";
            if (n.lordshipCount > 0)
                return n.lordshipCount > 1 ? $"太守×{n.lordshipCount}" : "太守";
            return "—";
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

            UiBridge.TextAt(_content, $"共 {total} 位 · 第 {_page + 1}/{pages} 页",
                14, TextAnchor.MiddleLeft, UiBridge.ColorMuted, LeftPad, fy, 300f, 26f);

            float bx = DesignWidth - RightPad - 76f;
            UiBridge.Plate(_content, "btn_next", "下一页", bx, fy, 76f, 26f,
                delegate { if (_page + 1 < pages) { _page++; Render(); } },
                UiBridge.ColorText, 14f);

            bx -= 84f;
            UiBridge.Plate(_content, "btn_prev", "上一页", bx, fy, 76f, 26f,
                delegate { if (_page > 0) { _page--; Render(); } },
                UiBridge.ColorText, 14f);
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
