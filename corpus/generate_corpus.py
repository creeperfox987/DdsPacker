#!/usr/bin/env python3
"""V5 fixed evaluation corpus generator (dev-time only; not part of the packer).

Produces six 512x512 RGBA PNG files plus manifest.json with SHA-256 hashes.
Real-image crops use deterministic rules; synthetic images use fixed seeds.
The same alpha-variance rule as `DdsPacker bench --crop-alpha N` is used:
4-pixel grid, maximum sum of squared alpha deviations (population variance),
ties resolved by smallest y then smallest x.
"""
import hashlib
import json
import os

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

HERE = os.path.dirname(os.path.abspath(__file__))
REF = os.path.normpath(os.path.join(HERE, "..", "..", "..", "..", "..", "AI绘图", "参考图"))
SIZE = 512


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def crop_max_alpha_variance(im, size):
    rgba = np.asarray(im.convert("RGBA"), dtype=np.float64)
    a = rgba[:, :, 3]
    w, h = im.size
    sa = np.zeros((h + 1, w + 1), dtype=np.float64)
    sa2 = np.zeros((h + 1, w + 1), dtype=np.float64)
    # integral images
    for y in range(h):
        row = a[y]
        row2 = row * row
        sa[y + 1, 1:] = sa[y, 1:] + np.cumsum(row)
        sa2[y + 1, 1:] = sa2[y, 1:] + np.cumsum(row2)
    area = float(size * size)
    best_var = -1.0
    best = (0, 0)
    for y in range(0, h - size + 1, 4):
        for x in range(0, w - size + 1, 4):
            s = sa[y + size, x + size] - sa[y, x + size] - sa[y + size, x] + sa[y, x]
            s2 = sa2[y + size, x + size] - sa2[y, x + size] - sa2[y + size, x] + sa2[y, x]
            mean = s / area
            var = s2 / area - mean * mean
            if var > best_var:
                best_var = var
                best = (x, y)
    x, y = best
    return im.convert("RGBA").crop((x, y, x + size, y + size)), best, best_var


