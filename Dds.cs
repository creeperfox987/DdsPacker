using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DdsPacker;

internal sealed class DdsInfo
{
    public int Width;
    public int Height;
    public int MipCount;
    public int DataOffset;
    public int BlockSize;
    public bool IsBc7;
    public string FormatName = "?";
    public int DxgiFormat = -1;
    public long PayloadLength;
    public long ExpectedPayloadLength;
    public string HeaderProblem;

    public bool DimensionsValid => Width > 0 && Height > 0;
    public bool PayloadMatches => HeaderProblem == null && PayloadLength == ExpectedPayloadLength;
}

/// <summary>
/// DDS 头写入 + 解析。
/// 偏移量与游戏侧 Patch_Spine 完全一致：magic 0，"DDS "；height 12；width 16；
/// mipMapCount 28；pixelFormat.fourCC 84；DX10 扩展头从 128 开始（dxgiFormat 128）。
/// </summary>
internal static class DdsFile
{
    public const int HeaderSize = 128;
    public const int Dx10HeaderSize = 20;

    private const uint DdsdCaps = 0x1;
    private const uint DdsdHeight = 0x2;
    private const uint DdsdWidth = 0x4;
    private const uint DdsdPixelFormat = 0x1000;
    private const uint DdsdMipMapCount = 0x20000;
    private const uint DdsdLinearSize = 0x80000;

    private const uint DdpfFourCc = 0x4;

    private const uint DdscapsComplex = 0x8;
    private const uint DdscapsTexture = 0x1000;
    private const uint DdscapsMipMap = 0x400000;

    public static int MipCountFor(int width, int height)
    {
        int count = 1;
        int w = width, h = height;
        while (w > 1 || h > 1)
        {
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
            count++;
        }
        return count;
    }

    /// <summary>单个 mip 层级的字节数（块压缩：每 4x4 一 block）。</summary>
    public static int LevelBytes(int width, int height, int blockSize)
    {
        int bx = Math.Max(1, (width + 3) / 4);
        int by = Math.Max(1, (height + 3) / 4);
        return bx * by * blockSize;
    }

    public static long PayloadBytes(int width, int height, int mipCount, int blockSize)
    {
        long total = 0;
        for (int i = 0; i < mipCount; i++)
            total += LevelBytes(Math.Max(1, width >> i), Math.Max(1, height >> i), blockSize);
        return total;
    }

