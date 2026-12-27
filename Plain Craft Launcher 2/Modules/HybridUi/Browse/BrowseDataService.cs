using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.Minecraft.Launcher;

namespace PCL;

/// <summary>原生浏览页数据与下载跳板服务，完全脱离 WebView2。</summary>
internal sealed class BrowseDataService : IDisposable
{
    private CancellationTokenSource _lifetime = new();
    private readonly HttpClient _quarkListHttp = new(new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HttpClient _xyeHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(30) };

    private PlatformPackClient? _platformCatalog;
    private XyeBbsCatalog? _xyeCatalog;
    private bool _openingDownload;
    private bool _disposed;

    private readonly BoundedLruCache<string, string> _translations = new(32);
    private readonly BoundedLruCache<string, IReadOnlyList<BrowseCategory>> _platformCategories = new(12);
    private readonly BoundedLruCache<string, IReadOnlyList<McmodCategory>> _mcmodCategories = new(4);

    public async Task<IReadOnlyList<BrowseCategory>> GetPlatformCategoriesAsync(string source, string resourceType, CancellationToken ct = default)
    {
        var key = source + ":" + resourceType;
        if (_platformCategories.TryGetValue(key, out var cached)) return cached;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        linked.CancelAfter(TimeSpan.FromSeconds(45));
        _platformCatalog ??= new PlatformPackClient((uri, token) =>
            Task.Run(() => ModDownload.DlModRequest(uri.AbsoluteUri), token).WaitAsync(token));
        var items = await _platformCatalog.GetCategoriesAsync(source, resourceType, linked.Token);
        _platformCategories[key] = items;
        return items;
    }

    public Task<IReadOnlyList<McmodCategory>> GetMcmodCategoriesAsync(string resourceType, CancellationToken ct = default)
    {
        if (resourceType == "modpack")
            return Task.FromResult(McmodCatalog.ModpackCategories);
        if (_mcmodCategories.TryGetValue(resourceType, out var cached))
            return Task.FromResult(cached);
        return FetchMcmodCategoriesAsync(resourceType, ct);
    }

    private async Task<IReadOnlyList<McmodCategory>> FetchMcmodCategoriesAsync(string resourceType, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        var items = await McmodModpackService.SharedCatalog.GetCategoriesAsync(resourceType, linked.Token);
        _mcmodCategories[resourceType] = items;
        return items;
    }

    public bool TryGetCachedMcmodCategories(string resourceType, out IReadOnlyList<McmodCategory> categories)
    {
        if (resourceType == "modpack")
        {
            categories = McmodCatalog.ModpackCategories;
            return true;
        }
        return _mcmodCategories.TryGetValue(resourceType, out categories!);
    }

    public bool TryGetCachedTranslation(string source, string projectId, out string translated)
        => _translations.TryGetValue(source + ":" + projectId, out translated!);

    public async Task<PlatformPackPage> GetPlatformPageAsync(
        string source, int page, string query, string minecraft, string loader, string sort,
        string resourceType, string category, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        linked.CancelAfter(TimeSpan.FromSeconds(55));
        _platformCatalog ??= new PlatformPackClient((uri, token) =>
            Task.Run(() => ModDownload.DlModRequest(uri.AbsoluteUri), token).WaitAsync(token));
        return await _platformCatalog.GetPageAsync(source, page, query, minecraft, loader, sort, linked.Token, resourceType, category);
    }

    public async Task<PlatformPack> GetPlatformDetailAsync(string source, string id, string resourceType, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        linked.CancelAfter(TimeSpan.FromSeconds(55));
        _platformCatalog ??= new PlatformPackClient((uri, token) =>
            Task.Run(() => ModDownload.DlModRequest(uri.AbsoluteUri), token).WaitAsync(token));
        return await _platformCatalog.GetDetailAsync(source, id, linked.Token, resourceType);
    }

    public async Task<McmodPage> GetMcmodPageAsync(
        int page, string minecraft, string loader, int category, string resourceType, string sort, CancellationToken ct = default)
        => (await GetMcmodPageWithFallbackAsync(page, minecraft, loader, category, resourceType, sort, ct)).Page;

    public async Task<(McmodPage Page, string? Notice)> GetMcmodPageWithFallbackAsync(
        int page, string minecraft, string loader, int category, string resourceType, string sort, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        try
        {
            var result = await McmodModpackService.SharedCatalog.GetPageAsync(page, linked.Token, minecraft, loader, category, resourceType, sort);
            if (result.Categories.Count > 0) _mcmodCategories[resourceType] = result.Categories;
            if (resourceType == "modpack") McmodModpackService.RememberListSummaries(result.Items);
            return (result, null);
        }
        catch (OperationCanceledException) when (linked.Token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (resourceType == "modpack")
            {
                var (cached, totalPages) = McmodModpackService.ListCachedPacks(page, 24, minecraft, loader, category, sort);
                if (cached.Count > 0)
                    return (new McmodPage(page, totalPages, cached), $"{ex.Message} 当前已自动展示本地缓存条目。");
            }
            throw;
        }
    }

