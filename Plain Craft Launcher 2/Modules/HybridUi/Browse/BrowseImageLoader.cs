using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PCL;

/// <summary>有界内存 LRU 同步快路径 + 后台线程全异步读盘/下载/解码 Freeze 管线，零阻塞 UI。</summary>
internal static class BrowseImageLoader
{
    private static readonly SemaphoreSlim Concurrency = new(12, 12);
    private static readonly TimeSpan CacheExpiry = TimeSpan.FromDays(7);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(12);
    private static readonly BoundedLruCache<string, BitmapSource> MemoryCache = new(96);
    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> InflightDownloads = new(StringComparer.Ordinal);

    public static void TrimMemoryCache() => MemoryCache.Clear();

    public static void Load(Image target, string? url, int decodePixelWidth = 96, Action<bool>? onCompleted = null)
    {
        var token = Guid.NewGuid();
        target.Tag = token;
        if (string.IsNullOrWhiteSpace(url))
        {
            target.Source = null;
            target.Visibility = Visibility.Collapsed;
            onCompleted?.Invoke(false);
            return;
        }

        var cacheKey = $"{decodePixelWidth}|{url}";
        // 热路径：仅查有界内存 LRU（0ms、绝不触碰磁盘 I/O）
        if (MemoryCache.TryGetValue(cacheKey, out var memBmp))
        {
            target.Source = memBmp;
            target.Visibility = Visibility.Visible;
            onCompleted?.Invoke(true);
            return;
        }

        // 冷路径：立刻露出条纹占位底，所有文件校验/转码/解码一律在后台线程池执行
        target.Source = null;
        target.Visibility = Visibility.Collapsed;

        if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            _ = Task.Run(() =>
            {
                var source = DecodeDataUri(url, decodePixelWidth);
                if (source is not null && decodePixelWidth <= 128) MemoryCache[cacheKey] = source;
                ApplyOnUi(target, token, source, onCompleted);
            });
            return;
        }

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            _ = Task.Run(() =>
            {
                var local = File.Exists(url) ? DecodeLocal(url, decodePixelWidth) : null;
                if (local is not null && decodePixelWidth <= 128) MemoryCache[cacheKey] = local;
                ApplyOnUi(target, token, local, onCompleted);
            });
            return;
        }

        _ = LoadRemoteAsync(target, token, url, cacheKey, decodePixelWidth, onCompleted);
    }

    public static void Clear(Image target)
    {
        target.Tag = null;
        target.Source = null;
    }

    private static async Task LoadRemoteAsync(Image target, Guid token, string url, string cacheKey, int decodePixelWidth, Action<bool>? onCompleted)
    {
        BitmapSource? diskBmp = null;
        var needDownload = true;
        try
        {
            var cachePath = await Task.Run(() => MyImage.GetTempPath(url)).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(cachePath) && File.Exists(cachePath))
            {
                diskBmp = await Task.Run(() => DecodeLocal(cachePath, decodePixelWidth)).ConfigureAwait(false);
                if (diskBmp is not null)
                {
                    if (decodePixelWidth <= 128) MemoryCache[cacheKey] = diskBmp;
                    ApplyOnUi(target, token, diskBmp, onCompleted);
                    try
                    {
                        needDownload = DateTime.Now - File.GetLastWriteTime(cachePath) >= CacheExpiry;
                    }
                    catch { needDownload = false; }
                }
            }
        }
        catch { }

        if (!needDownload) return;

        try
        {
            var localPath = await DownloadSingleFlightAsync(url).ConfigureAwait(false);

            if (string.IsNullOrEmpty(localPath) || !File.Exists(localPath))
            {
                if (diskBmp is null) ApplyOnUi(target, token, null, onCompleted);
                return;
            }
            var bitmap = DecodeLocal(localPath, decodePixelWidth);
            if (bitmap is null)
            {
                if (diskBmp is null) ApplyOnUi(target, token, null, onCompleted);
                return;
            }
            if (decodePixelWidth <= 128) MemoryCache[cacheKey] = bitmap;
            ApplyOnUi(target, token, bitmap, onCompleted);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"浏览页加载缩略图失败：{url}", ModBase.LogLevel.Developer);
            if (diskBmp is null) ApplyOnUi(target, token, null, onCompleted);
        }
    }

    private static Task<string> DownloadSingleFlightAsync(string url)
    {
        var lazy = InflightDownloads.GetOrAdd(url, key => new Lazy<Task<string>>(() => RunDownloadAsync(key)));
        return lazy.Value;
    }

    private static async Task<string> RunDownloadAsync(string url)
    {
        try
        {
            await Concurrency.WaitAsync().ConfigureAwait(false);
            try
            {
                return await MyImage.DownloadImageAsync(url).WaitAsync(DownloadTimeout).ConfigureAwait(false);
            }
            finally
            {
                Concurrency.Release();
            }
        }
        finally
        {
            InflightDownloads.TryRemove(url, out _);
        }
    }

    private static void ApplyOnUi(Image target, Guid token, BitmapSource? bitmap, Action<bool>? onCompleted)
    {
        var dispatcher = target.Dispatcher;
        if (dispatcher.HasShutdownStarted) return;
        _ = dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (!Equals(target.Tag, token)) return;
            if (bitmap is not null)
            {
                target.Source = bitmap;
                target.Visibility = Visibility.Visible;
                onCompleted?.Invoke(true);
            }
            else
            {
                if (target.Source is null) target.Visibility = Visibility.Collapsed;
                onCompleted?.Invoke(false);
            }
        });
    }

    private static BitmapSource? DecodeLocal(string path, int decodePixelWidth)
    {
        try
        {
            var bmp = new MyBitmap(path, decodePixelWidth);
            return (ImageSource)bmp as BitmapSource;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? DecodeDataUri(string dataUri, int decodePixelWidth)
    {
        try
        {
            var comma = dataUri.IndexOf(',');
            if (comma < 0 || comma + 1 >= dataUri.Length) return null;
            var bytes = Convert.FromBase64String(dataUri[(comma + 1)..]);
            using var ms = new MemoryStream(bytes);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            if (decodePixelWidth > 0) bi.DecodePixelWidth = decodePixelWidth;
            bi.StreamSource = ms;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }
}
