using DefectRuleClassifier.Core.Classifiers;
using DefectRuleClassifier.Core.Models;
using Frame_Core;
using Frame_Core.pluginParams;
using HalconDotNet;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Pipeline;
using Plugin.FastDefectCoat.Services;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Xml.Serialization;

namespace Plugin.FastDefectCoat.Models
{
    /// <summary>
    /// 快速缺陷检测插件对象。
    /// 检测流程：三维山丘检测 + 特征值规则分类/二次筛选，参数均为插件独立的 ParamsFastDefectCoat。
    /// </summary>
    [Category("缺陷检测")]
    [DisplayName("快速缺陷检测")]
    [Export("FastDefectCoatObj", typeof(IPlugin))]
    [PartCreationPolicy(CreationPolicy.NonShared)]
    [Serializable]
    public sealed class FastDefectCoatObj : IPlugin
    {
        /// <summary>特征值分类器。按 FeatureRuleClassifierConfig.NgTypes 做规则匹配与二次筛选。</summary>
        private readonly SpecRuleClassifier featureRuleClassifier = new SpecRuleClassifier();

        /// <summary>检测和分类调度主流程对象。</summary>
        private readonly DefectDetectPipeline pipeline;

        /// <summary>特征值分类独立参数。主参数只保存 RuleConfigPath。</summary>
        private FeatureRuleClassifierConfig featureRuleConfig = new FeatureRuleClassifierConfig();

        /// <summary>运行期实际加载的分类规则路径；配置路径失效时为默认路径，但不回写 Params。</summary>
        private string runtimeRuleConfigPath = "";

        /// <summary>InitObj 是否已执行成功。</summary>
        private bool initialized;

        public FastDefectCoatObj()
        {
            pipeline = new DefectDetectPipeline(
                new GrayHillDefectDetector(),
                featureRuleClassifier);
            InitObj();
        }

        /// <summary>插件执行完成事件，通知 WPF 页面或宿主刷新运行结果和状态。</summary>
        public event EventHandler<PluginExecuteCompletedEventArgs> ExecuteCompleted;

        /// <summary>模块信息由框架注入，保存参数和输出结果时需要用到。</summary>
        public ModuleInfo moduleInfo { get; set; } = new ModuleInfo();

        /// <summary>框架插件主参数入口。本插件实际类型为 ParamsFastDefectCoat。</summary>
        public PluginParamsBase PluginParams { get; set; } = new ParamsFastDefectCoat();

        /// <summary>强类型参数入口，供算法和界面内部使用。</summary>
        public ParamsFastDefectCoat Params => PluginParams as ParamsFastDefectCoat;

        /// <summary>最近一次完整运行结果。再次运行或释放时会 Dispose。</summary>
        public DefectDetectRunResult LastRunResult { get; private set; }

        /// <summary>当前已加载的特征规则参数。</summary>
        public FeatureRuleClassifierConfig FeatureRuleConfig => featureRuleConfig;

        /// <summary>最近一次初始化说明，用于界面状态栏或宿主日志。</summary>
        public string InitMessage { get; private set; } = "";

        /// <summary>初始化特征值分类规则；规则路径为空时生成独立配置目录下的默认路径。</summary>
        public bool InitObj()
        {
            try
            {
                EnsureTypedParams();
                EnsureDefaultConfigPaths();
                string rulePath = string.IsNullOrWhiteSpace(runtimeRuleConfigPath) ? Params.RuleConfigPath : runtimeRuleConfigPath;
                FeatureRuleClassifierConfig loaded = FeatureRuleClassifierConfig.LoadOrDefault(rulePath);
                CopyFeatureRuleConfig(loaded, featureRuleConfig);
                featureRuleConfig.ConfigPath = rulePath;
                // 本插件只使用特征规则分类，不携带模型/AI 配置路径。
                featureRuleConfig.ModelClassifierConfigPath = null;
                featureRuleConfig.AiClassifierConfigPath = null;
                initialized = true;
                string ruleNote = string.IsNullOrWhiteSpace(rulePath) ? "默认内置" : rulePath;
                if (!string.IsNullOrWhiteSpace(Params.RuleConfigPath) &&
                    !string.Equals(Params.RuleConfigPath, rulePath, StringComparison.OrdinalIgnoreCase))
                    ruleNote += "（原路径失效，已回退默认）";
                InitMessage = "特征值分类参数=" + ruleNote;
                return featureRuleConfig != null;
            }
            catch (Exception ex)
            {
                initialized = false;
                featureRuleConfig = new FeatureRuleClassifierConfig();
                InitMessage = "InitObj初始化失败，已回退默认分类参数：" + ex.Message;
                return false;
            }
        }

