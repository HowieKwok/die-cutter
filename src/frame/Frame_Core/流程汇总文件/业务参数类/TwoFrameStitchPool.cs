using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using HalconDotNet;
using LogTool;

namespace Frame_Core.业务参数类
{
    /// <summary>
    /// 两帧拼图租约池：预分配非托管缓存，逐帧 memcpy，GenImage1Extern 零拷贝导出。
    /// 导出图由显示/存图管线释放时，HALCON 通过 ClearProc 回调归还缓存块。
    /// 块数在首次建池时读取相机配置；0=关闭，调用方回退到 ConcatObj+TileImagesOffset。
    /// </summary>
    internal sealed class TwoFrameStitchPool : IDisposable
    {
        private const int MaxPoolCount = 4;
        private const int LeaseTimeoutMs = 10000;
        private const int WarnIntervalMs = 30000;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ClearProcCallback(IntPtr pixelPointer);

        // 静态委托与函数指针必须进程级存活：HALCON 可能在图像释放时回调。
        private static readonly ClearProcCallback ClearProcDelegate = OnImageReleased;
        private static readonly IntPtr ClearProcPointer = Marshal.GetFunctionPointerForDelegate(ClearProcDelegate);
        private static readonly ConcurrentDictionary<IntPtr, TwoFrameStitchPool> Owners =
            new ConcurrentDictionary<IntPtr, TwoFrameStitchPool>();

        // ClearProc 自检探针：独立 4 字节缓冲，不参与池块状态。
        private static readonly IntPtr ProbeBuffer = Marshal.AllocHGlobal(4);
        private static readonly object ProbeLock = new object();
        private static int _probeState; // 0=未验证 1=通过 -1=失败
        private static volatile bool _disabled;

        private sealed class Block
        {
            public IntPtr Buffer;
            public long Size;
            public int Width;
            public int CapacityHeight;
            public bool Leased;
            public DateTime LeasedSince;
        }

        private readonly object _sync = new object();
        private readonly int _camID;
        private Block[] _blocks;
        private bool _retired;
        private bool _disposed;
        private DateTime _lastWarnTime = DateTime.MinValue;
        private DateTime _lastLeaseTimeoutLog = DateTime.MinValue;

        public TwoFrameStitchPool(int camID)
        {
            _camID = camID;
        }

        public bool IsRetired
        {
            get { lock (_sync) return _retired; }
        }

        public bool IsDisabled
        {
            get { return _disabled; }
        }

