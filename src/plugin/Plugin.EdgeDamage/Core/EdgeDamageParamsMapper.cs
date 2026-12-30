using Frame_Core.pluginParams;
using Plugin.EdgeDamage.Models;
using System.Collections.Generic;

namespace Plugin.EdgeDamage.Core
{
    /// <summary>在框架参数 ParamsEdgeDamage、算法运行时 DTO 与算法结果之间做映射。</summary>
    public static class EdgeDamageParamsMapper
    {
        public static EdgeDamageParams ToRuntime(ParamsEdgeDamage source)
        {
            EdgeDamageParams target = new EdgeDamageParams();
            if (source == null) return target;

            target.InputImage = source.ho_Image;
            target.EnablePositionFollow = source.m_bUsePositionFollow;
            target.MeasureThreshold = source.m_fMeasureThreshold;
            target.MeasureSigma = source.m_fMeasureSigma;
            target.Polarity = (EdgePolarity)source.m_nEdgePolarity;
            target.Select = (EdgeSelect)source.m_nEdgeSelect;
            target.PointInterval = source.m_fPointInterval;
            target.FitMaxDistance = source.m_fFitMaxDistance;
            target.MinPointDistance = source.m_fMinPointDistance;
            target.MaxPointDistance = source.m_fMaxPointDistance;
            target.BaseRow = source.m_fBaseRow;
            target.BaseCol = source.m_fBaseCol;
            target.BaseAngle = source.m_fBaseAngle;
            target.CurrentRow = source.m_fCurrentRow;
            target.CurrentCol = source.m_fCurrentCol;
            target.CurrentAngle = source.m_fCurrentAngle;

            target.Rois = new List<EdgeDamageRoi>();
            if (source.m_lRoiParams != null)
            {
                foreach (EdgeDamageRoiParam item in source.m_lRoiParams)
                {
                    if (item == null) continue;
                    target.Rois.Add(new EdgeDamageRoi
                    {
                        Enabled = item.m_bIsEnable,
                        Index = item.m_nDisplayNo,
                        Name = item.m_strRoiName,
                        CenterRow = item.m_fCenterRow,
                        CenterCol = item.m_fCenterCol,
                        AngleDeg = item.m_fAngleDeg,
                        Length1 = item.m_fLength1,
                        Length2 = item.m_fLength2
                    });
                }
            }
            return target;
        }

        public static void ApplyToFrame(EdgeDamageParams source, ParamsEdgeDamage target)
        {
            if (source == null || target == null) return;

            target.m_bUsePositionFollow = source.EnablePositionFollow;
            target.m_fMeasureThreshold = source.MeasureThreshold;
            target.m_fMeasureSigma = source.MeasureSigma;
            target.m_nEdgePolarity = (int)source.Polarity;
            target.m_nEdgeSelect = (int)source.Select;
            target.m_fPointInterval = source.PointInterval;
            target.m_fFitMaxDistance = source.FitMaxDistance;
            target.m_fMinPointDistance = source.MinPointDistance;
            target.m_fMaxPointDistance = source.MaxPointDistance;
            target.m_fBaseRow = source.BaseRow;
            target.m_fBaseCol = source.BaseCol;
            target.m_fBaseAngle = source.BaseAngle;
            target.m_fCurrentRow = source.CurrentRow;
            target.m_fCurrentCol = source.CurrentCol;
            target.m_fCurrentAngle = source.CurrentAngle;

            if (target.m_lRoiParams == null) target.m_lRoiParams = new List<EdgeDamageRoiParam>();
            else target.m_lRoiParams.Clear();
            if (source.Rois != null)
            {
                foreach (EdgeDamageRoi item in source.Rois)
                {
                    if (item == null) continue;
                    target.m_lRoiParams.Add(new EdgeDamageRoiParam
                    {
                        m_nDisplayNo = item.Index,
                        m_bIsEnable = item.Enabled,
                        m_strRoiName = item.Name,
                        m_fCenterRow = item.CenterRow,
                        m_fCenterCol = item.CenterCol,
                        m_fAngleDeg = item.AngleDeg,
                        m_fLength1 = item.Length1,
                        m_fLength2 = item.Length2
                    });
                }
            }
        }

