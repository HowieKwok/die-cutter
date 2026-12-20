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
                for (int i = 0; i < count; i++)
                    buffer[i] = (float)Math.Abs(buffer[i] - median);
                float madMin = buffer[0], madMax = buffer[0];
                for (int i = 1; i < count; i++)
                {
                    if (buffer[i] < madMin) madMin = buffer[i];
                    if (buffer[i] > madMax) madMax = buffer[i];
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
                    if (count < buffer.Length) buffer[count++] = v;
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
            int[] labels = labelsBuffer != null && labelsBuffer.Length >= n ? labelsBuffer : new int[n];
            for (int i = 0; i < n; i++) labels[i] = -1;
            bool[] visited = visitedBuffer != null && visitedBuffer.Length >= n ? visitedBuffer : new bool[n];
            if (visitedBuffer != null && visitedBuffer.Length >= n) Array.Clear(visited, 0, n);
            int[] queue = queueBuffer != null && queueBuffer.Length >= n ? queueBuffer : new int[n];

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

    /// <summary>精确顺序统计选择：分桶直方图定位目标桶后桶内快速选择，复用线程本地缓冲减少频繁选择耗时。</summary>
    internal static class FastOrderStatistic
    {
        private const int MaxBins = 4096;
        [ThreadStatic] private static int[] tlsCounts;
        [ThreadStatic] private static float[] tlsTemp;
        [ThreadStatic] private static int[] tlsRanks;
        [ThreadStatic] private static int[] tlsRankBins;
        [ThreadStatic] private static int[] tlsLocalRanks;
        [ThreadStatic] private static float[] tlsResults;

        public static int[] TlsRanks(int needed)
        {
            if (tlsRanks == null || tlsRanks.Length < needed) tlsRanks = new int[Math.Max(8, needed)];
            return tlsRanks;
        }

        private static int[] TlsRankBins(int needed)
        {
            if (tlsRankBins == null || tlsRankBins.Length < needed) tlsRankBins = new int[Math.Max(8, needed)];
            return tlsRankBins;
        }

        private static int[] TlsLocalRanks(int needed)
        {
            if (tlsLocalRanks == null || tlsLocalRanks.Length < needed) tlsLocalRanks = new int[Math.Max(8, needed)];
            return tlsLocalRanks;
        }

        public static float[] TlsResults(int needed)
        {
            if (tlsResults == null || tlsResults.Length < needed) tlsResults = new float[Math.Max(8, needed)];
            return tlsResults;
        }

        /// <summary>对 ranks（升序、0..count-1）批量取精确顺序统计值，结果写入 results[0..rankCount)。</summary>
        public static void SelectBatch(float[] data, int count, float minVal, float maxVal,
            int[] ranks, int rankCount, float[] results)
        {
            if (data == null || count <= 0 || rankCount <= 0) return;
            if (minVal >= maxVal)
            {
                for (int i = 0; i < rankCount; i++) results[i] = minVal;
                return;
            }
            int bins = Math.Min(MaxBins, Math.Max(16, count));
            if (tlsCounts == null || tlsCounts.Length < MaxBins) tlsCounts = new int[MaxBins];
            int[] counts = tlsCounts;
            Array.Clear(counts, 0, bins);
            double scale = (bins - 1) / (double)(maxVal - minVal);
            for (int i = 0; i < count; i++)
            {
                float v = data[i];
                int b = (int)((v - minVal) * scale);
                if (b < 0) b = 0; else if (b >= bins) b = bins - 1;
                counts[b]++;
            }
            int[] rankBins = TlsRankBins(rankCount);
            int[] localRanks = TlsLocalRanks(rankCount);
            int bi = 0;
            long cumulative = 0;
            for (int b = 0; b < bins && bi < rankCount; b++)
            {
                long before = cumulative;
                cumulative += counts[b];
                while (bi < rankCount && ranks[bi] < cumulative)
                {
                    rankBins[bi] = b;
                    localRanks[bi] = (int)(ranks[bi] - before);
                    bi++;
                }
            }
            while (bi < rankCount)
            {
                rankBins[bi] = bins - 1;
                localRanks[bi] = Math.Max(0, counts[bins - 1] - 1);
                bi++;
            }
            int g = 0;
            while (g < rankCount)
            {
                int bin = rankBins[g];
                int gEnd = g + 1;
                while (gEnd < rankCount && rankBins[gEnd] == bin) gEnd++;
                if (bin < 0) bin = 0;
                if (bin >= bins) bin = bins - 1;
                int binCount = counts[bin];
                if (tlsTemp == null || tlsTemp.Length < binCount) tlsTemp = new float[Math.Max(16, binCount)];
                float[] temp = tlsTemp;
                int m = 0;
                for (int i = 0; i < count && m < binCount; i++)
                {
                    float v = data[i];
                    int b = (int)((v - minVal) * scale);
                    if (b < 0) b = 0; else if (b >= bins) b = bins - 1;
                    if (b == bin) temp[m++] = v;
                }
                if (m == 0)
                {
                    for (int r = g; r < gEnd; r++) results[r] = minVal;
                    g = gEnd;
                    continue;
                }
                int lastK = -1;
                float lastVal = 0f;
                for (int r = g; r < gEnd; r++)
                {
                    int k = localRanks[r];
                    if (k < 0) k = 0;
                    if (k >= m) k = m - 1;
                    if (k == lastK) { results[r] = lastVal; continue; }
                    lastVal = QuickSelect(temp, 0, m - 1, k);
                    lastK = k;
                    results[r] = lastVal;
                }
                g = gEnd;
            }
        }

        private static float QuickSelect(float[] data, int left, int right, int k)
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
    }
}
