# DdsPacker 编码器 V6 内部热点剖面（2026-12-18）

> 目的：桌面基准机（2C4T） 端到端 profile 已显示编码器占 `pack` 页内合计 75.9%（1152×2048）/ 83.5%（4K），
> 本记录进一步测 **V6 内部**的时间去向，为下一步优化选点。只做测量，不改生产源码、不改算法/输出。
> 证据：`tools/DdsPacker/迭代日志存放点/v6_hotspot_2026-12-18/`（`hotspot_tables.md` 为完整表，
> `serial/`、`parallel/` 为逐轮原始日志，`harness/` 为插桩源码快照，`analysis/` 为汇总脚本，`bench_stats/` 为粗粒度旁证）。

## 1. 结论摘要

1. **时间基本都在模式 6 与模式 4 的“索引求解”里**，而不是 refit、双口径精确比较或参数选择：
   - 串行（单线程、排除线程争用）下，模式 6 构建占 **70.0%**（cutout）/ **91.3%**（opaque）/ **48.6%**（normal）/
     **56.2%**（ui）/ **49.9%**（noise）/ **80.9%**（big）/ **76.2%**（1152×2048）/ **64.7%**（4K）；
     模式 4 全部候选合计占 **24.9% / 7.0% / 42.8% / 34.9% / 41.6% / 16.0% / 19.7% / 29.4%**。
     → 纯不透明/透明边等简单图由模式 6 主导；**normal / noise 这类高熵纹理两者接近（约 50/42）**。
   - **模式 6 的索引求解**（bbox/axis 的 `Probe`、`FinalizeMode6` 的索引循环、最终两套 p-bit 奇偶索引）合计占
     **约 46%~69%**（opaque 68.7、big 58.8、1152 55.3、cutout 50.8、4K 46.0；normal/noise 约 34%）。
     其中单个最大的桶是 **最终奇偶量化 + 索引（`M6 fin parity quant+idx`）9.6%~22.3%**，
     其次是 `M6 fin idx6 loop`（5.4%~25.4%）和 `M6 bbox+probe`（10.0%~19.8%）。
   - **模式 4 的索引求解**（迭代中的 `ComputeColorIndices/AlphaIndices` + 量化后展开索引）合计占
     **10.1%~28.6%**：normal 28.6%、noise 27.0%、ui 21.5%、4K 18.9%、cutout 15.5%、1152 12.3%、big 10.1%、opaque 4.4%。
     其中 `M4 idx loop c+a` 单桶 2.8%~18.4%，`M4 quant+expanded idx` 1.6%~10.2%。
2. **一个意外的大头：位打包 `WriteBits`**。`M6 pack` + `M4 pack` 合计 **8.7%~12.6%**（多数约 11%），
   几乎与图片内容无关。当前 `WriteBits` 是**逐比特循环**（每个 bit 一次移位/分支，`|=` 写字节），
   单块模式 6 约 128 bit、模式 4 还要写两条索引流；这是一个语义上容易做成批量写、可能拿到确定收益的点。
3. **refit 不是大头**：模式 6 `Refit6` 0.2%~4.4%、模式 4 `RefitColor/RefitAlpha` 0.6%~4.6%，合计 2.7%~7.2%。
   `PickRotation/PickSelector` 仅 0.2%~3.4%（ui 因总时间只有约 11 ms、样本 873 块，占比不稳）。
4. **双口径精确比较不大**：`CMP exact6` 0.4%~2.6% + `CMP mode4 dual` 1.1%~4.9%，合计 1.4%~7.5%；
   在 normal/noise 这种大量门块上约 7%，其余图 1%~5%。K0 的合并解码已经把这里压得很低。
5. **工作项计数（`bench --stats` 旁证，仅未命中块）**：模式 6 索引求解调用数为未命中块的
   4.5~5.1 倍（cutout 40269/8471=4.75；opaque 79008/16317=4.84；normal 82638/16384=5.04；
   ui 3909/873=4.48；noise 82860/16384=5.06；big 76251/16284=4.68），模式 6 refit 为 2.0~2.4 次/块；
   说明索引求解的“调用次数×单次成本”就是模式 6 的主要成本结构。模式 4 侧 normal 配置尝试 16895（≈1.03 次/门块，
   K1d 已把多数重残差块降到 1 候选），noise 16384（1.00 次/块）；这两个图模式 4 refit 33790/32768 次，远多于其它图。