        public static void ApplyResult(EdgeDamageResult result, ParamsEdgeDamage target)
        {
            if (target == null) return;

            ReleaseOutputHObjects(target);
            target.m_bRunSuccess = result != null && result.Success;
            target.m_bIsFind = result != null && result.BrokenPoints.Count > 0;
            target.m_bIsOK = result != null && result.Success && result.IsOK;
            target.m_nBrokenCount = result == null ? 0 : result.BrokenPoints.Count;
            target.m_fElapsedMs = result == null ? 0 : result.ElapsedMs;
            target.m_strRunMessage = result == null ? "未执行" : result.Message;
            if (result == null) return;

            if (result.ResultImage != null && result.ResultImage.IsInitialized())
                target.m_ho_OutResultImage = result.ResultImage.CopyObj(1, -1);
            if (result.FitLines != null && result.FitLines.IsInitialized())
                target.m_ho_OutFitLines = result.FitLines.CopyObj(1, -1);
            if (result.BrokenPointsXld != null && result.BrokenPointsXld.IsInitialized())
                target.m_ho_OutBrokenPoints = result.BrokenPointsXld.CopyObj(1, -1);
            if (result.EdgePointsXld != null && result.EdgePointsXld.IsInitialized())
                target.m_ho_OutEdgePoints = result.EdgePointsXld.CopyObj(1, -1);
            if (result.RoiContours != null && result.RoiContours.IsInitialized())
                target.m_ho_OutRoiContours = result.RoiContours.CopyObj(1, -1);

            foreach (EdgeDamageBrokenPoint item in result.BrokenPoints)
            {
                target.m_lOutBrokenPoints.Add(new EdgeDamageBrokenPointParam
                {
                    m_nRoiIndex = item.RoiIndex,
                    m_fRow = item.Row,
                    m_fCol = item.Col,
                    m_fDistance = item.Distance
                });
            }
            foreach (EdgeDamageRoiResult item in result.RoiResults)
            {
                target.m_lOutRoiResults.Add(new EdgeDamageRoiResultParam
                {
                    m_nRoiIndex = item.RoiIndex,
                    m_nEdgePointCount = item.EdgePointCount,
                    m_nBrokenCount = item.BrokenCount,
                    m_fLineStartRow = item.LineStartRow,
                    m_fLineStartCol = item.LineStartCol,
                    m_fLineEndRow = item.LineEndRow,
                    m_fLineEndCol = item.LineEndCol
                });
            }
        }

        /// <summary>按需把当前输出 XLD 叠加到原图生成结果图；不参与 ExecuteObj 关键路径，仅界面单次运行/显示调用。</summary>
        public static void RenderResultImage(ParamsEdgeDamage target)
        {
            if (target == null) return;
            target.m_ho_OutResultImage?.Dispose();
            target.m_ho_OutResultImage = null;
            if (target.ho_Image == null || !target.ho_Image.IsInitialized()) return;
            try
            {
                target.m_ho_OutResultImage = EdgeDamageEngine.RenderResultImage(
                    target.ho_Image,
                    target.m_ho_OutRoiContours,
                    target.m_ho_OutFitLines,
                    target.m_ho_OutEdgePoints,
                    target.m_ho_OutBrokenPoints);
            }
            catch
            {
                // 结果图仅用于显示，合成失败时保持为空，不影响检测结果
                target.m_ho_OutResultImage = null;
            }
        }

        /// <summary>释放本插件写入 ParamsEdgeDamage 的输出 HObject，不释放输入 ho_Image。</summary>
        public static void ReleaseOutputHObjects(ParamsEdgeDamage target)
        {
            if (target == null) return;

            target.m_ho_OutResultImage?.Dispose();
            target.m_ho_OutResultImage = null;
            target.m_ho_OutFitLines?.Dispose();
            target.m_ho_OutFitLines = null;
            target.m_ho_OutBrokenPoints?.Dispose();
            target.m_ho_OutBrokenPoints = null;
            target.m_ho_OutEdgePoints?.Dispose();
            target.m_ho_OutEdgePoints = null;
            target.m_ho_OutRoiContours?.Dispose();
            target.m_ho_OutRoiContours = null;

            if (target.m_lOutBrokenPoints == null) target.m_lOutBrokenPoints = new List<EdgeDamageBrokenPointParam>();
            else target.m_lOutBrokenPoints.Clear();
            if (target.m_lOutRoiResults == null) target.m_lOutRoiResults = new List<EdgeDamageRoiResultParam>();
            else target.m_lOutRoiResults.Clear();
        }
    }
}
