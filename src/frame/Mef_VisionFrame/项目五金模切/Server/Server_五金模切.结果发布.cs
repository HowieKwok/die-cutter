using Frame_Core;
using Frame_Core.业务类;
using Frame_MetalRun;
using LogTool;
using System;
using System.Collections.Generic;
using System.Threading;

namespace Mef_VisionFrame
{
    /// <summary>
    /// 发布器与 PLC 的接线。放在 partial 里，复用既有的 Plc / PlcWriteLock / Addr，
    /// 不另造一套写通道——否则又会出现第二个能写 PLC 的地方。
    /// </summary>
    public partial class Server_五金模切
    {
        private PlcResultPublisher _resultPublisher; // 结果发布器实例：三路结果共用这一条后台发布线程

        private PlcWriteOutcome TryWriteResult(PlcResultChannel channel, PlcResultItem item) // 发布器回调：把单条结果写入对应 PLC 点位，返回本次写结局（已发/失败/过期）
        {
            var point = ReferenceEquals(channel, UpResultChannel) ? Addr?.UpLineScanResult // 按通道定位 PLC 点位：先判上线扫
                      : ReferenceEquals(channel, DownResultChannel) ? Addr?.DownLineScanResult // 再判下线扫
                      : Addr?.SizeResult; // 其余按尺寸结果点位处理
            if (point == null) // 点位未配置则无法写入
            {
                long nowMs = Frame_Core.业务参数类.MonotonicClock.NowMs(); // 取单调时钟当前毫秒（NTP 回拨不影响计时）
                RecordResultFailed(channel, item, "结果点位未配置", nowMs, nowMs, false); // 登记一次失败，原因：结果点位未配置
                return PlcWriteOutcome.Failed; // 返回写结局：失败
            }

            // 用局部快照：Plc 可能在判断与使用之间被重连置空
            var plc = Plc; // 先取 Plc 局部副本，避免判断与使用之间被重连置空
            if (plc == null || !plc.InitState) // PLC 为空或未通过初始化
            {
                long nowMs = Frame_Core.业务参数类.MonotonicClock.NowMs(); // 取当前时刻
                RecordResultFailed(channel, item, "PLC 未连接", nowMs, nowMs, false); // 登记失败，原因：PLC 未连接
                return PlcWriteOutcome.Failed; // 返回失败
            }

            // 心跳已判定断链：结果写直接丢弃，不再逐条等 HSL 的连接超时；心跳恢复后自动续发。
            if (Frame_Core.业务参数类.PLC心跳状态.IsTimedOut) // 心跳已判定断链：结果直接丢弃，不再逐条等 HSL 连接超时
            {
                long nowMs = Frame_Core.业务参数类.MonotonicClock.NowMs(); // 取当前时刻
                RecordResultFailed(channel, item, "心跳判定断链", nowMs, nowMs, false); // 登记失败，原因：心跳判定断链
                return PlcWriteOutcome.Failed; // 返回失败
            }

            // 与心跳共用同一把锁：预算计算、改设备超时、单次写都在锁内完成。
            lock (PlcWriteLock) // 与心跳共用同一把写锁：预算、超时判定、单次写都在锁内完成
            {
                int timeoutMs = ReadEndToEndTimeoutMs(); // 读取端到端超时预算（ms）
                PlcResultTiming timing = item.Timing; // 取该条结果附带的计时信息
                bool measured = timing != null && timing.Measured && timing.TriggerAtMs > 0; // measured：是否存在可信的触发起点
                long writeStartMs = Frame_Core.业务参数类.MonotonicClock.NowMs(); // 记录本次写开始时刻
                long elapsedMs = measured ? Math.Max(0, writeStartMs - timing.TriggerAtMs) : 0; // 距触发起点已耗时；无计时则按 0 计

                // 已过 PLC 截止时间的结果不再发送：发送也只会变成下一片的错位数据。
                if (measured && elapsedMs >= timeoutMs) // 已过 PLC 截止时间：再发只会错位到下一片
                {
                    RecordResultExpired(channel, item, writeStartMs, timeoutMs); // 登记为过期丢弃
                    return PlcWriteOutcome.Expired; // 返回写结局：过期未发
                }

                int budgetMs = measured ? (int)Math.Max(1, timeoutMs - elapsedMs) : timeoutMs; // 本次可写预算：剩余时间，下限至少 1ms
                point.Value = (short)item.Value; // 把结果值转 short 写入点位 Value
                if (!plc.TryWriteOnce(point, budgetMs, plc.CommunicationLog)) // 按预算单次写 PLC；失败返回 false
                {
                    long writeEndMs = Frame_Core.业务参数类.MonotonicClock.NowMs(); // 记录写结束时刻
                    RecordResultFailed(channel, item, "单次写失败", writeStartMs, writeEndMs, true); // 登记失败，原因：单次写失败
                    return PlcWriteOutcome.Failed; // 返回失败
                }

                long sentEndMs = Frame_Core.业务参数类.MonotonicClock.NowMs(); // 记录发送完成时刻
                RecordResultSent(channel, item, measured, writeStartMs, sentEndMs, timeoutMs); // 登记一次发送成功并汇总分段耗时
                return PlcWriteOutcome.Sent; // 返回写结局：已发送
            }
        }

