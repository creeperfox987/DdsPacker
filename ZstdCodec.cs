using System;
using System.IO;
using ZstdSharp;

namespace DdsPacker;

internal static class ZstdCodec
{
    public static byte[] Compress(byte[] data, int level)
    {
        using var compressor = new Compressor(level);
        // Wrap 返回的是内部缓冲区视图，必须立刻复制
        return compressor.Wrap(data).ToArray();
    }

    /// <summary>
    /// 解压。maxDecompressedSize 给一个足够的缓冲区上限（zstd 帧头没写内容大小时必需）。
    /// </summary>
    public static byte[] Decompress(byte[] data, int maxDecompressedSize)
    {
        using var decompressor = new Decompressor();
        ulong declared = Decompressor.GetDecompressedSize(data);
        if (declared > int.MaxValue) throw new InvalidDataException("解压后数据过大");

        int cap = declared > 0 ? (int)declared : maxDecompressedSize;
        if (cap <= 0) throw new InvalidDataException("无法确定解压后大小");

        return decompressor.Unwrap(data, cap).ToArray();
    }
}
