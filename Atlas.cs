using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace DdsPacker;

internal sealed class AtlasPageInfo
{
    public string Name = "";
    public int Width;
    public int Height;
    public bool HasSize;
    public bool Premultiplied;
    public string Format = "RGBA8888";
    public string Filter = "Linear,Linear";
}

internal sealed class AtlasInfo
{
    public string Path;
    public readonly List<AtlasPageInfo> Pages = new();

    /// <summary>只返回真正带 size 的页（其余是解析失败/残缺项）。</summary>
    public IEnumerable<AtlasPageInfo> ValidPages
    {
        get
        {
            foreach (var p in Pages)
                if (p.HasSize) yield return p;
        }
    }

    private static readonly string[] AttributeKeys =
    {
        "size:", "format:", "filter:", "repeat:", "pma:", "scale:"
    };

    public static AtlasInfo Load(string path)
    {
        var atlas = new AtlasInfo { Path = path };
        var lines = File.ReadAllLines(path);

        AtlasPageInfo current = null;
        string pendingName = null;

        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var line = raw.TrimEnd('\r', '\n');
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            int indent = line.Length - line.TrimStart().Length;

            if (trimmed.StartsWith("#") || trimmed.StartsWith("//")) continue;

            bool isAttribute = false;
            foreach (var key in AttributeKeys)
            {
                if (trimmed.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                {
                    isAttribute = true;
                    break;
                }
            }

            if (indent > 0)
            {
                // 缩进行 = 区域属性（region 的 xy/size/orig...），绝不参与页尺寸
                continue;
            }

            if (isAttribute)
            {
                // 只有紧跟页名的“顶层属性”才是页属性；
                // 区域名后面跟的都是缩进属性，不会走到这里。
                if (current == null)
                {
                    if (pendingName == null) continue; // 游离属性，忽略

                    current = new AtlasPageInfo { Name = pendingName };
                    atlas.Pages.Add(current);
                    pendingName = null;
                }

                ApplyAttribute(current, trimmed);
                continue;
            }

            // 顶层非属性行：可能是页名，也可能是区域名。
            // Spine 的页名后面一定紧跟顶层 "size:" 等属性，区域名后面只有缩进行，
            // 所以要等下一个顶层属性出现才能确认它是不是页。
            current = null;
            pendingName = trimmed;
        }

        return atlas;
    }

    private static void ApplyAttribute(AtlasPageInfo page, string trimmed)
    {
        int colon = trimmed.IndexOf(':');
        if (colon < 0) return;
        string key = trimmed.Substring(0, colon).Trim().ToLowerInvariant();
        string value = trimmed.Substring(colon + 1).Trim();

        switch (key)
        {
            case "size":
            {
                var parts = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2
                    && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)
                    && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
                    && w > 0 && h > 0)
                {
                    page.Width = w;
                    page.Height = h;
                    page.HasSize = true;
                }
                break;
            }
            case "pma":
                page.Premultiplied = value.Equals("true", StringComparison.OrdinalIgnoreCase);
                break;
            case "format":
                page.Format = value;
                break;
            case "filter":
                page.Filter = value;
                break;
        }
    }
}
