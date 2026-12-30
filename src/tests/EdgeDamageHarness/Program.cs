using HalconDotNet;
using Plugin.EdgeDamage.Core;
using Plugin.EdgeDamage.Models;
using System;

namespace EdgeDamageHarness
{
    /// <summary>
    /// 边缘破损检测引擎的合成图自检：
    /// 1. 直线边缘无破损 → OK；
    /// 2. 边缘带凹口 → 只标记凹口处的点，NG；
    /// 3. 旋转边缘（角度约定） → OK。
    /// </summary>
    internal static class Program
    {
        private static int failures;

        private static int Main()
        {
            CheckStraightEdge();
            CheckNotch();
            CheckRotatedEdge();
            CheckPerformance();

            Console.WriteLine(failures == 0 ? "ALL PASS" : "FAILURES: " + failures);
            return failures == 0 ? 0 : 1;
        }

        private static void CheckStraightEdge()
        {
            HObject canvas = null;
            HObject image = null;
            HObject bright = null;
            try
            {
                HOperatorSet.GenImageConst(out canvas, "byte", 400, 300);
                HOperatorSet.GenRectangle1(out bright, 60, 40, 240, 360);
                HOperatorSet.PaintRegion(bright, canvas, out image, 200, "fill");

                EdgeDamageParams p = BaseParams();
                p.Rois.Add(new EdgeDamageRoi { Index = 1, Enabled = true, CenterRow = 60, CenterCol = 200, AngleDeg = 0, Length1 = 120, Length2 = 25 });
                EdgeDamageResult r = new EdgeDamageEngine().Run(image, p);
                bool ok = r.Success && r.IsOK && r.BrokenPoints.Count == 0 && r.EdgePointCount >= 40
                    && r.ResultImage != null && r.ResultImage.IsInitialized();
                Check("直线边缘无破损应OK", ok, "success=" + r.Success + " isOK=" + r.IsOK + " broken=" + r.BrokenPoints.Count + " edgePts=" + r.EdgePointCount + " msg=" + r.Message);
                r.Dispose();
            }
            finally
            {
                bright?.Dispose();
                image?.Dispose();
                canvas?.Dispose();
            }
        }

        private static void CheckNotch()
        {
            HObject canvas = null;
            HObject temp = null;
            HObject image = null;
            HObject bright = null;
            HObject notch = null;
            try
            {
                HOperatorSet.GenImageConst(out canvas, "byte", 400, 300);
                HOperatorSet.GenRectangle1(out bright, 60, 40, 240, 360);
                HOperatorSet.GenRectangle1(out notch, 60, 180, 77, 220);
                HOperatorSet.PaintRegion(bright, canvas, out temp, 200, "fill");
                HOperatorSet.PaintRegion(notch, temp, out image, 0, "fill");

                EdgeDamageParams p = BaseParams();
                p.Rois.Add(new EdgeDamageRoi { Index = 1, Enabled = true, CenterRow = 60, CenterCol = 200, AngleDeg = 0, Length1 = 140, Length2 = 25 });
                EdgeDamageResult r = new EdgeDamageEngine().Run(image, p);

                bool brokenOk = r.BrokenPoints.Count >= 3;
                bool regionOk = true;
                foreach (EdgeDamageBrokenPoint pt in r.BrokenPoints)
                {
                    if (pt.Col < 170 || pt.Col > 230 || pt.Row < 70 || pt.Distance < 10) regionOk = false;
                }
                bool ok = r.Success && !r.IsOK && brokenOk && regionOk && r.BrokenPointsXld != null && r.BrokenPointsXld.IsInitialized();
                Check("凹口破损应NG且只标凹口", ok, "success=" + r.Success + " isOK=" + r.IsOK + " broken=" + r.BrokenPoints.Count + " edgePts=" + r.EdgePointCount + " regionOk=" + regionOk + " msg=" + r.Message);
                r.Dispose();
            }
            finally
            {
                notch?.Dispose();
                bright?.Dispose();
                image?.Dispose();
                temp?.Dispose();
                canvas?.Dispose();
            }
        }