def main():
    entries = []

    def add_real(out_name, cls, primary, src_name, rule, crop):
        src = os.path.join(REF, src_name)
        im = Image.open(src).convert("RGBA")
        if crop == "alpha-max":
            out, (x, y), var = crop_max_alpha_variance(im, SIZE)
            detail = {"rule": "alpha-variance-max 4px grid, size 512", "cropX": x, "cropY": y, "alphaVariance": round(float(var), 6)}
        else:
            out = im.crop((0, 0, SIZE, SIZE))
            detail = {"rule": "top-left (0,0) 512x512"}
        dst = os.path.join(HERE, out_name)
        out.save(dst, optimize=False)
        entries.append({
            "class": cls, "primary": primary, "file": out_name,
            "width": SIZE, "height": SIZE, "source": "../../../../../AI绘图/参考图/" + src_name,
            "sourceSha256": sha256_file(src), "sourceSize": list(im.size), "sourceMode": Image.open(src).mode,
            "crop": detail, "outputSha256": sha256_file(dst),
        })

    add_real("cutout_alpha_512.png", "cutout_or_gradient_portrait", True, "seedream_20261207-085810_1.webp", "alpha-max", "alpha-max")
    add_real("opaque_texture_512.png", "opaque_texture", True, "file_00000000f81c8209b14c28847a38057f.png", "top-left", "top-left")
    add_real("big_alpha_512.png", "large_2160x3840", False, "img_e6790a4dea880e2d8a327e1ca56e90cf-1.webp", "alpha-max", "alpha-max")

    # --- normal map: deterministic multi-frequency height field -> Sobel normals ---
    rng = np.random.default_rng(20261217)
    yy, xx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float64)
    height = np.zeros((SIZE, SIZE), dtype=np.float64)
    for k in range(1, 9):
        fx, fy = k * 0.017, k * 0.011
        ph = rng.uniform(0, 2 * np.pi)
        height += (1.0 / k) * np.sin(2 * np.pi * (fx * xx + fy * yy) + ph)
    height += rng.normal(0, 0.12, (SIZE, SIZE))
    # Sobel
    hx = np.zeros_like(height)
    hy = np.zeros_like(height)
    hx[:, 1:-1] = (height[:, 2:] - height[:, :-2]) * 2.0
    hy[1:-1, :] = (height[2:, :] - height[:-2, :]) * 2.0
    nx, ny, nz = -hx * 1.5, -hy * 1.5, np.ones_like(height)
    ln = np.sqrt(nx * nx + ny * ny + nz * nz)
    rgb = np.stack([(nx / ln + 1) * 0.5, (ny / ln + 1) * 0.5, (nz / ln + 1) * 0.5], axis=-1)
    rgba = np.empty((SIZE, SIZE, 4), dtype=np.uint8)
    rgba[:, :, :3] = np.clip(np.rint(rgb * 255.0), 0, 255).astype(np.uint8)
    rgba[:, :, 3] = 255
    dst = os.path.join(HERE, "normal_512.png")
    Image.fromarray(rgba, "RGBA").save(dst)
    entries.append({
        "class": "normal_map", "primary": True, "file": "normal_512.png", "width": SIZE, "height": SIZE,
        "source": "synthetic", "seed": 20261217,
        "rule": "sum of 8 sinusoids (freq k*0.017, k*0.011, amp 1/k) + N(0,0.12) noise -> Sobel normal, RGB in [0,1], A=255",
        "outputSha256": sha256_file(dst),
    })

    # --- UI: panel / text lines / rounded borders / semi-transparent edge ---
    ui = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    d = ImageDraw.Draw(ui)
    d.rounded_rectangle((24, 24, 487, 487), radius=28, fill=(28, 34, 48, 245), outline=(140, 170, 220, 255), width=3)
    d.rounded_rectangle((48, 48, 463, 140), radius=16, fill=(52, 72, 110, 255))
    d.rounded_rectangle((48, 160, 463, 360), radius=12, fill=(38, 46, 64, 230), outline=(90, 110, 150, 255), width=2)
    rng2 = np.random.default_rng(20261218)
    y = 184
    while y < 340:
        x = 72
        while x < 430:
            w = int(rng2.integers(18, 70))
            if x + w > 440:
                break
            c = int(rng2.integers(150, 240))
            d.rounded_rectangle((x, y, x + w, y + 12), radius=5, fill=(c, c + 5 if c < 250 else 255, 255, 245))
            x += w + 10
        y += 30
    # buttons with semi-transparent highlight
    for i, (bx0, bx1) in enumerate([(72, 232), (264, 424)]):
        d.rounded_rectangle((bx0, 390, bx1, 446), radius=14, fill=(70 + i * 30, 130, 200, 255), outline=(220, 235, 255, 255), width=2)
    ui = ui.filter(ImageFilter.GaussianBlur(0.35))
    dst = os.path.join(HERE, "ui_512.png")
    ui.save(dst)
    entries.append({
        "class": "ui", "primary": False, "file": "ui_512.png", "width": SIZE, "height": SIZE,
        "source": "synthetic", "seed": 20261218,
        "rule": "rounded panels, text-like lines, buttons; transparent canvas, semi-transparent panels",
        "outputSha256": sha256_file(dst),
    })

    # --- noise: full RGBA pseudo-random ---
    rng3 = np.random.default_rng(20261219)
    noise = rng3.integers(0, 256, (SIZE, SIZE, 4), dtype=np.uint8)
    dst = os.path.join(HERE, "noise_512.png")
    Image.fromarray(noise, "RGBA").save(dst)
    entries.append({
        "class": "noise", "primary": False, "file": "noise_512.png", "width": SIZE, "height": SIZE,
        "source": "synthetic", "seed": 20261219, "rule": "numpy default_rng integers(0,256,(512,512,4)) RGBA",
        "outputSha256": sha256_file(dst),
    })

    # order: primary first then others, deterministic
    order = {"cutout_or_gradient_portrait": 0, "opaque_texture": 1, "normal_map": 2, "ui": 3, "noise": 4, "large_2160x3840": 5}
    entries.sort(key=lambda e: order[e["class"]])
    manifest = {
        "created": "2026-12-17",
        "size": SIZE,
        "hex": "DdsPacker v5 fixed evaluation corpus",
        "entries": entries,
    }
    with open(os.path.join(HERE, "manifest.json"), "w", encoding="utf-8") as f:
        json.dump(manifest, f, ensure_ascii=False, indent=2)
    for e in entries:
        print(f"{e['file']:26s} {e['class']:32s} primary={e['primary']} sha256={e['outputSha256'][:16]}… crop={e.get('crop', '')}")


if __name__ == "__main__":
    main()
