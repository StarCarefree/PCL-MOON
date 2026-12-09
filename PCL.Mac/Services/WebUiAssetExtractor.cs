using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using PCL.Core.App;

namespace PCL.Mac.Services;

public static class WebUiAssetExtractor
{
    private static readonly string[] Files =
    [
        "index.html",
        "app.css",
        "explorer-identity.js",
        "app.js"
    ];

    public static string ExtractToCache()
    {
        var assembly = typeof(WebUiAssetExtractor).Assembly;
        var payload = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        foreach (var file in Files)
        {
            using var stream = assembly.GetManifestResourceStream($"PCL.WebUi.www.{file}")
                ?? throw new FileNotFoundException($"Missing embedded WebUi resource: {file}");
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            payload[file] = bytes;
            sha.AppendData(bytes);
        }

        var version = Convert.ToHexStringLower(sha.GetHashAndReset())[..16];
        var targetDir = Path.Combine(Paths.SharedLocalData, "WebUi", "www", version);
        Directory.CreateDirectory(targetDir);

        foreach (var (file, bytes) in payload)
        {
            var dest = Path.Combine(targetDir, file);
            if (File.Exists(dest) && File.ReadAllBytes(dest).AsSpan().SequenceEqual(bytes))
                continue;
            File.WriteAllBytes(dest, bytes);
        }

        return targetDir;
    }
}
