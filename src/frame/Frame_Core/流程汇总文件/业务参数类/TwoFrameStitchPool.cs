using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using HalconDotNet;
using LogTool;

namespace Frame_Core.业务参数类
{
    /// <summary>
    /// 相机级两帧拼图服务：缓存跨换卷持久存在，按相机配置块数、按实际帧尺寸生成代际。
    /// 尺寸或块数变化时分配新一代并退休旧代，不要求旧代没有租约；主池满时启用一块溢出缓存，
    /// 仍满才回退旧算子路径。缓存由显示/存图管线释放图像时通过 ClearProc 归还。
    /// </summary>
    internal static class TwoFrameStitchPool
    {
        private const int MaxPoolCount = 4;
        private const int OverflowBlocks = 1;
        private const int LeaseTimeoutMs = 10000;
        private const int WarnIntervalMs = 30000;
        // 预留高度余量：吸收仿真/触发相位造成的行数小波动，避免每变高一点就换一代。
        private const int HeightMarginRows = 256;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ClearProcCallback(IntPtr pixelPointer);

        // 静态委托与函数指针必须进程级存活：HALCON 在图像释放时回调。
        private static readonly ClearProcCallback ClearProcDelegate = OnImageReleased;
        private static readonly IntPtr ClearProcPointer = Marshal.GetFunctionPointerForDelegate(ClearProcDelegate);
        private static readonly ConcurrentDictionary<IntPtr, LeaseOwner> Owners =
            new ConcurrentDictionary<IntPtr, LeaseOwner>();
        private static readonly ConcurrentDictionary<int, CameraPool> Pools =
            new ConcurrentDictionary<int, CameraPool>();

        // ClearProc 自检探针：独立 4 字节缓冲，不参与池块状态。
        private static readonly IntPtr ProbeBuffer = Marshal.AllocHGlobal(4);
        private static readonly object ProbeLock = new object();
        private static int _probeState; // 0=未验证 1=通过 -1=失败
        private static volatile bool _clearProcDisabled;

        public struct StitchDiag
        {
            public double PointerMs;
            public double WaitMs;
            public double CopyMs;
            public double ExportMs;
            public bool Pooled;
            public string Reason;
        }

        private static readonly StitchDiag[] Diags = new StitchDiag[16];

        private static void SetDiag(int camID, long t0, long tPointer, long tWait, long tCopy, long tExport, bool pooled, string reason)
        {
            if (camID < 0 || camID >= Diags.Length) return;
            double factor = 1000.0 / Stopwatch.Frequency;
            Diags[camID] = new StitchDiag
            {
                PointerMs = (tPointer - t0) * factor,
                WaitMs = (tWait - tPointer) * factor,
                CopyMs = (tCopy - tWait) * factor,
                ExportMs = (tExport - tCopy) * factor,
                Pooled = pooled,
                Reason = reason
            };
        }

        public static bool GetLastDiag(int camID, out StitchDiag diag)
        {
            if (camID >= 0 && camID < Diags.Length)
            {
                diag = Diags[camID];
                return true;
            }
            diag = default(StitchDiag);
            return false;
        }

        /// <summary>
        /// 相机级入口：每相机一个持久池；不支持、池满或任何失败返回 null，由调用方回退旧算子路径。
        /// 成功返回的 HObject 由调用方移交给显示/存图管线，禁止业务代码提前 Dispose。
        /// </summary>
        public static HObject TryStitchTwoFrames(int camID, HObject top, HObject bottom)
        {
            long t0 = Stopwatch.GetTimestamp();
            if (top == null || bottom == null || _clearProcDisabled)
            {
                SetDiag(camID, t0, t0, t0, t0, t0, false, "池已禁用");
                return null;
            }

            CameraPool pool;
            if (!Pools.TryGetValue(camID, out pool))
            {
                pool = Pools.GetOrAdd(camID, new CameraPool(camID));
            }
            return pool.TryStitch(top, bottom);
        }

        // 每个相机独立限频，避免一路的正常样本把另一路饿死。
        private static readonly long[] LastTimingLogTicks = new long[16];

