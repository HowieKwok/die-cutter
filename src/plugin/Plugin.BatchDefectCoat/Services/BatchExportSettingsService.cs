using System;
using System.IO;
using System.Text;

namespace Plugin.BatchDefectCoat.Services
{
    /// <summary>
    /// 批量特征导出设置持久化。
    /// 只保存插件自己的导出根路径和阈值区域导出开关，不写入主参数 XML，避免影响 Frame_Core 公共参数和原涂布插件。
    /// </summary>
    public static class BatchExportSettingsService
    {
        private const string SettingsFileName = "BatchExportSettings.txt";

        private static string GetSettingsFilePath()
        {
            return Path.Combine(DefaultConfigPathService.GetModuleConfigDirectory(), SettingsFileName);
        }

        /// <summary>读取保存的导出根路径和阈值区域导出开关；文件不存在时开关默认开启。</summary>
        public static void Load(out string exportRootPath, out bool exportThresholdRegions)
        {
            exportRootPath = string.Empty;
            exportThresholdRegions = true;
            try
            {
                string path = GetSettingsFilePath();
                if (!File.Exists(path)) return;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                if (lines.Length > 0)
                    exportRootPath = (lines[0] ?? string.Empty).Trim();
                bool enabled;
                if (lines.Length > 1 && bool.TryParse(lines[1].Trim(), out enabled))
                    exportThresholdRegions = enabled;
            }
            catch
            {
            }
        }

        /// <summary>保存导出根路径和阈值区域导出开关，写入失败只忽略，不影响检测流程。</summary>
        public static void Save(string exportRootPath, bool exportThresholdRegions)
        {
            try
            {
                string path = GetSettingsFilePath();
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
                    Directory.CreateDirectory(directory);
                File.WriteAllLines(path, new[]
                {
                    (exportRootPath ?? string.Empty).Trim(),
                    exportThresholdRegions ? "true" : "false"
                }, Encoding.UTF8);
            }
            catch
            {
            }
        }
    }
}
