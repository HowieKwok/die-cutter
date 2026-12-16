using Frame_Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Mef_VisionFrame
{
    public abstract class ServerBase : AThreadManageBase
    {
        private int _modeSwitchGate;

        public ModelBase BaseData { get; }
        public ServerBase(ModelBase modelBase) { BaseData = modelBase; }

        /// <summary>是否正在执行运行模式切换流程。</summary>
        public bool IsIdleSwitchInProgress
        {
            get { return Volatile.Read(ref _modeSwitchGate) != 0; }
        }

        /// <summary>
        /// 原子进入模式切换流程：先占用切换互斥，再校验空闲条件。
        /// 校验失败或异常自动释放互斥，调用方无需再处理。
        /// </summary>
        public bool TryBeginIdleSwitch(out string reason)
        {
            if (Interlocked.CompareExchange(ref _modeSwitchGate, 1, 0) != 0)
            {
                reason = "正在切换运行配置，请稍候。";
                return false;
            }

            bool entered = false;
            try
            {
                if (!TryCheckIdleForSwitch(out reason)) return false;
                reason = null;
                entered = true;
                return true;
            }
            catch (Exception ex)
            {
                reason = "校验切换条件异常：" + ex.Message;
                return false;
            }
            finally
            {
                if (!entered) Volatile.Write(ref _modeSwitchGate, 0);
            }
        }

        /// <summary>取消/失败时释放切换互斥。</summary>
        public void EndIdleSwitch()
        {
            Volatile.Write(ref _modeSwitchGate, 0);
        }

        /// <summary>
        /// 运行模式切换的空闲守卫。默认只做跨机型通用检查，机型可覆盖追加自身缓存检查。
        /// </summary>
        public virtual bool TryCheckIdleForSwitch(out string reason)
        {
            return TryCheckCommonIdleForSwitch(out reason);
        }

        /// <summary>
        /// 跨机型空闲检查：未运行、未开始膜卷、流程线程已停止且不在执行、相机帧与图像缓存为空。
        /// </summary>
        protected bool TryCheckCommonIdleForSwitch(out string reason)
        {
            if (Project.Instance.Is_Run)
            {
                reason = "当前正在运行，请先停止运行并结束膜卷后再切换。";
                return false;
            }
            if (Project.Instance.Is_MojuanStart)
            {
                reason = "当前膜卷尚未结束，请先结束膜卷后再切换。";
                return false;
            }

            List<ProcessServices> services = Project.Instance.m_ProcessList;
            if (services != null)
            {
                foreach (ProcessServices service in services)
                {
                    if (service == null) continue;

                    string processName = service.process != null && service.process.processInfo != null
                        ? service.process.processInfo.ProcessName
                        : "未知流程";
                    if (service.GetThreadStatus() || service.IsExecuting || !service.WaitIdle(0))
                    {
                        reason = "流程仍在运行或执行中：" + processName + "。";
                        return false;
                    }
                }
            }

            BaseProDevice device = Project.Instance.baseProDevice;
            if (device != null && device.m_DicCamOperaParam != null)
            {
                foreach (KeyValuePair<int, BaseProParam> pair in device.m_DicCamOperaParam)
                {
                    BaseProParam param = pair.Value;
                    if (param == null) continue;

                    string camName = string.IsNullOrEmpty(param.strCamreaName)
                        ? ("相机" + pair.Key)
                        : param.strCamreaName;

                    // 只检查真正的待消费帧队列；DieCutParam.imageInfos 是拼大图滚动窗口（固定保留最近 2 帧），
                    // 不代表待处理缓存，不能纳入空闲判定。
                    int frameCount = param.QueueGrabImage.Count
                                   + param.alreadyDealGrabImage.Count
                                   + param.Queue3DImage.Count
                                   + param.alreadyDealGrabImage3D.Count;
                    if (frameCount > 0)
                    {
                        reason = "仍有图片缓存未处理：" + camName + " " + frameCount + " 帧。";
                        return false;
                    }
                }
            }

            reason = null;
            return true;
        }

        public abstract event Action RefreshToolView;
        public abstract event Action RefreshView;
        public abstract event Action InitView;
        public abstract List<StatusLabelItem>  GetStatusBarInfo();

        public abstract bool StartFilmRoll(string filmRollName);

        public abstract bool StopFilmRoll();

        public abstract void Reset();

        public abstract bool StartRun();

        public abstract bool StopRun();

        public abstract void DataSave();

        public abstract void DataProcess();

        public abstract void Communication();

        public abstract void ClearCutData(bool isSendPLC);

        public abstract void Udpate();

        /// <summary>配方发布后同步服务端从配方派生的运行参数；默认无操作，由机型覆盖。</summary>
        public virtual void ApplyRecipeChange() { }


        /// <summary>
        /// 报警复位
        /// </summary>
        public abstract void AlarmReset();

        /// <summary>
        /// 发送停机报警
        /// </summary>
        public abstract void SendStopAlarm(int index);

        /// <summary>
        /// 发送停机报警
        /// </summary>
        public abstract void SendStopAlarm(string msg);

        /// <summary>
        /// 发送报警
        /// </summary>
        public abstract void SendAlarm(int index);

        /// <summary>
        /// 发送报警
        /// </summary>
        public abstract void SendAlarm(string msg);
    }
}