        private long _plcResultSent; // 成功发送计数
        private long _plcResultFailed; // 发送失败计数
        private long _plcResultExpired; // 过期丢弃计数
        private long _plcResultOverBudget; // 超出端到端预算计数
        private long _plcResultUntimed; // 无可信计时起点的结果计数
        private int _plcResultConsecutiveFailures; // 连续失败次数（用于恢复/告警节流）

        /// <summary>结果发送计数：供日志/诊断读取，不接告警、不停机。</summary>
        public long PlcResultSentCount { get { return Interlocked.Read(ref _plcResultSent); } } // 对外只读：成功数（Interlocked 保证线程安全）
        public long PlcResultFailedCount { get { return Interlocked.Read(ref _plcResultFailed); } } // 对外只读：失败数
        public long PlcResultExpiredCount { get { return Interlocked.Read(ref _plcResultExpired); } } // 对外只读：过期数
        public long PlcResultOverBudgetCount { get { return Interlocked.Read(ref _plcResultOverBudget); } } // 对外只读：超预算数
        public long PlcResultUntimedCount { get { return Interlocked.Read(ref _plcResultUntimed); } } // 对外只读：无计时数

        /// <summary>端到端超时取五金参数；旧配置缺字段或值非法时按默认 250ms。</summary>
        private static int ReadEndToEndTimeoutMs()
        {
            PLCDevParam_五金 p = Project.Instance.M_PLCDevParam_五金; // 取五金 PLC 设备参数
            int value = p == null ? 0 : p.EndToEndTimeoutMs; // 参数对象缺失时按 0 处理
            return value > 0 ? value : 250; // 正数采用配置值，否则回退默认 250ms
        }

        private void RecordResultSent(PlcResultChannel channel, PlcResultItem item, // 登记发送成功：更新成功计数、恢复日志，并按无计时/超预算分类统计
            bool measured, long writeStartMs, long writeEndMs, int timeoutMs)
        {
            Interlocked.Increment(ref _plcResultSent); // 成功计数 +1

            if (Interlocked.Exchange(ref _plcResultConsecutiveFailures, 0) > 0) // 连续失败清零；若之前大于 0，说明本次是恢复发送
            {
                AppLog.Info($"[五金PLC结果] {channel.Name} 帧 {item.FrameId} 发送恢复"); // 记录通道恢复日志
            }

            if (!measured) // 本条没有可信计时起点
            {
                long untimed = Interlocked.Increment(ref _plcResultUntimed); // 无计时计数 +1
                if (untimed == 1 || untimed % 20 == 0) // 仅首条与每 20 条打一条，避免日志刷屏
                {
                    AppLog.Warn($"[五金PLC结果] {channel.Name} 帧 {item.FrameId} 无触发时戳，按上限 {timeoutMs}ms 单次发送（累计 {untimed} 条）"); // 告警：无触发时戳，按上限预算单次发送
                }
                return; // 无计时分支结束，不再比较超预算
            }

            if (writeEndMs - item.Timing.TriggerAtMs > timeoutMs) // 端到端耗时超过配置预算
            {
                long over = Interlocked.Increment(ref _plcResultOverBudget); // 超预算计数 +1
                if (over == 1 || over % 20 == 0) // 首条与每 20 条记录一次
                {
                    AppLog.Warn($"[五金PLC结果] {channel.Name} 帧 {item.FrameId} {FormatResultStages(item, writeStartMs, writeEndMs, true, timeoutMs)}（累计 {over} 条）"); // 告警并附六段耗时明细
                }
            }
        }

