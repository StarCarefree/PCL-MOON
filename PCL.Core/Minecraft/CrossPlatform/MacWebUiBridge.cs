using PCL.Core.App;
using PCL.Core.Minecraft.Launcher;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.CrossPlatform;

public sealed class MacWebUiBridgeOptions
{
    public HttpClient? HttpClient { get; init; }
    public Func<Uri, CancellationToken, Task<string>>? PlatformFetcher { get; init; }
    public string MinecraftDirectory { get; init; } = string.Empty;
    public IReadOnlyList<McInstanceInfo> InitialInstances { get; init; } = [];
    public McLauncherAccount? InitialAccount { get; init; }
    public string Language { get; init; } = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
    public string Version { get; init; } = Basics.VersionName;
    public string Branch { get; init; } = Basics.VersionBranch;
    public string RuntimeVersion { get; init; } = "WKWebView";
    public bool BundledRuntime { get; init; } = true;
    public IReadOnlyList<string> CatalogUrls { get; init; } = [];
    public string QuarkServiceUrl { get; init; } = string.Empty;
}

public sealed class MacWebUiBridge : IDisposable
{
    private const int MaxUplinkMessageLength = 131_072;
    private static readonly JsonSerializerOptions _CamelJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly PlatformPackClient _platformClient;
    private readonly McmodCatalog _mcmodCatalog;
    private readonly PackCatalogClient _catalogClient;

    private string _minecraftDirectory;
    private IReadOnlyList<McInstanceInfo> _instances;
    private McLauncherAccount? _account;
    private string _selectedId = PackCatalog.StarRailId;
    private IReadOnlyList<PackDefinition> _packs = [PackCatalog.BuiltIn];
    private IReadOnlyList<ServerDefinition> _servers = [];
    private string[] _catalogUrls;
    private string _catalogSource = string.Empty;
    private string _quarkServiceUrl;
    private string _language;
    private readonly string _version;
    private readonly string _branch;
    private readonly string _runtimeVersion;
    private readonly bool _bundledRuntime;
    private bool _gameRunning;
    private bool _busy;
    private string _phase = "就绪";
    private double _progress;
    private string _error = string.Empty;
    private bool _disposed;

    public MacWebUiBridge(MacWebUiBridgeOptions? options = null)
    {
        options ??= new MacWebUiBridgeOptions();
        if (options.HttpClient is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _ownsHttpClient = true;
        }
        else
        {
            _http = options.HttpClient;
            _ownsHttpClient = false;
        }

        var fetcher = options.PlatformFetcher ?? ((uri, ct) => _http.GetStringAsync(uri, ct));
        _platformClient = new PlatformPackClient(fetcher);
        _mcmodCatalog = new McmodCatalog(_http);
        _catalogClient = new PackCatalogClient(_http);

        _minecraftDirectory = options.MinecraftDirectory;
        _instances = options.InitialInstances;
        _account = options.InitialAccount;
        _language = string.IsNullOrWhiteSpace(options.Language) ? "zh" : options.Language;
        _version = string.IsNullOrWhiteSpace(options.Version) ? "1.0.0" : options.Version;
        _branch = string.IsNullOrWhiteSpace(options.Branch) ? "macOS" : options.Branch;
        _runtimeVersion = options.RuntimeVersion;
        _bundledRuntime = options.BundledRuntime;
        _catalogUrls = PackCatalogSources.Normalize(options.CatalogUrls);
        _quarkServiceUrl = options.QuarkServiceUrl;
    }

    public event EventHandler<string>? DownlinkMessageReady;
    public event EventHandler<string>? NativeNavigationRequested;
    public event EventHandler<string>? ExternalUrlRequested;
    public event EventHandler<PlatformPack>? PlatformDownloadRequested;
    public event EventHandler<McmodPack>? McmodDownloadRequested;
    public event EventHandler<string>? LauncherActionRequested;

    public string SelectedId => _selectedId;
    public IReadOnlyList<PackDefinition> CatalogPacks => _packs;

