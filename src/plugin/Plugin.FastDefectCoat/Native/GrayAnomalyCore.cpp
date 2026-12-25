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
            if (hc > 16) hc = 16;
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
    static std::vector<float> g_dogRespArena;
    static std::vector<signed char> g_dogSignArena;
    static std::vector<unsigned char> g_dogScaleArena;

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
        if (n < 16)
        {
            unsigned long long smallSum = 0;
            for (int i = 0; i < n; ++i) smallSum += p[i];
            return smallSum;
        }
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

    static inline __m256 load_8rows(const float* base, int stride, int off)
    {
        return _mm256_set_ps(
            base[(size_t)7 * stride + off], base[(size_t)6 * stride + off],
            base[(size_t)5 * stride + off], base[(size_t)4 * stride + off],
            base[(size_t)3 * stride + off], base[(size_t)2 * stride + off],
            base[(size_t)1 * stride + off], base[off]);
    }

    static inline void store_8rows(float* base, int stride, int off, __m256 v)
    {
        alignas(32) float tmp[8];
        _mm256_store_ps(tmp, v);
        base[off] = tmp[0];
        base[(size_t)1 * stride + off] = tmp[1];
        base[(size_t)2 * stride + off] = tmp[2];
        base[(size_t)3 * stride + off] = tmp[3];
        base[(size_t)4 * stride + off] = tmp[4];
        base[(size_t)5 * stride + off] = tmp[5];
        base[(size_t)6 * stride + off] = tmp[6];
        base[(size_t)7 * stride + off] = tmp[7];
    }

    // 8 行并行滑窗（每行内部 float 累加顺序与标量逐位一致）
    static void BoxHorizontalN8Rows(const float* src, float* dst, int w, int h, int size)
    {
        int half = size / 2;
        int addOffset = size - half;
        float inv = 1.0f / (float)size;
        const __m256 invV = _mm256_set1_ps(inv);
        int y = 0;
        for (; y + 8 <= h; y += 8)
        {
            const float* sbase = src + (size_t)y * w;
            float* dbase = dst + (size_t)y * w;
            __m256 sum = _mm256_setzero_ps();
            for (int k = 0; k < size; ++k)
            {
                int idx = k - half;
                if (idx < 0) idx = 0;
                else if (idx >= w) idx = w - 1;
                sum = _mm256_add_ps(sum, load_8rows(sbase, w, idx));
            }
            int x = 0;
            int leftEnd = half < w ? half : w;
            for (; x < leftEnd; ++x)
            {
                store_8rows(dbase, w, x, _mm256_mul_ps(sum, invV));
                int addIdx = x + addOffset;
                if (addIdx >= w) addIdx = w - 1;
                __m256 add = load_8rows(sbase, w, addIdx);
                __m256 rem = load_8rows(sbase, w, 0);
                sum = _mm256_add_ps(sum, _mm256_sub_ps(add, rem));
            }
            int upper = w - 1 - addOffset;
            for (; x <= upper; ++x)
            {
                store_8rows(dbase, w, x, _mm256_mul_ps(sum, invV));
                __m256 add = load_8rows(sbase, w, x + addOffset);
                __m256 rem = load_8rows(sbase, w, x - half);
                sum = _mm256_add_ps(sum, _mm256_sub_ps(add, rem));
            }
            for (; x < w; ++x)
            {
                store_8rows(dbase, w, x, _mm256_mul_ps(sum, invV));
                __m256 add = load_8rows(sbase, w, w - 1);
                __m256 rem = load_8rows(sbase, w, x - half);
                sum = _mm256_add_ps(sum, _mm256_sub_ps(add, rem));
            }
        }
        for (; y < h; ++y)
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

    static void BoxHorizontalN(const float* src, float* dst, int w, int h, int size)
    {
        BoxHorizontalN8Rows(src, dst, w, h, size);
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

    static int RunBlobResponseCore(const float* residual, const unsigned char* valid, int w, int h,
        float* outResp, signed char* outSign, unsigned char* outScale)
    {
        if (residual == nullptr || valid == nullptr || outResp == nullptr
            || outSign == nullptr || outScale == nullptr || w <= 0 || h <= 0)
            return 1;
        WorkPool& pool = WorkPool::Instance();
        const int n = w * h;
        const int scaleCount = 4;
        const double scales[scaleCount] = { 3.0, 6.5, 9.0, 12.0 };
        const int blurCount = scaleCount * 2;
        bool anyInvalid = false;
        for (int i = 0; i < n; ++i)
        {
            if (!valid[i]) { anyInvalid = true; break; }
        }
        int arraysPerTask = anyInvalid ? 6 : 3;
        size_t need = (size_t)n * (size_t)(blurCount * arraysPerTask);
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
                if (!anyInvalid)
                {
                    float* bufA = base + (size_t)(blurCount + task) * n;
                    float* bufB = base + (size_t)(blurCount * 2 + task) * n;
                    BoxBlur3N(residual, out, bufA, bufB, w, h, box);
                }
                else
                {
                    // 归一化卷积：只统计有效像素，避免屏蔽/无效像素按 0 参与模糊产生边缘伪响应
                    size_t extraBase = (size_t)blurCount + (size_t)task * 5;
                    float* numDst = base + (extraBase + 0) * n;
                    float* denSrc = base + (extraBase + 1) * n;
                    float* denDst = base + (extraBase + 2) * n;
                    float* scratchA = base + (extraBase + 3) * n;
                    float* scratchB = base + (extraBase + 4) * n;
                    for (int i = 0; i < n; ++i)
                    {
                        unsigned char ok = valid[i];
                        out[i] = ok ? residual[i] : 0.0f;
                        denSrc[i] = ok ? 1.0f : 0.0f;
                    }
                    BoxBlur3N(out, numDst, scratchA, scratchB, w, h, box);
                    BoxBlur3N(denSrc, denDst, out, scratchB, w, h, box);
                    for (int i = 0; i < n; ++i)
                        out[i] = denDst[i] > 1e-6f ? numDst[i] / denDst[i] : 0.0f;
                }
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

    static int RunBlobResponse(const float* residual, const unsigned char* valid, int w, int h,
        float* outResp, signed char* outSign, unsigned char* outScale)
    {
        std::lock_guard<std::mutex> callLock(g_callMutex);
        return RunBlobResponseCore(residual, valid, w, h, outResp, outSign, outScale);
    }

    // ---------------- 精确双精度盒式模糊（供弱斑极值校验平滑复用，与托管 BoxBlur3 逐位一致） ----------------
#pragma float_control(push)
#pragma float_control(precise, on)
    static void BoxHorizontalExactRow(const float* src, float* dst, int w, int size,
        int half, int addOffset, double inv, int y)
    {
        size_t off = (size_t)y * (size_t)w;
        double sum = 0.0;
        for (int k = 0; k < size; ++k)
        {
            int idx = k - half;
            if (idx < 0) idx = 0;
            else if (idx >= w) idx = w - 1;
            sum += (double)src[off + idx];
        }
        int x = 0;
        int leftEnd = half < w ? half : w;
        for (; x < leftEnd; ++x)
        {
            dst[off + x] = (float)(sum * inv);
            int addIdx = x + addOffset;
            if (addIdx >= w) addIdx = w - 1;
            float diff = src[off + addIdx] - src[off];
            sum += (double)diff;
        }
        int upper = w - 1 - addOffset;
        for (; x <= upper; ++x)
        {
            dst[off + x] = (float)(sum * inv);
            float diff = src[off + x + addOffset] - src[off + x - half];
            sum += (double)diff;
        }
        for (; x < w; ++x)
        {
            dst[off + x] = (float)(sum * inv);
            float diff = src[off + w - 1] - src[off + x - half];
            sum += (double)diff;
        }
    }

    static void BoxVerticalExactCol(const float* src, float* dst, int w, int h, int size,
        int half, int addOffset, double inv, int x)
    {
        double sum = 0.0;
        for (int k = 0; k < size; ++k)
        {
            int idx = k - half;
            if (idx < 0) idx = 0;
            else if (idx >= h) idx = h - 1;
            sum += (double)src[(size_t)idx * (size_t)w + x];
        }
        int y = 0;
        int topEnd = half < h ? half : h;
        for (; y < topEnd; ++y)
        {
            dst[(size_t)y * (size_t)w + x] = (float)(sum * inv);
            int addIdx = y + addOffset;
            if (addIdx >= h) addIdx = h - 1;
            float diff = src[(size_t)addIdx * (size_t)w + x] - src[x];
            sum += (double)diff;
        }
        int upper = h - 1 - addOffset;
        for (; y <= upper; ++y)
        {
            dst[(size_t)y * (size_t)w + x] = (float)(sum * inv);
            float diff = src[(size_t)(y + addOffset) * (size_t)w + x] - src[(size_t)(y - half) * (size_t)w + x];
            sum += (double)diff;
        }
        for (; y < h; ++y)
        {
            dst[(size_t)y * (size_t)w + x] = (float)(sum * inv);
            float diff = src[(size_t)(h - 1) * (size_t)w + x] - src[(size_t)(y - half) * (size_t)w + x];
            sum += (double)diff;
        }
    }
#pragma float_control(pop)

    static inline __m128 load_4rows_ps(const float* r0, const float* r1, const float* r2, const float* r3, int off)
    {
        return _mm_set_ps(r3[off], r2[off], r1[off], r0[off]);
    }

    static void BoxHorizontalExactVec4(const float* src, float* dst, int w, int h, int size,
        int half, int addOffset, double inv)
    {
        const __m256d vinv = _mm256_set1_pd(inv);
        int y = 0;
        for (; y + 4 <= h; y += 4)
        {
            const float* r0 = src + (size_t)y * w;
            const float* r1 = r0 + w;
            const float* r2 = r1 + w;
            const float* r3 = r2 + w;
            float* d0 = dst + (size_t)y * w;
            float* d1 = d0 + w;
            float* d2 = d1 + w;
            float* d3 = d2 + w;
            __m256d sum = _mm256_setzero_pd();
            for (int k = 0; k < size; ++k)
            {
                int idx = k - half;
                if (idx < 0) idx = 0;
                else if (idx >= w) idx = w - 1;
                sum = _mm256_add_pd(sum, _mm256_cvtps_pd(load_4rows_ps(r0, r1, r2, r3, idx)));
            }
            int x = 0;
            int leftEnd = half < w ? half : w;
            for (; x < leftEnd; ++x)
            {
                alignas(16) float out[4];
                _mm_store_ps(out, _mm256_cvtpd_ps(_mm256_mul_pd(sum, vinv)));
                d0[x] = out[0]; d1[x] = out[1]; d2[x] = out[2]; d3[x] = out[3];
                int addIdx = x + addOffset;
                if (addIdx >= w) addIdx = w - 1;
                __m128 add = load_4rows_ps(r0, r1, r2, r3, addIdx);
                __m128 rem = load_4rows_ps(r0, r1, r2, r3, 0);
                sum = _mm256_add_pd(sum, _mm256_cvtps_pd(_mm_sub_ps(add, rem)));
            }
            int upper = w - 1 - addOffset;
            for (; x <= upper; ++x)
            {
                alignas(16) float out[4];
                _mm_store_ps(out, _mm256_cvtpd_ps(_mm256_mul_pd(sum, vinv)));
                d0[x] = out[0]; d1[x] = out[1]; d2[x] = out[2]; d3[x] = out[3];
                __m128 add = load_4rows_ps(r0, r1, r2, r3, x + addOffset);
                __m128 rem = load_4rows_ps(r0, r1, r2, r3, x - half);
                sum = _mm256_add_pd(sum, _mm256_cvtps_pd(_mm_sub_ps(add, rem)));
            }
            for (; x < w; ++x)
            {
                alignas(16) float out[4];
                _mm_store_ps(out, _mm256_cvtpd_ps(_mm256_mul_pd(sum, vinv)));
                d0[x] = out[0]; d1[x] = out[1]; d2[x] = out[2]; d3[x] = out[3];
                __m128 add = load_4rows_ps(r0, r1, r2, r3, w - 1);
                __m128 rem = load_4rows_ps(r0, r1, r2, r3, x - half);
                sum = _mm256_add_pd(sum, _mm256_cvtps_pd(_mm_sub_ps(add, rem)));
            }
        }
        for (; y < h; ++y)
            BoxHorizontalExactRow(src, dst, w, size, half, addOffset, inv, y);
    }

    static void BoxVerticalExactVec4(const float* src, float* dst, int w, int h, int size,
        int half, int addOffset, double inv)
    {
        const __m256d vinv = _mm256_set1_pd(inv);
        int x = 0;
        for (; x + 4 <= w; x += 4)
        {
            __m256d sum = _mm256_setzero_pd();
            for (int k = 0; k < size; ++k)
            {
                int idx = k - half;
                if (idx < 0) idx = 0;
                else if (idx >= h) idx = h - 1;
                __m256d v = _mm256_cvtps_pd(_mm_loadu_ps(src + (size_t)idx * w + x));
                sum = _mm256_add_pd(sum, v);
            }
            int y = 0;
            int topEnd = half < h ? half : h;
            for (; y < topEnd; ++y)
            {
                _mm_storeu_ps(dst + (size_t)y * w + x, _mm256_cvtpd_ps(_mm256_mul_pd(sum, vinv)));
                int addIdx = y + addOffset;
                if (addIdx >= h) addIdx = h - 1;
                __m128 addf = _mm_loadu_ps(src + (size_t)addIdx * w + x);
                __m128 remf = _mm_loadu_ps(src + x);
                __m128 difff = _mm_sub_ps(addf, remf);
                sum = _mm256_add_pd(sum, _mm256_cvtps_pd(difff));
            }
            int upper = h - 1 - addOffset;
            for (; y <= upper; ++y)
            {
                _mm_storeu_ps(dst + (size_t)y * w + x, _mm256_cvtpd_ps(_mm256_mul_pd(sum, vinv)));
                __m128 addf = _mm_loadu_ps(src + (size_t)(y + addOffset) * w + x);
                __m128 remf = _mm_loadu_ps(src + (size_t)(y - half) * w + x);
                __m128 difff = _mm_sub_ps(addf, remf);
                sum = _mm256_add_pd(sum, _mm256_cvtps_pd(difff));
            }
            for (; y < h; ++y)
            {
                _mm_storeu_ps(dst + (size_t)y * w + x, _mm256_cvtpd_ps(_mm256_mul_pd(sum, vinv)));
                __m128 addf = _mm_loadu_ps(src + (size_t)(h - 1) * w + x);
                __m128 remf = _mm_loadu_ps(src + (size_t)(y - half) * w + x);
                __m128 difff = _mm_sub_ps(addf, remf);
                sum = _mm256_add_pd(sum, _mm256_cvtps_pd(difff));
            }
        }
        for (; x < w; ++x)
            BoxVerticalExactCol(src, dst, w, h, size, half, addOffset, inv, x);
    }

    static void RunBoxBlur3ExactSingleVec(const float* src, float* dst, float* bufA, float* bufB,
        int w, int h, int size)
    {
        int half = size / 2;
        int addOffset = size - half;
        double inv = 1.0 / size;
        BoxHorizontalExactVec4(src, bufA, w, h, size, half, addOffset, inv);
        BoxVerticalExactVec4(bufA, bufB, w, h, size, half, addOffset, inv);
        BoxHorizontalExactVec4(bufB, bufA, w, h, size, half, addOffset, inv);
        BoxVerticalExactVec4(bufA, bufB, w, h, size, half, addOffset, inv);
        BoxHorizontalExactVec4(bufB, bufA, w, h, size, half, addOffset, inv);
        BoxVerticalExactVec4(bufA, dst, w, h, size, half, addOffset, inv);
    }

    static void BoxHorizontalExact(const float* src, float* dst, int w, int h, int size, WorkPool& pool)
    {
        (void)pool;
        int half = size / 2;
        int addOffset = size - half;
        double inv = 1.0 / size;
        for (int y = 0; y < h; ++y)
            BoxHorizontalExactRow(src, dst, w, size, half, addOffset, inv, y);
    }

    static void BoxVerticalExact(const float* src, float* dst, int w, int h, int size, WorkPool& pool)
    {
        (void)pool;
        int half = size / 2;
        int addOffset = size - half;
        double inv = 1.0 / size;
        for (int x = 0; x < w; ++x)
            BoxVerticalExactCol(src, dst, w, h, size, half, addOffset, inv, x);
    }

    // 多任务精确盒式模糊批处理：按任务行/列整体并行（每行/列内部累加顺序不变，结果与逐任务串行逐位一致）
    static int RunBoxBlur3ExactBatch(const float* src, int taskCount, int w, int h,
        float** dsts, float** bufAs, float** bufBs, const int* sizes)
    {
        if (src == nullptr || taskCount <= 0 || w <= 0 || h <= 0)
            return 1;
        if (dsts == nullptr || bufAs == nullptr || bufBs == nullptr || sizes == nullptr)
            return 1;
        WorkPool& pool = WorkPool::Instance();
        size_t n = (size_t)w * (size_t)h;
        for (int t = 0; t < taskCount; ++t)
        {
            if (dsts[t] == nullptr || bufAs[t] == nullptr || bufBs[t] == nullptr) return 1;
            if (sizes[t] <= 1)
                std::memcpy(dsts[t], src, sizeof(float) * n);
        }
        if (taskCount == 1)
        {
            if (sizes[0] > 1)
                RunBoxBlur3ExactSingleVec(src, dsts[0], bufAs[0], bufBs[0], w, h, sizes[0]);
            return 0;
        }
        auto horizPass = [&](float** inBufs, const float* singleSrc, float** out)
        {
            int jobs = taskCount * h;
            int grain = std::max(1, jobs / (pool.Threads() * 3));
            if (grain > 8) grain = 8;
            pool.ParallelFor(0, jobs, grain, [&](int js, int je)
            {
                for (int job = js; job < je; ++job)
                {
                    int t = job / h;
                    int y = job - t * h;
                    int size = sizes[t];
                    if (size <= 1) continue;
                    int half = size / 2;
                    int addOffset = size - half;
                    double inv = 1.0 / size;
                    const float* in = inBufs != nullptr ? inBufs[t] : singleSrc;
                    BoxHorizontalExactRow(in, out[t], w, size, half, addOffset, inv, y);
                }
            });
        };
        auto vertPass = [&](float** in, float** out)
        {
            int jobs = taskCount * w;
            int grain = std::max(1, jobs / (pool.Threads() * 3));
            if (grain > 8) grain = 8;
            pool.ParallelFor(0, jobs, grain, [&](int js, int je)
            {
                for (int job = js; job < je; ++job)
                {
                    int t = job / w;
                    int x = job - t * w;
                    int size = sizes[t];
                    if (size <= 1) continue;
                    int half = size / 2;
                    int addOffset = size - half;
                    double inv = 1.0 / size;
                    BoxVerticalExactCol(in[t], out[t], w, h, size, half, addOffset, inv, x);
                }
            });
        };
        horizPass(nullptr, src, bufAs);
        vertPass(bufAs, bufBs);
        horizPass(bufBs, nullptr, bufAs);
        vertPass(bufAs, bufBs);
        horizPass(bufBs, nullptr, bufAs);
        vertPass(bufAs, dsts);
        return 0;
    }

    static int RunBoxBlur3Exact(const float* src, float* dst, float* bufA, float* bufB,
        int w, int h, int size)
    {
        if (src == nullptr || dst == nullptr || bufA == nullptr || bufB == nullptr || w <= 0 || h <= 0)
            return 1;
        if (size <= 1)
        {
            std::memcpy(dst, src, sizeof(float) * (size_t)w * (size_t)h);
            return 0;
        }
        WorkPool& pool = WorkPool::Instance();
        BoxHorizontalExact(src, bufA, w, h, size, pool);
        BoxVerticalExact(bufA, bufB, w, h, size, pool);
        BoxHorizontalExact(bufB, bufA, w, h, size, pool);
        BoxVerticalExact(bufA, bufB, w, h, size, pool);
        BoxHorizontalExact(bufB, bufA, w, h, size, pool);
        BoxVerticalExact(bufA, dst, w, h, size, pool);
        return 0;
    }
}


    // ---------------- 方向无关多尺度 Hessian 结构分析（v2） ----------------
    struct V2Kernel
    {
        std::vector<float> g;
        std::vector<float> d1;
        std::vector<float> d2;
        int radius = 0;
        double normG = 0.0;
        double normD2 = 0.0;
        double gainD2 = 1.0;
    };

    static std::vector<float> g_v2Arena;

    static inline int v2_mirror(int i, int n)
    {
        if (n <= 1) return 0;
        while (i < 0 || i >= n)
        {
            if (i < 0) i = -i;
            if (i >= n) i = 2 * n - 2 - i;
        }
        return i;
    }

    static void v2_box_blur_weighted(const float* src, const float* weight, int w, int h, int radius,
        float* dst, float* tmpV, float* tmpW, WorkPool& pool, bool weightIsOne)
    {
        if (radius < 0) radius = 0;
        int r = radius;
        int maxLen = std::max(w, h) + 1;
        int grainH = std::max(1, h / (pool.Threads() * 3));
        if (grainH > 8) grainH = 8;
        if (weightIsOne)
        {
            // 权重恒为 1（无屏蔽无效像素）：省略权重前缀与 tmpW 读写，除法按实际窗口像素数，与加权口径逐位一致
            pool.ParallelFor(0, h, grainH, [&](int ys, int ye)
            {
                static thread_local std::vector<double> prefV;
                if ((int)prefV.size() < maxLen) prefV.resize(maxLen);
                double* pv = prefV.data();
                for (int y = ys; y < ye; ++y)
                {
                    int off = y * w;
                    pv[0] = 0.0;
                    for (int x = 0; x < w; ++x)
                        pv[x + 1] = pv[x] + (double)src[off + x];
                    for (int x = 0; x < w; ++x)
                    {
                        int l = x - r;
                        if (l < 0) l = 0;
                        int rr = x + r + 1;
                        if (rr > w) rr = w;
                        tmpV[off + x] = (float)(pv[rr] - pv[l]);
                    }
                }
            });
            int grainW = std::max(1, w / (pool.Threads() * 3));
            if (grainW > 8) grainW = 8;
            pool.ParallelFor(0, w, grainW, [&](int xs, int xe)
            {
                static thread_local std::vector<double> prefV;
                if ((int)prefV.size() < maxLen) prefV.resize(maxLen);
                double* pv = prefV.data();
                for (int x = xs; x < xe; ++x)
                {
                    pv[0] = 0.0;
                    for (int y = 0; y < h; ++y)
                        pv[y + 1] = pv[y] + (double)tmpV[y * w + x];
                    int xl = x - r;
                    if (xl < 0) xl = 0;
                    int xr = x + r + 1;
                    if (xr > w) xr = w;
                    double colCount = (double)(xr - xl);
                    for (int y = 0; y < h; ++y)
                    {
                        int l = y - r;
                        if (l < 0) l = 0;
                        int rr = y + r + 1;
                        if (rr > h) rr = h;
                        double sumW = colCount * (double)(rr - l);
                        dst[y * w + x] = sumW > 1e-12 ? (float)((pv[rr] - pv[l]) / sumW) : 0.0f;
                    }
                }
            });
            return;
        }
        // 行/列独立计算，每条前缀和仍按原顺序累加，结果与串行逐位一致
        pool.ParallelFor(0, h, grainH, [&](int ys, int ye)
        {
            static thread_local std::vector<double> prefV, prefW;
            if ((int)prefV.size() < maxLen) prefV.resize(maxLen);
            if ((int)prefW.size() < maxLen) prefW.resize(maxLen);
            double* pv = prefV.data();
            double* pw = prefW.data();
            for (int y = ys; y < ye; ++y)
            {
                int off = y * w;
                pv[0] = 0.0;
                pw[0] = 0.0;
                for (int x = 0; x < w; ++x)
                {
                    int idx = off + x;
                    double wt = (double)weight[idx];
                    pv[x + 1] = pv[x] + (double)src[idx] * wt;
                    pw[x + 1] = pw[x] + wt;
                }
                for (int x = 0; x < w; ++x)
                {
                    int l = x - r;
                    if (l < 0) l = 0;
                    int rr = x + r + 1;
                    if (rr > w) rr = w;
                    tmpV[off + x] = (float)(pv[rr] - pv[l]);
                    tmpW[off + x] = (float)(pw[rr] - pw[l]);
                }
            }
        });
        int grainW = std::max(1, w / (pool.Threads() * 3));
        if (grainW > 8) grainW = 8;
        pool.ParallelFor(0, w, grainW, [&](int xs, int xe)
        {
            static thread_local std::vector<double> prefV, prefW;
            if ((int)prefV.size() < maxLen) prefV.resize(maxLen);
            if ((int)prefW.size() < maxLen) prefW.resize(maxLen);
            double* pv = prefV.data();
            double* pw = prefW.data();
            for (int x = xs; x < xe; ++x)
            {
                pv[0] = 0.0;
                pw[0] = 0.0;
                for (int y = 0; y < h; ++y)
                {
                    int idx = y * w + x;
                    pv[y + 1] = pv[y] + (double)tmpV[idx];
                    pw[y + 1] = pw[y] + (double)tmpW[idx];
                }
                for (int y = 0; y < h; ++y)
                {
                    int l = y - r;
                    if (l < 0) l = 0;
                    int rr = y + r + 1;
                    if (rr > h) rr = h;
                    double sumW = pw[rr] - pw[l];
                    dst[y * w + x] = sumW > 1e-12 ? (float)((pv[rr] - pv[l]) / sumW) : 0.0f;
                }
            }
        });
    }

    static V2Kernel v2_build_kernel(double sigma)
    {
        V2Kernel k;
        int radius = (int)(4.0 * sigma + 0.5);
        int len = 2 * radius + 1;
        k.radius = radius;
        k.g.resize(len);
        k.d1.resize(len);
        k.d2.resize(len);
        double inv = 1.0 / (2.0 * sigma * sigma);
        double sum = 0.0;
        for (int i = -radius; i <= radius; ++i)
        {
            double v = std::exp(-(double)(i * i) * inv);
            k.g[i + radius] = (float)v;
            sum += v;
        }
        double invSum = 1.0 / sum;
        double s2 = sigma * sigma;
        double s4 = s2 * s2;
        double normG = 0.0, normD2 = 0.0;
        for (int i = -radius; i <= radius; ++i)
        {
            double gv = (double)k.g[i + radius] * invSum;
            k.g[i + radius] = (float)gv;
            double v1 = -(double)i / s2 * gv;
            double v2 = (((double)i * i) / s4 - 1.0 / s2) * gv;
            k.d1[i + radius] = (float)v1;
            k.d2[i + radius] = (float)v2;
            normG += gv * gv;
            normD2 += v2 * v2;
        }
        k.normG = std::sqrt(normG);
        k.normD2 = std::sqrt(normD2);
        k.gainD2 = s2 * k.normD2 * k.normG;
        if (k.gainD2 < 1e-9) k.gainD2 = 1e-9;
        return k;
    }

    static void v2_convolve_x(const float* src, float* dst, int w, int h, const std::vector<float>& kernel,
        int radius, WorkPool& pool)
    {
        int len = 2 * radius + 1;
        int padLen = w + 2 * radius;
        int lenPad = ((len + 7) / 8) * 8;
        std::vector<int> map(padLen);
        for (int p = 0; p < padLen; ++p) map[p] = v2_mirror(p - radius, w);
        std::vector<float> kwPad(lenPad, 0.0f);
        for (int k = 0; k < len; ++k) kwPad[k] = kernel[k];
        int grain = std::max(1, h / (pool.Threads() * 6));
        if (grain > 4) grain = 4;
        pool.ParallelFor(0, h, grain, [&](int ys, int ye)
        {
            static thread_local std::vector<float> pad;
            if ((int)pad.size() < padLen + 16) pad.resize(padLen + 16);
            for (int y = ys; y < ye; ++y)
            {
                const float* row = src + (size_t)y * w;
                for (int p = 0; p < padLen; ++p) pad[p] = row[map[p]];
                for (int p = padLen; p < padLen + 16; ++p) pad[p] = 0.0f;
                float* drow = dst + (size_t)y * w;
                int x = 0;
                const float* padData = pad.data();
                const float* kw = kwPad.data();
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
                    const float* pp = padData + x;
                    for (int kk = 0; kk < lenPad; kk += 8)
                    {
                        const float* kp = kw + kk;
                        const float* q = pp + kk;
                        a0 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 0), _mm256_loadu_ps(q + 0), a0);
                        a1 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 1), _mm256_loadu_ps(q + 1), a1);
                        a2 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 2), _mm256_loadu_ps(q + 2), a2);
                        a3 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 3), _mm256_loadu_ps(q + 3), a3);
                        a4 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 4), _mm256_loadu_ps(q + 4), a4);
                        a5 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 5), _mm256_loadu_ps(q + 5), a5);
                        a6 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 6), _mm256_loadu_ps(q + 6), a6);
                        a7 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 7), _mm256_loadu_ps(q + 7), a7);
                    }
                    __m256 s0 = _mm256_add_ps(_mm256_add_ps(a0, a1), _mm256_add_ps(a2, a3));
                    __m256 s1 = _mm256_add_ps(_mm256_add_ps(a4, a5), _mm256_add_ps(a6, a7));
                    _mm256_storeu_ps(drow + x, _mm256_add_ps(s0, s1));
                }
                for (; x < w; ++x)
                {
                    float sum = 0.0f;
                    for (int k = 0; k < len; ++k) sum += kernel[k] * padData[x + k];
                    drow[x] = sum;
                }
            }
        });
    }

    static void v2_convolve_y(const float* src, float* dst, int w, int h, const std::vector<float>& kernel,
        int radius, WorkPool& pool)
    {
        int len = 2 * radius + 1;
        std::vector<int> map((size_t)h * len);
        for (int y = 0; y < h; ++y)
            for (int k = 0; k < len; ++k)
                map[(size_t)y * len + k] = v2_mirror(y + k - radius, h);
        int grain = std::max(1, h / (pool.Threads() * 3));
        if (grain > 8) grain = 8;
        pool.ParallelFor(0, h, grain, [&](int ys, int ye)
        {
            const float* kw = kernel.data();
            const int* mapData = map.data();
            for (int y = ys; y < ye; ++y)
            {
                float* drow = dst + (size_t)y * w;
                const int* rowMap = mapData + (size_t)y * len;
                int x = 0;
                for (; x + 8 <= w; x += 8)
                {
                    __m256 sum = _mm256_setzero_ps();
                    for (int k = 0; k < len; ++k)
                    {
                        const float* srow = src + (size_t)rowMap[k] * w + x;
                        sum = _mm256_fmadd_ps(_mm256_broadcast_ss(kw + k), _mm256_loadu_ps(srow), sum);
                    }
                    _mm256_storeu_ps(drow + x, sum);
                }
                for (; x < w; ++x)
                {
                    float sum = 0.0f;
                    for (int k = 0; k < len; ++k)
                        sum += kw[k] * src[(size_t)rowMap[k] * w + x];
                    drow[x] = sum;
                }
            }
        });
    }

    static inline void v2_conv_row_avx2(const float* padData, float* drow, int w,
        const float* kernel, int len)
    {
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
            const float* pp = padData + x;
            int kk = 0;
            for (; kk + 8 <= len; kk += 8)
            {
                const float* kp = kernel + kk;
                const float* q = pp + kk;
                a0 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 0), _mm256_loadu_ps(q + 0), a0);
                a1 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 1), _mm256_loadu_ps(q + 1), a1);
                a2 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 2), _mm256_loadu_ps(q + 2), a2);
                a3 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 3), _mm256_loadu_ps(q + 3), a3);
                a4 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 4), _mm256_loadu_ps(q + 4), a4);
                a5 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 5), _mm256_loadu_ps(q + 5), a5);
                a6 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 6), _mm256_loadu_ps(q + 6), a6);
                a7 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 7), _mm256_loadu_ps(q + 7), a7);
            }
            int rem = len - kk;
            if (rem > 0)
            {
                const float* kp = kernel + kk;
                const float* q = pp + kk;
                a0 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 0), _mm256_loadu_ps(q + 0), a0);
                if (rem > 1) a1 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 1), _mm256_loadu_ps(q + 1), a1);
                if (rem > 2) a2 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 2), _mm256_loadu_ps(q + 2), a2);
                if (rem > 3) a3 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 3), _mm256_loadu_ps(q + 3), a3);
                if (rem > 4) a4 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 4), _mm256_loadu_ps(q + 4), a4);
                if (rem > 5) a5 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 5), _mm256_loadu_ps(q + 5), a5);
                if (rem > 6) a6 = _mm256_fmadd_ps(_mm256_broadcast_ss(kp + 6), _mm256_loadu_ps(q + 6), a6);
            }
            __m256 s0 = _mm256_add_ps(_mm256_add_ps(a0, a1), _mm256_add_ps(a2, a3));
            __m256 s1 = _mm256_add_ps(_mm256_add_ps(a4, a5), _mm256_add_ps(a6, a7));
            _mm256_storeu_ps(drow + x, _mm256_add_ps(s0, s1));
        }
        for (; x < w; ++x)
        {
            float sum = 0.0f;
            for (int k = 0; k < len; ++k) sum += kernel[k] * padData[x + k];
            drow[x] = sum;
        }
    }

    // 快速高精度 exp(-2*r^2)（r∈[0,1]）：8 等分 + 8 阶泰勒 + 三次平方恢复，
    // 双精度误差 <1e-10，结果写入 float 时与 std::exp 基本逐位一致
    static inline double fast_exp_neg_2r2(double r)
    {
        double y = -0.25 * r * r;
        double p = 1.0 + y * (1.0 + y * (0.5 + y * (1.0 / 6.0 + y * (1.0 / 24.0
            + y * (1.0 / 120.0 + y * (1.0 / 720.0 + y * (1.0 / 5040.0 + y * (1.0 / 40320.0))))))));
        p *= p; p *= p; p *= p;
        return p;
    }

    static inline __m256d load4f_pd(const float* ptr)
    {
        return _mm256_cvtps_pd(_mm_loadu_ps(ptr));
    }

    static inline void store4f_pd(float* ptr, __m256d v)
    {
        _mm_storeu_ps(ptr, _mm256_cvtpd_ps(v));
    }

    static inline __m256d fast_exp_neg_2r2_vec(__m256d r)
    {
        __m256d y = _mm256_mul_pd(_mm256_mul_pd(_mm256_set1_pd(-0.25), r), r);
        __m256d p = _mm256_set1_pd(1.0 / 40320.0);
        p = _mm256_fmadd_pd(y, p, _mm256_set1_pd(1.0 / 5040.0));
        p = _mm256_fmadd_pd(y, p, _mm256_set1_pd(1.0 / 720.0));
        p = _mm256_fmadd_pd(y, p, _mm256_set1_pd(1.0 / 120.0));
        p = _mm256_fmadd_pd(y, p, _mm256_set1_pd(1.0 / 24.0));
        p = _mm256_fmadd_pd(y, p, _mm256_set1_pd(1.0 / 6.0));
        p = _mm256_fmadd_pd(y, p, _mm256_set1_pd(0.5));
        p = _mm256_fmadd_pd(y, p, _mm256_set1_pd(1.0));
        p = _mm256_fmadd_pd(y, p, _mm256_set1_pd(1.0));
        p = _mm256_mul_pd(p, p);
        p = _mm256_mul_pd(p, p);
        p = _mm256_mul_pd(p, p);
        return p;
    }

    static void v2_scale_filter(const float* src,
        float* tmpA, float* tmpB, float* tmpC, int w, int h, const V2Kernel& k, WorkPool& pool,
        const float* noise, const float* residual, const unsigned char* workValid,
        float* lineZ, float* blobZ, float* lineContrast, float* blobContrast,
        float* cos2, float* sin2, float* coherence, unsigned char* lineScale, unsigned char* blobScale,
        int scaleIndex, double sigma, double gainD2, bool allowBlob, double structureGain, bool allValid)
    {
        int radius = k.radius;
        int len = 2 * radius + 1;
        int padLen = w + 2 * radius;
        static thread_local std::vector<int> mapXBuf, mapYBuf;
        if ((int)mapXBuf.size() < padLen) mapXBuf.resize(padLen);
        int* mapX = mapXBuf.data();
        for (int p = 0; p < padLen; ++p) mapX[p] = v2_mirror(p - radius, w);
        int grain = std::max(1, h / (pool.Threads() * 3));
        if (grain > 8) grain = 8;
        pool.ParallelFor(0, h, grain, [&](int ys, int ye)
        {
            static thread_local std::vector<float> pad;
            if ((int)pad.size() < padLen + 16) pad.resize(padLen + 16);
            for (int y = ys; y < ye; ++y)
            {
                const float* row = src + (size_t)y * w;
                for (int p = 0; p < padLen; ++p) pad[p] = row[mapX[p]];
                for (int p = padLen; p < padLen + 16; ++p) pad[p] = 0.0f;
                const float* padData = pad.data();
                v2_conv_row_avx2(padData, tmpA + (size_t)y * w, w, k.d2.data(), len);
                v2_conv_row_avx2(padData, tmpB + (size_t)y * w, w, k.g.data(), len);
                v2_conv_row_avx2(padData, tmpC + (size_t)y * w, w, k.d1.data(), len);
            }
        });
        size_t mapYCount = (size_t)h * len;
        if (mapYBuf.size() < mapYCount) mapYBuf.resize(mapYCount);
        int* mapYData = mapYBuf.data();
        for (int y = 0; y < h; ++y)
            for (int kk = 0; kk < len; ++kk)
                mapYData[(size_t)y * len + kk] = v2_mirror(y + kk - radius, h);
        const double sigma2 = sigma * sigma;
        const double invGain = 1.0 / (gainD2 > 1e-9 ? gainD2 : 1e-9);
        const double kBeta = 0.5;
        pool.ParallelFor(0, h, grain, [&](int ys, int ye)
        {
            const float* kg = k.g.data();
            const float* kd1 = k.d1.data();
            const float* kd2 = k.d2.data();
            const int* mapData = mapYData;
            static thread_local std::vector<float> rowIxxBuf, rowIyyBuf, rowIxyBuf;
            if ((int)rowIxxBuf.size() < w) rowIxxBuf.resize(w);
            if ((int)rowIyyBuf.size() < w) rowIyyBuf.resize(w);
            if ((int)rowIxyBuf.size() < w) rowIxyBuf.resize(w);
            float* rowIxx = rowIxxBuf.data();
            float* rowIyy = rowIyyBuf.data();
            float* rowIxy = rowIxyBuf.data();
            for (int y = ys; y < ye; ++y)
            {
                const int* rowMap = mapData + (size_t)y * len;
                int x = 0;
                for (; x + 16 <= w; x += 16)
                {
                    __m256 sxx0 = _mm256_setzero_ps();
                    __m256 syy0 = _mm256_setzero_ps();
                    __m256 sxy0 = _mm256_setzero_ps();
                    __m256 sxx1 = _mm256_setzero_ps();
                    __m256 syy1 = _mm256_setzero_ps();
                    __m256 sxy1 = _mm256_setzero_ps();
                    for (int kk = 0; kk < len; ++kk)
                    {
                        int r = rowMap[kk];
                        const float* ra = tmpA + (size_t)r * w + x;
                        const float* rb = tmpB + (size_t)r * w + x;
                        const float* rc = tmpC + (size_t)r * w + x;
                        __m256 vkg = _mm256_broadcast_ss(kg + kk);
                        __m256 vkd2 = _mm256_broadcast_ss(kd2 + kk);
                        __m256 vkd1 = _mm256_broadcast_ss(kd1 + kk);
                        sxx0 = _mm256_fmadd_ps(vkg, _mm256_loadu_ps(ra), sxx0);
                        syy0 = _mm256_fmadd_ps(vkd2, _mm256_loadu_ps(rb), syy0);
                        sxy0 = _mm256_fmadd_ps(vkd1, _mm256_loadu_ps(rc), sxy0);
                        sxx1 = _mm256_fmadd_ps(vkg, _mm256_loadu_ps(ra + 8), sxx1);
                        syy1 = _mm256_fmadd_ps(vkd2, _mm256_loadu_ps(rb + 8), syy1);
                        sxy1 = _mm256_fmadd_ps(vkd1, _mm256_loadu_ps(rc + 8), sxy1);
                    }
                    _mm256_storeu_ps(rowIxx + x, sxx0);
                    _mm256_storeu_ps(rowIyy + x, syy0);
                    _mm256_storeu_ps(rowIxy + x, sxy0);
                    _mm256_storeu_ps(rowIxx + x + 8, sxx1);
                    _mm256_storeu_ps(rowIyy + x + 8, syy1);
                    _mm256_storeu_ps(rowIxy + x + 8, sxy1);
                }
                for (; x + 8 <= w; x += 8)
                {
                    __m256 sxx = _mm256_setzero_ps();
                    __m256 syy = _mm256_setzero_ps();
                    __m256 sxy = _mm256_setzero_ps();
                    for (int kk = 0; kk < len; ++kk)
                    {
                        int r = rowMap[kk];
                        const float* ra = tmpA + (size_t)r * w + x;
                        const float* rb = tmpB + (size_t)r * w + x;
                        const float* rc = tmpC + (size_t)r * w + x;
                        sxx = _mm256_fmadd_ps(_mm256_broadcast_ss(kg + kk), _mm256_loadu_ps(ra), sxx);
                        syy = _mm256_fmadd_ps(_mm256_broadcast_ss(kd2 + kk), _mm256_loadu_ps(rb), syy);
                        sxy = _mm256_fmadd_ps(_mm256_broadcast_ss(kd1 + kk), _mm256_loadu_ps(rc), sxy);
                    }
                    _mm256_storeu_ps(rowIxx + x, sxx);
                    _mm256_storeu_ps(rowIyy + x, syy);
                    _mm256_storeu_ps(rowIxy + x, sxy);
                }
                for (; x < w; ++x)
                {
                    float sxx = 0.0f, syy = 0.0f, sxy = 0.0f;
                    for (int kk = 0; kk < len; ++kk)
                    {
                        int r = rowMap[kk];
                        sxx += kg[kk] * tmpA[(size_t)r * w + x];
                        syy += kd2[kk] * tmpB[(size_t)r * w + x];
                        sxy += kd1[kk] * tmpC[(size_t)r * w + x];
                    }
                    rowIxx[x] = sxx;
                    rowIyy[x] = syy;
                    rowIxy[x] = sxy;
                }
                // 垂直卷积完成后立即做特征值分解与结构更新，数据仍在 L1 缓存
                int off = y * w;
                const __m256d vZero = _mm256_setzero_pd();
                const __m256d vOne = _mm256_set1_pd(1.0);
                const __m256d vNegOne = _mm256_set1_pd(-1.0);
                const __m256d vHalf = _mm256_set1_pd(0.5);
                const __m256d vFour = _mm256_set1_pd(4.0);
                const __m256d vEps12 = _mm256_set1_pd(1e-12);
                const __m256d vEps9 = _mm256_set1_pd(1e-9);
                const __m256d vMinMajor = _mm256_set1_pd(1e-8);
                const __m256d vGain = _mm256_set1_pd(structureGain);
                const __m256d vSignBit = _mm256_castsi256_pd(_mm256_set1_epi64x(0x8000000000000000LL));
                const __m256d vSigma2 = _mm256_set1_pd(sigma2);
                const __m256d vInvGain = _mm256_set1_pd(invGain);
                int xx = 0;
                for (; xx + 4 <= w; xx += 4)
                {
                    int idx = off + xx;
                    __m256d validMask;
                    if (allValid)
                    {
                        validMask = _mm256_castsi256_pd(_mm256_set1_epi64x(-1));
                    }
                    else
                    {
                        unsigned int vm = *reinterpret_cast<const unsigned int*>(workValid + idx);
                        if (vm == 0) continue;
                        __m128i vb = _mm_cvtsi32_si128((int)vm);
                        __m256d vValid = _mm256_castsi256_pd(_mm256_cvtepi32_epi64(_mm_cvtepu8_epi32(vb)));
                        validMask = _mm256_cmp_pd(vValid, vZero, _CMP_GT_OQ);
                    }
                    __m256d rxx = load4f_pd(rowIxx + xx);
                    __m256d ryy = load4f_pd(rowIyy + xx);
                    __m256d rxy = load4f_pd(rowIxy + xx);
                    __m256d vnz = load4f_pd(noise + idx);
                    __m256d nzLe = _mm256_cmp_pd(vnz, vEps9, _CMP_LE_OQ);
                    vnz = _mm256_blendv_pd(vnz, vEps9, nzLe);
                    __m256d norm = _mm256_div_pd(vInvGain, vnz);
                    __m256d hxx = _mm256_mul_pd(_mm256_mul_pd(vSigma2, rxx), norm);
                    __m256d hyy = _mm256_mul_pd(_mm256_mul_pd(vSigma2, ryy), norm);
                    __m256d hxy = _mm256_mul_pd(_mm256_mul_pd(vSigma2, rxy), norm);
                    __m256d trace = _mm256_mul_pd(vHalf, _mm256_add_pd(hxx, hyy));
                    __m256d hd = _mm256_sub_pd(hxx, hyy);
                    __m256d hxy4 = _mm256_mul_pd(vFour, hxy);
                    __m256d hxy4sq = _mm256_mul_pd(hxy4, hxy);
                    __m256d r2 = _mm256_add_pd(_mm256_mul_pd(hd, hd), hxy4sq);
                    __m256d diff = _mm256_mul_pd(vHalf, _mm256_sqrt_pd(r2));
                    __m256d lamA = _mm256_add_pd(trace, diff);
                    __m256d lamB = _mm256_sub_pd(trace, diff);
                    __m256d absA = _mm256_andnot_pd(vSignBit, lamA);
                    __m256d absB = _mm256_andnot_pd(vSignBit, lamB);
                    __m256d aGeB = _mm256_cmp_pd(absA, absB, _CMP_GE_OQ);
                    __m256d major = _mm256_blendv_pd(absB, absA, aGeB);
                    __m256d minor = _mm256_blendv_pd(absA, absB, aGeB);
                    __m256d majorAlg = _mm256_blendv_pd(lamB, lamA, aGeB);
                    __m256d active = _mm256_and_pd(validMask, _mm256_cmp_pd(major, vMinMajor, _CMP_GE_OQ));
                    if (_mm256_movemask_pd(active) == 0) continue;
                    __m256d polGt = _mm256_cmp_pd(majorAlg, vZero, _CMP_GT_OQ);
                    __m256d polarity = _mm256_blendv_pd(vOne, vNegOne, polGt);
                    __m256d oldLineZ = load4f_pd(lineZ + idx);
                    __m256d existingLine = _mm256_andnot_pd(vSignBit, oldLineZ);
                    __m256d majorGain = _mm256_mul_pd(major, vGain);
                    __m256d candLine = _mm256_and_pd(active, _mm256_cmp_pd(majorGain, existingLine, _CMP_GT_OQ));
                    if (_mm256_movemask_pd(candLine) != 0)
                    {
                        __m256d ratio = _mm256_div_pd(minor, _mm256_add_pd(major, vEps12));
                        __m256d lineMag = _mm256_mul_pd(major, fast_exp_neg_2r2_vec(ratio));
                        __m256d lz = _mm256_mul_pd(lineMag, vGain);
                        __m256d lineUpdate = _mm256_and_pd(candLine,
                            _mm256_and_pd(_mm256_cmp_pd(lineMag, vZero, _CMP_GT_OQ),
                                _mm256_cmp_pd(lz, existingLine, _CMP_GT_OQ)));
                        int lineBits = _mm256_movemask_pd(lineUpdate);
                        if (lineBits != 0)
                        {
                            __m256d newLineZ = _mm256_mul_pd(polarity, lz);
                            __m256d resAbs = _mm256_andnot_pd(vSignBit, load4f_pd(residual + idx));
                            __m256d newLC = _mm256_mul_pd(polarity, resAbs);
                            __m256d invR = _mm256_div_pd(vOne, _mm256_add_pd(diff, diff));
                            __m256d sgn = _mm256_blendv_pd(vOne, vNegOne, aGeB);
                            __m256d cos2Calc = _mm256_mul_pd(_mm256_mul_pd(sgn, hd), invR);
                            __m256d sin2Calc = _mm256_mul_pd(_mm256_mul_pd(sgn, _mm256_add_pd(hxy, hxy)), invR);
                            __m256d r2Pos = _mm256_cmp_pd(r2, vZero, _CMP_GT_OQ);
                            __m256d newCos2 = _mm256_blendv_pd(vNegOne, cos2Calc, r2Pos);
                            __m256d newSin2 = _mm256_blendv_pd(vZero, sin2Calc, r2Pos);
                            __m256d coh = _mm256_div_pd(_mm256_sub_pd(major, minor),
                                _mm256_add_pd(_mm256_add_pd(major, minor), vEps12));
                            if (lineBits == 15)
                            {
                                // 4 像素全更新（首尺度常态）：直接覆盖写，省去旧值加载与混合
                                store4f_pd(lineZ + idx, newLineZ);
                                store4f_pd(lineContrast + idx, newLC);
                                store4f_pd(cos2 + idx, newCos2);
                                store4f_pd(sin2 + idx, newSin2);
                                store4f_pd(coherence + idx, coh);
                                *reinterpret_cast<unsigned int*>(lineScale + idx) =
                                    (unsigned int)scaleIndex * 0x01010101u;
                            }
                            else
                            {
                                store4f_pd(lineZ + idx, _mm256_blendv_pd(oldLineZ, newLineZ, lineUpdate));
                                store4f_pd(lineContrast + idx,
                                    _mm256_blendv_pd(load4f_pd(lineContrast + idx), newLC, lineUpdate));
                                store4f_pd(cos2 + idx,
                                    _mm256_blendv_pd(load4f_pd(cos2 + idx), newCos2, lineUpdate));
                                store4f_pd(sin2 + idx,
                                    _mm256_blendv_pd(load4f_pd(sin2 + idx), newSin2, lineUpdate));
                                store4f_pd(coherence + idx,
                                    _mm256_blendv_pd(load4f_pd(coherence + idx), coh, lineUpdate));
                                if (lineBits & 1) lineScale[idx] = (unsigned char)scaleIndex;
                                if (lineBits & 2) lineScale[idx + 1] = (unsigned char)scaleIndex;
                                if (lineBits & 4) lineScale[idx + 2] = (unsigned char)scaleIndex;
                                if (lineBits & 8) lineScale[idx + 3] = (unsigned char)scaleIndex;
                            }
                        }
                    }
                    if (allowBlob)
                    {
                        __m256d sameSign = _mm256_cmp_pd(_mm256_mul_pd(lamA, lamB), vZero, _CMP_GT_OQ);
                        __m256d oldBlobZ = load4f_pd(blobZ + idx);
                        __m256d existingBlob = _mm256_andnot_pd(vSignBit, oldBlobZ);
                        __m256d bz = _mm256_mul_pd(minor, vGain);
                        __m256d blobUpd = _mm256_and_pd(active,
                            _mm256_and_pd(sameSign, _mm256_cmp_pd(bz, existingBlob, _CMP_GT_OQ)));
                        int blobBits = _mm256_movemask_pd(blobUpd);
                        if (blobBits != 0)
                        {
                            store4f_pd(blobZ + idx,
                                _mm256_blendv_pd(oldBlobZ, _mm256_mul_pd(polarity, bz), blobUpd));
                            __m256d resAbs = _mm256_andnot_pd(vSignBit, load4f_pd(residual + idx));
                            store4f_pd(blobContrast + idx,
                                _mm256_blendv_pd(load4f_pd(blobContrast + idx),
                                    _mm256_mul_pd(polarity, resAbs), blobUpd));
                            if (blobBits & 1) blobScale[idx] = (unsigned char)scaleIndex;
                            if (blobBits & 2) blobScale[idx + 1] = (unsigned char)scaleIndex;
                            if (blobBits & 4) blobScale[idx + 2] = (unsigned char)scaleIndex;
                            if (blobBits & 8) blobScale[idx + 3] = (unsigned char)scaleIndex;
                        }
                    }
                }
                for (; xx < w; ++xx)
                {
                    int idx = off + xx;
                    if (!allValid && !workValid[idx]) continue;
                    double nz = (double)noise[idx];
                    if (nz <= 1e-9) nz = 1e-9;
                    double norm = invGain / nz;
                    double hxx = sigma2 * (double)rowIxx[xx] * norm;
                    double hyy = sigma2 * (double)rowIyy[xx] * norm;
                    double hxy = sigma2 * (double)rowIxy[xx] * norm;
                    double trace = 0.5 * (hxx + hyy);
                    double diff = 0.5 * std::sqrt((hxx - hyy) * (hxx - hyy) + 4.0 * hxy * hxy);
                    double lamA = trace + diff;
                    double lamB = trace - diff;
                    double absA = std::fabs(lamA);
                    double absB = std::fabs(lamB);
                    double major, minor, majorAlg;
                    if (absA >= absB) { major = absA; minor = absB; majorAlg = lamA; }
                    else { major = absB; minor = absA; majorAlg = lamB; }
                    if (major < 1e-8) continue;
                    int polarity = majorAlg > 0.0 ? -1 : 1;
                    double existingLine = std::fabs((double)lineZ[idx]);
                    if (major * structureGain > existingLine)
                    {
                        double ratio = minor / (major + 1e-12);
                        double lineMag = major * fast_exp_neg_2r2(ratio);
                        if (lineMag > 0.0)
                        {
                            double lz = lineMag * structureGain;
                            if (lz > existingLine)
                            {
                                lineZ[idx] = (float)(polarity * lz);
                                lineContrast[idx] = (float)(polarity * std::fabs((double)residual[idx]));
                                lineScale[idx] = (unsigned char)scaleIndex;
                                double hd = hxx - hyy;
                                double r2 = hd * hd + 4.0 * hxy * hxy;
                                if (r2 > 0.0)
                                {
                                    double invR = 1.0 / (2.0 * diff);
                                    double sgn = (absA >= absB) ? -1.0 : 1.0;
                                    cos2[idx] = (float)(sgn * hd * invR);
                                    sin2[idx] = (float)(sgn * (2.0 * hxy) * invR);
                                }
                                else
                                {
                                    cos2[idx] = -1.0f;
                                    sin2[idx] = 0.0f;
                                }
                                coherence[idx] = (float)((major - minor) / (major + minor + 1e-12));
                            }
                        }
                    }
                    if (allowBlob && lamA * lamB > 0.0)
                    {
                        double existingBlob = std::fabs((double)blobZ[idx]);
                        if (minor * structureGain > existingBlob)
                        {
                            double bz = minor * structureGain;
                            if (bz > existingBlob)
                            {
                                blobZ[idx] = (float)(polarity * bz);
                                blobContrast[idx] = (float)(polarity * std::fabs((double)residual[idx]));
                                blobScale[idx] = (unsigned char)scaleIndex;
                            }
                        }
                    }
                }
            }
        });
    }

    struct V2Outputs
    {
        unsigned char* valid;
        unsigned char* enhanced;
        float* work;
        float* colProfile;
        float* lineZ;
        float* blobZ;
        float* combinedZ;
        float* lineHeight;
        float* blobHeight;
        float* combinedHeight;
        float* lineContrast;
        float* blobContrast;
        float* cos2;
        float* sin2;
        float* coherence;
        float* supportLength;
        float* supportRatio;
        unsigned char* lineScale;
        unsigned char* blobScale;
        unsigned char* dominantType;
        signed char* polarity;
        float* localNoise;
        // v3 统一尺度空间输出（可选；为空时行为与 v2 一致）
        float* coarseZ;
        float* unifiedZ;
        float* unifiedHeight;
        unsigned char* dogScale;
        bool computeUnified;
        double detectGain;
        double scoreGain;
        int marginLeft;
        int marginRight;
        int marginTop;
        int marginBottom;
    };

    static int RunAlgorithmV2(const void* gray, int isFloat, int srcW, int srcH, int srcStride,
        const int* masks, int maskCount, int workW, int workH,
        V2Outputs& out, double roiBrightnessGray)
    {
        std::lock_guard<std::mutex> callLock(g_callMutex);
        if (srcStride < srcW) srcStride = srcW;
        if (std::isnan(roiBrightnessGray) || std::isinf(roiBrightnessGray)) roiBrightnessGray = 73.0;
        if (roiBrightnessGray < 19.0) roiBrightnessGray = 19.0;
        if (roiBrightnessGray > 255.0) roiBrightnessGray = 255.0;
        const double brightnessFactor = roiBrightnessGray / 73.0;
        WorkPool& pool = WorkPool::Instance();
        const int workCount = workW * workH;
        // byte 无屏蔽输入在降采样阶段不会产生无效像素，后处理与等权盒式模糊可走全有效快路径
        const bool allValidWork = (maskCount == 0 && !isFloat);
        if (workCount <= 0 || workW <= 0 || workH <= 0) return 0;
        const int floatSlots = 11;
        size_t arenaNeed = (size_t)workCount * floatSlots;
        if (g_v2Arena.size() < arenaNeed) g_v2Arena.resize(arenaNeed);
        if (g_validArena.size() < (size_t)workCount) g_validArena.resize(workCount);
        float* ap = g_v2Arena.data();
        float* work = ap; ap += workCount;
        float* residual = ap; ap += workCount;
        float* baseline = ap; ap += workCount;
        float* hp = ap; ap += workCount;
        float* noise = ap; ap += workCount;
        float* tempA = ap; ap += workCount;
        float* tempB = ap; ap += workCount;
        float* tempC = ap; ap += workCount;
        float* tempD = ap; ap += workCount;
        float* weight = ap; ap += workCount;
        float* weight2 = ap; ap += workCount;
        unsigned char* workValid = g_validArena.data();
        int invalidFloatCount = 0;

        // 1) 工作尺度块均值降采样
        {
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
                static thread_local std::vector<unsigned long long> byteSumsBuf;
                if ((int)byteSumsBuf.size() < workW) byteSumsBuf.resize(workW);
                unsigned long long* byteSums = byteSumsBuf.data();
                for (int wy = wys; wy < wye; ++wy)
                {
                    int r0 = (int)((long long)wy * srcH / workH);
                    int r1 = (int)((long long)(wy + 1) * srcH / workH);
                    if (r1 <= r0) r1 = std::min(srcH, r0 + 1);
                    if (!isFloat)
                    {
                        std::fill(byteSums, byteSums + workW, 0ULL);
                        const unsigned char* bytes = static_cast<const unsigned char*>(gray);
                        for (int r = r0; r < r1; ++r)
                        {
                            const unsigned char* row = bytes + (size_t)r * srcStride;
                            for (int wx = 0; wx < workW; ++wx)
                                byteSums[wx] += SumBytesAvx2(row + colBegin[wx], colEndBound[wx] - colBegin[wx]);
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
                                    if (y1 <= rEnd && y2 >= r0 && x1 <= cEnd && x2 >= c0) { masked = true; break; }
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
                                    if (y1 <= rEnd && y2 >= r0 && x1 <= cEnd && x2 >= c0) { masked = true; break; }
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
                static thread_local std::vector<float> buf;
                buf.clear();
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
        int grainRows = std::max(1, workH / (pool.Threads() * 3));
        if (grainRows > 8) grainRows = 8;

        // 3) 照明/列剖面基线（逐像素独立，行并行保持原值）
        pool.ParallelFor(0, workH, grainRows, [&](int ys, int ye)
        {
            for (int y = ys; y < ye; ++y)
            {
                int off = y * workW;
                for (int x = 0; x < workW; ++x)
                {
                    int idx = off + x;
                    weight[idx] = workValid[idx] ? 1.0f : 0.0f;
                    residual[idx] = workValid[idx] ? work[idx] - colProfile[x] : 0.0f;
                }
            }
        });
        v2_box_blur_weighted(residual, weight, workW, workH, 32, baseline, tempA, tempB, pool, allValidWork);
        const double invOutScale = 1.0 / (2.0 * 2.0);
        pool.ParallelFor(0, workH, grainRows, [&](int ys, int ye)
        {
            for (int y = ys; y < ye; ++y)
            {
                int off = y * workW;
                for (int x = 0; x < workW; ++x)
                {
                    int i = off + x;
                    if (!workValid[i]) { weight2[i] = 0.0f; continue; }
                    double d = (double)residual[i] - (double)baseline[i];
                    weight2[i] = (float)(1.0 / (1.0 + d * d * invOutScale));
                }
            }
        });
        v2_box_blur_weighted(residual, weight2, workW, workH, 32, tempC, tempA, tempB, pool, false);
        pool.ParallelFor(0, workH, grainRows, [&](int ys, int ye)
        {
            for (int y = ys; y < ye; ++y)
            {
                int off = y * workW;
                for (int x = 0; x < workW; ++x)
                {
                    int i = off + x;
                    if (!workValid[i]) { baseline[i] = 0.0f; residual[i] = 0.0f; continue; }
                    baseline[i] = tempC[i];
                    residual[i] = residual[i] - baseline[i];
                }
            }
        });

        // 4) 局部噪声
        v2_box_blur_weighted(residual, weight, workW, workH, 1, tempC, tempA, tempB, pool, allValidWork);
        double sumAbs = 0.0;
        int validCount = 0;
        for (int i = 0; i < workCount; ++i)
        {
            if (!workValid[i]) { hp[i] = 0.0f; continue; }
            float d = std::fabs(residual[i] - tempC[i]);
            hp[i] = d;
            sumAbs += (double)d;
            validCount++;
        }
        double meanAbs = validCount > 0 ? sumAbs / validCount : 0.0;
        double clip = std::max(2.5 * meanAbs, 0.30);
        pool.ParallelFor(0, workH, grainRows, [&](int ys, int ye)
        {
            for (int y = ys; y < ye; ++y)
            {
                int off = y * workW;
                for (int x = 0; x < workW; ++x)
                {
                    int i = off + x;
                    tempD[i] = workValid[i] ? (float)std::min((double)hp[i], clip) : 0.0f;
                }
            }
        });
        v2_box_blur_weighted(tempD, weight, workW, workH, 7, noise, tempA, tempB, pool, allValidWork);
        double floorNoise = std::max(0.05, 0.45 * brightnessFactor);
        pool.ParallelFor(0, workH, grainRows, [&](int ys, int ye)
        {
            for (int y = ys; y < ye; ++y)
            {
                int off = y * workW;
                for (int x = 0; x < workW; ++x)
                {
                    int i = off + x;
                    if (!workValid[i]) { noise[i] = 0.0f; continue; }
                    double sigma = (double)noise[i] * 1.2533141373155;
                    if (sigma < floorNoise) sigma = floorNoise;
                    noise[i] = (float)sigma;
                }
            }
        });

        // 5) 清零输出结构数组（仅清零条件更新数组；其余在合并阶段全量覆盖）
        pool.ParallelFor(0, workH, grainRows, [&](int ys, int ye)
        {
            for (int y = ys; y < ye; ++y)
            {
                int off = y * workW;
                for (int x = 0; x < workW; ++x)
                {
                    int i = off + x;
                    out.lineZ[i] = 0.0f;
                    out.blobZ[i] = 0.0f;
                    out.lineContrast[i] = 0.0f;
                    out.blobContrast[i] = 0.0f;
                    out.cos2[i] = 0.0f;
                    out.sin2[i] = 0.0f;
                    out.coherence[i] = 0.0f;
                    out.lineScale[i] = 0;
                    out.blobScale[i] = 0;
                    out.localNoise[i] = workValid[i] ? noise[i] : 0.0f;
                }
            }
        });

        const double kScales[4] = { 1.0, 1.6, 2.6, 4.2 };
        const double kGain = 0.67;
        const double kBeta = 0.5;
        // 固定尺度核只构造一次；只读共享，数值与逐次构造完全一致
        static const V2Kernel kCachedKernels[4] = {
            v2_build_kernel(1.0), v2_build_kernel(1.6), v2_build_kernel(2.6), v2_build_kernel(4.2)
        };
        for (int si = 0; si < 4; ++si)
        {
            double sigma = kScales[si];
            const V2Kernel& k = kCachedKernels[si];
            double sigma2 = sigma * sigma;
            double invGain = 1.0 / k.gainD2;
            bool allowBlob = sigma >= 1.6 - 1e-9;
            v2_scale_filter(residual, tempA, tempB, tempC, workW, workH, k, pool,
                noise, residual, workValid, out.lineZ, out.blobZ, out.lineContrast, out.blobContrast,
                out.cos2, out.sin2, out.coherence, out.lineScale, out.blobScale,
                si, sigma, k.gainD2, allowBlob, kGain, allValidWork);
        }

        // 6) 沿线支持长度
        int grainSupport = std::max(1, workH / (pool.Threads() * 6));
        if (grainSupport > 4) grainSupport = 4;
        pool.ParallelFor(0, workH, grainSupport, [&](int ys, int ye)
        {
            for (int y = ys; y < ye; ++y)
            {
                int off = y * workW;
                for (int x = 0; x < workW; ++x)
                {
                    int idx = off + x;
                    if (!workValid[idx]) continue;
                    float center = out.lineZ[idx];
                    double absCenter = std::fabs((double)center);
                    if (absCenter <= 0.5) { out.supportLength[idx] = 0.0f; out.supportRatio[idx] = 0.0f; continue; }
                    double c2 = out.cos2[idx];
                    double s2 = out.sin2[idx];
                    if (std::isnan(c2) || std::isnan(s2)) { c2 = 1.0; s2 = 0.0; }
                    double cosHalf = 0.5 * (1.0 + c2);
                    double sinHalf = 0.5 * (1.0 - c2);
                    double tx = cosHalf > 0.0 ? std::sqrt(cosHalf) : 0.0;
                    double tyAbs = sinHalf > 0.0 ? std::sqrt(sinHalf) : 0.0;
                    bool sinNegative = s2 < 0.0 || (s2 == 0.0 && std::signbit(s2));
                    double ty = sinNegative ? -tyAbs : tyAbs;
                    double threshold = absCenter * 0.35;
                    int sign = center > 0.0f ? 1 : -1;
                    int scale = (int)out.lineScale[idx];
                    double sum = absCenter;
                    int count = 1;
                    for (int dir = -1; dir <= 1; dir += 2)
                    {
                        double stepX = dir * tx;
                        double stepY = dir * ty;
                        double px = x;
                        double py = y;
                        for (int step = 1; step <= 32; ++step)
                        {
                            px += stepX;
                            py += stepY;
                            int ix = _mm_cvtsd_si32(_mm_set_sd(px));
                            int iy = _mm_cvtsd_si32(_mm_set_sd(py));
                            if (ix < 0 || ix >= workW || iy < 0 || iy >= workH) break;
                            int ni = iy * workW + ix;
                            // lineZ 在清零阶段已全量置 0，无效像素永不写入，故 lineZ==0 同时覆盖 ni==idx 与无效像素
                            if (ni == idx) break;
                            float nzv = out.lineZ[ni];
                            if (nzv == 0.0f || (nzv > 0.0f ? 1 : -1) != sign) break;
                            double an = std::fabs((double)nzv);
                            if (an < threshold) break;
                            if (std::abs((int)out.lineScale[ni] - scale) > 1) break;
                            sum += an;
                            count++;
                        }
                    }
                    out.supportLength[idx] = (float)count;
                    out.supportRatio[idx] = (float)(sum / ((double)count * absCenter));
                }
            }
        });

        // 7) 左右边界长竖纹交给剖面通道
        for (int y = 0; y < workH; ++y)
        {
            int off = y * workW;
            for (int x = 0; x < workW; ++x)
            {
                if (x >= 12 && x < workW - 12) continue;
                int idx = off + x;
                if (!workValid[idx] || out.lineZ[idx] == 0.0f) continue;
                if (out.coherence[idx] < 0.35f || out.supportLength[idx] < 16.0f) continue;
                double theta = 0.5 * std::atan2((double)out.sin2[idx], (double)out.cos2[idx]);
                if (std::fabs(std::sin(theta)) < 0.7) continue;
                out.lineZ[idx] = 0.0f;
                out.lineContrast[idx] = 0.0f;
                out.cos2[idx] = 0.0f;
                out.sin2[idx] = 0.0f;
                out.coherence[idx] = 0.0f;
                out.supportLength[idx] = 0.0f;
                out.supportRatio[idx] = 0.0f;
                out.lineScale[idx] = 0;
            }
        }

        // 8) 合并线与斑为组合高度/原始 z（逐像素独立，行并行保持结果一致）
        pool.ParallelFor(0, workH, grainRows, [&](int ys, int ye)
        {
            for (int y = ys; y < ye; ++y)
            {
                int off = y * workW;
                for (int x = 0; x < workW; ++x)
                {
                    int i = off + x;
                    if (!workValid[i])
                    {
                        out.combinedZ[i] = 0.0f;
                        out.combinedHeight[i] = 0.0f;
                        out.lineHeight[i] = 0.0f;
                        out.blobHeight[i] = 0.0f;
                        out.lineContrast[i] = 0.0f;
                        out.blobContrast[i] = 0.0f;
                        out.dominantType[i] = 0;
                        out.polarity[i] = 0;
                        out.cos2[i] = 0.0f;
                        out.sin2[i] = 0.0f;
                        out.coherence[i] = 0.0f;
                        out.supportLength[i] = 0.0f;
                        out.supportRatio[i] = 0.0f;
                        continue;
                    }
                    double lz = out.lineZ[i];
                    double bz = out.blobZ[i];
                    double lh = std::fabs(lz) > 0.0 ? std::min(1.0, std::fabs(lz) / kZRef) : 0.0;
                    out.lineHeight[i] = (float)(lz < 0.0 ? -lh : lh);
                    double bh = std::fabs(bz) > 0.0 ? std::min(1.0, std::fabs(bz) / kZRef) : 0.0;
                    out.blobHeight[i] = (float)(bz < 0.0 ? -bh : bh);
                    double combined;
                    if (std::fabs(lz) >= std::fabs(bz))
                    {
                        combined = lz;
                        out.dominantType[i] = std::fabs(lz) > 1e-9 ? 1 : 0;
                        out.polarity[i] = (signed char)(lz > 0.0 ? 1 : (lz < 0.0 ? -1 : 0));
                    }
                    else
                    {
                        combined = bz;
                        out.dominantType[i] = std::fabs(bz) > 1e-9 ? 2 : 0;
                        out.polarity[i] = (signed char)(bz > 0.0 ? 1 : (bz < 0.0 ? -1 : 0));
                    }
                    out.combinedZ[i] = (float)combined;
                    double ch = std::fabs(combined) > 0.0 ? std::min(1.0, std::fabs(combined) / kZRef) : 0.0;
                    out.combinedHeight[i] = (float)(combined < 0.0 ? -ch : ch);
                }
            }
        });
        // 8.1) 统一尺度空间粗尺度 DoG + 统一响应场（与 v2 细尺度结果同帧一次产出）
        if (out.computeUnified && out.coarseZ != nullptr && out.unifiedZ != nullptr
            && out.unifiedHeight != nullptr && out.dogScale != nullptr && out.combinedZ != nullptr)
        {
            size_t nNeed = (size_t)workCount;
            if (g_dogRespArena.size() < nNeed) g_dogRespArena.resize(nNeed);
            if (g_dogSignArena.size() < nNeed) g_dogSignArena.resize(nNeed);
            if (g_dogScaleArena.size() < nNeed) g_dogScaleArena.resize(nNeed);
            float* dogResp = g_dogRespArena.data();
            signed char* dogSign = g_dogSignArena.data();
            unsigned char* dogScale = g_dogScaleArena.data();
            // 粗尺度 DoG 与旧托管口径一致：输入为 work - colProfile 原始列背景残差，而非细尺度照明基线残差
            float* blobResidual = tempA;
            for (int y = 0; y < workH; ++y)
            {
                int off = y * workW;
                for (int x = 0; x < workW; ++x)
                {
                    int idx = off + x;
                    blobResidual[idx] = workValid[idx] ? (work[idx] - colProfile[x]) : 0.0f;
                }
            }
            RunBlobResponseCore(blobResidual, workValid, workW, workH, dogResp, dogSign, dogScale);
            int interiorX0 = std::min(out.marginLeft, workW);
            int interiorX1 = std::max(interiorX0, workW - out.marginRight);
            int interiorY0 = std::min(out.marginTop, workH);
            int interiorY1 = std::max(interiorY0, workH - out.marginBottom);
            for (int y = 0; y < workH; ++y)
            {
                int off = y * workW;
                bool yInside = y >= interiorY0 && y < interiorY1;
                for (int x = 0; x < workW; ++x)
                {
                    int i = off + x;
                    if (!workValid[i])
                    {
                        out.coarseZ[i] = 0.0f;
                        out.unifiedZ[i] = 0.0f;
                        out.unifiedHeight[i] = 0.0f;
                        out.dogScale[i] = 0;
                        continue;
                    }
                    out.dogScale[i] = dogScale[i];
                    bool inside = yInside && x >= interiorX0 && x < interiorX1;
                    double sign = inside ? (double)dogSign[i] : 0.0;
                    double czDetect = sign * (double)dogResp[i] * out.detectGain;
                    out.coarseZ[i] = (float)czDetect;
                    double czScore = sign * (double)dogResp[i] * out.scoreGain;
                    float fineValue = out.combinedZ[i];
                    double fz = std::isfinite(fineValue) ? (double)fineValue : 0.0;
                    double uz = std::fabs(czScore) > std::fabs(fz) ? czScore : fz;
                    if (std::isnan(uz) || std::isinf(uz)) uz = 0.0;
                    out.unifiedZ[i] = (float)uz;
                    double absZ = std::fabs(uz);
                    double h = absZ > 0.0 ? std::min(1.0, absZ / kZRef) : 0.0;
                    out.unifiedHeight[i] = (float)(uz < 0.0 ? -h : h);
                }
            }
        }
        // 9) 有效掩膜/显示底图/工作灰度输出
        for (int i = 0; i < workCount; ++i) out.valid[i] = workValid[i] ? 1 : 0;
        if (out.enhanced != nullptr)
        {
            int hist[256] = { 0 };
            int vc = 0;
            for (int i = 0; i < workCount; ++i)
            {
                if (!workValid[i]) continue;
                double wv = (double)work[i]; int v = (int)(wv >= 0.0 ? wv + 0.5 : wv - 0.5);
                if (v < 0) v = 0; else if (v > 255) v = 255;
                hist[v]++; vc++;
            }
            int lo = 0, hi = 255;
            if (vc > 0)
            {
                int loTarget = vc * 2 / 100;
                int hiTarget = vc * 98 / 100;
                if (hiTarget > vc - 1) hiTarget = vc - 1;
                int acc = 0; bool loFound = false;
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
                    if (v < 0) v = 0; if (v > 255) v = 255;
                    double t = (v - lo) / span * 255.0;
                    if (t < 0) t = 0; else if (t > 255) t = 255;
                    out.enhanced[idx] = (unsigned char)(t + 0.5);
                }
            }
        }
        if (out.work != nullptr) std::memcpy(out.work, work, sizeof(float) * (size_t)workCount);
        if (out.colProfile != nullptr) std::memcpy(out.colProfile, colProfile.data(), sizeof(float) * (size_t)workW);
        return invalidFloatCount;
    }

extern "C" __declspec(dllexport) int __cdecl fd_blob_response(
    const float* residual, const unsigned char* valid, int w, int h,
    float* outResp, signed char* outSign, unsigned char* outScale)
{
    return RunBlobResponse(residual, valid, w, h, outResp, outSign, outScale);
}

extern "C" __declspec(dllexport) int __cdecl fd_box_blur3_exact(
    const float* src, float* dst, float* bufA, float* bufB, int w, int h, int size)
{
    return RunBoxBlur3Exact(src, dst, bufA, bufB, w, h, size);
}

extern "C" __declspec(dllexport) int __cdecl fd_box_blur3_exact_batch(
    const float* src, int taskCount, int w, int h,
    float** dsts, float** bufAs, float** bufBs, const int* sizes)
{
    return RunBoxBlur3ExactBatch(src, taskCount, w, h, dsts, bufAs, bufBs, sizes);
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


// ROI 字节灰度均值（AVX2）：供 ROI 前置通道快速判定使用，口径为 ROI 内全部像素算术平均
extern "C" __declspec(dllexport) double __cdecl fd_roi_mean_byte(const void* base, int width, int height, int stride)
{
    if (!base || width <= 0 || height <= 0 || stride < width) return -1.0;
    const unsigned char* p = static_cast<const unsigned char*>(base);
    unsigned long long total = 0;
    const __m256i zero = _mm256_setzero_si256();
    for (int y = 0; y < height; ++y)
    {
        const unsigned char* row = p + (size_t)y * (size_t)stride;
        int x = 0;
        __m256i acc = zero;
        for (; x + 32 <= width; x += 32)
        {
            __m256i v = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(row + x));
            acc = _mm256_add_epi64(acc, _mm256_sad_epu8(v, zero));
        }
        alignas(32) unsigned long long lanes[4];
        _mm256_store_si256(reinterpret_cast<__m256i*>(lanes), acc);
        total += lanes[0] + lanes[1] + lanes[2] + lanes[3];
        for (; x < width; ++x) total += row[x];
    }
    return (double)total / ((double)width * (double)height);
}

extern "C" __declspec(dllexport) int __cdecl fd_algo_abi_version()
{
    return 3;
}

extern "C" __declspec(dllexport) int __cdecl fd_gray_analyze_v2(
    const void* gray, int isFloat, int srcW, int srcH, int srcStride,
    const int* masks, int maskCount, int workW, int workH,
    unsigned char* outValid, unsigned char* outEnhanced, double roiBrightnessGray,
    float* outWork, float* outColProfile,
    float* outLineZ, float* outBlobZ, float* outCombinedZ,
    float* outLineHeight, float* outBlobHeight, float* outCombinedHeight,
    float* outLineContrast, float* outBlobContrast,
    float* outCos2, float* outSin2, float* outCoherence, float* outSupportLength, float* outSupportRatio,
    unsigned char* outLineScale, unsigned char* outBlobScale, unsigned char* outDominantType,
    signed char* outPolarity, float* outLocalNoise)
{
    V2Outputs out;
    out.valid = outValid;
    out.enhanced = outEnhanced;
    out.work = outWork;
    out.colProfile = outColProfile;
    out.lineZ = outLineZ;
    out.blobZ = outBlobZ;
    out.combinedZ = outCombinedZ;
    out.lineHeight = outLineHeight;
    out.blobHeight = outBlobHeight;
    out.combinedHeight = outCombinedHeight;
    out.lineContrast = outLineContrast;
    out.blobContrast = outBlobContrast;
    out.cos2 = outCos2;
    out.sin2 = outSin2;
    out.coherence = outCoherence;
    out.supportLength = outSupportLength;
    out.supportRatio = outSupportRatio;
    out.lineScale = outLineScale;
    out.blobScale = outBlobScale;
    out.dominantType = outDominantType;
    out.polarity = outPolarity;
    out.localNoise = outLocalNoise;
    out.coarseZ = nullptr;
    out.unifiedZ = nullptr;
    out.unifiedHeight = nullptr;
    out.dogScale = nullptr;
    out.computeUnified = false;
    out.detectGain = 0.0;
    out.scoreGain = 0.0;
    out.marginLeft = 0;
    out.marginRight = 0;
    out.marginTop = 0;
    out.marginBottom = 0;
    return RunAlgorithmV2(gray, isFloat, srcW, srcH, srcStride, masks, maskCount, workW, workH,
        out, roiBrightnessGray);
}

// v3：在 v2 细尺度结构输出基础上同帧计算粗尺度 DoG 与统一响应场，避免二次 P/Invoke 与整幅托管中间缓冲
extern "C" __declspec(dllexport) int __cdecl fd_gray_analyze_v3(
    const void* gray, int isFloat, int srcW, int srcH, int srcStride,
    const int* masks, int maskCount, int workW, int workH,
    unsigned char* outValid, unsigned char* outEnhanced, double roiBrightnessGray,
    float* outWork, float* outColProfile,
    float* outLineZ, float* outBlobZ, float* outCombinedZ,
    float* outLineHeight, float* outBlobHeight, float* outCombinedHeight,
    float* outLineContrast, float* outBlobContrast,
    float* outCos2, float* outSin2, float* outCoherence, float* outSupportLength, float* outSupportRatio,
    unsigned char* outLineScale, unsigned char* outBlobScale, unsigned char* outDominantType,
    signed char* outPolarity, float* outLocalNoise,
    float* outCoarseZ, float* outUnifiedZ, float* outUnifiedHeight, unsigned char* outDogScale,
    double detectGain, double scoreGain,
    int marginLeft, int marginRight, int marginTop, int marginBottom)
{
    V2Outputs out;
    out.valid = outValid;
    out.enhanced = outEnhanced;
    out.work = outWork;
    out.colProfile = outColProfile;
    out.lineZ = outLineZ;
    out.blobZ = outBlobZ;
    out.combinedZ = outCombinedZ;
    out.lineHeight = outLineHeight;
    out.blobHeight = outBlobHeight;
    out.combinedHeight = outCombinedHeight;
    out.lineContrast = outLineContrast;
    out.blobContrast = outBlobContrast;
    out.cos2 = outCos2;
    out.sin2 = outSin2;
    out.coherence = outCoherence;
    out.supportLength = outSupportLength;
    out.supportRatio = outSupportRatio;
    out.lineScale = outLineScale;
    out.blobScale = outBlobScale;
    out.dominantType = outDominantType;
    out.polarity = outPolarity;
    out.localNoise = outLocalNoise;
    out.coarseZ = outCoarseZ;
    out.unifiedZ = outUnifiedZ;
    out.unifiedHeight = outUnifiedHeight;
    out.dogScale = outDogScale;
    out.computeUnified = outCoarseZ != nullptr && outUnifiedZ != nullptr
        && outUnifiedHeight != nullptr && outDogScale != nullptr
        && std::isfinite(detectGain) && std::isfinite(scoreGain)
        && (detectGain > 0.0 || scoreGain > 0.0);
    out.detectGain = detectGain;
    out.scoreGain = scoreGain;
    out.marginLeft = marginLeft;
    out.marginRight = marginRight;
    out.marginTop = marginTop;
    out.marginBottom = marginBottom;
    return RunAlgorithmV2(gray, isFloat, srcW, srcH, srcStride, masks, maskCount, workW, workH,
        out, roiBrightnessGray);
}