## 2. 方法

- **插桩副本，不改生产文件**：把 `Bc7V6Encoder.cs` 原样复制到临时 `V6Hotspot` harness，只加
  `ProfileOn` 开关的 `Stopwatch.GetTimestamp()` 计时桶（不记录每块直方图、不每块 `Interlocked`，
  每块行本地累加、行末合并；生产源码与 `Bench` 均未改）。harness 源码快照在 `harness/`
  （`Bc7V6Encoder.profiled.cs.txt` 为插桩后文件，`V6Hotspot.Program.cs.txt`、`V6Hotspot.csproj.txt`）。
- **两次 Encode 交替**：每轮清空块缓存后先做一次 `ProfileOn=off`、一次 `ProfileOn=on`（先后交替），
  两者输出逐字节比较；所有 16 份日志均为 `output_sha256 ... equal=True`，即插桩不改输出。
  每轮 `ProfileOn=on` 的插桩区间总时长（`measured_cpu_ms`，各线程 elapsed 之和，不是进程墙钟）作为该轮分母；
  每个桶取“该桶 ms ÷ 该轮分母”的逐轮占比，排除前 2 轮 JIT/升温后取中位数。百分比之和在每轮内约 100%。
- **串行与并行各测一遍**：
  - `serial`：设 `ForceSerial=true`（走 `Encode` 的 `for by` 分支，单线程）——消除并行调度/抢核污染，作为细分主口径。
  - `parallel`：默认 `ForceSerial=false`（≥256 块 `Parallel.For`）——实际 `pack` 口径；顶层占比与串行相互印证。
  - 512² 固定语料每图 10 轮（取第 3~10 轮，8 个稳态样本）；1152×2048 与 4K 每图 8 轮（取第 3~8 轮，6 个稳态样本）。
    运行后设置进程 `PriorityClass=High`（桌面机 是共享机，低优先级下 512 短任务各轮占比可差 ±15 个百分点，高优先级后稳定）。
- **素材**：`迭代日志存放点/v5_corpus/` 六张 512²（与 V5/V6 报告一致）；`v6_eval_2026-12-17/ref_full_1152x2048.png`；
  `AI绘图/参考图/Image_ref_05.png`（4K 2160×3840，RGBA SHA-256 `c0169540…`）。
- **覆盖限制**：每次 Encode 是**单层 512/整图**（`bench` 口径），块缓存每轮清空（只统计未命中块——命中块直接 `BlockCopy`，
  不进 `EncodeBlock`）；`pack` 实际按 12 级 mip 逐级调用，低 mip 占比会略改变各桶权重，但算法路径相同。
- **为什么不用 `bench --stats` 的毫秒做细分**：它只有模式 6/模式 4/比较三个桶，且每块 10 次 `Interlocked` 直方图让墙钟
  严重失真（cutout：`--stats` 263.7 ms vs 本 harness 并行 `off_min` 34.7 ms；`--stats` 的 3 桶比例仍有定性参考价值，
  日志在 `bench_stats/`，其确定性计数与本剖面一致）。

## 3. 结果

完整表见 `迭代日志存放点/v6_hotspot_2026-12-18/hotspot_tables.md`，以下摘录。

### 3.1 顶层（每轮占比中位数）

