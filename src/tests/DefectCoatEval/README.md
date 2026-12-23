# DefectCoatEval（三维统计图特征算法离线评测）

> Phase 1 后生产检测已统一为“统一尺度空间检测器”：`GraySurfaceNormalizer.Build` 通过 `UnifiedScaleSpaceEvidence` 合并细尺度 Hessian 与粗尺度 DoG 斑证据，`GrayDefectRefiner` 不再走独立弱斑路线；二维候选统一按统一响应 z 峰值经单曲线 `MapUnifiedZToScore` 评分，`region_source/weak_spot` 仅作主导证据诊断。以下部分旧模式（弱斑滞回/独立弱斑对比等）保留为历史诊断，默认验收使用全量评测及 `--score-check/--adaptive-check/--phase0-probe/--hill-score-check/--weak-extremum-check/--structure-check/--edge-check`。

通过 `DefectCoatEval.csproj` 的 `Link` 直接编译 `src/plugin/Plugin.FastDefectCoat/Core/Visualization/` 下插件源文件，不改插件源码；`Algo/` 下的旧副本不参与编译（仅历史参考，修改不会生效）。测试项目根目录的 `AdaptiveHillAnalyzer.cs` 为离线判定原型补充。默认测试集为 `D:\Code\项目代码\模切\极片缺陷图片\测试`。

## 构建与运行

```bash
# 原生核心 DLL（改动 Native/GrayAnomalyCore.cpp 后先执行；输出 Native/bin/x64/FastDefectCoatAlgo.dll）
(cd src/plugin/Plugin.FastDefectCoat/Native && cmd.exe //c "call .\\build_native.bat")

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
# --tstd/--minarea      山丘判定参数（默认 0.5 / 0；低阈值与合并由算法自动推导）
# --brightness <灰度|auto|noise> 灰度基准（auto=ROI有效像素中位数自动估计；noise=生产噪声σ阈值缩放路径，σ_ref=0.26；手动值默认73，范围19~255）
# --noise-ref <σ>        noise 模式噪声基准 σ_ref（scale=σ/σ_ref，默认 0.26，标定测试集 OK 图噪声σ中位数）
# --noise-band <比例>    noise 模式标定回差半宽（|scale-1|≤band 时保持 73，默认 0.10；0=关闭）
# --gain <倍率>          验证用：ROI 灰度围绕自身均值缩放对比度（默认 1.0）
# --offset <灰度>        验证用：ROI 灰度整体加减偏移（默认 0）
# --compare             离线三组判定算法对比（baseline / auto_hyst / max_tree）
# --compare-images      对比模式下额外输出三组算法的标注结果图到 compare_images/
# --adaptive-check      自适应原型边界自检（空图/平场/单峰/屏蔽阻断/NaN/平顶/负极性）
# --merge-check         候选拼接/合并统计（分块合并否决、候选来源、GT 命中与逐图明细）
# --weak-hysteresis-check 迁移后弱斑滞回/山丘紧挨暗亮合并自检与全量回归（--weak-low 低阈值倍率上限，--weak-sweep 多档扫描，--weak-images 导出标注图）
# --hill-score-check     山丘评分离线对比（baseline/fixed05/rel50/rel60/rel70/max/rawTerrain/fixed05_rel60/fixed05_rel70/fixed05_rel80/fixed05_max × 多档检测分数，含自检与基线一致性门禁）
# --overlap-check       候选重复/重叠离线诊断（默认 s=0.15 来源分布、bbox 重叠对、极性组合与验收指标）
# --weak-extremum-check 弱斑独立同极性原始极值自检（旁瓣抑制、相邻独立亮暗弱斑保留、证据保护合并）
# --weak-extremum <0|1> 默认评测开关弱斑独立极值校验（默认 1；0=旧异极性邻接合并路径 A/B）
# --weak-extremum-diag <文件> 输出被拒弱斑的原始极值 prominence/noise/threshold 诊断行
# --sorting-check       人工分拣归档服务自检（误判/漏判目录、文件名保留、覆盖、同路径与错误提示）
# --structure-check     方向无关结构层自检（多角度亮/暗弱线、弱斑、整行漂移抑制、极性隔离、剖面所有权、双后端一致性）
# --roi col0,row0,col1,row1 评测时覆盖自动 ROI 列范围（当前仅支持全高，用于目标图 ROI 复现验证）
```

