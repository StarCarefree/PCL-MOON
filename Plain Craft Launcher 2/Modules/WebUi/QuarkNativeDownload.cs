using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PCL.Core.Minecraft.Launcher;
using PCL.Network;
using PCL.Network.Loaders;

namespace PCL;

internal static class QuarkNativeDownload
{
    private const int MaxUrlRefreshes = 3;
    private const int BufferSize = 81920;
    private const int LegacyChunkSize = 4 * 1024 * 1024;
    private const int LegacyChunksHeaderSize = 16;
    private const int SegmentFileHeaderSize = 24;
    private const int SegmentRecordSize = 24;
    private const int SegmentFileVersion = 2;
    private const uint FsctlSetSparse = 0x000900C4;

    private static readonly byte[] SegmentFileMagic = "QSEG"u8.ToArray();
    private static readonly ConcurrentDictionary<string, HostThrottleState> HostThrottles = new(StringComparer.OrdinalIgnoreCase);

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
    }

    internal static string PartPath(string archive) => archive + ".part";
    internal static string ChunksPath(string archive) => archive + ".chunks";

    internal static string DeterministicCacheDir(string root, string shareKey, string fileName, long expectedSize)
    {
        var raw = $"{shareKey}|{fileName}|{expectedSize}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..24];
        return Path.Combine(root, "quark", hash);
    }

    internal static void ResetHostThrottle(string? authority = null)
    {
        if (string.IsNullOrEmpty(authority))
        {
            HostThrottles.Clear();
            return;
        }
        HostThrottles.TryRemove(authority, out _);
    }

    internal static int GetHostEffectiveLimit(string url, int maxConcurrency)
    {
        var key = HostKey(url);
        return HostThrottles.TryGetValue(key, out var state)
            ? state.GetEffectiveLimit(maxConcurrency)
            : maxConcurrency;
    }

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
        if (owned.ExpectedSize <= 0) throw new InvalidDataException("无法确认夸克目标文件大小，已停止下载。");
        var file = new DownloadFile([owned.Download.Url], archive,
            new ModBase.FileChecker(minSize: 1, actualSize: owned.ExpectedSize, canUseExistsFile: false),
            requestHeaders: owned.Download.Headers);
        return new QuarkTask("下载夸克整合包：" + name, file, owned, refreshAsync, options ?? TransferOptions.Default);
    }

    internal static async Task WaitAsync(ModLoader.LoaderCombo<string> task, CancellationToken token)
    {
        using var registration = token.Register(task.Abort);
        try
        {
            while (task.State == ModBase.LoadState.Loading && task is not QuarkTask { CancellationRequested: true })
                await Task.Delay(50, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (task.State == ModBase.LoadState.Aborted || task is QuarkTask { CancellationRequested: true })
                throw new OperationCanceledException("夸克下载已取消。", token);
            if (task.State != ModBase.LoadState.Finished)
            {
                var err = task.GetLoaderList().OfType<LoaderDownload>().Select(l => l.Error).FirstOrDefault(e => e is not null)
                    ?? task.Error?.InnerException
                    ?? task.Error;
                if (err is QuarkOpenException or HttpRequestException or IOException or InvalidDataException)
                    throw err;
                throw new QuarkOpenException("夸克文件下载失败。请重新获取下载地址后重试。");
            }
        }
        finally
        {
            if (task.State == ModBase.LoadState.Loading) task.Abort();
            await Task.WhenAll(task.GetLoaderList().OfType<LoaderDownload>().Select(GetCompletionAsync)).ConfigureAwait(false);
        }
    }

    private static Task GetCompletionAsync(LoaderDownload loader) =>
        loader is QuarkLoaderDownload quark ? quark.IoCompletion : loader.Completion;

    private static string HostKey(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Authority : url;

    private static HostThrottleState GetHostThrottle(string url) =>
        HostThrottles.GetOrAdd(HostKey(url), static _ => new HostThrottleState());

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    private static void TryEnableSparseFile(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            // DeviceIoControl 传入空 OVERLAPPED 需使用同步句柄，避免在异步句柄上触发未定义行为
            using var syncHandle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, FileOptions.None);
            DeviceIoControl(syncHandle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch
        {
            // 不支持稀疏文件的文件系统或虚拟盘静默回退
        }
    }

    // 防止延迟到达的 Finished 覆盖取消状态，或已取消任务启动后续 IO
    private sealed class DownloadGate
    {
        internal readonly object Sync = new();
        internal volatile bool Cancelled;
    }

    private sealed class HostThrottleState
    {
        private readonly Lock _sync = new();
        private readonly Queue<TaskCompletionSource<bool>> _waiters = new();
        private int _inFlight;
        private int _effectiveLimit;
        private int _consecutiveThrottles;
        private int _stableSuccesses;
        private long _cooldownUntilTick;
        private long _lastThrottleTick;
        private long _lastRecoveryTick;

        internal int GetEffectiveLimit(int maxConcurrency)
        {
            lock (_sync)
            {
                return _effectiveLimit == 0
                    ? maxConcurrency
                    : Math.Clamp(_effectiveLimit, 1, Math.Max(1, maxConcurrency));
            }
        }

        internal async Task<SlotLease> AcquireSlotAsync(int maxConcurrency, int workerId, double backoffScale, CancellationToken ct)
        {
            var scale = Math.Clamp(backoffScale, 0.01, 10.0);
            var acquired = false;
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    long waitMs;
                    TaskCompletionSource<bool>? waiter = null;

                    lock (_sync)
                    {
                        var now = Environment.TickCount64;
                        waitMs = _cooldownUntilTick - now;
                        if (waitMs <= 0)
                        {
                            var limit = _effectiveLimit == 0
                                ? maxConcurrency
                                : Math.Min(_effectiveLimit, maxConcurrency);
                            limit = Math.Max(1, limit);
                            if (_inFlight < limit)
                            {
                                _inFlight++;
                                acquired = true;
                                if (_inFlight < limit && _waiters.Count > 0)
                                    WakeWaitersLocked(limit - _inFlight);
                                return new SlotLease(this);
                            }
                            waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            _waiters.Enqueue(waiter);
                        }
                    }

                    if (waitMs > 0)
                    {
                        var staggerStep = Math.Max(5, (int)Math.Round(25 * scale));
                        var jitter = ((workerId & 15) * staggerStep) + Random.Shared.Next(0, staggerStep);
                        await Task.Delay(TimeSpan.FromMilliseconds(waitMs + jitter), ct).ConfigureAwait(false);
                        continue;
                    }

                    using (ct.Register(static s => ((TaskCompletionSource<bool>)s!).TrySetCanceled(), waiter!))
                        await waiter!.Task.ConfigureAwait(false);
                }
            }
            finally
            {
                // 任意取消/退出路径未持有槽位时接力唤醒 _waiters，防止跨任务在冷却期取消导致同主机排队任务饿死
                if (!acquired)
                {
                    lock (_sync)
                    {
                        if (_waiters.Count > 0)
                            WakeWaitersLocked(1);
                    }
                }
            }
        }

        internal TimeSpan RecordThrottle(int maxConcurrency, int minThrottleConcurrency, TimeSpan? retryAfter, double backoffScale)
        {
            var scale = Math.Clamp(backoffScale, 0.01, 10.0);
            var headerMs = retryAfter is { } ra
                ? Math.Clamp((long)Math.Ceiling(ra.TotalMilliseconds), 0L, 120_000L)
                : 0L;

            lock (_sync)
            {
                var now = Environment.TickCount64;
                // 合并同一波次并发 429/503，防止单轮抖动直接把并发窗口连续折半到底
                var waveWindowMs = Math.Max(100L, (long)Math.Round(500 * scale));
                if (now >= _cooldownUntilTick && (now - _lastThrottleTick) >= waveWindowMs)
                {
                    _consecutiveThrottles = Math.Min(_consecutiveThrottles + 1, 6);
                    var current = _effectiveLimit == 0 ? maxConcurrency : Math.Min(_effectiveLimit, maxConcurrency);
                    var floor = Math.Clamp(minThrottleConcurrency, 1, Math.Max(1, maxConcurrency));
                    _effectiveLimit = Math.Max(floor, current / 2);
                    _stableSuccesses = 0;
                    _lastThrottleTick = now;
                }

                var baseStepMs = _consecutiveThrottles switch
                {
                    <= 1 => 2000L,
                    2 => 5000L,
                    _ => 10000L
                };
                var stepMs = Math.Max(50L, (long)Math.Round(baseStepMs * scale));
                var cooldownMs = Math.Max(stepMs, headerMs);
                var candidateUntil = now + cooldownMs;
                if (candidateUntil > _cooldownUntilTick)
                    _cooldownUntilTick = candidateUntil;

                return TimeSpan.FromMilliseconds(Math.Max(0, _cooldownUntilTick - now));
            }
        }

        internal void RecordSuccess(int maxConcurrency, double backoffScale)
        {
            var scale = Math.Clamp(backoffScale, 0.01, 10.0);
            var recoveryIntervalMs = Math.Max(200L, (long)Math.Round(5000 * scale));

            lock (_sync)
            {
                var now = Environment.TickCount64;
                if (now < _cooldownUntilTick) return;

                _stableSuccesses++;
                if (_effectiveLimit == 0)
                {
                    if (_consecutiveThrottles > 0 && now - _lastThrottleTick >= recoveryIntervalMs)
                        _consecutiveThrottles = Math.Max(0, _consecutiveThrottles - 1);
                    return;
                }

                var anchor = Math.Max(_cooldownUntilTick, _lastRecoveryTick);
                var needed = Math.Max(4, _effectiveLimit / 2);
                if (_stableSuccesses >= needed && now - anchor >= recoveryIntervalMs)
                {
                    var step = Math.Max(2, _effectiveLimit / 4);
                    var next = Math.Min(maxConcurrency, _effectiveLimit + step);
                    var delta = next - _effectiveLimit;
                    _effectiveLimit = next >= maxConcurrency ? 0 : next;
                    _stableSuccesses = 0;
                    _lastRecoveryTick = now;
                    if (_effectiveLimit == 0) _consecutiveThrottles = 0;
                    if (delta > 0) WakeWaitersLocked(delta);
                }
            }
        }

        private void ReleaseSlot()
        {
            lock (_sync)
            {
                _inFlight = Math.Max(0, _inFlight - 1);
                WakeWaitersLocked(1);
            }
        }

        private void WakeWaitersLocked(int count)
        {
            while (count > 0 && _waiters.Count > 0)
            {
                var next = _waiters.Dequeue();
                if (next.TrySetResult(true))
                    count--;
            }
        }

        internal struct SlotLease(HostThrottleState owner) : IDisposable
        {
            private HostThrottleState? _owner = owner;

            public void Dispose()
            {
                var o = Interlocked.Exchange(ref _owner, null);
                o?.ReleaseSlot();
            }
        }
    }

    private sealed class SegmentState
    {
        private const int BucketCount = 10;
        private const int BucketMs = 100;

        internal long Start;
        internal long End;
        internal long Downloaded;
        internal long Reserved;
        internal bool Active;
        internal bool InFlight;
        internal bool Failed;
        internal long ActiveSinceTick;

        private readonly long[] _buckets = new long[BucketCount];
        private long _headBucketIndex;

        internal SegmentState(long start, long end, long downloaded = 0)
        {
            Start = start;
            End = end;
            Downloaded = downloaded;
            Reserved = downloaded;
        }

        internal long Length => End - Start + 1;
        internal bool IsComplete => Downloaded >= Length;
        internal long Remaining => Math.Max(0, Length - Downloaded);

        internal void ResetSpeedWindowLocked(long nowTick)
        {
            Array.Clear(_buckets);
            _headBucketIndex = nowTick / BucketMs;
        }

        internal void RecordBytesLocked(int bytes, long nowTick)
        {
            AdvanceBucketsLocked(nowTick);
            _buckets[(int)((ulong)_headBucketIndex % BucketCount)] += bytes;
        }

        internal double EstimateBytesPerSecondLocked(long nowTick)
        {
            AdvanceBucketsLocked(nowTick);
            long sum = 0;
            for (var i = 0; i < BucketCount; i++)
                sum += _buckets[i];
            var windowStart = Math.Max(ActiveSinceTick, nowTick - (BucketCount * BucketMs));
            var elapsedMs = Math.Max(1L, nowTick - windowStart);
            return sum * 1000.0 / elapsedMs;
        }

        private void AdvanceBucketsLocked(long nowTick)
        {
            var target = nowTick / BucketMs;
            if (target <= _headBucketIndex) return;
            var diff = target - _headBucketIndex;
            if (diff >= BucketCount)
            {
                Array.Clear(_buckets);
                _headBucketIndex = target;
                return;
            }
            for (var i = 1; i <= diff; i++)
                _buckets[(int)((ulong)(_headBucketIndex + i) % BucketCount)] = 0;
            _headBucketIndex = target;
        }
    }

    private readonly record struct SegmentSnapshot(long Start, long End, long Downloaded);

    private sealed class QuarkTask : ModLoader.LoaderCombo<string>
    {
        private readonly DownloadGate _gate;
        internal bool CancellationRequested => _gate.Cancelled;

        internal QuarkTask(
            string name,
            DownloadFile file,
            QuarkOwnedDownload owned,
            Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync,
            TransferOptions options)
            : this(name, file, owned, refreshAsync, options, new DownloadGate()) { }

        private QuarkTask(
            string name,
            DownloadFile file,
            QuarkOwnedDownload owned,
            Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync,
            TransferOptions options,
            DownloadGate gate)
            : base(name, [new QuarkLoaderDownload(file, owned, refreshAsync, options, gate) { block = true, ProgressWeight = 1 }]) =>
            _gate = gate;

        public override void Start(object input = null!, bool isForceRestart = false)
        {
            lock (_gate.Sync)
            {
                if (_gate.Cancelled) return;
                base.Start(input, isForceRestart);
            }
        }

        public override void Abort()
        {
            lock (_gate.Sync)
            {
                if (State == ModBase.LoadState.Failed) return;
                _gate.Cancelled = true;
                base.Abort();
            }
        }
    }

    private sealed class QuarkLoaderDownload(
        DownloadFile file,
        QuarkOwnedDownload initialOwned,
        Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync,
        TransferOptions options,
        DownloadGate gate) : LoaderDownload("下载整合包文件", [file])
    {
        private static readonly HttpClient PrivateClient = new(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            MaxConnectionsPerServer = 256,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private CancellationTokenSource? _cts;
        private readonly TaskCompletionSource _ioCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task IoCompletion => _ioCompletion.Task;

        public override void Start(object input = null!, bool isForceRestart = false)
        {
            CancellationToken token;
            lock (gate.Sync)
            {
                if (gate.Cancelled)
                {
                    _ioCompletion.TrySetResult();
                    return;
                }
                lock (lockState)
                {
                    if (State == ModBase.LoadState.Loading) return;
                    State = ModBase.LoadState.Loading;
                }
                ModNet.NetManager.Start(this);
                _cts = new CancellationTokenSource();
                token = _cts.Token;
            }
            _ = Task.Run(() => RunAsync(token), CancellationToken.None);
        }

        public override void Abort()
        {
            lock (gate.Sync)
            {
                if (State >= ModBase.LoadState.Finished) return;
                gate.Cancelled = true;
                if (_cts is null) _ioCompletion.TrySetResult();
                else _cts.Cancel();
                base.Abort();
            }
            ModNet.NetManager.Finish(this);
        }

        private sealed class RangeNotSupportedException : Exception;

        private sealed class UrlState(
            string initialUrl,
            Dictionary<string, string> initialHeaders,
            Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync)
        {
            private readonly SemaphoreSlim _refreshLock = new(1, 1);
            private string _url = initialUrl;
            private Dictionary<string, string> _headers = initialHeaders;
            private int _version;
            private int _refreshes;

            internal bool CanRefresh => refreshAsync is not null;

            internal (string Url, Dictionary<string, string> Headers, int Version) Snapshot()
            {
                lock (this) return (_url, _headers, _version);
            }

            internal async Task<(string Url, Dictionary<string, string> Headers, int Version)> RefreshIfNeededAsync(
                int seenVersion, CancellationToken token, bool force)
            {
                if (refreshAsync is null)
                    throw RedactError("夸克下载地址已失效或无权访问。", HttpStatusCode.Forbidden);

                await _refreshLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var current = Snapshot();
                    if (current.Version != seenVersion)
                        return current;
                    if (!force && !QuarkOpenClient.IsDownloadUrlExpiringSoon(current.Url))
                        return current;
                    if (_refreshes >= MaxUrlRefreshes)
                        throw RedactError("夸克下载地址刷新次数已达上限，请重试。", HttpStatusCode.Forbidden);

                    _refreshes++;
                    var refreshed = await refreshAsync(token).ConfigureAwait(false);
                    var nextHeaders = SnapshotHeaders(refreshed.Download.Headers);
                    lock (this)
                    {
                        _url = refreshed.Download.Url;
                        _headers = nextHeaders;
                        _version++;
                        return (_url, _headers, _version);
                    }
                }
                finally
                {
                    _refreshLock.Release();
                }
            }
        }

        private async Task RunAsync(CancellationToken token)
        {
            var archive = file.LocalPath;
            var part = PartPath(archive);
            var chunksFile = ChunksPath(archive);
            var expectedSize = initialOwned.ExpectedSize;
            var urlState = new UrlState(initialOwned.Download.Url, SnapshotHeaders(file.RequestHeaders), refreshAsync);

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
                file.TotalSize = expectedSize;
                file.IsUnknownSize = false;
                file.State = NetState.Connecting;

                if (File.Exists(archive) && new FileInfo(archive).Length == expectedSize)
                {
                    TryDelete(chunksFile);
                    TryDelete(chunksFile + ".tmp");
                    file.DownloadedBytes = expectedSize;
                    file.Speed = 0;
                    file.ActiveThreads = 0;
                    file.State = NetState.Finished;
                    OnFinish();
                    return;
                }

                var hasLegacySinglePart = File.Exists(part) && !File.Exists(chunksFile);
                if (expectedSize >= options.ChunkedThreshold && !hasLegacySinglePart)
                {
                    try
                    {
                        await DownloadChunkedAsync(archive, part, chunksFile, expectedSize, urlState, token).ConfigureAwait(false);
                        return;
                    }
                    catch (RangeNotSupportedException)
                    {
                        TryDelete(chunksFile);
                        TryDelete(chunksFile + ".tmp");
                        TryDelete(part);
                    }
                }

                await DownloadSequentialAsync(archive, part, chunksFile, expectedSize, urlState, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                file.State = NetState.Interrupted;
                file.Speed = 0;
                file.ActiveThreads = 0;
                lock (gate.Sync)
                {
                    gate.Cancelled = true;
                    base.Abort();
                }
                ModNet.NetManager.Finish(this);
            }
            catch (Exception ex)
            {
                file.State = NetState.Interrupted;
                file.Speed = 0;
                file.ActiveThreads = 0;
                file.AddError(ex);
                OnFail([ex]);
            }
            finally
            {
                ModNet.NetManager.Finish(this);
                file.ActiveThreads = 0;
                file.Speed = 0;
                _cts?.Dispose();
                _cts = null;
                _ioCompletion.TrySetResult();
            }
        }

        private async Task DownloadChunkedAsync(
            string archive,
            string part,
            string chunksFile,
            long expectedSize,
            UrlState urlState,
            CancellationToken token)
        {
            var maxConcurrency = Math.Max(1, options.MaxConcurrency);
            var minSeg = Math.Max(1L, options.MinInitialSegmentSize);
            var initialWorkerCount = Math.Clamp((int)Math.Min(int.MaxValue, (expectedSize + minSeg - 1) / minSeg), 1, maxConcurrency);
            initialWorkerCount = (int)Math.Min(initialWorkerCount, expectedSize);

            var segments = LoadOrCreateSegments(part, chunksFile, expectedSize, initialWorkerCount, out var needsPreallocate);
            var initialDownloaded = 0L;
            var allAlreadyDone = true;
            for (var i = 0; i < segments.Count; i++)
            {
                initialDownloaded += segments[i].Downloaded;
                if (!segments[i].IsComplete) allAlreadyDone = false;
            }

            if (allAlreadyDone && File.Exists(part) && new FileInfo(part).Length == expectedSize)
            {
                File.Move(part, archive, overwrite: true);
                TryDelete(chunksFile);
                TryDelete(chunksFile + ".tmp");
                file.DownloadedBytes = expectedSize;
                file.Speed = 0;
                file.ActiveThreads = 0;
                file.State = NetState.Finished;
                OnFinish();
                return;
            }

            if (needsPreallocate || !File.Exists(part))
                TryEnableSparseFile(part);

            var segLock = new Lock();
            var checkpointIoLock = new Lock();
            var speedLock = new Lock();
            var windowStart = Environment.TickCount64;
            var windowBytes = 0L;
            var totalDownloaded = initialDownloaded;
            var lastCheckpointTick = Environment.TickCount64;
            var lastCheckpointBytes = initialDownloaded;
            var activeConnections = 0;
            var rangeUnsupported = 0;
            var cleanupOnError = 0;
            Exception? fatalError = null;
            var wakeup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var workerCount = Math.Clamp(Math.Max(initialWorkerCount, segments.Count), 1, maxConcurrency);
            var minSplitHalf = Math.Max(1L, options.MinSplitHalfSize);
            var warmupMs = Math.Max(0L, (long)options.StealWarmup.TotalMilliseconds);
            var tailTargetSec = Math.Max(0.05, options.TailTargetTime.TotalSeconds);
            var checkpointIntervalMs = Math.Max(50L, (long)options.CheckpointInterval.TotalMilliseconds);
            var backoffScale = Math.Clamp(options.BackoffScale, 0.01, 10.0);

            void PulseWakeupLocked()
            {
                var prev = wakeup;
                wakeup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                prev.TrySetResult();
            }

            SegmentSnapshot[] SnapshotSegments()
            {
                lock (segLock)
                {
                    var snap = new SegmentSnapshot[segments.Count];
                    for (var i = 0; i < segments.Count; i++)
                    {
                        var s = segments[i];
                        snap[i] = new SegmentSnapshot(s.Start, s.End, s.Downloaded);
                    }
                    return snap;
                }
            }

            void FlushCheckpoint(bool force)
            {
                var now = Environment.TickCount64;
                var currentBytes = Volatile.Read(ref totalDownloaded);
                if (!force)
                {
                    if (now - Volatile.Read(ref lastCheckpointTick) < checkpointIntervalMs) return;
                    if (currentBytes == Volatile.Read(ref lastCheckpointBytes)) return;
                }
                var snap = SnapshotSegments();
                lock (checkpointIoLock)
                {
                    var lockNow = Environment.TickCount64;
                    if (!force && (lockNow - lastCheckpointTick < checkpointIntervalMs || currentBytes == lastCheckpointBytes))
                        return;
                    try
                    {
                        SaveSegmentsV2(chunksFile, expectedSize, snap);
                        Volatile.Write(ref lastCheckpointTick, Environment.TickCount64);
                        Volatile.Write(ref lastCheckpointBytes, currentBytes);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            void RecordBytes(int count)
            {
                var total = Interlocked.Add(ref totalDownloaded, count);
                file.DownloadedBytes = total;
                DownloadResourceManager.RecordDownloadedBytes(count);
                lock (speedLock)
                {
                    windowBytes += count;
                    var elapsed = Environment.TickCount64 - windowStart;
                    if (elapsed >= 200 || (file.Speed == 0 && elapsed >= 50))
                    {
                        file.Speed = windowBytes * 1000 / Math.Max(1, elapsed);
                        windowStart = Environment.TickCount64;
                        windowBytes = 0;
                    }
                }
                FlushCheckpoint(force: false);
            }

            bool TryAcquireOrStealSegment(out SegmentState? acquired, out Task? waitTask, out int waitMs)
            {
                lock (segLock)
                {
                    var now = Environment.TickCount64;
                    SegmentState? bestPending = null;
                    for (var i = 0; i < segments.Count; i++)
                    {
                        var s = segments[i];
                        if (!s.Active && !s.Failed && !s.IsComplete)
                        {
                            if (bestPending is null || s.Remaining > bestPending.Remaining)
                                bestPending = s;
                        }
                    }

                    if (bestPending is not null)
                    {
                        bestPending.Active = true;
                        bestPending.ActiveSinceTick = now;
                        bestPending.ResetSpeedWindowLocked(now);
                        acquired = bestPending;
                        waitTask = null;
                        waitMs = 0;
                        return true;
                    }

                    var allDone = true;
                    var hasPotentiallyStealable = false;
                    var soonestWarmupWait = 200;
                    var minDoubleHalf = minSplitHalf * 2;
                    SegmentState? victim = null;
                    var victimIndex = -1;
                    long victimStealable = 0;

                    for (var i = 0; i < segments.Count; i++)
                    {
                        var s = segments[i];
                        if (s.IsComplete) continue;
                        allDone = false;
                        if (!s.Active || s.Failed) continue;

                        var floorOffset = s.Start + s.Reserved;
                        var stealable = s.End - floorOffset + 1;
                        if (stealable < minDoubleHalf) continue;

                        hasPotentiallyStealable = true;
                        var eligible = stealable > options.StealRemainingThreshold;
                        if (!eligible && s.InFlight)
                        {
                            var activeMs = now - s.ActiveSinceTick;
                            if (activeMs < warmupMs)
                            {
                                soonestWarmupWait = Math.Min(soonestWarmupWait, (int)(warmupMs - activeMs));
                            }
                            else
                            {
                                var bps = s.EstimateBytesPerSecondLocked(now);
                                eligible = bps <= 0.0 || (stealable / bps) > tailTargetSec;
                            }
                        }

                        if (eligible && stealable > victimStealable)
                        {
                            victim = s;
                            victimIndex = i;
                            victimStealable = stealable;
                        }
                    }

                    if (victim is not null)
                    {
                        var floorOffset = victim.Start + victim.Reserved;
                        var keep = victimStealable / 2;
                        var newEnd = floorOffset + keep - 1;
                        var stealStart = newEnd + 1;
                        var oldEnd = victim.End;

                        // 收缩前已通过 Reserved 锁定在途写入上界，确保旧 worker 不会越界覆盖被抢区间
                        victim.End = newEnd;
                        var stolen = new SegmentState(stealStart, oldEnd)
                        {
                            Active = true,
                            ActiveSinceTick = now
                        };
                        stolen.ResetSpeedWindowLocked(now);
                        segments.Insert(victimIndex + 1, stolen);

                        acquired = stolen;
                        waitTask = null;
                        waitMs = 0;
                        return true;
                    }

                    acquired = null;
                    if (allDone || !hasPotentiallyStealable)
                    {
                        waitTask = null;
                        waitMs = -1;
                        return false;
                    }

                    waitTask = wakeup.Task;
                    waitMs = Math.Clamp(soonestWarmupWait, 40, 200);
                    return false;
                }
            }

            void RecordFatal(Exception ex, bool cleanup)
            {
                if (cleanup) Interlocked.Exchange(ref cleanupOnError, 1);
                Interlocked.CompareExchange(ref fatalError, ex, null);
            }

            SafeFileHandle? handle = File.OpenHandle(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, FileOptions.Asynchronous);
            try
            {
                if (needsPreallocate || RandomAccess.GetLength(handle) != expectedSize)
                    RandomAccess.SetLength(handle, expectedSize);
                SaveSegmentsV2(chunksFile, expectedSize, SnapshotSegments());

                file.DownloadedBytes = totalDownloaded;
                file.State = NetState.Connecting;

                using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(token);

                async Task DownloadSegmentAsync(SegmentState seg, int workerId)
                {
                    var transientRetries = 0;
                    var rateLimitRetries = 0;
                    var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                    try
                    {
                        while (true)
                        {
                            chunkCts.Token.ThrowIfCancellationRequested();

                            long reqStart;
                            long reqEnd;
                            lock (segLock)
                            {
                                if (seg.IsComplete) return;
                                reqStart = seg.Start + seg.Downloaded;
                                reqEnd = seg.End;
                            }

                            var snap = urlState.Snapshot();
                            if (urlState.CanRefresh && QuarkOpenClient.IsDownloadUrlExpiringSoon(snap.Url))
                                snap = await urlState.RefreshIfNeededAsync(snap.Version, chunkCts.Token, force: false).ConfigureAwait(false);

                            var hostThrottle = GetHostThrottle(snap.Url);
                            long receivedThisAttempt = 0;
                            var shouldRetryWithBackoff = false;
                            var hitRateLimit = false;

                            using (await hostThrottle.AcquireSlotAsync(maxConcurrency, workerId, backoffScale, chunkCts.Token).ConfigureAwait(false))
                            {
                                lock (segLock)
                                {
                                    if (seg.IsComplete) return;
                                    reqStart = seg.Start + seg.Downloaded;
                                    reqEnd = seg.End;
                                    var now = Environment.TickCount64;
                                    seg.InFlight = true;
                                    seg.ActiveSinceTick = now;
                                    seg.ResetSpeedWindowLocked(now);
                                }

                                using var request = CreateRequest(snap.Url, snap.Headers, new RangeHeaderValue(reqStart, reqEnd));
                                DownloadResourceManager.IncrementActiveConnection();
                                file.ActiveThreads = Interlocked.Increment(ref activeConnections);
                                try
                                {
                                    HttpResponseMessage? response = null;
                                    try
                                    {
                                        var sendTimeout = TimeSpan.FromMilliseconds(Math.Max(3000, options.ReadTimeout.TotalMilliseconds));
                                        using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(chunkCts.Token);
                                        sendCts.CancelAfter(sendTimeout);
                                        response = await PrivateClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, sendCts.Token).ConfigureAwait(false);
                                    }
                                    catch (OperationCanceledException) when (chunkCts.Token.IsCancellationRequested) { throw; }
                                    catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                                    {
                                        shouldRetryWithBackoff = true;
                                    }

                                    if (response is not null)
                                    using (response)
                                    {
                                        var status = (int)response.StatusCode;
                                        if (status is >= 300 and < 400)
                                        {
                                            var err = RedactError($"夸克下载链接发生重定向（HTTP {status}），已拒绝跟随以保护授权信息。", response.StatusCode);
                                            RecordFatal(err, cleanup: true);
                                            chunkCts.Cancel();
                                            throw err;
                                        }
                                        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
                                        {
                                            var err = RedactError("夸克 CDN 拒绝了本次请求（HTTP 412）。", HttpStatusCode.PreconditionFailed);
                                            RecordFatal(err, cleanup: true);
                                            chunkCts.Cancel();
                                            throw err;
                                        }
                                        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
                                        {
                                            if (urlState.CanRefresh)
                                            {
                                                await urlState.RefreshIfNeededAsync(snap.Version, chunkCts.Token, force: true).ConfigureAwait(false);
                                                continue;
                                            }
                                            var err = RedactError($"夸克下载地址已失效或无权访问（HTTP {status}）。", response.StatusCode);
                                            RecordFatal(err, cleanup: false);
                                            chunkCts.Cancel();
                                            throw err;
                                        }
                                        if (response.StatusCode == HttpStatusCode.OK)
                                        {
                                            Interlocked.Exchange(ref rangeUnsupported, 1);
                                            chunkCts.Cancel();
                                            throw new RangeNotSupportedException();
                                        }
                                        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                                        {
                                            var retryAfter = ParseRetryAfter(response);
                                            hostThrottle.RecordThrottle(maxConcurrency, options.MinThrottleConcurrency, retryAfter, backoffScale);
                                            hitRateLimit = true;
                                        }
                                        else if (response.StatusCode != HttpStatusCode.PartialContent)
                                        {
                                            if (status >= 500)
                                            {
                                                shouldRetryWithBackoff = true;
                                            }
                                            else
                                            {
                                                var err = RedactError($"夸克分片下载失败（HTTP {status}）。", response.StatusCode);
                                                RecordFatal(err, cleanup: response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable);
                                                chunkCts.Cancel();
                                                throw err;
                                            }
                                        }
                                        else
                                        {
                                            var contentRange = response.Content.Headers.ContentRange;
                                            if (contentRange?.From is not null && contentRange.From.Value != reqStart)
                                            {
                                                var err = new IOException("夸克分片偏移不一致，已停止下载。");
                                                RecordFatal(err, cleanup: false);
                                                chunkCts.Cancel();
                                                throw err;
                                            }
                                            if (contentRange?.Length is not null && contentRange.Length.Value != expectedSize)
                                            {
                                                var err = new IOException("下载文件大小与预期不符，已放弃安装。");
                                                RecordFatal(err, cleanup: true);
                                                chunkCts.Cancel();
                                                throw err;
                                            }

                                            file.State = NetState.Downloading;
                                            await using var remote = await response.Content.ReadAsStreamAsync(chunkCts.Token).ConfigureAwait(false);
                                            var readTimeoutCts = new CancellationTokenSource();
                                            CancellationTokenRegistration parentReg = chunkCts.Token.UnsafeRegister(
                                                static s => ((CancellationTokenSource)s!).Cancel(), readTimeoutCts);
                                            try
                                            {
                                                while (true)
                                                {
                                                    int toRead;
                                                    lock (segLock)
                                                    {
                                                        var remain = seg.End - (seg.Start + seg.Downloaded) + 1;
                                                        if (remain <= 0) break;
                                                        toRead = (int)Math.Min(buffer.Length, remain);
                                                    }

                                                    int read;
                                                    readTimeoutCts.CancelAfter(options.ReadTimeout);
                                                    try
                                                    {
                                                        read = await remote.ReadAsync(buffer.AsMemory(0, toRead), readTimeoutCts.Token).ConfigureAwait(false);
                                                    }
                                                    catch (OperationCanceledException) when (chunkCts.Token.IsCancellationRequested) { throw; }
                                                    catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
                                                    {
                                                        break;
                                                    }
                                                    finally
                                                    {
                                                        readTimeoutCts.CancelAfter(Timeout.InfiniteTimeSpan);
                                                    }

                                                    if (read == 0) break;

                                                    long writeOffset;
                                                    int toWrite;
                                                    lock (segLock)
                                                    {
                                                        writeOffset = seg.Start + seg.Downloaded;
                                                        var allowed = seg.End - writeOffset + 1;
                                                        toWrite = (int)Math.Min(read, Math.Max(0, allowed));
                                                        if (toWrite <= 0) break;
                                                        seg.Reserved = seg.Downloaded + toWrite;
                                                    }

                                                    try
                                                    {
                                                        await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, toWrite), writeOffset, chunkCts.Token).ConfigureAwait(false);
                                                    }
                                                    catch
                                                    {
                                                        lock (segLock) seg.Reserved = seg.Downloaded;
                                                        throw;
                                                    }

                                                    bool segComplete;
                                                    lock (segLock)
                                                    {
                                                        seg.Downloaded += toWrite;
                                                        seg.RecordBytesLocked(toWrite, Environment.TickCount64);
                                                        segComplete = seg.IsComplete;
                                                    }

                                                    receivedThisAttempt += toWrite;
                                                    RecordBytes(toWrite);
                                                    await DownloadResourceManager.ThrottleAsync(toWrite, chunkCts.Token).ConfigureAwait(false);

                                                    if (segComplete || toWrite < read) break;

                                                    // 若超时计时器在 ReadAsync 刚返回时触发，换新 CTS 防止后续读取立即被取消
                                                    if (readTimeoutCts.IsCancellationRequested && !chunkCts.Token.IsCancellationRequested)
                                                    {
                                                        parentReg.Dispose();
                                                        readTimeoutCts.Dispose();
                                                        readTimeoutCts = new CancellationTokenSource();
                                                        parentReg = chunkCts.Token.UnsafeRegister(
                                                            static s => ((CancellationTokenSource)s!).Cancel(), readTimeoutCts);
                                                    }
                                                }
                                            }
                                            finally
                                            {
                                                parentReg.Dispose();
                                                readTimeoutCts.Dispose();
                                            }

                                            if (receivedThisAttempt > 0)
                                                hostThrottle.RecordSuccess(maxConcurrency, backoffScale);
                                        }
                                    }
                                }
                                finally
                                {
                                    lock (segLock) seg.InFlight = false;
                                    file.ActiveThreads = Math.Max(0, Interlocked.Decrement(ref activeConnections));
                                    DownloadResourceManager.ReleaseConnection();
                                }
                            }

                            lock (segLock)
                            {
                                if (seg.IsComplete) return;
                            }

                            if (receivedThisAttempt > 0)
                            {
                                transientRetries = 0;
                                rateLimitRetries = 0;
                                continue;
                            }

                            if (hitRateLimit)
                            {
                                if (rateLimitRetries >= options.MaxRateLimitRetries)
                                {
                                    var err = RedactError("夸克 CDN 持续限流，已保留进度供稍后重试。", HttpStatusCode.TooManyRequests);
                                    RecordFatal(err, cleanup: false);
                                    chunkCts.Cancel();
                                    throw err;
                                }
                                rateLimitRetries++;
                                // 冷却由下轮 AcquireSlotAsync 统一等待并附带错峰抖动
                                continue;
                            }

                            if (shouldRetryWithBackoff || receivedThisAttempt == 0)
                            {
                                if (transientRetries >= options.MaxTransientRetries)
                                {
                                    var err = new IOException("夸克分片下载中断，已保留进度供下次续传。");
                                    RecordFatal(err, cleanup: false);
                                    chunkCts.Cancel();
                                    throw err;
                                }
                                transientRetries++;
                                var delayMs = (long)Math.Round(500 * transientRetries * backoffScale);
                                var jitterStep = Math.Max(5, (int)Math.Round(30 * backoffScale));
                                var jitter = ((workerId & 7) * jitterStep) + Random.Shared.Next(0, jitterStep);
                                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(10, delayMs + jitter)), chunkCts.Token).ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }

                async Task RunWorkerAsync(int workerId)
                {
                    while (!chunkCts.Token.IsCancellationRequested)
                    {
                        if (TryAcquireOrStealSegment(out var seg, out var waitTask, out var waitMs))
                        {
                            try
                            {
                                await DownloadSegmentAsync(seg!, workerId).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                lock (segLock)
                                {
                                    seg!.Failed = !seg.IsComplete;
                                    seg.Active = false;
                                    PulseWakeupLocked();
                                }
                                if (ex is not RangeNotSupportedException
                                    && !(ex is OperationCanceledException && chunkCts.Token.IsCancellationRequested))
                                {
                                    RecordFatal(ex, cleanup: false);
                                    chunkCts.Cancel();
                                }
                                throw;
                            }
                            finally
                            {
                                lock (segLock)
                                {
                                    seg!.Active = false;
                                    if (seg.IsComplete) PulseWakeupLocked();
                                }
                            }
                            continue;
                        }

                        if (waitMs < 0) return;

                        try
                        {
                            await waitTask!.WaitAsync(TimeSpan.FromMilliseconds(waitMs), chunkCts.Token).ConfigureAwait(false);
                        }
                        catch (TimeoutException) { }
                    }
                }

                var workers = new Task[workerCount];
                for (var i = 0; i < workerCount; i++)
                {
                    var id = i;
                    workers[i] = Task.Run(() => RunWorkerAsync(id), CancellationToken.None);
                }

                try
                {
                    await Task.WhenAll(workers).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (Volatile.Read(ref rangeUnsupported) == 0
                        && Volatile.Read(ref fatalError) is null
                        && !token.IsCancellationRequested)
                    {
                        RecordFatal(ex, cleanup: false);
                    }
                }
            }
            finally
            {
                handle?.Dispose();
                handle = null;
            }

            if (Volatile.Read(ref rangeUnsupported) == 1)
                throw new RangeNotSupportedException();

            if (Volatile.Read(ref fatalError) is { } err)
            {
                if (Volatile.Read(ref cleanupOnError) == 1)
                {
                    TryDelete(part);
                    TryDelete(chunksFile);
                    TryDelete(chunksFile + ".tmp");
                    TryDelete(archive);
                }
                else
                {
                    FlushCheckpoint(force: true);
                }
                ExceptionDispatchInfo.Capture(err).Throw();
            }

            if (token.IsCancellationRequested)
            {
                FlushCheckpoint(force: true);
                token.ThrowIfCancellationRequested();
            }

            bool allFinished;
            lock (segLock)
            {
                allFinished = segments.All(static s => s.IsComplete);
            }

            if (!allFinished || !File.Exists(part) || new FileInfo(part).Length != expectedSize)
            {
                TryDelete(part);
                TryDelete(chunksFile);
                TryDelete(chunksFile + ".tmp");
                throw new IOException("下载文件大小与预期不符，已放弃安装。");
            }

            File.Move(part, archive, overwrite: true);
            TryDelete(chunksFile);
            TryDelete(chunksFile + ".tmp");
            file.DownloadedBytes = expectedSize;
            file.Speed = 0;
            file.ActiveThreads = 0;
            file.State = NetState.Finished;
            OnFinish();
        }

        private static List<SegmentState> LoadOrCreateSegments(
            string part,
            string chunksFile,
            long expectedSize,
            int initialCount,
            out bool needsPreallocate)
        {
            if (File.Exists(part) && File.Exists(chunksFile))
            {
                try
                {
                    if (new FileInfo(part).Length == expectedSize)
                    {
                        var data = File.ReadAllBytes(chunksFile);
                        if (TryParseSegmentsV2(data, expectedSize, out var v2))
                        {
                            needsPreallocate = false;
                            return v2;
                        }
                        if (TryParseLegacyBitmapV1(data, expectedSize, out var v1))
                        {
                            needsPreallocate = false;
                            return v1;
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            needsPreallocate = true;
            return CreateInitialSegments(expectedSize, initialCount);
        }

        private static List<SegmentState> CreateInitialSegments(long expectedSize, int count)
        {
            var n = (int)Math.Clamp(count, 1, Math.Min(int.MaxValue, expectedSize));
            var baseSize = expectedSize / n;
            var rem = expectedSize % n;
            var list = new List<SegmentState>(n);
            long offset = 0;
            for (var i = 0; i < n; i++)
            {
                var len = baseSize + (i < rem ? 1 : 0);
                list.Add(new SegmentState(offset, offset + len - 1));
                offset += len;
            }
            return list;
        }

        private static bool TryParseSegmentsV2(byte[] data, long expectedSize, out List<SegmentState> segments)
        {
            segments = null!;
            if (data.Length < SegmentFileHeaderSize) return false;
            if (!data.AsSpan(0, 4).SequenceEqual(SegmentFileMagic)) return false;

            var version = BitConverter.ToInt32(data, 4);
            var storedSize = BitConverter.ToInt64(data, 8);
            var count = BitConverter.ToInt32(data, 16);
            var storedChecksum = BitConverter.ToUInt32(data, 20);
            if (version != SegmentFileVersion || storedSize != expectedSize || count <= 0 || count > 4096)
                return false;
            if (data.Length != SegmentFileHeaderSize + count * SegmentRecordSize)
                return false;
            if (ComputeSegmentChecksum(data) != storedChecksum)
                return false;

            var parsed = new List<SegmentState>(count);
            for (var i = 0; i < count; i++)
            {
                var pos = SegmentFileHeaderSize + i * SegmentRecordSize;
                var start = BitConverter.ToInt64(data, pos);
                var end = BitConverter.ToInt64(data, pos + 8);
                var downloaded = BitConverter.ToInt64(data, pos + 16);
                if (start < 0 || end < start || end >= expectedSize) return false;
                var len = end - start + 1;
                if (downloaded < 0 || downloaded > len) return false;
                parsed.Add(new SegmentState(start, end, downloaded));
            }

            parsed.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            if (parsed[0].Start != 0 || parsed[^1].End != expectedSize - 1) return false;
            for (var i = 1; i < parsed.Count; i++)
            {
                if (parsed[i].Start != parsed[i - 1].End + 1) return false;
            }

            segments = parsed;
            return true;
        }

        private static bool TryParseLegacyBitmapV1(byte[] data, long expectedSize, out List<SegmentState> segments)
        {
            segments = null!;
            if (data.Length < LegacyChunksHeaderSize) return false;
            var storedSize = BitConverter.ToInt64(data, 0);
            var storedCount = BitConverter.ToInt32(data, 8);
            var storedChunkSize = BitConverter.ToInt32(data, 12);
            var expectedCount = (int)((expectedSize + LegacyChunkSize - 1) / LegacyChunkSize);
            if (storedSize != expectedSize || storedChunkSize != LegacyChunkSize || storedCount != expectedCount)
                return false;
            if (data.Length != LegacyChunksHeaderSize + expectedCount)
                return false;

            var parsed = new List<SegmentState>(expectedCount);
            for (var i = 0; i < expectedCount; i++)
            {
                var flag = data[LegacyChunksHeaderSize + i];
                if (flag is not (0 or 1)) return false;
                var start = (long)i * LegacyChunkSize;
                var len = Math.Min(LegacyChunkSize, expectedSize - start);
                parsed.Add(new SegmentState(start, start + len - 1, flag == 1 ? len : 0));
            }

            segments = parsed;
            return true;
        }

        private static void SaveSegmentsV2(string chunksFile, long expectedSize, SegmentSnapshot[] segments)
        {
            Array.Sort(segments, static (a, b) => a.Start.CompareTo(b.Start));
            var data = new byte[SegmentFileHeaderSize + segments.Length * SegmentRecordSize];
            SegmentFileMagic.CopyTo(data, 0);
            BitConverter.TryWriteBytes(data.AsSpan(4, 4), SegmentFileVersion);
            BitConverter.TryWriteBytes(data.AsSpan(8, 8), expectedSize);
            BitConverter.TryWriteBytes(data.AsSpan(16, 4), segments.Length);
            for (var i = 0; i < segments.Length; i++)
            {
                var pos = SegmentFileHeaderSize + i * SegmentRecordSize;
                BitConverter.TryWriteBytes(data.AsSpan(pos, 8), segments[i].Start);
                BitConverter.TryWriteBytes(data.AsSpan(pos + 8, 8), segments[i].End);
                BitConverter.TryWriteBytes(data.AsSpan(pos + 16, 8), segments[i].Downloaded);
            }
            BitConverter.TryWriteBytes(data.AsSpan(20, 4), ComputeSegmentChecksum(data));
            var tmp = chunksFile + ".tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, chunksFile, overwrite: true);
        }

        private static uint ComputeSegmentChecksum(byte[] data)
        {
            uint hash = 2166136261;
            for (var i = 0; i < 20; i++)
                hash = (hash ^ data[i]) * 16777619;
            for (var i = SegmentFileHeaderSize; i < data.Length; i++)
                hash = (hash ^ data[i]) * 16777619;
            return hash;
        }

        private async Task DownloadSequentialAsync(
            string archive,
            string part,
            string chunksFile,
            long expectedSize,
            UrlState urlState,
            CancellationToken token)
        {
            var transientRetries = 0;
            var rateLimitRetries = 0;
            var rangeResetUsed = false;
            var backoffScale = Math.Clamp(options.BackoffScale, 0.01, 10.0);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);

            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();

                    var snap = urlState.Snapshot();
                    if (urlState.CanRefresh && QuarkOpenClient.IsDownloadUrlExpiringSoon(snap.Url))
                        snap = await urlState.RefreshIfNeededAsync(snap.Version, token, force: false).ConfigureAwait(false);

                    var existing = File.Exists(part) ? new FileInfo(part).Length : 0;
                    if (existing == expectedSize)
                    {
                        File.Move(part, archive, overwrite: true);
                        TryDelete(chunksFile);
                        TryDelete(chunksFile + ".tmp");
                        file.DownloadedBytes = expectedSize;
                        file.Speed = 0;
                        file.ActiveThreads = 0;
                        file.State = NetState.Finished;
                        OnFinish();
                        return;
                    }
                    if (existing > expectedSize)
                    {
                        TryDelete(part);
                        existing = 0;
                    }

                    file.DownloadedBytes = existing;
                    file.State = NetState.Connecting;

                    var hostThrottle = GetHostThrottle(snap.Url);
                    using (await hostThrottle.AcquireSlotAsync(Math.Max(1, options.MaxConcurrency), 0, backoffScale, token).ConfigureAwait(false))
                    {
                        using var request = CreateRequest(snap.Url, snap.Headers, existing > 0 ? new RangeHeaderValue(existing, null) : null);

                        DownloadResourceManager.IncrementActiveConnection();
                        try
                        {
                            HttpResponseMessage response;
                            try
                            {
                                var sendTimeout = TimeSpan.FromMilliseconds(Math.Max(3000, options.ReadTimeout.TotalMilliseconds));
                                using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                                sendCts.CancelAfter(sendTimeout);
                                response = await PrivateClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, sendCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                            {
                                if (transientRetries >= options.MaxTransientRetries) throw RedactError("夸克下载连接中断。", null);
                                transientRetries++;
                                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(10, (long)Math.Round(500 * transientRetries * backoffScale))), token).ConfigureAwait(false);
                                continue;
                            }

                            using (response)
                            {
                                var status = (int)response.StatusCode;
                                if (status is >= 300 and < 400)
                                {
                                    TryDelete(part);
                                    TryDelete(chunksFile);
                                    TryDelete(chunksFile + ".tmp");
                                    TryDelete(archive);
                                    throw RedactError($"夸克下载链接发生重定向（HTTP {status}），已拒绝跟随以保护授权信息。", response.StatusCode);
                                }
                                if (response.StatusCode == HttpStatusCode.PreconditionFailed)
                                {
                                    TryDelete(part);
                                    TryDelete(chunksFile);
                                    TryDelete(chunksFile + ".tmp");
                                    TryDelete(archive);
                                    throw RedactError("夸克 CDN 拒绝了本次请求（HTTP 412）。", HttpStatusCode.PreconditionFailed);
                                }
                                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
                                {
                                    if (urlState.CanRefresh)
                                    {
                                        await urlState.RefreshIfNeededAsync(snap.Version, token, force: true).ConfigureAwait(false);
                                        continue;
                                    }
                                    throw RedactError($"夸克下载地址已失效或无权访问（HTTP {status}）。", response.StatusCode);
                                }
                                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                                {
                                    TryDelete(part);
                                    if (rangeResetUsed) throw RedactError("夸克断点续传范围无效（HTTP 416）。", response.StatusCode);
                                    rangeResetUsed = true;
                                    continue;
                                }
                                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                                {
                                    hostThrottle.RecordThrottle(Math.Max(1, options.MaxConcurrency), options.MinThrottleConcurrency, ParseRetryAfter(response), backoffScale);
                                    if (rateLimitRetries >= options.MaxRateLimitRetries)
                                        throw RedactError("夸克 CDN 持续限流，请稍后重试。", response.StatusCode);
                                    rateLimitRetries++;
                                    continue;
                                }
                                if (!response.IsSuccessStatusCode)
                                {
                                    if (status >= 500 && transientRetries < options.MaxTransientRetries)
                                    {
                                        transientRetries++;
                                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(10, (long)Math.Round(600 * transientRetries * backoffScale))), token).ConfigureAwait(false);
                                        continue;
                                    }
                                    throw RedactError($"夸克文件下载失败（HTTP {status}）。", response.StatusCode);
                                }

                                var append = false;
                                if (response.StatusCode == HttpStatusCode.PartialContent && existing > 0)
                                {
                                    var contentRange = response.Content.Headers.ContentRange;
                                    if (contentRange?.From is not null && contentRange.From.Value != existing)
                                    {
                                        TryDelete(part);
                                        if (rangeResetUsed) throw new IOException("夸克续传偏移不一致，已停止下载。");
                                        rangeResetUsed = true;
                                        continue;
                                    }
                                    append = true;
                                }
                                else if (response.Content.Headers.ContentLength is { } contentLength && contentLength > 0 && contentLength != expectedSize)
                                {
                                    TryDelete(part);
                                    TryDelete(chunksFile);
                                    TryDelete(chunksFile + ".tmp");
                                    TryDelete(archive);
                                    throw new IOException("下载文件大小与预期不符，已放弃安装。");
                                }

                                var written = append ? existing : 0L;
                                long receivedThisAttempt = 0;
                                file.DownloadedBytes = written;
                                file.ActiveThreads = 1;
                                file.State = NetState.Downloading;

                                var windowStart = Environment.TickCount64;
                                var windowBytes = 0L;
                                var endedEarly = false;

                                await using (var remote = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                                await using (var local = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
                                {
                                    var readTimeoutCts = new CancellationTokenSource();
                                    CancellationTokenRegistration parentReg = token.UnsafeRegister(
                                        static s => ((CancellationTokenSource)s!).Cancel(), readTimeoutCts);
                                    try
                                    {
                                        while (true)
                                        {
                                            int read;
                                            readTimeoutCts.CancelAfter(options.ReadTimeout);
                                            try
                                            {
                                                read = await remote.ReadAsync(buffer.AsMemory(0, buffer.Length), readTimeoutCts.Token).ConfigureAwait(false);
                                            }
                                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                                            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
                                            {
                                                endedEarly = true;
                                                break;
                                            }
                                            finally
                                            {
                                                readTimeoutCts.CancelAfter(Timeout.InfiniteTimeSpan);
                                            }

                                            if (read == 0) break;
                                            written += read;
                                            receivedThisAttempt += read;
                                            if (written > expectedSize)
                                            {
                                                local.Close();
                                                TryDelete(part);
                                                TryDelete(chunksFile);
                                                TryDelete(chunksFile + ".tmp");
                                                TryDelete(archive);
                                                throw new IOException("下载文件大小超过预期，已放弃安装。");
                                            }
                                            await local.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                                            file.DownloadedBytes = written;
                                            DownloadResourceManager.RecordDownloadedBytes(read);
                                            await DownloadResourceManager.ThrottleAsync(read, token).ConfigureAwait(false);
                                            windowBytes += read;
                                            var elapsed = Environment.TickCount64 - windowStart;
                                            if (elapsed >= 200 || (file.Speed == 0 && elapsed >= 50))
                                            {
                                                file.Speed = windowBytes * 1000 / Math.Max(1, elapsed);
                                                windowStart = Environment.TickCount64;
                                                windowBytes = 0;
                                            }

                                            if (readTimeoutCts.IsCancellationRequested && !token.IsCancellationRequested)
                                            {
                                                parentReg.Dispose();
                                                readTimeoutCts.Dispose();
                                                readTimeoutCts = new CancellationTokenSource();
                                                parentReg = token.UnsafeRegister(
                                                    static s => ((CancellationTokenSource)s!).Cancel(), readTimeoutCts);
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        parentReg.Dispose();
                                        readTimeoutCts.Dispose();
                                    }
                                    await local.FlushAsync(token).ConfigureAwait(false);
                                }

                                if (receivedThisAttempt > 0)
                                {
                                    transientRetries = 0;
                                    rateLimitRetries = 0;
                                    hostThrottle.RecordSuccess(Math.Max(1, options.MaxConcurrency), backoffScale);
                                }

                                if (endedEarly || written < expectedSize)
                                {
                                    if (!endedEarly && response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength == written)
                                    {
                                        TryDelete(part);
                                        TryDelete(chunksFile);
                                        TryDelete(chunksFile + ".tmp");
                                        TryDelete(archive);
                                        throw new IOException("下载文件大小与预期不符，已放弃安装。");
                                    }
                                    if (receivedThisAttempt == 0)
                                    {
                                        if (transientRetries >= options.MaxTransientRetries)
                                            throw new IOException("夸克下载中断，已保留临时进度供下次续传。");
                                        transientRetries++;
                                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(10, (long)Math.Round(500 * transientRetries * backoffScale))), token).ConfigureAwait(false);
                                    }
                                    continue;
                                }

                                File.Move(part, archive, overwrite: true);
                                TryDelete(chunksFile);
                                TryDelete(chunksFile + ".tmp");
                                file.DownloadedBytes = expectedSize;
                                file.Speed = 0;
                                file.ActiveThreads = 0;
                                file.State = NetState.Finished;
                                OnFinish();
                                return;
                            }
                        }
                        finally
                        {
                            file.ActiveThreads = 0;
                            DownloadResourceManager.ReleaseConnection();
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static HttpRequestMessage CreateRequest(string url, Dictionary<string, string> headers, RangeHeaderValue? range = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            foreach (var pair in headers)
            {
                if (string.Equals(pair.Key, "Accept-Encoding", StringComparison.OrdinalIgnoreCase))
                    continue;
                request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
            request.Headers.AcceptEncoding.Clear();
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            if (range is not null)
                request.Headers.Range = range;
            return request;
        }

        private static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
        {
            var header = response.Headers.RetryAfter;
            if (header?.Delta is { } delta)
                return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
            if (header?.Date is { } date)
            {
                var diff = date - DateTimeOffset.UtcNow;
                return diff < TimeSpan.Zero ? TimeSpan.Zero : diff;
            }
            if (response.Headers.TryGetValues("Retry-After", out var values))
            {
                foreach (var raw in values)
                {
                    var trimmed = raw.Trim();
                    if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                        && !double.IsNaN(seconds) && !double.IsInfinity(seconds))
                        return TimeSpan.FromSeconds(Math.Max(0, seconds));
                    if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate))
                    {
                        var diff = parsedDate - DateTimeOffset.UtcNow;
                        return diff < TimeSpan.Zero ? TimeSpan.Zero : diff;
                    }
                }
            }
            return null;
        }

        private static Dictionary<string, string> SnapshotHeaders(IReadOnlyDictionary<string, string>? headers)
        {
            var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (headers is null) return copy;
            foreach (var pair in headers)
                copy[pair.Key] = pair.Value;
            return copy;
        }

        private static HttpRequestException RedactError(string message, HttpStatusCode? status) =>
            new(message, null, status);

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
