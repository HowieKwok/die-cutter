using Plugin.EdgeDamage.Models;
using System;

namespace Plugin.EdgeDamage.Core
{
    /// <summary>位置跟随：把 ROI 从 Base 坐标系刚体变换到 Current 坐标系（与 BlobAnalysis 的跟随公式一致）。</summary>
    public sealed class EdgeDamageFollowTransformer
    {
        private readonly EdgeDamageParams parameters;

        public EdgeDamageFollowTransformer(EdgeDamageParams parameters)
        {
            this.parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        }

        public void TransformPoint(double row, double col, out double outRow, out double outCol)
        {
            if (!parameters.EnablePositionFollow)
            {
                outRow = row;
                outCol = col;
                return;
            }

            double angle = (parameters.CurrentAngle - parameters.BaseAngle) * Math.PI / 180.0;
            double dr = row - parameters.BaseRow;
            double dc = col - parameters.BaseCol;
            double cos = Math.Cos(angle);
            double sin = Math.Sin(angle);
            outRow = parameters.CurrentRow + dr * cos - dc * sin;
            outCol = parameters.CurrentCol + dr * sin + dc * cos;
        }

        public EdgeDamageRoi TransformRoi(EdgeDamageRoi roi)
        {
            if (roi == null) return null;
            EdgeDamageRoi result = roi.Clone();
            if (!parameters.EnablePositionFollow) return result;

            TransformPoint(roi.CenterRow, roi.CenterCol, out double centerRow, out double centerCol);
            result.CenterRow = centerRow;
            result.CenterCol = centerCol;
            result.AngleDeg = roi.AngleDeg + (parameters.CurrentAngle - parameters.BaseAngle);
            return result;
        }
    }
}
