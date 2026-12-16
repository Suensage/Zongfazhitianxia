using System;

namespace ZongFaZhiExt
{
    /// <summary>统一日志。前缀 [宗法制·天下]，便于在 game log 里检索（2026-12-16 合并后更名）。</summary>
    internal static class ExtLog
    {
        private const string Tag = "[宗法制·天下] ";

        /// <summary>详细日志开关。默认开启，便于验证阶段排查。</summary>
        public static bool Verbose = true;

        public static void Info(string pMsg)
        {
            try { UnityEngine.Debug.Log(Tag + pMsg); } catch { }
        }

        public static void Warn(string pMsg)
        {
            try { UnityEngine.Debug.LogWarning(Tag + pMsg); } catch { }
        }

        public static void Error(string pMsg)
        {
            try { UnityEngine.Debug.LogError(Tag + pMsg); } catch { }
        }

        public static void Debug(string pMsg)
        {
            if (!Verbose) return;
            try { UnityEngine.Debug.Log(Tag + pMsg); } catch { }
        }
    }
}
