using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>离线评测直接复用插件检测后处理 GrayDefectRefiner，保证评测口径与插件一致。</summary>
    internal static partial class Program
    {
        private static List<RegionInfo> OfflineRefineRegions(GraySurfaceData data, GrayHillDefectResult hill,
            GrayRoiSource source, EvalOptions opt, double resolvedBrightness = 0, double thresholdScale = 0,
            AdvancedDetectionParams advanced = null)
        {
            List<RegionInfo> list = new List<RegionInfo>();
            double weakPeak = opt == null
                ? GrayHillDetectionParams.DefaultWeakSpotPeakThreshold
                : GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                    opt.WeakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
            double roiBrightnessGray = resolvedBrightness > 0
                ? GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(resolvedBrightness)
                : (opt == null
                    ? GrayAnomalyEnhancer.DefaultRoiBrightnessGray
                    : (GrayAnomalyEnhancer.IsAutoRoiBrightnessGray(opt.Brightness)
                       && data != null && data.RoiBrightnessGray > 0
                        ? data.RoiBrightnessGray : opt.Brightness));
            GrayDefectRefineOptions options = advanced != null
                ? advanced.CreateRefineOptions()
                : new GrayDefectRefineOptions();
            options.WeakSpotPeakThreshold = weakPeak;
            options.RoiBrightnessGray = roiBrightnessGray;
            options.ThresholdScale = thresholdScale;
            List<GrayRefinedDefectRegion> refined = RefineRegionsDispatch(opt, data, hill, source, options);
            if (refined == null) return list;
            int id = 0;
            foreach (GrayRefinedDefectRegion rr in refined)
            {
                if (rr == null) continue;
                list.Add(new RegionInfo
                {
                    Id = ++id,
                    Row1 = rr.Row1,
                    Col1 = rr.Col1,
                    Row2 = rr.Row2,
                    Col2 = rr.Col2,
                    PeakRow = rr.PeakRow,
                    PeakCol = rr.PeakCol,
                    PeakHeight = rr.PeakHeight,
                    SignedPeak = rr.SignedPeak,
                    Bright = rr.IsLight,
                    AreaPx2 = (long)(rr.Col2 - rr.Col1 + 1) * (rr.Row2 - rr.Row1 + 1),
                    HillCells = rr.HillCells,
                    BridgeCells = 0,
                    MatchedGt = false,
                    Score = rr.Score,
                    Source = rr.Source.ToString(),
                    BaseScore = rr.Score,
                    ContrastV = rr.ContrastV > 0 ? rr.ContrastV : ExtractContrastV(rr),
                    EffectiveAreaPx2 = rr.EffectiveAreaPx2 > 0 ? rr.EffectiveAreaPx2 : ComputeRegionEffectiveAreaPx2(rr, data, source, opt),
                    SupportMaskAreaPx2 = rr.SupportMaskAreaPx2,
                    LocalStableAreaPx2 = rr.LocalStableAreaPx2,
                    SizeFactor = 1.0,
                    StructFactor = 1.0,
                    PriorFactor = 1.0,
                    HasGeometry = rr.HasGeometry,
                    CenterRow = rr.CenterRow,
                    CenterCol = rr.CenterCol,
                    RectRow = rr.RectRow,
                    RectCol = rr.RectCol,
                    RectPhi = rr.RectPhi,
                    RectLength1 = rr.RectLength1,
                    RectLength2 = rr.RectLength2
                });
            }
            return list;
        }

        /// <summary>离线原型分发：启用异极性配对约束时走 OfflineGrayDefectRefiner，否则走插件原链路。</summary>
        private static List<GrayRefinedDefectRegion> RefineRegionsDispatch(EvalOptions opt,
            GraySurfaceData data, GrayHillDefectResult hill, GrayRoiSource source, GrayDefectRefineOptions options)
        {
            if (opt != null && (opt.OppositeRatio > 0 || opt.OppositeRecip > 0))
            {
                OfflineDefectInstanceConsolidator.OppositeMaxBoxAreaRatio = opt.OppositeRatio > 0 ? opt.OppositeRatio : 0;
                OfflineDefectInstanceConsolidator.OppositeMinReciprocalCoverage = opt.OppositeRecip > 0 ? opt.OppositeRecip : 0;
                return OfflineGrayDefectRefiner.Refine(data, hill, source, options);
            }
            return GrayDefectRefiner.Refine(data, hill, source, options);
        }

        /// <summary>
        /// 弱斑阈值扫描诊断：按插件同一链路（Normalizer.Build + HillDetect + GrayDefectRefiner.Refine）
        /// 对匹配 --only（支持逗号分隔）的图片扫描归一化阈值，输出各来源候选数量/面积、映射响应阈值与 GT 命中。
        /// </summary>
        private sealed class UnifyConfig
        {
            public string Label;
            public double TStd;
            public double Weak;
        }

        private sealed class UnifyImage
        {
            public string Group;
            public string Actual;
            public string File;
            public List<GtBox> Boxes;
        }

        private sealed class UnifyResult
        {
            public int RegionCount;
            public int GtHitCount;
            public int GtBoxCount;
            public bool Detected;
            public double MaxAbsHeight;
        }

        private static bool MatchesUnifyFilter(EvalOptions opt, string group, string name)
        {
            if (string.IsNullOrEmpty(opt.Only)) return true;
            return group.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool OverlapsRefinedGt(GrayRefinedDefectRegion r, GtBox gt)
        {
            return !(r.Col2 < gt.Col1 - MatchTolerancePx
                || r.Col1 > gt.Col2 + MatchTolerancePx
                || r.Row2 < gt.Row1 - MatchTolerancePx
                || r.Row1 > gt.Row2 + MatchTolerancePx);
        }

        /// <summary>
        /// 全测试集标准阈值统一候选评估：
        /// 每张图只构建一次 GraySurfaceData，按多组 (Tstd, 弱斑阈值) 复用检测结果，
        /// 统计 OK 误判、缺陷检出与 GT 命中；弱斑阈值=1 即关闭匹配滤波补充。
        /// </summary>
        private static int RunUnifySweep(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            List<UnifyImage> images = new List<UnifyImage>();
            string okDir = Path.Combine(opt.Root, "OK");
            if (!Directory.Exists(okDir)) okDir = Path.Combine(opt.Root, "正常图");
            if (Directory.Exists(okDir))
            {
                foreach (string file in SortedFiles(okDir))
                {
                    if (!IsImageFile(file)) continue;
                    string name = Path.GetFileName(file);
                    if (!MatchesUnifyFilter(opt, "OK", name)) continue;
                    images.Add(new UnifyImage { Group = "OK", Actual = "OK", File = file, Boxes = new List<GtBox>() });
                }
            }
            string[] defectFolders = { "其他缺陷", "特征较难提取的弱暗斑或弱亮斑", "弱暗斑或弱亮斑缺陷", "边缘缺陷" };
            foreach (string folder in defectFolders)
            {
                string dir = Path.Combine(opt.Root, folder);
                if (!Directory.Exists(dir)) continue;
                string origDir = null;
                string annDir = null;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string subName = Path.GetFileName(sub);
                    if (subName.IndexOf("人为", StringComparison.Ordinal) >= 0) annDir = sub;
                    else if (subName.IndexOf("原图", StringComparison.Ordinal) >= 0) origDir = sub;
                }
                if (origDir == null && annDir != null) origDir = dir;
                if (origDir == null) origDir = dir;
                bool hasAnnotation = annDir != null;
                foreach (string file in SortedFiles(origDir))
                {
                    if (!IsImageFile(file)) continue;
                    string name = Path.GetFileName(file);
                    if (!MatchesUnifyFilter(opt, folder, name)) continue;
                    List<GtBox> boxes = new List<GtBox>();
                    if (hasAnnotation)
                    {
                        string annPath = Path.Combine(annDir, name);
                        if (File.Exists(annPath)) boxes = ExtractRedBoxes(annPath);
                    }
                    images.Add(new UnifyImage { Group = folder, Actual = "缺陷", File = file, Boxes = boxes });
                }
            }
            if (opt.MaxImages > 0 && images.Count > opt.MaxImages)
                images.RemoveRange(opt.MaxImages, images.Count - opt.MaxImages);

            UnifyConfig[] configs =
            {
                new UnifyConfig { Label = "基线(Tstd=0.50,弱斑=0.15)", TStd = 0.50, Weak = 0.15 },
                new UnifyConfig { Label = "严格A S=0.55(山丘0.55,弱斑0.235)", TStd = 0.55, Weak = 0.235 },
                new UnifyConfig { Label = "严格A S=0.60(山丘0.60,弱斑0.32)", TStd = 0.60, Weak = 0.32 },
                new UnifyConfig { Label = "严格A S=0.70(山丘0.70,弱斑0.49)", TStd = 0.70, Weak = 0.49 },
                new UnifyConfig { Label = "严格A S=0.80(山丘0.80,弱斑0.66)", TStd = 0.80, Weak = 0.66 },
                new UnifyConfig { Label = "严格A S=0.90(山丘0.90,弱斑0.83)", TStd = 0.90, Weak = 0.83 },
                new UnifyConfig { Label = "严格A S=1.00(关闭)", TStd = 1.00, Weak = 1.0 },
                new UnifyConfig { Label = "严格B 山丘0.50+弱斑0.235", TStd = 0.50, Weak = 0.235 },
                new UnifyConfig { Label = "严格B 山丘0.50+弱斑0.32", TStd = 0.50, Weak = 0.32 },
                new UnifyConfig { Label = "严格B 山丘0.50+弱斑0.49", TStd = 0.50, Weak = 0.49 },
                new UnifyConfig { Label = "严格B 山丘0.50+弱斑0.66", TStd = 0.50, Weak = 0.66 },
                new UnifyConfig { Label = "严格B 山丘0.50+弱斑0.83", TStd = 0.50, Weak = 0.83 },
                new UnifyConfig { Label = "严格B 山丘0.50+弱斑1.0", TStd = 0.50, Weak = 1.0 },
                new UnifyConfig { Label = "山丘仅0.55", TStd = 0.55, Weak = 1.0 },
                new UnifyConfig { Label = "山丘仅0.60", TStd = 0.60, Weak = 1.0 },
                new UnifyConfig { Label = "山丘仅0.70", TStd = 0.70, Weak = 1.0 },
                new UnifyConfig { Label = "山丘仅0.80", TStd = 0.80, Weak = 1.0 },
                new UnifyConfig { Label = "山丘仅0.90", TStd = 0.90, Weak = 1.0 },
                new UnifyConfig { Label = "宽松A S=0.45(山丘0.45,弱斑0.135)", TStd = 0.45, Weak = 0.135 },
                new UnifyConfig { Label = "宽松A S=0.40(山丘0.40,弱斑0.12)", TStd = 0.40, Weak = 0.12 },
                new UnifyConfig { Label = "宽松A S=0.35(山丘0.35,弱斑0.105)", TStd = 0.35, Weak = 0.105 },
                new UnifyConfig { Label = "宽松A S=0.30(山丘0.30,弱斑0.09)", TStd = 0.30, Weak = 0.09 },
                new UnifyConfig { Label = "宽松B 山丘0.50+弱斑0.135", TStd = 0.50, Weak = 0.135 },
                new UnifyConfig { Label = "宽松B 山丘0.50+弱斑0.12", TStd = 0.50, Weak = 0.12 },
                new UnifyConfig { Label = "宽松B 山丘0.50+弱斑0.105", TStd = 0.50, Weak = 0.105 },
                new UnifyConfig { Label = "宽松B 山丘0.50+弱斑0.09", TStd = 0.50, Weak = 0.09 },
            };
            List<UnifyResult>[] results = new List<UnifyResult>[configs.Length];
            for (int c = 0; c < configs.Length; c++) results[c] = new List<UnifyResult>(images.Count);

            for (int i = 0; i < images.Count; i++)
            {
                UnifyImage img = images[i];
                int w, h;
                byte[] gray = LoadGray(img.File, out w, out h);
                int roiX0, roiX1;
                if (!DetectGrayStrip(gray, w, h, out roiX0, out roiX1))
                {
                    roiX0 = Math.Min(728, w - 1);
                    roiX1 = Math.Min(2815, w - 1);
                }
                if (roiX0 < 0) roiX0 = 0;
                if (roiX1 >= w) roiX1 = w - 1;
                if (roiX1 <= roiX0) { roiX0 = 0; roiX1 = w - 1; }
                int roiW = roiX1 - roiX0 + 1;
                byte[] crop = new byte[roiW * h];
                for (int y = 0; y < h; y++)
                    Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);
                GrayRoiSource source = new GrayRoiSource
                {
                    Row0 = 0,
                    Col0 = roiX0,
                    Width = roiW,
                    Height = h,
                    GrayBytes = crop
                };
                // 与插件检测热路径一致
                GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                    CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness, true, false);
                double maxAbs = MaxAbsDetectHeight(data);
                Dictionary<double, GrayHillDefectResult> hillCache = new Dictionary<double, GrayHillDefectResult>();
                for (int c = 0; c < configs.Length; c++)
                {
                    UnifyConfig cfg = configs[c];
                    GrayHillDefectResult hill;
                    if (!hillCache.TryGetValue(cfg.TStd, out hill))
                    {
                        GrayHillDefectOptions hillOpt = new GrayHillDefectOptions
                        {
                            StandardThreshold = cfg.TStd,
                            MinAreaPx2 = opt.MinAreaPx2
                        };
                        hill = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
                        hillCache[cfg.TStd] = hill;
                    }
                    GrayDefectRefineOptions ro = new GrayDefectRefineOptions
                    {
                        WeakSpotPeakThreshold = cfg.Weak,
                        RoiBrightnessGray = opt.Brightness
                    };
                    List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, hill, source, ro);
                    int regionCount = refined == null ? 0 : refined.Count;
                    bool[] hit = new bool[img.Boxes.Count];
                    int hitCount = 0;
                    if (refined != null && img.Boxes.Count > 0)
                    {
                        foreach (GrayRefinedDefectRegion r in refined)
                        {
                            if (r == null) continue;
                            for (int g = 0; g < img.Boxes.Count; g++)
                            {
                                if (hit[g]) continue;
                                if (OverlapsRefinedGt(r, img.Boxes[g]))
                                {
                                    hit[g] = true;
                                    hitCount++;
                                }
                            }
                        }
                    }
                    results[c].Add(new UnifyResult
                    {
                        RegionCount = regionCount,
                        GtHitCount = hitCount,
                        GtBoxCount = img.Boxes.Count,
                        Detected = regionCount > 0,
                        MaxAbsHeight = maxAbs
                    });
                }
                if (((i + 1) % 20) == 0 || i + 1 == images.Count)
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "进度 {0}/{1}", i + 1, images.Count));
            }

            // 统计
            int cfgCount = configs.Length;
            int[] okActual = new int[cfgCount], okFlagged = new int[cfgCount];
            int[] defectActual = new int[cfgCount], defectDetected = new int[cfgCount];
            int[] defectHitAny = new int[cfgCount], defectHitAll = new int[cfgCount];
            int[] gtBoxes = new int[cfgCount], gtHits = new int[cfgCount];
            Dictionary<string, int[]>[] groupStats = new Dictionary<string, int[]>[cfgCount];
            for (int c = 0; c < cfgCount; c++)
            {
                groupStats[c] = new Dictionary<string, int[]>();
                for (int i = 0; i < images.Count; i++)
                {
                    UnifyImage img = images[i];
                    UnifyResult r = results[c][i];
                    int[] stats;
                    if (!groupStats[c].TryGetValue(img.Group, out stats))
                    {
                        stats = new int[4]; // 总数, 检出, 命中任意GT, GT命中框
                        groupStats[c][img.Group] = stats;
                    }
                    stats[0]++;
                    if (r.Detected) stats[1]++;
                    if (img.Actual == "缺陷")
                    {
                        if (r.Detected && r.GtHitCount > 0) stats[2]++;
                        stats[3] += r.GtHitCount;
                        defectActual[c]++;
                        gtBoxes[c] += r.GtBoxCount;
                        gtHits[c] += r.GtHitCount;
                        if (r.Detected)
                        {
                            defectDetected[c]++;
                            if (r.GtHitCount > 0) defectHitAny[c]++;
                            if (r.GtBoxCount > 0 && r.GtHitCount == r.GtBoxCount) defectHitAll[c]++;
                        }
                    }
                    else
                    {
                        okActual[c]++;
                        if (r.Detected) okFlagged[c]++;
                    }
                }
            }

            StringBuilder md = new StringBuilder();
            md.AppendLine("# 标准阈值统一候选离线评估");
            md.AppendLine();
            md.AppendLine("- 样本数: " + images.Count + "（OK 图 + 缺陷图），ROI 由评测自动识别，检测链路与插件一致；");
            md.AppendLine("- 基线为当前默认参数（Tstd=0.50，弱斑峰值=0.15）；“仅山丘”配置关闭弱斑匹配滤波（弱斑峰值=1），竖向条带/边缘暗带补充保留；");
            md.AppendLine("- OK 误判 = OK 图检出候选（待检）；缺陷检出 = 有候选区域；GT 命中 = 区域框与标注框容差 " + MatchTolerancePx + "px 相交。");
            md.AppendLine();
            md.AppendLine("| 配置 | OK误判 | 缺陷检出 | GT命中框 | 命中任意GT | 命中全部GT | 其他缺陷 | 弱暗斑/弱亮斑 | 边缘缺陷 |");
            md.AppendLine("|---|---|---|---|---|---|---|---|---|");
            for (int c = 0; c < cfgCount; c++)
            {
                int[] gOther = GetGroupStat(groupStats[c], "其他缺陷");
                int[] gWeak = GetGroupStat(groupStats[c], "特征较难提取的弱暗斑或弱亮斑");
                int[] gEdge = GetGroupStat(groupStats[c], "边缘缺陷");
                md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1}/{2} | {3}/{4} | {5}/{6} | {7}/{8} | {9}/{10} | {11}/{12} | {13}/{14} | {15}/{16} |",
                    configs[c].Label, okFlagged[c], okActual[c], defectDetected[c], defectActual[c],
                    gtHits[c], gtBoxes[c], defectHitAny[c], defectActual[c], defectHitAll[c], defectActual[c],
                    gOther[1], gOther[0], gWeak[1], gWeak[0], gEdge[1], gEdge[0]));
            }
            md.AppendLine();

            if (configs.Length <= 12)
            {
            // 基线 vs 仅山丘 0.50：差异缺陷图
            md.AppendLine("## 基线检出但仅山丘 Tstd=0.50 漏判的缺陷图");
            md.AppendLine();
            int baseIdx = 0, hill50Idx = 1;
            bool anyDiff = false;
            for (int i = 0; i < images.Count; i++)
            {
                UnifyImage img = images[i];
                if (img.Actual != "缺陷") continue;
                UnifyResult b = results[baseIdx][i];
                UnifyResult h = results[hill50Idx][i];
                if (b.Detected && !h.Detected)
                {
                    md.AppendLine("- " + img.Group + " / " + Path.GetFileName(img.File)
                        + "（基线GT " + b.GtHitCount + "/" + b.GtBoxCount + "）");
                    anyDiff = true;
                }
            }
            if (!anyDiff) md.AppendLine("- 无");
            md.AppendLine();

            // 各配置相对基线的新增/丢失缺陷检出与 OK 误判变化
            md.AppendLine("## 各配置相对基线的变化");
            md.AppendLine();
            for (int c = 1; c < cfgCount; c++)
            {
                List<string> gained = new List<string>();
                List<string> lost = new List<string>();
                List<string> okAdded = new List<string>();
                List<string> okRemoved = new List<string>();
                for (int i = 0; i < images.Count; i++)
                {
                    UnifyImage img = images[i];
                    UnifyResult b = results[baseIdx][i];
                    UnifyResult x = results[c][i];
                    string nm = img.Group + "/" + Path.GetFileName(img.File);
                    if (img.Actual == "缺陷")
                    {
                        if (!b.Detected && x.Detected) gained.Add(nm);
                        else if (b.Detected && !x.Detected) lost.Add(nm);
                    }
                    else
                    {
                        if (!b.Detected && x.Detected) okAdded.Add(nm);
                        else if (b.Detected && !x.Detected) okRemoved.Add(nm);
                    }
                }
                md.AppendLine("### " + configs[c].Label);
                md.AppendLine();
                md.AppendLine("- 缺陷新增检出 " + gained.Count + GetNamesText(gained));
                md.AppendLine("- 缺陷丢失检出 " + lost.Count + GetNamesText(lost));
                md.AppendLine("- OK 新增待检 " + okAdded.Count + GetNamesText(okAdded));
                md.AppendLine("- OK 减少待检 " + okRemoved.Count + GetNamesText(okRemoved));
                md.AppendLine();
            }

            }
            // 弱暗斑组逐图明细
            md.AppendLine("## 弱暗斑/弱亮斑组逐图明细（区域数 / GT命中）");
            md.AppendLine();
            md.AppendLine("每格格式：候选数(命中GT框数)；√ 表示有候选且命中GT。");
            md.AppendLine();
            md.AppendLine("| 图片 | GT框 | " + string.Join(" | ", configs.Select(cfg => cfg.Label)) + " |");
            md.AppendLine("|---|---|" + string.Join("|", configs.Select(_ => "---")) + "|");
            for (int i = 0; i < images.Count; i++)
            {
                UnifyImage img = images[i];
                if (img.Actual != "缺陷" || img.Group.IndexOf("弱暗斑", StringComparison.Ordinal) < 0) continue;
                StringBuilder row = new StringBuilder();
                row.Append("| ").Append(Path.GetFileName(img.File)).Append(" | ").Append(img.Boxes.Count).Append(" |");
                for (int c = 0; c < cfgCount; c++)
                {
                    UnifyResult r = results[c][i];
                    row.Append(" ").Append(r.RegionCount).Append("(").Append(r.GtHitCount).Append(") |");
                }
                md.AppendLine(row.ToString());
            }
            md.AppendLine();

            if (!string.IsNullOrEmpty(opt.OutDir))
            {
                Directory.CreateDirectory(opt.OutDir);
                string reportPath = Path.Combine(opt.OutDir, "unify-sweep.md");
                File.WriteAllText(reportPath, md.ToString(), new UTF8Encoding(false));
                Console.WriteLine("报告: " + reportPath);
            }
            // 控制台只打印总表与前两节摘要，完整内容在报告文件
            Console.WriteLine(md.ToString());
            return 0;
        }

        private static int[] GetGroupStat(Dictionary<string, int[]> map, string group)
        {
            int[] stats;
            if (map != null && map.TryGetValue(group, out stats)) return stats;
            return new int[4];
        }

        private static string GetNamesText(List<string> names)
        {
            if (names == null || names.Count == 0) return "";
            return "：" + string.Join("；", names);
        }

        private sealed class UnifiedConfig
        {
            public string Label;
            public double TStd;
            public double Weak;
        }

        private sealed class UnifiedResult
        {
            public int RegionCount;
            public int GtHitCount;
            public int GtBrightHit;
            public int GtDarkHit;
            public int GtBoxCount;
            public int GtBrightCount;
            public int GtDarkCount;
            public bool Detected;
        }

        private static double UnifiedWeakFromS(double s)
        {
            // 统一参数 S∈[0.01,1]：≤0.15 与原弱斑线性映射一致；0.15~0.5 线性升到关闭(1.0)
            if (s <= 0.15) return s;
            if (s >= 0.5) return 1.0;
            return 0.15 + (s - 0.15) * (1.0 - 0.15) / (0.5 - 0.15);
        }

        private static double UnifiedQuantile(List<double> sorted, double q)
        {
            if (sorted == null || sorted.Count == 0) return 0;
            int idx = (int)Math.Round((sorted.Count - 1) * q);
            if (idx < 0) idx = 0;
            if (idx >= sorted.Count) idx = sorted.Count - 1;
            return sorted[idx];
        }

        private static string UnifiedQuantilesText(List<double> values)
        {
            if (values == null || values.Count == 0) return "-";
            List<double> sorted = new List<double>(values);
            sorted.Sort();
            return string.Format(CultureInfo.InvariantCulture,
                "n={0} min={1:F3} p25={2:F3} p50={3:F3} p75={4:F3} p90={5:F3} max={6:F3}",
                sorted.Count, sorted[0], UnifiedQuantile(sorted, 0.25), UnifiedQuantile(sorted, 0.5),
                UnifiedQuantile(sorted, 0.75), UnifiedQuantile(sorted, 0.9), sorted[sorted.Count - 1]);
        }

        /// <summary>
        /// 统一明显度参数离线原型评估：
        /// 低段 S&lt;0.5 山丘标准阈值固定 0.50、弱斑阈值随 S 降低放宽；S=0.5 仅保留山丘 0.50~1；
        /// 高段仅列山丘阈值上扫数据供统计“非常明显缺陷”的上调阈值。同时给出亮/暗极性与 GT 峰高分布。
        /// </summary>
        private static int RunUnifiedSweep(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            List<UnifyImage> images = new List<UnifyImage>();
            string okDir = Path.Combine(opt.Root, "OK");
            if (!Directory.Exists(okDir)) okDir = Path.Combine(opt.Root, "正常图");
            if (Directory.Exists(okDir))
            {
                foreach (string file in SortedFiles(okDir))
                {
                    if (!IsImageFile(file)) continue;
                    string name = Path.GetFileName(file);
                    if (!MatchesUnifyFilter(opt, "OK", name)) continue;
                    images.Add(new UnifyImage { Group = "OK", Actual = "OK", File = file, Boxes = new List<GtBox>() });
                }
            }
            string[] defectFolders = { "其他缺陷", "特征较难提取的弱暗斑或弱亮斑", "弱暗斑或弱亮斑缺陷", "边缘缺陷" };
            foreach (string folder in defectFolders)
            {
                string dir = Path.Combine(opt.Root, folder);
                if (!Directory.Exists(dir)) continue;
                string origDir = null;
                string annDir = null;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string subName = Path.GetFileName(sub);
                    if (subName.IndexOf("人为", StringComparison.Ordinal) >= 0) annDir = sub;
                    else if (subName.IndexOf("原图", StringComparison.Ordinal) >= 0) origDir = sub;
                }
                if (origDir == null && annDir != null) origDir = dir;
                if (origDir == null) origDir = dir;
                bool hasAnnotation = annDir != null;
                foreach (string file in SortedFiles(origDir))
                {
                    if (!IsImageFile(file)) continue;
                    string name = Path.GetFileName(file);
                    if (!MatchesUnifyFilter(opt, folder, name)) continue;
                    List<GtBox> boxes = new List<GtBox>();
                    if (hasAnnotation)
                    {
                        string annPath = Path.Combine(annDir, name);
                        if (File.Exists(annPath)) boxes = ExtractRedBoxes(annPath);
                    }
                    images.Add(new UnifyImage { Group = folder, Actual = "缺陷", File = file, Boxes = boxes });
                }
            }
            if (opt.MaxImages > 0 && images.Count > opt.MaxImages)
                images.RemoveRange(opt.MaxImages, images.Count - opt.MaxImages);

            List<UnifiedConfig> cfgList = new List<UnifiedConfig>();
            cfgList.Add(new UnifiedConfig { Label = "基线(Tstd=0.50,弱斑=0.15)", TStd = 0.50, Weak = 0.15 });
            double[] lowS = { 0.01, 0.05, 0.10, 0.15, 0.20, 0.25, 0.30, 0.35, 0.40, 0.45 };
            foreach (double s in lowS)
            {
                double weak = UnifiedWeakFromS(s);
                cfgList.Add(new UnifiedConfig
                {
                    Label = string.Format(CultureInfo.InvariantCulture, "统一S={0:F2}(山丘0.50,弱斑={1:F3},响应R={2:F3})", s, weak, weak * 5.0),
                    TStd = 0.50,
                    Weak = weak
                });
            }
            cfgList.Add(new UnifiedConfig { Label = "统一S=0.50(仅山丘0.50)", TStd = 0.50, Weak = 1.0 });
            double[] highT = { 0.55, 0.60, 0.65, 0.70, 0.75, 0.80, 0.85, 0.90, 0.95, 1.00 };
            foreach (double t in highT)
                cfgList.Add(new UnifiedConfig { Label = string.Format(CultureInfo.InvariantCulture, "仅山丘Tstd={0:F2}", t), TStd = t, Weak = 1.0 });
            // 设计映射高段：S=0.5→0.50，S=1.0→0.90（基于 GT 峰值分布标定的上调阈值）
            double thetaHigh = 0.90;
            double[] designHighS = { 0.55, 0.60, 0.65, 0.70, 0.75, 0.80, 0.85, 0.90, 0.95, 1.00 };
            foreach (double s in designHighS)
            {
                double t = 0.50 + (s - 0.50) / 0.50 * (thetaHigh - 0.50);
                cfgList.Add(new UnifiedConfig
                {
                    Label = string.Format(CultureInfo.InvariantCulture, "设计映射S={0:F2}(仅山丘Tstd={1:F3})", s, t),
                    TStd = t,
                    Weak = 1.0
                });
            }
            UnifiedConfig[] configs = cfgList.ToArray();

            List<UnifiedResult>[] results = new List<UnifiedResult>[configs.Length];
            for (int c = 0; c < configs.Length; c++) results[c] = new List<UnifiedResult>(images.Count);

            List<double> gtPeakBright = new List<double>();
            List<double> gtPeakDark = new List<double>();
            List<double> gtPeakAll = new List<double>();
            List<double> maxAbsOk = new List<double>();
            List<double> maxAbsDefect = new List<double>();
            Dictionary<string, List<double>> maxAbsByGroup = new Dictionary<string, List<double>>();
            int[] peakHistCounts = new int[10]; // 阈值 .5,.55,... 到 .95 的累计计数（整体）
            double[] peakHistThr = { 0.50, 0.55, 0.60, 0.65, 0.70, 0.75, 0.80, 0.85, 0.90, 0.95 };
            List<int> gtTotalByImage = new List<int>();
            List<int[]> cfgAttrs = new List<int[]>();

            for (int i = 0; i < images.Count; i++)
            {
                UnifyImage img = images[i];
                int w, h;
                byte[] gray = LoadGray(img.File, out w, out h);
                int roiX0, roiX1;
                if (!DetectGrayStrip(gray, w, h, out roiX0, out roiX1))
                {
                    roiX0 = Math.Min(728, w - 1);
                    roiX1 = Math.Min(2815, w - 1);
                }
                if (roiX0 < 0) roiX0 = 0;
                if (roiX1 >= w) roiX1 = w - 1;
                if (roiX1 <= roiX0) { roiX0 = 0; roiX1 = w - 1; }
                int roiW = roiX1 - roiX0 + 1;
                byte[] crop = new byte[roiW * h];
                for (int y = 0; y < h; y++)
                    Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);
                GrayRoiSource source = new GrayRoiSource
                {
                    Row0 = 0,
                    Col0 = roiX0,
                    Width = roiW,
                    Height = h,
                    GrayBytes = crop
                };
                GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                    CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness, true, false);
                double maxAbs = MaxAbsDetectHeight(data);
                if (img.Actual == "OK") maxAbsOk.Add(maxAbs);
                else maxAbsDefect.Add(maxAbs);
                List<double> groupList;
                if (!maxAbsByGroup.TryGetValue(img.Group, out groupList))
                {
                    groupList = new List<double>();
                    maxAbsByGroup[img.Group] = groupList;
                }
                groupList.Add(maxAbs);

                float[,] heights = data.DetectHeights ?? data.Heights;
                int gridW = Math.Max(1, data.GridWidth), gridH = Math.Max(1, data.GridHeight);
                int[] boxSign = new int[img.Boxes.Count];
                double[] boxPeak = new double[img.Boxes.Count];
                for (int g = 0; g < img.Boxes.Count; g++)
                {
                    GtBox gt = img.Boxes[g];
                    int localC1 = Math.Max(0, gt.Col1 - roiX0);
                    int localC2 = Math.Min(roiW - 1, gt.Col2 - roiX0);
                    int localR1 = Math.Max(0, Math.Min(h - 1, gt.Row1));
                    int localR2 = Math.Max(localR1, Math.Min(h - 1, gt.Row2));
                    if (localC2 < localC1) { boxSign[g] = 0; boxPeak[g] = 0; continue; }
                    int gc0 = Math.Max(0, Math.Min(gridW - 1, (int)((long)localC1 * gridW / roiW)));
                    int gc1 = Math.Min(gridW - 1, (int)((long)(localC2 + 1) * gridW / roiW) - 1);
                    if (gc1 < gc0) gc1 = gc0;
                    int gr0 = Math.Max(0, Math.Min(gridH - 1, (int)((long)localR1 * gridH / h)));
                    int gr1 = Math.Min(gridH - 1, (int)((long)(localR2 + 1) * gridH / h) - 1);
                    if (gr1 < gr0) gr1 = gr0;
                    double bestAbs = 0;
                    double bestSigned = 0;
                    for (int gr = gr0; gr <= gr1; gr++)
                    {
                        for (int gc = gc0; gc <= gc1; gc++)
                        {
                            double hv = heights == null ? 0 : heights[gr, gc];
                            if (double.IsNaN(hv) || double.IsInfinity(hv)) continue;
                            double av = Math.Abs(hv);
                            if (av > bestAbs) { bestAbs = av; bestSigned = hv; }
                        }
                    }
                    boxSign[g] = bestSigned > 1e-9 ? 1 : (bestSigned < -1e-9 ? -1 : 0);
                    boxPeak[g] = bestAbs;
                    if (img.Actual == "缺陷")
                    {
                        gtPeakAll.Add(bestAbs);
                        if (boxSign[g] > 0) gtPeakBright.Add(bestAbs);
                        else if (boxSign[g] < 0) gtPeakDark.Add(bestAbs);
                        for (int p = 0; p < peakHistThr.Length; p++)
                            if (bestAbs >= peakHistThr[p]) peakHistCounts[p]++;
                    }
                }

                Dictionary<double, GrayHillDefectResult> hillCache = new Dictionary<double, GrayHillDefectResult>();
                for (int c = 0; c < configs.Length; c++)
                {
                    UnifiedConfig cfg = configs[c];
                    GrayHillDefectResult hill;
                    if (!hillCache.TryGetValue(cfg.TStd, out hill))
                    {
                        GrayHillDefectOptions hillOpt = new GrayHillDefectOptions
                        {
                            StandardThreshold = cfg.TStd,
                            MinAreaPx2 = opt.MinAreaPx2
                        };
                        hill = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
                        hillCache[cfg.TStd] = hill;
                    }
                    GrayDefectRefineOptions ro = new GrayDefectRefineOptions
                    {
                        WeakSpotPeakThreshold = cfg.Weak,
                        RoiBrightnessGray = opt.Brightness
                    };
                    List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, hill, source, ro);
                    int regionCount = refined == null ? 0 : refined.Count;
                    bool[] hit = new bool[img.Boxes.Count];
                    int hitCount = 0, brightHit = 0, darkHit = 0;
                    int brightTotal = 0, darkTotal = 0;
                    for (int g = 0; g < img.Boxes.Count; g++)
                    {
                        if (boxSign[g] > 0) brightTotal++;
                        else if (boxSign[g] < 0) darkTotal++;
                    }
                    if (refined != null && img.Boxes.Count > 0)
                    {
                        foreach (GrayRefinedDefectRegion r in refined)
                        {
                            if (r == null) continue;
                            for (int g = 0; g < img.Boxes.Count; g++)
                            {
                                if (hit[g]) continue;
                                if (OverlapsRefinedGt(r, img.Boxes[g]))
                                {
                                    hit[g] = true;
                                    hitCount++;
                                    if (boxSign[g] > 0) brightHit++;
                                    else if (boxSign[g] < 0) darkHit++;
                                }
                            }
                        }
                    }
                    results[c].Add(new UnifiedResult
                    {
                        RegionCount = regionCount,
                        GtHitCount = hitCount,
                        GtBrightHit = brightHit,
                        GtDarkHit = darkHit,
                        GtBoxCount = img.Boxes.Count,
                        GtBrightCount = brightTotal,
                        GtDarkCount = darkTotal,
                        Detected = regionCount > 0
                    });
                }
                if (((i + 1) % 20) == 0 || i + 1 == images.Count)
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "进度 {0}/{1}", i + 1, images.Count));
            }

            int cfgCount = configs.Length;
            StringBuilder md = new StringBuilder();
            md.AppendLine("# 统一明显度参数离线原型评估");
            md.AppendLine();
            md.AppendLine("- 样本数: " + images.Count + "；ROI 自动识别，链路与插件一致（插件未改）。");
            md.AppendLine("- 低段设计: S<0.50 时山丘标准阈值固定 0.50，弱斑阈值随 S 线性变化（S<=0.15 与原弱斑线性映射一致 R=5S；0.15~0.50 映射到 R=5 关闭）；S=0.50 关闭弱斑仅留山丘 0.50~1；");
            md.AppendLine("- 高段设计: 仅山丘（关闭弱斑）上扫 Tstd=0.55~1.00，用于统计“非常明显缺陷”的上调阈值；");
            md.AppendLine("- 极性按 GT 框内高度场绝对值最高格的符号判定（正=亮缺陷，负=暗缺陷）。");
            md.AppendLine();

            md.AppendLine("## 高度场统计");
            md.AppendLine();
            md.AppendLine("- 缺陷图 GT 框峰值 |h| 分布（全部）: " + UnifiedQuantilesText(gtPeakAll));
            md.AppendLine("- 亮缺陷 GT 框峰值 |h| 分布: " + UnifiedQuantilesText(gtPeakBright));
            md.AppendLine("- 暗缺陷 GT 框峰值 |h| 分布: " + UnifiedQuantilesText(gtPeakDark));
            md.AppendLine("- OK 图 maxAbsHeight 分布: " + UnifiedQuantilesText(maxAbsOk));
            md.AppendLine("- 缺陷图 maxAbsHeight 分布: " + UnifiedQuantilesText(maxAbsDefect));
            foreach (KeyValuePair<string, List<double>> kv in maxAbsByGroup)
                md.AppendLine("- 分组[" + kv.Key + "] maxAbsHeight: " + UnifiedQuantilesText(kv.Value));
            md.AppendLine();
            md.AppendLine("GT 框峰值超过阈值的数量（整体 / 亮 / 暗）：");
            md.AppendLine();
            md.AppendLine("| 阈值 | 全部GT框命中 | 亮GT框 | 暗GT框 |");
            md.AppendLine("|---|---|---|---|");
            int gtBoxCount = gtPeakAll.Count;
            for (int p = 0; p < peakHistThr.Length; p++)
            {
                int brightAbove = 0, darkAbove = 0;
                foreach (double v in gtPeakBright) if (v >= peakHistThr[p]) brightAbove++;
                foreach (double v in gtPeakDark) if (v >= peakHistThr[p]) darkAbove++;
                md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| >= {0:F2} | {1}/{2} | {3}/{4} | {5}/{6} |",
                    peakHistThr[p], peakHistCounts[p], gtBoxCount, brightAbove, gtPeakBright.Count, darkAbove, gtPeakDark.Count));
            }
            md.AppendLine();

            // 缺陷图 GT 极性分类
            int defBrightImgTotal = 0, defDarkImgTotal = 0, defMixedImgTotal = 0;
            int[] cfgOkActual = new int[cfgCount], cfgOkFlagged = new int[cfgCount];
            int[] cfgDefTotal = new int[cfgCount], cfgDefDetected = new int[cfgCount];
            int[] cfgGtTotal = new int[cfgCount], cfgGtHit = new int[cfgCount];
            int[] cfgGtBrightTotal = new int[cfgCount], cfgGtBrightHit = new int[cfgCount];
            int[] cfgGtDarkTotal = new int[cfgCount], cfgGtDarkHit = new int[cfgCount];
            int[] cfgDefBrightTotal = new int[cfgCount], cfgDefBrightDetected = new int[cfgCount];
            int[] cfgDefDarkTotal = new int[cfgCount], cfgDefDarkDetected = new int[cfgCount];
            int[] cfgHitAny = new int[cfgCount], cfgHitAll = new int[cfgCount];
            for (int i = 0; i < images.Count; i++)
            {
                UnifyImage img = images[i];
                int pos = 0, neg = 0, zero = 0;
                if (img.Actual == "缺陷")
                {
                    // 用首项结果对应的 GT 极性汇总（各配置 GT 极性相同，此处从原始高度判定需重算；简化：用配置0的结果统计 GT 框极性计数）
                    UnifiedResult r0 = results[0][i];
                    if (r0.GtBrightCount > 0 && r0.GtDarkCount == 0) defBrightImgTotal++;
                    else if (r0.GtDarkCount > 0 && r0.GtBrightCount == 0) defDarkImgTotal++;
                    else defMixedImgTotal++;
                }
                for (int c = 0; c < cfgCount; c++)
                {
                    UnifiedResult r = results[c][i];
                    if (img.Actual == "OK")
                    {
                        cfgOkActual[c]++;
                        if (r.Detected) cfgOkFlagged[c]++;
                    }
                    else
                    {
                        cfgDefTotal[c]++;
                        cfgGtTotal[c] += r.GtBoxCount;
                        cfgGtHit[c] += r.GtHitCount;
                        cfgGtBrightTotal[c] += r.GtBrightCount;
                        cfgGtBrightHit[c] += r.GtBrightHit;
                        cfgGtDarkTotal[c] += r.GtDarkCount;
                        cfgGtDarkHit[c] += r.GtDarkHit;
                        if (r.GtBrightCount > 0 && r.GtDarkCount == 0)
                        {
                            cfgDefBrightTotal[c]++;
                            if (r.Detected) cfgDefBrightDetected[c]++;
                        }
                        else if (r.GtDarkCount > 0 && r.GtBrightCount == 0)
                        {
                            cfgDefDarkTotal[c]++;
                            if (r.Detected) cfgDefDarkDetected[c]++;
                        }
                        if (r.Detected)
                        {
                            cfgDefDetected[c]++;
                            if (r.GtHitCount > 0) cfgHitAny[c]++;
                            if (r.GtBoxCount > 0 && r.GtHitCount == r.GtBoxCount) cfgHitAll[c]++;
                        }
                    }
                }
            }

            md.AppendLine("## 统一参数配置结果");
            md.AppendLine();
            md.AppendLine("缺陷图极性分类（按 GT 框高度符号）：纯亮 " + defBrightImgTotal + "，纯暗 " + defDarkImgTotal + "，混合/无GT " + defMixedImgTotal + "。");
            md.AppendLine();
            md.AppendLine("| 配置 | OK误判 | 缺陷检出 | GT命中 | 亮GT命中 | 暗GT命中 | 任意GT | 全部GT | 纯亮缺陷图 | 纯暗缺陷图 |");
            md.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
            for (int c = 0; c < cfgCount; c++)
            {
                md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1}/{2} | {3}/{4} | {5}/{6} | {7}/{8} | {9}/{10} | {11}/{12} | {13}/{14} | {15}/{16} | {17}/{18} |",
                    configs[c].Label, cfgOkFlagged[c], cfgOkActual[c], cfgDefDetected[c], cfgDefTotal[c],
                    cfgGtHit[c], cfgGtTotal[c], cfgGtBrightHit[c], cfgGtBrightTotal[c], cfgGtDarkHit[c], cfgGtDarkTotal[c],
                    cfgHitAny[c], cfgDefTotal[c], cfgHitAll[c], cfgDefTotal[c],
                    cfgDefBrightDetected[c], Math.Max(1, cfgDefBrightTotal[c]) == 0 ? 0 : cfgDefBrightTotal[c],
                    cfgDefDarkDetected[c], Math.Max(1, cfgDefDarkTotal[c]) == 0 ? 0 : cfgDefDarkTotal[c]));
            }
            md.AppendLine();
            md.AppendLine("注：纯亮缺陷图 " + defBrightImgTotal + " 张，纯暗缺陷图 " + defDarkImgTotal + " 张；混合组不参与亮/暗分列。");
            md.AppendLine();

            if (!string.IsNullOrEmpty(opt.OutDir))
            {
                Directory.CreateDirectory(opt.OutDir);
                string reportPath = Path.Combine(opt.OutDir, "unified-sweep.md");
                File.WriteAllText(reportPath, md.ToString(), new UTF8Encoding(false));
                Console.WriteLine("报告: " + reportPath);
            }
            Console.WriteLine(md.ToString());
            return 0;
        }

        private sealed class ScoreConfigStats
        {
            public int OkTotal;
            public int OkFlagged;
            public int DefTotal;
            public int DefDetected;
            public int GtTotal;
            public int GtHit;
            public int BrightTotal;
            public int BrightHit;
            public int DarkTotal;
            public int DarkHit;
            public int HitAny;
            public int HitAll;
            public long RegionsBefore;
            public long RegionsAfter;
            public long InvariantErrors;
            public double MinScore = double.PositiveInfinity;
            public double MaxScore = double.NegativeInfinity;
            public int[] SourceCount = new int[4];
            public double[] SourceMin = { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };
            public double[] SourceMax = { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
        }

        /// <summary>
        /// 候选分数离线验证：按统一检测分数 S 映射山丘/弱斑阈值，计算候选分数，
        /// 模拟插件按 Score >= S 过滤，统计分数区间、过滤数量、OK/缺陷/GT 与亮暗极性表现。
        /// </summary>
        private static int RunScoreSweep(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            List<UnifyImage> images = new List<UnifyImage>();
            string okDir = Path.Combine(opt.Root, "OK");
            if (!Directory.Exists(okDir)) okDir = Path.Combine(opt.Root, "正常图");
            if (Directory.Exists(okDir))
            {
                foreach (string file in SortedFiles(okDir))
                {
                    if (!IsImageFile(file)) continue;
                    string name = Path.GetFileName(file);
                    if (!MatchesUnifyFilter(opt, "OK", name)) continue;
                    images.Add(new UnifyImage { Group = "OK", Actual = "OK", File = file, Boxes = new List<GtBox>() });
                }
            }
            string[] defectFolders = { "其他缺陷", "特征较难提取的弱暗斑或弱亮斑", "弱暗斑或弱亮斑缺陷", "边缘缺陷" };
            foreach (string folder in defectFolders)
            {
                string dir = Path.Combine(opt.Root, folder);
                if (!Directory.Exists(dir)) continue;
                string origDir = null;
                string annDir = null;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string subName = Path.GetFileName(sub);
                    if (subName.IndexOf("人为", StringComparison.Ordinal) >= 0) annDir = sub;
                    else if (subName.IndexOf("原图", StringComparison.Ordinal) >= 0) origDir = sub;
                }
                if (origDir == null && annDir != null) origDir = dir;
                if (origDir == null) origDir = dir;
                bool hasAnnotation = annDir != null;
                foreach (string file in SortedFiles(origDir))
                {
                    if (!IsImageFile(file)) continue;
                    string name = Path.GetFileName(file);
                    if (!MatchesUnifyFilter(opt, folder, name)) continue;
                    List<GtBox> boxes = new List<GtBox>();
                    if (hasAnnotation)
                    {
                        string annPath = Path.Combine(annDir, name);
                        if (File.Exists(annPath)) boxes = ExtractRedBoxes(annPath);
                    }
                    images.Add(new UnifyImage { Group = folder, Actual = "缺陷", File = file, Boxes = boxes });
                }
            }
            if (opt.MaxImages > 0 && images.Count > opt.MaxImages)
                images.RemoveRange(opt.MaxImages, images.Count - opt.MaxImages);

            double[] sList = { 0.01, 0.05, 0.10, 0.15, 0.20, 0.25, 0.30, 0.35, 0.40, 0.45, 0.50, 0.60, 0.70, 0.80, 0.90, 1.00 };
            ScoreConfigStats[] stats = new ScoreConfigStats[sList.Length];
            for (int i = 0; i < stats.Length; i++) stats[i] = new ScoreConfigStats();

            for (int i = 0; i < images.Count; i++)
            {
                UnifyImage img = images[i];
                int w, h;
                byte[] gray = LoadGray(img.File, out w, out h);
                int roiX0, roiX1;
                if (!DetectGrayStrip(gray, w, h, out roiX0, out roiX1))
                {
                    roiX0 = Math.Min(728, w - 1);
                    roiX1 = Math.Min(2815, w - 1);
                }
                if (roiX0 < 0) roiX0 = 0;
                if (roiX1 >= w) roiX1 = w - 1;
                if (roiX1 <= roiX0) { roiX0 = 0; roiX1 = w - 1; }
                int roiW = roiX1 - roiX0 + 1;
                byte[] crop = new byte[roiW * h];
                for (int y = 0; y < h; y++)
                    Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);
                GrayRoiSource source = new GrayRoiSource
                {
                    Row0 = 0,
                    Col0 = roiX0,
                    Width = roiW,
                    Height = h,
                    GrayBytes = crop
                };
                GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                    CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness, true, false);
                float[,] heights = data.DetectHeights ?? data.Heights;
                int gridW = Math.Max(1, data.GridWidth), gridH = Math.Max(1, data.GridHeight);
                int[] boxSign = new int[img.Boxes.Count];
                for (int g = 0; g < img.Boxes.Count; g++)
                {
                    GtBox gt = img.Boxes[g];
                    int localC1 = Math.Max(0, gt.Col1 - roiX0);
                    int localC2 = Math.Min(roiW - 1, gt.Col2 - roiX0);
                    int localR1 = Math.Max(0, Math.Min(h - 1, gt.Row1));
                    int localR2 = Math.Max(localR1, Math.Min(h - 1, gt.Row2));
                    if (localC2 < localC1) { boxSign[g] = 0; continue; }
                    int gc0 = Math.Max(0, Math.Min(gridW - 1, (int)((long)localC1 * gridW / roiW)));
                    int gc1 = Math.Min(gridW - 1, (int)((long)(localC2 + 1) * gridW / roiW) - 1);
                    if (gc1 < gc0) gc1 = gc0;
                    int gr0 = Math.Max(0, Math.Min(gridH - 1, (int)((long)localR1 * gridH / h)));
                    int gr1 = Math.Min(gridH - 1, (int)((long)(localR2 + 1) * gridH / h) - 1);
                    if (gr1 < gr0) gr1 = gr0;
                    double bestAbs = 0, bestSigned = 0;
                    for (int gr = gr0; gr <= gr1; gr++)
                    {
                        for (int gc = gc0; gc <= gc1; gc++)
                        {
                            double hv = heights == null ? 0 : heights[gr, gc];
                            if (double.IsNaN(hv) || double.IsInfinity(hv)) continue;
                            double av = Math.Abs(hv);
                            if (av > bestAbs) { bestAbs = av; bestSigned = hv; }
                        }
                    }
                    boxSign[g] = bestSigned > 1e-9 ? 1 : (bestSigned < -1e-9 ? -1 : 0);
                }
                Dictionary<double, GrayHillDefectResult> hillCache = new Dictionary<double, GrayHillDefectResult>();
                for (int ci = 0; ci < sList.Length; ci++)
                {
                    double s = sList[ci];
                    ScoreConfigStats st = stats[ci];
                    double hillThreshold = GrayHillDetectionParams.ObviousnessReferenceThreshold;
                    double weakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold;
                    GrayHillDefectResult hill;
                    if (!hillCache.TryGetValue(hillThreshold, out hill))
                    {
                        hill = GrayHillDefectAnalyzer.Detect(data,
                            new GrayHillDefectOptions { StandardThreshold = hillThreshold, MinAreaPx2 = opt.MinAreaPx2 },
                            CancellationToken.None);
                        hillCache[hillThreshold] = hill;
                    }
                    GrayDefectRefineOptions ro = new GrayDefectRefineOptions
                    {
                        WeakSpotPeakThreshold = weakThreshold,
                        RoiBrightnessGray = opt.Brightness
                    };
                    List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, hill, source, ro);
                    int before = refined == null ? 0 : refined.Count;
                    st.RegionsBefore += before;
                    st.OkTotal += img.Actual == "OK" ? 1 : 0;
                    st.DefTotal += img.Actual == "缺陷" ? 1 : 0;
                    st.GtTotal += img.Actual == "缺陷" ? img.Boxes.Count : 0;
                    for (int g = 0; g < img.Boxes.Count; g++)
                    {
                        if (boxSign[g] > 0) st.BrightTotal++;
                        else if (boxSign[g] < 0) st.DarkTotal++;
                    }
                    int retainedCount = 0;
                    bool[] hit = new bool[img.Boxes.Count];
                    int hitCount = 0, brightHit = 0, darkHit = 0;
                    if (refined != null)
                    {
                        foreach (GrayRefinedDefectRegion r in refined)
                        {
                            if (r == null) continue;
                            int srcIdx = (int)r.Source;
                            if (srcIdx < 0 || srcIdx > 3) srcIdx = 0;
                            st.SourceCount[srcIdx]++;
                            if (r.Score < st.SourceMin[srcIdx]) st.SourceMin[srcIdx] = r.Score;
                            if (r.Score > st.SourceMax[srcIdx]) st.SourceMax[srcIdx] = r.Score;
                            double scoreCutoff = GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(s);
                            if (r.Score + 1e-9 < scoreCutoff) continue;
                            retainedCount++;
                            if (r.Score < st.MinScore) st.MinScore = r.Score;
                            if (r.Score > st.MaxScore) st.MaxScore = r.Score;
                            if (r.Score < 0 || r.Score > 1.0 + 1e-9) st.InvariantErrors++;
                            if (r.Score + 1e-9 < scoreCutoff) st.InvariantErrors++;
                            for (int g = 0; g < img.Boxes.Count; g++)
                            {
                                if (hit[g]) continue;
                                if (OverlapsRefinedGt(r, img.Boxes[g]))
                                {
                                    hit[g] = true;
                                    hitCount++;
                                    if (boxSign[g] > 0) brightHit++;
                                    else if (boxSign[g] < 0) darkHit++;
                                }
                            }
                        }
                    }
                    st.RegionsAfter += retainedCount;
                    if (retainedCount > 0 && img.Actual == "OK") st.OkFlagged++;
                    if (img.Actual == "缺陷")
                    {
                        st.GtHit += hitCount;
                        st.BrightHit += brightHit;
                        st.DarkHit += darkHit;
                        if (retainedCount > 0)
                        {
                            st.DefDetected++;
                            if (hitCount > 0) st.HitAny++;
                            if (img.Boxes.Count > 0 && hitCount == img.Boxes.Count) st.HitAll++;
                        }
                    }
                }
                if (((i + 1) % 20) == 0 || i + 1 == images.Count)
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "进度 {0}/{1}", i + 1, images.Count));
            }

            StringBuilder md = new StringBuilder();
            md.AppendLine("# 候选分数离线验证");
            md.AppendLine();
            md.AppendLine("- 样本数: " + images.Count + "；链路与插件一致（Refine 计算 Score 后按 Score>=S 过滤）。");
            md.AppendLine("- 验证目标：任意档位保留候选分数均在 [截止值,1]（S=1 时截止值为 0.99）；S=0.15 与基线一致；亮/暗极性均正常。");
            md.AppendLine();
            md.AppendLine("| S | OK误判 | 缺陷检出 | GT命中 | 亮GT命中 | 暗GT命中 | 任意GT | 全部GT | 过滤前候选 | 分数过滤数 | 保留分数min~max | 越界数 |");
            md.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|");
            for (int ci = 0; ci < sList.Length; ci++)
            {
                ScoreConfigStats st = stats[ci];
                string range = st.RegionsAfter > 0
                    ? string.Format(CultureInfo.InvariantCulture, "{0:F3}~{1:F3}", st.MinScore, st.MaxScore)
                    : "-";
                md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0:F2} | {1}/{2} | {3}/{4} | {5}/{6} | {7}/{8} | {9}/{10} | {11}/{12} | {13}/{14} | {15} | {16} | {17} | {18} |",
                    sList[ci], st.OkFlagged, st.OkTotal, st.DefDetected, st.DefTotal,
                    st.GtHit, st.GtTotal, st.BrightHit, st.BrightTotal, st.DarkHit, st.DarkTotal,
                    st.HitAny, st.DefTotal, st.HitAll, st.DefTotal,
                    st.RegionsBefore, st.RegionsBefore - st.RegionsAfter, range, st.InvariantErrors));
            }
            md.AppendLine();
            md.AppendLine("## 各来源分数范围（全测试集，过滤前）");
            md.AppendLine();
            md.AppendLine("| S | 山丘 min~max/数 | 弱斑 min~max/数 | 竖向条带 min~max/数 | 边缘暗带 min~max/数 |");
            md.AppendLine("|---|---|---|---|---|");
            string[] srcNames = { "山丘", "弱斑", "竖向条带", "边缘暗带" };
            foreach (double s in new[] { 0.15, 0.50, 1.00 })
            {
                int ci = Array.IndexOf(sList, s);
                ScoreConfigStats st = stats[ci];
                StringBuilder row = new StringBuilder();
                row.Append("| ").Append(s.ToString("F2", CultureInfo.InvariantCulture)).Append(" |");
                for (int k = 0; k < 4; k++)
                {
                    if (st.SourceCount[k] > 0)
                        row.Append(string.Format(CultureInfo.InvariantCulture, " {0:F3}~{1:F3}/{2} |",
                            st.SourceMin[k], st.SourceMax[k], st.SourceCount[k]));
                    else row.Append(" -/0 |");
                }
                md.AppendLine(row.ToString());
            }
            md.AppendLine();
            if (!string.IsNullOrEmpty(opt.OutDir))
            {
                Directory.CreateDirectory(opt.OutDir);
                string reportPath = Path.Combine(opt.OutDir, "score-sweep.md");
                File.WriteAllText(reportPath, md.ToString(), new UTF8Encoding(false));
                Console.WriteLine("报告: " + reportPath);
            }
            Console.WriteLine(md.ToString());
            return 0;
        }

        private sealed class HillRawMetrics
        {
            public double RawMean;
            public double RawMax;
            public int MainHillCount;
            public bool IsMulti;
            public double OldScore;
            public bool IsLight;
        }

        private sealed class HillScoreScaleStats
        {
            public string Label;
            public double Scale;
            public int BelowS;
            public List<double> Scores = new List<double>();
        }

        private sealed class HillRawConfigStats
        {
            public double S;
            public int HillCount;
            public int MultiCount;
            public int OldScoreOneCount;
            public int BelowS;
            public List<double> RawValues = new List<double>();
            public List<double> BrightRaw = new List<double>();
            public List<double> DarkRaw = new List<double>();
            public List<HillScoreScaleStats> Scales = new List<HillScoreScaleStats>();
        }

        private static double HillRawToAsymptoticScore(double raw, double scale)
        {
            const double maxScore = 0.999;
            double r0 = GrayAnomalyEnhancer.ZRef * 0.5; // h=0.5 对应原始 z=8.55
            if (double.IsNaN(raw) || double.IsInfinity(raw) || raw <= r0) return 0.5;
            double q = 0.5 + (maxScore - 0.5) * (1.0 - Math.Exp(-(raw - r0) / scale));
            return q > maxScore ? maxScore : q;
        }

        private static string HillQuantiles(List<double> values)
        {
            if (values == null || values.Count == 0) return "-";
            List<double> sorted = new List<double>(values);
            sorted.Sort();
            return string.Format(CultureInfo.InvariantCulture,
                "min={0:F3} p25={1:F3} p50={2:F3} p75={3:F3} p90={4:F3} p95={5:F3} p99={6:F3} max={7:F3}",
                sorted[0], UnifiedQuantile(sorted, 0.25), UnifiedQuantile(sorted, 0.50), UnifiedQuantile(sorted, 0.75),
                UnifiedQuantile(sorted, 0.90), UnifiedQuantile(sorted, 0.95), UnifiedQuantile(sorted, 0.99),
                sorted[sorted.Count - 1]);
        }

        private static int CountAtLeast(List<double> values, double threshold)
        {
            int n = 0;
            foreach (double v in values) if (v >= threshold - 1e-12) n++;
            return n;
        }

        private static int CountEquals(List<double> values, double target)
        {
            int n = 0;
            foreach (double v in values) if (Math.Abs(v - target) <= 1e-9) n++;
            return n;
        }

        /// <summary>
        /// 山丘原始 r 网格主丘评分原型：在候选区 DetectHeights 上提取主丘（prominence 过滤），
        /// 取主丘峰位置的未饱和原始信噪比 r（DetectRawSnr），top-3 均值后按渐近曲线映射。
        /// </summary>
        private static HillRawMetrics ComputeHillRawMetrics(GraySurfaceData data, GrayHillDefectResult hill,
            float[,] heights, float[,] rawSnr, GrayRefinedDefectRegion region, double hillThreshold)
        {
            HillRawMetrics metrics = new HillRawMetrics
            {
                OldScore = region.Score,
                IsLight = region.IsLight,
                MainHillCount = 0,
                RawMean = 0,
                RawMax = 0,
                IsMulti = false
            };
            double fallbackRaw = HeightToRawEquivalent(region.PeakHeight);
            if (data == null || hill == null || hill.Labels == null || heights == null
                || rawSnr == null || region.HillLabel <= 0)
            {
                metrics.RawMean = fallbackRaw;
                metrics.RawMax = fallbackRaw;
                metrics.MainHillCount = 1;
                return metrics;
            }
            int gw = Math.Min(data.GridWidth, hill.Labels.GetLength(1));
            int gh = Math.Min(data.GridHeight, hill.Labels.GetLength(0));
            if (gw <= 0 || gh <= 0 || heights.GetLength(0) < gh || heights.GetLength(1) < gw
                || rawSnr.GetLength(0) < gh || rawSnr.GetLength(1) < gw)
            {
                metrics.RawMean = fallbackRaw;
                metrics.RawMax = fallbackRaw;
                metrics.MainHillCount = 1;
                return metrics;
            }
            int label = region.HillLabel;
            int sign = region.IsLight ? 1 : -1;
            int gridCount = gw * gh;
            int[] localOf = new int[gridCount];
            for (int i = 0; i < gridCount; i++) localOf[i] = -1;
            List<int> flatCells = new List<int>(64);
            List<double> cellVals = new List<double>(64);
            List<double> cellRaws = new List<double>(64);
            for (int gr = 0; gr < gh; gr++)
            {
                int row = gr * gw;
                for (int gc = 0; gc < gw; gc++)
                {
                    if (hill.Labels[gr, gc] != label) continue;
                    float hv = heights[gr, gc];
                    if (float.IsNaN(hv) || float.IsInfinity(hv)) continue;
                    double v = sign * (double)hv;
                    if (v <= 0) continue;
                    double raw = Math.Abs((double)rawSnr[gr, gc]);
                    if (double.IsNaN(raw) || double.IsInfinity(raw) || raw <= 0) raw = HeightToRawEquivalent(v);
                    int flat = row + gc;
                    localOf[flat] = flatCells.Count;
                    flatCells.Add(flat);
                    cellVals.Add(v);
                    cellRaws.Add(raw);
                }
            }
            int m = flatCells.Count;
            if (m <= 0)
            {
                metrics.RawMean = fallbackRaw;
                metrics.RawMax = fallbackRaw;
                metrics.MainHillCount = 1;
                return metrics;
            }
            double[] val = cellVals.ToArray();
            double[] rawVal = cellRaws.ToArray();
            int[] order = new int[m];
            for (int i = 0; i < m; i++) order[i] = i;
            Array.Sort(order, (a, b) => val[b].CompareTo(val[a]));
            int[] parent = new int[m];
            double[] compPeak = new double[m];
            double[] compRaw = new double[m];
            for (int i = 0; i < m; i++) parent[i] = -1;
            List<double> peakHeights = new List<double>();
            List<double> peakProminences = new List<double>();
            List<double> peakRaws = new List<double>();
            int[] dr = { -1, -1, -1, 0, 0, 1, 1, 1 };
            int[] dc = { -1, 0, 1, -1, 1, -1, 0, 1 };
            for (int oi = 0; oi < m; oi++)
            {
                int idx = order[oi];
                parent[idx] = idx;
                compPeak[idx] = val[idx];
                compRaw[idx] = rawVal[idx];
                int flat = flatCells[idx];
                int gr = flat / gw;
                int gc = flat - gr * gw;
                double level = val[idx];
                for (int k = 0; k < 8; k++)
                {
                    int nr = gr + dr[k], nc = gc + dc[k];
                    if (nr < 0 || nr >= gh || nc < 0 || nc >= gw) continue;
                    int nlocal = localOf[nr * gw + nc];
                    if (nlocal < 0 || parent[nlocal] < 0) continue;
                    int ra = FindHillRoot(parent, idx);
                    int rb = FindHillRoot(parent, nlocal);
                    if (ra == rb) continue;
                    bool swap = compPeak[rb] > compPeak[ra]
                        || (Math.Abs(compPeak[rb] - compPeak[ra]) <= 1e-12 && compRaw[rb] > compRaw[ra]);
                    if (swap)
                    {
                        int t = ra;
                        ra = rb;
                        rb = t;
                    }
                    peakHeights.Add(compPeak[rb]);
                    peakProminences.Add(Math.Max(0.0, compPeak[rb] - level));
                    peakRaws.Add(compRaw[rb]);
                    parent[rb] = ra;
                }
            }
            for (int i = 0; i < m; i++)
            {
                if (parent[i] != i) continue;
                peakHeights.Add(compPeak[i]);
                peakProminences.Add(compPeak[i]);
                peakRaws.Add(compRaw[i]);
            }
            List<KeyValuePair<double, double>> main = new List<KeyValuePair<double, double>>();
            double minHeight = Math.Max(0.0, hillThreshold) - 1e-9;
            for (int i = 0; i < peakHeights.Count; i++)
            {
                if (peakHeights[i] >= minHeight && peakProminences[i] >= 0.05)
                    main.Add(new KeyValuePair<double, double>(peakRaws[i], peakHeights[i]));
            }
            if (main.Count == 0) main.Add(new KeyValuePair<double, double>(fallbackRaw, Math.Abs(region.PeakHeight)));
            metrics.MainHillCount = main.Count;
            metrics.IsMulti = main.Count > 1;
            main.Sort((a, b) => b.Key.CompareTo(a.Key));
            metrics.RawMax = main[0].Key;
            int take = Math.Min(3, main.Count);
            double sum = 0;
            for (int i = 0; i < take; i++) sum += main[i].Key;
            metrics.RawMean = sum / take;
            return metrics;
        }

        private static double HeightToRawEquivalent(double height)
        {
            double h = Math.Abs(height);
            if (h <= 0) return 0;
            return h * GrayAnomalyEnhancer.ZRef;
        }

        private static int FindHillRoot(int[] parent, int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        private static int RunHillRawSweep(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            List<UnifyImage> images = new List<UnifyImage>();
            string okDir = Path.Combine(opt.Root, "OK");
            if (!Directory.Exists(okDir)) okDir = Path.Combine(opt.Root, "正常图");
            if (Directory.Exists(okDir))
            {
                foreach (string file in SortedFiles(okDir))
                {
                    if (!IsImageFile(file)) continue;
                    string name = Path.GetFileName(file);
                    if (!MatchesUnifyFilter(opt, "OK", name)) continue;
                    images.Add(new UnifyImage { Group = "OK", Actual = "OK", File = file, Boxes = new List<GtBox>() });
                }
            }
            string[] defectFolders = { "其他缺陷", "特征较难提取的弱暗斑或弱亮斑", "弱暗斑或弱亮斑缺陷", "边缘缺陷" };
            foreach (string folder in defectFolders)
            {
                string dir = Path.Combine(opt.Root, folder);
                if (!Directory.Exists(dir)) continue;
                string origDir = null;
                string annDir = null;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string subName = Path.GetFileName(sub);
                    if (subName.IndexOf("人为", StringComparison.Ordinal) >= 0) annDir = sub;
                    else if (subName.IndexOf("原图", StringComparison.Ordinal) >= 0) origDir = sub;
                }
                if (origDir == null && annDir != null) origDir = dir;
                if (origDir == null) origDir = dir;
                foreach (string file in SortedFiles(origDir))
                {
                    if (!IsImageFile(file)) continue;
                    string name = Path.GetFileName(file);
                    if (!MatchesUnifyFilter(opt, folder, name)) continue;
                    images.Add(new UnifyImage { Group = folder, Actual = "缺陷", File = file, Boxes = new List<GtBox>() });
                }
            }
            if (opt.MaxImages > 0 && images.Count > opt.MaxImages)
                images.RemoveRange(opt.MaxImages, images.Count - opt.MaxImages);

            double[] sList = { 0.15, 0.30, 0.50, 0.75, 1.00 };
            double[] scales = { 2.0, 4.0, 8.0, 16.0 };
            HillRawConfigStats[] stats = new HillRawConfigStats[sList.Length];
            for (int i = 0; i < sList.Length; i++)
            {
                stats[i] = new HillRawConfigStats { S = sList[i] };
                foreach (double sc in scales)
                    stats[i].Scales.Add(new HillScoreScaleStats
                    {
                        Label = string.Format(CultureInfo.InvariantCulture, "s={0:F1}", sc),
                        Scale = sc
                    });
            }
            for (int i = 0; i < images.Count; i++)
            {
                UnifyImage img = images[i];
                int w, h;
                byte[] gray = LoadGray(img.File, out w, out h);
                int roiX0, roiX1;
                if (!DetectGrayStrip(gray, w, h, out roiX0, out roiX1))
                {
                    roiX0 = Math.Min(728, w - 1);
                    roiX1 = Math.Min(2815, w - 1);
                }
                if (roiX0 < 0) roiX0 = 0;
                if (roiX1 >= w) roiX1 = w - 1;
                if (roiX1 <= roiX0) { roiX0 = 0; roiX1 = w - 1; }
                int roiW = roiX1 - roiX0 + 1;
                byte[] crop = new byte[roiW * h];
                for (int y = 0; y < h; y++)
                    Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);
                GrayRoiSource source = new GrayRoiSource
                {
                    Row0 = 0,
                    Col0 = roiX0,
                    Width = roiW,
                    Height = h,
                    GrayBytes = crop
                };
                GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                    CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness, true, false);
                if (data.DetectRawSnr == null)
                {
                    Console.WriteLine("检测失败：DetectRawSnr 为空");
                    return 1;
                }
                float[,] heights = data.DetectHeights ?? data.Heights;
                float[,] rawSnr = data.DetectRawSnr;
                Dictionary<double, GrayHillDefectResult> hillCache = new Dictionary<double, GrayHillDefectResult>();
                for (int ci = 0; ci < sList.Length; ci++)
                {
                    double s = sList[ci];
                    HillRawConfigStats st = stats[ci];
                    double hillThreshold = GrayHillDetectionParams.ObviousnessReferenceThreshold;
                    double weakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold;
                    GrayHillDefectResult hill;
                    if (!hillCache.TryGetValue(hillThreshold, out hill))
                    {
                        hill = GrayHillDefectAnalyzer.Detect(data,
                            new GrayHillDefectOptions { StandardThreshold = hillThreshold, MinAreaPx2 = opt.MinAreaPx2 },
                            CancellationToken.None);
                        hillCache[hillThreshold] = hill;
                    }
                    GrayDefectRefineOptions ro = new GrayDefectRefineOptions
                    {
                        WeakSpotPeakThreshold = weakThreshold,
                        RoiBrightnessGray = opt.Brightness
                    };
                    List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, hill, source, ro);
                    if (refined == null) continue;
                    foreach (GrayRefinedDefectRegion r in refined)
                    {
                        if (r == null || r.Source != GrayRefinedRegionSource.Hill) continue;
                        HillRawMetrics m = ComputeHillRawMetrics(data, hill, heights, rawSnr, r, hillThreshold);
                        st.HillCount++;
                        if (m.IsMulti) st.MultiCount++;
                        if (Math.Abs(m.OldScore - 1.0) <= 1e-9) st.OldScoreOneCount++;
                        st.RawValues.Add(m.RawMean);
                        if (m.IsLight) st.BrightRaw.Add(m.RawMean); else st.DarkRaw.Add(m.RawMean);
                        foreach (HillScoreScaleStats sc in st.Scales)
                        {
                            double score = HillRawToAsymptoticScore(m.RawMean, sc.Scale);
                            sc.Scores.Add(score);
                            if (score + 1e-9 < s) sc.BelowS++;
                        }
                    }
                }
                if (((i + 1) % 20) == 0 || i + 1 == images.Count)
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "进度 {0}/{1}", i + 1, images.Count));
            }

            StringBuilder md = new StringBuilder();
            md.AppendLine("# 山丘原始 r 网格 + 渐近曲线离线验证");
            md.AppendLine();
            md.AppendLine("- 观测量：DetectRawSnr（未饱和 bestAbsRatio 网格，顶 10% 均值聚合）；主丘在 DetectHeights 上用 prominence 提取，主丘峰位置取原始 r，top-3 均值；");
            md.AppendLine("- 曲线：`q = 0.5 + (0.999 - 0.5) × (1 - exp(-(r - r0)/s))`，r0=8.55（h=0.5 对应 ZRef/2），分数上限 0.999，不出现 1.000；");
            md.AppendLine("- 样本数 " + images.Count + "；仅统计 Source=Hill 的候选。");
            md.AppendLine();
            foreach (HillRawConfigStats st in stats)
            {
                md.AppendLine("## 检测分数 S=" + st.S.ToString("F2", CultureInfo.InvariantCulture));
                md.AppendLine();
                md.AppendLine("- 山丘候选数=" + st.HillCount + "，多主丘候选=" + st.MultiCount
                    + "，旧分数=1.000 的数量=" + st.OldScoreOneCount);
                md.AppendLine("- 主丘原始 r 分布(全部)：" + HillQuantiles(st.RawValues));
                md.AppendLine("- 亮缺陷 r 分布：" + HillQuantiles(st.BrightRaw));
                md.AppendLine("- 暗缺陷 r 分布：" + HillQuantiles(st.DarkRaw));
                md.AppendLine();
                md.AppendLine("| 曲线尺度 | 分数分布 | >=0.95 | >=0.98 | >=0.99 | ==0.999 | ==1.000 | <S |");
                md.AppendLine("|---|---|---|---|---|---|---|---|");
                foreach (HillScoreScaleStats sc in st.Scales)
                {
                    md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "| {0} | {1} | {2} | {3} | {4} | {5} | {6} | {7} |",
                        sc.Label, HillQuantiles(sc.Scores),
                        CountAtLeast(sc.Scores, 0.95), CountAtLeast(sc.Scores, 0.98),
                        CountAtLeast(sc.Scores, 0.99), CountEquals(sc.Scores, 0.999),
                        CountAtLeast(sc.Scores, 1.0), sc.BelowS));
                }
                md.AppendLine();
            }
            if (!string.IsNullOrEmpty(opt.OutDir))
            {
                Directory.CreateDirectory(opt.OutDir);
                string reportPath = Path.Combine(opt.OutDir, "hill-raw-sweep.md");
                File.WriteAllText(reportPath, md.ToString(), new UTF8Encoding(false));
                Console.WriteLine("报告: " + reportPath);
            }
            Console.WriteLine(md.ToString());
            return 0;
        }

        private static int RunWeakSpotSweep(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            string[] filters = string.IsNullOrEmpty(opt.Only)
                ? new string[0]
                : opt.Only.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            List<string> files = new List<string>();
            foreach (string dir in Directory.GetDirectories(opt.Root))
            {
                string group = Path.GetFileName(dir);
                if (group.IndexOf("人为", StringComparison.Ordinal) >= 0) continue;
                string orig = Path.Combine(dir, "原图");
                string scan = Directory.Exists(orig) ? orig : dir;
                foreach (string f in Directory.GetFiles(scan))
                {
                    if (!IsImageFile(f)) continue;
                    string nm = Path.GetFileName(f);
                    if (filters.Length > 0)
                    {
                        bool hit = false;
                        foreach (string filter in filters)
                        {
                            if (nm.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
                                || group.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                hit = true;
                                break;
                            }
                        }
                        if (!hit) continue;
                    }
                    files.Add(f);
                }
            }
            files.Sort(StringComparer.Ordinal);
            List<double> thresholdList = new List<double>();
            for (int i = 1; i <= 30; i++) thresholdList.Add(i * 0.01);
            double[] extra = { 0.35, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 0.98, 1.0 };
            thresholdList.AddRange(extra);
            double[] thresholds = thresholdList.ToArray();
            foreach (string file in files)
            {
                int w, h;
                byte[] gray = LoadGray(file, out w, out h);
                int roiX0, roiX1;
                if (!DetectGrayStrip(gray, w, h, out roiX0, out roiX1))
                {
                    roiX0 = Math.Min(728, w - 1);
                    roiX1 = Math.Min(2815, w - 1);
                }
                if (roiX0 < 0) roiX0 = 0;
                if (roiX1 >= w) roiX1 = w - 1;
                if (roiX1 <= roiX0) { roiX0 = 0; roiX1 = w - 1; }
                int roiW = roiX1 - roiX0 + 1;
                byte[] crop = new byte[roiW * h];
                for (int y = 0; y < h; y++)
                    Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);
                GrayRoiSource source = new GrayRoiSource
                {
                    Row0 = 0,
                    Col0 = roiX0,
                    Width = roiW,
                    Height = h,
                    GrayBytes = crop
                };
                // 与插件检测热路径一致：复用线程缓冲、不生成显示增强图
                GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                    CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness, true, false);
                GrayHillDefectOptions hillOpt = GrayHillDetectionParams.BuildOptions(opt.TStd);
                GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
                // 每图实际灰度基准（支持 --brightness auto 哨兵），与 Refine 内部解析口径一致
                double brightnessScale = (data != null && data.RoiBrightnessGray > 0
                    ? data.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray)
                    / GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
                List<GtBox> gtBoxes = new List<GtBox>();
                string groupDir = Directory.GetParent(Path.GetDirectoryName(file)).FullName;
                foreach (string sub in Directory.GetDirectories(groupDir))
                {
                    if (Path.GetFileName(sub).IndexOf("人为", StringComparison.Ordinal) < 0) continue;
                    string annPath = Path.Combine(sub, Path.GetFileName(file));
                    if (File.Exists(annPath)) gtBoxes = ExtractRedBoxes(annPath);
                    break;
                }
                StringBuilder hillBoxes = new StringBuilder();
                int gridW = Math.Max(1, data.GridWidth), gridH = Math.Max(1, data.GridHeight);
                foreach (GrayHillDefectRegion hr in hill.Regions)
                {
                    if (hillBoxes.Length > 0) hillBoxes.Append(";");
                    int sr1 = (int)((long)hr.MinRow * h / gridH);
                    int sr2 = (int)((long)(hr.MaxRow + 1) * h / gridH) - 1;
                    int sc1 = roiX0 + (int)((long)hr.MinCol * roiW / gridW);
                    int sc2 = roiX0 + (int)((long)(hr.MaxCol + 1) * roiW / gridW) - 1;
                    hillBoxes.AppendFormat(CultureInfo.InvariantCulture, "r{0}-{1} c{2}-{3}",
                        sr1, sr2, sc1, sc2);
                }
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "IMAGE {0} size={1}x{2} roi={3}..{4} gt={5} hillRegions={6} hillBoxes={7}",
                    Path.GetFileName(file), w, h, roiX0, roiX1, gtBoxes.Count, hill.RegionCount, hillBoxes));
                foreach (double t in thresholds)
                {
                    GrayDefectRefineOptions ro = new GrayDefectRefineOptions
                    {
                        WeakSpotPeakThreshold = t,
                        RoiBrightnessGray = opt.Brightness
                    };
                    List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, hill, source, ro);
                    int nHill = 0, nWeak = 0, nSliver = 0, nOverflow = 0;
                    int gtHill = 0, gtWeak = 0, gtSliver = 0, gtOverflow = 0;
                    long aHill = 0, aWeak = 0, aSliver = 0, aOverflow = 0;
                    foreach (GrayRefinedDefectRegion r in refined)
                    {
                        if (r == null) continue;
                        long area = (long)(r.Col2 - r.Col1 + 1) * (r.Row2 - r.Row1 + 1);
                        RegionInfo probe = new RegionInfo
                        {
                            Row1 = r.Row1,
                            Col1 = r.Col1,
                            Row2 = r.Row2,
                            Col2 = r.Col2
                        };
                        bool hitGt = false;
                        foreach (GtBox gt in gtBoxes)
                        {
                            if (Overlaps(probe, gt)) { hitGt = true; break; }
                        }
                        switch (r.Source)
                        {
                            case GrayRefinedRegionSource.Hill:
                                nHill++; aHill += area; if (hitGt) gtHill++; break;
                            case GrayRefinedRegionSource.WeakBlob:
                                nWeak++; aWeak += area; if (hitGt) gtWeak++; break;
                            case GrayRefinedRegionSource.VerticalSliver:
                                nSliver++; aSliver += area; if (hitGt) gtSliver++; break;
                            case GrayRefinedRegionSource.EdgeDarkBand:
                                nOverflow++; aOverflow += area; if (hitGt) gtOverflow++; break;
                        }
                    }
                    double rValue = GrayHillDetectionParams.MapWeakSpotResponseThreshold(t, brightnessScale);
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  T={0:F2} r={1:F3} hill={2}/{3}/gt{4} weak={5}/{6}/gt{7} sliver={8}/{9}/gt{10} overflow={11}/{12}/gt{13}",
                        t, rValue, nHill, aHill, gtHill, nWeak, aWeak, gtWeak,
                        nSliver, aSliver, gtSliver, nOverflow, aOverflow, gtOverflow));
                }
            }
            return 0;
        }
    }
}
