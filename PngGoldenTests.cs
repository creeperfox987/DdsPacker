using System;
using System.IO;
using System.Security.Cryptography;

namespace DdsPacker;

/// <summary>
/// PNG 解码黄金样本回归（场景 L）。样本与期望值由
/// tools/make_png_golden.py 独立生成并经 Pillow 交叉校验；
/// 期望 RGBA 以 SHA-256 固化，防止解码器内部自洽假象。
/// </summary>
internal static class PngGoldenTests
{
    internal static void Run(Action<string, bool, string> check)
    {
        foreach (var c in PngGoldenFixtures.Cases)
        {
            byte[] png = Convert.FromBase64String(c.PngBase64);

            if (c.ExpectedError != null)
            {
                try
                {
                    PngCodec.Decode(png);
                    check("PNG neg " + c.Name, false, "预期抛 InvalidDataException 但解码成功");
                }
                catch (InvalidDataException ex)
                {
                    bool ok = ex.Message.Contains(c.ExpectedError, StringComparison.Ordinal);
                    check("PNG neg " + c.Name, ok, ok ? ex.Message : $"消息不符（期望含 {c.ExpectedError}）: {ex.Message}");
                }
                catch (Exception ex)
                {
                    check("PNG neg " + c.Name, false, $"异常类型不符: {ex.GetType().Name}: {ex.Message}");
                }
                continue;
            }

            try
            {
                var img = PngCodec.Decode(png);
                string hash = Convert.ToHexString(SHA256.HashData(img.Pixels)).ToLowerInvariant();
                bool sizeOk = img.Width == c.Width && img.Height == c.Height;
                bool hashOk = hash == c.ExpectedRgbaSha256;
                bool ok = sizeOk && hashOk;
                check("PNG gold " + c.Name, ok,
                    ok ? $"{img.Width}x{img.Height}"
                       : !sizeOk ? $"尺寸 {img.Width}x{img.Height} 期望 {c.Width}x{c.Height}; RGBA sha256={hash} 期望={c.ExpectedRgbaSha256}"
                                 : $"RGBA sha256={hash} 期望={c.ExpectedRgbaSha256}");
            }
            catch (Exception ex)
            {
                check("PNG gold " + c.Name, false, $"异常: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