    public async Task<McmodPage> SearchMcmodModpacksAsync(string query, int page = 1, CancellationToken ct = default)
        => (await SearchMcmodModpacksWithFallbackAsync(query, page, ct)).Page;

    public async Task<(McmodPage Page, string? Notice)> SearchMcmodModpacksWithFallbackAsync(string query, int page = 1, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        try
        {
            var result = await McmodModpackService.SharedCatalog.SearchModpacksPageAsync(query, page, linked.Token);
            McmodModpackService.RememberListSummaries(result.Items);
            if (page == 1)
            {
                var cached = McmodModpackService.SearchCachedPacks(query, 15);
                if (cached.Count > 0)
                {
                    var merged = result.Items.ToList();
                    var seen = new HashSet<int>(merged.Select(p => p.WikiId));
                    foreach (var item in cached)
                    {
                        if (seen.Add(item.WikiId)) merged.Add(item);
                    }
                    return (result with { Items = merged }, null);
                }
            }
            return (result, null);
        }
        catch (OperationCanceledException) when (linked.Token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (page == 1)
            {
                var cached = McmodModpackService.SearchCachedPacks(query, 30);
                if (cached.Count > 0)
                    return (new McmodPage(1, 1, cached), $"{ex.Message} 当前已自动展示本地缓存条目。");
            }
            throw;
        }
    }

    public async Task<McmodPack> GetMcmodDetailAsync(int wikiId, string resourceType, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        return await McmodModpackService.SharedCatalog.GetDetailAsync(wikiId, linked.Token, resourceType);
    }

    public async Task<string> TranslateAsync(string source, string projectId, CancellationToken ct = default)
    {
        if (source is not ("curseforge" or "modrinth")) throw new ArgumentException("只翻译 CurseForge 与 Modrinth 条目。");
        PlatformPackCatalog.ValidateId(source, projectId);
        var key = source + ":" + projectId;
        if (_translations.TryGetValue(key, out var cached)) return cached;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        linked.CancelAfter(TimeSpan.FromSeconds(30));
        var address = $"https://mod.mcimirror.top/translate/{source}/{Uri.EscapeDataString(projectId)}";
        var json = await Task.Run(() => ModDownload.DlModRequest(address), linked.Token).WaitAsync(linked.Token);
        if (json.Length > 200_000) throw new InvalidDataException("翻译结果超过大小上限。");
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("翻译结果不是 JSON 对象。");
        var text = root["translated"]?.ToString()?.Trim() ?? "";
        if (text.Length == 0) throw new InvalidDataException("翻译服务没有返回译文。");
        if (text.Length > 8000) text = text[..8000];
        _translations[key] = text;
        return text;
    }

