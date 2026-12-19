using DefectRuleClassifier.Core.Models;
using HalconDotNet;
using Plugin.FastDefectCoat.Core.Rules;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Plugin.FastDefectCoat.Services
{
    /// <summary>
    /// 结果详情按需补算服务：检测热路径（ExecuteObj）不再生成 CropImage 与 mean_gray，
    /// 由插件界面、批量导出或宿主在需要时调用本类补算。
    /// 裁剪参数（Row/Column/WidthPx/HeightPx）与旧 AppendCandidates 完全一致，
    /// 灰度均值用同一 HALCON Intensity 算子，保证补算结果与原实现逐位一致。
    /// </summary>
    public static class ResultDetailMaterializer
    {
        private sealed class MaterializedState
        {
            public bool MeanGrayDone;
        }

        private static readonly ConditionalWeakTable<NgDefectResult, MaterializedState> States =
            new ConditionalWeakTable<NgDefectResult, MaterializedState>();

        /// <summary>批量补算一组结果的裁剪小图与灰度均值。</summary>
        public static void MaterializeAll(IEnumerable<NgDefectResult> results, HObject sourceImage)
        {
            if (results == null || sourceImage == null || !sourceImage.IsInitialized()) return;
            foreach (NgDefectResult item in results)
            {
                if (item == null) continue;
                Materialize(item, sourceImage, true, true);
            }
        }

        /// <summary>
        /// 补算单个结果的裁剪小图与灰度均值；已补算过的内容不会重复计算。
        /// CropImage 归 NgDefectResult 所有，随其结果对象 Dispose 释放。
        /// </summary>
        public static void Materialize(NgDefectResult result, HObject sourceImage,
            bool materializeCrop = true, bool materializeMeanGray = true)
        {
            if (result == null) return;
            if (sourceImage == null || !sourceImage.IsInitialized()) return;

            if (materializeCrop && (result.CropImage == null || !result.CropImage.IsInitialized()))
                result.CropImage = BuildCrop(result, sourceImage);

            if (materializeMeanGray)
            {
                MaterializedState state = States.GetOrCreateValue(result);
                if (!state.MeanGrayDone)
                {
                    double mean = FastFeatureExtractor.IntensityMean(result.Region, sourceImage);
                    if (!double.IsNaN(mean))
                    {
                        result.MeanGray = mean;
                        // 旧版检测阶段预填过 mean_gray；若导出路径已用 GrayFeatures 覆盖则不回写
                        if (result.Features != null && !result.Features.Contains(FastFeatureCatalog.MeanGray))
                            result.Features.Set(FastFeatureCatalog.MeanGray, mean);
                        state.MeanGrayDone = true;
                    }
                }
            }
        }

        /// <summary>按旧版 AppendCandidates 的同一参数重建裁剪小图。</summary>
        private static HObject BuildCrop(NgDefectResult result, HObject sourceImage)
        {
            if (result.Region == null || !result.Region.IsInitialized()) return null;
            try
            {
                HOperatorSet.CropRectangle2(sourceImage, out HObject crop, result.Row, result.Column, 0,
                    (result.WidthPx + 20) / 2, (result.HeightPx + 20) / 2, "true", "constant");
                return crop;
            }
            catch
            {
                return null;
            }
        }
    }
}
