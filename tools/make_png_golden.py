#!/usr/bin/env python3
"""生成 PNG 解码黄金样本（独立于 PngCodec 实现）。

- 正例：覆盖 color type 0/2/3/4/6 × 合法位深 × filter 0-4，另含窄图/单行/单像素/tRNS 样本。
- 反例：未知 filter、调色板越界、截断、CRC 错误、非法 ct/位深、Adam7、坏文件头、缺 IDAT、非法位深。
- 期望 RGBA 由本脚本按 PNG 规范独立计算，并用 Pillow 交叉校验（少数 Pillow 不支持/有差异的
  16bit 透明色语义按规范手工计算并在报告中注明）。
- 输出：`PngGoldenFixtures.cs`（嵌入 tools/DdsPacker 供 selftest 使用）与 `golden/manifest.csv`。
"""
import base64
import csv
import hashlib
import io
import pathlib
import struct
import zlib

from PIL import Image

HERE = pathlib.Path(__file__).resolve().parent
GOLDEN = HERE / "golden"
GOLDEN.mkdir(exist_ok=True)
OUT_CS = HERE.parents[1] / "PngGoldenFixtures.cs"

CHANNELS = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}


def chunk(tag: bytes, data: bytes) -> bytes:
    return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)


def paeth(a: int, b: int, c: int) -> int:
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    if pa <= pb and pa <= pc:
        return a
    return b if pb <= pc else c


def pack_samples(samples, bd):
    """把一行样本值打包成 PNG 行字节（MSB-first）。"""
    if bd == 8:
        return bytes(samples)
    if bd == 16:
        out = bytearray()
        for v in samples:
            out += struct.pack(">H", v)
        return bytes(out)
    out = bytearray()
    bit = 0
    cur = 0
    for v in samples:
        cur = (cur << bd) | v
        bit += bd
        while bit >= 8:
            bit -= 8
            out.append((cur >> bit) & 0xFF)
            cur &= (1 << bit) - 1
    if bit:
        out.append((cur << (8 - bit)) & 0xFF)
    return bytes(out)


def filter_row(raw, prev, bpp, ft):
    assert ft in (0, 1, 2, 3, 4)
    out = bytearray(len(raw))
    for i, v in enumerate(raw):
        a = raw[i - bpp] if i >= bpp else 0
        b = prev[i] if prev is not None else 0
        c = prev[i - bpp] if prev is not None and i >= bpp else 0
        if ft == 0:
            pred = 0
        elif ft == 1:
            pred = a
        elif ft == 2:
            pred = b
        elif ft == 3:
            pred = (a + b) >> 1
        else:
            pred = paeth(a, b, c)
        out[i] = (v - pred) & 0xFF
    return bytes(out)


