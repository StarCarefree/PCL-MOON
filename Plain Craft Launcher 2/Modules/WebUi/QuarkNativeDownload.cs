using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PCL.Core.Minecraft.Launcher;
using PCL.Network;
using PCL.Network.Loaders;

namespace PCL;

/// <summary>Single-file Quark transfer with chunked Range download, URL refresh, resume, and native task progress.</summary>
internal static class QuarkNativeDownload
{
    private const int MaxUrlRefreshes = 3;
    private const int MaxTransientRetries = 3;
    private const int BufferSize = 81920;
    private const long ChunkedThreshold = 16L * 1024 * 1024;
    private const int ChunkSize = 4 * 1024 * 1024;
    private const int MaxConcurrentChunks = 4;
    private const int ChunksHeaderSize = 16;

    internal static string PartPath(string archive) => archive + ".part";
    internal static string ChunksPath(string archive) => archive + ".chunks";

    internal static string DeterministicCacheDir(string root, string shareKey, string fileName, long expectedSize)
    {
        var raw = $"{shareKey}|{fileName}|{expectedSize}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..24];
        return Path.Combine(root, "quark", hash);
    }

    internal static ModLoader.LoaderCombo<string> Create(
        string name,
        string archive,
        QuarkOwnedDownload owned,
        Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync = null)
    {
        if (owned.ExpectedSize <= 0) throw new InvalidDataException("无法确认夸克目标文件大小，已停止下载。");
        var file = new DownloadFile([owned.Download.Url], archive,
            new ModBase.FileChecker(minSize: 1, actualSize: owned.ExpectedSize, canUseExistsFile: false),
            requestHeaders: owned.Download.Headers);
        return new QuarkTask("下载夸克整合包：" + name, file, owned, refreshAsync);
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

    // Generic combo completion may race Abort. A cancellation must never be undone by
    // a late Finished state, nor may a queued child Start create IO after cleanup.
    private sealed class DownloadGate
    {
        internal readonly object Sync = new();
        internal volatile bool Cancelled;
    }

    private sealed class QuarkTask : ModLoader.LoaderCombo<string>
    {
        private readonly DownloadGate _gate;
        internal bool CancellationRequested => _gate.Cancelled;

        internal QuarkTask(string name, DownloadFile file, QuarkOwnedDownload owned, Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync)
            : this(name, file, owned, refreshAsync, new DownloadGate()) { }

        private QuarkTask(string name, DownloadFile file, QuarkOwnedDownload owned, Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync, DownloadGate gate)
            : base(name, [new QuarkLoaderDownload(file, owned, refreshAsync, gate) { block = true, ProgressWeight = 1 }]) => _gate = gate;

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
        DownloadGate gate) : LoaderDownload("下载整合包文件", [file])
    {
        private static readonly HttpClient PrivateClient = new(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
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
                    file.DownloadedBytes = expectedSize;
                    file.Speed = 0;
                    file.ActiveThreads = 0;
                    file.State = NetState.Finished;
                    OnFinish();
                    return;
                }

                var hasLegacySinglePart = File.Exists(part) && !File.Exists(chunksFile);
                if (expectedSize >= ChunkedThreshold && !hasLegacySinglePart)
                {
                    try
                    {
                        await DownloadChunkedAsync(archive, part, chunksFile, expectedSize, urlState, token).ConfigureAwait(false);
                        return;
                    }
                    catch (RangeNotSupportedException)
                    {
                        TryDelete(chunksFile);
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
            var chunkCount = (int)((expectedSize + ChunkSize - 1) / ChunkSize);
            var completed = LoadOrResetChunkBitmap(part, chunksFile, expectedSize, chunkCount, out var needsPreallocate);

            var pending = new List<int>(chunkCount);
            var initialDownloaded = 0L;
            for (var i = 0; i < chunkCount; i++)
            {
                var start = (long)i * ChunkSize;
                var len = Math.Min(ChunkSize, expectedSize - start);
                if (completed[i] == 1) initialDownloaded += len;
                else pending.Add(i);
            }

            if (pending.Count == 0 && File.Exists(part) && new FileInfo(part).Length == expectedSize)
            {
                File.Move(part, archive, overwrite: true);
                TryDelete(chunksFile);
                file.DownloadedBytes = expectedSize;
                file.Speed = 0;
                file.ActiveThreads = 0;
                file.State = NetState.Finished;
                OnFinish();
                return;
            }

            using var handle = File.OpenHandle(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, FileOptions.Asynchronous);
            if (needsPreallocate || RandomAccess.GetLength(handle) != expectedSize)
                RandomAccess.SetLength(handle, expectedSize);
            SaveChunkBitmap(chunksFile, expectedSize, completed);

            var totalDownloaded = initialDownloaded;
            file.DownloadedBytes = totalDownloaded;
            file.State = NetState.Connecting;

            var bitmapLock = new object();
            var speedLock = new object();
            var windowStart = Environment.TickCount64;
            var windowBytes = 0L;
            var activeWorkers = 0;

            using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var semaphore = new SemaphoreSlim(MaxConcurrentChunks, MaxConcurrentChunks);
            var rangeUnsupported = 0;

            void RecordBytes(int count)
            {
                var total = Interlocked.Add(ref totalDownloaded, count);
                file.DownloadedBytes = total;
                DownloadResourceManager.RecordDownloadedBytes(count);
                lock (speedLock)
                {
                    windowBytes += count;
                    var elapsed = Environment.TickCount64 - windowStart;
                    if (elapsed >= 200)
                    {
                        file.Speed = windowBytes * 1000 / Math.Max(1, elapsed);
                        windowStart = Environment.TickCount64;
                        windowBytes = 0;
                    }
                }
            }

            async Task DownloadOneChunkAsync(int index)
            {
                var start = (long)index * ChunkSize;
                var chunkLen = (int)Math.Min(ChunkSize, expectedSize - start);
                var end = start + chunkLen - 1;
                var retries = 0;
                var received = 0;

                while (received < chunkLen)
                {
                    chunkCts.Token.ThrowIfCancellationRequested();
                    var snap = urlState.Snapshot();
                    if (urlState.CanRefresh && QuarkOpenClient.IsDownloadUrlExpiringSoon(snap.Url))
                        snap = await urlState.RefreshIfNeededAsync(snap.Version, chunkCts.Token, force: false).ConfigureAwait(false);

                    var reqStart = start + received;
                    using var request = new HttpRequestMessage(HttpMethod.Get, snap.Url);
                    foreach (var pair in snap.Headers)
                        request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
                    request.Headers.Range = new RangeHeaderValue(reqStart, end);

                    DownloadResourceManager.IncrementActiveConnection();
                    try
                    {
                        HttpResponseMessage response;
                        try
                        {
                            response = await PrivateClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, chunkCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (chunkCts.Token.IsCancellationRequested) { throw; }
                        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
                        {
                            if (retries >= MaxTransientRetries) throw RedactError("夸克下载连接中断。", null);
                            retries++;
                            await Task.Delay(TimeSpan.FromMilliseconds(500 * retries), chunkCts.Token).ConfigureAwait(false);
                            continue;
                        }

                        using (response)
                        {
                            var status = (int)response.StatusCode;
                            if (status is >= 300 and < 400)
                            {
                                chunkCts.Cancel();
                                throw RedactError($"夸克下载链接发生重定向（HTTP {status}），已拒绝跟随以保护授权信息。", response.StatusCode);
                            }
                            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
                            {
                                chunkCts.Cancel();
                                throw RedactError("夸克 CDN 拒绝了本次请求（HTTP 412）。", HttpStatusCode.PreconditionFailed);
                            }
                            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
                            {
                                if (urlState.CanRefresh)
                                {
                                    await urlState.RefreshIfNeededAsync(snap.Version, chunkCts.Token, force: true).ConfigureAwait(false);
                                    continue;
                                }
                                chunkCts.Cancel();
                                throw RedactError($"夸克下载地址已失效或无权访问（HTTP {status}）。", response.StatusCode);
                            }
                            if (response.StatusCode == HttpStatusCode.OK && received == 0)
                            {
                                Interlocked.Exchange(ref rangeUnsupported, 1);
                                chunkCts.Cancel();
                                throw new RangeNotSupportedException();
                            }
                            if (response.StatusCode != HttpStatusCode.PartialContent)
                            {
                                if (status is 429 or >= 500 && retries < MaxTransientRetries)
                                {
                                    retries++;
                                    await Task.Delay(TimeSpan.FromMilliseconds(600 * retries), chunkCts.Token).ConfigureAwait(false);
                                    continue;
                                }
                                throw RedactError($"夸克分片下载失败（HTTP {status}）。", response.StatusCode);
                            }

                            var contentRange = response.Content.Headers.ContentRange;
                            if (contentRange?.From is not null && contentRange.From.Value != reqStart)
                                throw new IOException("夸克分片偏移不一致，已停止下载。");
                            if (contentRange?.Length is not null && contentRange.Length.Value != expectedSize)
                                throw new IOException("下载文件大小与预期不符，已放弃安装。");

                            file.State = NetState.Downloading;
                            var buffer = new byte[BufferSize];
                            await using var remote = await response.Content.ReadAsStreamAsync(chunkCts.Token).ConfigureAwait(false);
                            while (received < chunkLen)
                            {
                                int read;
                                try
                                {
                                    var toRead = Math.Min(buffer.Length, chunkLen - received);
                                    read = await remote.ReadAsync(buffer.AsMemory(0, toRead), chunkCts.Token).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (chunkCts.Token.IsCancellationRequested) { throw; }
                                catch (Exception ex) when (ex is IOException or HttpRequestException)
                                {
                                    break;
                                }
                                if (read == 0) break;
                                await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), start + received, chunkCts.Token).ConfigureAwait(false);
                                received += read;
                                RecordBytes(read);
                                await DownloadResourceManager.ThrottleAsync(read, chunkCts.Token).ConfigureAwait(false);
                            }

                            if (received < chunkLen)
                            {
                                if (retries >= MaxTransientRetries)
                                    throw new IOException("夸克分片下载中断，已保留进度供下次续传。");
                                retries++;
                                await Task.Delay(TimeSpan.FromMilliseconds(500 * retries), chunkCts.Token).ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        DownloadResourceManager.ReleaseConnection();
                    }
                }

                lock (bitmapLock)
                {
                    completed[index] = 1;
                    SaveChunkBitmap(chunksFile, expectedSize, completed);
                }
            }

            try
            {
                var tasks = pending.Select(async index =>
                {
                    await semaphore.WaitAsync(chunkCts.Token).ConfigureAwait(false);
                    var active = Interlocked.Increment(ref activeWorkers);
                    file.ActiveThreads = active;
                    try
                    {
                        await DownloadOneChunkAsync(index).ConfigureAwait(false);
                    }
                    catch
                    {
                        chunkCts.Cancel();
                        throw;
                    }
                    finally
                    {
                        file.ActiveThreads = Math.Max(0, Interlocked.Decrement(ref activeWorkers));
                        semaphore.Release();
                    }
                }).ToList();

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                handle.Dispose();
                if (Volatile.Read(ref rangeUnsupported) == 1)
                    throw new RangeNotSupportedException();
                if (ex is HttpRequestException { StatusCode: HttpStatusCode.PreconditionFailed }
                    || ex is HttpRequestException { StatusCode: >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest })
                {
                    TryDelete(part);
                    TryDelete(chunksFile);
                    TryDelete(archive);
                }
                throw;
            }

            handle.Dispose();
            if (!File.Exists(part) || new FileInfo(part).Length != expectedSize)
            {
                TryDelete(part);
                TryDelete(chunksFile);
                throw new IOException("下载文件大小与预期不符，已放弃安装。");
            }
            File.Move(part, archive, overwrite: true);
            TryDelete(chunksFile);
            file.DownloadedBytes = expectedSize;
            file.Speed = 0;
            file.ActiveThreads = 0;
            file.State = NetState.Finished;
            OnFinish();
        }

        private static byte[] LoadOrResetChunkBitmap(string part, string chunksFile, long expectedSize, int chunkCount, out bool needsPreallocate)
        {
            var expectedLen = ChunksHeaderSize + chunkCount;
            if (File.Exists(part) && File.Exists(chunksFile))
            {
                try
                {
                    if (new FileInfo(part).Length == expectedSize && new FileInfo(chunksFile).Length == expectedLen)
                    {
                        var data = File.ReadAllBytes(chunksFile);
                        var storedSize = BitConverter.ToInt64(data, 0);
                        var storedCount = BitConverter.ToInt32(data, 8);
                        var storedChunkSize = BitConverter.ToInt32(data, 12);
                        if (storedSize == expectedSize && storedCount == chunkCount && storedChunkSize == ChunkSize)
                        {
                            var bitmap = new byte[chunkCount];
                            Buffer.BlockCopy(data, ChunksHeaderSize, bitmap, 0, chunkCount);
                            needsPreallocate = false;
                            return bitmap;
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            needsPreallocate = true;
            return new byte[chunkCount];
        }

        private static void SaveChunkBitmap(string chunksFile, long expectedSize, byte[] bitmap)
        {
            var data = new byte[ChunksHeaderSize + bitmap.Length];
            BitConverter.TryWriteBytes(data.AsSpan(0, 8), expectedSize);
            BitConverter.TryWriteBytes(data.AsSpan(8, 4), bitmap.Length);
            BitConverter.TryWriteBytes(data.AsSpan(12, 4), ChunkSize);
            Buffer.BlockCopy(bitmap, 0, data, ChunksHeaderSize, bitmap.Length);
            var tmp = chunksFile + ".tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, chunksFile, overwrite: true);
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
            var rangeResetUsed = false;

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

                using var request = new HttpRequestMessage(HttpMethod.Get, snap.Url);
                foreach (var pair in snap.Headers)
                    request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
                if (existing > 0)
                    request.Headers.Range = new RangeHeaderValue(existing, null);

                DownloadResourceManager.IncrementActiveConnection();
                try
                {
                    HttpResponseMessage response;
                    try
                    {
                        response = await PrivateClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
                    {
                        if (transientRetries >= MaxTransientRetries) throw RedactError("夸克下载连接中断。", null);
                        transientRetries++;
                        await Task.Delay(TimeSpan.FromMilliseconds(500 * transientRetries), token).ConfigureAwait(false);
                        continue;
                    }

                    using (response)
                    {
                        var status = (int)response.StatusCode;
                        if (status is >= 300 and < 400)
                        {
                            TryDelete(part);
                            TryDelete(chunksFile);
                            TryDelete(archive);
                            throw RedactError($"夸克下载链接发生重定向（HTTP {status}），已拒绝跟随以保护授权信息。", response.StatusCode);
                        }
                        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
                        {
                            TryDelete(part);
                            TryDelete(chunksFile);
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
                        if (!response.IsSuccessStatusCode)
                        {
                            if (status is 429 or >= 500 && transientRetries < MaxTransientRetries)
                            {
                                transientRetries++;
                                await Task.Delay(TimeSpan.FromMilliseconds(600 * transientRetries), token).ConfigureAwait(false);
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
                            TryDelete(archive);
                            throw new IOException("下载文件大小与预期不符，已放弃安装。");
                        }

                        var written = append ? existing : 0L;
                        file.DownloadedBytes = written;
                        file.ActiveThreads = 1;
                        file.State = NetState.Downloading;

                        var buffer = new byte[BufferSize];
                        var windowStart = Environment.TickCount64;
                        var windowBytes = 0L;
                        var endedEarly = false;

                        await using (var remote = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                        await using (var local = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
                        {
                            while (true)
                            {
                                int read;
                                try
                                {
                                    read = await remote.ReadAsync(buffer, token).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                                catch (Exception ex) when (ex is IOException or HttpRequestException)
                                {
                                    endedEarly = true;
                                    break;
                                }
                                if (read == 0) break;
                                written += read;
                                if (written > expectedSize)
                                {
                                    local.Close();
                                    TryDelete(part);
                                    TryDelete(chunksFile);
                                    TryDelete(archive);
                                    throw new IOException("下载文件大小超过预期，已放弃安装。");
                                }
                                await local.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                                file.DownloadedBytes = written;
                                DownloadResourceManager.RecordDownloadedBytes(read);
                                await DownloadResourceManager.ThrottleAsync(read, token).ConfigureAwait(false);
                                windowBytes += read;
                                var elapsed = Environment.TickCount64 - windowStart;
                                if (elapsed >= 200)
                                {
                                    file.Speed = windowBytes * 1000 / Math.Max(1, elapsed);
                                    windowStart = Environment.TickCount64;
                                    windowBytes = 0;
                                }
                            }
                            await local.FlushAsync(token).ConfigureAwait(false);
                        }

                        if (endedEarly || written < expectedSize)
                        {
                            if (!endedEarly && response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength == written)
                            {
                                TryDelete(part);
                                TryDelete(chunksFile);
                                TryDelete(archive);
                                throw new IOException("下载文件大小与预期不符，已放弃安装。");
                            }
                            if (transientRetries >= MaxTransientRetries)
                                throw new IOException("夸克下载中断，已保留临时进度供下次续传。");
                            transientRetries++;
                            await Task.Delay(TimeSpan.FromMilliseconds(500 * transientRetries), token).ConfigureAwait(false);
                            continue;
                        }

                        File.Move(part, archive, overwrite: true);
                        TryDelete(chunksFile);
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
                    DownloadResourceManager.ReleaseConnection();
                }
            }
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
