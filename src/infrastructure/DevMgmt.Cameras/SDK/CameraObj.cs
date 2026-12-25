using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using DevMgmt.Cameras.Models;
using FrameCommunity;
using FrameCommunity.Data;
using HalconDotNet;

using IKapBoardClassLibrary;
using LogTool;


namespace DevMgmt.Cameras.SDK
{

    public abstract class CameraObj
    {
        #region filed
        // 注意：本属性非 virtual，CameraHKControl/CameraHIK 等子类用同名属性遮蔽了它，
        // 通过 CameraObj 引用读到的可能不是真实连接状态。判断连接请统一用 CameraDev.ConnStatus。
        protected bool connStatus = true;
        public  bool ConnStatus
        {
            get { return connStatus; }
            set { connStatus = value; }                
        }
        #endregion


        public delegate void delegateCallBack();
        public delegate void delegateDeviceEventGrabed(long currentFrame);
        /// <summary>
        /// 相机回调结束事件
        /// </summary>
        public delegateCallBack CamCallbackEndEvent;

        /// <summary>
        /// 相机回调开始事件（取到图、开始解码时触发）。
        /// 声明成真正的 event：它由多个使用方分别 +=，
        /// 若保持委托字段，后注册的会静默覆盖前一个。
        /// </summary>
        public event delegateDeviceEventGrabed CamCallbackStartEvent;

        /// <summary>
        /// 子类取到图时调用，触发全部订阅者。
        /// event 只能在声明类内部 raise，子类统一走这个方法。
        /// </summary>
        protected void RaiseCamCallbackStart(long currentFrame)
        {
            CamCallbackStartEvent?.Invoke(currentFrame);
        }

        /// <summary>
        /// 帧开始回调事件
        /// 有些相机可能存在有些不存在，注意使用
        /// </summary>
        public delegateDeviceEventGrabed FrameStartEvent;
      

        /// <summary>
        /// 相机ID
        /// </summary>
        public int CamID = -1;

        public int m_nCount = 0;

        public bool bIs3D = false;



        /// <summary>
        /// 相机回调计数
        /// </summary>
        public long GrabCount = 0;

        /// <summary>
        /// 图像回调报警
        /// </summary>
        public bool ImageCallbackAlarm = false;

        double deep_min;
        double deep_max;


        public struct SurfacePointRGB
        {
            public double x;
            public double y;
            public double z;
            public byte r;
            public byte g;
            public byte b;
        }


        public struct SurfacePoint
        {
            public double x;
            public double y;
            public double z;

            public SurfacePoint(double x, double y, double z)
            {
                this.x = x;
                this.y = y;
                this.z = z;
            }

            public void Clear()
            {
                x = 0;
                y = 0;
                z = 0;
            }
        }

        //与存图序列化有关,3D相机使用
        [Serializable]
        public struct Cam_Calibration
        {
            public int ImageWidth;
            public int ImageHeight;
            public double xResolution;
            public double yResolution;
            public double zResolution;
            public double xOffset;
            public double yOffset;
            public double zOffset;

            public Cam_Calibration(int width = 0, int height = 0, double x_resolution = 0, double y_resolution = 0, double z_resolution = 0,
                                    double x_offset = 0, double y_offset = 0, double z_offset = 0)
            {
                ImageWidth = width;
                ImageHeight = height;
                xResolution = x_resolution;
                yResolution = y_resolution;
                zResolution = z_resolution;
                xOffset = x_offset;
                yOffset = y_offset;
                zOffset = z_offset;
            }

            public Cam_Calibration(Cam_Calibration calibration)
            {
                ImageWidth = calibration.ImageWidth;
                ImageHeight = calibration.ImageHeight;
                xResolution = calibration.xResolution;
                yResolution = calibration.yResolution;
                zResolution = calibration.zResolution;
                xOffset = calibration.xOffset;
                yOffset = calibration.yOffset;
                zOffset = calibration.zOffset;
            }

            public void Clear()
            {
                ImageWidth = 0;
                ImageHeight = 0;
                xResolution = 0;
                yResolution = 0;
                zResolution = 0;
                xOffset = 0;
                yOffset = 0;
                zOffset = 0;
            }
        }


        #region menber   

        /// <summary>
        /// 传递出的图像
        /// </summary>
        public virtual HObject Image
        {
            get;
        }
        public virtual QueuePackage<ImageInfo> QueueGrabImage
        {
            get;
            //set;         
        }

        public virtual QueuePackage<SurfacePoint[]> QueueGrabSurface
        {
            get;
        }

      

        /// <summary>
        /// 图像存在标志位
        /// </summary>
        public virtual bool IsExist
        {
            get;
            set;
        }

        /// <summary>
        /// 相机是状态。抽象属性，由各相机子类按内部采集标志实现。
        /// </summary>
        public abstract bool IsCameraStatue
        {
            get;
        }


        /// <summary>
        /// 相机是否打开
        /// </summary>
        public virtual bool IsCameraOpen
        {
            get;
        }


        #endregion

        #region function

        /// <summary>
        /// 打开相机
        /// </summary>
        /// <returns></returns>
        public abstract bool OpenCam();


