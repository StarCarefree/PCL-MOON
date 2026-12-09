using PCL.Core.App;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.CrossPlatform;

public enum McDownloadMirror
{
    Official,
    BmclApi
}

public sealed class McLauncherPreferences
{
    private static readonly JsonSerializerOptions _JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public string? MinecraftDirectory { get; set; }
    public string? SelectedInstanceId { get; set; }
    public string? PreferredJavaPath { get; set; }
    public List<string> CustomJavaPaths { get; set; } = [];
    public bool AutoMemory { get; set; } = true;
    public int MemoryMb { get; set; } = 2048;
    public bool UseIsolatedGameDirectory { get; set; }
    public McDownloadMirror DownloadMirror { get; set; } = McDownloadMirror.Official;
    public string LanguageCode { get; set; } = "zh-CN";
    public string ExtraJvmArguments { get; set; } = string.Empty;

    public static string DefaultFilePath => Path.Combine(Paths.Data, "mac-launcher-settings.json");

    public static McLauncherPreferences Load(string? filePath = null)
    {
        var path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath;
        if (!File.Exists(path))
            return new McLauncherPreferences();

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<McLauncherPreferences>(json, _JsonOptions) ?? new McLauncherPreferences();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new McLauncherPreferences();
        }
    }

    public static async Task<McLauncherPreferences> LoadAsync(string? filePath = null, CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath;
        if (!File.Exists(path))
            return new McLauncherPreferences();

        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await JsonSerializer.DeserializeAsync<McLauncherPreferences>(stream, _JsonOptions, cancellationToken).ConfigureAwait(false)
                   ?? new McLauncherPreferences();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new McLauncherPreferences();
        }
    }

    public static void Save(McLauncherPreferences preferences, string? filePath = null)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(preferences, _JsonOptions);
        File.WriteAllText(path, json);
    }

    public static async Task SaveAsync(
        McLauncherPreferences preferences,
        string? filePath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, preferences, _JsonOptions, cancellationToken).ConfigureAwait(false);
    }
}
