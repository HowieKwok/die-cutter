// FastDefectCoat 三维统计图特征算法原生核心（x64 Release / AVX2）
// 与 C# GrayAnomalyEnhancer.Analyze 数值流程保持一致，仅替换为 SIMD + 线程池实现。
#include <immintrin.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <thread>
#include <vector>

namespace
{

    const int kWorkMaxSide = 384;
    const double kZRef = 17.1;
    const double kVBoundDead = 10.0;
    const double kVBoundScale = 1.0;
    const double kVIntDead = 2.5;
    const double kVIntScale = 0.25;
    const double kSqrtPiOver2 = 1.2533141373155003;
    const int kIsoCount = 6;
    const double kIsoScales[kIsoCount] = { 1.2, 1.8, 2.8, 4.2, 6.5, 10.0 };
    const int kAnisoCount = 6;
    const double kAnisoSx[kAnisoCount] = { 8.0, 8.0, 16.0, 16.0, 32.0, 32.0 };
    const double kAnisoSy[kAnisoCount] = { 1.5, 3.0, 2.5, 5.0, 3.0, 6.0 };
    const double kAnisoRatio = 2.2;

    // ---------------- 轻量持久线程池 ----------------
    class WorkPool
    {
    public:
        static WorkPool& Instance()
        {
            static WorkPool pool;
            return pool;
        }

        int Threads() const { return threadCount_; }

        template <typename F>
        void ParallelFor(int begin, int end, int grain, F&& fn)
        {
            int n = end - begin;
            if (n <= 0) return;
            if (grain < 1) grain = 1;
            int chunks = (n + grain - 1) / grain;
            if (chunks <= 1 || workerCount_ <= 0)
            {
                for (int ci = 0; ci < chunks; ++ci)
                {
                    int s = begin + ci * grain;
                    int e = std::min(end, s + grain);
                    fn(s, e);
                }
                return;
            }
            Context<F> ctx{ &fn, begin, end, grain };
            TaskState state;
            state.call = &ChunkThunk<F>;
            state.data = &ctx;
            state.chunks = chunks;
            state.next.store(0);
            RunTask(&state);
        }

    private:
        template <typename F>
        struct Context
        {
            F* fn;
            int begin;
            int end;
            int grain;
        };

        struct TaskState
        {
            void (*call)(void*, int);
            void* data;
            int chunks;
            std::atomic<int> next;
        };

        template <typename F>
        static void ChunkThunk(void* data, int ci)
        {
            Context<F>* ctx = static_cast<Context<F>*>(data);
            int s = ctx->begin + ci * ctx->grain;
            int e = std::min(ctx->end, s + ctx->grain);
            (*ctx->fn)(s, e);
        }

        WorkPool()
        {
            unsigned hc = std::thread::hardware_concurrency();
            if (hc == 0) hc = 4;
            if (hc > 12) hc = 12;
            threadCount_ = (int)hc;
            workerCount_ = threadCount_ - 1;
            workers_.reserve(workerCount_);
            for (int i = 0; i < workerCount_; ++i)
                workers_.emplace_back([this]() { WorkerLoop(); });
        }

        ~WorkPool()
        {
            {
                std::lock_guard<std::mutex> lk(mutex_);
                stop_ = true;
                generation_++;
            }
            cvStart_.notify_all();
            for (auto& t : workers_)
                if (t.joinable()) t.join();
        }

        void RunTask(TaskState* state)
        {
            {
                std::lock_guard<std::mutex> lk(mutex_);
                current_ = state;
                remaining_ = workerCount_;
                generation_++;
            }
            cvStart_.notify_all();
            for (;;)
            {
                int ci = state->next.fetch_add(1);
                if (ci >= state->chunks) break;
                state->call(state->data, ci);
            }
            std::unique_lock<std::mutex> lk(mutex_);
            cvDone_.wait(lk, [this]() { return remaining_ == 0; });
            current_ = nullptr;
        }

        void WorkerLoop()
        {
            int lastGen = 0;
            for (;;)
            {
                TaskState* state;
                {
                    std::unique_lock<std::mutex> lk(mutex_);
                    cvStart_.wait(lk, [this, lastGen]() { return stop_ || generation_ != lastGen; });
                    if (stop_) return;
                    lastGen = generation_;
                    state = current_;
                }
                if (state != nullptr)
                {
                    for (;;)
                    {
                        int ci = state->next.fetch_add(1);
                        if (ci >= state->chunks) break;
                        state->call(state->data, ci);
                    }
                }
                {
                    std::lock_guard<std::mutex> lk(mutex_);
                    if (remaining_ > 0 && --remaining_ == 0) cvDone_.notify_one();
                }
            }
        }

        int threadCount_ = 1;
        int workerCount_ = 0;
        std::vector<std::thread> workers_;
        std::mutex mutex_;
        std::condition_variable cvStart_;
        std::condition_variable cvDone_;
        TaskState* current_ = nullptr;
        int remaining_ = 0;
        int generation_ = 0;
        bool stop_ = false;
    };

    static std::mutex g_callMutex;
    static std::vector<float> g_arena;
    static std::vector<unsigned char> g_validArena;
    static std::vector<float> g_blobArena;

    // ---------------- 基础工具 ----------------
    static inline float fast_median_select(std::vector<float>& v)
    {
        size_t n = v.size();
        if (n == 0) return 0.0f;
        size_t mid = n / 2;
        std::nth_element(v.begin(), v.begin() + mid, v.end());
        float hi = v[mid];
        if (n & 1) return hi;
        float lo = *std::max_element(v.begin(), v.begin() + mid);
        return (float)(((double)lo + (double)hi) * 0.5);
    }

    // 4 倍抽稀估计稳健中值（大数组上仅用于中心/尺度估计，误差远小于判定余量）
    static float median_subsample(const float* data, size_t n, std::vector<float>& scratch)
    {
        size_t m = (n + 7) / 8;
        scratch.resize(m);
        size_t k = 0;
        for (size_t i = 0; i < n; i += 8) scratch[k++] = data[i];
        return fast_median_select(scratch);
    }

    static float median_stable(const float* data, int n)
    {
        if (n <= 0) return 0.0f;
        if (n <= 64)
        {
            float buf[64];
            for (int i = 0; i < n; ++i) buf[i] = data[i];
            std::nth_element(buf, buf + n / 2, buf + n);
            float hi = buf[n / 2];
            if (n & 1) return hi;
            float lo = *std::max_element(buf, buf + n / 2);
            return (float)(((double)lo + (double)hi) * 0.5);
        }
        std::vector<float> v(data, data + n);
        return fast_median_select(v);
    }

    static int reflect_index(int i, int n)
    {
        if (n <= 1) return 0;
        while (i < 0 || i >= n)
        {
            if (i < 0) i = -i - 1;
            if (i >= n) i = 2 * n - 1 - i;
        }
        return i;
    }

    struct Kernel
    {
        std::vector<float> weights;
        int radius = 0;
    };

