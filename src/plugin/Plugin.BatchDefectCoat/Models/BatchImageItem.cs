using System;

namespace Plugin.BatchDefectCoat.Models
{
    /// <summary>批量检测文件夹中的单张图像条目。</summary>
    public sealed class BatchImageItem
    {
        /// <summary>文件夹扫描排序后的索引，从 0 开始。</summary>
        public int Index { get; set; }

        /// <summary>图像完整路径。</summary>
        public string FullPath { get; set; } = string.Empty;

        /// <summary>图像文件名，界面用于简洁显示。</summary>
        public string FileName { get; set; } = string.Empty;
    }
}
