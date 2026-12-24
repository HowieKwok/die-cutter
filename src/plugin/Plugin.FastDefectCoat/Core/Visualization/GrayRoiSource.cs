using System;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>
    /// 图像像素坐标下的 ROI 或屏蔽矩形，四坐标与 Rectangle1 参数含义一致。
    /// 纯数据结构，不依赖 HALCON/WPF，便于算法自检直接使用。
    /// </summary>
    public struct RoiRect
    {
        public double Row1;
        public double Col1;
        public double Row2;
        public double Col2;

        public RoiRect(double row1, double col1, double row2, double col2)
        {
            Row1 = row1;
            Col1 = col1;
            Row2 = row2;
            Col2 = col2;
        }
    }

    /// <summary>
    /// 已裁剪检测 ROI 的原始灰度缓冲，行优先排列。
    /// 8 位图走 GrayBytes（1 字节/像素，避免扩成 float 占 4 倍内存）；非 8 位图走 Gray（float）。
    /// 两者至少有一个且长度不小于 Width*Height；坐标 Row0/Col0 为该 ROI 在整图中的左上角像素。
    /// </summary>
    public sealed class GrayRoiSource
    {
        public int Row0 { get; set; }
        public int Col0 { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public float[] Gray { get; set; }
        public byte[] GrayBytes { get; set; }
        /// <summary>零拷贝模式：指向整图 ROI 左上角像素的首地址；仅当 Gray/GrayBytes 均缺失时使用。</summary>
        public IntPtr PixelPointer { get; set; }
        /// <summary>整图行步长（像素），指针模式按行读取用。</summary>
        public int Stride { get; set; }
        /// <summary>指针模式像素类型：false=byte，true=float。</summary>
        public bool PixelIsFloat { get; set; }

        /// <summary>是否存在可用的原生内存指针视图。</summary>
        public bool HasNativePointer => PixelPointer != IntPtr.Zero && Stride > 0 && Width > 0 && Height > 0;

        /// <summary>
        /// 把指针视图按行拷贝为托管 byte 缓冲；非指针或 float 指针模式原样返回。
        /// 只用于原生不可用或位置跟随旋转等兜底路径，检测热路径不要调用。
        /// </summary>
        public GrayRoiSource MaterializeCopy()
        {
            if (!HasNativePointer || PixelIsFloat) return this;
            int count = Width * Height;
            byte[] bytes = new byte[count];
            IntPtr rowPtr = PixelPointer;
            for (int r = 0; r < Height; r++)
            {
                System.Runtime.InteropServices.Marshal.Copy(rowPtr, bytes, r * Width, Width);
                rowPtr = IntPtr.Add(rowPtr, Stride);
            }
            return new GrayRoiSource
            {
                Row0 = Row0,
                Col0 = Col0,
                Width = Width,
                Height = Height,
                GrayBytes = bytes
            };
        }
    }
}