        /// <summary>
        /// 尝试拼两帧并返回外部图；不支持、池满或任何失败返回 null，由调用方回退旧算子路径。
        /// 成功返回的 HObject 由调用方移交给显示/存图管线，禁止业务代码提前 Dispose。
        /// </summary>
        public HObject TryStitch(HObject top, HObject bottom)
        {
            if (top == null || bottom == null || _disabled) return null;

            IntPtr topPtr, bottomPtr;
            int width, topHeight, bottomWidth, bottomHeight;
            if (!TryGetBytePointer(top, out topPtr, out width, out topHeight)) return null;
            if (!TryGetBytePointer(bottom, out bottomPtr, out bottomWidth, out bottomHeight)) return null;
            if (bottomWidth != width)
            {
                WarnRateLimited("两帧宽度不一致");
                return null;
            }

            int totalHeight = topHeight + bottomHeight;
            if (totalHeight <= 0) return null;

            Block block;
            lock (_sync)
            {
                if (_retired) return null;
                if (_blocks == null)
                {
                    int count = ClampCount(Service_Camera.GetCam_StitchPoolCount(_camID));
                    if (count <= 0) return null;
                    // 只按实测帧高预留，避免配置高度与实际不一致时放大内存。
                    int capH = Math.Max(totalHeight, 2 * Math.Max(topHeight, bottomHeight));
                    if (!BuildLocked(count, width, capH)) return null;
                }
                else if (_blocks[0].Width != width || totalHeight > _blocks[0].CapacityHeight)
                {
                    if (HasLeasesLocked())
                    {
                        WarnRateLimited("尺寸变化但仍有租约");
                        return null;
                    }
                    int count = _blocks.Length;
                    int capH = Math.Max(totalHeight, 2 * Math.Max(topHeight, bottomHeight));
                    if (!BuildLocked(count, width, capH)) return null;
                }

                block = null;
                for (int i = 0; i < _blocks.Length; i++)
                {
                    if (_blocks[i].Leased) continue;
                    block = _blocks[i];
                    block.Leased = true;
                    block.LeasedSince = DateTime.UtcNow;
                    break;
                }
                if (block == null)
                {
                    WarnRateLimited("池满");
                    return null;
                }
                CheckLeaseTimeoutsLocked();
            }

            HObject image = null;
            try
            {
                unsafe
                {
                    byte* destination = (byte*)block.Buffer.ToPointer();
                    Buffer.MemoryCopy(topPtr.ToPointer(), destination, block.Size, (long)width * topHeight);
                    Buffer.MemoryCopy(bottomPtr.ToPointer(), destination + (long)topHeight * width,
                        block.Size - (long)topHeight * width, (long)width * bottomHeight);
                }
                // 只引用 validHeight 行；height 用实际总高，不用预留高度。
                HOperatorSet.GenImage1Extern(out image, "byte", width, totalHeight, block.Buffer, new HTuple(ClearProcPointer));
                return image;
            }
            catch (OutOfMemoryException)
            {
                ReleaseBlock(block);
                throw;
            }
            catch (Exception ex)
            {
                ReleaseBlock(block);
                AppLog.Error("两帧拼图导出失败：相机=" + _camID + "，块=" + block.Buffer + "，" + ex);
                return null;
            }
        }

        private static long _lastTimingLogTicks;

        /// <summary>两帧拼图耗时诊断：全局每 10 秒最多一条，区分池/回退路径。</summary>
        public static void LogTiming(int camID, double elapsedMs, bool pooled)
        {
            long now = DateTime.UtcNow.Ticks;
            long last = Interlocked.Read(ref _lastTimingLogTicks);
            if (last != 0 && (now - last) / TimeSpan.TicksPerSecond < 10) return;
            if (Interlocked.CompareExchange(ref _lastTimingLogTicks, now, last) != last) return;
            AppLog.Debug("两帧拼图耗时：相机=" + camID + "，路径=" + (pooled ? "池" : "回退") +
                "，耗时=" + elapsedMs.ToString("0.00") + "ms");
        }

        /// <summary>未投递的池图必须在这里归还；已投递则交给显示/存图管线，不补 Dispose。</summary>
        internal static void ReleaseUndeliveredStitchImage(HObject image, bool delivered)
        {
            if (image == null || delivered) return;
            try { image.DisposeEx(); }
            catch { }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _retired = true;

                int leased = LeaseCountLocked();
                if (leased > 0)
                {
                    // 退休池不会再被 TryStitch 检查：只有超过租约阈值的块才是异常，
                    // 正常在途保存（DisposeQueue 还会保留最新一张）用 Debug 记录，避免每次换卷刷 Error。
                    DateTime now = DateTime.UtcNow;
                    int stale = 0;
                    if (_blocks != null)
                    {
                        for (int i = 0; i < _blocks.Length; i++)
                        {
                            Block block = _blocks[i];
                            if (block != null && block.Leased && (now - block.LeasedSince).TotalMilliseconds > LeaseTimeoutMs) stale++;
                        }
                    }
                    string message = "两帧拼图池退休时仍有 " + leased + " 个租约未归还：相机=" + _camID +
                        "，块数=" + (_blocks == null ? 0 : _blocks.Length) + "；等待显示/存图管线释放。";
                    if (stale > 0) AppLog.Error(message);
                    else AppLog.Debug(message);
                }
                else
                {
                    FreeBlocksLocked();
                }
            }
        }

