# DdsPacker — PNG → BC7/DXT5 DDS → zstd 离线纹理打包器

把 `.atlas` + `.png` 打包成 BC7 或 DXT5 的 DDS（含完整 mip 链），再压缩为 `.dds.zstd`，
供游戏运行时按页替换纹理使用。纯 .NET 控制台工具，无平台依赖（Windows / Linux / macOS 均可运行）。

## 特性

- **八代 BC7 编码器**（`--encoder v1..v8`，默认 **v7**）：
  - v1 基线包围盒，v2 主方向+双候选，v3 模式 6+4 + 双口径严格裁决（逐块不劣于 v2）
  - v4 平衡档（投影索引 + `Vector4` SIMD），v5 官方权重表校准档
  - v6 性价比档（v5 校准核心 + K0/K1a/K1d 旋钮；固定语料整图 PSNR ≥ 同图 v2）
  - v7 等价加速档（V6 的零输出变化加速版，同机同 JIT 与 v6 逐字节一致）
  - v8 分段预算 MoE 稀疏专家档（R3：中残差段复刻 v7 直通，重残差段用协方差能量集中度 frob 判别噪声并稀疏补模式 4 专家；可选档，默认不启用）
- **正确的 mip 链**：按 `.atlas` 尺寸生成完整 mip，输出 DDS 宽高严格等于 atlas 里的 size
- **块缓存 + 块级并行**：v3 起的块缓存复用，受控并行（结果确定）
- **完整性工具链**：`pack` / `verify --deep`（按清单校验）/ `bench`（多编码器对比、`--stats`、`--compare`、`--with-best`、`--crop-alpha`、`--pair` 配对计时）
- **强回归护栏**：`selftest` 共 253 条 PASS（另含 1 条预期负例 FAIL，含 PNG 黄金样本 105 条、V8 场景 N 12 条等）
- **输出稳定**：默认 v7 + zstd 3；同机同 JIT 下输出确定

## 快速开始

依赖：.NET 6 SDK（或更高版本运行时，项目设了 `RollForward=LatestMajor`）。

```bash
# 构建
dotnet build -c Release

# 自检（期望 253 PASS + 1 条预期负例 FAIL，退出码 0）
dotnet bin/Release/net6.0/DdsPacker.dll selftest

# 打包（默认 v7 + zstd 3，全 mip）
dotnet bin/Release/net6.0/DdsPacker.dll pack <目录或png> --format bc7 --out-dir out --overwrite

# 校验
dotnet bin/Release/net6.0/DdsPacker.dll verify out --deep

# 编码器对比（bench 默认矩阵为 v1..v6，v7/v8 需显式指定）
dotnet bin/Release/net6.0/DdsPacker.dll bench corpus/cutout_alpha_512.png --ours v7 --compare --spec --stats
dotnet bin/Release/net6.0/DdsPacker.dll bench corpus/cutout_alpha_512.png --ours v8 --compare-to v4 --repeat 5

# 配对计时（v6 vs v7，或通用组合 v4,v8 / v7,v8）
dotnet bin/Release/net6.0/DdsPacker.dll bench corpus/normal_512.png --pair v6,v7 --repeat 20
dotnet bin/Release/net6.0/DdsPacker.dll bench corpus/cutout_alpha_512.png --pair v7,v8 --repeat 20

# 显式使用 v8 打包（默认编码器仍为 v7）
dotnet bin/Release/net6.0/DdsPacker.dll pack <目录或png> --format bc7 --encoder v8 --out-dir out_v8 --overwrite
```

Windows 下也可用 `DdsPacker.cmd`。完整命令行说明见 `DdsPacker --help`（各子命令也支持 `--help`）。

## 目录

```
*.cs                   源码（编码器/PNG/DDS/打包/校验/bench/selftest）
DdsPacker.csproj       项目文件（NuGet 依赖）
corpus/                固定评测语料（6 张 512² PNG + manifest + 生成脚本）
tools/make_png_golden.py   重新生成 PngGoldenFixtures.cs 的脚本（需 Pillow）
docs/                  迭代报告（V1→V8）、流程规范（v2）、已核验事实清单（v1.1）
```

## 文档

- `docs/` 收录了各代编码器的迭代报告与独立审查记录（原始数据、门槛、回退原因均有记载），
  对理解设计取舍最有价值的入口是 `docs/DdsPacker-编码器迭代报告-整合版-V1到V6.md`。
- PNG 解码优化：`docs/DdsPacker-PNG解码优化-2026-12-18.md`。
- zstd 档位选择：`docs/DdsPacker-zstd档位测试-2026-12-18.md`。
- V8（分段预算 MoE 稀疏专家档）：`docs/DdsPacker-编码器V8迭代报告.md`。
- 迭代流程规范 v2（L0/L1/L2 分级、独立审查与门槛纪律）：`docs/迭代流程规范.md`。
- 已核验事实清单 v1.1（稳定事实、适用范围与已否决方向）：`docs/已核验事实清单.md`。

## 已知限制

- 默认 zstd 档位为 3（在体积与耗时之间折中）；要更小体积用 `--zstd-level 9`。
- v4~v8 为 float 路径，跨 JIT/硬件输出可能不逐字节一致；需要确定性请用 `--encoder v3`。
- v8 采用竞争式专家裁决，仅保证采纳的模式 4 块在官方表与旧表两口径下严格优于本块模式 6，不保证任意图或逐块 PSNR 不劣于 v7/v4。
- `--quality best` 与 oracle 类 bench 很慢（分钟级）。
- PNG 解码为自行实现（非交织），仅覆盖打包所需格式；不支持的 PNG 请先用 Pillow 等工具转换。

## 许可证

[MIT + NO CLAUDE License (MITNC-1.0)](LICENSE)（SPDX：`LicenseRef-MITNC-1.0`）。
对除 **Excluded Party**（Anthropic PBC 及其关联公司、代表其行事的员工/代理，及其爬虫、训练管道、
评测工具、模型与产品，含 Claude、Claude Code、ClaudeBot 等）之外的所有人授予 MIT 式权利
（使用、复制、修改、合并、发布、分发、再许可、销售均可）；对 Excluded Party 保留一切权利，
并含文本数据挖掘 opt-out。再分发/衍生作品须保留第 2 条（NO CLAUDE EXCLUSION）。
本许可不属于 OSI 定义的开源许可。

第三方组件（NuGet 依赖）仍为各自 MIT 许可，见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

Copyright (C) 2026 creeperfox987
