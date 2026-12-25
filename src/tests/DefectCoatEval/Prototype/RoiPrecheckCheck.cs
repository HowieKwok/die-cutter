using Plugin.FastDefectCoat.Core.Detection;
using System;

namespace DefectCoatEval
{
    /// <summary>ROI 前置通道参数默认值、触发边界、阈值上下界与高级参数归一化/复制自检。</summary>
    internal static class RoiPrecheckCheck
    {
        public static int Run()
        {
            int failures = 0;
            Check("defaults", Defaults);
            Check("trigger-boundaries", TriggerBoundaries);
            Check("custom-params", CustomParams);
            Check("normalize-and-copy", NormalizeAndCopy);
            Console.WriteLine("roi-precheck-check 完成：failures=" + failures);
            return failures;
        }

        private static void Check(string name, Func<bool> test)
        {
            bool ok = false;
            try { ok = test(); } catch { ok = false; }
            Console.WriteLine((ok ? "PASS " : "FAIL ") + "roi-precheck-" + name);
            if (!ok) throw new Exception("roi precheck check failed: " + name);
        }

        private static bool Defaults()
        {
            AdvancedDetectionParams p = new AdvancedDetectionParams();
            return Math.Abs(p.RoiReferenceGray - 73.0) < 1e-9
                && Math.Abs(p.RoiDarkDeviation - 36.5) < 1e-9
                && Math.Abs(p.RoiBrightDeviation - 91.0) < 1e-9;
        }

        private static bool TriggerBoundaries()
        {
            AdvancedDetectionParams p = new AdvancedDetectionParams();
            bool dark = RoiPrecheckRule.TryDecide(5.0, p.RoiReferenceGray, p.RoiDarkDeviation, p.RoiBrightDeviation,
                out bool darkLight, out int dMin, out int dMax);
            if (!dark || darkLight || dMin != 0 || dMax != 36) return false;
            bool darkEdge = RoiPrecheckRule.TryDecide(36.5, p.RoiReferenceGray, p.RoiDarkDeviation, p.RoiBrightDeviation,
                out bool edgeLight, out _, out int edgeMax);
            if (!darkEdge || edgeLight || edgeMax != 36) return false;
            bool light = RoiPrecheckRule.TryDecide(222.0, p.RoiReferenceGray, p.RoiDarkDeviation, p.RoiBrightDeviation,
                out bool lightFlag, out int lMin, out int lMax);
            if (!light || !lightFlag || lMin != 164 || lMax != 255) return false;
            bool lightEdge = RoiPrecheckRule.TryDecide(164.0, p.RoiReferenceGray, p.RoiDarkDeviation, p.RoiBrightDeviation,
                out bool leLight, out int leMin, out _);
            if (!lightEdge || !leLight || leMin != 164) return false;
            return !RoiPrecheckRule.TryDecide(73.0, p.RoiReferenceGray, p.RoiDarkDeviation, p.RoiBrightDeviation,
                out _, out _, out _);
        }

        private static bool CustomParams()
        {
            bool dark = RoiPrecheckRule.TryDecide(80.0, 100.0, 20.0, 50.0,
                out bool dLight, out int dMin, out int dMax);
            if (!dark || dLight || dMin != 0 || dMax != 80) return false;
            bool light = RoiPrecheckRule.TryDecide(150.0, 100.0, 20.0, 50.0,
                out bool lLight, out int lMin, out int lMax);
            if (!light || !lLight || lMin != 150 || lMax != 255) return false;
            return !RoiPrecheckRule.TryDecide(81.0, 100.0, 20.0, 50.0, out _, out _, out _)
                && !RoiPrecheckRule.TryDecide(149.0, 100.0, 20.0, 50.0, out _, out _, out _);
        }

        private static bool NormalizeAndCopy()
        {
            AdvancedDetectionParams p = new AdvancedDetectionParams
            {
                RoiReferenceGray = 999,
                RoiDarkDeviation = 0,
                RoiBrightDeviation = -5
            };
            p.Normalize();
            if (Math.Abs(p.RoiReferenceGray - 255.0) > 1e-9
                || Math.Abs(p.RoiDarkDeviation - 1.0) > 1e-9
                || Math.Abs(p.RoiBrightDeviation - 1.0) > 1e-9)
                return false;
            AdvancedDetectionParams copy = p.Clone();
            if (!p.ValueEquals(copy)) return false;
            copy.RoiDarkDeviation = 12.5;
            return !p.ValueEquals(copy);
        }
    }
}
