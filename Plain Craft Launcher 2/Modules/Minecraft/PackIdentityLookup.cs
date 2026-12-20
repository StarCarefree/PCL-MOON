using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
 using PCL.Core.App;
 using PCL.Core.Minecraft.Launcher;

namespace PCL;

internal static class PackIdentityLookup
{
    public static PackIdentity ResolveInstalled(McInstance instance)
    {
        var path = instance.PathInstance;
        var existing = PackIdentityStore.TryRead(path);
        var source = States.Instance.ModpackSource[path] ?? existing?.Source ?? "";
        var id = States.Instance.ModpackId[path] ?? "";
        var actualMinecraft = instance.Info.VanillaName;
        var manifest = PackCluesReader.ReadInstalled(path) ?? PackCluesReader.ReadInstalled(instance.PathIndie);
        var clues = PackIdentityResolver.InstalledClues(existing, instance.Name, actualMinecraft, manifest);
        if (clues.Version.Length == 0 && existing is null)
            clues = clues with { Version = States.Instance.ModpackVersion[path] ?? "" };
        if (clues.CurseForgeId.Length == 0 && source.Contains("curse", StringComparison.OrdinalIgnoreCase))
            clues = clues with { CurseForgeId = id };
        if (clues.ModrinthId.Length == 0 && source.Contains("modrinth", StringComparison.OrdinalIgnoreCase))
            clues = clues with { ModrinthId = id };
        if (clues.McmodId.Length == 0 && (source == "mcmod" || source == "MC百科"))
            clues = clues with { McmodId = id };
        var resolved = Resolve(clues);
        if (existing is not null && existing.Version != resolved.Version)
            States.Instance.ModpackVersion[path] = resolved.Version;
        return resolved;
    }

    public static PackIdentity Resolve(PackClues clues)
        => ResolveAsync(clues, CancellationToken.None).GetAwaiter().GetResult();

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static readonly McmodCatalog SharedCatalog = new(SharedHttp);
    private static readonly PlatformPackClient SharedPlatform = new((uri, ct) => Task.Run(() => ModDownload.DlModRequest<string>(uri.AbsoluteUri, ct), ct));

    public static async Task<PackIdentity> ResolveAsync(PackClues clues, CancellationToken cancellationToken = default)
    {
        if (clues.Query.Length < 2 && clues.CurseForgeId.Length == 0 && clues.ModrinthId.Length == 0 && clues.McmodId.Length == 0)
            return PackIdentityResolver.Local(clues);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var token = timeout.Token;

        var mcmodTask = ResolveMcmodAsync(clues, token);
        var curseforgeTask = ResolvePlatformAsync(clues, "curseforge", token);
        var modrinthTask = ResolvePlatformAsync(clues, "modrinth", token);
        await Task.WhenAll(mcmodTask, curseforgeTask, modrinthTask).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return PackIdentityResolver.Choose(clues, await mcmodTask, await curseforgeTask, await modrinthTask);
    }

