using Plugin.FastDefectCoat.Core.Visualization;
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

        [ThreadStatic]
        private static float[] tlsEstimateBuffer;
        [ThreadStatic]
        private static int[] tlsNegOneLabels;

        private static float[] EnsureEstimateBuffer(int capacity)
        {
            float[] buffer = tlsEstimateBuffer;
            if (buffer == null || buffer.Length < capacity)
            {
                buffer = new float[capacity];
                tlsEstimateBuffer = buffer;
            }
            return buffer;
        }

        public static double EstimateLowThreshold(float[] response, bool[] valid, int width, int height,
            int xMin, int xMax, int yMin, int yMax, double highThreshold, double maxLowRatio)
        {
            if (response == null || valid == null || highThreshold <= 0) return 0;
            if (maxLowRatio < MinLowRatio) maxLowRatio = MinLowRatio;
            if (maxLowRatio > 0.95) maxLowRatio = 0.95;
            int area = Math.Max(16, (xMax - xMin) * (yMax - yMin));
            float[] buffer = EnsureEstimateBuffer(area);
            int count = CollectEstimateSamples(response, valid, width, xMin, xMax, yMin, yMax,
                (float)highThreshold, buffer, out float minVal, out float maxVal);
            if (count < 16)
            {
                count = CollectEstimateSamples(response, valid, width, xMin, xMax, yMin, yMax,
                    float.PositiveInfinity, buffer, out minVal, out maxVal);
            }
            double low = 0;
            if (count > 0)
            {
                int mid = count / 2;
                bool even = (count & 1) == 0;
                int[] ranks = FastOrderStatistic.TlsRanks(2);
                float[] results = FastOrderStatistic.TlsResults(2);
                int rankCount = even ? 2 : 1;
                if (even) { ranks[0] = mid - 1; ranks[1] = mid; }
                else ranks[0] = mid;
                FastOrderStatistic.SelectBatch(buffer, count, minVal, maxVal, ranks, rankCount, results);
                double median = even ? ((double)results[0] + results[1]) * 0.5 : results[0];
                float madMin, madMax;
                int madDegree = count >= 4096 ? ParallelWork.ResolveDegree(count, 4096) : 1;
                if (madDegree > 1)
                {
                    float[] partMin = new float[madDegree];
                    float[] partMax = new float[madDegree];
                    int chunk = (count + madDegree - 1) / madDegree;
                    ParallelWork.Run(madDegree, 1, System.Threading.CancellationToken.None, ci =>
                    {
                        int start = ci * chunk;
                        int end = Math.Min(count, start + chunk);
                        float localMin = float.PositiveInfinity;
                        float localMax = float.NegativeInfinity;
                        for (int i = start; i < end; i++)
                        {
                            float d = (float)Math.Abs((double)buffer[i] - median);
                            buffer[i] = d;
                            if (d < localMin) localMin = d;
                            if (d > localMax) localMax = d;
                        }
                        partMin[ci] = localMin;
                        partMax[ci] = localMax;
                    });
                    madMin = partMin[0];
                    madMax = partMax[0];
                    for (int ci = 1; ci < madDegree; ci++)
                    {
                        if (partMin[ci] < madMin) madMin = partMin[ci];
                        if (partMax[ci] > madMax) madMax = partMax[ci];
                    }
                }
                else
                {
                    float firstMad = (float)Math.Abs((double)buffer[0] - median);
                    buffer[0] = firstMad;
                    madMin = firstMad;
                    madMax = firstMad;
                    for (int i = 1; i < count; i++)
                    {
                        float d = (float)Math.Abs((double)buffer[i] - median);
                        buffer[i] = d;
                        if (d < madMin) madMin = d;
                        if (d > madMax) madMax = d;
                    }
                }
                FastOrderStatistic.SelectBatch(buffer, count, madMin, madMax, ranks, rankCount, results);
                double mad = even ? ((double)results[0] + results[1]) * 0.5 : results[0];
                low = median + BackgroundSigmaMultiplier * 1.4826 * mad;
            }
            double floor = highThreshold * MinLowRatio;
            double cap = highThreshold * maxLowRatio;
            if (low < floor) low = floor;
            if (low > cap) low = cap;
            if (low >= highThreshold) low = highThreshold * 0.5;
            return low;
        }

        private static int CollectEstimateSamples(float[] response, bool[] valid, int width,
            int xMin, int xMax, int yMin, int yMax, float upperExclusive, float[] buffer,
            out float minVal, out float maxVal)
        {
            int count = 0;
            minVal = float.MaxValue;
            maxVal = float.MinValue;
            for (int y = yMin; y < yMax; y++)
            {
                int off = y * width;
                for (int x = xMin; x < xMax; x++)
                {
                    int idx = off + x;
                    if (!valid[idx]) continue;
                    float v = response[idx];
                    if (float.IsNaN(v) || float.IsInfinity(v) || v >= upperExclusive) continue;
                    buffer[count++] = v;
                    if (v < minVal) minVal = v;
                    if (v > maxVal) maxVal = v;
                }
            }
            return count;
        }

        public static HysteresisExtractResult Extract(float[] response, sbyte[] sign, bool[] valid,
            int width, int height, int xMin, int xMax, int yMin, int yMax,
            double highThreshold, double lowThreshold, bool requireSameSign)
        {
            return Extract(response, sign, valid, width, height, xMin, xMax, yMin, yMax,
                highThreshold, lowThreshold, requireSameSign, null, null, null);
        }

        public static HysteresisExtractResult Extract(float[] response, sbyte[] sign, bool[] valid,
            int width, int height, int xMin, int xMax, int yMin, int yMax,
            double highThreshold, double lowThreshold, bool requireSameSign,
            int[] labelsBuffer, bool[] visitedBuffer, int[] queueBuffer)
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
            int[] negOne = tlsNegOneLabels;
            if (negOne == null || negOne.Length < n)
            {
                negOne = new int[n];
                for (int i = 0; i < n; i++) negOne[i] = -1;
                tlsNegOneLabels = negOne;
            }
            int[] labels = labelsBuffer != null && labelsBuffer.Length >= n ? labelsBuffer : new int[n];
            Array.Copy(negOne, labels, n);
            int[] queue = queueBuffer != null && queueBuffer.Length >= n ? queueBuffer : new int[n];

            for (int sy = yMin; sy < yMax; sy++)
            {
                int rowOff = sy * width;
                for (int sx = xMin; sx < xMax; sx++)
                {
                    int startIdx = rowOff + sx;
                    if (labels[startIdx] != -1 || !valid[startIdx]) continue;
                    float startResp = response[startIdx];
                    if (float.IsNaN(startResp) || startResp < highThreshold) continue;
                    sbyte seedSign = sign != null ? sign[startIdx] : (sbyte)0;
                    if (requireSameSign && seedSign == 0) continue;

                    int regionId = result.Regions.Count;
                    int head = 0, tail = 0;
                    queue[tail++] = startIdx;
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
                                if (labels[nIdx] != -1 || !valid[nIdx]) continue;
                                float nr = response[nIdx];
                                if (float.IsNaN(nr) || nr < lowThreshold) continue;
                                if (requireSameSign && sign != null && sign[nIdx] != seedSign) continue;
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
