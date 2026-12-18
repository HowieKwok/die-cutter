using System;
using System.Collections.Generic;

namespace Plugin.FastDefectCoat.Models
{
    /// <summary>单张图像导出到 Excel 的汇总信息（图片汇总 Sheet 的一行）。</summary>
    public sealed class BatchImageExportSummary
    {
        public string RelativeImagePath { get; set; } = string.Empty;
        public string FolderLabel { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string FolderIndexText { get; set; } = string.Empty;
        public string Result { get; set; } = string.Empty;
        public int CandidateCount { get; set; }
        public string ClassSummary { get; set; } = "-";
        public long ElapsedMs { get; set; }
        public string Message { get; set; } = string.Empty;
        public bool IsOverflowMerged { get; set; }
        public int HillGridSize { get; set; }
        public double HillStandardThreshold { get; set; }
        public double HillMinThreshold { get; set; }
        public int HillIntervalPx { get; set; }
        public long HillMinAreaPx2 { get; set; }
        public bool EnablePositionFollow { get; set; }
        public string DetectModeText { get; set; } = string.Empty;
        public double PixelToMmH { get; set; }
        public double PixelToMmV { get; set; }
        public string RoiText { get; set; } = string.Empty;
        public string PreprocessInfo { get; set; } = string.Empty;
        public string ExecuteTime { get; set; } = string.Empty;
    }

    /// <summary>单个缺陷导出到 Excel 的记录（缺陷特征 Sheet 的一行）。</summary>
    public sealed class BatchDefectExportRow
    {
        public string IndexText { get; set; } = string.Empty;
        public string ClassName { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string HitRule { get; set; } = string.Empty;
        public string Polarity { get; set; } = string.Empty;
        public double Row1 { get; set; } = double.NaN;
        public double Col1 { get; set; } = double.NaN;
        public double Row2 { get; set; } = double.NaN;
        public double Col2 { get; set; } = double.NaN;
        /// <summary>所有基础特征和全部分类特征的数值快照，键不区分大小写。</summary>
        public Dictionary<string, double> Features { get; set; } = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>单张图像的一次批量执行导出数据，不含任何 HALCON 对象，可安全跨线程传递。</summary>
    public sealed class BatchImageExportData
    {
        public BatchImageExportSummary Summary { get; set; } = new BatchImageExportSummary();
        public List<BatchDefectExportRow> Defects { get; set; } = new List<BatchDefectExportRow>();
    }
}
