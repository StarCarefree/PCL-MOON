using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace NetdiskDownloadSmoke;

internal sealed class LocalHttpServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<HttpListenerContext, LocalHttpServer, CancellationToken, Task> _handler;
    private readonly Task _worker;
    private int _active;
    private int _peak;
    private long _bytesSent;
    private int _badHttpVersion;
    private int _badEncoding;
    private readonly ConcurrentDictionary<string, int> _pathCounts = new(StringComparer.OrdinalIgnoreCase);

    internal string Url { get; }
    internal int PeakConcurrent => Volatile.Read(ref _peak);
    internal long BytesSent => Volatile.Read(ref _bytesSent);
    internal bool AllHttp11 => Volatile.Read(ref _badHttpVersion) == 0;
    internal bool AllIdentityEncoding => Volatile.Read(ref _badEncoding) == 0;
    internal int Count(string path) => _pathCounts.GetValueOrDefault(path);

    internal void AddBytesSent(int n) => Interlocked.Add(ref _bytesSent, n);

    internal void ResetStats()
    {
        Interlocked.Exchange(ref _peak, 0);
        Interlocked.Exchange(ref _bytesSent, 0);
        Interlocked.Exchange(ref _badHttpVersion, 0);
        Interlocked.Exchange(ref _badEncoding, 0);
        _pathCounts.Clear();
    }

    internal LocalHttpServer(Func<HttpListenerContext, LocalHttpServer, CancellationToken, Task> handler, bool checkHttp11AndIdentity = true)
    {
        _handler = handler;
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        Url = $"http://127.0.0.1:{port}/";
        _listener.Prefixes.Add(Url);
        _listener.Start();
        _worker = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch { break; }
                _ = HandleAsync(context, checkHttp11AndIdentity);
            }
        });
    }

    private async Task HandleAsync(HttpListenerContext ctx, bool checkProto)
    {
        var path = ctx.Request.Url?.AbsolutePath ?? "/";
        _pathCounts.AddOrUpdate(path, 1, (_, v) => v + 1);
        if (checkProto)
        {
            if (ctx.Request.ProtocolVersion != HttpVersion.Version11)
                Interlocked.Increment(ref _badHttpVersion);
            var ae = ctx.Request.Headers["Accept-Encoding"] ?? "";
            if (!ae.Equals("identity", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _badEncoding);
        }

        var cur = Interlocked.Increment(ref _active);
        SmokeHelpers.UpdateMax(ref _peak, cur);
        try
        {
            await _handler(ctx, this, _stop.Token);
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            Interlocked.Decrement(ref _active);
            try { ctx.Response.Close(); }
            catch { try { ctx.Response.Abort(); } catch { } }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        try { _worker.Wait(TimeSpan.FromSeconds(3)); } catch { }
        // 等待所有已派发的 HandleAsync 排空，避免残留异步响应句柄干扰内存/句柄采样
        var deadline = Environment.TickCount64 + 3000;
        while (Volatile.Read(ref _active) > 0 && Environment.TickCount64 < deadline)
            Thread.Sleep(10);
        _stop.Dispose();
    }
}

internal sealed class MockRouteHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

    internal MockRouteHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        _responder = responder;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        _responder(request, cancellationToken);
}

internal sealed class MockPan123Backend
{
    internal const string ValidShareKey = "pan123ShareKeyA";
    internal const string ValidSharePwd = "a1b2";
    internal const string ValidUser = "tester123@example.com";
    internal const string ValidPass = "secret-pass-123";
    internal const long RootFolderId = 0;
    internal const long PclMoonFolderId = 9001;

    private long _nextFolderId = 9100;
    private long _nextFileId = 50000;
    private int _taskSeq;
    private readonly ConcurrentDictionary<long, string> _folders = new();
    private readonly ConcurrentDictionary<long, List<MockPan123File>> _folderFiles = new();
    private readonly ConcurrentDictionary<long, int> _taskPolls = new();
    private readonly ConcurrentDictionary<long, (long TargetDir, MockPan123File File)> _tasks = new();