    static Kernel make_kernel(double sigma)
    {
        Kernel k;
        int r = (int)(4.0 * sigma + 0.5);
        if (r < 0) r = 0;
        k.radius = r;
        int len = 2 * r + 1;
        k.weights.resize(len);
        double inv = 1.0 / (2.0 * sigma * sigma);
        double sum = 0.0;
        std::vector<double> vals(len);
        for (int i = -r; i <= r; ++i)
        {
            double v = std::exp(-(double)(i * i) * inv);
            vals[i + r] = v;
            sum += v;
        }
        float invSum = (float)(1.0 / sum);
        for (int i = 0; i < len; ++i)
            k.weights[i] = (float)vals[i] * invSum;
        return k;
    }

    // ---------------- SIMD 可分离高斯卷积（constant 0 边界） ----------------
    struct RowScratch
    {
        std::vector<float> pad;
    };
    static thread_local RowScratch g_rowScratch;

    static void blur_x_rows(const float* src, float* dst, int w, int h, const Kernel& ker,
        int ys, int ye, RowScratch* scratch)
    {
        int r = ker.radius;
        int len = 2 * r + 1;
        int padLen = w + 2 * r;
        if (scratch->pad.size() < (size_t)padLen) scratch->pad.resize(padLen);
        float* pad = scratch->pad.data();
        const float* kw = ker.weights.data();
        for (int y = ys; y < ye; ++y)
        {
            std::fill(pad, pad + r, 0.0f);
            std::fill(pad + r + w, pad + padLen, 0.0f);
            std::memcpy(pad + r, src + (size_t)y * w, sizeof(float) * w);
            const float* s = pad;
            float* d = dst + (size_t)y * w;
            int x = 0;
            for (; x + 8 <= w; x += 8)
            {
                __m256 a0 = _mm256_setzero_ps();
                __m256 a1 = _mm256_setzero_ps();
                __m256 a2 = _mm256_setzero_ps();
                __m256 a3 = _mm256_setzero_ps();
                __m256 a4 = _mm256_setzero_ps();
                __m256 a5 = _mm256_setzero_ps();
                __m256 a6 = _mm256_setzero_ps();
                __m256 a7 = _mm256_setzero_ps();
                int kk = 0;
                for (; kk + 8 <= len; kk += 8)
                {
                    const float* p = s + x + kk;
                    a0 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk), _mm256_loadu_ps(p), a0);
                    a1 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 1), _mm256_loadu_ps(p + 1), a1);
                    a2 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 2), _mm256_loadu_ps(p + 2), a2);
                    a3 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 3), _mm256_loadu_ps(p + 3), a3);
                    a4 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 4), _mm256_loadu_ps(p + 4), a4);
                    a5 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 5), _mm256_loadu_ps(p + 5), a5);
                    a6 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 6), _mm256_loadu_ps(p + 6), a6);
                    a7 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 7), _mm256_loadu_ps(p + 7), a7);
                }
                for (; kk < len; ++kk)
                    a0 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk), _mm256_loadu_ps(s + x + kk), a0);
                a0 = _mm256_add_ps(_mm256_add_ps(a0, a1), _mm256_add_ps(a2, a3));
                a4 = _mm256_add_ps(_mm256_add_ps(a4, a5), _mm256_add_ps(a6, a7));
                _mm256_storeu_ps(d + x, _mm256_add_ps(a0, a4));
            }
            for (; x < w; ++x)
            {
                double sum = 0.0;
                for (int kk = 0; kk < len; ++kk) sum += (double)kw[kk] * (double)s[x + kk];
                d[x] = (float)sum;
            }
        }
    }

    static void blur_x_tiled(const float* src, float* dst, int w, int h, const Kernel& ker, WorkPool& pool)
    {
        int grain = std::max(1, h / (pool.Threads() * 3));
        if (grain > 8) grain = 8;
        pool.ParallelFor(0, h, grain, [&](int ys, int ye)
        {
            blur_x_rows(src, dst, w, h, ker, ys, ye, &g_rowScratch);
        });
    }

    static void blur_x_serial(const float* src, float* dst, int w, int h, const Kernel& ker)
    {
        RowScratch scratch;
        blur_x_rows(src, dst, w, h, ker, 0, h, &scratch);
    }

    static void blur_y_rows(const float* src, float* dst, int w, int h, const Kernel& ker, int ys, int ye)
    {
        int r = ker.radius;
        int len = 2 * r + 1;
        const float* kw = ker.weights.data();
        for (int y = ys; y < ye; ++y)
        {
            int kStart = std::max(0, r - y);
            int kEnd = std::min(len, r + (h - 1 - y) + 1);
            float* d = dst + (size_t)y * w;
            int x = 0;
            for (; x + 8 <= w; x += 8)
            {
                __m256 a0 = _mm256_setzero_ps();
                __m256 a1 = _mm256_setzero_ps();
                __m256 a2 = _mm256_setzero_ps();
                __m256 a3 = _mm256_setzero_ps();
                __m256 a4 = _mm256_setzero_ps();
                __m256 a5 = _mm256_setzero_ps();
                __m256 a6 = _mm256_setzero_ps();
                __m256 a7 = _mm256_setzero_ps();
                int kk = kStart;
                for (; kk + 8 <= kEnd; kk += 8)
                {
                    const float* p = src + (size_t)(y + kk - r) * w + x;
                    a0 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk), _mm256_loadu_ps(p), a0);
                    a1 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 1), _mm256_loadu_ps(p + w), a1);
                    a2 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 2), _mm256_loadu_ps(p + 2 * w), a2);
                    a3 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 3), _mm256_loadu_ps(p + 3 * w), a3);
                    a4 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 4), _mm256_loadu_ps(p + 4 * w), a4);
                    a5 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 5), _mm256_loadu_ps(p + 5 * w), a5);
                    a6 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 6), _mm256_loadu_ps(p + 6 * w), a6);
                    a7 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk + 7), _mm256_loadu_ps(p + 7 * w), a7);
                }
                for (; kk < kEnd; ++kk)
                    a0 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + kk), _mm256_loadu_ps(src + (size_t)(y + kk - r) * w + x), a0);
                a0 = _mm256_add_ps(_mm256_add_ps(a0, a1), _mm256_add_ps(a2, a3));
                a4 = _mm256_add_ps(_mm256_add_ps(a4, a5), _mm256_add_ps(a6, a7));
                _mm256_storeu_ps(d + x, _mm256_add_ps(a0, a4));
            }
            for (; x < w; ++x)
            {
                double sum = 0.0;
                for (int kk = kStart; kk < kEnd; ++kk)
                    sum += (double)kw[kk] * (double)src[(size_t)(y + kk - r) * w + x];
                d[x] = (float)sum;
            }
        }
    }

    static void blur_y_serial(const float* src, float* dst, int w, int h, const Kernel& ker)
    {
        blur_y_rows(src, dst, w, h, ker, 0, h);
    }

    // 一次遍历同时计算两个垂直高斯之差，避免中间两张大图写入/读取
    static void blur_y_diff_rows(const float* src, float* dst, int w, int h,
        const Kernel& ker1, const Kernel& ker2, int ys, int ye)
    {
        int r1 = ker1.radius, len1 = 2 * r1 + 1;
        int r2 = ker2.radius, len2 = 2 * r2 + 1;
        const float* kw1 = ker1.weights.data();
        const float* kw2 = ker2.weights.data();
        static thread_local std::vector<float> row1;
        if ((int)row1.size() < w) row1.resize(w);
        for (int y = ys; y < ye; ++y)
        {
            int kStart1 = std::max(0, r1 - y);
            int kEnd1 = std::min(len1, r1 + (h - 1 - y) + 1);
            int kStart2 = std::max(0, r2 - y);
            int kEnd2 = std::min(len2, r2 + (h - 1 - y) + 1);
            float* d = dst + (size_t)y * w;
            int x = 0;
            for (; x + 8 <= w; x += 8)
            {
                __m256 a0 = _mm256_setzero_ps(), a1 = _mm256_setzero_ps(), a2 = _mm256_setzero_ps(), a3 = _mm256_setzero_ps();
                __m256 a4 = _mm256_setzero_ps(), a5 = _mm256_setzero_ps(), a6 = _mm256_setzero_ps(), a7 = _mm256_setzero_ps();
                int kk = kStart1;
                for (; kk + 8 <= kEnd1; kk += 8)
                {
                    const float* p = src + (size_t)(y + kk - r1) * w + x;
                    a0 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw1 + kk), _mm256_loadu_ps(p), a0);
                    a1 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw1 + kk + 1), _mm256_loadu_ps(p + w), a1);
                    a2 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw1 + kk + 2), _mm256_loadu_ps(p + 2 * w), a2);
                    a3 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw1 + kk + 3), _mm256_loadu_ps(p + 3 * w), a3);
                    a4 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw1 + kk + 4), _mm256_loadu_ps(p + 4 * w), a4);
                    a5 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw1 + kk + 5), _mm256_loadu_ps(p + 5 * w), a5);
                    a6 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw1 + kk + 6), _mm256_loadu_ps(p + 6 * w), a6);
                    a7 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw1 + kk + 7), _mm256_loadu_ps(p + 7 * w), a7);
                }
                for (; kk < kEnd1; ++kk)
                    a0 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw1 + kk), _mm256_loadu_ps(src + (size_t)(y + kk - r1) * w + x), a0);
                a0 = _mm256_add_ps(_mm256_add_ps(a0, a1), _mm256_add_ps(a2, a3));
                a4 = _mm256_add_ps(_mm256_add_ps(a4, a5), _mm256_add_ps(a6, a7));
                _mm256_storeu_ps(row1.data() + x, _mm256_add_ps(a0, a4));

                __m256 b0 = _mm256_setzero_ps(), b1 = _mm256_setzero_ps(), b2 = _mm256_setzero_ps(), b3 = _mm256_setzero_ps();
                __m256 b4 = _mm256_setzero_ps(), b5 = _mm256_setzero_ps(), b6 = _mm256_setzero_ps(), b7 = _mm256_setzero_ps();
                kk = kStart2;
                for (; kk + 8 <= kEnd2; kk += 8)
                {
                    const float* p = src + (size_t)(y + kk - r2) * w + x;
                    b0 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw2 + kk), _mm256_loadu_ps(p), b0);
                    b1 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw2 + kk + 1), _mm256_loadu_ps(p + w), b1);
                    b2 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw2 + kk + 2), _mm256_loadu_ps(p + 2 * w), b2);
                    b3 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw2 + kk + 3), _mm256_loadu_ps(p + 3 * w), b3);
                    b4 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw2 + kk + 4), _mm256_loadu_ps(p + 4 * w), b4);
                    b5 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw2 + kk + 5), _mm256_loadu_ps(p + 5 * w), b5);
                    b6 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw2 + kk + 6), _mm256_loadu_ps(p + 6 * w), b6);
                    b7 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw2 + kk + 7), _mm256_loadu_ps(p + 7 * w), b7);
                }
                for (; kk < kEnd2; ++kk)
                    b0 = _mm256_fmadd_ps(_mm256_broadcast_ss(kw2 + kk), _mm256_loadu_ps(src + (size_t)(y + kk - r2) * w + x), b0);
                b0 = _mm256_add_ps(_mm256_add_ps(b0, b1), _mm256_add_ps(b2, b3));
                b4 = _mm256_add_ps(_mm256_add_ps(b4, b5), _mm256_add_ps(b6, b7));
                __m256 res = _mm256_sub_ps(_mm256_loadu_ps(row1.data() + x), _mm256_add_ps(b0, b4));
                _mm256_storeu_ps(d + x, res);
            }
            for (; x < w; ++x)
            {
                double s1 = 0.0, s2 = 0.0;
                for (int kk = kStart1; kk < kEnd1; ++kk)
                    s1 += (double)kw1[kk] * (double)src[(size_t)(y + kk - r1) * w + x];
                for (int kk = kStart2; kk < kEnd2; ++kk)
                    s2 += (double)kw2[kk] * (double)src[(size_t)(y + kk - r2) * w + x];
                d[x] = (float)(s1 - s2);
            }
        }
    }

    static void blur_y_diff_tiled(const float* src, float* dst, int w, int h,
        const Kernel& ker1, const Kernel& ker2, WorkPool& pool)
    {
        int grain = std::max(1, h / (pool.Threads() * 3));
        if (grain > 8) grain = 8;
        pool.ParallelFor(0, h, grain, [&](int ys, int ye)
        {
            blur_y_diff_rows(src, dst, w, h, ker1, ker2, ys, ye);
        });
    }

    static void gaussian_blur_serial(const float* src, float* dst, float* tmp, int w, int h,
        double sigmaY, double sigmaX)
    {
        Kernel kx = make_kernel(sigmaX);
        Kernel ky = make_kernel(sigmaY);
        blur_x_serial(src, tmp, w, h, kx);
        blur_y_serial(tmp, dst, w, h, ky);
    }

    // ---------------- 局部归一化 ----------------
    struct NormWorkspace
    {
        std::vector<int> refl;
        std::vector<double> prefix;
        std::vector<float> outRow;
        std::vector<float> colOut;
        std::vector<double> colSums;
        std::vector<float> scratch;
    };
    static thread_local NormWorkspace g_normWs;

    static void box_mean_rows(float* map, int win, int w, int h)
    {
        NormWorkspace& ws = g_normWs;
        int half = win / 2;
        int padLen = w + 2 * half;
        ws.refl.resize(padLen);
        for (int i = 0; i < padLen; ++i) ws.refl[i] = reflect_index(i - half, w);
        ws.prefix.resize(padLen + 1);
        ws.outRow.resize(w);
        double* prefix = ws.prefix.data();
        int* refl = ws.refl.data();
        float* outRow = ws.outRow.data();
        prefix[0] = 0.0;
        double inv = 1.0 / win;
        for (int y = 0; y < h; ++y)
        {
            const float* row = map + (size_t)y * w;
            double acc = 0.0;
            for (int i = 0; i < padLen; ++i)
            {
                acc += (double)row[refl[i]];
                prefix[i + 1] = acc;
            }
            for (int x = 0; x < w; ++x)
                outRow[x] = (float)((prefix[x + win] - prefix[x]) * inv);
            std::memcpy(map + (size_t)y * w, outRow, sizeof(float) * w);
        }
    }

    static void box_mean_cols(float* map, int win, int w, int h)
    {
        NormWorkspace& ws = g_normWs;
        int half = win / 2;
        size_t n = (size_t)w * h;
        ws.colOut.resize(n);
        float* out = ws.colOut.data();
        ws.colSums.assign(w, 0.0);
        double* sums = ws.colSums.data();
        for (int k = -half; k <= half; ++k)
        {
            const float* row = map + (size_t)reflect_index(k, h) * w;
            for (int x = 0; x < w; ++x) sums[x] += (double)row[x];
        }
        double inv = 1.0 / win;
        {
            float* dstRow = out;
            for (int x = 0; x < w; ++x) dstRow[x] = (float)(sums[x] * inv);
        }
        for (int y = 1; y < h; ++y)
        {
            int addRow = reflect_index(y + half, h);
            int remRow = reflect_index(y - half - 1, h);
            const float* add = map + (size_t)addRow * w;
            const float* rem = map + (size_t)remRow * w;
            float* dstRow = out + (size_t)y * w;
            for (int x = 0; x < w; ++x)
            {
                sums[x] += (double)add[x] - (double)rem[x];
                dstRow[x] = (float)(sums[x] * inv);
            }
        }
        std::memcpy(map, out, sizeof(float) * n);
    }

    static void center_local_normalize(float* map, int w, int h, int winY, int winX)
    {
        NormWorkspace& ws = g_normWs;
        size_t n = (size_t)w * h;
        float med = median_subsample(map, n, ws.scratch);
        size_t m = (n + 7) / 8;
        ws.scratch.resize(m);
        size_t k = 0;
        for (size_t i = 0; i < n; i += 8) ws.scratch[k++] = (float)std::abs(map[i] - med);
        double g = 1.4826 * (double)fast_median_select(ws.scratch);
        if (g < 1e-3) g = 1e-3;
        double cap = 1.5 * g;
        ws.scratch.resize(n);
        float* scratch = ws.scratch.data();
        for (size_t i = 0; i < n; ++i)
        {
            double a = std::abs((double)map[i] - (double)med);
            scratch[i] = (float)(a < cap ? a : cap);
        }
        if (winX > 1) box_mean_rows(scratch, winX, w, h);
        if (winY > 1) box_mean_cols(scratch, winY, w, h);
        double floorScale = 0.35 * g;
        for (size_t i = 0; i < n; ++i)
        {
            double scale = kSqrtPiOver2 * (double)scratch[i];
            if (scale < floorScale) scale = floorScale;
            map[i] = (float)(((double)map[i] - (double)med) / scale);
        }
    }

    // AVX2 精确字节块求和：32 字节一批，sad_epu8 累加到 4 个 64 位通道，结果与逐字节 double 累加精确相等
    static inline unsigned long long SumBytesAvx2(const unsigned char* p, int n)
    {
        unsigned long long tailSum = 0;
        int i = 0;
        __m256i acc = _mm256_setzero_si256();
        const __m256i zero = _mm256_setzero_si256();
        for (; i + 32 <= n; i += 32)
        {
            __m256i v = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(p + i));
            acc = _mm256_add_epi64(acc, _mm256_sad_epu8(v, zero));
        }
        if (i + 16 <= n)
        {
            __m128i v16 = _mm_loadu_si128(reinterpret_cast<const __m128i*>(p + i));
            __m128i s = _mm_sad_epu8(v16, _mm_setzero_si128());
            uint64_t parts[2];
            _mm_storeu_si128(reinterpret_cast<__m128i*>(parts), s);
            tailSum += parts[0] + parts[1];
            i += 16;
        }
        if (i + 8 <= n)
        {
            __m128i v8 = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(p + i));
            __m128i s = _mm_sad_epu8(v8, _mm_setzero_si128());
            tailSum += (unsigned long long)_mm_cvtsi128_si64(s);
            i += 8;
        }
        for (; i < n; ++i) tailSum += p[i];
        unsigned long long lanes[4];
        _mm256_storeu_si256(reinterpret_cast<__m256i*>(lanes), acc);
        return lanes[0] + lanes[1] + lanes[2] + lanes[3] + tailSum;
    }

    // ---------------- 主算法 ----------------
    static int RunAlgorithm(const void* gray, int isFloat, int srcW, int srcH, int srcStride,
        const int* masks, int maskCount, int workW, int workH,
        float* outFeature, float* outHeight, unsigned char* outValid, unsigned char* outEnhanced,
        double roiBrightnessGray, float* outWork, float* outColProfile)
    {
        std::lock_guard<std::mutex> callLock(g_callMutex);
        if (srcStride < srcW) srcStride = srcW;
        if (std::isnan(roiBrightnessGray) || std::isinf(roiBrightnessGray)) roiBrightnessGray = 73.0;
        if (roiBrightnessGray < 19.0) roiBrightnessGray = 19.0;
        if (roiBrightnessGray > 255.0) roiBrightnessGray = 255.0;
        const double brightnessFactor = roiBrightnessGray / 73.0;
        const double vBoundDead = kVBoundDead * brightnessFactor;
        const double vBoundScale = kVBoundScale * brightnessFactor;
        const double vIntDead = kVIntDead * brightnessFactor;
        const double vIntScale = kVIntScale * brightnessFactor;
        WorkPool& pool = WorkPool::Instance();
        const int workCount = workW * workH;
        const int kIw = workW;
        const int kIh = workH;
        const int innerCountAll = kIw > 20 ? kIw * kIh : 0;
        const int isoCount = 7;
        size_t arenaNeed = (size_t)workCount * 6
            + (size_t)innerCountAll * (2 + isoCount * 2 + 3 + 12 + 12)
            + (size_t)std::max(0, kIw) + 64;
        if (g_arena.size() < arenaNeed) g_arena.resize(arenaNeed);
        if (g_validArena.size() < (size_t)workCount) g_validArena.resize(workCount);
        float* ap = g_arena.data();
        float* work = ap; ap += workCount;
        float* residual = ap; ap += workCount;
        float* zBand = ap; ap += workCount;
        float* hx = ap; ap += workCount;
        float* resp = ap; ap += workCount;
        float* zGen = ap; ap += workCount;
        float* wint = ap; ap += innerCountAll;
        float* rint = ap; ap += innerCountAll;
        float* colP = ap; ap += std::max(0, kIw);
        float* isoXStorage = ap; ap += (size_t)isoCount * innerCountAll;
        float* isoStorage = ap; ap += (size_t)isoCount * innerCountAll;
        float* xStorage = ap; ap += (size_t)3 * innerCountAll;
        float* yStorage = ap; ap += (size_t)12 * innerCountAll;
        float* mapStorage = ap; ap += (size_t)12 * innerCountAll;
        unsigned char* workValid = g_validArena.data();
        int invalidFloatCount = 0;

        // 1) 工作尺度块均值降采样（整数块边界，与 C# 一致）
        {
            // 列边界与块宽度只依赖 workW/srcW，预计算避免每行重复除法
            std::vector<int> colBegin(workW), colEndBound(workW);
            for (int wx = 0; wx < workW; ++wx)
            {
                int c0 = (int)((long long)wx * srcW / workW);
                int c1 = (int)((long long)(wx + 1) * srcW / workW);
                if (c1 <= c0) c1 = std::min(srcW, c0 + 1);
                colBegin[wx] = c0;
                colEndBound[wx] = c1;
            }
            std::atomic<int> invalidAtomic(0);
            int grain = std::max(1, workH / (pool.Threads() * 3));
            if (grain > 8) grain = 8;
            pool.ParallelFor(0, workH, grain, [&](int wys, int wye)
            {
                int localInvalid = 0;
                std::vector<unsigned long long> byteSums(workW);
                for (int wy = wys; wy < wye; ++wy)
                {
                    int r0 = (int)((long long)wy * srcH / workH);
                    int r1 = (int)((long long)(wy + 1) * srcH / workH);
                    if (r1 <= r0) r1 = std::min(srcH, r0 + 1);
                    if (!isFloat)
                    {
                        // 字节路径：按源行顺序读内存（顺序流水）累加到各列块，再用 AVX2 精确整数求和
                        std::fill(byteSums.begin(), byteSums.end(), 0ULL);
                        const unsigned char* bytes = static_cast<const unsigned char*>(gray);
                        for (int r = r0; r < r1; ++r)
                        {
                            const unsigned char* row = bytes + (size_t)r * srcStride;
                            for (int wx = 0; wx < workW; ++wx)
                            {
                                int c0 = colBegin[wx];
                                int c1 = colEndBound[wx];
                                byteSums[wx] += SumBytesAvx2(row + c0, c1 - c0);
                            }
                        }
                        int rowSpan = r1 - r0;
                        for (int wx = 0; wx < workW; ++wx)
                        {
                            int c0 = colBegin[wx];
                            int c1 = colEndBound[wx];
                            bool masked = false;
                            if (maskCount > 0)
                            {
                                int rEnd = r1 - 1;
                                int cEnd = c1 - 1;
                                for (int m = 0; m < maskCount; ++m)
                                {
                                    const int* rect = masks + m * 4;
                                    int x1 = rect[0], y1 = rect[1], x2 = rect[2], y2 = rect[3];
                                    if (y1 <= rEnd && y2 >= r0 && x1 <= cEnd && x2 >= c0)
                                    {
                                        masked = true;
                                        break;
                                    }
                                }
                            }
                            int n = rowSpan * (c1 - c0);
                            int idx = wy * workW + wx;
                            work[idx] = n > 0 ? (float)((double)byteSums[wx] / n) : 0.0f;
                            workValid[idx] = masked ? 0 : 1;
                        }
                    }
                    else
                    {
                        const float* floats = static_cast<const float*>(gray);
                        for (int wx = 0; wx < workW; ++wx)
                        {
                            int c0 = colBegin[wx];
                            int c1 = colEndBound[wx];
                            bool masked = false;
                            if (maskCount > 0)
                            {
                                int rEnd = r1 - 1;
                                int cEnd = c1 - 1;
                                for (int m = 0; m < maskCount; ++m)
                                {
                                    const int* rect = masks + m * 4;
                                    int x1 = rect[0], y1 = rect[1], x2 = rect[2], y2 = rect[3];
                                    if (y1 <= rEnd && y2 >= r0 && x1 <= cEnd && x2 >= c0)
                                    {
                                        masked = true;
                                        break;
                                    }
                                }
                            }
                            double sum = 0.0;
                            int n = 0;
                            bool badFloat = false;
                            for (int r = r0; r < r1; ++r)
                            {
                                const float* row = floats + (size_t)r * srcStride;
                                for (int c = c0; c < c1; ++c)
                                {
                                    float v = row[c];
                                    if (std::isnan(v) || std::isinf(v))
                                    {
                                        if (!masked) ++localInvalid;
                                        badFloat = true;
                                        continue;
                                    }
                                    sum += (double)v;
                                    ++n;
                                }
                            }
                            int idx = wy * workW + wx;
                            work[idx] = n > 0 ? (float)(sum / n) : 0.0f;
                            workValid[idx] = (!masked && !badFloat) ? 1 : 0;
                        }
                    }
                }
                if (localInvalid > 0) invalidAtomic.fetch_add(localInvalid);
            });
            invalidFloatCount = invalidAtomic.load();
        }

        // 2) 列中值剖面
        std::vector<float> colProfile(workW, 0.0f);
        {
            int grain = std::max(1, workW / (pool.Threads() * 3));
            if (grain > 8) grain = 8;
            pool.ParallelFor(0, workW, grain, [&](int xs, int xe)
            {
                std::vector<float> buf;
                buf.reserve(workH);
                for (int x = xs; x < xe; ++x)
                {
                    buf.clear();
                    for (int y = 0; y < workH; ++y)
                    {
                        int idx = y * workW + x;
                        if (workValid[idx]) buf.push_back(work[idx]);
                    }
                    colProfile[x] = buf.empty() ? 0.0f : fast_median_select(buf);
                }
            });
        }

        for (int y = 0; y < workH; ++y)
        {
            int off = y * workW;
            for (int x = 0; x < workW; ++x)
            {
                int idx = off + x;
                residual[idx] = workValid[idx] ? work[idx] - colProfile[x] : 0.0f;
            }
        }


        // 3) 水平带通道（并行分块）
        {
            Kernel kx = make_kernel(96.0);
            Kernel ky1 = make_kernel(3.5);
            Kernel ky2 = make_kernel(8.75);
            blur_x_tiled(residual, hx, workW, workH, kx, pool);
            blur_y_diff_tiled(hx, resp, workW, workH, ky1, ky2, pool);
            std::vector<float>& scratch = g_normWs.scratch;
            float med = median_subsample(resp, workCount, scratch);
            size_t bm = (workCount + 7) / 8;
            scratch.resize(bm);
            size_t bk = 0;
            for (int i = 0; i < workCount; i += 8) scratch[bk++] = (float)std::abs(resp[i] - med);
            double mad = (double)fast_median_select(scratch);
            double scale = 1.4826 * mad;
            if (scale < 1e-3) scale = 1e-3;
            for (int y = 0; y < workH; ++y)
            {
                int off = y * workW;
                for (int x = 0; x < workW; ++x)
                    zBand[off + x] = (float)(((double)resp[off + x] - (double)med) / scale);
            }
        }


        // 4) 通用多尺度 DoG 通道
        std::memset(zGen, 0, sizeof(float) * (size_t)workCount);
        const int iw = kIw;
        const int ih = kIh;
        if (iw > 20)
        {
            const int innerCount = innerCountAll;
            for (int y = 0; y < ih; ++y)
            {
                int so = y * workW;
                int doff = y * iw;
                for (int x = 0; x < iw; ++x)
                {
                    int srcIdx = so + x;
                    wint[doff + x] = workValid[srcIdx] ? work[srcIdx] : colProfile[x];
                }
            }
            {
                int grain = std::max(1, iw / (pool.Threads() * 3));
                if (grain > 8) grain = 8;
                pool.ParallelFor(0, iw, grain, [&](int xs, int xe)
                {
                    std::vector<float> buf;
                    buf.reserve(ih);
                    for (int x = xs; x < xe; ++x)
                    {
                        buf.clear();
                        for (int y = 0; y < ih; ++y) buf.push_back(wint[y * iw + x]);
                        colP[x] = fast_median_select(buf);
                    }
                });
            }
            for (int y = 0; y < ih; ++y)
            {
                int off = y * iw;
                for (int x = 0; x < iw; ++x) rint[off + x] = wint[off + x] - colP[x];
            }

            const int totalTasks = kIsoCount + kAnisoCount;
            const int isoChainCount = 7;
            const double isoChain[isoChainCount] = { 1.2, 1.8, 2.8, 4.2, 6.5, 10.0, 16.0 };
            const int sxUniqueCount = 3;
            const double sxValues[sxUniqueCount] = { 8.0, 16.0, 32.0 };
            const int anisoYCount = kAnisoCount * 2;

            Kernel isoKernels[isoChainCount];
            for (int i = 0; i < isoChainCount; ++i) isoKernels[i] = make_kernel(isoChain[i]);
            Kernel xKernels[sxUniqueCount];
            for (int i = 0; i < sxUniqueCount; ++i) xKernels[i] = make_kernel(sxValues[i]);
            Kernel anisoKernels[12];
            int anisoSource[12];
            for (int ai = 0; ai < kAnisoCount; ++ai)
            {
                double sx = kAnisoSx[ai];
                anisoSource[ai * 2] = (sx < 12.0) ? 0 : (sx < 24.0 ? 1 : 2);
                anisoSource[ai * 2 + 1] = anisoSource[ai * 2];
                anisoKernels[ai * 2] = make_kernel(kAnisoSy[ai]);
                anisoKernels[ai * 2 + 1] = make_kernel(kAnisoSy[ai] * kAnisoRatio);
            }

            // 阶段一：7 个各向同性尺度 + 3 个各向异性 sx 的水平高斯，全部按行分块并行
            const float* hSrc[10];
            float* hDst[10];
            const Kernel* hKer[10];
            for (int i = 0; i < isoChainCount; ++i)
            {
                hSrc[i] = rint;
                hDst[i] = isoXStorage + (size_t)i * innerCount;
                hKer[i] = &isoKernels[i];
            }
            for (int u = 0; u < sxUniqueCount; ++u)
            {
                int b = isoChainCount + u;
                hSrc[b] = rint;
                hDst[b] = xStorage + (size_t)u * innerCount;
                hKer[b] = &xKernels[u];
            }
            const int hChunk = 8;
            const int hChunks = (ih + hChunk - 1) / hChunk;
            const int hJobs = 10 * hChunks;
            pool.ParallelFor(0, hJobs, 1, [&](int ts, int te)
            {
                for (int job = ts; job < te; ++job)
                {
                    int b = job / hChunks;
                    int c = job - b * hChunks;
                    int ys = c * hChunk;
                    int ye = std::min(ih, ys + hChunk);
                    if (ys >= ye) continue;
                    blur_x_rows(hSrc[b], hDst[b], iw, ih, *hKer[b], ys, ye, &g_rowScratch);
                }
            });

            // 阶段二：7 个各向同性垂直高斯 + 12 个各向异性垂直高斯，按行分块并行
            const float* vSrc[19];
            float* vDst[19];
            const Kernel* vKer[19];
            int vJobCount = 0;
            for (int i = 0; i < isoChainCount; ++i)
            {
                vSrc[vJobCount] = isoXStorage + (size_t)i * innerCount;
                vDst[vJobCount] = isoStorage + (size_t)i * innerCount;
                vKer[vJobCount] = &isoKernels[i];
                ++vJobCount;
            }
            for (int idx = 0; idx < anisoYCount; ++idx)
            {
                vSrc[vJobCount] = xStorage + (size_t)anisoSource[idx] * innerCount;
                vDst[vJobCount] = yStorage + (size_t)idx * innerCount;
                vKer[vJobCount] = &anisoKernels[idx];
                ++vJobCount;
            }
            const int vChunk = 8;
            const int vChunks = (ih + vChunk - 1) / vChunk;
            const int vJobs = vJobCount * vChunks;
            pool.ParallelFor(0, vJobs, 1, [&](int ts, int te)
            {
                for (int job = ts; job < te; ++job)
                {
                    int b = job / vChunks;
                    int c = job - b * vChunks;
                    int ys = c * vChunk;
                    int ye = std::min(ih, ys + vChunk);
                    if (ys >= ye) continue;
                    blur_y_rows(vSrc[b], vDst[b], iw, ih, *vKer[b], ys, ye);
                }
            });

            // 阶段三：12 个尺度各自做 DoG 差分 + 局部归一化
            pool.ParallelFor(0, totalTasks, 1, [&](int ts, int te)
            {
                for (int task = ts; task < te; ++task)
                {
                    float* g1 = mapStorage + (size_t)task * innerCount;
                    if (task < kIsoCount)
                    {
                        const float* p1 = isoStorage + (size_t)task * innerCount;
                        const float* p2 = isoStorage + (size_t)(task + 1) * innerCount;
                        for (int i = 0; i < innerCount; ++i) g1[i] = p1[i] - p2[i];
                        center_local_normalize(g1, iw, ih, 31, 31);
                    }
                    else
                    {
                        int ai = task - kIsoCount;
                        const float* p1 = yStorage + (size_t)(ai * 2) * innerCount;
                        const float* p2 = yStorage + (size_t)(ai * 2 + 1) * innerCount;
                        for (int i = 0; i < innerCount; ++i) g1[i] = p1[i] - p2[i];
                        center_local_normalize(g1, iw, ih, 31, 61);
                    }
                }
            });

            const __m256 signMask = _mm256_set1_ps(-0.0f);
            const float* mapPtrs[12];
            for (int task = 0; task < totalTasks; ++task)
                mapPtrs[task] = mapStorage + (size_t)task * innerCount;
            for (int y = 0; y < ih; ++y)
            {
                int rowOff = y * iw;
                float* outRow = zGen + (size_t)y * workW;
                int x = 0;
                for (; x + 8 <= iw; x += 8)
                {
                    __m256 vb = _mm256_loadu_ps(mapPtrs[0] + rowOff + x);
                    for (int task = 1; task < totalTasks; ++task)
                    {
                        __m256 vm = _mm256_loadu_ps(mapPtrs[task] + rowOff + x);
                        __m256 am = _mm256_andnot_ps(signMask, vm);
                        __m256 ab = _mm256_andnot_ps(signMask, vb);
                        __m256 mask = _mm256_cmp_ps(am, ab, _CMP_GT_OQ);
                        vb = _mm256_blendv_ps(vb, vm, mask);
                    }
                    _mm256_storeu_ps(outRow + x, vb);
                }
                for (; x < iw; ++x)
                {
                    float bv = mapPtrs[0][rowOff + x];
                    for (int task = 1; task < totalTasks; ++task)
                    {
                        float mv = mapPtrs[task][rowOff + x];
                        if (std::abs(mv) > std::abs(bv)) bv = mv;
                    }
                    outRow[x] = bv;
                }
            }
        }


        // 5) 垂直列剖面通道
        std::vector<float> zVert(workW, 0.0f);
        {
            std::vector<float> dev(workW, 0.0f);
            int grain = std::max(1, workW / (pool.Threads() * 3));
            if (grain > 8) grain = 8;
            pool.ParallelFor(0, workW, grain, [&](int xs, int xe)
            {
                float winBuf[21];
                for (int x = xs; x < xe; ++x)
                {
                    for (int k = -10; k <= 10; ++k)
                        winBuf[k + 10] = colProfile[reflect_index(x + k, workW)];
                    std::nth_element(winBuf, winBuf + 10, winBuf + 21);
                    float trend = winBuf[10];
                    dev[x] = colProfile[x] - trend;
                }
            });
            for (int x = 0; x < workW; ++x)
            {
                double d = (double)dev[x];
                double abs = std::abs(d);
                double val = 0.0;
                if (x < 3 || x >= workW - 5)
                {
                    if (abs > vBoundDead)
                        val = (d < 0 ? -1.0 : 1.0) * (abs - vBoundDead) / vBoundScale;
                }
                else
                {
                    if (abs > vIntDead)
                        val = (d < 0 ? -1.0 : 1.0) * (abs - vIntDead) / vIntScale;
                }
                zVert[x] = (float)val;
            }
        }


        // 6) 合并三通道并映射高度
        for (int y = 0; y < workH; ++y)
        {
            int off = y * workW;
            for (int x = 0; x < workW; ++x)
            {
                int idx = off + x;
                outValid[idx] = workValid[idx] ? 1 : 0;
                if (!workValid[idx])
                {
                    outFeature[idx] = 0.0f;
                    outHeight[idx] = 0.0f;
                    continue;
                }
                double zb = zBand[idx];
                double zg = zGen[idx];
                double zv = zVert[x];
                double z = zb;
                if (std::abs(zg) > std::abs(z)) z = zg;
                if (std::abs(zv) > std::abs(z)) z = zv;
                outFeature[idx] = (float)z;
                double abs = std::abs(z);
                double h = abs > 0.0 ? std::min(1.0, abs / kZRef) : 0.0;
                if (z < 0) h = -h;
                outHeight[idx] = (float)h;
            }
        }


        // 7) 显示底图拉伸（2%~98%，仅有效块）；检测热路径不传 outEnhanced 时跳过
        if (outEnhanced != nullptr)
        {
            int hist[256] = { 0 };
            int validCount = 0;
            for (int i = 0; i < workCount; ++i)
            {
                if (!workValid[i]) continue;
                double wv = (double)work[i]; int v = (int)(wv >= 0.0 ? wv + 0.5 : wv - 0.5);
                if (v < 0) v = 0; else if (v > 255) v = 255;
                hist[v]++;
                validCount++;
            }
            int lo = 0, hi = 255;
            if (validCount > 0)
            {
                int loTarget = validCount * 2 / 100;
                int hiTarget = validCount * 98 / 100;
                if (hiTarget > validCount - 1) hiTarget = validCount - 1;
                int acc = 0;
                bool loFound = false;
                for (int v = 0; v < 256; ++v)
                {
                    acc += hist[v];
                    if (!loFound && acc > loTarget) { lo = v; loFound = true; }
                    if (acc > hiTarget) { hi = v; break; }
                }
                if (hi <= lo) hi = std::min(255, lo + 1);
            }
            double span = std::max(1, hi - lo);
            for (int y = 0; y < workH; ++y)
            {
                int off = y * workW;
                for (int x = 0; x < workW; ++x)
                {
                    int idx = off + x;
                    double v = workValid[idx] ? (double)work[idx] : (double)colProfile[x];
                    if (v < 0) v = 0;
                    if (v > 255) v = 255;
                    double t = (v - lo) / span * 255.0;
                    if (t < 0) t = 0; else if (t > 255) t = 255;
                    outEnhanced[idx] = (unsigned char)(t + 0.5);
                }
            }
        }
        if (outWork != nullptr)
            std::memcpy(outWork, work, sizeof(float) * (size_t)workCount);
        if (outColProfile != nullptr)
            std::memcpy(outColProfile, colProfile.data(), sizeof(float) * (size_t)workW);
        return invalidFloatCount;
    }

    // ---------------- 弱斑匹配滤波（箱式高斯差分，与 C# GrayDefectRefiner 一致） ----------------
    static int BoxSizeForSigma(double sigma)
    {
        double w = std::sqrt(12.0 * sigma * sigma / 3.0 + 1.0);
        int size = (int)std::nearbyint(w);
        if (size < 1) size = 1;
        return size;
    }

    static void BoxHorizontalN(const float* src, float* dst, int w, int h, int size)
    {
        int half = size / 2;
        int addOffset = size - half;
        float inv = 1.0f / (float)size;
        for (int y = 0; y < h; ++y)
        {
            const float* srow = src + (size_t)y * w;
            float* drow = dst + (size_t)y * w;
            float sum = 0.0f;
            for (int k = 0; k < size; ++k)
            {
                int idx = k - half;
                if (idx < 0) idx = 0;
                else if (idx >= w) idx = w - 1;
                sum += srow[idx];
            }
            int x = 0;
            int leftEnd = half < w ? half : w;
            for (; x < leftEnd; ++x)
            {
                drow[x] = sum * inv;
                int addIdx = x + addOffset;
                if (addIdx >= w) addIdx = w - 1;
                sum += srow[addIdx] - srow[0];
            }
            int upper = w - 1 - addOffset;
            for (; x <= upper; ++x)
            {
                drow[x] = sum * inv;
                sum += srow[x + addOffset] - srow[x - half];
            }
            for (; x < w; ++x)
            {
                drow[x] = sum * inv;
                sum += srow[w - 1] - srow[x - half];
            }
        }
    }

    static void BoxVerticalN(const float* src, float* dst, int w, int h, int size)
    {
        int half = size / 2;
        int addOffset = size - half;
        float inv = 1.0f / (float)size;
        int x = 0;
        const __m256 invV = _mm256_set1_ps(inv);
        for (; x + 8 <= w; x += 8)
        {
            __m256 sum = _mm256_setzero_ps();
            for (int k = 0; k < size; ++k)
            {
                int idx = k - half;
                if (idx < 0) idx = 0;
                else if (idx >= h) idx = h - 1;
                sum = _mm256_add_ps(sum, _mm256_loadu_ps(src + (size_t)idx * w + x));
            }
            int y = 0;
            int topEnd = half < h ? half : h;
            for (; y < topEnd; ++y)
            {
                _mm256_storeu_ps(dst + (size_t)y * w + x, _mm256_mul_ps(sum, invV));
                int addIdx = y + addOffset;
                if (addIdx >= h) addIdx = h - 1;
                __m256 add = _mm256_loadu_ps(src + (size_t)addIdx * w + x);
                __m256 rem = _mm256_loadu_ps(src + x);
                sum = _mm256_add_ps(sum, _mm256_sub_ps(add, rem));
            }
            int upper = h - 1 - addOffset;
            for (; y <= upper; ++y)
            {
                _mm256_storeu_ps(dst + (size_t)y * w + x, _mm256_mul_ps(sum, invV));
                __m256 add = _mm256_loadu_ps(src + (size_t)(y + addOffset) * w + x);
                __m256 rem = _mm256_loadu_ps(src + (size_t)(y - half) * w + x);
                sum = _mm256_add_ps(sum, _mm256_sub_ps(add, rem));
            }
            for (; y < h; ++y)
            {
                _mm256_storeu_ps(dst + (size_t)y * w + x, _mm256_mul_ps(sum, invV));
                __m256 add = _mm256_loadu_ps(src + (size_t)(h - 1) * w + x);
                __m256 rem = _mm256_loadu_ps(src + (size_t)(y - half) * w + x);
                sum = _mm256_add_ps(sum, _mm256_sub_ps(add, rem));
            }
        }
        for (; x < w; ++x)
        {
            float sum = 0.0f;
            for (int k = 0; k < size; ++k)
            {
                int idx = k - half;
                if (idx < 0) idx = 0;
                else if (idx >= h) idx = h - 1;
                sum += src[(size_t)idx * w + x];
            }
            int y = 0;
            int topEnd = half < h ? half : h;
            for (; y < topEnd; ++y)
            {
                dst[(size_t)y * w + x] = sum * inv;
                int addIdx = y + addOffset;
                if (addIdx >= h) addIdx = h - 1;
                sum += src[(size_t)addIdx * w + x] - src[x];
            }
            int upper = h - 1 - addOffset;
            for (; y <= upper; ++y)
            {
                dst[(size_t)y * w + x] = sum * inv;
                sum += src[(size_t)(y + addOffset) * w + x] - src[(size_t)(y - half) * w + x];
            }
            for (; y < h; ++y)
            {
                dst[(size_t)y * w + x] = sum * inv;
                sum += src[(size_t)(h - 1) * w + x] - src[(size_t)(y - half) * w + x];
            }
        }
    }

    static void BoxBlur3N(const float* src, float* dst, float* bufA, float* bufB, int w, int h, int size)
    {
        if (size <= 1)
        {
            std::memcpy(dst, src, sizeof(float) * (size_t)w * h);
            return;
        }
        BoxHorizontalN(src, bufA, w, h, size);
        BoxVerticalN(bufA, bufB, w, h, size);
        BoxHorizontalN(bufB, bufA, w, h, size);
        BoxVerticalN(bufA, bufB, w, h, size);
        BoxHorizontalN(bufB, bufA, w, h, size);
        BoxVerticalN(bufA, dst, w, h, size);
    }

    static int RunBlobResponse(const float* residual, const unsigned char* valid, int w, int h,
        float* outResp, signed char* outSign, unsigned char* outScale)
    {
        if (residual == nullptr || valid == nullptr || outResp == nullptr
            || outSign == nullptr || outScale == nullptr || w <= 0 || h <= 0)
            return 1;
        std::lock_guard<std::mutex> callLock(g_callMutex);
        WorkPool& pool = WorkPool::Instance();
        const int n = w * h;
        const int scaleCount = 4;
        const double scales[scaleCount] = { 3.0, 6.5, 9.0, 12.0 };
        const int blurCount = scaleCount * 2;
        size_t need = (size_t)n * (size_t)(blurCount * 3);
        if (g_blobArena.size() < need) g_blobArena.resize(need);
        float* base = g_blobArena.data();

        pool.ParallelFor(0, blurCount, 1, [&](int ts, int te)
        {
            for (int task = ts; task < te; ++task)
            {
                int si = task >> 1;
                double sigma = scales[si] * ((task & 1) == 0 ? 1.0 : 1.6);
                int box = BoxSizeForSigma(sigma);
                float* out = base + (size_t)task * n;
                float* bufA = base + (size_t)(blurCount + task) * n;
                float* bufB = base + (size_t)(blurCount * 2 + task) * n;
                BoxBlur3N(residual, out, bufA, bufB, w, h, box);
            }
        });

        int grain = std::max(1, h / (pool.Threads() * 3));
        if (grain > 8) grain = 8;
        pool.ParallelFor(0, h, grain, [&](int ys, int ye)
        {
            for (int y = ys; y < ye; ++y)
            {
                int off = y * w;
                for (int x = 0; x < w; ++x)
                {
                    int i = off + x;
                    if (!valid[i])
                    {
                        outResp[i] = 0.0f;
                        outSign[i] = 0;
                        outScale[i] = 0;
                        continue;
                    }
                    float best = 0.0f;
                    signed char sign = 0;
                    unsigned char scale = 0;
                    for (int si = 0; si < scaleCount; ++si)
                    {
                        const float* g1 = base + (size_t)(si * 2) * n;
                        const float* g2 = base + (size_t)(si * 2 + 1) * n;
                        float d = g1[i] - g2[i];
                        float ad = d >= 0.0f ? d : -d;
                        if (ad > best)
                        {
                            best = ad;
                            sign = d >= 0.0f ? (signed char)1 : (signed char)-1;
                            scale = (unsigned char)si;
                        }
                    }
                    outResp[i] = best;
                    outSign[i] = sign;
                    outScale[i] = scale;
                }
            }
        });
        return 0;
    }
}