| 图 | 口径 | 模式 6 构建 | 模式 4 全部候选 | 双口径比较 | pick | 每轮插桩总时长中位 |
|---|---|---:|---:|---:|---:|---:|
| cutout 512² | 串行 | 70.0% | 24.9% | 4.5% | 0.6% | 69.2 ms |
| opaque 512² | 串行 | 91.3% | 7.0% | 1.4% | 0.2% | 81.3 ms |
| normal 512² | 串行 | 48.6% | 42.8% | 7.5% | 1.2% | 209.0 ms |
| ui 512² | 串行 | 56.2% | 34.9% | 5.5% | 3.4% | 10.9 ms |
| noise 512² | 串行 | 49.9% | 41.6% | 7.3% | 1.3% | 209.8 ms |
| big 512² | 串行 | 80.9% | 16.0% | 2.8% | 0.3% | 93.8 ms |
| 1152×2048 | 串行 | 76.2% | 19.7% | 3.6% | 0.5% | 475.7 ms |
| 4K 2160×3840 | 串行 | 64.7% | 29.4% | 5.2% | 0.6% | 1184.8 ms |
| cutout 512² | 并行 | 67.2% | 26.9% | 4.1% | 2.2% | 107.9 ms |
| opaque 512² | 并行 | 87.9% | 10.0% | 1.1% | 0.6% | 159.8 ms |
| normal 512² | 并行 | 44.2% | 44.4% | 7.2% | 1.1% | 295.2 ms |
| ui 512² | 并行 | 69.9% | 29.0% | 0.7% | 0.4% | 105.4 ms |
| noise 512² | 并行 | 51.1% | 40.7% | 6.5% | 1.1% | 313.5 ms |
| big 512² | 并行 | 82.1% | 14.8% | 2.4% | 0.3% | 156.9 ms |
| 1152×2048 | 并行 | 82.1% | 15.0% | 2.5% | 0.3% | 878.2 ms |
| 4K 2160×3840 | 并行 | 67.9% | 27.0% | 4.1% | 0.4% | 2250.6 ms |

注：表内 ms 是“各线程计时区间之和”的中位（并行下可大于墙钟），且机器共享、有其它进程占用；只用来看比例，
不要当作正式编码耗时（正式计时仍用 3 进程 `--repeat 7` 的 `bench` 口径）。

### 3.2 串行细分（每轮占该轮插桩总时长的 %，中位数）

| 图 | M6 bbox+probe | M6 axis init | M6 axis probe | M6 fin idx6 loop | M6 fin refit6 loop | M6 fin parity quant+idx | M6 pack | M6 other | M4 init/bbox | M4 idx loop c+a | M4 refit loop c+a | M4 quant+expanded idx | M4 pack | M4 other | CMP exact6 | CMP mode4 dual |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| cutout 512² | 15.0 | 2.6 | 4.0 | 13.8 | 2.8 | 18.0 | 6.8 | 6.9 | 1.9 | 9.9 | 1.9 | 5.6 | 4.3 | 1.2 | 1.1 | 3.4 |
| opaque 512² | 19.8 | 0.8 | 1.1 | 25.4 | 4.4 | 22.3 | 7.5 | 9.8 | 0.6 | 2.8 | 0.6 | 1.6 | 1.2 | 0.4 | 0.4 | 1.1 |
| normal 512² | 10.0 | 5.2 | 7.6 | 6.4 | 0.2 | 10.0 | 4.8 | 4.4 | 2.9 | 18.4 | 2.5 | 10.2 | 7.0 | 1.7 | 2.6 | 4.9 |
| ui 512² | 12.8 | 9.0 | 4.1 | 5.4 | 2.5 | 9.6 | 5.0 | 7.8 | 1.9 | 12.1 | 4.6 | 9.4 | 4.5 | 1.4 | 1.4 | 4.1 |
| noise 512² | 10.4 | 5.2 | 7.8 | 6.6 | 0.2 | 9.7 | 5.4 | 4.5 | 3.1 | 17.4 | 2.7 | 9.6 | 7.2 | 1.6 | 2.6 | 4.7 |
| big 512² | 17.5 | 1.7 | 2.5 | 17.9 | 3.7 | 21.1 | 8.4 | 8.3 | 1.2 | 6.5 | 1.1 | 3.7 | 2.7 | 0.8 | 0.6 | 2.1 |
| 1152×2048 | 16.5 | 2.3 | 3.3 | 15.6 | 3.1 | 19.9 | 7.6 | 7.9 | 1.5 | 7.8 | 1.5 | 4.5 | 3.6 | 0.9 | 0.9 | 2.7 |
| 4K 2160×3840 | 13.8 | 3.2 | 4.7 | 11.6 | 2.5 | 16.0 | 6.4 | 6.5 | 2.2 | 12.1 | 2.1 | 6.7 | 4.9 | 1.4 | 1.3 | 3.9 |

