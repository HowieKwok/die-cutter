# DefectCoatEval（三维统计图特征算法离线评测）

从 `src/plugin/Plugin.DefectCoat/Core/Visualization/` 抽离三维统计图核心算法（`Algo/` 目录副本），插件代码保持零改动；用于对 `D:\项目\模切项目\茜恩\极片缺陷图片\测试` 做全量离线评测与算法优化验证。

## 构建与运行

```bash
# 编译（VS 2026 MSBuild；参数用短横线，避免 Git Bash 路径转换）
"/c/Program Files/Microsoft Visual Studio/18/Community/MSBuild/Current/Bin/MSBuild.exe" \
  "src/tests/DefectCoatEval/DefectCoatEval.csproj" -t:Build -p:Configuration=Release -v:m -nologo

# 全量评测（输出到测试项目 output/final）
src/tests/DefectCoatEval/bin/Release/DefectCoatEval.exe \
  --out "src/tests/DefectCoatEval/output/final"

# 常用可选参数
# --root <目录>          测试图片根目录（默认 极片缺陷图片/测试）
# --only <文件名片段>     只评测匹配的图片
# --dump-height         额外输出 DetectHeights 高度图 PNG 到 output/height
# --diag <文件名片段>     输出单图工作尺度诊断数据到 output/diag
# --tstd/--tmin/--r/--minarea  山丘判定参数（默认 0.5 / 0.25 / 10 / 0）
# --brightness <灰度>    灰度均值（默认 73=标定基准，范围 19~255），暗图调小、亮图调大
# --gain <倍率>          验证用：ROI 灰度围绕自身均值缩放对比度（默认 1.0）
# --offset <灰度>        验证用：ROI 灰度整体加减偏移（默认 0）
```

## 输出内容（`output/final/`）

- `OK/`、`NG/`、`待检/`：结果图（最大宽 2048 JPEG）。所有结果图用绿色框绘制自动识别的 ROI；NG/待检图用红色框标亮缺陷、青色框标暗缺陷，框上方显示极性与峰值高度，峰值处画圆点。
- `results.csv`：每张图的真实分组、结果分类、ROI 列范围、区域数、GT 标注框命中数、最大高度、耗时。
- `regions.csv`：每个检出区域的源图坐标框、峰值坐标/高度、面积、是否命中 GT。
- `summary.md`：总体指标、分组统计、漏判/待检清单、标签冲突提示。
- 评测口径：OK 图检出候选→待检；缺陷图检出→NG；无检出→OK（缺陷图即漏判）；良率 = OK / (OK + NG)，待检不纳入；GT 命中为预测区域框与标注框外扩 8 像素相交。

## 算法调整点（仅测试项目 Algo/ 副本）

1. 新增 `GrayAnomalyEnhancer.cs` 替换原特征计算入口（原 `GrayFeatureEnhancer.cs` 保留提供数据类型）：
   - 工作尺度 384 最长边块均值图，列中值背景去除（消除照明梯度与左右边缘自然滚降）；
   - 水平带匹配通道：大水平尺度各向异性 DoG（sigmaX=96、sigmaY=3.5/8.75，工作像素），检测弱暗痕/亮带；
   - 通用多尺度 DoG 通道：6 个各向同性 + 6 个各向异性尺度，局部裁剪 MAD（cap 1.5σ，窗 31/61）归一化，左右各屏蔽 12 工作像素防止边缘污染；
   - 垂直列剖面通道：左右边缘列死区 10 灰度、1 灰度/z；内部列死区 2.5 灰度、0.25 灰度/z，覆盖贴边竖向漏箔与全高亮线；
   - 三通道取最大 |z|，按 zRef=17.1 线性映射为 [-1,1] 判定高度（0.5 种子门限约对应 z=8.55）。
2. `GraySurfaceNormalizer.cs`：网格块高度聚合由块内幅值前 25% 均值改为前 10% 均值（保留小缺陷峰值，OK 平滑带基本不变）。
3. 评测程序 ROI 自动识别：右边界取列灰度占比（[30,145] 行占比≥0.85 平滑后最长连续段）末端，左边界取列中位灰度首次≥35，图像整高。

## 最终结果（2026-12-17，output/final）

- 结果分类：OK 46 / NG 70 / 待检 1。
- 缺陷图正判 70/70（100%），漏判 0；GT 标注框命中 110/130（84.6%），每张缺陷图至少命中一个标注 70/70。
- OK 图误检为待检 1/47：`No Defect-01-38-38-428.jpg`。该文件与 `其他缺陷/原图/No Defect-01-38-38-428.jpg` MD5 完全相同，且缺陷集标注框 `(1534,504)-(1572,552)` 处有明显黑斑，属于标签冲突；剔除该图后 OK 误检 0/46（0.00%）。
- 判定高度余量：OK 图最高 0.4448（剔除冲突图），缺陷图最低 0.5563，均相对 0.5 种子门限留有余量。
- 耗时：平均约 233 ms/图；后续移植回插件前需优化（Gaussian 卷积/中值排序），且需补齐屏蔽 ROI（localMasks）语义与显示底图逻辑。


## 性能优化（2026-12-17，纯算法 <10ms）

- 核心特征计算已替换为 C++ Release 原生实现：`src/plugin/Plugin.FastDefectCoat/Native/GrayAnomalyCore.cpp`（x64 / AVX2 / 多线程），编译产物 `Native/bin/x64/FastDefectCoatAlgo.dll`；FastDefectCoat 插件与测试项目输出均自动复制该 DLL，C# 侧 `GrayAnomalyEnhancer` 通过 P/Invoke 调用，缺失时回退 C# 实现。
- 主要优化：持久缓冲 arena 复用（消除每帧大数组分配/缺页）、FMA 8 累加器隐藏延迟、卷积按行分块并行、各向同性 7 尺连续高斯链、各向异性共享水平高斯、线程局部归一化工作区、中值/尺度 8 倍抽稀估计、通用通道合并直接写入 zGen。
- 实测（`DefectCoatEval --bench 50`，稳态暖启动）：Build 平均 5.2~5.7 ms，HillDetect 约 0.04 ms，纯算法合计约 5.2~5.7 ms；全量 117 图评测单图平均约 7.9 ms（含帧间闲置后的线程唤醒/调度波动）。首次冷启动包含线程池创建与 JIT，约 50~70 ms。
- 精度指标与优化前完全一致：缺陷 70/70 检出、OK 46/47（唯一待检仍为重复冲突图）、标注框命中 110/130、OK 最高 0.4531 / 缺陷最低 0.5539。


## 数据集目录兼容（2026-12-18）

- 支持 `OK/` 或 `正常图/` 作为正常图目录；缺陷目录支持旧版 `原图/人为` 子目录（带红色标注框）与新版 `其他缺陷`、`弱暗斑或弱亮斑缺陷`、`边缘缺陷` 直接存放图片两种结构。
- `--gain`/`--offset` 在按原图确定 ROI 后对 ROI 灰度做逐像素变换，保持 ROI 与标注坐标系完全对齐；`--brightness` 为灰度均值（19~255，默认 73），按 `灰度/73` 比例缩放垂直通道固定灰度阈值。
