using System;
using System.Collections.Generic;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>滞回连通提取出的单个区域统计。</summary>
    internal sealed class HysteresisRegion
    {
        public int Id;
        public int Area;
        public int MinX;
        public int MaxX;
        public int MinY;
        public int MaxY;
        public int PeakX;
        public int PeakY;
        public float Peak;
        public sbyte PeakSign;
        public float SumResponse;
    }

    /// <summary>滞回连通提取结果，含逐像素区域编号（-1=未归属）。</summary>
    internal sealed class HysteresisExtractResult
    {
        public readonly List<HysteresisRegion> Regions = new List<HysteresisRegion>();
        public int[] Labels;
        public double HighThreshold;
        public double LowThreshold;
    }

    /// <summary>
    /// 离线原型公共滞回连通提取器：高阈值放种子，低阈值沿响应场 8 邻域生长，
    /// 屏蔽/无效/越界像素阻断连通；低阈值按有效非种子响应的中值 + 3*1.4826*MAD 估算并限制在上下限内。
    /// </summary>
    internal static class HysteresisRegionExtractor
    {
        private const double BackgroundSigmaMultiplier = 3.0;
        private const double MinLowRatio = 0.1;

        public static double EstimateLowThreshold(float[] response, bool[] valid, int width, int height,
            int xMin, int xMax, int yMin, int yMax, double highThreshold, double maxLowRatio)
        {
            if (response == null || valid == null || highThreshold <= 0) return 0;
            if (maxLowRatio < MinLowRatio) maxLowRatio = MinLowRatio;
            if (maxLowRatio > 0.95) maxLowRatio = 0.95;
            List<float> values = new List<float>(Math.Max(16, (xMax - xMin) * (yMax - yMin) / 8));
            for (int y = yMin; y < yMax; y++)
            {
                int off = y * width;
                for (int x = xMin; x < xMax; x++)
                {
                    int idx = off + x;
                    if (!valid[idx]) continue;
                    float v = response[idx];
                    if (float.IsNaN(v) || float.IsInfinity(v) || v >= highThreshold) continue;
                    values.Add(v);
                }
            }
            if (values.Count < 16)
            {
                values.Clear();
                for (int y = yMin; y < yMax; y++)
                {
                    int off = y * width;
                    for (int x = xMin; x < xMax; x++)
                    {
                        int idx = off + x;
                        if (!valid[idx]) continue;
                        float v = response[idx];
                        if (!float.IsNaN(v) && !float.IsInfinity(v)) values.Add(v);
                    }
                }
            }
            double low = 0;
            if (values.Count > 0)
            {
                double median = MedianOf(values);
                List<float> dev = new List<float>(values.Count);
                for (int i = 0; i < values.Count; i++)
                    dev.Add((float)Math.Abs(values[i] - median));
                double mad = MedianOf(dev);
                low = median + BackgroundSigmaMultiplier * 1.4826 * mad;
            }
            double floor = highThreshold * MinLowRatio;
            double cap = highThreshold * maxLowRatio;
            if (low < floor) low = floor;
            if (low > cap) low = cap;
            if (low >= highThreshold) low = highThreshold * 0.5;
            return low;
        }

        private static double MedianOf(List<float> values)
        {
            int count = values.Count;
            if (count == 0) return 0;
            float[] arr = values.ToArray();
            int mid = count / 2;
            float hi = SelectKth(arr, 0, count - 1, mid);
            if ((count & 1) == 1) return hi;
            float lo = SelectKth(arr, 0, count - 1, mid - 1);
            return ((double)lo + (double)hi) * 0.5;
        }

        private static float SelectKth(float[] data, int left, int right, int k)
        {
            while (left < right)
            {
                float pivot = data[(left + right) >> 1];
                int i = left, j = right;
                while (i <= j)
                {
                    while (data[i] < pivot) i++;
                    while (data[j] > pivot) j--;
                    if (i <= j)
                    {
                        float tmp = data[i];
                        data[i] = data[j];
                        data[j] = tmp;
                        i++;
                        j--;
                    }
                }
                if (k <= j) right = j;
                else if (k >= i) left = i;
                else break;
            }
            return data[k];
        }

        public static HysteresisExtractResult Extract(float[] response, sbyte[] sign, bool[] valid,
            int width, int height, int xMin, int xMax, int yMin, int yMax,
            double highThreshold, double lowThreshold, bool requireSameSign)
        {
            HysteresisExtractResult result = new HysteresisExtractResult
            {
                HighThreshold = highThreshold,
                LowThreshold = lowThreshold
            };
            if (response == null || valid == null || width <= 0 || height <= 0) return result;
            if (xMin < 0) xMin = 0;
            if (yMin < 0) yMin = 0;
            if (xMax > width) xMax = width;
            if (yMax > height) yMax = height;
            if (xMax <= xMin || yMax <= yMin) return result;
            int n = width * height;
            int[] labels = new int[n];
            for (int i = 0; i < n; i++) labels[i] = -1;
            bool[] visited = new bool[n];
            int[] queue = new int[n];

            for (int sy = yMin; sy < yMax; sy++)
            {
                int rowOff = sy * width;
                for (int sx = xMin; sx < xMax; sx++)
                {
                    int startIdx = rowOff + sx;
                    if (visited[startIdx] || !valid[startIdx]) continue;
                    float startResp = response[startIdx];
                    if (float.IsNaN(startResp) || startResp < highThreshold) continue;
                    sbyte seedSign = sign != null ? sign[startIdx] : (sbyte)0;
                    if (requireSameSign && seedSign == 0) continue;

                    int regionId = result.Regions.Count;
                    int head = 0, tail = 0;
                    queue[tail++] = startIdx;
                    visited[startIdx] = true;
                    labels[startIdx] = regionId;
                    int area = 0, minX = sx, maxX = sx, minY = sy, maxY = sy;
                    float peak = 0f;
                    int peakIdx = startIdx;
                    float sum = 0f;
                    while (head < tail)
                    {
                        int cur = queue[head++];
                        int cy = cur / width;
                        int cx = cur - cy * width;
                        float rv = response[cur];
                        area++;
                        sum += rv;
                        if (cx < minX) minX = cx;
                        if (cx > maxX) maxX = cx;
                        if (cy < minY) minY = cy;
                        if (cy > maxY) maxY = cy;
                        if (rv > peak)
                        {
                            peak = rv;
                            peakIdx = cur;
                        }
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int ny = cy + dy;
                            if (ny < yMin || ny >= yMax) continue;
                            int nRow = ny * width;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dy == 0) continue;
                                int nx = cx + dx;
                                if (nx < xMin || nx >= xMax) continue;
                                int nIdx = nRow + nx;
                                if (visited[nIdx] || !valid[nIdx]) continue;
                                float nr = response[nIdx];
                                if (float.IsNaN(nr) || nr < lowThreshold) continue;
                                if (requireSameSign && sign != null && sign[nIdx] != seedSign) continue;
                                visited[nIdx] = true;
                                labels[nIdx] = regionId;
                                queue[tail++] = nIdx;
                            }
                        }
                    }

                    sbyte peakSign = sign != null ? sign[peakIdx] : seedSign;
                    result.Regions.Add(new HysteresisRegion
                    {
                        Id = regionId,
                        Area = area,
                        MinX = minX,
                        MaxX = maxX,
                        MinY = minY,
                        MaxY = maxY,
                        PeakX = peakIdx - (peakIdx / width) * width,
                        PeakY = peakIdx / width,
                        Peak = peak,
                        PeakSign = peakSign,
                        SumResponse = sum
                    });
                }
            }
            result.Labels = labels;
            return result;
        }
    }
}
