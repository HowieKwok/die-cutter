using System;
using System.IO;
using System.Text;

namespace Plugin.FastDefectCoat.Services
{
    /// <summary>
    /// 批量特征导出设置持久化。
    /// 只保存插件自己的导出根路径，不写入主参数 XML，避免影响 Frame_Core 公共参数和其他插件。
    /// </summary>
    public static class BatchExportSettingsService
    {
        private const string SettingsFileName = "BatchExportSettings.txt";

        private static string GetSettingsFilePath()
        {
            return Path.Combine(DefaultConfigPathService.GetModuleConfigDirectory(), SettingsFileName);
        }

        /// <summary>读取保存的导出根路径；文件不存在时返回空路径。</summary>
        public static void Load(out string exportRootPath)
        {
            exportRootPath = string.Empty;
            try
            {
                string path = GetSettingsFilePath();
                if (!File.Exists(path)) return;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                if (lines.Length > 0)
                    exportRootPath = (lines[0] ?? string.Empty).Trim();
            }
            catch
            {
            }
        }

        /// <summary>保存导出根路径，写入失败只忽略，不影响检测流程。</summary>
        public static void Save(string exportRootPath)
        {
            try
            {
                string path = GetSettingsFilePath();
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
                    Directory.CreateDirectory(directory);
                File.WriteAllLines(path, new[] { (exportRootPath ?? string.Empty).Trim() }, Encoding.UTF8);
            }
            catch
            {
            }
        }
    }
}