        /// <summary>两帧拼图耗时诊断：正常样本全局每 10 秒最多一条；超过 50ms 的慢样本必记并带分段。</summary>
        public static void LogTiming(int camID, double elapsedMs, bool pooled)
        {
            bool slow = elapsedMs >= 50;
            if (!slow)
            {
                if (camID < 0 || camID >= LastTimingLogTicks.Length) return;
                long now = DateTime.UtcNow.Ticks;
                long last = Interlocked.Read(ref LastTimingLogTicks[camID]);
                if (last != 0 && (now - last) / TimeSpan.TicksPerSecond < 10) return;
                if (Interlocked.CompareExchange(ref LastTimingLogTicks[camID], now, last) != last) return;
            }

            StitchDiag diag;
            GetLastDiag(camID, out diag);
            string detail = slow
                ? "（指针=" + diag.PointerMs.ToString("0.00") + " 等待=" + diag.WaitMs.ToString("0.00") +
                  " 拷贝=" + diag.CopyMs.ToString("0.00") + " 导出=" + diag.ExportMs.ToString("0.00") +
                  (string.IsNullOrEmpty(diag.Reason) ? "" : "，原因=" + diag.Reason) + "）"
                : "";
            AppLog.Debug("两帧拼图耗时：相机=" + camID + "，路径=" + (pooled ? "池" : "回退") +
                "，耗时=" + elapsedMs.ToString("0.00") + "ms" + detail);
        }

        /// <summary>未投递的池图必须在这里归还；已投递则交给显示/存图管线，不补 Dispose。</summary>
        internal static void ReleaseUndeliveredStitchImage(HObject image, bool delivered)
        {
            if (image == null || delivered) return;
            try { image.DisposeEx(); }
            catch { }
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

                LeaseOwner owner;
                if (Owners.TryGetValue(pixelPointer, out owner))
                {
                    owner.Pool.Release(owner);
                }
            }
            catch
            {
                // 回调线程不能把异常抛回 HALCON。
            }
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
                    _clearProcDisabled = true;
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
                    _clearProcDisabled = true;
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

        private sealed class LeaseOwner
        {
            public CameraPool Pool;
            public Generation Generation;
            public Block Block;
        }

        private sealed class Block
        {
            public IntPtr Buffer;
            public long Size;
            public int Width;
            public int CapacityHeight;
            public bool Leased;
            public DateTime LeasedSince;
            public Generation Generation;
        }

        private sealed class Generation
        {
            public Block[] Blocks;
            public int Width;
            public int CapacityHeight;
            public bool Retired;
            public bool Primary;
            public int LeaseCount;
        }

        /// <summary>
        /// 单相机池：持久存在；尺寸/块数变化用“新一代 + 退休旧代”替换，不要求旧代零租约。
        /// </summary>
        private sealed class CameraPool
        {
            private readonly object _sync = new object();
            private readonly int _camID;
            private readonly List<Generation> _generations = new List<Generation>();
            private Generation _primary;
            private Generation _overflow;
            private bool _disabled;
            private DateTime _lastLeaseTimeoutLog = DateTime.MinValue;

            public CameraPool(int camID)
            {
                _camID = camID;
            }