    public void UpdateHostState(
        string? minecraftDirectory = null,
        IReadOnlyList<McInstanceInfo>? instances = null,
        McLauncherAccount? account = null,
        bool? gameRunning = null,
        bool? busy = null,
        string? phase = null,
        double? progress = null,
        string? language = null,
        string? error = null)
    {
        if (minecraftDirectory is not null) _minecraftDirectory = minecraftDirectory;
        if (instances is not null) _instances = instances;
        if (account is not null) _account = account;
        if (gameRunning.HasValue) _gameRunning = gameRunning.Value;
        if (busy.HasValue) _busy = busy.Value;
        if (phase is not null) _phase = phase;
        if (progress.HasValue) _progress = Math.Clamp(progress.Value, 0d, 1d);
        if (language is not null) _language = language;
        if (error is not null) _error = error;
    }

    public string BuildBootstrapMessage() =>
        new JsonObject
        {
            ["type"] = "bootstrap",
            ["primaryUi"] = "native",
            ["view"] = "browse",
            ["language"] = _language,
            ["version"] = _version,
            ["branch"] = _branch,
            ["runtimeVersion"] = _runtimeVersion,
            ["bundledRuntime"] = _bundledRuntime
        }.ToJsonString();

    public string BuildBrowseMessage()
    {
        var instancesArray = new JsonArray();
        foreach (var inst in _instances)
        {
            var instanceId = "instance:" + inst.Id;
            instancesArray.Add(new JsonObject
            {
                ["id"] = instanceId,
                ["name"] = inst.Id,
                ["version"] = $"{inst.MinecraftVersion} · {inst.LoaderType}",
                ["minecraft"] = inst.MinecraftVersion,
                ["vanilla"] = inst.LoaderType == McModLoaderType.Vanilla,
                ["running"] = false,
                ["session"] = "",
                ["linkState"] = "",
                ["linkAddress"] = "",
                ["selected"] = _selectedId == instanceId
            });
        }

        var presetsArray = new JsonArray();
        foreach (var pack in _packs)
        {
            presetsArray.Add(new JsonObject
            {
                ["id"] = pack.Id,
                ["name"] = pack.Name,
                ["description"] = pack.Description,
                ["version"] = pack.Version,
                ["author"] = pack.Author,
                ["loader"] = pack.Loader,
                ["updateVersion"] = "",
                ["installedVersion"] = "",
                ["minecraft"] = pack.Minecraft,
                ["icon"] = pack.Icon,
                ["background"] = pack.Background,
                ["downloadUrl"] = pack.DownloadUrl,
                ["shareUrl"] = pack.ShareUrl,
                ["installed"] = false,
                ["updateAvailable"] = false
            });
        }

        var serversArray = new JsonArray();
        foreach (var server in _servers.Where(static s => !s.Directory && !s.Local))
        {
            serversArray.Add(new JsonObject
            {
                ["id"] = server.Id,
                ["name"] = server.Name,
                ["description"] = server.Description,
                ["address"] = server.Address,
                ["minecraft"] = server.Minecraft,
                ["vanilla"] = server.Vanilla,
                ["icon"] = server.Icon,
                ["website"] = server.Website,
                ["source"] = server.Source
            });
        }

        var accountTypeText = _account?.Type switch
        {
            McAccountType.Microsoft => "Microsoft / Mojang",
            McAccountType.Offline => "离线账号",
            _ => "点击登录"
        };

        var launcher = new JsonObject
        {
            ["account"] = new JsonObject
            {
                ["name"] = _account?.PlayerName ?? "未登录",
                ["type"] = accountTypeText,
                ["avatar"] = ""
            },
            ["directory"] = _minecraftDirectory,
            ["instances"] = instancesArray,
            ["presets"] = presetsArray,
            ["servers"] = serversArray,
            ["selected"] = _selectedId,
            ["task"] = new JsonObject
            {
                ["busy"] = _busy,
                ["gameRunning"] = _gameRunning,
                ["phase"] = _gameRunning ? "游戏运行中" : _phase,
                ["indeterminate"] = false,
                ["progress"] = _progress,
                ["scope"] = "library",
                ["error"] = _error
            },
            ["config"] = new JsonObject
            {
                ["disableAds"] = false,
                ["catalogUrl"] = _catalogUrls.FirstOrDefault() ?? "",
                ["catalogUrls"] = new JsonArray(_catalogUrls.Select(static u => (JsonNode?)JsonValue.Create(u)).ToArray()),
                ["catalogSource"] = _catalogSource,
                ["quarkServiceUrl"] = _quarkServiceUrl,
                ["catalogDefaultActive"] = _catalogUrls.Length == 0,
                ["catalogDefaultUrls"] = new JsonArray(PackCatalogSources.DefaultUrls.Select(static u => (JsonNode?)JsonValue.Create(u)).ToArray()),
                ["quarkAuthorized"] = false
            }
        };

        return new JsonObject
        {
            ["type"] = "browse",
            ["launcher"] = launcher
        }.ToJsonString();
    }

