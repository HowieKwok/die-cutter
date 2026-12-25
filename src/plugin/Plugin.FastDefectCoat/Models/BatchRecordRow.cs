namespace Plugin.FastDefectCoat.Models
{
    /// <summary>批量执行运行状态。</summary>
    public enum BatchRunState
    {
        Idle,
        Running,
        Paused
    }

    /// <summary>批量运行中下拉按钮可选动作。</summary>
    public enum BatchAction
    {
        Pause,
        Stop
    }

    /// <summary>批量执行结果表中的一行记录。</summary>
    public sealed class BatchRecordRow
    {
        /// <summary>文件夹图像索引；手动加载的图像显示为 -。</summary>
        public string IndexText { get; set; } = string.Empty;

        /// <summary>图像文件名。</summary>
        public string FileName { get; set; } = string.Empty;

        /// <summary>图像完整路径，用于界面 ToolTip。</summary>
        public string FullPath { get; set; } = string.Empty;

        /// <summary>执行结果：OK、NG 或 失败。</summary>
        public string Result { get; set; } = string.Empty;

        /// <summary>本次检测候选缺陷数量。</summary>
        public int CandidateCount { get; set; }

        /// <summary>按分类类别汇总的摘要文本。</summary>
        public string ClassSummary { get; set; } = "-";

        /// <summary>本次检测各候选的分数文本摘要，按候选顺序以逗号分隔。</summary>
        public string ScoreSummary { get; set; } = "-";

        /// <summary>本次执行耗时，单位毫秒。</summary>
        public long ElapsedMs { get; set; }

        /// <summary>失败说明或其他附加消息。</summary>
        public string Message { get; set; } = string.Empty;
    }
}
