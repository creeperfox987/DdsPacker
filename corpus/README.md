# 固定评测语料

六张 512×512 RGBA PNG，用于 `bench` 与编码器回归对比：

| 文件 | 内容 |
|---|---|
| cutout_alpha_512.png | 带透明通道的角色立绘裁切 |
| opaque_texture_512.png | 不透明纹理 |
| normal_512.png | 法线贴图 |
| ui_512.png | UI 元素 |
| noise_512.png | 高频噪点 |
| big_alpha_512.png | 大块 alpha 渐变 |

`manifest.json` 记录每张图的内容与 SHA-256。`generate_corpus.py` 是生成脚本：
真实图裁切来自仓库之外的原图素材，未随仓库分发；仅复核哈希或直接使用 PNG 时不需要运行它。
`tools/make_png_golden.py` 用于重新生成 `PngGoldenFixtures.cs`（需要 Pillow）。