    public Task<PlatformPackPage> SearchPlatformAsync(
        string source,
        int page = 1,
        string query = "",
        string minecraft = "",
        string loader = "",
        string sort = "relevance",
        string resourceType = "modpack",
        string category = "",
        CancellationToken cancellationToken = default) =>
        _platformClient.GetPageAsync(source, page, query, minecraft, loader, sort, cancellationToken, resourceType, category);

    public Task<PlatformPack> GetPlatformDetailAsync(
        string source,
        string id,
        string resourceType = "modpack",
        CancellationToken cancellationToken = default) =>
        _platformClient.GetDetailAsync(source, id, cancellationToken, resourceType);

    public Task<McmodPage> SearchMcmodAsync(
        int page = 1,
        string minecraft = "",
        string loader = "",
        int category = 0,
        string resourceType = "modpack",
        string sort = "",
        CancellationToken cancellationToken = default) =>
        _mcmodCatalog.GetPageAsync(page, cancellationToken, minecraft, loader, category, resourceType, sort);

    public async Task<PackCatalogResult> FetchCatalogAsync(
        IEnumerable<string>? sources = null,
        CancellationToken cancellationToken = default)
    {
        var effective = PackCatalogSources.Effective(sources?.ToArray() ?? _catalogUrls);
        var result = await _catalogClient.FetchAsync(effective, cancellationToken).ConfigureAwait(false);
        _catalogSource = result.SourceUrl;
        var merged = new List<PackDefinition>(result.Packs);
        if (merged.All(static p => p.Id != PackCatalog.StarRailId))
            merged.Insert(0, PackCatalog.BuiltIn);
        _packs = merged;
        _servers = result.Servers;
        return result;
    }

    public async Task<IReadOnlyList<string>> HandleMessageAsync(
        string jsonMessage,
        CancellationToken cancellationToken = default)
    {
        var replies = new List<string>();

        void Emit(string json)
        {
            replies.Add(json);
            DownlinkMessageReady?.Invoke(this, json);
        }

        if (string.IsNullOrWhiteSpace(jsonMessage) || jsonMessage.Length > MaxUplinkMessageLength)
        {
            Emit(BuildErrorMessage("无效或过长的桥接消息。"));
            return replies;
        }

        JsonObject? message;
        try
        {
            message = JsonNode.Parse(jsonMessage) as JsonObject;
        }
        catch (JsonException ex)
        {
            Emit(BuildErrorMessage($"JSON 解析失败：{ex.Message}"));
            return replies;
        }

        if (message is null)
        {
            Emit(BuildErrorMessage("桥接消息必须是 JSON 对象。"));
            return replies;
        }

        var type = ReadString(message, "type") ?? string.Empty;
        try
        {
            switch (type)
            {
                case "status":
                    Emit(new JsonObject
                    {
                        ["type"] = "status",
                        ["presented"] = true,
                        ["primaryUi"] = "native",
                        ["platform"] = OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "windows"
                    }.ToJsonString());
                    break;

                case "bootstrap":
                    Emit(BuildBootstrapMessage());
                    Emit(BuildBrowseMessage());
                    break;

                case "launcher":
                    await HandleLauncherMessageAsync(message, cancellationToken).ConfigureAwait(false);
                    Emit(BuildBrowseMessage());
                    break;

                case "platform":
                    Emit(await HandlePlatformMessageAsync(message, cancellationToken).ConfigureAwait(false));
                    break;

                case "mcmod":
                    Emit(await HandleMcmodMessageAsync(message, cancellationToken).ConfigureAwait(false));
                    break;

                case "native":
                    var page = ReadString(message, "page") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(page))
                        NativeNavigationRequested?.Invoke(this, page);
                    break;

                case "openExternal":
                    var url = ReadString(message, "url");
                    if (Uri.TryCreate(url, UriKind.Absolute, out var extUri) &&
                        extUri.Scheme is "http" or "https")
                        ExternalUrlRequested?.Invoke(this, extUri.AbsoluteUri);
                    break;

                default:
                    Emit(BuildErrorMessage($"不支持的消息类型：{type}"));
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Emit(BuildErrorMessage(ex.Message));
        }

        return replies;
    }