### 3.3 派生汇总（串行，对应桶之和）

| 图 | M6 索引相关* | M4 索引相关** | 位打包*** | refit 合计**** |
|---|---:|---:|---:|---:|
| cutout 512² | 50.8% | 15.5% | 11.1% | 4.6% |
| opaque 512² | 68.7% | 4.4% | 8.7% | 5.0% |
| normal 512² | 33.9% | 28.6% | 11.8% | 2.7% |
| ui 512² | 32.0% | 21.5% | 9.5% | 7.2% |
| noise 512² | 34.5% | 27.0% | 12.6% | 2.9% |
| big 512² | 58.8% | 10.1% | 11.1% | 4.8% |
| 1152×2048 | 55.3% | 12.3% | 11.1% | 4.6% |
| 4K 2160×3840 | 46.0% | 18.9% | 11.3% | 4.6% |

\* M6 索引相关 = bbox+probe + axis probe + fin idx6 loop + fin parity quant+idx（`Probe` 内还含少量 `Refit6`）。
\** M4 索引相关 = idx loop c+a + quant+expanded idx。 \*** 位打包 = M6 pack + M4 pack。 \**** refit = M6 fin refit6 loop + M4 refit loop c+a。

### 3.4 桶定义

- `M6 total (Build)` = `BuildMode6Block` 全程：`InitFromBoundingBox` + `Probe(bbox)` → 必要时 `InitFromAxis` + `Probe(axis)` → `FinalizeMode6` → `PackMode6Block`。
  - `M6 bbox+probe` = 包围盒初始化 + 第一轮 `Probe`（`Probe` 内是 `ComputeIndices6` + `Refit6`）。
  - `M6 axis init` = `InitFromAxis`（`ComputeAxis` 的协方差/幂迭代 + 投影），`M6 axis probe` = 轴端点上的 `Probe`。
  - `M6 fin idx6 loop` = `FinalizeMode6` 的迭代循环里的 `ComputeIndices6`（每块 1~2 次）；
    `M6 fin refit6 loop` = 循环里的 `Refit6`；`M6 fin parity quant+idx` = 最终两套 p-bit 奇偶量化后的 `ComputeIndices6`（固定 2 次）。
  - `M6 pack` = `PackMode6Block`（锚点交换 + `WriteBits` 写 16 字节）。`other` = 该层总时间减上述子桶（含循环/拷贝/分支/计时的残差）。
- `M4 total (EncodeMode4)` = 所有模式 4 候选的 `EncodeMode4` 调用之和；`pick` = 外层 `PickRotation`+`PickSelector`。
  - `M4 init/bbox` = 角色/权重选择 + 初始包围盒 + 最优初值；`M4 idx loop c+a` = 两轮迭代中的 `ComputeColorIndices`+`ComputeAlphaIndices`；
    `M4 refit loop c+a` = `RefitColor`+`RefitAlpha`；`M4 quant+expanded idx` = `QuantizeN/Expand` + `ComputeColorIndicesExpanded`+`ComputeAlphaIndicesExpanded`；
    `M4 pack` = 锚点修正 + `WriteBits`/`WriteIdxStream`；`other` 为残差。
- `CMP exact6` = 门块上的 `MeasureDecodedErrorSpec(Block6)`（一次/门块）；`CMP mode4 dual` = 每候选的 `MeasureDecodedErrorSpecAndLegacy`。

## 4. 对下一步优化的含义（仅为选点，不是已批准方案）

- 若只做一个点：**优先改 `PickWeightVec` / `PickWeightScalar` / `ComputeIndices6` 这一族索引求解**。
  它同时出现在 Probe、Finalize 循环和最终两趟奇偶索引里；在简单图占 50%~69%、大图约 46%~55%、高熵图约 32%~35%。
  可能的零语义变化方向（需要另行起草与门槛）：把 16 个 texel 的 16 次循环做批量/向量化、预先把像素载入
  `Vector4` 数组避免重复构造、把权重搜索展开/消除边界分支等。注意模式 6 索引每未命中块被算约 4.5~5.1 次，
  任何单次调用成本都会被放大。