    private static async Task<List<PackCandidate>> ResolveMcmodAsync(PackClues clues, CancellationToken token)
    {
        var result = new List<PackCandidate>();
        try
        {
            if (int.TryParse(clues.McmodId, out var knownWiki) && knownWiki > 0)
            {
                try
                {
                    result.Add(FromMcmod(await SharedCatalog.GetDetailAsync(knownWiki, token).ConfigureAwait(false)));
                    // 已知百科 ID 已是 200 分精确命中，直接返回避免再发搜索触发 1.5s 限流。
                    return result;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { ModBase.Log(ex, "[ModPack] 单个介绍来源失败", ModBase.LogLevel.Debug); }
            }

            if (clues.Query.Length >= 2)
            {
                var hits = (await SharedCatalog.SearchModpacksAsync(clues.Query, token).ConfigureAwait(false)).Select(FromMcmod).ToList();
                var best = hits.OrderByDescending(item => PackIdentityResolver.Score(clues, item)).FirstOrDefault();
                if (best is not null && PackIdentityResolver.Score(clues, best) >= PackIdentityResolver.AcceptScore && int.TryParse(best.McmodId, out var wikiId))
                {
                    var detail = await SharedCatalog.GetDetailAsync(wikiId, token).ConfigureAwait(false);
                    if (detail.Description.Length > 0) best = FromMcmod(detail);
                }
                result.AddRange(hits.Where(item => item.McmodId != best?.McmodId));
                if (best is not null) result.Add(best);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ModBase.Log(ex, "[ModPack] 查找 MC百科介绍失败", ModBase.LogLevel.Debug); }
        return result;
    }

    private static async Task<List<PackCandidate>> ResolvePlatformAsync(PackClues clues, string source, CancellationToken token)
    {
        var result = new List<PackCandidate>();
        var knownId = source == "curseforge" ? clues.CurseForgeId : clues.ModrinthId;
        var hasValidId = source == "curseforge"
            ? int.TryParse(knownId, out var curseId) && curseId > 0
            : Regex.IsMatch(knownId, "^[A-Za-z0-9]{8}$");
        try
        {
            if (hasValidId)
            {
                try
                {
                    result.Add(FromPlatform(await SharedPlatform.GetDetailAsync(source, knownId, token).ConfigureAwait(false)));
                    return result;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { ModBase.Log(ex, "[ModPack] 单个介绍来源失败", ModBase.LogLevel.Debug); }
            }

            if (clues.Query.Length >= 2)
            {
                var page = await SharedPlatform.GetPageAsync(source, 1, clues.Query, clues.MinecraftVersion, token: token).ConfigureAwait(false);
                result.AddRange(page.Items.Take(4).Select(FromPlatform));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ModBase.Log(ex, $"[ModPack] 查找 {source} 介绍失败", ModBase.LogLevel.Debug); }
        return result;
    }

    private static PackCandidate FromMcmod(McmodPack pack) => new()
    {
        Source = "mcmod", Name = pack.Name, EnglishName = pack.EnglishName, Description = pack.Description,
        Website = pack.Website, MinecraftVersion = string.Join(", ", pack.MinecraftVersions), McmodId = pack.WikiId.ToString()
    };

    private static PackCandidate FromPlatform(PlatformPack pack) => new()
    {
        Source = pack.Source, Name = pack.Name, Description = pack.Description, Website = pack.Website, Version = pack.Version,
        Slug = pack.Slug, MinecraftVersion = string.Join(", ", pack.MinecraftVersions.Where(version => Regex.IsMatch(version, @"^\d{1,2}\.\d{1,2}(?:\.\d{1,2})?$"))),
        CurseForgeId = pack.Source == "curseforge" ? pack.ProjectId : "", ModrinthId = pack.Source == "modrinth" ? pack.ProjectId : ""
    };
}

internal static class PackIdentityInstall
{
    public static void Attach(ModLoader.LoaderCombo<string> loader, PackIdentity identity)
    {
        var saved = 0;
        void Save()
        {
            if (loader.State != ModBase.LoadState.Finished) return;
            if (Interlocked.Exchange(ref saved, 1) == 1) return;
            var folder = loader.typedInput;
            if (string.IsNullOrWhiteSpace(folder)) return;
            _ = Task.Run(() => SaveIdentity(folder, identity, isResolved: true, fallbackSidebarLine: null));
        }

        loader.OnStateChangedThread += (_, newState, _) =>
        {
            if (newState == ModBase.LoadState.Finished) Save();
        };
        loader.hasOnStateChangedThread = true;
        if (loader.State == ModBase.LoadState.Finished) Save();
    }

    public static void AttachDeferred(ModLoader.LoaderCombo<string> loader, PackClues clues)
    {
        if (loader.State is ModBase.LoadState.Failed or ModBase.LoadState.Aborted) return;
        var fallback = PackIdentityResolver.Local(clues);
        var coordinator = new PackIdentityDeferredSave(
            ct => PackIdentityLookup.ResolveAsync(clues, ct),
            (folder, identity, isResolved) => SaveIdentity(folder, identity, isResolved, fallback.SidebarLine),
            fallback,
            ex => ModBase.Log(ex, "[ModPack] 后台查找整合包介绍失败", ModBase.LogLevel.Debug));

        loader.OnStateChangedThread += (l, newState, _) =>
        {
            if (newState == ModBase.LoadState.Finished)
                coordinator.NotifyFinished(((ModLoader.LoaderCombo<string>)l).typedInput);
            else if (newState is ModBase.LoadState.Failed or ModBase.LoadState.Aborted)
                coordinator.NotifyFailedOrAborted();
        };
        loader.hasOnStateChangedThread = true;

        var currentState = loader.State;
        if (currentState == ModBase.LoadState.Finished)
            coordinator.NotifyFinished(loader.typedInput);
        else if (currentState is ModBase.LoadState.Failed or ModBase.LoadState.Aborted)
        {
            coordinator.NotifyFailedOrAborted();
            return;
        }
        coordinator.Start();
    }

    private static void SaveIdentity(string folder, PackIdentity identity, bool isResolved, string? fallbackSidebarLine)
    {
        if (string.IsNullOrWhiteSpace(folder) || !System.IO.Directory.Exists(folder)) return;
        try
        {
            PackIdentityStore.Save(folder, identity);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[ModPack] 保存整合包身份失败", ModBase.LogLevel.Debug);
            return;
        }

        // States.Instance 底层 DynamicCacheConfigStorage 无锁，配置写入与界面刷新统一回到 UI 线程。
        ModBase.RunInUi(() =>
        {
            try
            {
                if (identity.Source != "local" || string.IsNullOrWhiteSpace(States.Instance.ModpackSource[folder]))
                    States.Instance.ModpackSource[folder] = identity.SourceLabel;
                if (!string.IsNullOrWhiteSpace(identity.Version))
                    States.Instance.ModpackVersion[folder] = identity.Version;
                var id = identity.Source switch
                {
                    "mcmod" => identity.McmodId,
                    "curseforge" => identity.CurseForgeId,
                    "modrinth" => identity.ModrinthId,
                    _ => ""
                };
                if (string.IsNullOrWhiteSpace(id))
                    id = First(identity.CurseForgeId, identity.ModrinthId, identity.McmodId);
                if (id.Length > 0) States.Instance.ModpackId[folder] = id;
                var currentInfo = States.Instance.CustomInfo[folder];
                var canReplaceFallback = isResolved && !string.IsNullOrWhiteSpace(fallbackSidebarLine) &&
                                         string.Equals(currentInfo, fallbackSidebarLine, StringComparison.Ordinal);
                if ((string.IsNullOrWhiteSpace(currentInfo) || canReplaceFallback) && !string.IsNullOrWhiteSpace(identity.SidebarLine))
                    States.Instance.CustomInfo[folder] = identity.SidebarLine;
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[ModPack] 写入整合包身份配置失败", ModBase.LogLevel.Debug);
            }

            try
            {
                var currentPath = PageInstanceLeft.McInstance?.PathInstance;
                if (!string.IsNullOrWhiteSpace(currentPath) &&
                    string.Equals(currentPath.TrimEnd('\\', '/'), folder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    ModMain.frmInstanceSetup?.ShowPackIdentity();
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[ModPack] 刷新整合包介绍显示失败", ModBase.LogLevel.Debug);
            }

            try
            {
                ModMain.frmMain?.RefreshHybridVersions();
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[ModPack] 刷新版本列表简介失败", ModBase.LogLevel.Debug);
            }
        });
    }

    private static string First(params string[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
}