    internal int SignInCalls;
    internal int VerifiedSignedRequests;
    internal int ShareListCalls;
    internal int RedirectHop1Calls;
    internal int RedirectHop2Calls;
    internal readonly ConcurrentQueue<long> TrashedIds = new();
    internal readonly ConcurrentDictionary<string, string> ValidTokens = new();

    internal bool RequireCaptchaOnSignIn { get; set; }
    internal bool FailSignInForAutoLoginTest { get; set; }
    internal int InjectShare429Remaining;
    internal int InjectShare100011Remaining;
    internal int Inject20101OnNextUserInfo;
    internal int Inject401OnNextUserInfo;
    internal bool MarkShareExpired { get; set; }
    internal string CdnTargetUrl { get; set; } = "http://127.0.0.1:1/pan123-file.bin";
    internal long ShareFileSize { get; set; } = 4 * 1024 * 1024;
    internal string ShareFileMd5 { get; set; } = "";
    internal int SignInDelayMs { get; set; }

    internal sealed record MockPan123File(long FileId, string FileName, long Size, string Etag, string S3KeyFlag, string StorageNode, long ParentId, bool IsDir = false);

    internal MockPan123Backend()
    {
        _folders[PclMoonFolderId] = "PCL-MOON";
        ShareFileMd5 = SmokeHelpers.ComputeDeterministicMd5Hex(ShareFileSize);
    }

    internal string IssueToken(long ttlSeconds = 3600)
    {
        var token = SmokeHelpers.CreateJwt(DateTimeOffset.UtcNow.AddSeconds(ttlSeconds).ToUnixTimeSeconds());
        ValidTokens[token] = ValidUser;
        return token;
    }

    internal void InvalidateAllTokens() => ValidTokens.Clear();

    internal async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var uri = req.RequestUri!;
        var path = uri.AbsolutePath;
        var host = uri.Host;

        if (path == "/api/user/sign_in" && req.Method == HttpMethod.Post)
            return await HandleSignInAsync(req, ct);

        if (path == "/b/api/share/get" && req.Method == HttpMethod.Get)
            return HandleShareGet(uri);

        if (path == "/redirect-hop-1")
        {
            Interlocked.Increment(ref RedirectHop1Calls);
            return JsonResponse(new { code = 0, data = new { redirect_url = "https://cdn.123pan.cn/redirect-hop-2" } });
        }
        if (path == "/redirect-hop-2")
        {
            Interlocked.Increment(ref RedirectHop2Calls);
            return JsonResponse(new { code = 0, data = new { redirect_url = CdnTargetUrl } });
        }

        // 鉴权与签名校验
        if (host.EndsWith("123pan.cn", StringComparison.OrdinalIgnoreCase))
        {
            VerifyPan123AuthHeaders(req, path);
            var auth = req.Headers.Authorization;
            var token = auth?.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) == true ? auth.Parameter ?? "" : "";