## 核心剖面异常通道（`--adaptive-check` 自检）

- `GrayProfileChannelAnalyzer` 在核心特征层统一计算 ROI 贴边黑带（边缘暗带/溢出黑区）与列剖面竖向条带：一次统计 ROI P5/P75/P95，输出工作尺度剖面区段记录与强度；剖面区段不注入山丘高度场，经 `GrayDefectRefiner` 映射为统一候选并受 ROI 可用性/绝对幅值保护后由 `DefectInstanceConsolidator` 合并。原 `EdgeEvidenceExtractor` 独立扫描已删除。
- 自检用例：`core-profile-dark-band-proposal-score`（右侧贴边黑带输出 `EdgeDarkBand` 暗缺陷且分数不显示 1.000）、`core-profile-edge-sliver-proposal`（左右贴边弱暗条带输出 `VerticalSliver`）、`core-profile-adjacent-bands-separate`（相邻双边暗带分别输出不合并为整 ROI 框）、`core-profile-narrow-edge-not-dark-band`（极窄纯黑暗边按竖向条带输出）、`core-profile-masked-band-excluded`（屏蔽 ROI 覆盖暗带时不输出边缘暗带）。
- 全量回归（`--root D:/Code/项目代码/模切/测试`）：136 图指标保持 OK 误检 0/48、缺陷检出 88/88、GT 命中 220/232；候选集合与 `regions.csv`（含顺序）在剖面通道统一重构阶段与基线一致。

## 方向无关结构层重构（`--structure-check`）

- 核心特征层改为方向无关多尺度 Hessian 结构分析：`GrayIlluminationBaseline`（列中值剖面 + 两遍带权盒式基线）、`GrayLocalNoiseField`（局部稳健噪声与绝对下限）、`HessianStructureAnalyzer`（脊线/斑分层、显式亮暗极性、尺度噪声增益校正、沿线支持、左右边界长竖纹让位剖面通道）；原生 `fd_gray_analyze_v2` 与托管回退同公式，ABI 版本查询失败/旧 DLL 时回退托管。
- 判定层 `GrayStructureRegionAnalyzer` 按极性、结构类型、切线连续（最大转角 45°）、真实残差灰度落差、支持长度与相对种子峰值下限生长，弱延伸段不能仅凭连通并入强种子；`GrayProfileOwnershipArbiter` 让二维提案在剖面认领区段让位，`GrayHillDefectAnalyzer` 对结构路径禁止异极性合并，混合实例交由统一合并器处理。
- 新增自检：`structure-orientation-sweep`（0~165° 每 15° 亮/暗弱线）、`structure-weak-spot-both-polarity`、`structure-global-row-band-rejected`、`structure-weak-row-band-not-annexed`、`structure-polarity-isolation`、`structure-profile-ownership`、`structure-backend-parity`。
- 全量回归（`--root D:/Code/项目代码/模切/测试`）：OK 误检 0/48、缺陷检出 88/88、GT 命中 220/232；目标图 `暗痕,边缘漏箔-13-14-58-133.jpg` 在 ROI `(727,0)-(2812,1109)` 下不再出现水平凸出分支（仅保留右缘竖向结构/剖面候选）。候选总数因任意角度结构检测较基线增加（保留但需逐图复核）。
- 性能：`--bench 50` Build 平均约 9.5 ms/图，全量平均约 17~20 ms/图；较旧基线有约 2 倍回退，后续可在不削弱局部噪声/极性约束前提下继续优化网格聚合与多余尺度/缓冲。

## 弱斑独立同极性极值校验（`--weak-extremum-check`）