        private void RecordResultFailed(PlcResultChannel channel, PlcResultItem item, // 登记发送失败：累加失败与连续失败次数，按节流节奏打错误日志
            string reason, long decisionMs, long writeEndMs, bool wrote)
        {
            Interlocked.Increment(ref _plcResultFailed); // 失败计数 +1
            int consecutive = Interlocked.Increment(ref _plcResultConsecutiveFailures); // 连续失败次数 +1
            if (consecutive == 1 || consecutive % 20 == 0) // 首条与每 20 条记录一次
            {
                AppLog.Error($"[五金PLC结果] {channel.Name} 帧 {item.FrameId} {FormatResultStages(item, decisionMs, writeEndMs, wrote, 0)}，发送失败（{reason}），连续 {consecutive} 次，已丢弃"); // 错误日志：分段耗时、失败原因、连续次数
            }
        }

        private void RecordResultExpired(PlcResultChannel channel, PlcResultItem item, // 登记过期丢弃：累加过期次数，按节流节奏打告警日志
            long decisionMs, int timeoutMs)

        {
            long expired = Interlocked.Increment(ref _plcResultExpired); // 过期计数 +1
            if (expired == 1 || expired % 20 == 0) // 首条与每 20 条记录一次
            {
                AppLog.Warn($"[五金PLC结果] {channel.Name} 帧 {item.FrameId} {FormatResultStages(item, decisionMs, decisionMs, false, timeoutMs)}，丢弃不发（累计 {expired} 条）"); // 告警：已过期丢弃不发
            }
        }

        /// <summary>把六段耗时拼成一行：端到端 = 排队 + 视觉 + 结算 + 入队 + 发布等待 + PLC 写。</summary>
        private static string FormatResultStages(PlcResultItem item,
            long decisionMs, long writeEndMs, bool wrote, int limitMs)
        {
            PlcResultTiming timing = item.Timing; // 取本条计时信息
            if (timing == null || !timing.Measured || timing.TriggerAtMs <= 0) // 无计时或起点无效
            {
                return "端到端未测量（计时未启用/无起点）"; // 返回未测量占位文案
            }

            long totalMs = Math.Max(0, (wrote ? writeEndMs : decisionMs) - timing.TriggerAtMs); // 端到端总耗时：写完成用写结束时刻，否则用决策时刻
            string enqueueText = timing.VerdictAtMs > 0 && timing.EnqueuedAtMs > 0 // 入队分段：结算完成到入队
                ? Math.Max(0, timing.EnqueuedAtMs - timing.VerdictAtMs) + "ms"
                : "未测量";
            string publishText = timing.EnqueuedAtMs > 0 // 发布等待分段：入队到本次决策
                ? Math.Max(0, decisionMs - timing.EnqueuedAtMs) + "ms"
                : "未测量";
            string writeText = wrote ? Math.Max(0, writeEndMs - decisionMs) + "ms" : "未写"; // PLC 写分段：决策到写完成；未写则记未写
            string limitText = limitMs > 0 ? " > " + limitMs + "ms" : ""; // 预算上限标注文案（无上限则空）

            return $"端到端 {totalMs}ms{limitText}：排队 {timing.QueueWaitMs}ms | 视觉 {timing.VisionMs}ms | 结算 {timing.SettleMs}ms | 入队 {enqueueText} | 发布等待 {publishText} | PLC写 {writeText}"; // 拼接六段耗时为一行日志
        }

