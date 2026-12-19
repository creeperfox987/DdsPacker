using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DdsPacker;

/// <summary>一条 --out-dir 输出记录：校验时不需要再猜输出文件名或依赖源目录里的 atlas。</summary>
internal sealed class PackManifestEntry
{
    public string Output { get; set; } = "";
    public string SourcePng { get; set; } = "";
    public string Atlas { get; set; }
    public string Page { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

internal sealed class PackManifest
{
    public int Schema { get; set; } = 1;
    public List<PackManifestEntry> Entries { get; set; } = new();
}

/// <summary>
/// --out-dir 产物清单（dds_packer_manifest.json）。只在指定 --out-dir 的打包时写出，
/// 不进入游戏资源目录；目的是让 `verify &lt;out-dir&gt; --deep` 能脱离源目录工作。
/// </summary>
internal static class ManifestStore
{
    public const string FileName = "dds_packer_manifest.json";
    public const int CurrentSchema = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string PathFor(string outDir) => Path.Combine(Path.GetFullPath(outDir), FileName);

    public static bool Exists(string dir) => File.Exists(PathFor(dir));

    /// <summary>读取清单；格式错误/版本不支持时抛 InvalidDataException（带文件名和原因）。</summary>
    public static PackManifest Load(string dir)
    {
        string path = PathFor(dir);
        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            var manifest = JsonSerializer.Deserialize<PackManifest>(json, JsonOptions);
            if (manifest == null) throw new InvalidDataException("清单内容为空");
            if (manifest.Schema != CurrentSchema)
                throw new InvalidDataException($"不支持的清单版本 {manifest.Schema}（当前支持 {CurrentSchema}）");
            manifest.Entries ??= new List<PackManifestEntry>();
            manifest.Entries.RemoveAll(e => e == null || string.IsNullOrWhiteSpace(e.Output));
            return manifest;
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException($"读取清单 {FileName} 失败: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// 把本次输出合并进 out 目录已有清单：按 Output（忽略大小写）覆盖旧条目，
    /// 并剔除输出文件已经不存在的旧条目。已有清单损坏时忽略旧内容（调用方已告警）。
    /// </summary>
    public static void SaveMerged(string outDir, IReadOnlyList<PackManifestEntry> newEntries)
    {
        string root = Path.GetFullPath(outDir);
        string path = PathFor(root);
        var merged = new Dictionary<string, PackManifestEntry>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(path))
        {
            try
            {
                foreach (var e in Load(root).Entries) merged[e.Output] = e;
            }
            catch (Exception ex)
            {
                Log.Warn($"旧清单不可用，将重建: {ex.Message}");
            }
        }

        foreach (var e in newEntries)
        {
            if (e == null || string.IsNullOrWhiteSpace(e.Output)) continue;
            merged[e.Output] = e;
        }

        var entries = merged.Values
            .Where(e => File.Exists(Path.Combine(root, e.Output)))
            .OrderBy(e => e.Output, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var manifest = new PackManifest { Schema = CurrentSchema, Entries = entries };
        Directory.CreateDirectory(root);
        string json = JsonSerializer.Serialize(manifest, JsonOptions);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
