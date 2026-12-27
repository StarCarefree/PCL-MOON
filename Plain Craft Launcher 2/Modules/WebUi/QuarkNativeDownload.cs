using PCL.Core.Minecraft.Launcher;
using PCL.Network.Loaders;

namespace PCL;

// 薄包装：保持原有全部 internal/反射签名与 quark-download-smoke 100% 兼容
internal static class QuarkNativeDownload
{
    internal sealed record TransferOptions
    {
        internal static readonly TransferOptions Default = new();

        public long ChunkedThreshold { get; init; } = 1L * 1024 * 1024;
        public long MinInitialSegmentSize { get; init; } = 256L * 1024;
        public int MaxConcurrency { get; init; } = 64;
        public int MinThrottleConcurrency { get; init; } = 8;
        public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(15);
        public long StealRemainingThreshold { get; init; } = 1L * 1024 * 1024;
        public long MinSplitHalfSize { get; init; } = 32L * 1024;
        public TimeSpan StealWarmup { get; init; } = TimeSpan.FromMilliseconds(750);
        public TimeSpan TailTargetTime { get; init; } = TimeSpan.FromSeconds(3);
        public TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromMilliseconds(750);
        public double BackoffScale { get; init; } = 1.0;
        public int MaxTransientRetries { get; init; } = 3;
        public int MaxRateLimitRetries { get; init; } = 8;

        internal NetdiskNativeDownload.TransferOptions ToNetdiskOptions() => new()
        {
            ChunkedThreshold = ChunkedThreshold,
            MinInitialSegmentSize = MinInitialSegmentSize,
            MaxConcurrency = MaxConcurrency,
            MinThrottleConcurrency = MinThrottleConcurrency,
            ReadTimeout = ReadTimeout,
            StealRemainingThreshold = StealRemainingThreshold,
            MinSplitHalfSize = MinSplitHalfSize,
            StealWarmup = StealWarmup,
            TailTargetTime = TailTargetTime,
            CheckpointInterval = CheckpointInterval,
            BackoffScale = BackoffScale,
            MaxTransientRetries = MaxTransientRetries,
            MaxRateLimitRetries = MaxRateLimitRetries,
            EnableSlowRecovery = false
        };
    }

    internal static string PartPath(string archive) => NetdiskNativeDownload.PartPath(archive);
    internal static string ChunksPath(string archive) => NetdiskNativeDownload.ChunksPath(archive);

    internal static string DeterministicCacheDir(string root, string shareKey, string fileName, long expectedSize) =>
        NetdiskNativeDownload.DeterministicCacheDir(root, "quark", shareKey, fileName, expectedSize);

    internal static void ResetHostThrottle(string? authority = null) =>
        NetdiskNativeDownload.ResetHostThrottle(authority);

    internal static int GetHostEffectiveLimit(string url, int maxConcurrency) =>
        NetdiskNativeDownload.GetHostEffectiveLimit(url, maxConcurrency);

    internal static ModLoader.LoaderCombo<string> Create(
        string name,
        string archive,
        QuarkOwnedDownload owned,
        Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync = null) =>
        CreateWithOptions(name, archive, owned, refreshAsync, TransferOptions.Default);

    internal static ModLoader.LoaderCombo<string> CreateWithOptions(
        string name,
        string archive,
        QuarkOwnedDownload owned,
        Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync = null,
        TransferOptions? options = null)
    {
        var resolved = ToResolved(owned);
        Func<CancellationToken, Task<NetdiskResolvedDownload>>? wrappedRefresh = refreshAsync is null
            ? null
            : async ct => ToResolved(await refreshAsync(ct).ConfigureAwait(false));
        return NetdiskNativeDownload.CreateWithOptions(
            name,
            archive,
            resolved,
            wrappedRefresh,
            (options ?? TransferOptions.Default).ToNetdiskOptions(),
            url => QuarkOpenClient.IsDownloadUrlExpiringSoon(url));
    }

    internal static Task WaitAsync(ModLoader.LoaderCombo<string> task, CancellationToken token) =>
        NetdiskNativeDownload.WaitAsync(task, token);

    private static NetdiskResolvedDownload ToResolved(QuarkOwnedDownload owned) =>
        new(
            NetdiskProviderKind.Quark,
            owned.Download.Url,
            owned.Download.FileName,
            owned.ExpectedSize,
            owned.Download.Headers,
            expectedMd5: null,
            savedToDrive: owned.SavedToDrive,
            reusedExisting: owned.ReusedExisting,
            cleanupToken: owned.OwnedFid,
            refreshToken: owned.OwnedFid,
            profile: "quark");
}