        private readonly object _publisherSync = new object(); // 发布器启动/停止互斥锁

        // 队列溢出告警按通道只提示一次，直到成功入队/换卷/结束排空。
        // 只靠 五金模切告警 的 pending 去重不够：用户关掉窗口后会再次弹，队列满时就会刷屏。
        private readonly object _overflowAlertSync = new object(); // 溢出告警去重锁
        private readonly HashSet<string> _overflowAlerted = new HashSet<string>(); // 已弹出溢出告警的通道名集合

        public bool StartResultPublisher()
        {
            lock (_publisherSync) // 加发布器锁，避免并发重复起线程
            {
                if (_resultPublisher != null) // 发布器实例已存在
                {
                    // 旧实例还在（停止超时或未停止）：绝不能再起第二条发布线程
                    return _resultPublisher.IsAlive ? true : false; // 线程存活返回 true；已退出返回 false（不另起第二条）
                }

                _resultPublisher = new PlcResultPublisher( // 新建发布器：三通道、写 PLC 回调、错误日志回调
                    AllResultChannels,
                    TryWriteResult,
                    message => AppLog.Error(message));
                return _resultPublisher.Start(); // 启动后台发布线程，返回是否成功
            }
        }

        /// <summary>
        /// 仿真链路恢复：撤掉暂停告警并唤醒发布器继续发送。
        /// 发布器本身不重建，队列原样保留；失败的结果已按单次策略丢弃。
        /// </summary>
        public void ResumeResultPublisherAfterPlcLinkRestored()
        {
            foreach (PlcResultChannel channel in AllResultChannels) // 遍历全部结果通道
            {
                channel.Resume(); // 恢复通道排队发送
                五金模切告警.Dismiss("PLC发布暂停_" + channel.Name); // 撤掉本通道在五金告警里的暂停提示
                Frame_Core.业务类.AlertCenter.Dismiss("PLC发布暂停_" + channel.Name); // 同步撤掉全局告警中心的暂停提示
            }

            ClearOverflowAlertSuppression(); // 清掉溢出告警抑制记录，允许重新提示
            _resultPublisher?.Notify(); // 唤醒发布器继续发送队列
        }

        /// <summary>停止发布器。返回 false 表示线程仍未退出；此时保留实例，禁止重新启动。</summary>
        public bool StopResultPublisher()
        {
            lock (_publisherSync) // 加发布器锁，与启停互斥
            {
                PlcResultPublisher publisher = _resultPublisher; // 取当前发布器实例
                if (publisher == null) return true; // 实例为空视为已停止，返回 true

                if (!publisher.Stop()) return false; // 请求停止线程；未退出返回 false（保留实例，禁止重启）

                _resultPublisher = null; // 线程已退出，清掉实例引用
                return true; // 返回停止成功
            }
        }

        /// <summary>结束排空：发布器切到失败即丢弃模式，并撤掉正常运行留下的通道暂停告警。</summary>
        public void EnterResultPublisherDrainMode()
        {
            lock (_publisherSync) // 加发布器锁，与启停互斥
            {
                _resultPublisher?.EnterDrainMode(); // 发布器进入排空模式：队列按失败即丢弃策略处理
            }

            foreach (PlcResultChannel channel in AllResultChannels) // 遍历全部通道
            {
                五金模切告警.Dismiss("PLC发布暂停_" + channel.Name); // 撤掉正常运行期留下的通道暂停告警
            }
        }

        /// <summary>
        /// 唯一结算入口：先向帧结算守卫认领终态，认领成功才允许入队。
        ///
        /// 所有结论（正常 OK/NG、异常补 NG、放弃补 NG）都必须经过这里，
        /// 这样「一帧恰好一条结论」由结构保证，而不是靠每个调用点自觉判重。
        /// 返回 false 表示本帧已结算、已停机或帧号不属于当前代际。
        /// </summary>
        public bool SettleAndEnqueue(int frameId,
            Frame_Core.业务参数类.五金模切帧序号.FrameStation station,
            bool isNG,
            Frame_Core.业务参数类.SettlementSource source,
            string reason)
        {
            return SettleAndEnqueue(frameId, station, // 三态重载：先把布尔判定映射为 Ng/Ok
                isNG ? Frame_Core.业务参数类.FrameSettlementState.Ng
                     : Frame_Core.业务参数类.FrameSettlementState.Ok,
                source, reason); // 转入三态结算入口
        }

