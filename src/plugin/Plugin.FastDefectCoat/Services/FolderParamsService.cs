using Plugin.FastDefectCoat.Models;
using System;
using System.IO;
using System.Xml.Serialization;

namespace Plugin.FastDefectCoat.Services
{
    /// <summary>
    /// 按图片文件夹持久化检测参数：配置直接放在图片文件夹内，随文件夹一起移动。
    /// 保存时先写临时文件再替换，避免异常退出写坏配置。
    /// </summary>
    public static class FolderParamsService
    {
        public const string ConfigFileName = "Plugin.FastDefectCoat.Params.xml";

        /// <summary>获取指定文件夹内的参数配置文件路径。</summary>
        public static string GetConfigFilePath(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return string.Empty;
            return Path.Combine(folderPath, ConfigFileName);
        }

        /// <summary>只读加载文件夹参数配置，不存在或解析失败返回 false，不写回任何文件。</summary>
        public static bool TryLoad(string folderPath, out ParamsFastDefectCoat loaded, out string error)
        {
            loaded = null;
            error = string.Empty;
            try
            {
                string filePath = GetConfigFilePath(folderPath);
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                {
                    error = "配置文件不存在";
                    return false;
                }
                using (FileStream stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    XmlSerializer serializer = new XmlSerializer(typeof(ParamsFastDefectCoat));
                    loaded = serializer.Deserialize(stream) as ParamsFastDefectCoat;
                }
                if (loaded == null)
                {
                    error = "配置文件内容为空";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                loaded = null;
                error = ex.Message;
                return false;
            }
        }

        /// <summary>把当前参数快照保存到图片文件夹内。</summary>
        public static bool Save(string folderPath, ParamsFastDefectCoat parameters, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            {
                error = "图片文件夹不存在";
                return false;
            }
            if (parameters == null)
            {
                error = "参数对象为空";
                return false;
            }
            string filePath = GetConfigFilePath(folderPath);
            string tempPath = filePath + ".tmp_" + Guid.NewGuid().ToString("N");
            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    XmlSerializer serializer = new XmlSerializer(typeof(ParamsFastDefectCoat));
                    serializer.Serialize(stream, parameters);
                    stream.Flush();
                }
                if (File.Exists(filePath))
                    File.Replace(tempPath, filePath, null);
                else
                    File.Move(tempPath, filePath);
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                error = ex.Message;
                return false;
            }
        }
    }
}