            if (path == "/b/api/user/info")
            {
                if (Interlocked.Decrement(ref Inject401OnNextUserInfo) >= 0)
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"code":401,"message":"token expired"}""", Encoding.UTF8, "application/json") };
                if (Interlocked.Decrement(ref Inject20101OnNextUserInfo) >= 0)
                    return JsonResponse(new { code = 20101, message = "login expired" });
            }

            if (string.IsNullOrEmpty(token) || !ValidTokens.ContainsKey(token))
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"code":401,"message":"unauthorized"}""", Encoding.UTF8, "application/json") };

            if (path == "/b/api/user/info")
                return HandleUserInfo();
            if (path == "/b/api/file/list/new")
                return HandlePersonalList(uri);
            if (path == "/b/api/file/upload_request")
                return await HandleUploadRequestAsync(req, ct);
            if (path == "/b/api/restful/goapi/v1/file/copy/save")
                return await HandleCopySaveAsync(req, host, ct);
            if (path == "/b/api/restful/goapi/v1/file/copy/save/get")
                return HandleCopySaveGet(uri);
            if (path == "/api/file/download_info")
                return await HandleDownloadInfoAsync(req, ct);
            if (path == "/b/api/file/trash")
                return await HandleTrashAsync(req, ct);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent($"Unmatched Pan123 route: {req.Method} {uri}") };
    }

    private void VerifyPan123AuthHeaders(HttpRequestMessage req, string path)
    {
        SmokeHelpers.Check(req.Headers.TryGetValues("loginuuid", out var uuids) && !string.IsNullOrWhiteSpace(uuids.FirstOrDefault()),
            $"Pan123 request {path} missing loginuuid header");
        SmokeHelpers.Check(req.Headers.TryGetValues("auth-key", out var keys), $"Pan123 request {path} missing auth-key header");
        SmokeHelpers.Check(req.Headers.TryGetValues("auth-value", out var vals), $"Pan123 request {path} missing auth-value header");

        var authKey = keys!.First();
        var authVal = vals!.First();
        var parts = authVal.Split('-');
        long sec = 0;
        int nonce = 0;
        SmokeHelpers.Check(parts.Length == 3 && long.TryParse(parts[0], out sec) && int.TryParse(parts[1], out nonce),
            $"Pan123 auth-value format invalid: {authVal}");

        var stamp = DateTimeOffset.FromUnixTimeSeconds(sec + 57600).ToUniversalTime();
        var minute = stamp.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
        const string table = "adefghlmyijnopkqrstubcvwsz";
        var mapped = new string(minute.Select(c => table[c - '0']).ToArray());
        var expectedKey = SmokeHelpers.Crc32Hex(mapped);
        SmokeHelpers.Check(string.Equals(authKey, expectedKey, StringComparison.OrdinalIgnoreCase),
            $"Pan123 auth-key mismatch: actual={authKey} expected={expectedKey}");

        var device = req.Headers.TryGetValues("platform", out var pVals) ? pVals.FirstOrDefault() ?? "web" : "web";
        var version = req.Headers.TryGetValues("app-version", out var vVals) ? vVals.FirstOrDefault() ?? "3" : "3";
        var expectedSig = SmokeHelpers.Crc32Hex($"{sec}|{nonce}|{path}|{device}|{version}|{authKey}");
        SmokeHelpers.Check(string.Equals(parts[2], expectedSig, StringComparison.OrdinalIgnoreCase),
            $"Pan123 auth-value signature mismatch for {path}: actual={parts[2]} expected={expectedSig}");

        Interlocked.Increment(ref VerifiedSignedRequests);
    }

    private async Task<HttpResponseMessage> HandleSignInAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Interlocked.Increment(ref SignInCalls);
        SmokeHelpers.Check(req.Headers.TryGetValues("loginuuid", out var uuids) && !string.IsNullOrWhiteSpace(uuids.FirstOrDefault()),
            "Pan123 sign_in missing loginuuid");
        if (SignInDelayMs > 0) await Task.Delay(SignInDelayMs, ct);

        var body = await req.Content!.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var passport = doc.RootElement.TryGetProperty("passport", out var p) ? p.GetString() : "";
        var password = doc.RootElement.TryGetProperty("password", out var pw) ? pw.GetString() : "";

        if (RequireCaptchaOnSignIn)
            return JsonResponse(new { code = 5100, message = "需要滑块安全验证 captcha" });
        if (FailSignInForAutoLoginTest || passport != ValidUser || password != ValidPass)
            return JsonResponse(new { code = 4001, message = "账号或密码错误" });

        var token = IssueToken(3600);
        return JsonResponse(new { code = 200, message = "ok", data = new { token } });
    }

    private HttpResponseMessage HandleUserInfo() =>
        JsonResponse(new
        {
            code = 0,
            message = "ok",
            data = new
            {
                UID = "1230001",
                Nickname = "模拟123用户",
                Vip = false,
                SpaceUsed = 2L * 1024 * 1024 * 1024,
                SpacePermanent = 20L * 1024 * 1024 * 1024,
                SpaceTemp = 0L
            }
        });

    private HttpResponseMessage HandleShareGet(Uri uri)
    {
        Interlocked.Increment(ref ShareListCalls);
        if (Interlocked.Decrement(ref InjectShare429Remaining) >= 0)
        {
            var r = new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("""{"code":429,"message":"too many requests"}""", Encoding.UTF8, "application/json") };
            r.Headers.Add("Retry-After", "0");
            return r;
        }
        if (Interlocked.Decrement(ref InjectShare100011Remaining) >= 0)
            return JsonResponse(new { code = 100011, message = "请求过于频繁" });

        var q = HttpUtility.ParseQueryString(uri.Query);
        var shareKey = q["shareKey"] ?? "";
        var pwd = q["SharePwd"] ?? "";
        var parent = q["ParentFileId"] ?? "0";
        var page = int.TryParse(q["Page"], out var pg) ? pg : 1;

        if (MarkShareExpired)
            return JsonResponse(new { code = 0, data = new { Expired = true, Next = "-1", InfoList = Array.Empty<object>() } });

        if (shareKey == ValidShareKey)
        {
            if (string.IsNullOrEmpty(pwd))
                return JsonResponse(new { code = 5103, message = "请输入提取码" });
            if (pwd != ValidSharePwd)
                return JsonResponse(new { code = 5104, message = "提取码错误" });
        }

        // 模拟两页分页：Page 1 返回 1 个目录 + 1 个文件且 Next="1"，Page 2 返回第 2 个文件且 Next="-1"
        if (parent == "0")
        {
            if (page == 1)
            {
                return JsonResponse(new
                {
                    code = 0,
                    data = new
                    {
                        Expired = false,
                        Next = "1",
                        InfoList = new object[]
                        {
                            new { FileId = 1001L, FileName = "Modpacks", Type = 1, Size = 0L, ParentFileId = 0L, Etag = "", S3KeyFlag = "", StorageNode = "" },
                            new { FileId = 2001L, FileName = "pack-page1.zip", Type = 0, Size = ShareFileSize, ParentFileId = 0L, Etag = ShareFileMd5, S3KeyFlag = "node1-abc-xyz", StorageNode = "m01" }
                        }
                    }
                });
            }
            return JsonResponse(new
            {
                code = 0,
                data = new
                {
                    Expired = false,
                    Next = "-1",
                    InfoList = new object[]
                    {
                        new { FileId = 2002L, FileName = "pack-page2.zip", Type = 0, Size = 1024 * 1024L, ParentFileId = 0L, Etag = SmokeHelpers.ComputeDeterministicMd5Hex(1024 * 1024L, 2), S3KeyFlag = "node1-def-xyz", StorageNode = "m01" }
                    }
                }
            });
        }

        return JsonResponse(new { code = 0, data = new { Expired = false, Next = "-1", InfoList = Array.Empty<object>() } });
    }

    private HttpResponseMessage HandlePersonalList(Uri uri)
    {
        var q = HttpUtility.ParseQueryString(uri.Query);
        var parentId = long.TryParse(q["parentFileId"], out var pid) ? pid : 0L;
        if (parentId == 0)
        {
            var list = _folders.Select(kv => new
            {
                FileId = kv.Key,
                FileName = kv.Value,
                Type = 1,
                Size = 0L,
                ParentFileId = 0L,
                Etag = "",
                S3KeyFlag = "",
                StorageNode = ""
            }).ToArray();
            return JsonResponse(new { code = 0, data = new { Next = "-1", InfoList = list } });
        }

        var files = _folderFiles.TryGetValue(parentId, out var items)
            ? items.Select(f => new
            {
                f.FileId,
                f.FileName,
                Type = f.IsDir ? 1 : 0,
                f.Size,
                ParentFileId = f.ParentId,
                f.Etag,
                f.S3KeyFlag,
                f.StorageNode
            }).ToArray()
            : Array.Empty<object>();
        return JsonResponse(new { code = 0, data = new { Next = "-1", InfoList = files } });
    }

    private async Task<HttpResponseMessage> HandleUploadRequestAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var body = await req.Content!.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var name = doc.RootElement.GetProperty("fileName").GetString() ?? "";
        var parent = doc.RootElement.TryGetProperty("parentFileId", out var p) ? p.GetInt64() : 0L;

        if (parent == 0 && name == "PCL-MOON")
            return JsonResponse(new { code = 0, data = new { Info = new { FileId = PclMoonFolderId } } });

        var id = Interlocked.Increment(ref _nextFolderId);
        _folders[id] = name;
        _folderFiles[id] = [];
        return JsonResponse(new { code = 0, data = new { Info = new { FileId = id } } });
    }

    private async Task<HttpResponseMessage> HandleCopySaveAsync(HttpRequestMessage req, string host, CancellationToken ct)
    {
        SmokeHelpers.Check(host == "node1.mshare.123pan.cn", $"Expected mshare node host node1.mshare.123pan.cn, got {host}");
        var body = await req.Content!.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        long targetParent = 0L;
        if (doc.RootElement.TryGetProperty("fileList", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0)
        {
            var first = list[0];
            if (first.TryGetProperty("parentFileId", out var p1)) targetParent = p1.GetInt64();
            else if (first.TryGetProperty("parentFileID", out var p2)) targetParent = p2.GetInt64();
        }
        else if (doc.RootElement.TryGetProperty("parentFileId", out var p)) targetParent = p.GetInt64();
        else if (doc.RootElement.TryGetProperty("ParentFileId", out var p2)) targetParent = p2.GetInt64();
        SmokeHelpers.Check(targetParent >= 9100, $"Pan123 copy/save must target temp folder >=9100, got {targetParent}");

        var taskId = Interlocked.Increment(ref _taskSeq) + 7000L;
        var fileId = Interlocked.Increment(ref _nextFileId);
        var saved = new MockPan123File(fileId, "pack-page1.zip", ShareFileSize, ShareFileMd5, "node1-abc-xyz", "m01", targetParent);
        _tasks[taskId] = (targetParent, saved);
        _taskPolls[taskId] = 0;

        return JsonResponse(new { code = 0, data = new { taskID = taskId } });
    }

    private HttpResponseMessage HandleCopySaveGet(Uri uri)
    {
        var q = HttpUtility.ParseQueryString(uri.Query);
        var taskId = long.TryParse(q["taskID"] ?? q["taskId"], out var tid) ? tid : 0L;
        if (!_tasks.TryGetValue(taskId, out var info))
            return JsonResponse(new { code = 404, message = "task not found" });

        var poll = _taskPolls.AddOrUpdate(taskId, 1, (_, v) => v + 1);
        if (poll < 2)
            return JsonResponse(new { code = 0, data = new { status = 1, completed = false } });

        var list = _folderFiles.GetOrAdd(info.TargetDir, _ => []);
        lock (list)
        {
            if (list.All(x => x.FileId != info.File.FileId))
                list.Add(info.File);
        }
        return JsonResponse(new { code = 0, data = new { status = 2, completed = true } });
    }

    private async Task<HttpResponseMessage> HandleDownloadInfoAsync(HttpRequestMessage req, CancellationToken ct)
    {
        _ = await req.Content!.ReadAsStringAsync(ct);
        var encodedParams = Convert.ToBase64String(Encoding.UTF8.GetBytes("https://cdn.123pan.cn/redirect-hop-1"));
        var downloadUrl = $"https://download.123pan.cn/dl?params={Uri.EscapeDataString(encodedParams)}";
        return JsonResponse(new { code = 0, data = new { DownloadUrl = downloadUrl } });
    }

    private async Task<HttpResponseMessage> HandleTrashAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var body = await req.Content!.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("fileTrashInfoList", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var id = item.TryGetProperty("FileId", out var f1) ? f1.GetInt64()
                    : item.TryGetProperty("fileId", out var f2) ? f2.GetInt64() : -1L;
                SmokeHelpers.Check(id != RootFolderId && id != PclMoonFolderId && id >= 9100,
                    $"Pan123 trash safety violation: attempted to delete forbidden folder id={id}");
                TrashedIds.Enqueue(id);
                _folders.TryRemove(id, out _);
                _folderFiles.TryRemove(id, out _);
            }
        }
        return JsonResponse(new { code = 0, message = "ok", data = new { } });
    }

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
}

