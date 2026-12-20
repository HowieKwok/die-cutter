using System;

namespace Plugin.FastDefectCoat.Core.Visualization
{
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
