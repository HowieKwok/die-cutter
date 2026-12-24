using DefectRuleClassifier.Core.Models;
using Frame_Core;
using Frame_Core.pluginParams;
using FrameCommunity.公共类;
using HalconDotNet;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Pipeline;
using Plugin.FastDefectCoat.Core.Rules;
using Plugin.FastDefectCoat.Core.Visualization;
using Plugin.FastDefectCoat.Services;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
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
        /// <summary>Fast 规则分类器。按 FastRuleConfig.NgTypes 做规则匹配与二次筛选。</summary>
        private readonly FastRuleClassifier featureRuleClassifier = new FastRuleClassifier();

        /// <summary>检测和分类调度主流程对象。</summary>
        private readonly DefectDetectPipeline pipeline;

        /// <summary>Fast 分类规则独立参数。主参数只保存 RuleConfigPath。</summary>
        private FastRuleConfig fastRuleConfig = new FastRuleConfig();

        /// <summary>运行期实际加载的分类规则路径；配置路径失效时为默认路径，但不回写 Params。</summary>
        private string runtimeRuleConfigPath = "";

        /// <summary>InitObj 是否已执行成功。</summary>
        private bool initialized;

        /// <summary>进程内一次性预热是否已完成，避免重复创建窗口时再次耗时。</summary>
        private static bool warmupCompleted;
        private static readonly object WarmupSync = new object();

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

        /// <summary>当前已加载的 Fast 特征分类规则参数。</summary>
        public FastRuleConfig FastRuleConfig => fastRuleConfig;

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
                FastRuleConfig loaded = FastRuleConfig.LoadOrDefault(rulePath);
                CopyFastRuleConfig(loaded, fastRuleConfig);
                fastRuleConfig.ConfigPath = rulePath;
                initialized = true;
                string ruleNote = string.IsNullOrWhiteSpace(rulePath) ? "默认内置" : rulePath;
                if (!string.IsNullOrWhiteSpace(Params.RuleConfigPath) &&
                    !string.Equals(Params.RuleConfigPath, rulePath, StringComparison.OrdinalIgnoreCase))
                    ruleNote += "（原路径失效，已回退默认）";
                InitMessage = "Fast分类规则参数=" + ruleNote;
                return fastRuleConfig != null;
            }
            catch (Exception ex)
            {
                initialized = false;
                fastRuleConfig = new FastRuleConfig();
                InitMessage = "InitObj初始化失败，已回退默认分类参数：" + ex.Message;
                return false;
            }
        }


        /// <summary>最近一次预热合成图产生的候选数，用于确认预热走到了候选构造与分类路径。</summary>
        public int WarmupCandidateCount { get; private set; }

        /// <summary>
        /// 进程内一次性检测预热：用合成缺陷图（灰度 + RGB）跑通检测、候选构造与分类路径，
        /// 把 JIT、原生线程池/内存缓冲和 HALCON 算子首次开销提前到页面打开阶段。
        /// 单张检测在 UI 线程执行，预热必须在同一线程调用，否则 [ThreadStatic]/thread_local 缓冲覆盖不到。
        /// </summary>
        public long Warmup()
        {
            lock (WarmupSync)
            {
                if (warmupCompleted) return 0;
                warmupCompleted = true;
            }
            Stopwatch watch = Stopwatch.StartNew();
            HObject grayImage = null;
            HObject rgbImage = null;
            try
            {
                const int size = GrayAnomalyEnhancer.WorkMaxSide;
                byte[] pixels = new byte[size * size];
                for (int i = 0; i < pixels.Length; i++) pixels[i] = 128;
                // 两个约 11% 面积的大块，保证 P5/P95 落在块内不被平坦/暗区保护清空，且三维检测能产出候选覆盖 AppendCandidates 与分类路径
                for (int r = 80; r < 200; r++)
                    for (int c = 40; c < 180; c++) pixels[r * size + c] = 240;
                for (int r = 190; r < 310; r++)
                    for (int c = 200; c < 340; c++) pixels[r * size + c] = 20;
                GCHandle handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                try
                {
                    IntPtr pointer = handle.AddrOfPinnedObject();
                    HOperatorSet.GenImage1(out grayImage, "byte", size, size, pointer);
                    HOperatorSet.GenImage3(out rgbImage, "byte", size, size, pointer, pointer, pointer);
                }
                finally
                {
                    handle.Free();
                }
                FastRuleConfig warmConfig = BuildWarmupConfig();
                WarmupDetect(grayImage, warmConfig);
                WarmupDetect(rgbImage, warmConfig);
            }
            catch
            {
                // 预热失败不能影响正常检测流程
            }
            finally
            {
                grayImage?.Dispose();
                rgbImage?.Dispose();
            }
            watch.Stop();
            return watch.ElapsedMilliseconds;
        }

        /// <summary>预热专用规则配置：沿用真实规则（只读），关闭数量限制；无规则时覆盖部分新特征提取路径。</summary>
        private FastRuleConfig BuildWarmupConfig()
        {
            FastRuleConfig config = new FastRuleConfig
            {
                EnableCandidateCountLimit = false,
                EnableMaxEnterClassifyLimit = false
            };
            if (fastRuleConfig != null && fastRuleConfig.NgTypes != null && fastRuleConfig.NgTypes.Count > 0)
            {
                foreach (FastNgTypeRule rule in fastRuleConfig.NgTypes)
                    if (rule != null) config.NgTypes.Add(rule);
                return config;
            }
            string[] keys =
            {
                FastFeatureCatalog.PeakHeight,
                FastFeatureCatalog.SignedPeak,
                FastFeatureCatalog.GrayContrast,
                FastFeatureCatalog.Convexity,
                FastFeatureCatalog.Lengthness
            };
            foreach (string key in keys)
            {
                FastNgTypeRule rule = new FastNgTypeRule { Name = "预热" };
                rule.Features.Add(new FastFeatureRule { FeatureKey = key, MinValue = double.MinValue, MaxValue = double.MaxValue });
                config.NgTypes.Add(rule);
            }
            return config;
        }

        private void WarmupDetect(HObject image, FastRuleConfig warmConfig)
        {
            if (image == null || !image.IsInitialized()) return;
            ParamsFastDefectCoat warmParams = new ParamsFastDefectCoat
            {
                ho_Image = image,
                DetectMode = DetectRangeMode.Global,
                EnableLocalRoi = false,
                EnableMaskRoi = false,
                EnablePositionFollow = false,
                PixelToMmH = 1,
                PixelToMmV = 1,
                HillGridSize = GraySurfaceNormalizer.DefaultMaxGridSize,
                ObviousnessThreshold = GrayHillDetectionParams.DefaultObviousnessThreshold,
                RoiBrightnessGray = GrayAnomalyEnhancer.DefaultRoiBrightnessGray,
                EnableFeatureRuleClassify = true
            };
            DefectDetectRunResult result = null;
            try
            {
                result = pipeline.Run(warmParams, warmConfig);
                if (result != null && result.DetectResult != null)
                    WarmupCandidateCount = result.DetectResult.CandidateCount;
            }
            finally
            {
                result?.Dispose();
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
                LastRunResult = pipeline.Run(Params, fastRuleConfig);
                ApplyOutputsToParams(LastRunResult);

                bool success = LastRunResult.DetectResult.Success;
                Params.m_bRunSuccess = success;
                string runMessage = LastRunResult.DetectResult.Message;
                if (success && Params.NgResults != null && Params.NgResults.Count > 0)
                    runMessage = BuildDefectStatusMessage(Params.NgResults);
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
            double maxScore = double.NaN;
            if (results != null)
            {
                foreach (NgDefectResult item in results)
                {
                    if (item == null) continue;
                    hasAny = true;
                    if (!double.IsNaN(item.Score) && !double.IsInfinity(item.Score)
                        && (double.IsNaN(maxScore) || item.Score > maxScore))
                        maxScore = item.Score;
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
            string text = classNames.Count == 0 ? "未分类缺陷" : string.Join("、", classNames);
            if (!double.IsNaN(maxScore))
                text += string.Format(CultureInfo.InvariantCulture, "（最高分{0}）", GrayHillDetectionParams.FormatCandidateScore(maxScore));
            return text;
        }

        /// <summary>对最近一次检测候选重新执行特征值规则分类，不重新跑图像检测。</summary>
        public IList<NgDefectResult> ClassifyLastResult()
        {
            if (LastRunResult == null || LastRunResult.DetectResult == null)
                return new List<NgDefectResult>();
            return pipeline.Classify(Params, LastRunResult.DetectResult, fastRuleConfig,
                Params.ho_PreprocessImage ?? Params.ho_Image);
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
            fastRuleConfig.ConfigPath = runtimeRuleConfigPath;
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
                loaded.MigrateLegacyScoreCurve();
                return true;
            }
            catch (Exception ex)
            {
                loaded = null;
                error = ex.Message;
                return false;
            }
        }

        /// <summary>拷贝 Fast 规则配置到目标对象，不替换 target 引用。</summary>
        private static void CopyFastRuleConfig(FastRuleConfig source, FastRuleConfig target)
        {
            FastRuleConfig.CopyTo(source, target);
        }

        /// <summary>将 Pipeline 输出复制回 ParamsFastDefectCoat。</summary>
        private void ApplyOutputsToParams(DefectDetectRunResult runResult)
        {
            if (runResult == null || runResult.DetectResult == null) return;
            DefectDetectResult detect = runResult.DetectResult;
            Params.EffectiveRoiBrightnessGray = detect.RoiBrightnessGray > 0
                ? detect.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
            Params.PreprocessInfo = detect.PreprocessInfo ?? "预处理：--";
            // 输出 HObject 与结果对象所有权直接移交参数层，避免整幅图/候选 Region 二次复制
            Params.ho_PreprocessImage = detect.PreprocessImage;
            detect.PreprocessImage = null;
            Params.ho_DarkRegion = detect.DarkRegion;
            detect.DarkRegion = null;
            Params.ho_LightRegion = detect.LightRegion;
            detect.LightRegion = null;
            Params.ho_DetectRegion = detect.RoiRegion;
            detect.RoiRegion = null;
            Params.ho_MaskRoiRegion = detect.MaskRoiRegion;
            detect.MaskRoiRegion = null;
            Params.ho_ResultRegion = detect.ResultRegion;
            detect.ResultRegion = null;

            if (runResult.Results != null)
            {
                foreach (NgDefectResult item in runResult.Results)
                    Params.NgResults.Add(item);
                runResult.Results.Clear();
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

        /// <summary>按分类状态构造已分类/未分类/未达要求显示区域（同类候选先收集再一次 union1，避免逐候选 Union2）。</summary>
        private void BuildClassifiedDisplayRegions(IEnumerable<NgDefectResult> results)
        {
            List<HObject> classifiedParts = null;
            List<HObject> unclassifiedParts = null;
            List<HObject> notMeetParts = null;
            if (results != null)
            {
                foreach (NgDefectResult item in results)
                {
                    if (item == null || item.Region == null || !item.Region.IsInitialized()) continue;
                    if (string.Equals(item.Source, "未达到设定要求", StringComparison.OrdinalIgnoreCase))
                        (notMeetParts ?? (notMeetParts = new List<HObject>())).Add(item.Region);
                    else if (string.Equals(item.ClassName, "未分类", StringComparison.OrdinalIgnoreCase) || string.Equals(item.Source, "未分类", StringComparison.OrdinalIgnoreCase))
                        (unclassifiedParts ?? (unclassifiedParts = new List<HObject>())).Add(item.Region);
                    else
                        (classifiedParts ?? (classifiedParts = new List<HObject>())).Add(item.Region);
                }
            }

            Params.ho_ClassifiedRegion = UnionParts(classifiedParts);
            Params.ho_UnclassifiedRegion = UnionParts(unclassifiedParts);
            Params.ho_NotMeetRegion = UnionParts(notMeetParts);
        }

        /// <summary>将多个结果 Region 一次 union1 合并；空列表返回 null。</summary>
        private static HObject UnionParts(List<HObject> parts)
        {
            if (parts == null || parts.Count == 0) return null;
            if (parts.Count == 1) return parts[0].CopyObj(1, -1);
            HObject tuple = null;
            HObject union = null;
            try
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    HObject part = parts[i];
                    if (part == null || !part.IsInitialized()) continue;
                    if (tuple == null)
                    {
                        tuple = part.CopyObj(1, -1);
                    }
                    else
                    {
                        HObject merged;
                        HOperatorSet.ConcatObj(tuple, part, out merged);
                        tuple.Dispose();
                        tuple = merged;
                    }
                }
                if (tuple == null) return null;
                HOperatorSet.Union1(tuple, out union);
                return union;
            }
            finally
            {
                tuple?.Dispose();
            }
        }

        /// <summary>复制一个缺陷结果给 Params.NgResults（保留兼容入口）。</summary>
        private static NgDefectResult CloneResult(NgDefectResult source)
        {
            NgDefectResult clone = new NgDefectResult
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
                Score = source.Score,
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
            ResultBrightnessContext.Copy(source, clone);
            return clone;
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
            Params.MigrateLegacyScoreCurve();
            if (Params.AdvancedDetection == null)
                Params.AdvancedDetection = new AdvancedDetectionParams();
            else
                Params.AdvancedDetection.Normalize();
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
