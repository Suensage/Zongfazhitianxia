using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ZongFaZhiExt.Core
{
    /// <summary>
    /// 帝国记录桥接 —— 读写本体的 CountryRecord。
    ///
    /// ═══ 为什么需要这个类 ═══
    ///
    /// `CountryRecord` 是宗法制本体里的 `internal sealed class`，
    /// 扩展无法用代码直接引用，只能靠反射。
    ///
    /// 我们需要读写的只有两个字段：
    ///   · `int regime`             0 = 王, 1 = 帝
    ///   · `long kingdomId`         对应王国
    /// 以及调用 `LineageLedger.TryGetCountry(long, out CountryRecord)` 取记录。
    ///
    /// ═══ 设计原则 ═══
    ///
    ///   · 所有反射成员在首次使用时缓存，之后调用接近原生速度
    ///   · 任何一步失败都返回 false/默认值，绝不抛异常打断游戏
    ///   · 找不到本体时整个类静默降级（不报错，功能不生效）
    /// ═══
    /// </summary>
    internal static class ImperialBridge
    {
        private static bool _ready;
        private static bool _available;

        private static Type _tCountryRecord;
        private static Type _tLineageLedger;
        private static MethodInfo _miTryGetCountry;

        private static FieldInfo _fiRegime;
        private static FieldInfo _fiKingdomId;
        private static FieldInfo _fiImperialSinceYear;
        private static FieldInfo _fiLostMandate;
        private static FieldInfo _fiImperialWarId;

        /// <summary>本体是否可用（找不到就说功能不生效）。</summary>
        public static bool Available { get { EnsureReady(); return _available; } }

        private static void EnsureReady()
        {
            if (_ready) return;
            _ready = true;

            try
            {
                _tLineageLedger = ZfzBridge.FindType("Chinese_Name.debug.LineageLedger");
                if (_tLineageLedger == null)
                {
                    ExtLog.Warn("ImperialBridge: 未找到 LineageLedger");
                    return;
                }

                // CountryRecord 是 LineageLedger 的嵌套类型，或同名程序集里的独立类型
                _tCountryRecord = ZfzBridge.FindType("Chinese_Name.debug.CountryRecord");
                if (_tCountryRecord == null)
                {
                    _tCountryRecord = _tLineageLedger.GetNestedType("CountryRecord",
                        BindingFlags.Public | BindingFlags.NonPublic);
                }
                if (_tCountryRecord == null)
                {
                    ExtLog.Warn("ImperialBridge: 未找到 CountryRecord");
                    return;
                }

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                _fiRegime = _tCountryRecord.GetField("regime", F);
                _fiKingdomId = _tCountryRecord.GetField("kingdomId", F);

                // 下面这些是可选的（用于诊断和后续扩展），缺失不影响核心功能
                _fiImperialSinceYear = _tCountryRecord.GetField("imperialSinceYear", F);
                _fiLostMandate = _tCountryRecord.GetField("lostMandate", F);
                _fiImperialWarId = _tCountryRecord.GetField("imperialWarId", F);

                if (_fiRegime == null || _fiKingdomId == null)
                {
                    ExtLog.Warn("ImperialBridge: CountryRecord 缺少 regime/kingdomId 字段");
                    return;
                }

                // TryGetCountry(long, out CountryRecord)
                foreach (MethodInfo m in _tLineageLedger.GetMethods(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (m.Name != "TryGetCountry") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 2 && ps[0].ParameterType == typeof(long))
                    {
                        _miTryGetCountry = m;
                        break;
                    }
                }

                if (_miTryGetCountry == null)
                {
                    ExtLog.Warn("ImperialBridge: 未找到 TryGetCountry");
                    return;
                }

                _available = true;
                ExtLog.Info("ImperialBridge: 就绪（regime/year/lostMandate/warId 均可访问）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("ImperialBridge 初始化失败: " + e.Message);
            }
        }

        // ═══════════ 读取 ═══════════

        /// <summary>按王国 ID 取 CountryRecord（失败返回 null）。</summary>
        public static object GetRecord(long pKingdomId)
        {
            EnsureReady();
            if (!_available) return null;

            try
            {
                object[] args = { pKingdomId, null };
                object ok = _miTryGetCountry.Invoke(null, args);
                if (ok is bool b && b) return args[1];
            }
            catch { }
            return null;
        }

        /// <summary>读 regime：0 = 王，1 = 帝。</summary>
        public static int GetRegime(object pRecord)
        {
            if (pRecord == null || _fiRegime == null) return 0;
            try { return (int)_fiRegime.GetValue(pRecord); }
            catch { return 0; }
        }

        /// <summary>写 regime。这是本类的核心能力。</summary>
        public static bool SetRegime(object pRecord, int pRegime)
        {
            if (pRecord == null || _fiRegime == null) return false;
            try { _fiRegime.SetValue(pRecord, pRegime); return true; }
            catch { return false; }
        }

        // ═══════════ 主动称帝 ═══════════

        private static MethodInfo _miClaim;

        /// <summary>
        /// 主动调用本体的 ImperialSystem.Claim，让某国正式称帝。
        ///
        /// ═══ 为什么需要 ═══
        ///
        /// 我们的 Postfix 挂在 ImperialSystem.Eligible 上，会把结果翻成 true。
        /// 但 Annual 的循环随后调用的是：
        ///     Claim(kingdom, record, year, null)
        /// 这里的 record 来自 Eligible 的 out 参数。
        ///
        /// Eligible 在某些提前返回路径（国王资格、摄政、临时状态等）会把
        /// out 参数留成 null。此时 Claim 第一行就 `if (pRecord == null) return;`
        /// —— 空转，谁也没称帝。
        ///
        /// 所以我们在 Postfix 里自己查一次有效 record 并补调 Claim。
        /// Claim 自身幂等（regime 已是 1 就返回），重复调用无害。
        /// ═══
        /// </summary>
        public static bool InvokeClaim(Kingdom pKingdom, object pRecord, int pYear)
        {
            EnsureReady();
            if (!_available || pKingdom == null || pRecord == null) return false;

            try
            {
                if (_miClaim == null)
                {
                    Type tSys = ZfzBridge.FindType("Chinese_Name.lineage.ImperialSystem");
                    if (tSys == null) return false;

                    foreach (MethodInfo m in tSys.GetMethods(
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        if (m.Name != "Claim") continue;
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length == 4)
                        {
                            _miClaim = m;
                            break;
                        }
                    }
                }
                if (_miClaim == null) return false;

                _miClaim.Invoke(null, new object[] { pKingdom, pRecord, pYear, null });
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("ImperialBridge.InvokeClaim: " + e.Message);
                return false;
            }
        }

        public static long GetKingdomId(object pRecord)
        {
            if (pRecord == null || _fiKingdomId == null) return -1L;
            try { return (long)_fiKingdomId.GetValue(pRecord); }
            catch { return -1L; }
        }

        public static int GetImperialSinceYear(object pRecord)
        {
            if (pRecord == null || _fiImperialSinceYear == null) return -1;
            try { return (int)_fiImperialSinceYear.GetValue(pRecord); }
            catch { return -1; }
        }

        public static bool GetLostMandate(object pRecord)
        {
            if (pRecord == null || _fiLostMandate == null) return false;
            try { return (bool)_fiLostMandate.GetValue(pRecord); }
            catch { return false; }
        }

        public static long GetWarId(object pRecord)
        {
            if (pRecord == null || _fiImperialWarId == null) return -1L;
            try { return (long)_fiImperialWarId.GetValue(pRecord); }
            catch { return -1L; }
        }

        // ═══════════ 枚举所有帝国 ═══════════

        /// <summary>
        /// 枚举当前所有 regime == 1 的国家。
        /// 返回 (kingdomId, record) 列表。
        /// </summary>
        public static List<KeyValuePair<long, object>> AllEmpires()
        {
            var result = new List<KeyValuePair<long, object>>();
            EnsureReady();
            if (!_available) return result;

            try
            {
                if (World.world == null || World.world.kingdoms == null) return result;

                List<Kingdom> kingdoms = World.world.kingdoms.list;
                if (kingdoms == null) return result;

                for (int i = 0; i < kingdoms.Count; i++)
                {
                    Kingdom k = kingdoms[i];
                    if (k == null || k.data == null || k.isRekt()) continue;

                    object rec = GetRecord(k.getID());
                    if (rec == null) continue;
                    if (GetRegime(rec) != 1) continue;

                    result.Add(new KeyValuePair<long, object>(k.getID(), rec));
                }
            }
            catch { }

            return result;
        }
    }
}
