using DefectRuleClassifier.Core.Serialization;
using System;
using System.IO;

namespace Plugin.FastDefectCoat.Services
{
    /// <summary>
    /// FastDefectCoat 独立插件配置路径服务。
    /// 默认配置放在软件根目录下的 Config\Plugin.FastDefectCoat，与 Plugin.DefectCoat 完全隔离。
    /// </summary>
    public static class DefaultConfigPathService
    {
        /// <summary>独立模块配置目录名。最终目录为 软件根目录\Config\Plugin.FastDefectCoat。</summary>
        private const string ModuleDirectoryName = "Plugin.FastDefectCoat";

        /// <summary>特征值分类规则默认文件名。</summary>
        private const string FeatureRuleFileName = "FeatureRuleClassifierConfig.json";

        /// <summary>获取当前宿主软件根目录。</summary>
        public static string GetSoftwareRoot()
        {
            return AppDomain.CurrentDomain.BaseDirectory;
        }

        /// <summary>获取本插件默认配置目录，不负责创建目录。</summary>
        public static string GetModuleConfigDirectory()
        {
            return Path.Combine(GetSoftwareRoot(), "Config", ModuleDirectoryName);
        }

        /// <summary>获取特征值分类规则默认路径。</summary>
        public static string GetDefaultFeatureRulePath()
        {
            return Path.Combine(GetModuleConfigDirectory(), FeatureRuleFileName);
        }

        /// <summary>外部未指定规则路径时回退默认路径；不检查文件是否存在。</summary>
        public static string EnsureFeatureRulePath(string path)
        {
            return string.IsNullOrWhiteSpace(path) ? GetDefaultFeatureRulePath() : path;
        }

        /// <summary>运行期加载前使用：配置路径存在则保留，不存在则回退默认路径。</summary>
        public static string EnsureRuntimeFeatureRulePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return GetDefaultFeatureRulePath();

            string resolved = ResolvePath(path);
            string withJson = resolved.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? resolved
                : resolved + ".json";
            return File.Exists(withJson) ? ResolvePath(path) : GetDefaultFeatureRulePath();
        }

        /// <summary>解析配置里的路径：绝对路径原样返回，相对路径按软件根解析。</summary>
        public static string ResolvePath(string path)
        {
            return PathPortability.Resolve(path);
        }

        /// <summary>旧机器绝对路径失效时按当前软件根重定位；找不到返回原值。</summary>
        public static string RebaseIfMissing(string path)
        {
            return PathPortability.RebaseIfMissing(path);
        }

        /// <summary>
        /// 规范化主参数基路径。框架在 filePath 后自动追加 .xml，
        /// 先去掉用户选择文件时带的 .xml 后缀，避免保存成 xxx.xml.xml。
        /// </summary>
        public static string NormalizeParamsBasePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            string trimmed = path.Trim();
            if (trimmed.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(0, trimmed.Length - 4);
            return trimmed;
        }

        /// <summary>把主参数基路径或完整路径解析为实际 XML 文件路径。</summary>
        public static string ResolveParamsXmlFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            string trimmed = path.Trim();
            if (trimmed.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            return trimmed + ".xml";
        }

        /// <summary>软件根内的路径转相对路径保存，根外的保持绝对。</summary>
        public static string ToPortable(string path)
        {
            return PathPortability.ToPortable(path);
        }
    }
}