internal enum BaiduLocateMode
{
    PreviewSuccess,
    FallbackToNormalLocate,
    FallbackToFileMetas,
    AllFail
}

internal sealed class MockBaiduBackend
{
    internal const string ValidBduss = "mock-bduss-value-1234567890abcdef";
    internal const string ValidStoken = "mock-stoken-value-abcdef";
    internal const string ValidCookie = $"BDUSS={ValidBduss}; STOKEN={ValidStoken}";
    internal const string UserUid = "88886666";
    internal const string UserUk = "11112222";
    internal const string OtherUk = "99990000";
    internal const string ValidShortId = "abcXYZ123";
    internal const string ValidPasscode = "m9k2";
    internal const string ValidRandsk = "mock%2Frandsk%3Dtoken";
    internal const string Rc4Secret = "baidu-preview-secret-key-42";

    internal int QrPollCount;
    internal int ShareVerifyCalls;
    internal int TransferCalls;
    internal int PreviewLocateCalls;
    internal int NormalLocateCalls;
    internal int FileMetasCalls;
    internal int DeleteCalls;
    internal readonly ConcurrentQueue<string> DeletedPaths = new();
    internal readonly ConcurrentDictionary<string, MockBaiduFile> PersonalFiles = new();
    private readonly ConcurrentDictionary<string, int> _listVisibilityCount = new();