        /// <summary>执行一次完整检测：释放上次输出 -> Pipeline.Run -> 回写输出 -> 触发执行完成事件。</summary>
        public bool ExecuteObj()
        {
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                if (!initialized)
                    InitObj();

                EnsureTypedParams();
                Params.ReleaseOutputHObjects();
                LastRunResult?.Dispose();
                LastRunResult = null;
                LastRunResult = pipeline.Run(Params, featureRuleConfig);
                ApplyOutputsToParams(LastRunResult);

                bool success = LastRunResult.DetectResult.Success;
                Params.m_bRunSuccess = success;
                string runMessage = LastRunResult.DetectResult.Message;
                if (success && LastRunResult.Results != null && LastRunResult.Results.Count > 0)
                    runMessage = BuildDefectStatusMessage(LastRunResult.Results);
                Params.m_strRunMessage = runMessage;
                Params.m_fElapsedMs = watch.ElapsedMilliseconds;
                watch.Stop();
                ExecuteCompleted?.Invoke(this, new PluginExecuteCompletedEventArgs(Params, success, Params.m_strRunMessage, watch.ElapsedMilliseconds));
                return success;
            }
            catch (Exception ex)
            {
                watch.Stop();
                EnsureTypedParams();
                Params.ReleaseOutputHObjects();
                Params.m_bRunSuccess = false;
                Params.m_strRunMessage = "运行异常：" + ex.Message;
                Params.m_fElapsedMs = watch.ElapsedMilliseconds;
                ExecuteCompleted?.Invoke(this, new PluginExecuteCompletedEventArgs(Params, false, Params.m_strRunMessage, watch.ElapsedMilliseconds));
                return false;
            }
        }