    /// <summary>
    /// 组装完整 DDS：128 字节头（BC7 再加 20 字节 DX10 头）+ 各级 mip 的块数据。
    /// 尺寸严格使用调用方传入的 width/height（= .atlas 里的 size），绝不从图片再猜。
    /// </summary>
    public static byte[] Build(bool bc7, int width, int height, IReadOnlyList<byte[]> levels, bool premultiplied)
    {
        if (levels == null || levels.Count == 0) throw new ArgumentException("至少需要 1 级 mip");
        int blockSize = 16;
        int mipCount = levels.Count;

        long expected = PayloadBytes(width, height, mipCount, blockSize);
        long actual = 0;
        foreach (var l in levels) actual += l.Length;
        if (actual != expected)
            throw new InvalidOperationException($"mip 数据总长 {actual} 与头部推导值 {expected} 不一致（编码器输出异常）");

        int headerSize = HeaderSize + (bc7 ? Dx10HeaderSize : 0);
        var output = new byte[headerSize + actual];
        var span = output.AsSpan();

        Encoding.ASCII.GetBytes("DDS ", span);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], 124);
        uint flags = DdsdCaps | DdsdHeight | DdsdWidth | DdsdPixelFormat | DdsdLinearSize;
        if (mipCount > 1) flags |= DdsdMipMapCount;
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], flags);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..], height);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], width);
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..], (uint)LevelBytes(width, height, blockSize));
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..], 0); // depth
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..], (uint)mipCount);

        // pixelformat: size 32 @76, flags @80, fourCC @84
        BinaryPrimitives.WriteUInt32LittleEndian(span[76..], 32);
        BinaryPrimitives.WriteUInt32LittleEndian(span[80..], DdpfFourCc);

        if (bc7)
        {
            Encoding.ASCII.GetBytes("DX10", span[84..]);
            BinaryPrimitives.WriteUInt32LittleEndian(span[128..], 98); // DXGI_FORMAT_BC7_UNORM
            BinaryPrimitives.WriteUInt32LittleEndian(span[132..], 3);  // D3D11_RESOURCE_DIMENSION_TEXTURE2D
            BinaryPrimitives.WriteUInt32LittleEndian(span[136..], 0);  // miscFlag
            BinaryPrimitives.WriteUInt32LittleEndian(span[140..], 1);  // arraySize
            BinaryPrimitives.WriteUInt32LittleEndian(span[144..], premultiplied ? 2u : 1u); // alpha mode
        }
        else
        {
            Encoding.ASCII.GetBytes("DXT5", span[84..]);
        }

        uint caps = DdscapsTexture;
        if (mipCount > 1) caps |= DdscapsComplex | DdscapsMipMap;
        BinaryPrimitives.WriteUInt32LittleEndian(span[108..], caps);

        int offset = headerSize;
        foreach (var level in levels)
        {
            level.CopyTo(span[offset..]);
            offset += level.Length;
        }

        return output;
    }

    public static DdsInfo Parse(byte[] data)
    {
        var info = new DdsInfo();
        if (data == null || data.Length < HeaderSize)
        {
            info.HeaderProblem = "文件小于 128 字节，连 DDS 头都不完整";
            return info;
        }
        if (data[0] != 'D' || data[1] != 'D' || data[2] != 'S' || data[3] != ' ')
        {
            info.HeaderProblem = "缺少 'DDS ' magic";
            return info;
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) != 124)
        {
            info.HeaderProblem = "DDS_HEADER.dwSize != 124";
            return info;
        }

        info.Height = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12));
        info.Width = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(16));
        info.MipCount = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(28));
        if (info.MipCount <= 0) info.MipCount = 1;

        string fourCc = Encoding.ASCII.GetString(data, 84, 4);
        info.DataOffset = HeaderSize;
        info.BlockSize = 16;

        switch (fourCc)
        {
            case "DXT1":
                info.FormatName = "BC1/DXT1";
                info.BlockSize = 8;
                break;
            case "DXT3":
                info.FormatName = "BC2/DXT3";
                break;
            case "DXT5":
                info.FormatName = "BC3/DXT5";
                break;
            case "ATI2":
            case "BC5U":
                info.FormatName = "BC5";
                break;
            case "DX10":
            {
                if (data.Length < HeaderSize + Dx10HeaderSize)
                {
                    info.HeaderProblem = "声明了 DX10 头但文件长度不足";
                    return info;
                }
                info.DxgiFormat = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(128));
                info.DataOffset = HeaderSize + Dx10HeaderSize;
                if (info.DxgiFormat == 98 || info.DxgiFormat == 99)
                {
                    info.FormatName = "BC7";
                    info.IsBc7 = true;
                }
                else if (info.DxgiFormat == 71 || info.DxgiFormat == 72)
                {
                    info.FormatName = "BC1";
                    info.BlockSize = 8;
                }
                else if (info.DxgiFormat == 77 || info.DxgiFormat == 78)
                {
                    info.FormatName = "BC3";
                }
                else
                {
                    info.FormatName = $"DXGI {info.DxgiFormat}（游戏侧未支持）";
                }
                break;
            }
            default:
                info.HeaderProblem = $"未知 fourCC '{fourCc}'";
                return info;
        }

        if (!info.DimensionsValid)
        {
            info.HeaderProblem = $"尺寸非法: {info.Width}x{info.Height}";
            return info;
        }

        info.PayloadLength = data.Length - info.DataOffset;
        info.ExpectedPayloadLength = PayloadBytes(info.Width, info.Height, info.MipCount, info.BlockSize);
        return info;
    }
}