        /// <summary>
        /// 三态结算入口。这是唯一允许把 PlcResult.Review 写入结果队列的地方：
        /// 帧号分配阶段不再写 3，结果点位只在判定完成后写一次。
        /// </summary>
        public bool SettleAndEnqueue(int frameId,
            Frame_Core.业务参数类.五金模切帧序号.FrameStation station,
            Frame_Core.业务参数类.FrameSettlementState verdict,
            Frame_Core.业务参数类.SettlementSource source,
            string reason)
        {
            if (frameId <= 0) return false; // 帧号非法直接忽略

            // 停机后不再入队：停机已把点位写回 0，再发一条会把 0 覆盖成结果
            if (!Project.Instance.Is_Run) return false; // 停机后不再入队：点位已回写 0，再发会覆盖成结果
            if (!Frame_Core.业务参数类.五金模切帧序号.IsLive(frameId, station)) return false; // 非当前代际的活帧（换卷/过期）忽略

            if (!Frame_Core.业务参数类.FrameSettlement.TryClaim(frameId, station, verdict, source, reason)) // 向帧结算守卫认领本帧终态
            {
                AppLog.Warn( // 认领失败：记录告警日志
                    $"[五金帧结算] 帧 {frameId} {station} 已有结论，忽略本次 {source}：{reason}");
                return false; // 本帧已有结论，返回 false
            }

            // 判定结果已经出现：视觉耗时到此为止；返回值同时用于结果发布的端到端分段日志。
            // verdict 随样本保存，图表据此逐点着色（OK/NG/待检）。
            Frame_Core.业务参数类.FrameTimingResult frameTiming = // 结束本帧计时，取回分段耗时结果
                Frame_Core.业务参数类.五金模切帧计时.End(frameId, station, verdict);

            PlcResultChannel channel = // 按工位选择对应结果通道
                station == Frame_Core.业务参数类.五金模切帧序号.FrameStation.上线扫 ? UpResultChannel :
                station == Frame_Core.业务参数类.五金模切帧序号.FrameStation.下线扫 ? DownResultChannel :
                SizeResultChannel;

            if (!EnqueueResult(channel, frameId, ToPlcResult(verdict), frameTiming)) // 把结论连同计时快照入队
            {
                // 队列满时回滚认领，否则守卫认为已结算、PLC 永远停在等待
                Frame_Core.业务参数类.FrameSettlement.Reopen(frameId, station); // 队列满：回滚结算认领，避免守卫认为已结算
                return false; // 入队失败返回 false
            }

            // 视觉完成率口径：入队成功后计数，避免 Reopen 重试造成重复统计。
            Frame_Core.业务参数类.五金模切帧速率.NoteCompleted(station); // 入队成功后计入视觉完成率，避免重试重复统计

            // 尺寸工位是最后一道、产品必经：每片结论都在这里结算一次，
            // 生产总片数 = OK + NG + 待检，补 NG 的异常/超时/清扫/排空路径也自动计入。
            if (station == Frame_Core.业务参数类.五金模切帧序号.FrameStation.尺寸) // 尺寸工位是最后一道、产品必经
            {
                DieCutJudge.DataStatisticalCount(Data.Station3_StatisticalData, verdict); // 按结论统计 OK/NG/待检片数
            }

            return true; // 结算并发布成功，返回 true
        }

