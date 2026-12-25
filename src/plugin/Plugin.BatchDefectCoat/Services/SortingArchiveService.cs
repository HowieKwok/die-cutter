using System;
using System.IO;

namespace Plugin.BatchDefectCoat.Services
{
    /// <summary>人工分拣归档结果。</summary>
    public sealed class SortingArchiveResult
    {
        public bool Success { get; set; }
        public string DestinationPath { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>
    /// 人工审核分拣归档：只把当前原图按原文件名复制到保存根目录下的类别子目录，
    /// 不移动源文件，也不修改检测结果。供 DefectCoatEval 后续收集误判/漏判/错判样本。
    /// </summary>
    public static class SortingArchiveService
    {
        public const string MisjudgeFolderName = "误判";
        public const string MissedFolderName = "漏判";
        public const string WrongJudgeFolderName = "错判";

        /// <summary>
        /// 把 sourceImagePath 复制到 rootPath/category/文件名。
        /// category 仅允许“误判”/“漏判”/“错判”；目录不存在时自动创建；同名目标覆盖。
        /// </summary>
        public static SortingArchiveResult Archive(string sourceImagePath, string rootPath, string category)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(sourceImagePath))
                    return Fail("归档失败：未找到当前原图路径，请先加载图像或文件夹。");
                string source = sourceImagePath.Trim();
                if (source.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                    return Fail("当前原图路径包含非法字符：" + source);
                if (!File.Exists(source))
                    return Fail("归档失败：当前原图文件不存在：" + source);
                string root = NormalizeRootPath(rootPath);
                if (string.IsNullOrWhiteSpace(root))
                    return Fail("归档失败：请先设置分拣保存根目录。");
                if (string.IsNullOrWhiteSpace(category))
                    return Fail("归档失败：未指定分拣类别。");
                category = category.Trim();
                if (!IsSupportedCategory(category))
                    return Fail("归档失败：不支持的分拣类别：" + category);
                if (root.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                    return Fail("归档失败：保存根目录包含非法字符：" + root);
                if (!IsFullyQualifiedRoot(root))
                    return Fail("归档失败：保存根目录必须为完整绝对路径（如 D:\\样本）：" + root);

                string sourceFull = Path.GetFullPath(source);
                string rootFull = Path.GetFullPath(root);
                string categoryDir = Path.Combine(rootFull, category);
                string fileName = Path.GetFileName(sourceFull);
                if (string.IsNullOrWhiteSpace(fileName))
                    return Fail("归档失败：当前原图缺少文件名：" + source);
                string destinationFull = Path.GetFullPath(Path.Combine(categoryDir, fileName));
                if (string.Equals(sourceFull, destinationFull, StringComparison.OrdinalIgnoreCase))
                {
                    return new SortingArchiveResult
                    {
                        Success = true,
                        DestinationPath = destinationFull,
                        Message = "原图已位于目标目录，无需复制。"
                    };
                }
                Directory.CreateDirectory(categoryDir);
                File.Copy(sourceFull, destinationFull, true);
                return new SortingArchiveResult
                {
                    Success = true,
                    DestinationPath = destinationFull,
                    Message = "已归档"
                };
            }
            catch (Exception ex)
            {
                return Fail("归档失败：" + ex.Message);
            }
        }

        /// <summary>仅允许“误判”“漏判”“错判”三类归档目录。</summary>
        private static bool IsSupportedCategory(string category)
        {
            return string.Equals(category, MisjudgeFolderName, StringComparison.Ordinal)
                || string.Equals(category, MissedFolderName, StringComparison.Ordinal)
                || string.Equals(category, WrongJudgeFolderName, StringComparison.Ordinal);
        }

        private static string NormalizeRootPath(string rootPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath)) return string.Empty;
            return rootPath.Trim().Trim('"').Trim();
        }

        /// <summary>校验保存根目录是否为可用的完整绝对路径，供界面提示与按钮状态复用。</summary>
        public static bool IsValidRootPath(string rootPath)
        {
            try
            {
                string root = NormalizeRootPath(rootPath);
                if (string.IsNullOrWhiteSpace(root)) return false;
                if (root.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
                if (!IsFullyQualifiedRoot(root)) return false;
                string full = Path.GetFullPath(root);
                string pathRoot = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(pathRoot)) return false;
                string pathAfterRoot;
                if (full.StartsWith("\\\\", StringComparison.Ordinal))
                {
                    pathAfterRoot = full.Substring(2);
                    string[] uncParts = pathAfterRoot.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                    if (uncParts.Length < 2) return false;
                }
                else
                {
                    pathAfterRoot = full.Substring(pathRoot.Length);
                }
                string[] segments = pathAfterRoot.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                char[] invalidFileNameChars = Path.GetInvalidFileNameChars();
                for (int i = 0; i < segments.Length; i++)
                {
                    if (segments[i].IndexOfAny(invalidFileNameChars) >= 0) return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>仅接受完整限定路径：盘符绝对路径（D:\...）或 UNC（\\server\share）。</summary>
        private static bool IsFullyQualifiedRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return false;
            if (root.Length >= 3 && char.IsLetter(root[0]) && root[1] == ':'
                && (root[2] == '\\' || root[2] == '/'))
                return true;
            if (root.Length > 2 && root[0] == '\\' && root[1] == '\\')
                return true;
            return false;
        }

        private static SortingArchiveResult Fail(string message)
        {
            return new SortingArchiveResult
            {
                Success = false,
                DestinationPath = string.Empty,
                Message = message
            };
        }
    }
}
