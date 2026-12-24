using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 候选特征探针（离线诊断）：按生产检测管线输出每个最终候选的内部观测量与局部纹理上下文，
    /// 用于分析 OK 误检与弱缺陷的可分性；只读插件逻辑，不改检测行为。
    /// </summary>
    internal static partial class Program
    {
        private static int RunCandidateProbe(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            string outPath = Path.Combine(opt.OutDir, "probe_candidates.csv");
            using (StreamWriter imgSw = new StreamWriter(Path.Combine(opt.OutDir, "probe_images.csv"), false, new UTF8Encoding(true)))
            using (StreamWriter sw = new StreamWriter(outPath, false, new UTF8Encoding(true)))
            {
                imgSw.WriteLine("group,file,isOk,maxAbsH,cntHat040,cntHat045,cntHat050,cntHat055,cntHat060,cntHat070,peakHatCount,regionCount");
                sw.WriteLine("group,file,isOk,matchedGt,gtBoxIdx,gtHitBoxes,gtTotal,regionId,score,unifiedZ,peakHeight,signedPeak,bright,source,hillLabel,hillCells,"
                    + "col1,col2,row1,row2,peakCol,peakRow,bboxW,bboxH,areaPx2,rectLen1,rectLen2,rectPhi,"
                    + "gridW,gridH,workW,workH,srcW,srcH,b,noiseSigma,roiBrightness,"
                    + "gr,gc,domType,hasStruct,lineH,blobH,lineC,blobC,hasCoarse,coarseH,coarseC,coarseScale,detectH,rawSnr,"
                    + "workPeakRes,maskArea,maskMeanRes,maskPeakRes,ringMAD,ringP95,ringP99,ringMax,ringMean,ringCount,"
                    + "roiP95Res,roiP99Res,roiCount085,peakOverRingP95,peakOverRingMAD,peakOverRoiP99,"
                    + "localSigma,localDeadbandHigh,localDeadbandLow,localEnvelopePos,localEnvelopeNeg,"
                    + "profileP5,profileP75,profileP95,ampMetric,maskRespPeak,maskRespMean,maskRespTop25,respAgree");
                string okDir = Path.Combine(opt.Root, "OK");
                if (Directory.Exists(okDir))
                {
                    foreach (string file in SortedFiles(okDir))
                    {
                        if (!IsImageFile(file)) continue;
                        ProbeImage(opt, sw, imgSw, "OK", "OK", file, null);
                    }
                }
                string[] defectFolders = { "其他缺陷", "特征较难提取的弱暗斑或弱亮斑", "弱暗斑或弱亮斑缺陷", "边缘缺陷" };
                foreach (string folder in defectFolders)
                {
                    string dir = Path.Combine(opt.Root, folder);
                    if (!Directory.Exists(dir)) continue;
                    string origDir = null, annDir = null;
                    foreach (string sub in Directory.GetDirectories(dir))
                    {
                        string name = Path.GetFileName(sub);
                        if (name.IndexOf("人为", StringComparison.Ordinal) >= 0) annDir = sub;
                        else if (name.IndexOf("原图", StringComparison.Ordinal) >= 0) origDir = sub;
                    }
                    if (origDir == null) origDir = dir;
                    foreach (string file in SortedFiles(origDir))
                    {
                        if (!IsImageFile(file)) continue;
                        string name = Path.GetFileName(file);
                        List<GtBox> boxes = null;
                        if (annDir != null)
                        {
                            string annPath = Path.Combine(annDir, name);
                            if (File.Exists(annPath)) boxes = ExtractRedBoxes(annPath);
                        }
                        ProbeImage(opt, sw, imgSw, folder, "缺陷", file, boxes);
                    }
                }
            }
            Console.WriteLine("探针输出: " + outPath);
            return 0;
        }

        private static void ProbeImage(EvalOptions opt, StreamWriter sw, StreamWriter imgSw, string group, string actual, string file, List<GtBox> gtBoxes)
        {
            string name = Path.GetFileName(file);
            if (!string.IsNullOrEmpty(opt.Only)
                && group.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0
                && name.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0)
                return;
            int w, h;
            byte[] gray = LoadGray(file, out w, out h);
            int roiX0, roiX1;
            bool autoOk = DetectGrayStrip(gray, w, h, out roiX0, out roiX1);
            if (!autoOk) { roiX0 = Math.Min(728, w - 1); roiX1 = Math.Min(2815, w - 1); }
            if (roiX0 < 0) roiX0 = 0;
            if (roiX1 >= w) roiX1 = w - 1;
            if (roiX1 <= roiX0) { roiX0 = 0; roiX1 = w - 1; }
            TryApplyRoiOverride(opt, w, h, ref roiX0, ref roiX1);
            int roiW = roiX1 - roiX0 + 1;
            byte[] crop = new byte[roiW * h];
            for (int y = 0; y < h; y++) Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);
            GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = roiX0, Width = roiW, Height = h, GrayBytes = crop };
            AdvancedDetectionParams advanced = BuildAdvancedParams(opt);
            double weakPeak = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                advanced.WeakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
            GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness, true, false,
                opt.UseNoiseBrightness, advanced.NoiseReferenceSigma, opt.NoiseBand,
                advanced.CreateProfileChannelOptions(), weakPeak, advanced.CreateUnifiedScaleSpaceOptions());
            GrayHillDefectOptions hillOpt = GrayHillDetectionParams.BuildOptions(advanced);
            hillOpt.MinAreaPx2 = opt.MinAreaPx2;
            GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
            double resolvedBrightness = data != null && data.RoiBrightnessGray > 0
                ? data.RoiBrightnessGray
                : (opt.Brightness > 0 ? GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(opt.Brightness) : GrayAnomalyEnhancer.DefaultRoiBrightnessGray);
            double thresholdScale = data != null && data.ThresholdScale > 0
                ? data.ThresholdScale : resolvedBrightness / GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
            GrayDefectRefineOptions ro = advanced.CreateRefineOptions();
            ro.WeakSpotPeakThreshold = weakPeak;
            ro.RoiBrightnessGray = resolvedBrightness;
            ro.ThresholdScale = thresholdScale;
            List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, hill, source, ro);
            if (data != null && imgSw != null && data.DetectHeights != null)
            {
                int gw0 = data.GridWidth, gh0 = data.GridHeight;
                float[,] dh = data.DetectHeights;
                int c40 = 0, c45 = 0, c50 = 0, c55 = 0, c60 = 0, c70 = 0, peaks = 0;
                double maxAbs = 0;
                for (int y = 0; y < gh0; y++)
                {
                    for (int x = 0; x < gw0; x++)
                    {
                        double a = Math.Abs(dh[y, x]);
                        if (a > maxAbs) maxAbs = a;
                        if (a >= 0.40) c40++;
                        if (a >= 0.45) c45++;
                        if (a >= 0.50) c50++;
                        if (a >= 0.55) c55++;
                        if (a >= 0.60) c60++;
                        if (a >= 0.70) c70++;
                        if (a >= 0.45)
                        {
                            bool isMax = true;
                            for (int dy = -1; dy <= 1 && isMax; dy++)
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    if (dx == 0 && dy == 0) continue;
                                    int ny = y + dy, nx = x + dx;
                                    if (ny < 0 || ny >= gh0 || nx < 0 || nx >= gw0) continue;
                                    if (Math.Abs(dh[ny, nx]) > a) { isMax = false; break; }
                                }
                            if (isMax) peaks++;
                        }
                    }
                }
                imgSw.WriteLine(string.Join(",", new string[]
                {
                    Csv(group), Csv(name), actual == "OK" ? "1" : "0",
                    F(maxAbs), c40.ToString(CultureInfo.InvariantCulture), c45.ToString(CultureInfo.InvariantCulture),
                    c50.ToString(CultureInfo.InvariantCulture), c55.ToString(CultureInfo.InvariantCulture),
                    c60.ToString(CultureInfo.InvariantCulture), c70.ToString(CultureInfo.InvariantCulture),
                    peaks.ToString(CultureInfo.InvariantCulture),
                    (refined == null ? 0 : refined.Count).ToString(CultureInfo.InvariantCulture)
                }));
            }
            if (refined == null || refined.Count == 0 || data == null) return;

            int workW = data.FeatureWidth, workH = data.FeatureHeight;
            float[] work = data.SourceWorkGray;
            float[] colProf = data.SourceColumnProfile;
            bool[] valid = data.FeatureValid;
            if (work == null || colProf == null || valid == null || workW <= 0 || workH <= 0) return;
            bool hasStats = data.ProfileEvidence != null && data.ProfileEvidence.HasRoiGrayStats;
            float p5 = hasStats ? data.ProfileEvidence.RoiGrayP5 : 0f;
            float p75 = hasStats ? data.ProfileEvidence.RoiGrayP75 : 0f;
            float p95 = hasStats ? data.ProfileEvidence.RoiGrayP95 : 0f;
            int gw = data.GridWidth, gh = data.GridHeight;
            int srcW = data.SourceWidth, srcH = data.SourceHeight;
            GrayStructureGrid grid = data.StructureGrid;
            int n = workW * workH;

            for (int ri = 0; ri < refined.Count; ri++)
            {
                GrayRefinedDefectRegion r = refined[ri];
                if (r == null) continue;
                double sign = r.IsLight ? 1.0 : -1.0;
                int matched = 0, gtTotal = 0, gtHits = 0;
                StringBuilder gtIdx = new StringBuilder();
                if (gtBoxes != null && gtBoxes.Count > 0)
                {
                    gtTotal = gtBoxes.Count;
                    for (int gi = 0; gi < gtBoxes.Count; gi++)
                    {
                        GtBox g = gtBoxes[gi];
                        if (!(r.Col2 < g.Col1 - MatchTolerancePx || r.Col1 > g.Col2 + MatchTolerancePx
                            || r.Row2 < g.Row1 - MatchTolerancePx || r.Row1 > g.Row2 + MatchTolerancePx))
                        {
                            gtHits++;
                            if (matched == 0) matched = 1;
                            if (gtIdx.Length > 0) gtIdx.Append('|');
                            gtIdx.Append(gi);
                        }
                    }
                }
                int lc = r.PeakCol - data.SourceCol0;
                int lr = r.PeakRow - data.SourceRow0;
                int gr = Math.Max(0, Math.Min(gh - 1, (int)((long)lr * gh / srcH)));
                int gc = Math.Max(0, Math.Min(gw - 1, (int)((long)lc * gw / srcW)));
                double domType = 0, hasStruct = 0, lineH = 0, blobH = 0, lineC = 0, blobC = 0;
                double hasCoarse = 0, coarseH = 0, coarseC = 0, coarseScale = 0;
                if (grid != null && gr < grid.Height && gc < grid.Width)
                {
                    if (grid.DominantType != null) domType = grid.DominantType[gr, gc];
                    if (grid.HasStructure != null) hasStruct = grid.HasStructure[gr, gc] ? 1 : 0;
                    if (grid.LineHeight != null) lineH = grid.LineHeight[gr, gc];
                    if (grid.BlobHeight != null) blobH = grid.BlobHeight[gr, gc];
                    if (grid.LineContrast != null) lineC = grid.LineContrast[gr, gc];
                    if (grid.BlobContrast != null) blobC = grid.BlobContrast[gr, gc];
                    if (grid.HasCoarseBlob != null) hasCoarse = grid.HasCoarseBlob[gr, gc] ? 1 : 0;
                    if (grid.CoarseBlobHeight != null) coarseH = grid.CoarseBlobHeight[gr, gc];
                    if (grid.CoarseBlobContrast != null) coarseC = grid.CoarseBlobContrast[gr, gc];
                    if (grid.CoarseBlobScale != null) coarseScale = grid.CoarseBlobScale[gr, gc];
                }
                double detectH = data.DetectHeights != null && gr < gh && gc < gw ? data.DetectHeights[gr, gc] : 0;
                double rawSnr = data.DetectRawSnr != null && gr < gh && gc < gw ? data.DetectRawSnr[gr, gc] : 0;

                // 工作掩码残差与局部纹理统计
                int maskArea = 0;
                double maskSum = 0, maskPeak = 0;
                List<double> maskResp = new List<double>();
                float[] respField = data.SourceFeature;
                int respValidCount = 0, respPosCount = 0;
                double respSum = 0, respPeak = 0;
                int peakX = -1, peakY = -1;
                double bestPeak = double.NegativeInfinity;
                bool[] mask = new bool[n];
                MaskRun[] runs = r.WorkMaskRuns;
                int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
                if (runs != null)
                {
                    for (int k = 0; k < runs.Length; k++)
                    {
                        MaskRun run = runs[k];
                        if (run.Row < 0 || run.Row >= workH) continue;
                        int c1 = Math.Max(0, run.Col1), c2 = Math.Min(workW - 1, run.Col2);
                        if (c2 < c1) continue;
                        if (run.Row < minY) minY = run.Row;
                        if (run.Row > maxY) maxY = run.Row;
                        if (c1 < minX) minX = c1;
                        if (c2 > maxX) maxX = c2;
                        int off = run.Row * workW;
                        for (int x = c1; x <= c2; x++)
                        {
                            int idx = off + x;
                            if (!valid[idx]) continue;
                            mask[idx] = true;
                            double res = sign * (work[idx] - colProf[x]);
                            maskArea++;
                            maskSum += res;
                            if (res > maskPeak) maskPeak = res;
                            if (respField != null && idx < respField.Length)
                            {
                                double rv = sign * respField[idx];
                                if (!double.IsNaN(rv) && !double.IsInfinity(rv))
                                {
                                    maskResp.Add(rv);
                                    respValidCount++;
                                    respSum += rv;
                                    if (rv > 0) respPosCount++;
                                    if (rv > respPeak) respPeak = rv;
                                }
                            }
                            if (res > bestPeak) { bestPeak = res; peakX = x; peakY = run.Row; }
                        }
                    }
                }
                if (maskArea == 0 || peakX < 0)
                {
                    peakX = Math.Max(0, Math.Min(workW - 1, (int)((long)lc * workW / srcW)));
                    peakY = Math.Max(0, Math.Min(workH - 1, (int)((long)lr * workH / srcH)));
                    if (valid[peakY * workW + peakX])
                    {
                        maskArea = 1;
                        mask[peakY * workW + peakX] = true;
                        maskPeak = sign * (work[peakY * workW + peakX] - colProf[peakX]);
                        maskSum = maskPeak;
                        minX = maxX = peakX; minY = maxY = peakY;
                        if (respField != null && peakY * workW + peakX < respField.Length)
                        {
                            double rv = sign * respField[peakY * workW + peakX];
                            if (!double.IsNaN(rv) && !double.IsInfinity(rv))
                            {
                                maskResp.Add(rv); respValidCount++; respSum += rv;
                                if (rv > 0) respPosCount++;
                                if (rv > respPeak) respPeak = rv;
                            }
                        }
                    }
                }
                // 环带（bbox 外扩 12 工作像素，排除自身掩码）
                int ringPad = 12;
                int rx0 = Math.Max(0, minX - ringPad), rx1 = Math.Min(workW - 1, maxX + ringPad);
                int ry0 = Math.Max(0, minY - ringPad), ry1 = Math.Min(workH - 1, maxY + ringPad);
                List<double> ring = new List<double>();
                double ringSum = 0, ringMax = 0;
                for (int y = ry0; y <= ry1; y++)
                {
                    int off = y * workW;
                    for (int x = rx0; x <= rx1; x++)
                    {
                        int idx = off + x;
                        if (!valid[idx] || mask[idx]) continue;
                        double res = sign * (work[idx] - colProf[x]);
                        ring.Add(res);
                        ringSum += res;
                        if (res > ringMax) ringMax = res;
                    }
                }
                double ringMean = ring.Count > 0 ? ringSum / ring.Count : 0;
                double ringMAD = 0, ringP95 = 0, ringP99 = 0;
                if (ring.Count > 0)
                {
                    ring.Sort();
                    ringP95 = ring[(int)Math.Min(ring.Count - 1, Math.Round((ring.Count - 1) * 0.95))];
                    ringP99 = ring[(int)Math.Min(ring.Count - 1, Math.Round((ring.Count - 1) * 0.99))];
                    List<double> dev = new List<double>(ring.Count);
                    for (int k = 0; k < ring.Count; k++) dev.Add(Math.Abs(ring[k] - ringMean));
                    dev.Sort();
                    ringMAD = dev[dev.Count / 2] * 1.4826;
                }
                // 整个 ROI 同极性残差分布
                List<double> roiVals = new List<double>(n);
                for (int i = 0; i < n; i++)
                {
                    if (!valid[i]) continue;
                    int x = i % workW;
                    roiVals.Add(sign * (work[i] - colProf[x]));
                }
                roiVals.Sort();
                double roiP95 = roiVals.Count > 0 ? roiVals[(int)Math.Min(roiVals.Count - 1, Math.Round((roiVals.Count - 1) * 0.95))] : 0;
                double roiP99 = roiVals.Count > 0 ? roiVals[(int)Math.Min(roiVals.Count - 1, Math.Round((roiVals.Count - 1) * 0.99))] : 0;
                int roiCount085 = 0;
                double thr085 = 0.85 * maskPeak;
                for (int k = 0; k < roiVals.Count; k++) if (roiVals[k] >= thr085) roiCount085++;

                GrayLocalParams lp = new GrayLocalParams();
                if (data.FeatureLocalField != null && peakX >= 0 && peakX < workW && peakY >= 0 && peakY < workH)
                    data.FeatureLocalField.Sample(peakX, peakY, out lp);

                // 绝对幅值指标（与插件 IsRegionBelowAbsoluteAmplitude 同口径）
                int localC1 = Math.Max(0, r.Col1 - data.SourceCol0);
                int localC2 = Math.Min(srcW - 1, r.Col2 - data.SourceCol0);
                int localR1 = Math.Max(0, r.Row1 - data.SourceRow0);
                int localR2 = Math.Min(srcH - 1, r.Row2 - data.SourceRow0);
                int fc0 = Math.Max(0, Math.Min(workW - 1, (int)((long)localC1 * workW / srcW)));
                int fc1 = Math.Max(fc0, Math.Min(workW - 1, (int)((long)(localC2 + 1) * workW / srcW) - 1));
                int fr0 = Math.Max(0, Math.Min(workH - 1, (int)((long)localR1 * workH / srcH)));
                int fr1 = Math.Max(fr0, Math.Min(workH - 1, (int)((long)(localR2 + 1) * workH / srcH) - 1));
                double minGray = double.MaxValue, maxGray = double.MinValue;
                for (int y = fr0; y <= fr1; y++)
                {
                    int off = y * workW;
                    for (int x = fc0; x <= fc1; x++)
                    {
                        int idx = off + x;
                        if (!valid[idx]) continue;
                        double g = work[idx];
                        if (g < minGray) minGray = g;
                        if (g > maxGray) maxGray = g;
                    }
                }
                double ampMetric = minGray == double.MaxValue ? 0 : Math.Max(maxGray - p75, p75 - minGray);
                double maskRespMean = respValidCount > 0 ? respSum / respValidCount : 0;
                double respAgree = respValidCount > 0 ? (double)respPosCount / respValidCount : 0;
                double maskRespTop25 = 0;
                if (maskResp.Count > 0)
                {
                    maskResp.Sort();
                    int topN = Math.Max(1, maskResp.Count / 4);
                    double topSum = 0;
                    for (int k = maskResp.Count - topN; k < maskResp.Count; k++) topSum += maskResp[k];
                    maskRespTop25 = topSum / topN;
                }
                double workPeakRes = peakX >= 0 && valid[peakY * workW + peakX]
                    ? sign * (work[peakY * workW + peakX] - colProf[peakX]) : 0;
                string[] cells = new string[]
                {
                    Csv(group), Csv(name), actual == "OK" ? "1" : "0", matched.ToString(CultureInfo.InvariantCulture),
                    gtIdx.ToString(), gtHits.ToString(CultureInfo.InvariantCulture), gtTotal.ToString(CultureInfo.InvariantCulture),
                    (ri + 1).ToString(CultureInfo.InvariantCulture),
                    F(r.Score), F(r.UnifiedZ), F(r.PeakHeight), F(r.SignedPeak), r.IsLight ? "1" : "0", r.Source.ToString(),
                    r.HillLabel.ToString(CultureInfo.InvariantCulture), r.HillCells.ToString(CultureInfo.InvariantCulture),
                    r.Col1.ToString(CultureInfo.InvariantCulture), r.Col2.ToString(CultureInfo.InvariantCulture),
                    r.Row1.ToString(CultureInfo.InvariantCulture), r.Row2.ToString(CultureInfo.InvariantCulture),
                    r.PeakCol.ToString(CultureInfo.InvariantCulture), r.PeakRow.ToString(CultureInfo.InvariantCulture),
                    (r.Col2 - r.Col1 + 1).ToString(CultureInfo.InvariantCulture), (r.Row2 - r.Row1 + 1).ToString(CultureInfo.InvariantCulture),
                    ((long)(r.Col2 - r.Col1 + 1) * (r.Row2 - r.Row1 + 1)).ToString(CultureInfo.InvariantCulture),
                    F(r.RectLength1), F(r.RectLength2), F(r.RectPhi),
                    gw.ToString(CultureInfo.InvariantCulture), gh.ToString(CultureInfo.InvariantCulture),
                    workW.ToString(CultureInfo.InvariantCulture), workH.ToString(CultureInfo.InvariantCulture),
                    srcW.ToString(CultureInfo.InvariantCulture), srcH.ToString(CultureInfo.InvariantCulture),
                    F(thresholdScale), F(data.RoiNoiseSigma), F(resolvedBrightness),
                    gr.ToString(CultureInfo.InvariantCulture), gc.ToString(CultureInfo.InvariantCulture),
                    F(domType), F(hasStruct), F(lineH), F(blobH), F(lineC), F(blobC),
                    F(hasCoarse), F(coarseH), F(coarseC), F(coarseScale), F(detectH), F(rawSnr),
                    F(workPeakRes), maskArea.ToString(CultureInfo.InvariantCulture), F(maskArea > 0 ? maskSum / maskArea : 0), F(maskPeak),
                    F(ringMAD), F(ringP95), F(ringP99), F(ringMax), F(ringMean), ring.Count.ToString(CultureInfo.InvariantCulture),
                    F(roiP95), F(roiP99), roiCount085.ToString(CultureInfo.InvariantCulture),
                    F(ringP95 > 1e-6 ? maskPeak / ringP95 : 0), F(ringMAD > 1e-6 ? maskPeak / ringMAD : 0),
                    F(roiP99 > 1e-6 ? maskPeak / roiP99 : 0),
                    F(lp.Sigma), F(lp.DeadbandHigh), F(lp.DeadbandLow), F(lp.EnvelopePos), F(lp.EnvelopeNeg),
                    F(p5), F(p75), F(p95), F(ampMetric),
                    F(respPeak), F(maskRespMean), F(maskRespTop25), F(respAgree)
                };
                sw.WriteLine(string.Join(",", cells));
            }
        }

        private static string F(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "";
            return v.ToString("F4", CultureInfo.InvariantCulture);
        }
    }
}