        /// <summary>按实际分类生成状态文本：已分类显示类别名，未分类显示“未分类缺陷”。</summary>
        public static string BuildDefectStatusMessage(IEnumerable<NgDefectResult> results)
        {
            List<string> classNames = new List<string>();
            bool hasUnclassified = false;
            bool hasAny = false;
            if (results != null)
            {
                foreach (NgDefectResult item in results)
                {
                    if (item == null) continue;
                    hasAny = true;
                    string className = (item.ClassName ?? string.Empty).Trim();
                    string source = (item.Source ?? string.Empty).Trim();
                    bool unclassified = string.IsNullOrEmpty(className)
                        || string.Equals(className, "未分类", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(source, "未分类", StringComparison.OrdinalIgnoreCase);
                    if (unclassified)
                    {
                        hasUnclassified = true;
                        continue;
                    }
                    if (!classNames.Contains(className)) classNames.Add(className);
                }
            }
            if (!hasAny) return "未检测到缺陷";
            if (hasUnclassified) classNames.Add("未分类缺陷");
            return classNames.Count == 0 ? "未分类缺陷" : string.Join("、", classNames);
        }

        /// <summary>对最近一次检测候选重新执行特征值规则分类，不重新跑图像检测。</summary>
        public IList<NgDefectResult> ClassifyLastResult()
        {
            if (LastRunResult == null || LastRunResult.DetectResult == null)
                return new List<NgDefectResult>();
            return pipeline.Classify(Params, LastRunResult.DetectResult, featureRuleConfig, LastRunResult.DetectResult.PreprocessImage);
        }

        /// <summary>保存主检测参数，默认保存到 Config/Plugin.FastDefectCoat。</summary>
        public bool SaveParams(string filePath)
        {
            EnsureTypedParams();
            filePath = DefaultConfigPathService.NormalizeParamsBasePath(filePath);
            if (string.IsNullOrWhiteSpace(filePath))
                filePath = Path.Combine(DefaultConfigPathService.GetModuleConfigDirectory(), "ParamsFastDefectCoat");
            moduleInfo.filePath = filePath;
            PluginParams.filePath = filePath;
            return saveParams();
        }

        /// <summary>确保分类规则路径有独立配置目录下的默认值。</summary>
        public void EnsureDefaultConfigPaths()
        {
            EnsureTypedParams();
            string configuredPath = DefaultConfigPathService.RebaseIfMissing(Params.RuleConfigPath);
            if (string.IsNullOrWhiteSpace(configuredPath))
            {
                configuredPath = DefaultConfigPathService.GetDefaultFeatureRulePath();
                Params.RuleConfigPath = configuredPath;
            }
            // 运行期可回退默认规则，但不改写用户指定的 Params.RuleConfigPath，避免把尚未创建的新路径静默改回默认。
            runtimeRuleConfigPath = DefaultConfigPathService.EnsureRuntimeFeatureRulePath(configuredPath);
            featureRuleConfig.ConfigPath = runtimeRuleConfigPath;
        }

        /// <summary>释放运行态输出资源，不释放 PluginParams.ho_Image。</summary>
        public void ReleaseRuntime()
        {
            LastRunResult?.Dispose();
            LastRunResult = null;
            Params?.ReleaseOutputHObjects();
        }

        /// <summary>只释放一次运行输出，不释放输入图像。</summary>
        public void ReleaseOutputs()
        {
            LastRunResult?.Dispose();
            LastRunResult = null;
            Params?.ReleaseOutputHObjects();
        }

        /// <summary>框架保存入口，必须委托给 PluginParamsBase.Save()。</summary>
        public bool saveParams()
        {
            EnsureTypedParams();
            string path = string.IsNullOrWhiteSpace(moduleInfo.filePath) ? Params.filePath : moduleInfo.filePath;
            path = DefaultConfigPathService.NormalizeParamsBasePath(path);
            if (string.IsNullOrWhiteSpace(path))
                path = Path.Combine(DefaultConfigPathService.GetModuleConfigDirectory(), "ParamsFastDefectCoat");
            PluginParams.filePath = path;
            string ruleConfigPath = Params.RuleConfigPath;
            try
            {
                Params.RuleConfigPath = DefaultConfigPathService.ToPortable(ruleConfigPath);
                return PluginParams.Save();
            }
            finally
            {
                Params.RuleConfigPath = ruleConfigPath;
            }
        }

        /// <summary>框架加载模块参数后调用，转换为本插件独立参数类型。</summary>
        public void SetParams(PluginParamsBase param)
        {
            PluginParams = param as ParamsFastDefectCoat ?? new ParamsFastDefectCoat();
            EnsureTypedParams();
        }

        /// <summary>框架初始化入口。</summary>
        public void IniObj()
        {
            EnsureTypedParams();
            InitObj();
        }

        /// <summary>框架插件对象释放入口。</summary>
        public void DisPoseObj()
        {
            ReleaseRuntime();
        }

        /// <summary>将输出变量注册到当前流程，供后续模块按名称读取。</summary>
        public void GetResultParams(string varName, object obj)
        {
            try
            {
                Frame_Core.Process proc = PluginHost.Context.GetProcessById(moduleInfo.ProcessID);
                proc?.AddOutPutParam(moduleInfo.ModuleName, varName, obj);
            }
            catch
            {
                // Demo 或单独调试时没有宿主流程，忽略输出注册异常。
            }
        }

        /// <summary>从 XML 加载主检测参数。</summary>
        public static ParamsFastDefectCoat LoadParams(string filePath)
        {
            ParamsFastDefectCoat loaded;
            string error;
            if (!TryLoadParamsFile(filePath, out loaded, out error))
                throw new InvalidOperationException("参数读取失败：" + error);
            return loaded;
        }

        /// <summary>
        /// 热加载/文件夹参数专用只读入口：反序列化失败或文件不存在时只返回失败，不调用基类 Load 的自动回写默认参数，
        /// 避免把编辑器正在保存的半写文件覆盖成默认参数。
        /// </summary>
        public static bool TryLoadParamsFile(string xmlFile, out ParamsFastDefectCoat loaded, out string error)
        {
            loaded = null;
            error = string.Empty;
            try
            {
                string resolved = DefaultConfigPathService.ResolveParamsXmlFile(xmlFile);
                if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
                {
                    error = "参数文件不存在";
                    return false;
                }
                using (FileStream stream = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    XmlSerializer serializer = new XmlSerializer(typeof(ParamsFastDefectCoat));
                    loaded = serializer.Deserialize(stream) as ParamsFastDefectCoat;
                }
                if (loaded == null)
                {
                    error = "参数文件内容为空";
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

        /// <summary>拷贝特征规则配置到目标对象，不替换 target 引用。</summary>
        private static void CopyFeatureRuleConfig(FeatureRuleClassifierConfig source, FeatureRuleClassifierConfig target)
        {
            if (source == null || target == null) return;
            target.ConfigPath = source.ConfigPath;
            target.EnableCandidateCountLimit = source.EnableCandidateCountLimit;
            target.MaxCandidateCount = source.MaxCandidateCount;
            target.EnableMaxEnterClassifyLimit = source.EnableMaxEnterClassifyLimit;
            target.MaxEnterClassifyCount = source.MaxEnterClassifyCount;
            target.OverflowClassName = source.OverflowClassName;

            target.JudgeConditionTemplates.Clear();
            if (source.JudgeConditionTemplates != null)
                foreach (JudgeConditionTemplate item in source.JudgeConditionTemplates) target.JudgeConditionTemplates.Add(item);

            target.NgTypes.Clear();
            if (source.NgTypes != null)
                foreach (NgTypeRule item in source.NgTypes) target.NgTypes.Add(item);

            target.DarkNgTypes.Clear();
            if (source.DarkNgTypes != null)
                foreach (NgTypeRule item in source.DarkNgTypes) target.DarkNgTypes.Add(item);
        }

        /// <summary>将 Pipeline 输出复制回 ParamsFastDefectCoat。</summary>
        private void ApplyOutputsToParams(DefectDetectRunResult runResult)
        {
            if (runResult == null || runResult.DetectResult == null) return;
            DefectDetectResult detect = runResult.DetectResult;
            Params.PreprocessInfo = detect.PreprocessInfo ?? "预处理：--";
            Params.ho_PreprocessImage = CopyHObject(detect.PreprocessImage);
            Params.ho_DarkRegion = CopyHObject(detect.DarkRegion);
            Params.ho_LightRegion = CopyHObject(detect.LightRegion);
            Params.ho_DetectRegion = CopyHObject(detect.RoiRegion);
            Params.ho_MaskRoiRegion = CopyHObject(detect.MaskRoiRegion);
            Params.ho_ResultRegion = CopyHObject(detect.ResultRegion);

            if (runResult.Results != null)
            {
                foreach (NgDefectResult item in runResult.Results)
                    Params.NgResults.Add(CloneResult(item));
            }

            BuildClassifiedDisplayRegions(Params.NgResults);
        }

        /// <summary>外部替换 Params.NgResults（如 Show分类结果重分类）后刷新分类显示区域。</summary>
        public void RefreshClassifiedDisplayRegions()
        {
            EnsureTypedParams();
            Params.ho_ClassifiedRegion?.Dispose();
            Params.ho_ClassifiedRegion = null;
            Params.ho_UnclassifiedRegion?.Dispose();
            Params.ho_UnclassifiedRegion = null;
            Params.ho_NotMeetRegion?.Dispose();
            Params.ho_NotMeetRegion = null;
            BuildClassifiedDisplayRegions(Params.NgResults);
        }

        /// <summary>按分类状态构造已分类/未分类/未达要求显示区域。</summary>
        private void BuildClassifiedDisplayRegions(IEnumerable<NgDefectResult> results)
        {
            HObject classified = null;
            HObject unclassified = null;
            HObject notMeet = null;
            if (results != null)
            {
                foreach (NgDefectResult item in results)
                {
                    if (item == null || item.Region == null || !item.Region.IsInitialized()) continue;
                    if (string.Equals(item.Source, "未达到设定要求", StringComparison.OrdinalIgnoreCase))
                        AppendRegion(ref notMeet, item.Region);
                    else if (string.Equals(item.ClassName, "未分类", StringComparison.OrdinalIgnoreCase) || string.Equals(item.Source, "未分类", StringComparison.OrdinalIgnoreCase))
                        AppendRegion(ref unclassified, item.Region);
                    else
                        AppendRegion(ref classified, item.Region);
                }
            }

            Params.ho_ClassifiedRegion = classified;
            Params.ho_UnclassifiedRegion = unclassified;
            Params.ho_NotMeetRegion = notMeet;
        }

        /// <summary>合并一个结果 Region 到目标 Region。</summary>
        private static void AppendRegion(ref HObject target, HObject source)
        {
            if (source == null || source.IsInitialized() == false) return;
            if (target == null || !target.IsInitialized())
            {
                target = source.CopyObj(1, -1);
                return;
            }

            HObject merged = null;
            try
            {
                HOperatorSet.Union2(target, source, out merged);
                target.Dispose();
                target = merged;
                merged = null;
            }
            finally
            {
                merged?.Dispose();
            }
        }

        /// <summary>复制一个缺陷结果给 Params.NgResults。</summary>
        private static NgDefectResult CloneResult(NgDefectResult source)
        {
            return new NgDefectResult
            {
                Index = source.Index,
                ClassName = source.ClassName,
                Source = source.Source,
                HitRule = source.HitRule,
                ClassIndex = source.ClassIndex,
                Confidence = source.Confidence,
                Area = source.Area,
                Length = source.Length,
                Width = source.Width,
                Height = source.Height,
                Row = source.Row,
                Column = source.Column,
                MeanGray = source.MeanGray,
                Polarity = source.Polarity,
                Features = source.Features?.Clone(),
                Region = CopyHObject(source.Region),
                CropImage = CopyHObject(source.CropImage),
                DarkRegion = CopyHObject(source.DarkRegion),
                LightRegion = CopyHObject(source.LightRegion),
                InvalidRegion = CopyHObject(source.InvalidRegion),
                WidthPx = source.WidthPx,
                HeightPx = source.HeightPx,
                PixelToMmH = source.PixelToMmH,
                PixelToMmV = source.PixelToMmV,
                ReferenceGray = source.ReferenceGray
            };
        }

        /// <summary>复制一个可用 HObject；空对象返回 null。</summary>
        private static HObject CopyHObject(HObject source)
        {
            if (source == null || !source.IsInitialized()) return null;
            return source.CopyObj(1, -1);
        }

        /// <summary>确保 PluginParams 是本插件独立参数类型。</summary>
        private void EnsureTypedParams()
        {
            if (Params == null)
                PluginParams = new ParamsFastDefectCoat();
        }

        /// <summary>将运行结果发布到宿主流程输出参数。</summary>
        private void PublishResultParams()
        {
            GetResultParams(nameof(Params.NgResults), Params.NgResults);
            GetResultParams(nameof(Params.ho_DetectRegion), Params.ho_DetectRegion);
            GetResultParams(nameof(Params.ho_ResultRegion), Params.ho_ResultRegion);
            GetResultParams(nameof(Params.ho_ClassifiedRegion), Params.ho_ClassifiedRegion);
            GetResultParams(nameof(Params.ho_UnclassifiedRegion), Params.ho_UnclassifiedRegion);
            GetResultParams(nameof(Params.ho_NotMeetRegion), Params.ho_NotMeetRegion);
            GetResultParams(nameof(Params.ho_MaskRoiRegion), Params.ho_MaskRoiRegion);
            GetResultParams(nameof(Params.ho_PreprocessImage), Params.ho_PreprocessImage);
            GetResultParams(nameof(Params.ho_DarkRegion), Params.ho_DarkRegion);
            GetResultParams(nameof(Params.ho_LightRegion), Params.ho_LightRegion);
            GetResultParams("NgCount", Params.NgResults == null ? 0 : Params.NgResults.Count);
            GetResultParams("ElapsedMs", Params.m_fElapsedMs);
        }
    }
}
