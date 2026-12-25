using System;
using System.IO;
using System.Text;

namespace Plugin.BatchDefectCoat.Services
{
    /// <summary>
    /// 人工分拣保存根目录持久化。
    /// 只保存插件自己的分拣根路径，不写入主参数 XML，避免影响宿主参数和文件夹参数。
    /// </summary>
    public static class SortingSettingsService
    {
        private const string SettingsFileName = "SortingSettings.txt";

        private static string GetSettingsFilePath()
        {
            return Path.Combine(DefaultConfigPathService.GetModuleConfigDirectory(), SettingsFileName);
        }

        /// <summary>读取保存的分拣根目录；文件不存在或读取失败时返回空路径。</summary>
        public static void Load(out string rootPath)
        {
            rootPath = string.Empty;
            try
            {
                string path = GetSettingsFilePath();
                if (!File.Exists(path)) return;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                if (lines.Length > 0)
                    rootPath = (lines[0] ?? string.Empty).Trim();
            }
            catch
            {
            }
        }

        /// <summary>保存分拣根目录；写入失败返回 false，不影响检测流程。</summary>
        public static bool Save(string rootPath)
        {
            string tempPath = null;
            try
            {
                string path = GetSettingsFilePath();
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
                    Directory.CreateDirectory(directory);
                tempPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
                File.WriteAllLines(tempPath, new[] { (rootPath ?? string.Empty).Trim() }, Encoding.UTF8);
                if (File.Exists(path)) File.Replace(tempPath, path, null);
                else File.Move(tempPath, path);
                tempPath = null;
                return true;
            }
            catch
            {
                try { if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                return false;
            }
        }
    }
}