    internal bool ShareOwnedBySelf { get; set; }
    internal bool InjectPathTraversalOnTransfer { get; set; }
    internal bool RequirePasscode { get; set; } = true;
    internal BaiduLocateMode LocateMode { get; set; } = BaiduLocateMode.PreviewSuccess;
    internal long ShareFileSize { get; set; } = 6 * 1024 * 1024;
    internal string PreviewDownloadUrl { get; set; } = "https://d.pcs.baidu.com/file/preview-pack.zip?sig=p1";
    internal string NormalDownloadUrl { get; set; } = "https://d.pcs.baidu.com/file/normal-pack.zip?sig=n1";
    internal string FileMetasDownloadUrl { get; set; } = "https://d.pcs.baidu.com/file/dlink-pack.zip?sig=d1";

    internal sealed record MockBaiduFile(string FsId, string FileName, string Path, long Size, bool IsDir = false);

    internal async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var uri = req.RequestUri!;
        var path = uri.AbsolutePath;
        var q = HttpUtility.ParseQueryString(uri.Query);

        // QR 登录流程
        if (path == "/v2/api/getqrcode")
            return JsonResponse(new { errno = 0, imgurl = "passport.baidu.com/v2/api/qrcode?sign=mock-qr-sign-01", sign = "mock-qr-sign-01" });