- 判据：缺陷存在性与极性由原始列背景残差 `work - colProfile` 上的同极性独立极值决定；DoG 响应仅提供候选掩码、匹配尺度、峰值定位与分数。
- 弱斑形状门限通过后按 `peakScale` 做有效像素归一化平滑，检查双向 prominence（长条沿 PCA 短轴、紧凑斑点检查 x/y），`prominence >= max(WeakExtremumMinProminence, WeakExtremumNoiseSigmaMultiple * noiseSigma)` 才保留；默认 1.0 灰度级与 2.0σ，兼顾 961 亮旁瓣抑制与弱斑 GT 保留。
- 验证开启时不再执行弱斑阶段“异极性直接 8 邻接成对合并”；统一合并器对均带独立极值证据的 WeakBlob 仅合并同极性同原始极值坐标的重复提案，相邻独立亮/暗弱斑保持 2 个候选；Hill/边缘证据旧合并规则不变。
- 回归口径（方向无关结构层重构前）：`暗痕-03-14-24-961.jpg` 由 3 候选收敛为 2 候选；带标注测试集 GT 命中保持 220/232，OK 误检不变。方向无关结构层重构后 GT 仍为 220/232、OK 误检 0/48、缺陷 88/88。
- 被拒候选诊断：`--weak-extremum-diag <文件>` 输出 `REJECT context=... mask=... doGPeak=... sign=... scale=... prominence=... noiseSigma=... threshold=... rawPeak=...`。

## 山丘评分离线对比（`--hill-score-check`）

只改测试工程、不改插件：`Prototype/HillScorePrototype.cs` 复刻插件 `ComputeHillScore` 并支持变体开关，`Prototype/HillScoreCheck.cs` 提供合成自检与全量对比（`--adaptive-check` 也会执行新增的 `hillscore-*` 自检）。

- 变体：`baseline`（当前插件口径：主丘按阈值过滤后取最强主丘原始响应，平方指数 scale=30/power=2）、`oldTop3`（历史 Top-3 均值口径）、`fixed05`（历史解耦对照，固定主丘门槛 0.5 + Top-3）、`fixed05_max`、`rel50/rel60/rel70`（Top-3 前过滤低于最高主丘对应比例的弱峰）、`rawTerrain`（分峰地形改用未饱和原始响应 z）。
- 口径：只替换 `Source=Hill` 的候选分数，其他来源保持 `Refine` 原分；按 `MapObviousnessToDetectionScoreThreshold(s)` 过滤；检测与 `Refine` 使用 `MapObviousnessToHillThreshold(s)` 与 `MapObviousnessToWeakThreshold(s)`；s 列表为 `0.15 / 0.30 / 0.50 / 0.60 / 0.70 / 0.80 / 0.90 / 1.00`，本模式不使用 `--tstd`。
- 门禁：`baseline` 变体与插件 `Refine` 返回的 `Score` 必须一致（误差 ≤1e-9），不一致时命令返回非零并在报告列出差异。
- 输出：`hill_score_summary.md`、`hill_score_variants.csv`（逐图 × s × 变体）、`hill_score_regions.csv`（逐山丘候选明细，含主丘数、maxRaw、相对过滤数、饱和格数、混合极性）、`hill_polarity_regions.csv`（混合极性候选主极性单侧评分 vs 对侧独立评分诊断）。

## 候选重复/重叠诊断（`--overlap-check`）

按插件默认检测分数（s=0.15：山丘阈值 0.5、弱斑阈值 0.15）跑完整 `Refine`（统一实例合并管线），统计来源分布、bbox 重叠对（交集/较小框面积 ≥0.2），输出 `overlap_summary.md`、`overlap_pairs.csv`、`overlap_regions.csv`、`overlap_images.csv`、`overlap_details.txt`。`overlapGeHalfWeak` 保留历史诊断字段，`samePolarity` 表示极性是否相同。

## 输出内容（`output/final/`）

- `OK/`、`NG/`、`待检/`：结果图（最大宽 2048 JPEG）。所有结果图用绿色框绘制自动识别的 ROI；NG/待检图用红色框标亮缺陷、青色框标暗缺陷，框上方显示极性与峰值高度，峰值处画圆点。
- `results.csv`：每张图的真实分组、结果分类、ROI 列范围、区域数、GT 标注框命中数、最大高度、耗时。
- `regions.csv`：每个检出区域的源图坐标框、峰值坐标/高度、面积、是否命中 GT。
- `summary.md`：总体指标、分组统计、漏判/待检清单、标签冲突提示。
- 评测口径：OK 图检出候选→待检；缺陷图检出→NG；无检出→OK（缺陷图即漏判）；良率 = OK / (OK + NG)，待检不纳入；GT 命中为预测区域框与标注框外扩 8 像素相交。

