using Plugin.FastDefectCoat.ViewModels;

namespace Plugin.FastDefectCoat.Models
{
    /// <summary>
    /// FastDefectCoat 特征输出摘要表行，字段与 17 项 Fast 特征一一对应。
    /// </summary>
    public sealed class FastDefectSummaryRow : BindableBase
    {
        private int defectIndex;
        private double length;
        private double width;
        private double widthHeightRate;
        private double horVerRate;
        private double lengthness;
        private double convexity;
        private double rect2Len1;
        private double rect2Len2;
        private double peakHeight;
        private double signedPeak;
        private double hillCells;
        private double weakSpot;
        private double polarityId;
        private double grayMean;
        private double grayMin;
        private double grayMax;
        private double grayContrast;

        public int DefectIndex { get => defectIndex; set => SetProperty(ref defectIndex, value); }
        public double Length { get => length; set => SetProperty(ref length, value); }
        public double Width { get => width; set => SetProperty(ref width, value); }
        public double WidthHeightRate { get => widthHeightRate; set => SetProperty(ref widthHeightRate, value); }
        public double HorVerRate { get => horVerRate; set => SetProperty(ref horVerRate, value); }
        public double Lengthness { get => lengthness; set => SetProperty(ref lengthness, value); }
        public double Convexity { get => convexity; set => SetProperty(ref convexity, value); }
        public double Rect2Len1 { get => rect2Len1; set => SetProperty(ref rect2Len1, value); }
        public double Rect2Len2 { get => rect2Len2; set => SetProperty(ref rect2Len2, value); }
        public double PeakHeight { get => peakHeight; set => SetProperty(ref peakHeight, value); }
        public double SignedPeak { get => signedPeak; set => SetProperty(ref signedPeak, value); }
        public double HillCells { get => hillCells; set => SetProperty(ref hillCells, value); }
        public double WeakSpot { get => weakSpot; set => SetProperty(ref weakSpot, value); }
        public double PolarityId { get => polarityId; set => SetProperty(ref polarityId, value); }
        public double GrayMean { get => grayMean; set => SetProperty(ref grayMean, value); }
        public double GrayMin { get => grayMin; set => SetProperty(ref grayMin, value); }
        public double GrayMax { get => grayMax; set => SetProperty(ref grayMax, value); }
        public double GrayContrast { get => grayContrast; set => SetProperty(ref grayContrast, value); }

        /// <summary>按当前结果特征袋刷新本行所有特征值。</summary>
        public void LoadFromFeatures(DefectRuleClassifier.Core.Models.DefectFeatureBag features)
        {
            if (features == null) return;
            Length = features.Get(Core.Rules.FastFeatureCatalog.Length, double.NaN);
            Width = features.Get(Core.Rules.FastFeatureCatalog.Width, double.NaN);
            WidthHeightRate = features.Get(Core.Rules.FastFeatureCatalog.WidthHeightRate, double.NaN);
            HorVerRate = features.Get(Core.Rules.FastFeatureCatalog.HorVerRate, double.NaN);
            Lengthness = features.Get(Core.Rules.FastFeatureCatalog.Lengthness, double.NaN);
            Convexity = features.Get(Core.Rules.FastFeatureCatalog.Convexity, double.NaN);
            Rect2Len1 = features.Get(Core.Rules.FastFeatureCatalog.Rect2Len1, double.NaN);
            Rect2Len2 = features.Get(Core.Rules.FastFeatureCatalog.Rect2Len2, double.NaN);
            PeakHeight = features.Get(Core.Rules.FastFeatureCatalog.PeakHeight, double.NaN);
            SignedPeak = features.Get(Core.Rules.FastFeatureCatalog.SignedPeak, double.NaN);
            HillCells = features.Get(Core.Rules.FastFeatureCatalog.HillCells, double.NaN);
            WeakSpot = features.Get(Core.Rules.FastFeatureCatalog.WeakSpot, double.NaN);
            PolarityId = features.Get(Core.Rules.FastFeatureCatalog.PolarityId, double.NaN);
            GrayMean = features.Get(Core.Rules.FastFeatureCatalog.MeanGray, double.NaN);
            GrayMin = features.Get(Core.Rules.FastFeatureCatalog.GrayMin, double.NaN);
            GrayMax = features.Get(Core.Rules.FastFeatureCatalog.GrayMax, double.NaN);
            GrayContrast = features.Get(Core.Rules.FastFeatureCatalog.GrayContrast, double.NaN);
        }
    }
}
