using DefectRuleClassifier.Core.Models;
using Plugin.BatchDefectCoat.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Plugin.BatchDefectCoat.Services
{
    /// <summary>
    /// 批量执行结果 Excel(.xlsx) 导出器。
    /// 直接生成最小 OpenXML 包，按加载文件夹的相对目录结构镜像建目录，每个含图目录一个带时间戳工作簿；
    /// 行数据在内存中缓存为 XML 片段，按数量/时间阈值批量落盘，也可由外部 Flush 强制落盘。
    /// </summary>
    public sealed class BatchExcelExporter : IDisposable
    {
        private const int FlushImageCount = 5;
        private const int FlushIntervalMs = 3000;

        private static readonly string[] SummaryHeaders =
        {
            "图像相对路径", "文件夹标签", "文件名", "文件夹索引", "结果", "候选缺陷数", "蓝色阈值区域数", "黄色阈值区域数", "分类摘要", "耗时(ms)", "消息",
            "是否超限合并", "参考灰", "亮偏差", "暗偏差", "开半径", "闭半径", "最小面积(mm2)",
            "背景归一化", "最大缩放倍率", "小区域合并", "分区数", "分段方向", "横向单量(mm/px)", "纵向单量(mm/px)",
            "检测ROI", "分区参数", "预处理信息", "执行时间"
        };

        private static readonly string[] DefectFixedHeaders =
        {
            "图像相对路径", "文件夹标签", "缺陷序号", "分类类别", "分类结果来源", "命中规则", "极性",
            "模型标签序号", "置信度", "图像候选总数", "是否超限合并",
            "中心Row(px)", "中心Col(px)", "外接框Row1(px)", "外接框Col1(px)", "外接框Row2(px)", "外接框Col2(px)",
            "面积(mm2)", "面积(px)", "长度(mm)", "宽度(mm)", "高度(mm)", "宽度(px)", "高度(px)",
            "灰度均值", "极性编号", "外接框宽(mm)"
        };

        private static readonly string[] ThresholdFixedHeaders =
        {
            "图像相对路径", "文件夹标签", "区域类型", "区域序号",
            "中心Row(px)", "中心Col(px)", "外接框Row1(px)", "外接框Col1(px)", "外接框Row2(px)", "外接框Col2(px)",
            "区域面积(px)", "区域面积(mm2)", "宽度(px)", "高度(px)", "宽度(mm)", "高度(mm)",
            "灰度均值", "极性编号", "是否成为候选", "对应候选序号", "对应候选类别", "面积低于最小面积", "被屏蔽ROI覆盖"
        };

        private static readonly string[] DefectFeatureHeaders = BuildFeatureHeaders();

        private readonly object sync = new object();
        private readonly string exportRootPath;
        private readonly string sourceFolderName;
        private readonly string batchTimestamp;
        private readonly Dictionary<string, WorkbookState> workbooks = new Dictionary<string, WorkbookState>(StringComparer.OrdinalIgnoreCase);
        private int pendingImageCount;
        private DateTime lastFlushTime = DateTime.UtcNow;
        private bool disposed;

        public BatchExcelExporter(string exportRootPath, string sourceFolderPath, string batchTimestamp)
        {
            this.exportRootPath = exportRootPath ?? string.Empty;
            this.batchTimestamp = string.IsNullOrWhiteSpace(batchTimestamp)
                ? DateTime.Now.ToString("yyyyMMdd_HHmmss")
                : batchTimestamp;
            sourceFolderName = GetSafeFolderName(sourceFolderPath);
        }

        /// <summary>追加一张图像的汇总、缺陷和阈值区域行，达到批量落盘条件时写盘。</summary>
        public void AppendImage(BatchImageExportData data)
        {
            if (data == null || data.Summary == null) return;
            lock (sync)
            {
                if (disposed) return;
                string outputDirectory = ResolveOutputDirectory(data.Summary.RelativeImagePath);
                WorkbookState state = GetOrCreateWorkbookState(outputDirectory);
                state.SummaryRowXml.Add(BuildRowXml(BuildSummaryRow(data.Summary), state.SummaryRowXml.Count + 1));
                if (data.Defects != null)
                {
                    foreach (BatchDefectExportRow defect in data.Defects)
                        state.FeatureRowXml.Add(BuildRowXml(BuildDefectRow(data.Summary, defect), state.FeatureRowXml.Count + 1));
                }
                if (data.ThresholdRegions != null)
                {
                    foreach (BatchThresholdRegionRow region in data.ThresholdRegions)
                        state.ThresholdRowXml.Add(BuildRowXml(BuildThresholdRow(data.Summary, region), state.ThresholdRowXml.Count + 1));
                }
                state.Dirty = true;
                pendingImageCount++;
                if (pendingImageCount >= FlushImageCount ||
                    (DateTime.UtcNow - lastFlushTime).TotalMilliseconds >= FlushIntervalMs)
                {
                    FlushLocked();
                }
            }
        }

        /// <summary>强制把所有已修改工作簿写入磁盘，用于暂停、结束、批量完成和页面关闭。</summary>
        public void Flush()
        {
            lock (sync)
            {
                if (disposed) return;
                FlushLocked();
            }
        }

        private void FlushLocked()
        {
            Exception firstError = null;
            foreach (WorkbookState state in workbooks.Values)
            {
                if (!state.Dirty) continue;
                try
                {
                    SaveWorkbook(state);
                    state.Dirty = false;
                }
                catch (Exception ex)
                {
                    if (firstError == null) firstError = ex;
                }
            }
            pendingImageCount = 0;
            lastFlushTime = DateTime.UtcNow;
            if (firstError != null)
                throw firstError;
        }

        private string ResolveOutputDirectory(string relativeImagePath)
        {
            string relativeDirectory = string.Empty;
            try
            {
                relativeDirectory = Path.GetDirectoryName((relativeImagePath ?? string.Empty).Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty;
            }
            catch
            {
                relativeDirectory = string.Empty;
            }
            string directory = Path.Combine(exportRootPath, sourceFolderName, relativeDirectory);
            Directory.CreateDirectory(directory);
            return Path.GetFullPath(directory);
        }

        private WorkbookState GetOrCreateWorkbookState(string outputDirectory)
        {
            WorkbookState state;
            if (workbooks.TryGetValue(outputDirectory, out state))
                return state;

            string baseFilePath = Path.Combine(outputDirectory, "批量记录_" + batchTimestamp + ".xlsx");
            state = new WorkbookState
            {
                FilePath = MakeUniqueFilePath(baseFilePath)
            };
            state.SummaryRowXml.Add(BuildRowXml(SummaryHeaders.Cast<object>().ToArray(), 1));
            state.FeatureRowXml.Add(BuildRowXml(DefectFixedHeaders.Concat(DefectFeatureHeaders).Cast<object>().ToArray(), 1));
            state.ThresholdRowXml.Add(BuildRowXml(ThresholdFixedHeaders.Concat(DefectFeatureHeaders).Cast<object>().ToArray(), 1));
            workbooks[outputDirectory] = state;
            return state;
        }

        private static string MakeUniqueFilePath(string baseFilePath)
        {
            if (!File.Exists(baseFilePath)) return baseFilePath;
            string directory = Path.GetDirectoryName(baseFilePath) ?? string.Empty;
            string fileName = Path.GetFileNameWithoutExtension(baseFilePath);
            string extension = Path.GetExtension(baseFilePath);
            for (int index = 1; index < 10000; index++)
            {
                string candidate = Path.Combine(directory, string.Format("{0}_{1}{2}", fileName, index, extension));
                if (!File.Exists(candidate)) return candidate;
            }
            return Path.Combine(directory, string.Format("{0}_{1}{2}", fileName, Guid.NewGuid().ToString("N"), extension));
        }

        private static object[] BuildSummaryRow(BatchImageExportSummary summary)
        {
            return new object[]
            {
                summary.RelativeImagePath, summary.FolderLabel, summary.FileName, summary.FolderIndexText,
                summary.Result, summary.CandidateCount, summary.DarkRegionCount, summary.LightRegionCount,
                summary.ClassSummary, summary.ElapsedMs, summary.Message,
                summary.IsOverflowMerged ? "是" : "否",
                summary.ReferenceGray, summary.UpGrayOffset, summary.DownGrayOffset, summary.OpenRadius,
                summary.CloseRadius, summary.MinCandidateArea,
                summary.EnableBackgroundGrayScale ? "是" : "否", summary.MaxGrayScaleAbs,
                summary.EnableSmallRegionMerge ? "是" : "否", summary.PartitionCount,
                summary.PartitionDirectionText, summary.PixelToMmH, summary.PixelToMmV,
                summary.RoiText, summary.PartitionsText, summary.PreprocessInfo, summary.ExecuteTime
            };
        }

        private static object[] BuildDefectRow(BatchImageExportSummary summary, BatchDefectExportRow defect)
        {
            Dictionary<string, double> features = defect.Features ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            List<object> row = new List<object>
            {
                summary.RelativeImagePath, summary.FolderLabel, defect.IndexText, defect.ClassName,
                defect.Source, defect.HitRule, defect.Polarity, defect.ClassIndex, defect.Confidence,
                summary.CandidateCount, summary.IsOverflowMerged ? "是" : "否",
                GetFeature(features, "row"), GetFeature(features, "column"),
                defect.Row1, defect.Col1, defect.Row2, defect.Col2,
                GetFeature(features, "area"), GetFeature(features, "area_px"),
                GetFeature(features, "length"), GetFeature(features, "width"), GetFeature(features, "height"),
                GetFeature(features, "width_px"), GetFeature(features, "height_px"),
                GetFeature(features, "mean_gray"), GetFeature(features, "polarity_id"), GetFeature(features, "bbox_width")
            };
            foreach (FeatureTypeOption option in FeatureCatalog.All)
                row.Add(GetFeature(features, option.FeatureKey));
            return row.ToArray();
        }

        private static object[] BuildThresholdRow(BatchImageExportSummary summary, BatchThresholdRegionRow region)
        {
            Dictionary<string, double> features = region.Features ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            List<object> row = new List<object>
            {
                summary.RelativeImagePath, summary.FolderLabel, region.RegionType, region.IndexText,
                region.CenterRow, region.CenterCol, region.Row1, region.Col1, region.Row2, region.Col2,
                region.AreaPx, region.AreaMm, region.WidthPx, region.HeightPx, region.WidthMm, region.HeightMm,
                region.MeanGray, region.PolarityId,
                region.BecameCandidate ? "是" : "否", region.CandidateIndex, region.CandidateClass,
                region.BelowMinArea ? "是" : "否", region.CoveredByMask ? "是" : "否"
            };
            foreach (FeatureTypeOption option in FeatureCatalog.All)
                row.Add(GetFeature(features, option.FeatureKey));
            return row.ToArray();
        }

        private static double GetFeature(Dictionary<string, double> features, string key)
        {
            double value;
            return features.TryGetValue(key, out value) ? value : double.NaN;
        }

        private void SaveWorkbook(WorkbookState state)
        {
            string tempPath = state.FilePath + ".tmp_" + Guid.NewGuid().ToString("N");
            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    WriteEntry(archive, "[Content_Types].xml", WriteContentTypesXml);
                    WriteEntry(archive, "_rels/.rels", BuildRootRelsXml);
                    WriteEntry(archive, "xl/workbook.xml", BuildWorkbookXml);
                    WriteEntry(archive, "xl/_rels/workbook.xml.rels", BuildWorkbookRelsXml);
                    WriteEntry(archive, "xl/worksheets/sheet1.xml", writer => WriteWorksheetXml(writer, state.SummaryRowXml));
                    WriteEntry(archive, "xl/worksheets/sheet2.xml", writer => WriteWorksheetXml(writer, state.FeatureRowXml));
                    WriteEntry(archive, "xl/worksheets/sheet3.xml", writer => WriteWorksheetXml(writer, state.ThresholdRowXml));
                }
                if (File.Exists(state.FilePath))
                    File.Replace(tempPath, state.FilePath, null);
                else
                    File.Move(tempPath, state.FilePath);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }

        private static void WriteEntry(ZipArchive archive, string entryName, Action<StreamWriter> writeContent)
        {
            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            using (Stream stream = entry.Open())
            using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writeContent(writer);
            }
        }

        private static void WriteContentTypesXml(StreamWriter writer)
        {
            writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            writer.Write("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
            writer.Write("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
            writer.Write("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
            writer.Write("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
            writer.Write("<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            writer.Write("<Override PartName=\"/xl/worksheets/sheet2.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            writer.Write("<Override PartName=\"/xl/worksheets/sheet3.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            writer.Write("</Types>");
        }

        private static void BuildRootRelsXml(StreamWriter writer)
        {
            writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            writer.Write("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            writer.Write("<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>");
            writer.Write("</Relationships>");
        }

        private static void BuildWorkbookXml(StreamWriter writer)
        {
            writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            writer.Write("<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");
            writer.Write("<sheets>");
            writer.Write("<sheet name=\"图片汇总\" sheetId=\"1\" r:id=\"rId1\"/>");
            writer.Write("<sheet name=\"缺陷特征\" sheetId=\"2\" r:id=\"rId2\"/>");
            writer.Write("<sheet name=\"阈值区域(蓝/黄)\" sheetId=\"3\" r:id=\"rId3\"/>");
            writer.Write("</sheets></workbook>");
        }

        private static void BuildWorkbookRelsXml(StreamWriter writer)
        {
            writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            writer.Write("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            writer.Write("<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>");
            writer.Write("<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet2.xml\"/>");
            writer.Write("<Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet3.xml\"/>");
            writer.Write("</Relationships>");
        }

        private static void WriteWorksheetXml(StreamWriter writer, List<string> rowXmls)
        {
            writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            writer.Write("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
            for (int i = 0; i < rowXmls.Count; i++)
                writer.Write(rowXmls[i]);
            writer.Write("</sheetData></worksheet>");
        }

        private static string BuildRowXml(object[] cells, int excelRow)
        {
            StringBuilder builder = new StringBuilder(256);
            builder.Append("<row r=\"");
            builder.Append(excelRow.ToString(CultureInfo.InvariantCulture));
            builder.Append("\">");
            for (int columnIndex = 0; columnIndex < cells.Length; columnIndex++)
                AppendCellXml(builder, columnIndex, excelRow, cells[columnIndex]);
            builder.Append("</row>");
            return builder.ToString();
        }

        private static void AppendCellXml(StringBuilder builder, int columnIndex, int excelRow, object value)
        {
            if (value == null) return;
            string cellRef = ColumnName(columnIndex) + excelRow.ToString(CultureInfo.InvariantCulture);
            string text = value as string;
            if (text != null)
            {
                if (text.Length == 0) return;
                builder.Append("<c r=\"");
                builder.Append(cellRef);
                builder.Append("\" t=\"inlineStr\"><is><t xml:space=\"preserve\">");
                builder.Append(EscapeXml(text));
                builder.Append("</t></is></c>");
                return;
            }
            double number;
            try
            {
                number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            }
            catch
            {
                return;
            }
            if (double.IsNaN(number) || double.IsInfinity(number)) return;
            builder.Append("<c r=\"");
            builder.Append(cellRef);
            builder.Append("\"><v>");
            builder.Append(number.ToString("R", CultureInfo.InvariantCulture));
            builder.Append("</v></c>");
        }

        private static string ColumnName(int columnIndex)
        {
            int value = columnIndex + 1;
            StringBuilder builder = new StringBuilder();
            while (value > 0)
            {
                int remainder = (value - 1) % 26;
                builder.Insert(0, (char)('A' + remainder));
                value = (value - 1) / 26;
            }
            return builder.ToString();
        }

        private static string EscapeXml(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            StringBuilder builder = new StringBuilder(text.Length + 16);
            foreach (char ch in text)
            {
                switch (ch)
                {
                    case '&': builder.Append("&amp;"); break;
                    case '<': builder.Append("&lt;"); break;
                    case '>': builder.Append("&gt;"); break;
                    case '"': builder.Append("&quot;"); break;
                    case '\'': builder.Append("&apos;"); break;
                    default:
                        if (ch == '\t' || ch == '\n' || ch == '\r' || ch >= 0x20)
                            builder.Append(ch);
                        break;
                }
            }
            return builder.ToString();
        }

        private static string[] BuildFeatureHeaders()
        {
            return FeatureCatalog.All
                .Select(item => string.Format("{0}[{1}]", item.DisplayName, item.FeatureKey))
                .ToArray();
        }

        private static string GetSafeFolderName(string sourceFolderPath)
        {
            string trimmed = (sourceFolderPath ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(trimmed);
            if (string.IsNullOrWhiteSpace(name)) name = "批次";
            foreach (char invalid in Path.GetInvalidFileNameChars())
                name = name.Replace(invalid, '_');
            return name;
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                try { FlushLocked(); }
                catch { }
                disposed = true;
                workbooks.Clear();
            }
        }

        private sealed class WorkbookState
        {
            public readonly List<string> SummaryRowXml = new List<string>();
            public readonly List<string> FeatureRowXml = new List<string>();
            public readonly List<string> ThresholdRowXml = new List<string>();
            public bool Dirty;
            public string FilePath;
        }
    }
}
