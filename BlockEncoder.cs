using System;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;

namespace DdsPacker;

/// <summary>
/// 把 RGBA8 像素编码成 BC7 / BC3(DXT5) 的块数据。
/// 每一级 mip 单独编码，mip 链由我们自己生成（预乘 alpha 感知），
/// 所以 DDS 头里的尺寸与 .atlas 的 size 必然一致。
///
/// BC7 默认走自带的 v7 等价加速档编码器（与 v6 同机同 JIT 输出逐字节一致；v6 仍可显式 --encoder v6 调用）；
/// --encoder v3 切到模式 6+4 混合编码器（残差门槛触发模式 4，误差不劣于 v2）；
/// --encoder v4 切到平衡档编码器（v3 + 精确投影索引 + 模式 4 选择器双试，更快且画质更好）；
/// --encoder v5 切到第五代编码器（官方权重表拟合 + 候选质量档，默认不启用任何游戏侧变化）；
/// --encoder v6 切到第六代性价比档编码器（基于 v5 校准核心，模式 4 候选裁剪；固定语料实测整图 PSNR ≥ v2，不保证任意输入/逐块）；
/// --encoder v7 第七代等价加速档（当前默认；与 v6 同机同 JIT 输出逐字节一致）；
/// --encoder v8 第八代分段预算 MoE 稀疏专家路由档（重残差 frob 判别 + 模式 4 专家池，默认不启用）；
/// 只有 --quality best 才用 BCnEncoder 的高质量 BC7（很慢，几分钟一张图）。
/// </summary>
internal sealed class BlockEncoder
{
    private readonly bool _useFastBc7;
    private readonly bool _useMultiMode;
    private readonly bool _useV4;
    private readonly bool _useV5;
    private readonly bool _useV6;
    private readonly bool _useV7;
    private readonly bool _useV8;
    private readonly BcEncoder _encoder;
    public bool IsBc7 { get; }

    public BlockEncoder(bool bc7, CompressionQuality quality, string encoder = "v7")
    {
        IsBc7 = bc7;
        _useFastBc7 = bc7 && quality != CompressionQuality.BestQuality;
        _useMultiMode = _useFastBc7 && encoder is "v3" or "multi";
        _useV4 = _useFastBc7 && encoder is "v4";
        _useV5 = _useFastBc7 && encoder is "v5";
        _useV6 = _useFastBc7 && encoder is "v6";
        _useV7 = _useFastBc7 && encoder is "v7";
        _useV8 = _useFastBc7 && encoder is "v8";
        if (_useFastBc7) return;

        _encoder = new BcEncoder();
        _encoder.OutputOptions.Format = bc7 ? CompressionFormat.Bc7 : CompressionFormat.Bc3;
        _encoder.OutputOptions.Quality = quality;
        _encoder.OutputOptions.GenerateMipMaps = false;
    }

    public byte[] EncodeLevel(byte[] rgba, int width, int height)
    {
        int expected = width * height * 4;
        if (rgba.Length != expected)
            throw new ArgumentException($"像素数据长度 {rgba.Length} != {width}x{height}x4={expected}");

        if (_useV8)
            return Bc7V8Encoder.Encode(rgba, width, height);
        if (_useV7)
            return Bc7V7Encoder.Encode(rgba, width, height);
        if (_useV6)
            return Bc7V6Encoder.Encode(rgba, width, height);
        if (_useV5)
            return Bc7V5Encoder.Encode(rgba, width, height);
        if (_useV4)
            return Bc7V4Encoder.Encode(rgba, width, height);
        if (_useMultiMode)
            return Bc7MultiModeEncoder.Encode(rgba, width, height);
        if (_useFastBc7)
            return Bc7FastEncoder.Encode(rgba, width, height);

        var blocks = _encoder.EncodeToRawBytes(rgba, width, height, PixelFormat.Rgba32, 0, out _, out _);
        int expectedBlocks = DdsFile.LevelBytes(width, height, 16);
        if (blocks.Length != expectedBlocks)
            throw new InvalidOperationException($"编码器输出 {blocks.Length} 字节，期望 {expectedBlocks} 字节（{width}x{height}）");
        return blocks;
    }
}
