using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PCL.Core.UI;

public sealed class CustomAdConfig
{
    public int Version { get; set; } = 1;
    public bool Enabled { get; set; } = true;
    public bool Rotate { get; set; } = true;
    public bool IncludeDefault { get; set; } = true;
    public int IntervalSeconds { get; set; } = 6;
    public List<CustomAdItem> Items { get; set; } = [];
}

public sealed class CustomAdItem
{
    public string Id { get; set; } = "";
    public string Mode { get; set; } = "card";
    public string Url { get; set; } = "";
    public string Tooltip { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Brand { get; set; } = "";
    public string BrandSub { get; set; } = "";
    public string Eyebrow { get; set; } = "";
    public string Title { get; set; } = "";
    public string Points { get; set; } = "";
    public string OfferMain { get; set; } = "";
    public string OfferSub { get; set; } = "";
    public string Image { get; set; } = "";
    public string ImageLight { get; set; } = "";
    public string Alt { get; set; } = "";
    public string Fit { get; set; } = "cover";
}

public sealed record ResolvedCustomAdItem(
    string Id,
    string Mode,
    string Url,
    string Tooltip,
    string Icon,
    string Brand,
    string BrandSub,
    string Eyebrow,
    string Title,
    string Points,
    string OfferMain,
    string OfferSub,
    string Image,
    string ImageLight,
    string Alt,
    string Fit);

public sealed record ResolvedCustomAd(
    string Source,
    bool Rotate,
    bool IncludeDefault,
    int IntervalSeconds,
    IReadOnlyList<ResolvedCustomAdItem> Items);

public static class CustomAdCatalog
{
    public const int MaxImageBytes = 2 * 1024 * 1024;
    public const int MaxItems = 12;
    public const string ConfigFileName = "ad.json";
    public static readonly string AdSubFolder = Path.Combine("PCL", "Ad");