            public HObject TryStitch(HObject top, HObject bottom)
            {
                long t0 = Stopwatch.GetTimestamp();
                if (_disabled) return Fail(t0, t0, "相机池已禁用");

                IntPtr topPtr, bottomPtr;
                int width, topHeight, bottomWidth, bottomHeight;
                if (!TryGetBytePointer(top, out topPtr, out width, out topHeight)) return Fail(t0, t0, "取指针失败");
                if (!TryGetBytePointer(bottom, out bottomPtr, out bottomWidth, out bottomHeight)) return Fail(t0, t0, "取指针失败");
                long tPointer = Stopwatch.GetTimestamp();
                if (bottomWidth != width) return Fail(t0, tPointer, "宽度不一致");

                int totalHeight = topHeight + bottomHeight;
                if (totalHeight <= 0) return Fail(t0, tPointer, "高度无效");

                int wantCount = ClampCount(Service_Camera.GetCam_StitchPoolCount(_camID));
                if (wantCount <= 0)
                {
                    RetireAll();
                    return Fail(t0, tPointer, "配置关闭");
                }

                if (!EnsureClearProc()) return Fail(t0, tPointer, "ClearProc不可用");

                int capH = Math.Max(totalHeight, 2 * Math.Max(topHeight, bottomHeight) + HeightMarginRows);
                Block block = null;
                lock (_sync)
                {
                    // 判据看“本对总高是否装得下”，不要拿带余量的 capH 去比旧代容量；
                    // 否则帧高只要比首对大一点就会无谓换代。
                    if (_primary == null || _primary.Width != width || totalHeight > _primary.CapacityHeight ||
                        _primary.Blocks.Length != wantCount)
                    {
                        // 块数变化但尺寸没变时沿用旧代容量，避免把池子缩小。
                        int newCapH = capH;
                        if (_primary != null && _primary.Width == width && _primary.CapacityHeight > newCapH)
                        {
                            newCapH = _primary.CapacityHeight;
                        }
                        Generation gen = AllocateGeneration(wantCount, width, newCapH, true);
                        if (gen == null) return Fail(t0, tPointer, "建池失败");

                        Generation oldPrimary = _primary;
                        _primary = gen;
                        _generations.Add(gen);
                        if (oldPrimary != null) RetireLocked(oldPrimary);
                        if (_overflow != null)
                        {
                            RetireLocked(_overflow);
                            _overflow = null;
                        }
                        AppLog.Info("两帧拼图代际切换：相机=" + _camID + "，块数=" + gen.Blocks.Length +
                            "，宽=" + gen.Width + "，预留高=" + gen.CapacityHeight +
                            "，单块=" + (gen.Blocks[0].Size / 1048576.0).ToString("0.0") + "MB" +
                            (oldPrimary == null ? "" : "；旧代租约=" + oldPrimary.LeaseCount));
                    }

                    block = TakeFreeLocked(_primary);
                    if (block == null)
                    {
                        if (_overflow == null)
                        {
                            _overflow = AllocateGeneration(OverflowBlocks, _primary.Width, _primary.CapacityHeight, false);
                            if (_overflow != null)
                            {
                                _generations.Add(_overflow);
                                AppLog.Info("两帧拼图溢出层就绪：相机=" + _camID + "，块数=" + OverflowBlocks +
                                    "，宽=" + _overflow.Width + "，预留高=" + _overflow.CapacityHeight);
                            }
                        }
                        if (_overflow != null) block = TakeFreeLocked(_overflow);
                    }
                    if (block == null) return Fail(t0, tPointer, "主池和溢出层均满");
                    CheckLeaseTimeoutsLocked();
                }

                long tWait = Stopwatch.GetTimestamp();
                long tCopy = tWait;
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
                    tCopy = Stopwatch.GetTimestamp();
                    // 只引用 validHeight 行；height 用实际总高，不用预留高度。
                    HOperatorSet.GenImage1Extern(out image, "byte", width, totalHeight, block.Buffer, new HTuple(ClearProcPointer));
                    long tExport = Stopwatch.GetTimestamp();
                    SetDiag(_camID, t0, tPointer, tWait, tCopy, tExport, true, null);
                    return image;
                }
                catch (OutOfMemoryException)
                {
                    SetDiag(_camID, t0, tPointer, tWait, tCopy, Stopwatch.GetTimestamp(), false, "导出OOM");
                    ReleaseBlock(block);
                    throw;
                }
                catch (Exception ex)
                {
                    SetDiag(_camID, t0, tPointer, tWait, tCopy, Stopwatch.GetTimestamp(), false, "导出失败");
                    ReleaseBlock(block);
                    AppLog.Error("两帧拼图导出失败：相机=" + _camID + "，块=" + block.Buffer + "，" + ex);
                    return null;
                }
            }

            public void Release(LeaseOwner owner)
            {
                if (owner == null) return;
                ReleaseBlock(owner.Block);
            }

            private HObject Fail(long t0, long tPointer, string reason)
            {
                SetDiag(_camID, t0, tPointer, tPointer, tPointer, tPointer, false, reason);
                return null;
            }