        /// <summary>
        /// 初始化相机
        /// </summary>
        /// <returns></returns>
        public abstract bool InitCam();

        /// <summary>
        /// 开始采集图像
        /// </summary>
        /// <returns></returns>
        public abstract bool StartGrabImage();


        /// <summary>
        /// 停止采集
        /// </summary>
        /// <returns></returns>
        public abstract bool StopGrabImage();


        /// <summary>
        /// 释放相机
        /// </summary>
        /// <returns></returns>
        public abstract void DestroyCam();

        /// <summary>
        /// 销毁资源
        /// </summary>
        public abstract void DestroyObjects2();
        /// <summary>
        /// 设置触发模式,，mode = 0 设置内触发模式；mode = 1 设置外触发模式
        /// </summary>
        /// <returns></returns>
        public abstract bool SetTriggerMode(int mode);


        /// <summary>
        /// 设置触发源  0 - Line0，4 - Counter， 7 - Software;
        /// </summary>
        /// <param name="mode"></param>
        /// <returns></returns>
        public virtual bool SetTriggerSource(int mode) { return true; }
        /// <summary>
        /// 设置相机取流开始或停止
        /// </summary>
        /// <param name="bStart"></param>
        /// <returns></returns>
        public abstract bool SetGrabState(bool bStart);


        /// <summary>
        /// 获取触发源或触发模式,虚方法，可重载
        /// <returns>返回当前值</returns>
        public virtual void GetCammerMode()
        {
            ;
        }
        /// <summary>
        /// 获取曝光时间和增益，可重载
        /// <returns>返回当前值</returns>
        public virtual float GetCameraExposure()
        {
            return 0;
        }


        /// <summary>
        /// 设置触发源或触发模式
        /// </summary>
        public virtual void SetTriggerSource() {; }


        /// <summary>
        /// 设置相机曝光参数
        /// </summary>
        public virtual void SetCameraExposure() {; }


        /// <summary>
        ///  获取相机曝光时间
        /// </summary>
        public virtual float GetGain() { return 0; }

        /// <summary>
        ///  设置相机曝光时间
        /// </summary>
        public abstract bool SetGain(float gain);

        #region MER

        /// <summary>
        /// 获取触发源或触发模式 显示重载
        /// </summary>
        /// <param name="strFeatureName">输入需要获得的对象</param>
        /// <param name="enumEntryList">ref 对象的枚举</param>
        /// <returns>返回当前值</returns>
        public virtual string GetCammerMode(string strFeatureName, ref List<string> enumEntryList) { return null; }


        /// <summary>
        /// 获取曝光时间和增益
        /// </summary>
        /// <returns></returns>
        public virtual string GetCameraExposure(string message) { return null; }

        /// <summary>
        /// 设置相机参数
        /// </summary>
        public virtual void SetCameraMode(string message, string value) {; }

        /// <summary>
        /// 设置相机触发模式
        /// </summary>
        /// <param name="message"></param>
        /// <param name="value"></param>
        public virtual bool SetCameraExposure(float exptime) { return true; }

      

        //2021-11-09,lfh
        /// <summary>
        /// 采集是否完成
        /// </summary>
        /// <returns></returns>
        public virtual bool GrabDone()
        {
            return true;
        }


        public virtual float GetTriggerTime() { return 0; }


        public virtual bool SetTriggerDelayTime(float fTime) { return true; }

        public virtual float GetTriggerDelayTime() { return 0; }


        /// <summary>
        /// 设置相机采集行高
        /// </summary>
        public virtual bool SetYLenght(float YLength, string IP_Address)
        {
            return true;
        }


        /// <summary>
        /// 设置相机工作站
        /// </summary>
        public virtual bool SetYLenght1(string JobName)
        {
            return true;
        }

        #endregion

        #endregion

        /// <summary>
        /// 软触发
        /// </summary>
        /// <returns></returns>
        public virtual bool SoftwareTrigger() { return false; }


        /// <summary>
        /// 设置最小深度
        /// </summary>
        public virtual double SetDeepMin
        {
            get { return deep_min; }
            set
            { deep_min = value; }
        }

        /// <summary>
        /// 设置最大深度
        /// </summary>
        public virtual double SetDeepMax
        {
            get { return deep_max; }
            set
            { deep_max = value; }
        }


        /// <summary>
        /// 设置软件触发IO
        /// </summary>
        /// <param name="nValue"></param>
        /// <returns>0:失败，1成功</returns>
        public virtual int OutIO(int nValue)
        {
            return 0;
        }


        public void Write_Log(string strLog)
        {
            switch (CamID)
            {
                case 0:
                    Log4netRecord.RunLog.Info(strLog);
                    break;
                case 1:
                    Log4netRecord.RunLog.Info(strLog);
                    break;
                case 2:
                    Log4netRecord.RunLog.Info(strLog);
                    break;
                case 3:
                    Log4netRecord.RunLog.Info(strLog);
                    break;
            }
        }

        public virtual bool TryGetEncoderValue(out long encoderValue)
        {
            encoderValue = 0;
            return false;
        }

        public virtual bool ResetEncoderCounter()
        {
            return false;
        }
    }
}