    public async Task<IReadOnlyList<BrowseServerItem>> FetchMcListsServersAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        linked.CancelAfter(TimeSpan.FromSeconds(15));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.mclists.cn/");
        using var response = await http.GetAsync("https://www.mclists.cn/api/v2/servers?page=1&limit=50&sort=recommended", linked.Token);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(linked.Token));
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("MCLists 没有返回服务器数组。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<BrowseServerItem>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = JsonText(item, "name");
            var address = JsonText(item, "endpoint");
            if (address.Length == 0) address = JsonText(item, "address");
            var website = JsonText(item, "url");
            if (name.Length is < 1 or > 120 || address.Length is < 1 or > 253 || !seen.Add(address)) continue;
            if (!website.StartsWith("https://www.mclists.cn/", StringComparison.OrdinalIgnoreCase)) website = "https://www.mclists.cn/";
            var version = JsonText(item, "version");
            var category = item.TryGetProperty("category", out var catNode) && catNode.ValueKind == JsonValueKind.Object ? JsonText(catNode, "name") : "";
            var description = JsonText(item, "description");
            if (description.Length == 0) description = string.Join(" · ", new[] { category, version }.Where(p => p.Length > 0));
            items.Add(new BrowseServerItem
            {
                Id = "mclists-" + JsonText(item, "sid"),
                Name = name,
                Description = description,
                Website = website,
                Address = address,
                Minecraft = version,
                Source = "mclists"
            });
        }
        return items;
    }

    public async Task<XyeBbsListing> ResolveXyeVersionsAsync(BrowseItem detail, string url, CancellationToken ct = default)
    {
        if (detail.ResourceType != "modpack") throw new InvalidDataException("只有整合包可以从 XyeBBS 进入夸克下载。");
        var page = XyeBbsCatalog.MatchPage(detail.Links.Select(l => l.Url), url)
            ?? throw new InvalidDataException("这个整合包没有对应的 XyeBBS 下载页。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        _xyeCatalog ??= new XyeBbsCatalog(_xyeHttp);
        return await _xyeCatalog.ListAsync(page, linked.Token);
    }

    public async Task<(string ShareUrl, QuarkShareListing Listing)> ListQuarkEntriesAsync(
        BrowseItem detail, string shareId, string? xyeUrl, string path, CancellationToken ct = default)
    {
        if (detail.ResourceType != "modpack") throw new InvalidDataException("只有整合包可以在启动器里选择夸克版本。");
        if (path.Length > 4096) throw new InvalidDataException("夸克目录无效。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        string? shareUrl;
        if (!string.IsNullOrEmpty(xyeUrl))
        {
            var page = XyeBbsCatalog.MatchPage(detail.Links.Select(l => l.Url), xyeUrl)
                ?? throw new InvalidDataException("这个整合包没有对应的 XyeBBS 下载页。");
            _xyeCatalog ??= new XyeBbsCatalog(_xyeHttp);
            var listing = await _xyeCatalog.ListAsync(page, linked.Token);
            shareUrl = QuarkClientLaunch.MatchShare(listing.Versions.Select(v => v.ShareUrl), shareId);
        }
        else
        {
            shareUrl = QuarkClientLaunch.MatchShare(detail.Links.Select(l => l.Url), shareId);
        }
        if (shareUrl is null) throw new InvalidDataException("未找到匹配的夸克分享链接。");
        var store = new QuarkOpenSessionStore(PCL.Core.App.Basics.ExecutableDirectory);
        var session = store.Load();
        if (session?.IsReusable == true)
        {
            try
            {
                var client = new QuarkOpenClient(_quarkListHttp);
                client.SessionRefreshed += store.Save;
                var official = await client.ListShareAsync(session, shareUrl, path, linked.Token);
                return (shareUrl, official);
            }
            catch (OperationCanceledException) when (linked.Token.IsCancellationRequested) { throw; }
            catch (Exception) { }
        }
        var quarkListing = await new QuarkPackClient(_quarkListHttp).ListAsync(shareUrl, path, linked.Token);
        return (shareUrl, quarkListing);
    }

    public async Task<NetdiskShareListing> ListNetdiskEntriesAsync(
        BrowseItem detail, NetdiskShareLink link, string path, string? passcode, CancellationToken ct = default)
    {
        if (detail.ResourceType != "modpack") throw new InvalidDataException("只有整合包可以在启动器里选择网盘版本。");
        if (path.Length > 4096) throw new InvalidDataException("网盘目录无效。");
        if (link is null || link.Kind == NetdiskProviderKind.None) throw new InvalidDataException("网盘分享链接无效。");
        var effectiveLink = !string.IsNullOrWhiteSpace(passcode) ? link.WithPasscode(passcode) : link;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        switch (effectiveLink.Kind)
        {
            case NetdiskProviderKind.Quark:
            {
                var store = new QuarkOpenSessionStore(PCL.Core.App.Basics.ExecutableDirectory);
                var adapter = new QuarkNetdiskAdapter(new QuarkOpenClient(_quarkListHttp), new QuarkPackClient(_quarkListHttp), store);
                return await adapter.ListShareAsync(effectiveLink, path, linked.Token).ConfigureAwait(false);
            }
            case NetdiskProviderKind.Pan123:
            {
                var store = new Pan123SessionStore(PCL.Core.App.Basics.ExecutableDirectory);
                var client = new Pan123Client(_quarkListHttp);
                client.SessionRefreshed += store.Save;
                return await client.ListShareAsync(effectiveLink, path, store.Load(), linked.Token).ConfigureAwait(false);
            }
            case NetdiskProviderKind.Baidu:
            {
                var store = new BaiduSessionStore(PCL.Core.App.Basics.ExecutableDirectory);
                var client = new BaiduNetdiskClient(_quarkListHttp);
                return await client.ListShareAsync(effectiveLink, path, store.Load(), linked.Token).ConfigureAwait(false);
            }
            default:
                throw new InvalidDataException("不支持的网盘类型。");
        }
    }

    public async Task<bool> OpenNativeDownloadAsync(BrowseItem item, FormMain form, Action hideBrowse)
    {
        if (_openingDownload) throw new InvalidOperationException("正在打开资源版本列表，请稍候。");
        _openingDownload = true;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(55));
            var token = deadline.Token;
            var compType = ResourceCompType(item.ResourceType);

            if (item.Source == "mcmod")
            {
                var fromCf = McmodCatalog.IsCurseForgeResource(item.CurseForgeUrl, item.ResourceType);
                var fromMr = McmodCatalog.IsModrinthResource(item.ModrinthUrl, item.ResourceType);
                if (!fromCf && !fromMr)
                    throw new InvalidDataException("此资源没有对应类型的 CurseForge / Modrinth 项目，请使用作者链接手动下载。");
                var url = fromCf ? item.CurseForgeUrl : item.ModrinthUrl;
                var projectId = await Task.Run(() => ModComp.ResolveLinkToProjectId(url), token);
                if (string.IsNullOrEmpty(projectId))
                    throw new InvalidDataException("关联平台未返回项目，可打开作者链接手动下载。");
                var projects = await (fromCf
                    ? ModComp.CompRequest.GetListByIdsFromCurseforgeAsync([projectId])
                    : ModComp.CompRequest.GetListByIdsFromModrinthAsync([projectId])).WaitAsync(token);
                var project = projects.FirstOrDefault(p => p.Type == compType && p.FromCurseForge == fromCf)
                    ?? throw new InvalidDataException("关联平台项目类型不符或不可用，可打开作者链接手动下载。");
                await form.Dispatcher.InvokeAsync(() =>
                {
                    if (_disposed || form.PanMsgBackground.Visibility == System.Windows.Visibility.Visible) return;
                    hideBrowse();
                    form.PageChange(new FormMain.PageStackData
                    {
                        page = FormMain.PageType.CompDetail,
                        additional = (project, new List<string>(), string.Empty, ModComp.CompLoaderType.Any, compType, null!)
                    });
                });
                return true;
            }

            if (item.Source is "curseforge" or "modrinth")
            {
                var isCf = item.Source == "curseforge";
                var projects = await (isCf
                    ? ModComp.CompRequest.GetListByIdsFromCurseforgeAsync([item.ProjectId])
                    : ModComp.CompRequest.GetListByIdsFromModrinthAsync([item.ProjectId])).WaitAsync(token);
                var project = projects.FirstOrDefault(p => p.Id == item.ProjectId && p.Type == compType && p.FromCurseForge == isCf)
                    ?? throw new InvalidDataException("平台未返回对应资源的下载信息，请打开项目网站查看。");
                if (item.ResourceType == "plugin")
                {
                    var selected = ServerPluginDownloads.Pick(item.MinecraftVersions);
                    if (selected is null) return false;
                    ServerPluginDownloads.PreferredServerId = selected.Id;
                    await form.Dispatcher.InvokeAsync(() =>
                    {
                        if (_disposed || form.PanMsgBackground.Visibility == System.Windows.Visibility.Visible) return;
                        hideBrowse();
                        form.PageChange(new FormMain.PageStackData
                        {
                            page = FormMain.PageType.CompDetail,
                            additional = (project, new List<string>(), selected.MinecraftVersion, ModComp.CompLoaderType.Any, ModComp.CompType.Plugin,
                                PCL.Core.Minecraft.Server.ServerPluginTargets.PluginsDirectory(ServerUi.Manager, selected))
                        });
                    });
                    return true;
                }
                await form.Dispatcher.InvokeAsync(() =>
                {
                    if (_disposed || form.PanMsgBackground.Visibility == System.Windows.Visibility.Visible) return;
                    hideBrowse();
                    form.PageChange(new FormMain.PageStackData
                    {
                        page = FormMain.PageType.CompDetail,
                        additional = (project, new List<string>(), string.Empty, ModComp.CompLoaderType.Any, compType, null!)
                    });
                });
                return true;
            }

            return false;
        }
        finally
        {
            _openingDownload = false;
        }
    }

    public static ModComp.CompType ResourceCompType(string resourceType) => BrowseResourceTypes.Validate(resourceType) switch
    {
        "datapack" => ModComp.CompType.DataPack,
        "world" => ModComp.CompType.World,
        "shader" => ModComp.CompType.Shader,
        "resourcepack" => ModComp.CompType.ResourcePack,
        "plugin" => ModComp.CompType.Plugin,
        _ => ModComp.CompType.ModPack
    };

    private static string JsonText(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => (value.GetString() ?? "").Trim(),
            JsonValueKind.Number => value.GetRawText(),
            _ => ""
        };
    }

    public void TrimCaches()
    {
        McmodModpackService.TrimMemory();
        _platformCatalog?.TrimCache();
        _translations.Clear();
        _platformCategories.Clear();
        _mcmodCategories.Clear();
    }

    public void CancelPending()
    {
        try
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        }
        catch { }
        _lifetime = new CancellationTokenSource();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _lifetime.Cancel(); } catch { }
        _lifetime.Dispose();
        _quarkListHttp.Dispose();
        _xyeHttp.Dispose();
        TrimCaches();
    }
}