        private static void CheckRotatedEdge()
        {
            HObject canvas = null;
            HObject bright = null;
            HObject image = null;
            try
            {
                double rectPhi = 0.3;
                HOperatorSet.GenImageConst(out canvas, "byte", 400, 300);
                HOperatorSet.GenRectangle2(out bright, 150, 200, rectPhi, 100, 40);
                HOperatorSet.PaintRegion(bright, canvas, out image, 200, "fill");

                double edgeRow = 150 + 40 * Math.Cos(rectPhi);
                double edgeCol = 200 + 40 * Math.Sin(rectPhi);
                EdgeDamageParams p = BaseParams();
                p.Rois.Add(new EdgeDamageRoi
                {
                    Index = 1,
                    Enabled = true,
                    CenterRow = edgeRow,
                    CenterCol = edgeCol,
                    AngleDeg = -rectPhi * 180.0 / Math.PI,
                    Length1 = 80,
                    Length2 = 15
                });
                EdgeDamageResult r = new EdgeDamageEngine().Run(image, p);
                bool ok = r.Success && r.IsOK && r.BrokenPoints.Count == 0 && r.EdgePointCount >= 30;
                Check("旋转边缘角度约定应OK", ok, "success=" + r.Success + " isOK=" + r.IsOK + " broken=" + r.BrokenPoints.Count + " edgePts=" + r.EdgePointCount + " msg=" + r.Message);
                r.Dispose();
            }
            finally
            {
                bright?.Dispose();
                image?.Dispose();
                canvas?.Dispose();
            }
        }

        /// <summary>性能基准：4096×1106 灰度图 + 2 个长 ROI（共 780 个采样剖面），不含结果图合成，执行耗时须 &lt; 5ms。</summary>
        private static void CheckPerformance()
        {
            HObject canvas = null;
            HObject bright = null;
            HObject image = null;
            try
            {
                HOperatorSet.GenImageConst(out canvas, "byte", 4096, 1106);
                HOperatorSet.GenRectangle1(out bright, 60, 40, 1046, 3556);
                HOperatorSet.PaintRegion(bright, canvas, out image, 200, "fill");

                EdgeDamageParams p = BaseParams();
                p.Rois.Add(new EdgeDamageRoi { Index = 1, Enabled = true, CenterRow = 60, CenterCol = 2048, AngleDeg = 0, Length1 = 1500, Length2 = 25 });
                p.Rois.Add(new EdgeDamageRoi { Index = 2, Enabled = true, CenterRow = 553, CenterCol = 3556, AngleDeg = 90, Length1 = 450, Length2 = 25 });

                EdgeDamageEngine engine = new EdgeDamageEngine();
                EdgeDamageResult warm = engine.Run(image, p, false);
                bool ok = warm.Success && warm.IsOK && warm.BrokenPoints.Count == 0 && warm.EdgePointCount >= 700 && warm.ResultImage == null;
                string detail = "success=" + warm.Success + " isOK=" + warm.IsOK + " broken=" + warm.BrokenPoints.Count + " edgePts=" + warm.EdgePointCount + " msg=" + warm.Message;
                warm.Dispose();
                Check("性能基准场景应正确且不含结果图", ok, detail);

                const int rounds = 15;
                double[] costs = new double[rounds];
                for (int i = 0; i < rounds; i++)
                {
                    System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
                    EdgeDamageResult r = engine.Run(image, p, false);
                    watch.Stop();
                    costs[i] = watch.Elapsed.TotalMilliseconds;
                    if (!r.Success || !r.IsOK) ok = false;
                    r.Dispose();
                }
                Array.Sort(costs);
                double median = costs[rounds / 2];
                Check("执行耗时<5ms(4096x1106,2个长ROI,不含结果图)", ok && median < 5.0,
                    string.Format(System.Globalization.CultureInfo.InvariantCulture, "median={0:F3}ms min={1:F3}ms max={2:F3}ms", median, costs[0], costs[rounds - 1]));
            }
            finally
            {
                bright?.Dispose();
                image?.Dispose();
                canvas?.Dispose();
            }
        }

        private static EdgeDamageParams BaseParams()
        {
            return new EdgeDamageParams
            {
                MeasureThreshold = 10,
                MeasureSigma = 1,
                Polarity = EdgePolarity.All,
                Select = EdgeSelect.First,
                PointInterval = 5,
                FitMaxDistance = 2,
                MinPointDistance = 0,
                MaxPointDistance = 3
            };
        }

        private static void Check(string name, bool ok, string detail)
        {
            Console.WriteLine((ok ? "PASS " : "FAIL ") + name + " :: " + detail);
            if (!ok) failures++;
        }
    }
}