    private static readonly string[] AllowedExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif"];
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string GetAdDirectory(string baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir))
            throw new ArgumentException("Base directory cannot be empty.", nameof(baseDir));
        return Path.Combine(Path.GetFullPath(baseDir), AdSubFolder);
    }

    public static string GetConfigPath(string baseDir) => Path.Combine(GetAdDirectory(baseDir), ConfigFileName);

    public static bool HasAdDirectory(string? baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir))
            return false;
        try
        {
            return File.Exists(GetConfigPath(baseDir));
        }
        catch
        {
            return false;
        }
    }

    public static string NormalizeHttpUrl(string? url)
    {
        var trimmed = (url ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > 2048)
            return "";
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return "";
        return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
               uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri
            : "";
    }

    public static bool IsAllowedImageExtension(string? path)
    {
        var ext = Path.GetExtension(path ?? "").ToLowerInvariant();
        return Array.Exists(AllowedExtensions, item => item == ext);
    }

    public static bool TryResolveSafeAssetPath(string adDir, string? relativePath, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(adDir) || string.IsNullOrWhiteSpace(relativePath))
            return false;

        var trimmed = relativePath.Trim();
        if (trimmed.Contains(':') || trimmed.Contains("..") || Path.IsPathRooted(trimmed))
            return false;

        var normalized = trimmed.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (normalized.StartsWith(Path.DirectorySeparatorChar) || !IsAllowedImageExtension(normalized))
            return false;

        try
        {
            var root = Path.GetFullPath(adDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(root, normalized));
            if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return false;
            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string TryReadImageDataUri(string adDir, string? relativePath)
    {
        if (!TryResolveSafeAssetPath(adDir, relativePath, out var fullPath))
            return "";

        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxImageBytes)
                return "";

            var mime = Path.GetExtension(fullPath).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                _ => ""
            };
            if (mime.Length == 0)
                return "";

            var bytes = File.ReadAllBytes(fullPath);
            return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
        }
        catch
        {
            return "";
        }
    }

    public static string ComputeFingerprint(string? instanceDir, string? launcherDir)
    {
        var sb = new StringBuilder();
        AppendDirFingerprint(sb, "I", instanceDir);
        AppendDirFingerprint(sb, "L", launcherDir);
        return sb.ToString();
    }

    private static void AppendDirFingerprint(StringBuilder sb, string tag, string? baseDir)
    {
        sb.Append(tag).Append(':');
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            sb.Append("none;");
            return;
        }

        try
        {
            var adDir = GetAdDirectory(baseDir);
            if (!Directory.Exists(adDir))
            {
                sb.Append("missing;");
                return;
            }
            sb.Append(adDir).Append('|');
            foreach (var file in Directory.EnumerateFiles(adDir, "*", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var info = new FileInfo(file);
                sb.Append(Path.GetRelativePath(adDir, file))
                    .Append('=')
                    .Append(info.Length)
                    .Append('@')
                    .Append(info.LastWriteTimeUtc.Ticks)
                    .Append(',');
            }
            sb.Append(';');
        }
        catch
        {
            sb.Append("error;");
        }
    }

    public static ResolvedCustomAd? Resolve(string? instanceDir, string? launcherDir)
    {
        return TryResolveFromBase(instanceDir, "instance")
            ?? TryResolveFromBase(launcherDir, "launcher");
    }

    private static ResolvedCustomAd? TryResolveFromBase(string? baseDir, string source)
    {
        if (string.IsNullOrWhiteSpace(baseDir))
            return null;

        string adDir;
        string configPath;
        try
        {
            adDir = GetAdDirectory(baseDir);
            configPath = Path.Combine(adDir, ConfigFileName);
            if (!File.Exists(configPath))
                return null;
        }
        catch
        {
            return null;
        }

        CustomAdConfig? raw;
        try
        {
            var json = File.ReadAllText(configPath, Encoding.UTF8);
            raw = JsonSerializer.Deserialize<CustomAdConfig>(json, JsonOptions);
        }
        catch
        {
            return null;
        }

        if (raw is null || !raw.Enabled || raw.Items is null || raw.Items.Count == 0)
            return null;

        var items = new List<ResolvedCustomAdItem>();
        foreach (var entry in raw.Items)
        {
            if (entry is null)
                continue;
            if (items.Count >= MaxItems)
                break;

            var item = ResolveItem(adDir, entry, items.Count);
            if (item is not null)
                items.Add(item);
        }

        if (items.Count == 0)
            return null;

        var interval = Math.Clamp(raw.IntervalSeconds <= 0 ? 6 : raw.IntervalSeconds, 3, 60);
        return new ResolvedCustomAd(source, raw.Rotate, raw.IncludeDefault, interval, items);
    }

    private static ResolvedCustomAdItem? ResolveItem(string adDir, CustomAdItem entry, int index)
    {
        var mode = string.Equals(entry.Mode?.Trim(), "image", StringComparison.OrdinalIgnoreCase)
            ? "image"
            : "card";
        var id = Truncate(entry.Id, 64);
        if (id.Length == 0)
            id = $"ad-{index + 1}";

        var url = NormalizeHttpUrl(entry.Url);
        var tooltip = Truncate(entry.Tooltip, 120);

        if (mode == "image")
        {
            var image = TryReadImageDataUri(adDir, entry.Image);
            var imageLight = TryReadImageDataUri(adDir, entry.ImageLight);
            if (image.Length == 0 && imageLight.Length == 0)
                return null;
            if (image.Length == 0)
                image = imageLight;

            var fit = string.Equals(entry.Fit?.Trim(), "contain", StringComparison.OrdinalIgnoreCase)
                ? "contain"
                : "cover";
            return new ResolvedCustomAdItem(
                id, "image", url, tooltip, "",
                "", "", "", "", "", "", "",
                image, imageLight, Truncate(entry.Alt, 120), fit);
        }

        var brand = Truncate(entry.Brand, 40);
        var title = Truncate(entry.Title, 80);
        if (brand.Length == 0 && title.Length == 0)
            return null;

        return new ResolvedCustomAdItem(
            id, "card", url, tooltip,
            TryReadImageDataUri(adDir, entry.Icon),
            brand,
            Truncate(entry.BrandSub, 48),
            Truncate(entry.Eyebrow, 48),
            title,
            Truncate(entry.Points, 120),
            Truncate(entry.OfferMain, 24),
            Truncate(entry.OfferSub, 24),
            "", "", "", "cover");
    }

    public static JsonObject ToJsonObject(ResolvedCustomAd resolved)
    {
        var items = new JsonArray();
        foreach (var item in resolved.Items)
        {
            items.Add(new JsonObject
            {
                ["id"] = item.Id,
                ["mode"] = item.Mode,
                ["url"] = item.Url,
                ["tooltip"] = item.Tooltip,
                ["icon"] = item.Icon,
                ["brand"] = item.Brand,
                ["brandSub"] = item.BrandSub,
                ["eyebrow"] = item.Eyebrow,
                ["title"] = item.Title,
                ["points"] = item.Points,
                ["offerMain"] = item.OfferMain,
                ["offerSub"] = item.OfferSub,
                ["image"] = item.Image,
                ["imageLight"] = item.ImageLight,
                ["alt"] = item.Alt,
                ["fit"] = item.Fit
            });
        }

        return new JsonObject
        {
            ["source"] = resolved.Source,
            ["rotate"] = resolved.Rotate,
            ["includeDefault"] = resolved.IncludeDefault,
            ["intervalSeconds"] = resolved.IntervalSeconds,
            ["items"] = items
        };
    }

    public static CustomAdConfig LoadConfig(string baseDir)
    {
        try
        {
            var path = GetConfigPath(baseDir);
            if (!File.Exists(path))
                return new CustomAdConfig();

            var loaded = JsonSerializer.Deserialize<CustomAdConfig>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            if (loaded is null)
                return new CustomAdConfig();

            loaded.Version = 1;
            loaded.IntervalSeconds = Math.Clamp(loaded.IntervalSeconds <= 0 ? 6 : loaded.IntervalSeconds, 3, 60);
            loaded.Items ??= [];
            return loaded;
        }
        catch
        {
            return new CustomAdConfig();
        }
    }

    public static void SaveConfig(string baseDir, CustomAdConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var adDir = GetAdDirectory(baseDir);
        Directory.CreateDirectory(adDir);

        var normalized = NormalizeForSave(config);
        var configPath = Path.Combine(adDir, ConfigFileName);
        var tempPath = configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var json = JsonSerializer.Serialize(normalized, JsonOptions);

        try
        {
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, configPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }

        PruneUnusedAssets(adDir, normalized);
    }

    public static string ImportAsset(string baseDir, string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
            throw new ArgumentException("请选择图片文件。", nameof(sourceFilePath));

        var sourceFull = Path.GetFullPath(sourceFilePath);
        var info = new FileInfo(sourceFull);
        if (!info.Exists)
            throw new FileNotFoundException("找不到所选图片文件。", sourceFull);
        if (!IsAllowedImageExtension(sourceFull))
            throw new InvalidDataException("仅支持 PNG、JPG、WEBP 或 GIF 图片格式。");
        if (info.Length <= 0 || info.Length > MaxImageBytes)
            throw new InvalidDataException("单张图片大小不能超过 2 MiB。");

        var adDir = GetAdDirectory(baseDir);
        Directory.CreateDirectory(adDir);

        var root = adDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (sourceFull.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            return Path.GetRelativePath(adDir, sourceFull).Replace('\\', '/');

        var ext = Path.GetExtension(sourceFull).ToLowerInvariant();
        var fileName = $"asset-{Guid.NewGuid().ToString("N")[..8]}{ext}";
        var targetPath = Path.Combine(adDir, fileName);
        File.Copy(sourceFull, targetPath, overwrite: true);
        return fileName;
    }

    public static void DeleteAdDirectory(string baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir))
            return;
        var adDir = GetAdDirectory(baseDir);
        if (Directory.Exists(adDir))
            Directory.Delete(adDir, recursive: true);
    }

    private static CustomAdConfig NormalizeForSave(CustomAdConfig config)
    {
        var items = new List<CustomAdItem>();
        foreach (var item in config.Items ?? [])
        {
            if (item is null)
                continue;
            if (items.Count >= MaxItems)
                break;

            var mode = string.Equals(item.Mode?.Trim(), "image", StringComparison.OrdinalIgnoreCase)
                ? "image"
                : "card";
            items.Add(new CustomAdItem
            {
                Id = string.IsNullOrWhiteSpace(item.Id) ? $"ad-{items.Count + 1}" : Truncate(item.Id, 64),
                Mode = mode,
                Url = (item.Url ?? "").Trim(),
                Tooltip = Truncate(item.Tooltip, 120),
                Icon = (item.Icon ?? "").Trim().Replace('\\', '/'),
                Brand = Truncate(item.Brand, 40),
                BrandSub = Truncate(item.BrandSub, 48),
                Eyebrow = Truncate(item.Eyebrow, 48),
                Title = Truncate(item.Title, 80),
                Points = Truncate(item.Points, 120),
                OfferMain = Truncate(item.OfferMain, 24),
                OfferSub = Truncate(item.OfferSub, 24),
                Image = (item.Image ?? "").Trim().Replace('\\', '/'),
                ImageLight = (item.ImageLight ?? "").Trim().Replace('\\', '/'),
                Alt = Truncate(item.Alt, 120),
                Fit = string.Equals(item.Fit?.Trim(), "contain", StringComparison.OrdinalIgnoreCase) ? "contain" : "cover"
            });
        }

        return new CustomAdConfig
        {
            Version = 1,
            Enabled = config.Enabled,
            Rotate = config.Rotate,
            IncludeDefault = config.IncludeDefault,
            IntervalSeconds = Math.Clamp(config.IntervalSeconds <= 0 ? 6 : config.IntervalSeconds, 3, 60),
            Items = items
        };
    }

    private static void PruneUnusedAssets(string adDir, CustomAdConfig config)
    {
        try
        {
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in config.Items)
            {
                foreach (var rel in new[] { item.Icon, item.Image, item.ImageLight })
                {
                    if (TryResolveSafeAssetPath(adDir, rel, out var full))
                        referenced.Add(full);
                }
            }

            foreach (var file in Directory.EnumerateFiles(adDir, "*", SearchOption.AllDirectories))
            {
                var full = Path.GetFullPath(file);
                if (string.Equals(Path.GetFileName(full), ConfigFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!referenced.Contains(full))
                    File.Delete(full);
            }
        }
        catch
        {
            // Ignore cleanup errors so saved config stays intact.
        }
    }

    private static string Truncate(string? value, int maxLength)
    {
        var trimmed = (value ?? "").Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