        if (path == "/channel/unicast")
        {
            var step = Interlocked.Increment(ref QrPollCount);
            if (step == 1)
                return JsonResponse(new { errno = 1, errmsg = "timeout" });
            if (step == 2)
                return JsonResponse(new { errno = 0, channel_v = JsonSerializer.Serialize(new { status = 1 }) });
            return JsonResponse(new { errno = 0, channel_v = JsonSerializer.Serialize(new { status = 0, v = "mock-qr-bduss-v-token" }) });
        }

        if (path == "/v3/login/main/qrbdusslogin")
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"errno":0}""", Encoding.UTF8, "application/json")
            };
            resp.Headers.TryAddWithoutValidation("Set-Cookie", $"BDUSS={ValidBduss}; Path=/; Domain=.baidu.com");
            resp.Headers.TryAddWithoutValidation("Set-Cookie", $"STOKEN={ValidStoken}; Path=/; Domain=.baidu.com");
            return resp;
        }

        if (path == "/disk/main")
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>ok</html>", Encoding.UTF8, "text/html") };
            resp.Headers.TryAddWithoutValidation("Set-Cookie", "PANPSC=mock-psc; Path=/; Domain=.baidu.com");
            return resp;
        }

        // 分享校验与列目录
        if (path == "/share/verify")
        {
            Interlocked.Increment(ref ShareVerifyCalls);
            var body = await req.Content!.ReadAsStringAsync(ct);
            var form = HttpUtility.ParseQueryString(body);
            var pwd = form["pwd"] ?? "";
            if (string.IsNullOrEmpty(pwd))
                return JsonResponse(new { errno = -12, err_msg = "missing pwd" });
            if (pwd != ValidPasscode)
                return JsonResponse(new { errno = -12, err_msg = "wrong pwd" });
            return JsonResponse(new { errno = 0, randsk = ValidRandsk });
        }

        if (path == "/rest/2.0/xpan/share" && q["method"] == "list")
        {
            var sekey = q["sekey"] ?? "";
            if (RequirePasscode && string.IsNullOrEmpty(sekey))
                return JsonResponse(new { errno = -12, err_msg = "passcode required" });

            var shareUk = ShareOwnedBySelf ? UserUk : OtherUk;
            var filePath = ShareOwnedBySelf ? "/SelfShared/self-pack.zip" : "/Shared/pack.zip";
            if (ShareOwnedBySelf)
                PersonalFiles[filePath] = new MockBaiduFile("500001", "self-pack.zip", filePath, ShareFileSize);

            return JsonResponse(new
            {
                errno = 0,
                share_id = 777888999L,
                uk = long.Parse(shareUk),
                title = "模拟百度分享",
                list = new[]
                {
                    new
                    {
                        fs_id = ShareOwnedBySelf ? 500001L : 600001L,
                        server_filename = ShareOwnedBySelf ? "self-pack.zip" : "pack.zip",
                        path = filePath,
                        size = ShareFileSize,
                        isdir = 0
                    }
                }
            });
        }

        // 账号与网盘接口
        if (path == "/rest/2.0/xpan/nas" && q["method"] == "uinfo")
            return JsonResponse(new { errno = 0, uk = long.Parse(UserUk), baidu_name = "模拟百度用户", netdisk_name = "模拟百度用户", vip_type = 0 });

        if (path == "/api/quota")
            return JsonResponse(new { errno = 0, total = 2048L * 1024 * 1024 * 1024, used = 100L * 1024 * 1024 * 1024, free = 1948L * 1024 * 1024 * 1024 });

        if (path == "/api/create")
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            var form = HttpUtility.ParseQueryString(body);
            var dirPath = form["path"] ?? "";
            PersonalFiles[dirPath] = new MockBaiduFile("100", Path.GetFileName(dirPath), dirPath, 0, true);
            return JsonResponse(new { errno = 0, path = dirPath, fs_id = 100 });
        }

        if (path == "/share/transfer")
        {
            Interlocked.Increment(ref TransferCalls);
            var body = await req.Content!.ReadAsStringAsync(ct);
            var form = HttpUtility.ParseQueryString(body);
            var destDir = form["path"] ?? "";
            var toPath = InjectPathTraversalOnTransfer
                ? $"{destDir}/../escaped-pack.zip"
                : $"{destDir}/pack.zip";
            var newFsId = "700001";
            if (!InjectPathTraversalOnTransfer)
                PersonalFiles[toPath] = new MockBaiduFile(newFsId, "pack.zip", toPath, ShareFileSize);
            return JsonResponse(new
            {
                errno = 0,
                extra = new
                {
                    list = new[] { new { from = "/Shared/pack.zip", from_fs_id = 600001L, to = toPath, to_fs_id = long.Parse(newFsId) } }
                }
            });
        }

        if (path == "/api/list")
        {
            var dir = q["dir"] ?? "/";
            var visibleCount = _listVisibilityCount.AddOrUpdate(dir, 1, (_, v) => v + 1);
            // 临时目录首次列表模拟尚未同步可见，验证客户端轮询重试
            if (dir.StartsWith("/PCL-MOON/tr_", StringComparison.Ordinal) && visibleCount == 1)
                return JsonResponse(new { errno = 0, list = Array.Empty<object>() });

            var matches = PersonalFiles.Values
                .Where(f => !f.IsDir && f.Path.StartsWith(dir.TrimEnd('/') + "/", StringComparison.Ordinal))
                .Select(f => new { fs_id = long.Parse(f.FsId), server_filename = f.FileName, path = f.Path, size = f.Size, isdir = 0 })
                .ToArray();
            return JsonResponse(new { errno = 0, list = matches });
        }

        // 三层本地取链
        if (path == "/v2/sapi/center/getuinfo")
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            VerifySapiSig(body);
            return JsonResponse(new { errno = 0, uid = UserUid });
        }

        if (path == "/api/report/user")
        {
            var cipher = SmokeHelpers.Rc4Transform(Encoding.UTF8.GetBytes(UserUid), Encoding.UTF8.GetBytes(Rc4Secret));
            return JsonResponse(new { errno = 0, uinfo = Convert.ToBase64String(cipher) });
        }

        if (path == "/rest/2.0/pcs/file" && q["method"] == "locatedownload")
        {
            var isPreview = q["use"] == "1";
            if (isPreview)
            {
                Interlocked.Increment(ref PreviewLocateCalls);
                var stamp = q["time"] ?? "";
                var cuid = q["cuid"] ?? "";
                var rand = q["rand"] ?? "";
                var expectedRand = SmokeHelpers.Sha1Hex(SmokeHelpers.Sha1Hex(ValidBduss) + UserUid + Rc4Secret + stamp + cuid);
                SmokeHelpers.Check(string.Equals(rand, expectedRand, StringComparison.OrdinalIgnoreCase),
                    $"Baidu preview rand signature mismatch: actual={rand} expected={expectedRand}");

                if (LocateMode == BaiduLocateMode.PreviewSuccess)
                    return JsonResponse(new { errno = 0, urls = new[] { new { url = PreviewDownloadUrl, encrypt = 0 } } });
                return JsonResponse(new { errno = 31360, errmsg = "preview unavailable" });
            }

            Interlocked.Increment(ref NormalLocateCalls);
            if (LocateMode == BaiduLocateMode.FallbackToNormalLocate)
                return JsonResponse(new { errno = 0, urls = new[] { new { url = NormalDownloadUrl, encrypt = 0 } } });
            return JsonResponse(new { errno = 31361, errmsg = "locate failed" });
        }

        if (path == "/api/filemetas")
        {
            Interlocked.Increment(ref FileMetasCalls);
            if (LocateMode == BaiduLocateMode.FallbackToFileMetas)
                return JsonResponse(new { errno = 0, info = new[] { new { fs_id = 700001L, dlink = FileMetasDownloadUrl, size = ShareFileSize } } });
            return JsonResponse(new { errno = 31362, errmsg = "filemetas failed" });
        }

        if (path == "/api/filemanager" && q["opera"] == "delete")
        {
            Interlocked.Increment(ref DeleteCalls);
            var body = await req.Content!.ReadAsStringAsync(ct);
            var form = HttpUtility.ParseQueryString(body);
            var filelistRaw = form["filelist"] ?? "[]";
            var paths = JsonSerializer.Deserialize<string[]>(filelistRaw) ?? [];
            SmokeHelpers.Check(paths.Length == 1, $"Baidu delete must target exactly 1 temp dir, got {paths.Length}");
            var target = paths[0];
            SmokeHelpers.Check(Regex.IsMatch(target, @"^/PCL-MOON/tr_[0-9a-fA-F-]{32,36}$"),
                $"Baidu delete safety violation: forbidden path '{target}'");
            DeletedPaths.Enqueue(target);
            foreach (var k in PersonalFiles.Keys.Where(p => p == target || p.StartsWith(target + "/", StringComparison.Ordinal)).ToList())
                PersonalFiles.TryRemove(k, out _);
            return JsonResponse(new { errno = 0 });
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent($"Unmatched Baidu route: {req.Method} {uri}") };
    }

    private static void VerifySapiSig(string body)
    {
        var form = HttpUtility.ParseQueryString(body);
        var actualSig = form["sig"] ?? "";
        var keys = form.AllKeys.Where(k => k is not null && !k.Equals("sig", StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        static string Encode(string v) => Uri.EscapeDataString(v).Replace("%20", "+", StringComparison.Ordinal).Replace("%7E", "~", StringComparison.Ordinal);
        var canonical = string.Join("&", keys.Select(k => $"{Encode(k!)}={Encode(form[k!] ?? "")}"));
        var expected = SmokeHelpers.Md5Hex(canonical + "&sign_key=0c2d71b9d3aee3947c59a7480df05e85");
        SmokeHelpers.Check(string.Equals(actualSig, expected, StringComparison.OrdinalIgnoreCase),
            $"Baidu getuinfo sig mismatch: actual={actualSig} expected={expected}");
    }

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
}