        private static void OnImageReleased(IntPtr pixelPointer)
        {
            try
            {
                if (pixelPointer == ProbeBuffer)
                {
                    Interlocked.Exchange(ref _probeState, 1);
                    return;
                }

                TwoFrameStitchPool pool;
                if (Owners.TryGetValue(pixelPointer, out pool))
                {
                    pool.ReleasePointer(pixelPointer);
                }
            }
            catch
            {
                // 回调线程不能把异常抛回 HALCON。
            }
        }

        private void ReleasePointer(IntPtr pixelPointer)
        {
            lock (_sync)
            {
                if (_blocks == null) return;
                for (int i = 0; i < _blocks.Length; i++)
                {
                    Block block = _blocks[i];
                    if (block.Buffer != pixelPointer) continue;
                    block.Leased = false;
                    block.LeasedSince = DateTime.MinValue;
                    if (_retired && !HasLeasesLocked()) FreeBlocksLocked();
                    return;
                }
            }
        }

        private void ReleaseBlock(Block block)
        {
            lock (_sync)
            {
                if (block == null) return;
                block.Leased = false;
                block.LeasedSince = DateTime.MinValue;
                if (_retired && !HasLeasesLocked()) FreeBlocksLocked();
            }
        }

        private bool BuildLocked(int count, int width, int capacityHeight)
        {
            if (!EnsureClearProc()) return false;

            FreeBlocksLocked();

            long bytes = checked((long)width * capacityHeight);
            Block[] blocks = new Block[count];
            int built = 0;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    IntPtr buffer = Marshal.AllocHGlobal(new IntPtr(bytes));
                    // 预触碰整块页，避免首片拼图触发大量缺页尖峰。
                    for (long offset = 0; offset < bytes; offset += 4096)
                    {
                        Marshal.WriteByte(new IntPtr(buffer.ToInt64() + offset), 0);
                    }

                    Block block = new Block
                    {
                        Buffer = buffer,
                        Size = bytes,
                        Width = width,
                        CapacityHeight = capacityHeight
                    };
                    Owners[buffer] = this;
                    blocks[i] = block;
                    built++;
                }