extern "C" __declspec(dllexport) int __cdecl fd_blob_response(
    const float* residual, const unsigned char* valid, int w, int h,
    float* outResp, signed char* outSign, unsigned char* outScale)
{
    return RunBlobResponse(residual, valid, w, h, outResp, outSign, outScale);
}

extern "C" __declspec(dllexport) int __cdecl fd_gray_analyze(
    const void* gray, int isFloat, int srcW, int srcH,
    const int* masks, int maskCount, int workW, int workH,
    float* outFeature, float* outHeight, unsigned char* outValid, unsigned char* outEnhanced,
    double roiBrightnessGray, float* outWork, float* outColProfile)
{
    return RunAlgorithm(gray, isFloat, srcW, srcH, srcW, masks, maskCount, workW, workH,
        outFeature, outHeight, outValid, outEnhanced, roiBrightnessGray, outWork, outColProfile);
}

// 零拷贝入口：gray 指向整图 ROI 左上角像素，srcW/srcH 为 ROI 宽高，srcStride 为整图行宽
extern "C" __declspec(dllexport) int __cdecl fd_gray_analyze_strided(
    const void* gray, int isFloat, int srcW, int srcH, int srcStride,
    const int* masks, int maskCount, int workW, int workH,
    float* outFeature, float* outHeight, unsigned char* outValid, unsigned char* outEnhanced,
    double roiBrightnessGray, float* outWork, float* outColProfile)
{
    return RunAlgorithm(gray, isFloat, srcW, srcH, srcStride, masks, maskCount, workW, workH,
        outFeature, outHeight, outValid, outEnhanced, roiBrightnessGray, outWork, outColProfile);
}