def scale_to_8(v, bd):
    if bd == 8:
        return v
    if bd == 16:
        return v >> 8
    mx = (1 << bd) - 1
    return (v * 255 + mx // 2) // mx


def make_rows(width, height, bd, ct, seed=0, trns=False):
    """返回每行样本值的二维列表（按通道展开）与调色板/tRNS 元数据。"""
    ch = CHANNELS[ct]
    mx = (1 << bd) - 1
    palette = None
    palette_entries = 0
    if ct == 3:
        palette_entries = min(1 << bd, 8)
        palette = bytearray()
        for i in range(palette_entries):
            palette += bytes(((i * 53 + 11) & 0xFF, (i * 97 + 23) & 0xFF, (i * 29 + 37) & 0xFF))
        palette = bytes(palette)

    rows = []
    for y in range(height):
        vals = []
        for x in range(width):
            for c in range(ch):
                if ct == 3:
                    # 调色板索引取模，保证落在 PLTE 范围内
                    v = (x * 3 + y * 5 + seed + c * 7) % palette_entries
                elif bd == 16:
                    v8 = (x * 37 + y * 53 + c * 71 + seed) & 0xFF
                    v = (v8 << 8) | ((v8 * 13 + 7 + x + y) & 0xFF)
                else:
                    v = (x * 3 + y * 5 + c * 7 + seed) % (mx + 1)
                vals.append(v)
        rows.append(vals)

    trns_data = None
    trns_values = None
    if trns:
        first = rows[0]
        if ct == 0:
            trns_values = (first[0],)
            trns_data = struct.pack(">H", trns_values[0])
        elif ct == 2:
            trns_values = (first[0], first[1], first[2])
            trns_data = struct.pack(">HHH", *trns_values)
        elif ct == 3:
            trns_values = bytes([0, 64, 128, 200, 255][:palette_entries])
            trns_data = trns_values
    return rows, palette, trns_data, trns_values


def expected_rgba(width, height, bd, ct, rows, palette, trns_values):
    out = bytearray()
    for y in range(height):
        row = rows[y]
        for x in range(width):
            if ct == 0:
                g = row[x]
                g8 = scale_to_8(g, bd)
                a = 0 if trns_values is not None and g == trns_values[0] else 255
                out += bytes((g8, g8, g8, a))
            elif ct == 2:
                r, g, b = row[x * 3:x * 3 + 3]
                match = trns_values is not None and (r, g, b) == trns_values
                out += bytes((scale_to_8(r, bd), scale_to_8(g, bd), scale_to_8(b, bd), 0 if match else 255))
            elif ct == 3:
                idx = row[x]
                if idx * 3 + 2 >= len(palette):
                    raise ValueError("palette index out of range in fixture")
                a = trns_values[idx] if trns_values is not None and idx < len(trns_values) else 255
                out += bytes((palette[idx * 3], palette[idx * 3 + 1], palette[idx * 3 + 2], a))
            elif ct == 4:
                g, a = row[x * 2:x * 2 + 2]
                g8 = scale_to_8(g, bd)
                out += bytes((g8, g8, g8, scale_to_8(a, bd)))
            else:
                r, g, b, a = row[x * 4:x * 4 + 4]
                out += bytes((scale_to_8(r, bd), scale_to_8(g, bd), scale_to_8(b, bd), scale_to_8(a, bd)))
    return bytes(out)


def build_png(width, height, bd, ct, rows, palette=None, trns_data=None, filters=None,
              interlace=0, filter_override=None, with_idat=True, bad_bit_depth=None):
    if filters is None:
        filters = [0] * height
    row_bytes_list = []
    for y in range(height):
        rb = pack_samples(rows[y], bd)
        row_bytes_list.append(rb)
    bpp = max(1, (CHANNELS[ct] * bd) // 8)
    raw = bytearray()
    prev = None
    for y in range(height):
        ft = filter_override if filter_override is not None else filters[y]
        if filter_override is not None:
            # 反例：filter 字节写成非法值，后续数据无需有意义
            raw.append(filter_override)
            raw += row_bytes_list[y]
            prev = row_bytes_list[y]
        else:
            raw.append(ft)
            raw += filter_row(row_bytes_list[y], prev, bpp, ft)
            prev = row_bytes_list[y]

    out = bytearray(b"\x89PNG\r\n\x1a\n")
    ihdr = struct.pack(">IIBBBBB", width, height, bad_bit_depth if bad_bit_depth is not None else bd,
                       ct, 0, 0, interlace)
    out += chunk(b"IHDR", ihdr)
    if palette is not None:
        out += chunk(b"PLTE", palette)
    if trns_data is not None:
        out += chunk(b"tRNS", trns_data)
    if with_idat:
        out += chunk(b"IDAT", zlib.compress(bytes(raw)))
    out += chunk(b"IEND", b"")
    return bytes(out)


def pillow_check(png_bytes, width, height, bd, ct, rows, expected, trns_values):
    """返回 None 表示 Pillow 校验一致，否则返回差异说明（用于报告；不改变期望值）。"""
    try:
        im = Image.open(io.BytesIO(png_bytes))
        im.load()
    except Exception as e:  # noqa: BLE001
        return f"pillow open failed: {e}"
    if ct == 0 and bd == 16:
        vals = []
        for y in range(height):
            for x in range(width):
                vals.append(rows[y][x])
        pil = list(im.getdata())
        if pil != vals:
            return "pillow gray16 samples mismatch"
        # Pillow 原始 16bit 值已核对；再用 Pillow 读到的 tRNS 值重建 RGBA，核对完整输出
        t = im.info.get("transparency")
        if trns_values is not None and t != trns_values[0]:
            return "pillow gray16 trns mismatch"
        built = bytearray()
        for v in pil:
            g8 = v >> 8
            a = 0 if t is not None and v == t else 255
            built += bytes((g8, g8, g8, a))
        if bytes(built) != expected:
            return "pillow gray16 rgba mismatch"
        return None
    if ct == 2 and bd == 16 and trns_values is not None:
        # Pillow 的 RGB 模式会丢弃 16bit 低字节，且不按 tRNS 生成 alpha：
        # 这里核对 RGB 高字节与读到的 tRNS 值；alpha 的完整校验由脚本按规范独立计算。
        got = bytes(im.convert("RGBA").tobytes())
        for i in range(0, len(got), 4):
            if got[i:i + 3] != expected[i:i + 3]:
                return "pillow rgb16 rgb mismatch"
        t = im.info.get("transparency")
        if t is not None and tuple(t) != tuple(trns_values):
            return "pillow rgb16 trns mismatch"
        return None
    got = im.convert("RGBA").tobytes()
    if got != expected:
        # 找第一个差异
        for i, (a, b) in enumerate(zip(got, expected)):
            if a != b:
                return f"pillow mismatch at byte {i}: got {a} expected {b}"
        return "pillow length mismatch"
    return None


def main():
    positive = []  # (name, png, expected_hash, desc, width, height)
    cases_desc = []
    combos = [
        (0, 1), (0, 2), (0, 4), (0, 8), (0, 16),
        (2, 8), (2, 16),
        (3, 1), (3, 2), (3, 4), (3, 8),
        (4, 8), (4, 16),
        (6, 8), (6, 16),
    ]
    pillow_mismatches = []

    def add_positive(name, w, h, bd, ct, ft, trns=False, seed=0, trns_raw=None):
        rows, palette, trns_data, trns_values = make_rows(w, h, bd, ct, seed=seed, trns=trns)
        if trns_raw is not None:
            # 构造畸形/被忽略的 tRNS：期望按原通用路径语义（不足长度视为无效；ct4/ct6 忽略）
            trns_data = trns_raw
            trns_values = None
        filters = [(ft + y) % 5 for y in range(h)]  # 多行时轮换 filter，仍覆盖该行值
        png = build_png(w, h, bd, ct, rows, palette, trns_data, filters)
        expected = expected_rgba(w, h, bd, ct, rows, palette, trns_values)
        m = pillow_check(png, w, h, bd, ct, rows, expected, trns_values)
        if m:
            pillow_mismatches.append((name, m))
        positive.append((name, png, hashlib.sha256(expected).hexdigest(), f"ct{ct} bd{bd} filter{filters} {w}x{h}" + (" trns" if trns else ""), w, h))

    for ct, bd in combos:
        for ft in range(5):
            add_positive(f"ct{ct}_bd{bd}_f{ft}", 7, 5, bd, ct, ft, seed=(ct * 17 + bd * 3 + ft))

    edges = [
        ("narrow_ct6_bd8_f4", 5, 3, 6, 8, 4, False),
        ("narrow_ct2_bd8_f3", 5, 3, 2, 8, 3, False),
        ("narrow_ct3_bd1_f2", 9, 4, 3, 1, 2, False),
        ("narrow_ct0_bd2_f1", 7, 3, 0, 2, 1, False),
        ("single_row_ct6_bd8_f4", 9, 1, 6, 8, 4, False),
        ("single_row_ct2_bd16_f3", 3, 1, 2, 16, 3, False),
        ("one_pixel_ct4_bd8_f4", 1, 1, 4, 8, 4, False),
        ("wide_ct3_bd4_f4", 17, 5, 3, 4, 4, False),
        ("trns_ct0_bd8_f4", 8, 4, 0, 8, 4, True),
        ("trns_ct0_bd4_f3", 9, 4, 0, 4, 3, True),
        ("trns_ct0_bd16_f4", 6, 3, 0, 16, 4, True),
        ("trns_ct2_bd8_f2", 7, 4, 2, 8, 2, True),
        ("trns_ct2_bd16_f3", 5, 3, 2, 16, 3, True),
        ("trns_ct3_bd1_f4", 8, 4, 3, 1, 4, True),
        ("trns_ct3_bd2_f3", 8, 4, 3, 2, 3, True),
        ("trns_ct3_bd4_f2", 9, 4, 3, 4, 2, True),
        ("trns_ct3_bd8_f4", 8, 4, 3, 8, 4, True),
        # 快路径条件专项：tRNS 存在但长度不足（ct0/ct2 视为无效），ct4/ct6 忽略 tRNS
        ("short_trns_ct0_bd8_f2", 7, 4, 0, 8, 2, False),
        ("short_trns_ct2_bd8_f3", 7, 4, 2, 8, 3, False),
        ("ignored_trns_ct4_bd8_f4", 7, 4, 4, 8, 4, False),
        ("ignored_trns_ct6_bd8_f1", 7, 4, 6, 8, 1, False),
    ]
    raw_trns = {
        "short_trns_ct0_bd8_f2": b"\x00",                 # 长度 1 < 2：trnsGray 保持 -1
        "short_trns_ct2_bd8_f3": b"\x00\x01\x02\x03\x04",  # 长度 5 < 6：trnsR 保持 -1
        "ignored_trns_ct4_bd8_f4": b"\x00\x10\x00\x20",    # ct4 规范上不使用 tRNS
        "ignored_trns_ct6_bd8_f1": b"\x00\x10\x00\x20\x00\x30\x00\x40",  # ct6 忽略 tRNS
    }
    for name, w, h, ct, bd, ft, trns in edges:
        add_positive(name, w, h, bd, ct, ft, trns=trns, seed=ct * 7 + bd, trns_raw=raw_trns.get(name))

    # 反例
    negatives = []
    # 未知 filter
    rows, pal, trns_data, trns_vals = make_rows(3, 2, 8, 6)
    negatives.append(("neg_unknown_filter", build_png(3, 2, 8, 6, rows, filter_override=5), "未知的 PNG 行滤波类型"))
    # 调色板越界：ct3 bd8，PLTE 仅 2 项，像素索引含 3
    pal2 = bytes((10, 20, 30, 40, 50, 60))
    rows_bad = [[0, 1, 2, 3], [3, 2, 1, 0]]
    negatives.append(("neg_palette_oob", build_png(4, 2, 8, 3, rows_bad, palette=pal2), "调色板索引"))
    # 截断：切断 IDAT 数据
    valid = positive[0][1]
    idat_pos = valid.find(b"IDAT")
    cut = idat_pos + 4 + 3
    negatives.append(("neg_truncated", valid[:cut], "越界"))
    # CRC 错误：翻转 IHDR 数据的一个字节
    bad_crc = bytearray(valid)
    bad_crc[16] ^= 0x01
    negatives.append(("neg_bad_crc", bytes(bad_crc), "CRC 校验失败"))
    # 非法 ct/位深组合
    rows, pal, trns_data, trns_vals = make_rows(2, 1, 8, 2)
    negatives.append(("neg_bad_combo", build_png(2, 1, 8, 2, rows, bad_bit_depth=4), "颜色类型 2 不允许位深 4"))
    # Adam7
    negatives.append(("neg_adam7", build_png(2, 1, 8, 2, rows, interlace=1), "不支持隔行扫描"))
    # 坏签名
    bad_sig = bytearray(valid)
    bad_sig[0] = 0
    negatives.append(("neg_bad_signature", bytes(bad_sig), "不是合法的 PNG"))
    # 缺 IDAT
    rows, pal, trns_data, trns_vals = make_rows(2, 1, 8, 2)
    negatives.append(("neg_no_idat", build_png(2, 1, 8, 2, rows, with_idat=False), "PNG 缺少 IDAT"))
    # 非法位深
    negatives.append(("neg_bad_bitdepth", build_png(2, 1, 8, 2, rows, bad_bit_depth=3), "不支持的 PNG 位深"))

    # 输出 manifest
    with open(GOLDEN / "manifest.csv", "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["name", "kind", "png_bytes", "expected_sha256_or_error", "desc"])
        for name, png, h, desc, _w, _h in positive:
            w.writerow([name, "positive", len(png), h, desc])
        for name, png, err in negatives:
            w.writerow([name, "negative", len(png), err, ""])

    def csharp_str(s):
        return '"' + s.replace("\\", "\\\\").replace('"', '\\"') + '"'

    lines = [
        "// 由 迭代日志存放点/png_decode_2026-12-18/make_png_golden.py 生成，请勿手改。",
        "// 期望 RGBA 由脚本按 PNG 规范独立计算，并经 Pillow 13 交叉校验。",
        "namespace DdsPacker;",
        "",
        "internal static class PngGoldenFixtures",
        "{",
        "    internal sealed class Case",
        "    {",
        "        public string Name;",
        "        public string PngBase64;",
        "        public string ExpectedRgbaSha256;",
        "        public string ExpectedError;",
        "        public int Width;",
        "        public int Height;",
        "    }",
        "",
        "    internal static readonly Case[] Cases =",
        "    {",
    ]
    for name, png, h, desc, w, hh in positive:
        b64 = base64.b64encode(png).decode("ascii")
        lines.append(f"        new Case {{ Name = {csharp_str(name)}, PngBase64 = {csharp_str(b64)}, ExpectedRgbaSha256 = {csharp_str(h)}, ExpectedError = null, Width = {w}, Height = {hh} }}, // {desc}")
    for name, png, err in negatives:
        b64 = base64.b64encode(png).decode("ascii")
        lines.append(f"        new Case {{ Name = {csharp_str(name)}, PngBase64 = {csharp_str(b64)}, ExpectedRgbaSha256 = null, ExpectedError = {csharp_str(err)} }},")
    lines.extend(["    };", "}", ""])
    OUT_CS.write_text("\n".join(lines), encoding="utf-8")

    print(f"positive={len(positive)} negative={len(negatives)} cs_bytes={OUT_CS.stat().st_size}")
    print(f"pillow_mismatches={len(pillow_mismatches)}")
    for n, m in pillow_mismatches:
        print("  MISMATCH", n, m)


if __name__ == "__main__":
    main()