                _blocks = blocks;
                AppLog.Info("两帧拼图池就绪：相机=" + _camID + "，块数=" + count + "，宽=" + width +
                    "，预留高=" + capacityHeight + "，单块=" + (bytes / 1048576.0).ToString("0.0") + "MB");
                return true;
            }
            catch (OutOfMemoryException)
            {
                FreeBuiltBlocks(blocks, built);
                _blocks = null;
                _disabled = true;
                AppLog.Error("两帧拼图池分配失败(OOM)：相机=" + _camID + "，块数=" + count +
                    "，单块=" + (bytes / 1048576.0).ToString("0.0") + "MB");
                throw;
            }
            catch (Exception ex)
            {
                FreeBuiltBlocks(blocks, built);
                _blocks = null;
                _disabled = true;
                AppLog.Error("两帧拼图池分配失败：相机=" + _camID + "，块数=" + count +
                    "，单块=" + (bytes / 1048576.0).ToString("0.0") + "MB，" + ex);
                return false;
            }
        }

        private static void FreeBuiltBlocks(Block[] blocks, int built)
        {
            for (int i = 0; i < built; i++)
            {
                Block block = blocks[i];
                if (block == null || block.Buffer == IntPtr.Zero) continue;
                TwoFrameStitchPool ignored;
                Owners.TryRemove(block.Buffer, out ignored);
                Marshal.FreeHGlobal(block.Buffer);
                block.Buffer = IntPtr.Zero;
            }
        }

        private void FreeBlocksLocked()
        {
            if (_blocks == null) return;
            // 只允许在无租约时调用，避免提前释放仍在使用的图。
            if (HasLeasesLocked())
            {
                AppLog.Error("两帧拼图池尝试释放仍有租约的块：相机=" + _camID);
                return;
            }

            for (int i = 0; i < _blocks.Length; i++)
            {
                Block block = _blocks[i];
                if (block == null || block.Buffer == IntPtr.Zero) continue;
                TwoFrameStitchPool ignored;
                Owners.TryRemove(block.Buffer, out ignored);
                Marshal.FreeHGlobal(block.Buffer);
                block.Buffer = IntPtr.Zero;
            }
            _blocks = null;
        }

        private bool HasLeasesLocked()
        {
            return LeaseCountLocked() > 0;
        }

        private int LeaseCountLocked()
        {
            if (_blocks == null) return 0;
            int count = 0;
            for (int i = 0; i < _blocks.Length; i++)
            {
                if (_blocks[i] != null && _blocks[i].Leased) count++;
            }
            return count;
        }

        private void CheckLeaseTimeoutsLocked()
        {
            if (_blocks == null) return;
            DateTime now = DateTime.UtcNow;
            for (int i = 0; i < _blocks.Length; i++)
            {
                Block block = _blocks[i];
                if (block == null || !block.Leased) continue;
                double age = (now - block.LeasedSince).TotalMilliseconds;
                if (age <= LeaseTimeoutMs) continue;

                if ((now - _lastLeaseTimeoutLog).TotalMilliseconds < WarnIntervalMs) return;
                _lastLeaseTimeoutLog = now;
                AppLog.Error("两帧拼图租约超时：相机=" + _camID + "，块=" + i + "，地址=" + block.Buffer +
                    "，年龄=" + age.ToString("0") + "ms；检查显示/存图队列或工艺编辑页是否长期持图。");
                return;
            }
        }

        private void WarnRateLimited(string reason)
        {
            DateTime now = DateTime.UtcNow;
            if ((now - _lastWarnTime).TotalMilliseconds < WarnIntervalMs) return;
            _lastWarnTime = now;
            AppLog.Debug("两帧拼图回退旧路径：相机=" + _camID + "，原因=" + reason);
        }

        private static bool EnsureClearProc()
        {
            if (Volatile.Read(ref _probeState) == 1) return true;
            if (Volatile.Read(ref _probeState) == -1) return false;

            lock (ProbeLock)
            {
                if (_probeState != 0) return _probeState == 1;

                HObject probe = null;
                try
                {
                    HOperatorSet.GenImage1Extern(out probe, "byte", 1, 1, ProbeBuffer, new HTuple(ClearProcPointer));
                }
                catch (Exception ex)
                {
                    _probeState = -1;
                    _disabled = true;
                    AppLog.Error("两帧拼图 ClearProc 探针创建失败，禁用拼图池：" + ex.Message);
                    return false;
                }
                finally
                {
                    if (probe != null) probe.Dispose();
                }

                for (int i = 0; i < 50 && Volatile.Read(ref _probeState) == 0; i++)
                {
                    Thread.Sleep(10);
                }

                if (Volatile.Read(ref _probeState) != 1)
                {
                    _probeState = -1;
                    _disabled = true;
                    AppLog.Error("两帧拼图 ClearProc 未在 500ms 内回调，禁用拼图池。");
                    return false;
                }
                return true;
            }
        }

        private static bool TryGetBytePointer(HObject image, out IntPtr pixelPointer, out int width, out int height)
        {
            pixelPointer = IntPtr.Zero;
            width = 0;
            height = 0;

            HTuple pointer = null;
            HTuple type = null;
            HTuple widthTuple = null;
            HTuple heightTuple = null;
            try
            {
                HOperatorSet.GetImagePointer1(image, out pointer, out type, out widthTuple, out heightTuple);
                if (type == null || type.Length == 0 || pointer == null || pointer.Length == 0) return false;
                if (!string.Equals(type[0].S, "byte", StringComparison.OrdinalIgnoreCase)) return false;

                pixelPointer = new IntPtr(pointer[0].L);
                width = widthTuple[0].I;
                height = heightTuple[0].I;
                return pixelPointer != IntPtr.Zero && width > 0 && height > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (pointer != null) pointer.Dispose();
                if (type != null) type.Dispose();
                if (widthTuple != null) widthTuple.Dispose();
                if (heightTuple != null) heightTuple.Dispose();
            }
        }

        private static int ClampCount(int count)
        {
            if (count < 0) return 0;
            if (count > MaxPoolCount) return MaxPoolCount;
            return count;
        }
    }
}
