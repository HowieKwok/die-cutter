using Frame_Core;
using Frame_Core.pluginParams;
using HalconDotNet;
using LogTool;
using Plugin.EdgeDamage.Core;
using Plugin.EdgeDamage.Models;
using System;
using System.ComponentModel;
using System.ComponentModel.Composition;

namespace Plugin.EdgeDamage
{
    [Category("边缘破损")]
    [DisplayName("边缘破损检测工具")]
    [Export("EdgeDamageObj", typeof(IPlugin))]
    [PartCreationPolicy(CreationPolicy.NonShared)]
    [Serializable]
    public class EdgeDamageObj : IPlugin
    {
        private readonly IEdgeDamageEngine engine = new EdgeDamageEngine();

        public event EventHandler<PluginExecuteCompletedEventArgs> ExecuteCompleted;

        public ModuleInfo moduleInfo { get; set; } = new ModuleInfo();
        public PluginParamsBase PluginParams { get; set; } = new ParamsEdgeDamage();

        public bool ExecuteObj()
        {
            ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
            if (p == null) return false;
            HOperatorSet.CountSeconds(out HTuple start);
            try
            {
                // 执行前先释放上一次输出，避免运行失败时残留旧 HObject；不释放 p.ho_Image。
                EdgeDamageParamsMapper.ReleaseOutputHObjects(p);

                if (!p.m_bIsEnable)
                {
                    p.m_bRunSuccess = true;
                    p.m_bIsFind = false;
                    p.m_strRunMessage = "边缘破损检测未启用，跳过执行";
                    return true;
                }

                EdgeDamageParams runtime = EdgeDamageParamsMapper.ToRuntime(p);
                EdgeDamageResult result = null;
                try
                {
                    result = engine.Run(p.ho_Image, runtime, false); // 不合成整图结果图，保持关键路径轻量，显示侧按需生成
                    EdgeDamageParamsMapper.ApplyResult(result, p);
                }
                finally
                {
                    // result 是算法层临时结果；ApplyResult 已经把需要的输出 CopyObj 到 ParamsEdgeDamage。
                    result?.Dispose();
                }
            }
            catch (Exception ex)
            {
                p.m_bRunSuccess = false;
                p.m_bIsFind = false;
                p.m_bIsOK = false;
                p.m_strRunMessage = ex.Message;
                Log4netRecord.ErrorLog.Error("EdgeDamage execute failed: " + ex);
                EdgeDamageParamsMapper.ReleaseOutputHObjects(p);
            }

            HOperatorSet.CountSeconds(out HTuple end);
            end = (end - start) * 1000;
            p.m_fElapsedMs = end;
            ExecuteCompleted?.Invoke(
                this,
                new PluginExecuteCompletedEventArgs(
                    p,
                    p.m_bRunSuccess,
                    p.m_strRunMessage,
                    (long)p.m_fElapsedMs));

            return p.m_bRunSuccess;
        }

        public void IniObj()
        {
            ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
            if (p == null) return;
            p.filePath = moduleInfo.filePath;
        }

        public bool saveParams()
        {
            if (PluginParams == null) return false;
            PluginParams.filePath = moduleInfo.filePath;
            return PluginParams.Save();
        }

        public void SetParams(PluginParamsBase param)
        {
            if (param != null) PluginParams = param;
        }

        public void GetResultParams(string varName, object obj)
        {
            // 结果统一从 ParamsEdgeDamage 的输出字段读取。
        }

        public void DisPoseObj()
        {
            ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
            if (p == null) return;

            // 只释放本插件生成的输出 HObject，不释放 ParamsEdgeDamage.ho_Image。
            EdgeDamageParamsMapper.ReleaseOutputHObjects(p);
        }
    }
}
