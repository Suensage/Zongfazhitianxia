using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ZongFaZhiExt.Core
{
    /// <summary>
    /// 帧内耗时分布探针（2026-12-16）：回答「放弃渲染能快多少」。
    ///
    /// 挂钩（MapBox，均为主线程）：
    ///   · MapBox.Update               → 帧间隔 / Update 内总耗时
    ///   · MapBox.updateSimulation     → 模拟耗时（含 updateMapLayers）
    ///   · MapBox.updateMapLayers      → 地图层绘制（渲染）
    ///   · MapBox.renderStuff          → 单位/特效精灵渲染
    ///   · MapBox.calculateVisibleObjects → 可见对象计算（渲染前置）
    ///
    /// 每 10 秒一行：
    ///   PerfRender: 10.0s 250 帧 | 帧间隔均 40.1ms（FPS 24.9）| Update 内 36.2ms =
    ///     updateSimulation 22.1ms（其中 updateMapLayers 8.5ms）+ renderStuff 6.4ms +
    ///     calculateVisibleObjects 2.1ms + 其它 5.6ms | 帧外 3.9ms | 渲染合计 17.0ms（占帧 42%）
    ///
    /// 读法：渲染合计 = updateMapLayers + renderStuff + calculateVisibleObjects（不含 updateDynamicSprites）。
    ///   占比大 → 快进时跳过渲染收益大；占比小 → 不值得做（只走 x40 加速）。
    /// </summary>
    internal static class PerfRenderProbe
    {
        public static bool Enabled = true;
        public const float REPORT_INTERVAL = 10f;

        // 时间戳（Stopwatch tick）
        private static long _updT0, _simT0, _mlT0, _rsT0, _visT0, _dynT0, _lightT0;
        private static long _lastFramePrefix;
        private static bool _hasFrame;

        // 累加（ms）
        private static double _intervalSum, _intervalMax;
        private static double _updateSum, _simSum, _mlSum, _rsSum, _visSum, _dynSum, _lightSum;
        private static long _frames;
        private static float _lastReport = -1f;

        private static bool _installed;

        public static void Reset()
        {
            _hasFrame = false;
            _intervalSum = _intervalMax = 0;
            _updateSum = _simSum = _mlSum = _rsSum = _visSum = _dynSum = _lightSum = 0;
            _frames = 0;
            _lastReport = -1f;
        }

        public static void Install(Harmony pHarmony)
        {
            if (_installed) return;
            _installed = true;

            try
            {
                Type t = typeof(MapBox);

                MethodInfo mUpd = t.GetMethod("Update", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (mUpd != null)
                {
                    pHarmony.Patch(mUpd,
                        prefix: new HarmonyMethod(typeof(PerfRenderProbe), nameof(UpdatePrefix)),
                        postfix: new HarmonyMethod(typeof(PerfRenderProbe), nameof(UpdatePostfix)));
                }
                PatchOne(pHarmony, t, "updateSimulation", nameof(SimPrefix), nameof(SimPostfix));
                PatchOne(pHarmony, t, "updateMapLayers", nameof(MapLayersPrefix), nameof(MapLayersPostfix));
                PatchOne(pHarmony, t, "renderStuff", nameof(RenderStuffPrefix), nameof(RenderStuffPostfix));
                PatchOne(pHarmony, t, "calculateVisibleObjects", nameof(VisiblePrefix), nameof(VisiblePostfix));
                PatchOne(pHarmony, t, "updateDynamicSprites", nameof(DynPrefix), nameof(DynPostfix));
                try
                {
                    Type tLight = typeof(MapBox).Assembly.GetType("LightRenderer");
                    if (tLight != null)
                    {
                        MethodInfo ml = tLight.GetMethod("update", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance);
                        if (ml != null)
                        {
                            pHarmony.Patch(ml,
                                prefix: new HarmonyMethod(typeof(PerfRenderProbe), nameof(LightPrefix)),
                                postfix: new HarmonyMethod(typeof(PerfRenderProbe), nameof(LightPostfix)));
                        }
                    }
                }
                catch (Exception le) { ExtLog.Warn("PerfRenderProbe.LightRenderer 挂载失败: " + le.Message); }

                ExtLog.Info("PerfRenderProbe: 帧耗时分布探针已挂载（Update/updateSimulation/updateMapLayers/renderStuff/calculateVisibleObjects/updateDynamicSprites/LightRenderer.update）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("PerfRenderProbe.Install: " + e.Message);
            }
        }

        private static void PatchOne(Harmony pHarmony, Type t, string pMethod, string pPrefix, string pPostfix)
        {
            try
            {
                MethodInfo m = t.GetMethod(pMethod, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (m == null) { ExtLog.Warn("PerfRenderProbe: 未找到 MapBox." + pMethod); return; }
                pHarmony.Patch(m,
                    prefix: new HarmonyMethod(typeof(PerfRenderProbe), pPrefix),
                    postfix: new HarmonyMethod(typeof(PerfRenderProbe), pPostfix));
            }
            catch (Exception e) { ExtLog.Warn("PerfRenderProbe." + pMethod + " 挂载失败: " + e.Message); }
        }

        private static long Now { get { return System.Diagnostics.Stopwatch.GetTimestamp(); } }
        private static double Ms(long pFrom) { return (Now - pFrom) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; }

        // ── MapBox.Update ──
        public static void UpdatePrefix()
        {
            if (!Enabled) return;
            try
            {
                long now = Now;
                if (_hasFrame)
                {
                    double gap = (now - _lastFramePrefix) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    _intervalSum += gap;
                    if (gap > _intervalMax) _intervalMax = gap;
                }
                _hasFrame = true;
                _lastFramePrefix = now;
                _updT0 = now;
            }
            catch { }
        }

        public static void UpdatePostfix()
        {
            if (!Enabled) return;
            try
            {
                _updateSum += Ms(_updT0);
                _frames++;
                float now = Time.realtimeSinceStartup;
                if (_lastReport < 0f) { _lastReport = now; return; }
                float span = now - _lastReport;
                if (span < REPORT_INTERVAL) return;
                Report(span);
            }
            catch { }
        }

        // ── 各子阶段 ──
        public static void SimPrefix() { if (Enabled) { try { _simT0 = Now; } catch { } } }
        public static void SimPostfix() { if (Enabled) { try { _simSum += Ms(_simT0); } catch { } } }
        public static void MapLayersPrefix() { if (Enabled) { try { _mlT0 = Now; } catch { } } }
        public static void MapLayersPostfix() { if (Enabled) { try { _mlSum += Ms(_mlT0); } catch { } } }
        public static void RenderStuffPrefix() { if (Enabled) { try { _rsT0 = Now; } catch { } } }
        public static void RenderStuffPostfix() { if (Enabled) { try { _rsSum += Ms(_rsT0); } catch { } } }
        public static void VisiblePrefix() { if (Enabled) { try { _visT0 = Now; } catch { } } }
        public static void VisiblePostfix() { if (Enabled) { try { _visSum += Ms(_visT0); } catch { } } }
        public static void DynPrefix() { if (Enabled) { try { _dynT0 = Now; } catch { } } }
        public static void DynPostfix() { if (Enabled) { try { _dynSum += Ms(_dynT0); } catch { } } }
        public static void LightPrefix() { if (Enabled) { try { _lightT0 = Now; } catch { } } }
        public static void LightPostfix() { if (Enabled) { try { _lightSum += Ms(_lightT0); } catch { } } }

        private static void Report(float pSpan)
        {
            try
            {
                long n = _frames;
                if (n <= 0) { _lastReport = Time.realtimeSinceStartup; return; }

                double interval = _intervalSum / n;
                double update = _updateSum / n;
                double sim = _simSum / n;
                double ml = _mlSum / n;
                double rs = _rsSum / n;
                double vis = _visSum / n;
                double dyn = _dynSum / n;
                double light = _lightSum / n;
                double render = ml + rs + vis + dyn + light;
                double other = update - sim - rs - vis - dyn - light;
                if (other < 0) other = 0;
                double outside = interval - update;
                if (outside < 0) outside = 0;
                double fps = interval > 0.01 ? 1000.0 / interval : 0;
                double renderPct = interval > 0.01 ? render / interval * 100 : 0;

                var sb = new StringBuilder(260);
                sb.Append("PerfRender: ").Append(pSpan.ToString("0.0")).Append("s ").Append(n).Append(" 帧 | 帧间隔均 ")
                  .Append(interval.ToString("0.0")).Append("ms（FPS ").Append(fps.ToString("0.0")).Append("；峰 ")
                  .Append(_intervalMax.ToString("0")).Append("ms）| Update 内 ").Append(update.ToString("0.0")).Append("ms = ")
                  .Append("updateSimulation ").Append(sim.ToString("0.0")).Append("ms（其中 updateMapLayers ")
                  .Append(ml.ToString("0.0")).Append("ms）+ renderStuff ").Append(rs.ToString("0.0"))
                  .Append("ms + calculateVisibleObjects ").Append(vis.ToString("0.0")).Append("ms + updateDynamicSprites ")
                  .Append(dyn.ToString("0.0")).Append("ms + LightRenderer ").Append(light.ToString("0.0"))
                  .Append("ms + 其它（AI/UI/杂） ").Append(other.ToString("0.0")).Append("ms | 帧外 ")
                  .Append(outside.ToString("0.0")).Append("ms | 渲染合计 ").Append(render.ToString("0.0"))
                  .Append("ms（占帧 ").Append(renderPct.ToString("0")).Append("%）");

                ExtLog.Info(sb.ToString());
            }
            catch (Exception e) { ExtLog.Debug("PerfRenderProbe.Report: " + e.Message); }
            finally
            {
                _intervalSum = _intervalMax = 0;
                _updateSum = _simSum = _mlSum = _rsSum = _visSum = _dynSum = _lightSum = 0;
                _frames = 0;
                _lastReport = Time.realtimeSinceStartup;
            }
        }
    }
}
