using System;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>
    /// 结构分析工作区：集中管理平滑、导数与结构帧缓冲，按容量增长并复用，避免每帧分配整幅大数组。
    /// 检测热路径使用线程本地实例；界面/离线快照路径使用独立实例，避免跨帧覆盖。
    /// </summary>
    internal sealed class GrayStructureWorkspace
    {
        [ThreadStatic]
        private static GrayStructureWorkspace tlsWorkspace;

        public int Capacity;
        public int Width;
        public int Height;

        public float[] Baseline;
        public float[] Residual;
        public float[] Hp;
        public float[] Noise;
        public float[] TempA;
        public float[] TempB;
        public float[] TempC;
        public float[] TempD;
        public float[] Ixx;
        public float[] Iyy;
        public float[] Ixy;
        public float[] Weight;
        public float[] Weight2;
        public bool[] ValidFloat;

        public GrayStructureFrame Frame;

        public static GrayStructureWorkspace Acquire(bool reuseBuffers, int pixels, int width, int height)
        {
            GrayStructureWorkspace ws;
            if (reuseBuffers)
            {
                ws = tlsWorkspace;
                if (ws == null)
                {
                    ws = new GrayStructureWorkspace();
                    tlsWorkspace = ws;
                }
            }
            else
            {
                ws = new GrayStructureWorkspace();
            }
            ws.Ensure(pixels, width, height);
            return ws;
        }

        public void Ensure(int pixels, int width, int height)
        {
            if (pixels < 1) pixels = 1;
            Width = width;
            Height = height;
            if (Capacity < pixels)
            {
                Capacity = pixels;
                Baseline = new float[pixels];
                Residual = new float[pixels];
                Hp = new float[pixels];
                Noise = new float[pixels];
                TempA = new float[pixels];
                TempB = new float[pixels];
                TempC = new float[pixels];
                TempD = new float[pixels];
                Ixx = new float[pixels];
                Iyy = new float[pixels];
                Ixy = new float[pixels];
                Weight = new float[pixels];
                Weight2 = new float[pixels];
                ValidFloat = new bool[pixels];
                Frame = new GrayStructureFrame
                {
                    Width = width,
                    Height = height,
                    LineZ = new float[pixels],
                    BlobZ = new float[pixels],
                    CombinedZ = new float[pixels],
                    LineHeight = new float[pixels],
                    BlobHeight = new float[pixels],
                    CombinedHeight = new float[pixels],
                    LineContrastGray = new float[pixels],
                    BlobContrastGray = new float[pixels],
                    OrientationCos2 = new float[pixels],
                    OrientationSin2 = new float[pixels],
                    Coherence = new float[pixels],
                    SupportLength = new float[pixels],
                    SupportRatio = new float[pixels],
                    LineScale = new byte[pixels],
                    BlobScale = new byte[pixels],
                    DominantType = new byte[pixels],
                    Polarity = new sbyte[pixels],
                    LocalNoise = new float[pixels],
                    UnifiedCoarseZ = new float[pixels],
                    UnifiedZ = new float[pixels],
                    UnifiedHeight = new float[pixels],
                    UnifiedDogScale = new byte[pixels]
                };
            }
            Frame.Width = width;
            Frame.Height = height;
            Frame.HasNativeUnified = false;
        }
    }
}