        /// <summary>结算三态映射到 PLC 结果值。Open 不是结论，不允许发布。</summary>
        private static PlcResult ToPlcResult(Frame_Core.业务参数类.FrameSettlementState verdict)
        {
            switch (verdict) // 开关：三态结论映射到 PLC 结果值
            {
                case Frame_Core.业务参数类.FrameSettlementState.Ng: return PlcResult.Ng; // NG -> 2
                case Frame_Core.业务参数类.FrameSettlementState.Review: return PlcResult.Review; // 待检 -> 3
                case Frame_Core.业务参数类.FrameSettlementState.Ok: return PlcResult.Ok; // OK -> 1
                default: // 兜底默认分支：理论上不会到达
                    AppLog.Error($"[五金帧结算] 非法结论 {verdict}，按 NG 回传，避免 PLC 停在等待。"); // 非法结论：记录错误日志，避免 PLC 停在等待
                    return PlcResult.Ng; // 兜底回传 NG
            }
        }

        /// <summary>结论入队后唤醒发布器。入队失败说明队列满了，必须告警而不是静默丢弃。</summary>
        public bool EnqueueResult(PlcResultChannel channel, int frameId, PlcResult value,
            Frame_Core.业务参数类.FrameTimingResult frameTiming = default(Frame_Core.业务参数类.FrameTimingResult))
        {
            long enqueuedAtMs = Frame_Core.业务参数类.MonotonicClock.NowMs(); // 记录入队时刻
            var timing = new PlcResultTiming // 构造本条计时快照
            {
                Measured = frameTiming.Measured,
                // 取不到 Register 起点（计时暂停/旧代际/队列满重试）：用入队时刻兜底，只影响本帧预算精度。
                TriggerAtMs = frameTiming.Measured ? frameTiming.StartMs : enqueuedAtMs, // 起点取不到时用入队时刻兜底，仅影响本帧预算精度
                VerdictAtMs = frameTiming.Measured ? frameTiming.VerdictMs : 0,
                QueueWaitMs = frameTiming.QueueWaitMs,
                VisionMs = frameTiming.VisionMs,
                SettleMs = frameTiming.SettleMs,
                EnqueuedAtMs = enqueuedAtMs,
            };

            if (!channel.Enqueue(frameId, value, timing)) // 尝试入队；队列满返回 false
            {
                bool first; // 是否为本通道首条溢出
                lock (_overflowAlertSync) { first = _overflowAlerted.Add(channel.Name); } // 加锁登记溢出通道

                // 同一通道的溢出只提示一次，避免队列满时每帧都弹窗、挡住主界面操作。
                if (first) // 首条才弹告警，避免每帧刷屏
                {
                    五金模切告警.Raise( // 弹出队列溢出告警
                        "PLC结果队列溢出_" + channel.Name,
                        "结果队列溢出",
                        $"{channel.Name} 帧 {frameId} 未能入队：队列已满（{channel.Count}/{channel.Capacity}）。" +
                        "发布速度跟不上视觉产出，请检查通讯。");
                }
                return false; // 入队失败返回 false
            }

            // 恢复入队后撤掉该通道的溢出告警，下一次溢出可以重新提示。
            bool hadAlert; // 之前是否挂着本通道溢出告警
            lock (_overflowAlertSync) { hadAlert = _overflowAlerted.Remove(channel.Name); } // 从抑制集合移除
            if (hadAlert) // 确有旧告警需要撤销
            {
                string key = "PLC结果队列溢出_" + channel.Name; // 拼接告警键
                五金模切告警.Dismiss(key); // 撤掉五金告警里的溢出提示
                Frame_Core.业务类.AlertCenter.Dismiss(key); // 同步撤掉全局告警中心提示
            }

            _resultPublisher?.Notify(); // 唤醒发布器取新入队的结果
            return true; // 入队成功返回 true
        }

        /// <summary>换卷/结束排空/重新连接时清掉溢出告警抑制与窗口，避免旧卷告警带入下一卷。</summary>
        private void ClearOverflowAlertSuppression()
        {
            lock (_overflowAlertSync) { _overflowAlerted.Clear(); } // 清空溢出告警抑制集合

            foreach (PlcResultChannel channel in AllResultChannels) // 遍历全部通道
            {
                string key = "PLC结果队列溢出_" + channel.Name; // 拼接溢出告警键
                五金模切告警.Dismiss(key); // 撤销五金告警提示
                Frame_Core.业务类.AlertCenter.Dismiss(key); // 撤销全局告警中心提示
            }
        }
    }
}