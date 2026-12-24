using DefectRuleClassifier.Core.Models;
using Frame_Core.pluginParams;
using HalconDotNet;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Pipeline;
using Plugin.FastDefectCoat.Core.Visualization;
using Plugin.FastDefectCoat.Models;
using Plugin.FastDefectCoat.Views;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Plugin.FastDefectCoat.Services
{
    /// <summary>
    /// 三维灰度分布统计窗的协调器：管理单例窗口、可见性、防抖异步刷新与窗口关闭拦截。
    /// 统计图参数统一从主界面 ParamsFastDefectCoat 读取；窗口只负责显示。
    /// 不持有外部 HObject 的所有权。
    /// </summary>
    public sealed class GraySurfaceController : IDisposable
    {
        /// <summary>刷新防抖间隔，合并同一轮参数/换图触发的多次请求。</summary>
        private static readonly TimeSpan RefreshDebounce = TimeSpan.FromMilliseconds(120);

        /// <summary>带引用计数的图像快照：控制器缓存持有一份引用，后台任务各自持有一份引用。</summary>
        private sealed class ImageSnapshot
        {
            public readonly HObject Image;
            public readonly HObject SourceRef;
            private int refCount = 1;

            public ImageSnapshot(HObject image, HObject sourceRef)
            {
                Image = image;
                SourceRef = sourceRef;
            }

            public void AddRef()
            {
                Interlocked.Increment(ref refCount);
            }

            public void Release()
            {
                if (Interlocked.Decrement(ref refCount) != 0) return;
                try { Image?.Dispose(); }
                catch { }
            }
        }

        private readonly DispatcherTimer refreshTimer;
        private readonly Dispatcher uiDispatcher;
        private readonly Action<bool> visibilityChanged;
        private readonly Action<string> log;

        private GraySurfaceWindow window;
        private Window hostWindow;
        private ParamsFastDefectCoat pendingParameters;
        /// <summary>最近一次请求刷新时的参数；窗口未显示时也保留，显示时用于补刷。</summary>
        private ParamsFastDefectCoat lastParameters;
        /// <summary>控制器维护的统计窗显示状态，不依赖 WPF Window.IsVisible 的首次显示时序。</summary>
        private bool isWindowShown;
        private bool disposed;
        private int refreshGeneration;
        private CancellationTokenSource inFlightCts;

        private ImageSnapshot cachedSnapshot;
        private GrayImagePlane cachedPlane;
        private HObject cachedPlaneImage;
        private bool parallelConfigLogged;

        public GraySurfaceController(Action<bool> visibilityChanged = null, Action<string> log = null)
        {
            this.visibilityChanged = visibilityChanged;
            this.log = log;
            uiDispatcher = Dispatcher.CurrentDispatcher;
            refreshTimer = new DispatcherTimer(DispatcherPriority.Background);
            refreshTimer.Interval = RefreshDebounce;
            refreshTimer.Tick += OnRefreshTimerTick;
        }

        /// <summary>记录宿主页面所在窗口，用于设置 Owner 与初始位置。</summary>
        public void AttachHostWindow(Window owner)
        {
            if (disposed) return;
            hostWindow = owner;
        }

        /// <summary>显示或隐藏统计窗；显示失败返回 false 并记录日志。</summary>
        public bool SetVisible(bool visible)
        {
            if (disposed) return false;
            if (!visible)
            {
                HideWindow(false);
                return true;
            }

            try
            {
                GraySurfaceWindow target = EnsureWindow();
                if (target == null) return false;
                isWindowShown = true;
                if (!target.IsVisible)
                    target.Show();
                target.Activate();
                ScheduleRefresh();
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke("显示三维灰度分布窗口失败：" + ex.Message);
                isWindowShown = false;
                if (window != null)
                {
                    if (!window.IsLoaded)
                    {
                        try
                        {
                            window.Loaded -= OnWindowLoaded;
                            window.Closing -= OnWindowClosing;
                            window.Close();
                        }
                        catch { }
                        window = null;
                    }
                    else if (window.IsVisible)
                    {
                        HideWindow(false);
                    }
                }
                return false;
            }
        }

        /// <summary>请求刷新曲面。参数始终记录为最新值；窗口未显示时缓存，显示后立即补刷。</summary>
        public void RequestRefresh(ParamsFastDefectCoat parameters)
        {
            if (disposed || parameters == null) return;
            lastParameters = parameters;
            if (!isWindowShown) return;
            ScheduleRefresh();
        }

        private void ScheduleRefresh()
        {
            if (disposed || !isWindowShown || lastParameters == null) return;
            pendingParameters = lastParameters;
            refreshTimer.Stop();
            refreshTimer.Start();
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            if (disposed || !isWindowShown) return;
            ScheduleRefresh();
        }

        /// <summary>隐藏并销毁统计窗，停止计时器与后台刷新。</summary>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            isWindowShown = false;
            refreshGeneration++;
            CancelInFlight();
            refreshTimer.Stop();
            refreshTimer.Tick -= OnRefreshTimerTick;
            pendingParameters = null;
            lastParameters = null;
            ClearPlaneCache();
            ReleaseSnapshotCache();
            if (window != null)
            {
                window.Loaded -= OnWindowLoaded;
                window.Closing -= OnWindowClosing;
                try { window.Close(); }
                catch (Exception ex) { log?.Invoke("关闭三维统计窗失败：" + ex.Message); }
                window = null;
            }
            hostWindow = null;
        }

        private GraySurfaceWindow EnsureWindow()
        {
            if (window != null && window.IsLoaded) return window;
            if (window != null)
            {
                try
                {
                    window.Loaded -= OnWindowLoaded;
                    window.Closing -= OnWindowClosing;
                }
                catch { }
                window = null;
            }
            try
            {
                GraySurfaceWindow created = new GraySurfaceWindow();
                if (hostWindow != null && hostWindow.IsLoaded && !ReferenceEquals(hostWindow, created))
                {
                    try { created.Owner = hostWindow; }
                    catch (Exception ex) { log?.Invoke("设置三维统计窗Owner失败：" + ex.Message); }
                }
                PositionWindow(created);
                created.Loaded += OnWindowLoaded;
                created.Closing += OnWindowClosing;
                window = created;
                return window;
            }
            catch (Exception ex)
            {
                log?.Invoke("创建三维灰度分布窗口失败：" + ex.Message);
                return null;
            }
        }

        private void PositionWindow(GraySurfaceWindow target)
        {
            try
            {
                Rect area;
                if (hostWindow != null && hostWindow.IsLoaded && hostWindow.ActualWidth > 0 && hostWindow.ActualHeight > 0)
                    area = new Rect(hostWindow.Left, hostWindow.Top, hostWindow.ActualWidth, hostWindow.ActualHeight);
                else
                    area = SystemParameters.WorkArea;
                double left = area.Right - target.Width - 40;
                if (left < area.Left + 20) left = area.Left + (area.Width - target.Width) / 2.0;
                double top = area.Top + Math.Max(90, (area.Height - target.Height) * 0.35);
                if (top + target.Height > area.Bottom - 20)
                    top = Math.Max(area.Top + 20, area.Bottom - target.Height - 20);
                target.Left = left;
                target.Top = top;
            }
            catch (Exception ex)
            {
                log?.Invoke("定位三维统计窗失败：" + ex.Message);
            }
        }

        private void HideWindow(bool notify)
        {
            isWindowShown = false;
            CancelInFlight();
            refreshGeneration++;
            pendingParameters = null;
            ClearPlaneCache();
            ReleaseSnapshotCache();
            if (window != null)
            {
                try
                {
                    window.Hide();
                    window.ReleaseData();
                }
                catch (Exception ex) { log?.Invoke("隐藏三维统计窗失败：" + ex.Message); }
            }
            if (notify)
                visibilityChanged?.Invoke(false);
        }

        private void ClearPlaneCache()
        {
            cachedPlane = null;
            cachedPlaneImage = null;
        }

        private void ReleaseSnapshotCache()
        {
            ImageSnapshot snapshot = cachedSnapshot;
            cachedSnapshot = null;
            snapshot?.Release();
        }

        private void CancelInFlight()
        {
            CancellationTokenSource cts = inFlightCts;
            if (cts == null) return;
            try { cts.Cancel(); }
            catch { }
        }

        private void OnWindowClosing(object sender, CancelEventArgs e)
        {
            if (disposed) return;
            // 点击窗口关闭按钮等同隐藏，保留窗口实例和相机姿态，下次点击图标复用
            e.Cancel = true;
            HideWindow(true);
        }

        private void OnRefreshTimerTick(object sender, EventArgs e)
        {
            refreshTimer.Stop();
            if (disposed || !isWindowShown) return;
            RefreshNow(pendingParameters ?? lastParameters);
        }

        private static CoatRoiParam CopyRoi(CoatRoiParam roi)
        {
            if (roi == null) return null;
            return new CoatRoiParam
            {
                Index = roi.Index,
                Name = roi.Name,
                Row1 = roi.Row1,
                Col1 = roi.Col1,
                Row2 = roi.Row2,
                Col2 = roi.Col2,
                Enabled = roi.Enabled
            };
        }

        private static DefectDetectRequest SnapshotRequest(ParamsFastDefectCoat parameters)
        {
            DefectDetectRequest request = DefectDetectPipeline.CreateDetectRequest(parameters, null);
            request.Image = null;
            request.LocalRoi = CopyRoi(parameters.LocalRoi);
            List<CoatRoiParam> maskCopies = new List<CoatRoiParam>();
            if (parameters.MaskRois != null)
            {
                foreach (CoatRoiParam item in parameters.MaskRois)
                    if (item != null) maskCopies.Add(CopyRoi(item));
            }
            request.MaskRois = maskCopies;
            return request;
        }

        private static List<GraySurfaceDefect> CopyDefects(ParamsFastDefectCoat parameters)
        {
            List<GraySurfaceDefect> list = new List<GraySurfaceDefect>();
            if (parameters == null || parameters.NgResults == null) return list;
            foreach (NgDefectResult item in parameters.NgResults)
            {
                if (item == null) continue;
                list.Add(new GraySurfaceDefect
                {
                    Index = item.Index,
                    ClassName = item.ClassName,
                    Polarity = item.Polarity,
                    Row = item.Row,
                    Column = item.Column,
                    WidthPx = item.WidthPx,
                    HeightPx = item.HeightPx
                });
            }
            return list;
        }

        private void RefreshNow(ParamsFastDefectCoat parameters)
        {
            if (disposed || !isWindowShown || window == null) return;
            if (!parallelConfigLogged)
            {
                parallelConfigLogged = true;
                log?.Invoke("三维灰度统计图并行配置：CPU 逻辑核 " + Environment.ProcessorCount
                    + "，并行度上限 " + ParallelWork.MaxDegree);
            }
            HObject sourceImage = parameters == null ? null : parameters.ho_Image;
            if (parameters == null || !HasImage(sourceImage))
            {
                SafeShowMessage("当前无图像");
                return;
            }

            DefectDetectRequest request = SnapshotRequest(parameters);
            List<GraySurfaceDefect> defects = CopyDefects(parameters);
            ImageSnapshot lease;
            try
            {
                // 仅当图像变化时才在 UI 线程做一次快照拷贝；同一图像下的 ROI/屏蔽参数刷新复用快照
                if (cachedSnapshot == null || !ReferenceEquals(cachedSnapshot.SourceRef, sourceImage))
                {
                    HObject cloned = sourceImage.CopyObj(1, -1);
                    ReleaseSnapshotCache();
                    cachedSnapshot = new ImageSnapshot(cloned, sourceImage);
                    ClearPlaneCache();
                }
                lease = cachedSnapshot;
                lease.AddRef();
            }
            catch (Exception ex)
            {
                log?.Invoke("准备三维灰度图数据失败：" + ex.Message);
                SafeShowMessage("读取图像失败");
                return;
            }

            HObject imageRef = sourceImage;
            bool reusePlane = cachedPlane != null && ReferenceEquals(cachedPlaneImage, imageRef);
            GrayImagePlane planeSnapshot = cachedPlane;
            CancelInFlight();
            CancellationTokenSource cts = new CancellationTokenSource();
            inFlightCts = cts;
            CancellationToken token = cts.Token;
            int generation = ++refreshGeneration;
            try
            {
                Task.Run(() =>
                {
                    HObject taskImage = lease.Image;
                    GraySurfaceData data = null;
                    GrayImagePlane newPlane = null;
                    BitmapSource terrainTexture = null;
                    GrayHillDefectResult hillDefects = null;
                    string error = null;
                    bool cancelled = false;
                    GrayHillInputPlan plan = null;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (!GrayHillInputPlanner.TryBuild(taskImage, request, out plan, out string planError))
                        {
                            error = planError;
                        }
                        else if (!HalconRoiGrayExtractor.TryExtract(taskImage, plan.CropRoi,
                            out GrayRoiSource source, out string extractError))
                        {
                            error = extractError;
                        }
                        else
                        {
                            token.ThrowIfCancellationRequested();
                            source = GrayHillInputPlanner.ApplyPixelValidityMask(source, request, plan);
                            int gridSize = GrayHillDetectionParams.NormalizeGridSize(request.HillGridSize);
                            AdvancedDetectionParams advanced = request.Advanced ?? AdvancedDetectionParams.CreateDefault();
                            GrayHillDefectOptions hillOptions = GrayHillDetectionParams.BuildOptions(advanced);
                            data = GraySurfaceNormalizer.Build(source, plan.MaskRects, gridSize, token,
                                GrayFeatureEnhancer.DefaultContrast, request.RoiBrightnessGray,
                                false, true, request.UseNoiseThresholdScale,
                                advanced.NoiseReferenceSigma, GrayAnomalyEnhancer.RoiNoiseCalibrationBandRatio,
                                advanced.CreateProfileChannelOptions(), advanced.WeakSpotPeakThreshold,
                                advanced.CreateUnifiedScaleSpaceOptions());
                            token.ThrowIfCancellationRequested();
                            if (data != null && !data.IsEmpty)
                            {
                                hillDefects = GrayHillDefectAnalyzer.Detect(data, hillOptions, token);
                                token.ThrowIfCancellationRequested();
                            }
                            if (data != null && !data.IsEmpty && !data.IsFlat)
                                terrainTexture = TerrainTextureBuilder.Build(data, token);
                            token.ThrowIfCancellationRequested();
                            if (!reusePlane)
                            {
                                if (!HalconRoiGrayExtractor.TryCreatePlaneImage(taskImage, out newPlane, out string planeError))
                                    error = planeError;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                    }
                    catch (Exception ex)
                    {
                        error = "生成三维灰度图异常：" + ex.Message;
                    }
                    finally
                    {
                        plan?.Dispose();
                        lease.Release();
                    }

                    if (cancelled || token.IsCancellationRequested) return;
                    try
                    {
                        uiDispatcher.BeginInvoke(new Action(() =>
                            CompleteRefresh(generation, imageRef, reusePlane, planeSnapshot, newPlane, data, terrainTexture, defects, hillDefects, error)));
                    }
                    catch
                    {
                    }
                });
            }
            catch (Exception ex)
            {
                lease.Release();
                log?.Invoke("启动三维灰度图刷新失败：" + ex.Message);
                SafeShowMessage("生成三维灰度图失败");
            }
        }

        private void CompleteRefresh(int generation, HObject imageRef, bool reusePlane,
            GrayImagePlane cachedSnapshot, GrayImagePlane newPlane, GraySurfaceData data, BitmapSource terrainTexture,
            IList<GraySurfaceDefect> defects, GrayHillDefectResult hillDefects, string error)
        {
            if (disposed || generation != refreshGeneration) return;
            if (!isWindowShown || window == null) return;
            if (!string.IsNullOrEmpty(error))
            {
                SafeShowMessage(error);
                return;
            }
            if (data == null)
            {
                SafeShowMessage("生成三维灰度图失败");
                return;
            }
            GrayImagePlane plane = reusePlane ? cachedSnapshot : newPlane;
            if (plane == null)
            {
                SafeShowMessage("读取原图失败");
                return;
            }
            if (!reusePlane)
            {
                cachedPlane = newPlane;
                cachedPlaneImage = imageRef;
            }
            try
            {
                window.SetData(data, plane, terrainTexture, defects, hillDefects);
            }
            catch (Exception ex)
            {
                log?.Invoke("显示三维灰度图失败：" + ex.Message);
                SafeShowMessage("显示三维灰度图失败");
                return;
            }
            if (data.IsEmpty)
                log?.Invoke("三维灰度图：ROI 无有效像素或全部被屏蔽。");
        }

        private void SafeShowMessage(string message)
        {
            try
            {
                if (window != null && window.IsVisible)
                    window.ShowMessage(message);
            }
            catch (Exception ex)
            {
                log?.Invoke("显示三维统计窗提示失败：" + ex.Message);
            }
        }

        private static bool HasImage(HObject image)
        {
            if (image == null || !image.IsInitialized()) return false;
            try
            {
                HOperatorSet.CountObj(image, out HTuple count);
                return count.I > 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