            private Block TakeFreeLocked(Generation gen)
            {
                if (gen == null) return null;
                for (int i = 0; i < gen.Blocks.Length; i++)
                {
                    Block block = gen.Blocks[i];
                    if (block.Leased) continue;
                    block.Leased = true;
                    block.LeasedSince = DateTime.UtcNow;
                    gen.LeaseCount++;
                    return block;
                }
                return null;
            }

            private Generation AllocateGeneration(int count, int width, int capacityHeight, bool primary)
            {
                long bytes = checked((long)width * capacityHeight);
                Generation gen = new Generation
                {
                    Blocks = new Block[count],
                    Width = width,
                    CapacityHeight = capacityHeight,
                    Primary = primary,
                    LeaseCount = 0,
                    Retired = false
                };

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
                            CapacityHeight = capacityHeight,
                            Generation = gen
                        };
                        gen.Blocks[i] = block;
                        Owners[buffer] = new LeaseOwner { Pool = this, Generation = gen, Block = block };
                        built++;
                    }
                    return gen;
                }
                catch (OutOfMemoryException)
                {
                    FreePartial(gen, built);
                    _disabled = true;
                    AppLog.Error("两帧拼图池分配失败(OOM)：相机=" + _camID + "，块数=" + count +
                        "，单块=" + (bytes / 1048576.0).ToString("0.0") + "MB");
                    throw;
                }
                catch (Exception ex)
                {
                    FreePartial(gen, built);
                    AppLog.Error("两帧拼图池分配失败：相机=" + _camID + "，块数=" + count +
                        "，单块=" + (bytes / 1048576.0).ToString("0.0") + "MB，" + ex);
                    return null;
                }
            }

            private static void FreePartial(Generation gen, int built)
            {
                for (int i = 0; i < built; i++)
                {
                    Block block = gen.Blocks[i];
                    if (block == null || block.Buffer == IntPtr.Zero) continue;
                    LeaseOwner ignored;
                    Owners.TryRemove(block.Buffer, out ignored);
                    Marshal.FreeHGlobal(block.Buffer);
                    block.Buffer = IntPtr.Zero;
                    block.Leased = false;
                }
            }

            private void RetireLocked(Generation gen)
            {
                if (gen == null) return;
                gen.Retired = true;
                if (gen.LeaseCount == 0) FreeGenerationLocked(gen);
            }

            private void RetireAll()
            {
                lock (_sync)
                {
                    if (_primary != null)
                    {
                        RetireLocked(_primary);
                        _primary = null;
                    }
                    if (_overflow != null)
                    {
                        RetireLocked(_overflow);
                        _overflow = null;
                    }
                }
            }

            private void ReleaseBlock(Block block)
            {
                if (block == null) return;
                lock (_sync)
                {
                    if (!block.Leased) return;
                    block.Leased = false;
                    block.LeasedSince = DateTime.MinValue;
                    Generation gen = block.Generation;
                    if (gen != null)
                    {
                        gen.LeaseCount--;
                        if (gen.LeaseCount < 0) gen.LeaseCount = 0;
                        if (gen.Retired && gen.LeaseCount == 0) FreeGenerationLocked(gen);
                    }
                }
            }

            private void FreeGenerationLocked(Generation gen)
            {
                if (gen == null || gen.Blocks == null) return;
                for (int i = 0; i < gen.Blocks.Length; i++)
                {
                    Block block = gen.Blocks[i];
                    if (block == null || block.Buffer == IntPtr.Zero) continue;
                    LeaseOwner ignored;
                    Owners.TryRemove(block.Buffer, out ignored);
                    Marshal.FreeHGlobal(block.Buffer);
                    block.Buffer = IntPtr.Zero;
                    block.Leased = false;
                }
                _generations.Remove(gen);
            }

            private void CheckLeaseTimeoutsLocked()
            {
                DateTime now = DateTime.UtcNow;
                for (int g = 0; g < _generations.Count; g++)
                {
                    Generation gen = _generations[g];
                    if (gen == null || gen.Blocks == null) continue;
                    for (int i = 0; i < gen.Blocks.Length; i++)
                    {
                        Block block = gen.Blocks[i];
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
            }
        }
    }
}
