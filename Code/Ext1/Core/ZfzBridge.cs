using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace ZongFaZhiExt.Core
{
    /// <summary>
    /// 对宗法制本体的反射访问封装。
    ///
    /// 背景：历史上本体与扩展模块分属两个程序集，本体核心类型（ImperialClaimCore / ImperialSystem /
    /// LineageLedger 等）均为 internal，扩展只能通过反射 + Harmony 操作。2026-12-16 两者已合并为
    /// 单一模组「宗法制·天下」，本体类型与本类同程序集——Assembly 属性找不到旧程序集时回退本程序集即可。
    ///
    /// 本类把所有"猜结构"的地方集中起来，任何一处失败都不会抛出到游戏主循环。
    /// </summary>
    internal static class ZfzBridge
    {
        private const string AsmName = "BOXZONGFAZHI";

        private static Assembly _asm;
        private static bool _resolved;

        /// <summary>宗法制程序集；未加载时返回 null。</summary>
        public static Assembly Assembly
        {
            get
            {
                if (_resolved) return _asm;
                _resolved = true;
                try
                {
                    foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        string n = a.GetName().Name;
                        if (n == AsmName || n == "宗法制")
                        {
                            _asm = a;
                            break;
                        }
                    }
                    if (_asm == null)
                    {
                        // 合并模组后本体类型与本类同程序集：直接回退本程序集
                        _asm = Assembly.GetExecutingAssembly();
                    }
                }
                catch
                {
                    _asm = null;
                }
                return _asm;
            }
        }

        public static bool Available => Assembly != null;

        /// <summary>按全名找类型（含 internal）。</summary>
        public static Type FindType(string pFullName)
        {
            Assembly asm = Assembly;
            if (asm == null) return null;
            try
            {
                Type t = asm.GetType(pFullName, false);
                if (t != null) return t;
                // 兜底：遍历
                foreach (Type x in asm.GetTypes())
                {
                    if (x.FullName == pFullName) return x;
                }
            }
            catch
            {
            }
            return null;
        }

        /// <summary>找方法（含 internal static）。</summary>
        public static MethodInfo FindMethod(Type pType, string pName, int pParamCount = -1)
        {
            if (pType == null) return null;
            try
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                                           BindingFlags.Static | BindingFlags.Instance;
                foreach (MethodInfo m in pType.GetMethods(flags))
                {
                    if (m.Name != pName) continue;
                    if (pParamCount >= 0 && m.GetParameters().Length != pParamCount) continue;
                    return m;
                }
            }
            catch
            {
            }
            return null;
        }

        /// <summary>
        /// 读取 LineageRules 上的静态字段（如 IMPERIAL_LAND_RATIO）。
        /// LineageRules 是 public，可正常反射。
        /// </summary>
        public static float ReadRuleFloat(string pFieldName, float pDefault)
        {
            try
            {
                Type t = FindType("Chinese_Name.constants.LineageRules");
                if (t == null) return pDefault;
                FieldInfo f = t.GetField(pFieldName, BindingFlags.Public | BindingFlags.NonPublic |
                                                      BindingFlags.Static);
                if (f == null) return pDefault;
                object v = f.GetValue(null);
                return v == null ? pDefault : Convert.ToSingle(v);
            }
            catch
            {
                return pDefault;
            }
        }

        /// <summary>诊断用：报告桥接状态。</summary>
        public static string Describe()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("ZfzBridge: ");
            if (!Available)
            {
                sb.Append("宗法制程序集未找到");
                return sb.ToString();
            }
            sb.Append("asm=").Append(Assembly.GetName().Name);
            string[] types =
            {
                "Chinese_Name.utils.ImperialClaimCore",
                "Chinese_Name.lineage.ImperialSystem",
                "Chinese_Name.constants.LineageRules",
                "Chinese_Name.debug.LineageLedger"
            };
            foreach (string tn in types)
            {
                sb.Append(", ").Append(tn.Split('.')[tn.Split('.').Length - 1])
                  .Append('=').Append(FindType(tn) != null ? "OK" : "MISS");
            }
            return sb.ToString();
        }
    }
}