    private async Task HandleLauncherMessageAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var operation = ReadString(message, "operation") ?? string.Empty;
        switch (operation)
        {
            case "select":
                var id = ReadString(message, "id");
                if (!string.IsNullOrWhiteSpace(id))
                    _selectedId = id;
                break;

            case "refresh":
                if (!string.IsNullOrWhiteSpace(_minecraftDirectory) && Directory.Exists(_minecraftDirectory))
                    _instances = McInstanceCatalog.ScanInstances(_minecraftDirectory);
                if (_catalogUrls.Length > 0)
                {
                    try { await FetchCatalogAsync(_catalogUrls, cancellationToken).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { _error = ex.Message; }
                }
                break;

            case "configure":
                var urls = message["catalogUrls"] is JsonArray arr
                    ? arr.Select(static n => n?.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : string.Empty)
                    : null;
                var legacy = ReadString(message, "catalogUrl") ?? string.Empty;
                _catalogUrls = PackCatalogSources.Normalize(urls, legacy);
                if (message["quarkServiceUrl"] is not null)
                    _quarkServiceUrl = ReadString(message, "quarkServiceUrl") ?? string.Empty;
                break;

            default:
                if (!string.IsNullOrWhiteSpace(operation))
                    LauncherActionRequested?.Invoke(this, operation);
                break;
        }
    }

    private async Task<string> HandlePlatformMessageAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var operation = ReadString(message, "operation") ?? string.Empty;
        var source = ReadString(message, "source") ?? string.Empty;
        var requestId = ReadString(message, "requestId") ?? string.Empty;
        var id = ReadString(message, "id") ?? string.Empty;
        var page = ReadInt(message, "page", 1);
        var resourceType = ReadString(message, "resourceType") ?? "modpack";
        var category = ReadString(message, "category") ?? string.Empty;

        JsonObject Stamp(JsonObject reply)
        {
            reply["source"] = source;
            reply["requestId"] = requestId;
            reply["id"] = id;
            reply["page"] = page;
            reply["resourceType"] = resourceType;
            reply["category"] = category;
            return reply;
        }

