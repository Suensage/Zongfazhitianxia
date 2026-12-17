using System;
using System.Collections.Generic;
using UnityEngine;

namespace ZongFaZhiExt.Core
{
    /// <summary>
    /// 轻量「熔断」保险丝（2026-12-18，灵感：外交大修 Diplomacy Overhaul 的 Safety）：
    ///   同一子系统 30 秒内异常达到 5 次 → 本局熔断该子系统（后续调用直接跳过，回退原版/停用），
    ///   并打一条 Warn `Safety: [系统] 30s 内异常 N 次 → 本局熔断该子系统`。
    ///   目的：某处补丁持续抛异常时不再被 try/catch 吞掉后反复触发（223 年 NRE 风暴、和谈循环都是这类）。
    ///   用法：
    ///     · 入口先 `if (!SafetyGuard.On("系统名")) return;`
    ///     · catch 里 `SafetyGuard.Fail("系统名", e);`（内部 Debug 记一条 + 计数/熔断）
    ///     · 只包住「会反复跑」的新/关键子系统（金钱外交、和平谈判、野心宣战），不改变普通业务路径。
    /// </summary>
    internal static class SafetyGuard
    {
        public static bool Enabled = true;
        public const int WindowSeconds = 30;
        public const int MaxFails = 5;

        private static readonly Dictionary<string, List<float>> _times = new Dictionary<string, List<float>>();
        private static readonly HashSet<string> _tripped = new HashSet<string>();
        private static readonly HashSet<string> _warnedOnce = new HashSet<string>();
        public static int Tripped;

        public static void Reset()
        {
            _times.Clear();
            _tripped.Clear();
            _warnedOnce.Clear();
            Tripped = 0;
        }

        /// <summary>该子系统是否还在工作（熔断后返回 false）。</summary>
        public static bool On(string pSystem)
        {
            if (!Enabled) return true;
            return !_tripped.Contains(pSystem);
        }

        /// <summary>报告一次异常：计数；30 秒内达 5 次 → 熔断。</summary>
        public static void Fail(string pSystem, Exception e)
        {
            if (!Enabled || string.IsNullOrEmpty(pSystem)) return;
            try
            {
                float now = Time.realtimeSinceStartup;
                List<float> list;
                if (!_times.TryGetValue(pSystem, out list)) _times[pSystem] = list = new List<float>();
                list.Add(now);
                while (list.Count > 0 && now - list[0] > WindowSeconds) list.RemoveAt(0);

                string msg = e != null ? (e.GetType().Name + ": " + e.Message) : "null";
                if (_warnedOnce.Add(pSystem + "|" + msg))
                    ExtLog.Debug($"Safety: [{pSystem}] 异常 {msg}（{list.Count}/{MaxFails} / {WindowSeconds}s）");

                if (list.Count >= MaxFails && _tripped.Add(pSystem))
                {
                    Tripped++;
                    ExtLog.Warn($"Safety: [{pSystem}] {WindowSeconds}s 内异常 {list.Count} 次 → 本局熔断该子系统（回退原版/停用）");
                }
            }
            catch { }
        }

        public static string Stat()
        {
            if (Tripped <= 0) return "";
            var names = new List<string>(_tripped);
            return $"熔断 {Tripped} 系统（{string.Join("、", names.ToArray())}）";
        }
    }
}