## 算法调整点（历史记录）

> 注：当前 csproj 直接链接插件源文件，以下调整均已移植回插件；离线实验请新增独立文件并在 csproj 显式 `Compile Include`（如 `AdaptiveHillAnalyzer.cs`），不要再修改不生效的 `Algo/` 旧副本。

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
- `--gain`/`--offset` 在按原图确定 ROI 后对 ROI 灰度做逐像素变换，保持 ROI 与标注坐标系完全对齐；`--brightness` 为灰度/阈值基准（`auto`=按 ROI 有效像素稳健中位数自动估计；`noise`=走生产插件的 ROI 噪声σ阈值缩放基准，Immerkaer 3×3 拉普拉斯采样，σ_ref=0.26，|σ/σ_ref-1|≤0.10 保持 73；手动值默认 73，范围 19~255）。生产插件固定走 `noise`（`UseNoiseThresholdScale=true`），`auto` 仅保留作亮度基准对照。

## 判定参数自适应离线原型对比（2026-12-18）

`--compare` 对同一批图像仅构建一次高度场，同时评估三组判定算法并输出 `compare_images.csv`、`compare_regions.csv`、`compare_summary.md`；`--compare-images` 额外输出三组算法标注图到 `compare_images/<算法>/<结果>/<分组>/`。`AdaptiveHillAnalyzer.cs` 为离线原型参考；插件已移植 `auto_hyst`，`GrayHillDefectAnalyzer` 改用自适应低阈值（无 Tmin/R）。

- `baseline`：插件当前实现 `GrayHillDefectAnalyzer`（自适应背景噪声底滞回）。
- `auto_hyst`：离线原型自动背景噪声底滞回参考，用于核对插件移植一致性。
- `max_tree`：按 `|h|` 降序并查集构建 merge tree（0D 持续性），峰-鞍持续量小于背景噪声底时归并多个种子峰；标准阈值以上已连通的峰强制归并；再以背景噪声底为区域下界做记号分水岭划分区域。

插件移植后 152 图（62 正常图 + 90 缺陷图；该目录暂无标注矩形）结果（`output/compare_plugin/`）：

| 算法 | OK 误检待检 | 缺陷检出 | 漏判 | 总候选数 | 平均 mask IoU(对基线) | 平均检测耗时 |
|---|---|---|---|---|---|---|
| baseline(插件自适应) | 8 / 62 | 87 / 90 | 3 | 235 | 1.000 | 0.86 ms |
| auto_hyst(原型参考) | 8 / 62 | 87 / 90 | 3 | 235 | 1.000 | 0.88 ms |
| max_tree | 8 / 62 | 87 / 90 | 3 | 291 | 1.000 | 0.97 ms |

注：耗时为单次采集批次示例，随机器负载/预热会有波动；以实际 `compare_summary.md` 为准。历史固定参数基线（Tmin=0.25、R=10px）结果：235 候选，mask IoU 0.922（对自适应实现）。

三组算法逐图 OK/NG/待检 分类结果完全一致；背景噪声底范围 0.2088~0.2903（中位 0.2307）。插件 `baseline` 与原型 `auto_hyst` 逐图候选数差异 0、mask 完全一致；`max_tree` 在 27 张图上候选数更多（合计 +56），存在把同一连通弱迹线拆成多个峰组的倾向，需要结合标注框或人工复核确认拆分是否合理。

高度余量（三算法共用同一高度场）：OK 未检出图最高 maxH=0.4957，缺陷检出图最低 maxH=0.5077，缺陷漏判图最高 maxH=0.4740；OK 检出图含 maxH=1.0000 的边缘伪影，需靠标准阈值以外的分割/分类约束控制。当前测试集无标注矩形，GT 命中对比在汇总中标记为 N/A；`compare_images.csv` 逐图记录 `clipRate` 与备注（无标注时备注为“无标注矩形”）。