        try
        {
            if (operation is not ("list" or "detail" or "download" or "categories"))
                throw new ArgumentException($"不支持的平台操作：{operation}");

            PlatformPackCatalog.ValidateSource(source);
            BrowseResourceTypes.RequireSupported(source, resourceType);
            if (requestId.Length is < 1 or > 128)
                throw new ArgumentException("缺少有效的浏览请求标识。");

            if (operation == "categories")
            {
                var cats = await _platformClient.GetCategoriesAsync(source, resourceType, cancellationToken).ConfigureAwait(false);
                return Stamp(new JsonObject
                {
                    ["type"] = "platformCategories",
                    ["items"] = JsonSerializer.SerializeToNode(cats, _CamelJson)
                }).ToJsonString();
            }

            if (operation == "list")
            {
                var result = await _platformClient.GetPageAsync(
                    source,
                    page,
                    ReadString(message, "query") ?? string.Empty,
                    ReadString(message, "minecraft") ?? string.Empty,
                    ReadString(message, "loader") ?? string.Empty,
                    ReadString(message, "sort") ?? "relevance",
                    cancellationToken,
                    resourceType,
                    category).ConfigureAwait(false);

                return Stamp(new JsonObject
                {
                    ["type"] = "platformList",
                    ["totalPages"] = result.TotalPages,
                    ["items"] = JsonSerializer.SerializeToNode(result.Items, _CamelJson)
                }).ToJsonString();
            }

            var detail = await _platformClient.GetDetailAsync(source, id, cancellationToken, resourceType).ConfigureAwait(false);
            if (operation == "download")
                PlatformDownloadRequested?.Invoke(this, detail);

            return Stamp(new JsonObject
            {
                ["type"] = "platformDetail",
                ["item"] = JsonSerializer.SerializeToNode(detail, _CamelJson)
            }).ToJsonString();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Stamp(new JsonObject
            {
                ["type"] = "platformError",
                ["operation"] = operation,
                ["message"] = ex.Message
            }).ToJsonString();
        }
    }

    private async Task<string> HandleMcmodMessageAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var operation = ReadString(message, "operation") ?? string.Empty;
        var page = ReadInt(message, "page", 1);
        var id = ReadInt(message, "id", 0);
        var minecraft = ReadString(message, "minecraft") ?? string.Empty;
        var loader = ReadString(message, "loader") ?? string.Empty;
        var category = ReadInt(message, "category", 0);
        var sort = ReadString(message, "sort") ?? string.Empty;
        var requestId = ReadString(message, "requestId") ?? string.Empty;
        var resourceType = ReadString(message, "resourceType") ?? "modpack";

        JsonObject Stamp(JsonObject reply)
        {
            reply["resourceType"] = resourceType;
            reply["requestId"] = requestId;
            return reply;
        }

        try
        {
            if (operation is not ("list" or "detail" or "links" or "categories" or "download"))
                throw new ArgumentException($"不支持的百科操作：{operation}");

            BrowseResourceTypes.RequireSupported("mcmod", resourceType);

            if (operation == "categories")
            {
                var items = await _mcmodCatalog.GetCategoriesAsync(resourceType, cancellationToken).ConfigureAwait(false);
                return Stamp(new JsonObject
                {
                    ["type"] = "mcmodCategories",
                    ["items"] = JsonSerializer.SerializeToNode(items, _CamelJson)
                }).ToJsonString();
            }

            if (operation == "list")
            {
                var result = await _mcmodCatalog.GetPageAsync(page, cancellationToken, minecraft, loader, category, resourceType, sort)
                    .ConfigureAwait(false);
                return Stamp(new JsonObject
                {
                    ["type"] = "mcmodList",
                    ["page"] = result.Page,
                    ["totalPages"] = result.TotalPages,
                    ["categories"] = JsonSerializer.SerializeToNode(result.Categories, _CamelJson),
                    ["items"] = JsonSerializer.SerializeToNode(result.Items, _CamelJson)
                }).ToJsonString();
            }

            var detail = await _mcmodCatalog.GetDetailAsync(id, cancellationToken, resourceType).ConfigureAwait(false);
            if (operation == "download")
                McmodDownloadRequested?.Invoke(this, detail);

            return Stamp(new JsonObject
            {
                ["type"] = operation == "links" ? "mcmodLinks" : "mcmodDetail",
                ["id"] = id,
                ["item"] = JsonSerializer.SerializeToNode(detail, _CamelJson)
            }).ToJsonString();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Stamp(new JsonObject
            {
                ["type"] = "mcmodError",
                ["operation"] = operation,
                ["page"] = page,
                ["id"] = id,
                ["message"] = ex.Message
            }).ToJsonString();
        }
    }

    private static string BuildErrorMessage(string message) =>
        new JsonObject
        {
            ["type"] = "error",
            ["message"] = message
        }.ToJsonString();

    private static string? ReadString(JsonObject obj, string key) =>
        obj[key] is JsonValue val && val.TryGetValue<string>(out var s) ? s : null;

    private static int ReadInt(JsonObject obj, string key, int fallback) =>
        obj[key] is JsonValue val && val.TryGetValue<int>(out var n) ? n : fallback;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttpClient)
            _http.Dispose();
    }
}
