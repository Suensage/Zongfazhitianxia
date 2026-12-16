using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace ZongFaZhiExt.Core
{
    /// <summary>
    /// 性能探针（2026-12-16）：大图卡顿定位用。
    ///   · 每帧测「扩展 Tick」总耗时（均/峰）
    ///   · 每个系统单独计时（均/峰/次），按总耗时排序
    ///   · 每 PERF_REPORT_SECONDS 秒打一行 `Perf:`（含 单位/城/国 数量）
    /// 零分配热路径：GetTimestamp（无 Stopwatch 对象）+ 静态 lambda（无闭包）。
    /// 关闭：PerfProbe.Enabled = false。
    /// </summary>
    internal static class PerfProbe
    {
        public static bool Enabled = true;
        public const float REPORT_INTERVAL = 10f;

        private sealed class Stat
        {
            public double total;
            public double max;
            public int calls;
        }

        private static readonly Dictionary<string, Stat> _stats = new Dictionary<string, Stat>();
        private static float _lastReport = -1f;
        private static long _frames;
        private static double _frameTotalMs;
        private static double _frameMaxMs;
        private static long _frameStart;

        public static void Reset()
        {
            _stats.Clear();
            _lastReport = -1f;
            _frames = 0;
            _frameTotalMs = 0;
            _frameMaxMs = 0;
        }

        public static void FrameBegin()
        {
            if (!Enabled) return;
            _frameStart = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        public static void FrameEnd()
        {
            if (!Enabled) return;
            try
            {
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - _frameStart) * 1000.0
                            / System.Diagnostics.Stopwatch.Frequency;
                _frames++;
                _frameTotalMs += ms;
                if (ms > _frameMaxMs) _frameMaxMs = ms;

                float now = Time.realtimeSinceStartup;
                if (_lastReport < 0f) { _lastReport = now; return; }
                float span = now - _lastReport;
                if (span < REPORT_INTERVAL) return;
                Report(span);
            }
            catch { }
        }

        /// <summary>计时并执行一个系统调用；异常按原样记 Debug 日志（与原来 try/catch 等价）。</summary>
        public static void Run(string pName, Action pAction, string pErrMsg)
        {
            if (!Enabled)
            {
                try { pAction(); }
                catch (Exception e) { if (!string.IsNullOrEmpty(pErrMsg)) ExtLog.Debug(pErrMsg + " " + e.Message); }
                return;
            }

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { pAction(); }
            catch (Exception e) { if (!string.IsNullOrEmpty(pErrMsg)) ExtLog.Debug(pErrMsg + " " + e.Message); }
            finally
            {
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0
                            / System.Diagnostics.Stopwatch.Frequency;
                Stat s;
                if (!_stats.TryGetValue(pName, out s))
                {
                    s = new Stat();
                    _stats[pName] = s;
                }
                s.total += ms;
                if (ms > s.max) s.max = ms;
                s.calls++;
            }
        }

        private static void Report(float pSpan)
        {
            try
            {
                long frames = _frames;
                double avg = frames > 0 ? _frameTotalMs / frames : 0;
                double max = _frameMaxMs;

                // 系统按总耗时排序（只取前 12）
                var list = new List<KeyValuePair<string, Stat>>(_stats);
                list.Sort(delegate (KeyValuePair<string, Stat> a, KeyValuePair<string, Stat> b)
                {
                    return b.Value.total.CompareTo(a.Value.total);
                });

                var sb = new StringBuilder(320);
                sb.Append("Perf: ").Append(pSpan.ToString("0.0")).Append("s ")
                  .Append(frames).Append(" 帧 | 扩展Tick 均 ").Append(avg.ToString("0.00")).Append("ms 峰 ")
                  .Append(max.ToString("0.0")).Append("ms | ");
                int n = Math.Min(list.Count, 12);
                for (int i = 0; i < n; i++)
                {
                    if (i > 0) sb.Append("; ");
                    Stat s = list[i].Value;
                    double a = s.calls > 0 ? s.total / s.calls : 0;
                    sb.Append(list[i].Key).Append(' ')
                      .Append(a.ToString("0.00")).Append('/').Append(s.max.ToString("0.0")).Append("ms×").Append(s.calls);
                }

                // 世界规模
                int units = 0, cities = 0, kingdoms = 0;
                try { units = World.world.units.getSimpleList().Count; } catch { }
                try { cities = World.world.cities.list.Count; } catch { }
                try { kingdoms = World.world.kingdoms.list.Count; } catch { }
                sb.Append(" | 世界: 单位 ").Append(units).Append(" 城 ").Append(cities).Append(" 国 ").Append(kingdoms);

                ExtLog.Info(sb.ToString());
            }
            catch (Exception e) { ExtLog.Debug("PerfProbe.Report: " + e.Message); }
            finally
            {
                _stats.Clear();
                _frames = 0;
                _frameTotalMs = 0;
                _frameMaxMs = 0;
                _lastReport = Time.realtimeSinceStartup;
            }
        }
    }
}
