using DefectRuleClassifier.Core.Models;
using Frame_Core.pluginParams;
using FrameCommunity.公共类;
using HalconDotNet;
using Plugin.BatchDefectCoat.Core.Visualization;
using Plugin.BatchDefectCoat.Views;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Plugin.BatchDefectCoat.Services
{
    /// <summary>
    /// 三维灰度分布统计窗的协调器：管理单例窗口、可见性、防抖异步刷新与窗口关闭拦截。
    /// 同一图像只做一次快照拷贝并在后台复用；ROI 变化时后台流式降采样，
    /// 新请求通过取消令牌与代际号让旧任务尽快停止并丢弃过期结果。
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
        private ParamsDefectCoat pendingParameters;
        /// <summary>最近一次请求刷新时的参数；窗口未显示时也保留，显示时用于补刷。</summary>
        private ParamsDefectCoat lastParameters;
        /// <summary>控制器维护的统计窗显示状态，不依赖 WPF Window.IsVisible 的首次显示时序。</summary>
        private bool isWindowShown;
        private bool disposed;
        private int refreshGeneration;
        private CancellationTokenSource inFlightCts;

        private ImageSnapshot cachedSnapshot;
        private GrayImagePlane cachedPlane;
        private HObject cachedPlaneImage;

        /// <summary>
        /// 创建控制器。visibilityChanged 用于窗口被用户关闭（隐藏）时通知 ViewModel 同步图标状态。
        /// </summary>
        public GraySurfaceController(Action<bool> visibilityChanged = null, Action<string> log = null)
        {
            this.visibilityChanged = visibilityChanged;
            this.log = log;
            uiDispatcher = Dispatcher.CurrentDispatcher;
            refreshTimer = new DispatcherTimer(DispatcherPriority.Background);
            refreshTimer.Interval = RefreshDebounce;
            refreshTimer.Tick += OnRefreshTimerTick;
        }

        /// <summary>记录宿主页面所在窗口，用于设置 Owner 与初始位置；窗口延迟到第一次显示时创建。</summary>
        public void AttachHostWindow(Window owner)
        {
            if (disposed) return;
            hostWindow = owner;
        }

        /// <summary>显示或隐藏统计窗；显示失败返回 false 并记录日志，供 ViewModel 回滚图标状态。</summary>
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
                // 首次 Show 后立即用最近参数补刷，不等调用方再次请求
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
                            window.ModeChanged -= OnWindowModeChanged;
                            window.DisplayOptionsChanged -= OnDisplayOptionsChanged;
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

        /// <summary>
        /// 请求刷新曲面。参数始终记录为最新值；窗口未显示时只缓存，窗口显示后立即补刷；
        /// 多次请求在防抖间隔内合并为最后一次。
        /// </summary>
        public void RequestRefresh(ParamsDefectCoat parameters)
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
            // 首次加载完成后补一次刷新，兜底窗口显示早期被合并/未启动的请求
            ScheduleRefresh();
        }

        /// <summary>隐藏并销毁统计窗，停止计时器与后台刷新；之后不再回调 ViewModel。</summary>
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
                window.ModeChanged -= OnWindowModeChanged;
                window.DisplayOptionsChanged -= OnDisplayOptionsChanged;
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
                // 窗口曾被关闭或上次 Show 失败，丢弃旧实例重新创建
                try
                {
                    window.Loaded -= OnWindowLoaded;
                    window.Closing -= OnWindowClosing;
                    window.ModeChanged -= OnWindowModeChanged;
                    window.DisplayOptionsChanged -= OnDisplayOptionsChanged;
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
                created.ModeChanged += OnWindowModeChanged;
                created.DisplayOptionsChanged += OnDisplayOptionsChanged;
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
            // 手动定位，默认靠宿主窗口右侧并下移，避免遮挡主图标题栏右上角图标
            try
            {
                Rect area;
                if (hostWindow != null && hostWindow.IsLoaded && hostWindow.ActualWidth > 0 && hostWindow.ActualHeight > 0)
                {
                    area = new Rect(hostWindow.Left, hostWindow.Top, hostWindow.ActualWidth, hostWindow.ActualHeight);
                }
                else
                {
                    area = SystemParameters.WorkArea;
                }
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

        private void OnWindowModeChanged(GraySurfaceViewMode mode)
        {
            if (disposed) return;
            CancelInFlight();
            refreshGeneration++;
            if (lastParameters != null) RequestRefresh(lastParameters);
        }

        private void OnDisplayOptionsChanged()
        {
            if (disposed) return;
            CancelInFlight();
            refreshGeneration++;
            if (lastParameters != null) RequestRefresh(lastParameters);
        }

        /// <summary>
        /// 按当前检测参数构造曲面阈值选项，分区切分与 HalconThresholdDefectDetector 保持同一规则；
        /// 仅当局部 ROI 检测开启时进入分区模式，否则使用全局阈值。
        /// </summary>
        public static GraySurfaceOptions BuildSurfaceOptions(ParamsDefectCoat parameters, bool useLocalBackgroundResidual)
        {
            GraySurfaceOptions options = new GraySurfaceOptions
            {
                ReferenceGray = parameters == null ? 128 : parameters.ReferenceGray,
                UpGrayOffset = parameters == null ? 35 : parameters.UpGrayOffset,
                DownGrayOffset = parameters == null ? 35 : parameters.DownGrayOffset,
                UseLocalBackgroundResidual = useLocalBackgroundResidual
            };
            if (parameters == null || parameters.DetectMode != DetectRangeMode.LocalRoi
                || !parameters.EnableLocalRoi || parameters.LocalRoi == null)
                return options;

            options.PartitionMode = true;
            CoatRoiParam totalRoi = parameters.LocalRoi;
            double row1 = Math.Min(totalRoi.Row1, totalRoi.Row2);
            double row2 = Math.Max(totalRoi.Row1, totalRoi.Row2);
            double col1 = Math.Min(totalRoi.Col1, totalRoi.Col2);
            double col2 = Math.Max(totalRoi.Col1, totalRoi.Col2);
            bool splitByWideSide = parameters.PartitionDirection == PartitionSplitDirection.WideSide;
            int partitionCount = Math.Max(1, parameters.PartitionCount);
            double totalLength = splitByWideSide ? Math.Max(1, col2 - col1) : Math.Max(1, row2 - row1);

            List<CoatPartitionParam> parts = new List<CoatPartitionParam>();
            for (int i = 0; i < partitionCount; i++)
            {
                CoatPartitionParam source = parameters.Partitions != null && i < parameters.Partitions.Count
                    && parameters.Partitions[i] != null
                    ? parameters.Partitions[i].Clone()
                    : CreateDefaultPartition(parameters, i + 1);
                parts.Add(source);
            }

            double fixedSum = 0;
            int autoCount = 0;
            foreach (CoatPartitionParam part in parts)
            {
                if (part.Length <= 0)
                    part.SetLengthFromSystem(totalLength / partitionCount);
                if (part.IsLengthFixed) fixedSum += Math.Max(0, part.Length);
                else autoCount++;
            }
            if (autoCount > 0)
            {
                double autoLength = Math.Max(1, (totalLength - fixedSum) / autoCount);
                foreach (CoatPartitionParam part in parts)
                    if (!part.IsLengthFixed) part.SetLengthFromSystem(autoLength);
            }

            double consumed = 0;
            foreach (CoatPartitionParam part in parts)
            {
                double segRow1 = row1;
                double segRow2 = row2;
                double segCol1 = col1;
                double segCol2 = col2;
                if (splitByWideSide)
                {
                    segCol1 = col1 + consumed;
                    segCol2 = Math.Min(col2, segCol1 + Math.Max(1, part.Length));
                }
                else
                {
                    segRow1 = row1 + consumed;
                    segRow2 = Math.Min(row2, segRow1 + Math.Max(1, part.Length));
                }
                consumed += part.Length;
                int r1 = RoundPixel(segRow1);
                int r2 = RoundPixel(segRow2);
                int c1 = RoundPixel(segCol1);
                int c2 = RoundPixel(segCol2);
                if (r1 > r2 || c1 > c2) continue;
                options.Segments.Add(new GrayThresholdSegment
                {
                    Row1 = r1,
                    Row2 = r2,
                    Col1 = c1,
                    Col2 = c2,
                    ReferenceGray = part.ReferenceGray,
                    UpGrayOffset = part.UpGrayOffset,
                    DownGrayOffset = part.DownGrayOffset,
                    Enabled = part.Enabled
                });
            }
            options.PartitionCount = parts.Count;
            return options;
        }

        private static CoatPartitionParam CreateDefaultPartition(ParamsDefectCoat parameters, int index)
        {
            return new CoatPartitionParam
            {
                Index = index,
                Name = "分区" + index,
                Enabled = true,
                ReferenceGray = parameters.ReferenceGray,
                UpGrayOffset = parameters.UpGrayOffset,
                DownGrayOffset = parameters.DownGrayOffset
            };
        }

        private static int RoundPixel(double value)
        {
            if (value <= int.MinValue) return int.MinValue + 1;
            if (value >= int.MaxValue) return int.MaxValue;
            return (int)Math.Round(value, MidpointRounding.AwayFromZero);
        }

        private static CoatRoiParam CopyRoi(CoatRoiParam roi)
        {
            if (roi == null) return null;
            return new CoatRoiParam
            {
                Row1 = roi.Row1,
                Col1 = roi.Col1,
                Row2 = roi.Row2,
                Col2 = roi.Col2,
                Enabled = roi.Enabled
            };
        }

        private static List<GraySurfaceDefect> CopyDefects(ParamsDefectCoat parameters)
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

        private void RefreshNow(ParamsDefectCoat parameters)
        {
            if (disposed || !isWindowShown || window == null) return;
            GraySurfaceViewMode mode = window.ViewMode;
            GraySurfaceOptions options = BuildSurfaceOptions(parameters, window.UseLocalBackgroundResidual);
            options.Algorithm = mode == GraySurfaceViewMode.Detection
                ? GraySurfaceAlgorithm.ThresholdExcess
                : GraySurfaceAlgorithm.FeatureMap;
            HObject sourceImage = mode == GraySurfaceViewMode.Detection
                ? (parameters == null ? null : parameters.ho_PreprocessImage)
                : (parameters == null ? null : parameters.ho_Image);
            if (parameters == null || !HasImage(sourceImage))
            {
                SafeShowMessage(mode == GraySurfaceViewMode.Detection
                    ? "检测模式: 请先执行检测生成预处理图"
                    : "当前无图像");
                return;
            }

            CoatRoiParam roiCopy;
            List<RoiRect> maskRects;
            List<GraySurfaceDefect> defects = mode == GraySurfaceViewMode.Detection ? CopyDefects(parameters) : null;
            ImageSnapshot lease;
            try
            {
                roiCopy = CopyRoi(parameters.LocalRoi);
                maskRects = BuildMaskRects(parameters);
                if (roiCopy == null)
                {
                    SafeShowMessage("检测ROI为空");
                    return;
                }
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
                    string error = null;
                    bool cancelled = false;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        bool featureMode = options.Algorithm == GraySurfaceAlgorithm.FeatureMap;
                        bool needResidual = !featureMode && options.UseLocalBackgroundResidual;
                        if (!HalconRoiGrayExtractor.TryExtract(taskImage, roiCopy, needResidual,
                            out GrayRoiSource source, out string extractError))
                        {
                            error = extractError;
                        }
                        else
                        {
                            token.ThrowIfCancellationRequested();
                            data = GraySurfaceNormalizer.Build(source, maskRects,
                                GraySurfaceNormalizer.DefaultMaxGridSize, options, token);
                            token.ThrowIfCancellationRequested();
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
                        lease.Release();
                    }

                    if (cancelled || token.IsCancellationRequested) return;
                    try
                    {
                        uiDispatcher.BeginInvoke(new Action(() =>
                            CompleteRefresh(generation, imageRef, reusePlane, planeSnapshot, newPlane, data, terrainTexture, mode, defects, error)));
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
            GraySurfaceViewMode mode, IList<GraySurfaceDefect> defects, string error)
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
                window.SetData(data, plane, terrainTexture, mode, defects);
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

        /// <summary>按 Params.EnableMaskRoi 与每个屏蔽 ROI 的 Enabled 构造有效屏蔽矩形。</summary>
        public static List<RoiRect> BuildMaskRects(ParamsDefectCoat parameters)
        {
            List<RoiRect> masks = new List<RoiRect>();
            if (parameters == null || !parameters.EnableMaskRoi || parameters.MaskRois == null)
                return masks;
            foreach (CoatRoiParam roi in parameters.MaskRois)
            {
                if (roi == null || !roi.Enabled) continue;
                masks.Add(new RoiRect(roi.Row1, roi.Col1, roi.Row2, roi.Col2));
            }
            return masks;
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