- **第二优先（尤其在 normal/noise/4K）：模式 4 的 `ComputeColorIndices/AlphaIndices/Expanded`**。
  高熵图上模式 4 整体占 42%~43%（4K 29%），其中索引部分 27%~29%（4K 18.9%）；`K1a/K1d` 已经把候选数压过，
  进一步要么降单次索引成本，要么更聪明地减少候选/迭代，但后者需要守住现有质量硬门。
- **第三：`WriteBits` 的批量打包**。它占 9%~13%，且基本是纯写位循环，与素材无关；做成按 bit 偏移拼字
  （必要时处理跨字节）或每字节一次写入，应是低风险候选。`M4 pack` 另含锚点交换/索引流写入，也值得一起看。
- 暂时不优先：refit（合计 <7%）、双口径比较（1.4%~7.5%）与方差 pick（<3.5%）。`K3a` 类“砍实验”之前先算过：
  即使把整个模式 6 refit 删掉也只有 <5% 的全局收益，且 K3b/K3c 已被否决。

## 5. 局限与注意事项

- 桌面机 是共享机，测量期间系统负载约 57%（其它应用占用）。绝对毫秒不可与正式 `bench` 报告直接比较；本记录只用
  **同一进程/同一轮内各桶占比**的中位数，并在高优先级下取得。相对占比的串行/并行两套结果在顶层基本一致
  （如 4K：串行 64.7/29.4，并行 67.9/27.0；1152：76.2/19.7 vs 82.1/15.0；差异来自多线程的缓存/抢核与噪声）。
- 插桩只在副本里加时间戳（每块约十几到几十次 `Stopwatch.GetTimestamp()` 约 50 ns/次）；on/off 最短墙钟比在
  0.88~1.16 间（负载噪声大于插桩开销），不能从本记录估算精确的插桩开销。核心结论是占比而不是绝对 ms。
- `other` 是“总时间减已测子桶”的残差，包含循环/拷贝/分支、计时调用以及残余被抢占时间；不单独归因。
- 只测了单层整图口径（见 §2）；未测 `pack` 全 mip 的逐级权重、未测 512² 以外的多张换皮，也未测编码器以外。
  若要据此设计优化，应按迭代流程规范先起草计划并做独立审查、确定门槛与回退，再改生产源码。

## 6. 文件索引与复现

- 证据根：`tools/DdsPacker/迭代日志存放点/v6_hotspot_2026-12-18/`
  - `hotspot_tables.md`（全部表 + 桶定义）；`serial/<图>.txt`、`parallel/<图>.txt`（逐轮原始日志，每图含 8~10 轮 on/off 墙钟 + 每轮完整剖面）；
  - `bench_stats/<图>.txt`（6 张 512² 的 `bench --stats` 粗粒度日志，含 v6 工作项计数）；
  - `harness/Bc7V6Encoder.profiled.cs.txt`（插桩副本）、`V6Hotspot.Program.cs.txt`、`V6Hotspot.csproj.txt`；
  - `analysis/make_tables.py.txt`、`read_profiles.py.txt`（解析/汇总脚本）。
- 复现：把 harness 三个文件放到同一临时目录（csproj 里 `Png.cs/Image.cs/Crc32.cs` 用绝对路径链接生产文件；
  `Bc7V6Encoder.profiled.cs.txt` 改名 `Bc7V6Encoder.cs`），`dotnet build -c Release` 后：
  ```
  dotnet bin\Release\net10.0\V6Hotspot.dll <png> --repeats 10 --serial     # 串行细分
  dotnet bin\Release\net10.0\V6Hotspot.dll <png> --repeats 10             # 并行顶层对照
  ```
  （1152/4K 用 `--repeats 8`；每轮自动清空块缓存、on/off 交替并校验输出 SHA-256 相同。）
- 生产源码未改（`Bc7V6Encoder.cs`、`Bench.cs` 均未动）；插桩 harness 与生成文件在测量后清理；上述日志/快照留在证据目录。
