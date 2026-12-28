using HalconDotNet;
using Plugin.EdgeDamage.Core;
using Plugin.EdgeDamage.Models;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace EdgeDamageSetEval
{
    /// <summary>
    /// 边缘破损检测测试集评测：
    /// 复用克隆进来的 EdgeDamageEngine，对测试集 NG/OK 源图按“人为标注图”的红框 ROI 跑检测，
    /// 对比预期：NG 图应判 NG（有破损点）、OK 图应判 OK（无破损点）。
    /// 算法参数可用环境变量覆盖（便于调参验证）：
    /// EDGE_THRESHOLD / EDGE_SIGMA / EDGE_POLARITY(0=all,1=positive,2=negative) / EDGE_SELECT(0=first,1=last) /
    /// EDGE_INTERVAL / EDGE_FIT / EDGE_MIN / EDGE_MAX。
    /// </summary>
    internal static class Program
    {
        private const string DefaultSetRoot = @"D:\项目\模切项目\茜恩\边缘破损测试集";

        private struct Box
        {
            public double X1, X2, Y1, Y2;
        }

        private static int Main(string[] args)
        {
            string root = args.Length > 0 ? args[0] : DefaultSetRoot;
            string outDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "eval_out");
            Directory.CreateDirectory(outDir);

            int ngTotal = 0, ngDetected = 0, okTotal = 0, okCorrect = 0, errors = 0;
            int fileIndex = 0;
            foreach (string kind in new[] { "NG", "OK" })
            {
                string dir = Path.Combine(root, kind);
                if (!Directory.Exists(dir))
                {
                    Console.WriteLine("缺少目录: " + dir);
                    errors++;
                    continue;
                }
                string[] files = Directory.GetFiles(dir, "*.jpg");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string file in files)
                {
                    fileIndex++;
                    string name = Path.GetFileName(file);
                    string ann = Path.Combine(root, "人为标注图", name);
                    Console.WriteLine("==== [" + kind + "] " + name);
                    if (!File.Exists(ann))
                    {
                        Console.WriteLine("  缺少标注图: " + ann);
                        errors++;
                        continue;
                    }

                    List<Box> boxes = ExtractRedBoxes(ann);
                    Console.WriteLine("  标注ROI数=" + boxes.Count);
                    if (boxes.Count == 0)
                    {
                        errors++;
                        continue;
                    }

                    HObject image;
                    HOperatorSet.ReadImage(out image, file);
                    EdgeDamageParams p = BuildParams(boxes);
                    EdgeDamageResult r = new EdgeDamageEngine().Run(image, p);

                    bool expectedNg = kind == "NG";
                    if (!r.Success)
                    {
                        Console.WriteLine("  执行失败: " + r.Message);
                        errors++;
                    }
                    else
                    {
                        bool predictedNg = !r.IsOK;
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "  结果={0} 破损点={1} 边缘点={2} 耗时={3}ms",
                            r.IsOK ? "OK" : "NG", r.BrokenPoints.Count, r.EdgePointCount, r.ElapsedMs));
                        foreach (EdgeDamageRoiResult rr in r.RoiResults)
                        {
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                "  ROI-{0}: edgePts={1} broken={2} line=({3:F1},{4:F1})-({5:F1},{6:F1})",
                                rr.RoiIndex, rr.EdgePointCount, rr.BrokenCount, rr.LineStartRow, rr.LineStartCol, rr.LineEndRow, rr.LineEndCol));
                        }
                        if (r.BrokenPoints.Count > 0)
                        {
                            double minRow = double.MaxValue, maxRow = double.MinValue, minCol = double.MaxValue, maxCol = double.MinValue, maxDist = 0;
                            foreach (EdgeDamageBrokenPoint bp in r.BrokenPoints)
                            {
                                if (bp.Row < minRow) minRow = bp.Row;
                                if (bp.Row > maxRow) maxRow = bp.Row;
                                if (bp.Col < minCol) minCol = bp.Col;
                                if (bp.Col > maxCol) maxCol = bp.Col;
                                if (bp.Distance > maxDist) maxDist = bp.Distance;
                            }
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "  破损点范围 row[{0:F0}..{1:F0}] col[{2:F0}..{3:F0}] 最大距离={4:F1}px",
                                minRow, maxRow, minCol, maxCol, maxDist));
                        }
                        if (expectedNg)
                        {
                            ngTotal++;
                            if (predictedNg) ngDetected++;
                            Console.WriteLine("  预期NG -> " + (predictedNg ? "检出" : "漏检"));
                        }
                        else
                        {
                            okTotal++;
                            if (!predictedNg) okCorrect++;
                            Console.WriteLine("  预期OK -> " + (!predictedNg ? "正确" : "误报"));
                        }
                    }

                    if (r.ResultImage != null && r.ResultImage.IsInitialized())
                    {
                        string outPath = Path.Combine(outDir, string.Format(CultureInfo.InvariantCulture, "{0:D2}_{1}_result.png", fileIndex, kind));
                        try { HOperatorSet.WriteImage(r.ResultImage, "png", 0, outPath); }
                        catch (Exception ex) { Console.WriteLine("  结果图保存失败: " + ex.Message); }
                    }
                    r.Dispose();
                    image.Dispose();
                }
            }

            Console.WriteLine("====================");
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "汇总: NG 检出 {0}/{1}，OK 正确 {2}/{3}，错误 {4}", ngDetected, ngTotal, okCorrect, okTotal, errors));
            Console.WriteLine("结果图目录: " + outDir);
            Console.WriteLine((errors == 0 && ngDetected == ngTotal && okCorrect == okTotal) ? "ALL PASS" : "FAILURES");
            return (errors == 0 && ngDetected == ngTotal && okCorrect == okTotal) ? 0 : 1;
        }

        /// <summary>从标注图中提取红色矩形框（RGB 中 R 明显大于 G、B 的像素按 x 间隙聚类）。</summary>
        private static List<Box> ExtractRedBoxes(string path)
        {
            List<int> xs = new List<int>();
            List<int> ys = new List<int>();
            using (Bitmap bmp = new Bitmap(path))
            {
                Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
                BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int stride = data.Stride;
                    byte[] line = new byte[stride];
                    for (int y = 0; y < bmp.Height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), line, 0, stride);
                        for (int x = 0; x < bmp.Width; x++)
                        {
                            int i = x * 3;
                            int b = line[i], g = line[i + 1], r = line[i + 2];
                            if (r > g + 40 && r > b + 40)
                            {
                                xs.Add(x);
                                ys.Add(y);
                            }
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }

            List<Box> boxes = new List<Box>();
            if (xs.Count == 0) return boxes;
            int[] order = Enumerable.Range(0, xs.Count).OrderBy(i => xs[i]).ToArray();
            int start = 0;
            for (int i = 1; i <= order.Length; i++)
            {
                if (i == order.Length || xs[order[i]] - xs[order[i - 1]] > 30)
                {
                    if (i - start >= 20)
                    {
                        int x1 = int.MaxValue, x2 = int.MinValue, y1 = int.MaxValue, y2 = int.MinValue;
                        for (int k = start; k < i; k++)
                        {
                            int x = xs[order[k]], y = ys[order[k]];
                            if (x < x1) x1 = x;
                            if (x > x2) x2 = x;
                            if (y < y1) y1 = y;
                            if (y > y2) y2 = y;
                        }
                        boxes.Add(new Box { X1 = x1, X2 = x2, Y1 = y1, Y2 = y2 });
                    }
                    start = i;
                }
            }
            boxes.Sort((a, b) => a.X1.CompareTo(b.X1));
            return boxes;
        }

        private static EdgeDamageParams BuildParams(List<Box> boxes)
        {
            EdgeDamageParams p = new EdgeDamageParams
            {
                MeasureThreshold = EnvDouble("EDGE_THRESHOLD", 10.0),
                MeasureSigma = EnvDouble("EDGE_SIGMA", 1.0),
                Polarity = (EdgePolarity)EnvInt("EDGE_POLARITY", 0),
                Select = (EdgeSelect)EnvInt("EDGE_SELECT", 0),
                PointInterval = EnvDouble("EDGE_INTERVAL", 5.0),
                FitMaxDistance = EnvDouble("EDGE_FIT", 3.0),
                MinPointDistance = EnvDouble("EDGE_MIN", 0.0),
                MaxPointDistance = EnvDouble("EDGE_MAX", 3.0)
            };
            int index = 1;
            foreach (Box box in boxes)
            {
                // 标注框是竖直细长条：ROI 长轴取 90°（竖直），Length1 为半长，Length2 为半宽
                double height = box.Y2 - box.Y1;
                double width = box.X2 - box.X1;
                p.Rois.Add(new EdgeDamageRoi
                {
                    Index = index,
                    Enabled = true,
                    Name = "标注ROI-" + index,
                    CenterRow = (box.Y1 + box.Y2) / 2.0,
                    CenterCol = (box.X1 + box.X2) / 2.0,
                    AngleDeg = 90,
                    Length1 = height / 2.0,
                    Length2 = width / 2.0
                });
                index++;
            }
            return p;
        }

        private static double EnvDouble(string name, double fallback)
        {
            string v = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(v)) return fallback;
            return double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : fallback;
        }

        private static int EnvInt(string name, int fallback)
        {
            string v = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(v)) return fallback;
            return int.TryParse(v.Trim(), out int i) ? i : fallback;
        }
    }
}
