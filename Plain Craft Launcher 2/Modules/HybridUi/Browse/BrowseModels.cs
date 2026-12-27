using System;
using System.Collections.Generic;
using System.Linq;
using PCL.Core.Minecraft.Launcher;

namespace PCL;

internal sealed class BrowseItem
{
    public string Id { get; init; } = "";
    public string Source { get; init; } = "";
    public string ProjectId { get; init; } = "";
    public int WikiId { get; init; }
    public string Slug { get; init; } = "";
    public string ResourceType { get; init; } = "modpack";
    public string Name { get; init; } = "";
    public string EnglishName { get; set; } = "";
    public string Description { get; set; } = "";
    public string TranslatedDescription { get; set; } = "";
    public string IconUrl { get; set; } = "";
    public string BackgroundUrl { get; init; } = "";
    public string Website { get; init; } = "";
    public string[] MinecraftVersions { get; set; } = [];
    public string[] Loaders { get; set; } = [];
    public string[] Authors { get; set; } = [];
    public string[] Categories { get; set; } = [];
    public string Version { get; set; } = "";
    public int DownloadCount { get; init; }
    public int Views { get; set; }
    public string CurseForgeUrl { get; set; } = "";
    public string ModrinthUrl { get; set; } = "";
    public McmodLink[] Links { get; set; } = [];
    public PackDefinition? PackDef { get; init; }
    public bool IsInstalled { get; set; }
    public bool HasUpdate { get; set; }
    public string InstalledVersion { get; set; } = "";
    public string UpdateVersion { get; set; } = "";
    public bool IsDetailLoaded { get; set; }
    public bool ShowTranslated { get; set; }

    public string DisplayDescription =>
        ShowTranslated && !string.IsNullOrWhiteSpace(TranslatedDescription) ? TranslatedDescription : Description;

    // 折叠换行与连续空白，避免卡片/Hero 两行简介被段落换行提前截断
    public string CardSummaryText
    {
        get
        {
            var raw = DisplayDescription;
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new System.Text.StringBuilder(raw.Length);
            var prevSpace = false;
            foreach (var ch in raw.AsSpan().Trim())
            {
                if (char.IsWhiteSpace(ch))
                {
                    if (!prevSpace) { sb.Append(' '); prevSpace = true; }
                }
                else
                {
                    sb.Append(ch);
                    prevSpace = false;
                }
            }
            return sb.ToString();
        }
    }

    public void ApplyMcmodDetail(McmodPack detail)
    {
        if (!string.IsNullOrWhiteSpace(detail.EnglishName)) EnglishName = detail.EnglishName;
        if (!string.IsNullOrWhiteSpace(detail.Description)) Description = detail.Description;
        if (!string.IsNullOrWhiteSpace(detail.Icon)) IconUrl = detail.Icon;
        if (detail.MinecraftVersions.Length > 0) MinecraftVersions = detail.MinecraftVersions;
        if (detail.Loaders.Length > 0) Loaders = detail.Loaders;
        if (detail.Authors.Length > 0) Authors = detail.Authors;
        if (detail.Categories.Length > 0) Categories = detail.Categories;
        if (!string.IsNullOrWhiteSpace(detail.Version)) Version = detail.Version;
        if (detail.Views > 0) Views = detail.Views;
        if (!string.IsNullOrWhiteSpace(detail.CurseForgeUrl)) CurseForgeUrl = detail.CurseForgeUrl;
        if (!string.IsNullOrWhiteSpace(detail.ModrinthUrl)) ModrinthUrl = detail.ModrinthUrl;
        if (detail.Links.Length > 0) Links = detail.Links;
        IsDetailLoaded = true;
    }

    public string? FindModrinthUrl()
    {
        if (!string.IsNullOrWhiteSpace(ModrinthUrl) && ModrinthUrl.Contains("modrinth.com", StringComparison.OrdinalIgnoreCase))
            return ModrinthUrl;
        if (!string.IsNullOrWhiteSpace(Website) && Website.Contains("modrinth.com", StringComparison.OrdinalIgnoreCase))
            return Website;
        foreach (var link in Links)
            if (!string.IsNullOrWhiteSpace(link.Url) && link.Url.Contains("modrinth.com", StringComparison.OrdinalIgnoreCase))
                return link.Url;
        return null;
    }

    public string SourceLabel => Source switch
    {
        "mcl" => "MCL 预设",
        "curseforge" => "CurseForge",
        "modrinth" => "Modrinth",
        "mcmod" => "MC百科",
        _ => Source
    };

    public string StatText => Source == "mcmod"
        ? Views > 0 ? $"{FormatCount(Views)} 浏览" : ""
        : DownloadCount > 0 ? $"{FormatCount(DownloadCount)} 下载" : "";

    public string VersionSummary
    {
        get
        {
            if (MinecraftVersions.Length == 0) return "MC 版本未提供";
            var unique = MinecraftVersions.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (unique.Length == 0) return "MC 版本未提供";
            if (unique.Length <= 2) return "MC " + string.Join(" / ", unique);
            return $"MC {unique[0]} ~ {unique[^1]}";
        }
    }

    public string MetaLine
    {
        get
        {
            var parts = new List<string>(3) { VersionSummary };
            if (Loaders.Length > 0) parts.Add(string.Join(" / ", Loaders.Take(3)));
            if (!string.IsNullOrWhiteSpace(Version)) parts.Add(Version);
            return string.Join(" · ", parts);
        }
    }

    public static string FormatCount(int count)
    {
        if (count >= 100_000_000) return $"{count / 100_000_000d:0.#}亿";
        if (count >= 10_000) return $"{count / 10_000d:0.#}万";
        return count.ToString("N0");
    }

    public static BrowseItem FromPackDefinition(PackDefinition pack, bool installed, bool hasUpdate, string installedVer, string updateVer) => new()
    {
        Id = pack.Id,
        Source = "mcl",
        ResourceType = "modpack",
        Name = pack.Name,
        Description = pack.Description,
        IconUrl = pack.Icon,
        BackgroundUrl = pack.Background,
        MinecraftVersions = string.IsNullOrWhiteSpace(pack.Minecraft) ? [] : [pack.Minecraft],
        Loaders = string.IsNullOrWhiteSpace(pack.Loader) ? [] : [pack.Loader],
        Authors = string.IsNullOrWhiteSpace(pack.Author) ? [] : [pack.Author],
        Version = pack.Version,
        PackDef = pack,
        IsInstalled = installed,
        HasUpdate = hasUpdate,
        InstalledVersion = installedVer,
        UpdateVersion = updateVer,
        IsDetailLoaded = true
    };

    public static BrowseItem FromPlatformPack(PlatformPack pack, bool isDetail = false) => new()
    {
        Id = pack.Id,
        Source = pack.Source,
        ProjectId = pack.ProjectId,
        Slug = pack.Slug,
        ResourceType = pack.ResourceType,
        Name = pack.Name,
        Description = pack.Description,
        IconUrl = pack.Icon,
        Website = pack.Website,
        MinecraftVersions = pack.MinecraftVersions,
        Loaders = pack.Loaders,
        Authors = pack.Authors,
        Categories = pack.Categories,
        Version = pack.Version,
        DownloadCount = pack.DownloadCount,
        IsDetailLoaded = isDetail
    };

    public static BrowseItem FromMcmodPack(McmodPack pack, bool isDetail = false) => new()
    {
        Id = pack.Id,
        Source = "mcmod",
        WikiId = pack.WikiId,
        ResourceType = pack.ResourceType,
        Name = pack.Name,
        EnglishName = pack.EnglishName,
        Description = pack.Description,
        IconUrl = pack.Icon,
        Website = pack.Website,
        MinecraftVersions = pack.MinecraftVersions,
        Loaders = pack.Loaders,
        Authors = pack.Authors,
        Categories = pack.Categories,
        Version = pack.Version,
        Views = pack.Views,
        CurseForgeUrl = pack.CurseForgeUrl,
        ModrinthUrl = pack.ModrinthUrl,
        Links = pack.Links,
        IsDetailLoaded = isDetail
    };
}

internal sealed class BrowseServerItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Address { get; init; } = "";
    public string Minecraft { get; init; } = "";
    public string Icon { get; init; } = "";
    public string Website { get; init; } = "";
    public string Source { get; init; } = "";
    public bool Local { get; init; }
    public bool Directory { get; init; }
    public bool Vanilla { get; init; }
    public IReadOnlyList<CatalogPackOffer> Packs { get; init; } = [];

    public static BrowseServerItem FromDefinition(ServerDefinition server) => new()
    {
        Id = server.Id,
        Name = server.Name,
        Description = server.Description,
        Address = server.Address,
        Minecraft = server.Minecraft,
        Icon = server.Icon,
        Website = server.Website,
        Source = server.Source,
        Local = server.Local,
        Directory = server.Directory,
        Vanilla = server.Vanilla,
        Packs = server.Packs
    };
}

/// <summary>1:1 移植 explorer-identity.js 的纯项目标识归一化与跨源分桶合并规则。</summary>
internal static class BrowseIdentity
{
    private static readonly HashSet<string> SupportedKinds = new(StringComparer.Ordinal)
    {
        "modpack", "datapack", "world", "shader", "resourcepack"
    };

    private static readonly Dictionary<string, string> CurseForgePaths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["modpacks"] = "modpack",
        ["data-packs"] = "datapack",
        ["datapacks"] = "datapack",
        ["worlds"] = "world",
        ["shaders"] = "shader",
        ["texture-packs"] = "resourcepack",
        ["resourcepacks"] = "resourcepack"
    };

    public static string? ProjectLink(string? value, string resourceType = "modpack")
    {
        if (string.IsNullOrWhiteSpace(value) || !SupportedKinds.Contains(resourceType)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(uri.UserInfo)) return null;
        var host = uri.Host.ToLowerInvariant();
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => { try { return Uri.UnescapeDataString(p); } catch { return ""; } })
            .ToArray();
        string? source = null;
        string? token = null;
        var isId = false;

        if (host is "www.curseforge.com" or "curseforge.com")
        {
            source = "curseforge";
            if (parts.Length >= 3 && parts[0].Equals("minecraft", StringComparison.OrdinalIgnoreCase) &&
                CurseForgePaths.TryGetValue(parts[1], out var kind) && kind == resourceType)
                token = parts[2];
            else if (parts.Length >= 2 && parts[0].Equals("projects", StringComparison.OrdinalIgnoreCase) &&
                     parts[1].All(char.IsAsciiDigit))
            {
                token = parts[1];
                isId = true;
            }
        }
        else if (host is "modrinth.com" or "www.modrinth.com")
        {
            source = "modrinth";
            if (parts.Length >= 2 && (parts[0].Equals(resourceType, StringComparison.OrdinalIgnoreCase) ||
                                      (resourceType == "datapack" && parts[0].Equals("mod", StringComparison.OrdinalIgnoreCase))))
                token = parts[1];
            else if (parts.Length >= 2 && parts[0].Equals("project", StringComparison.OrdinalIgnoreCase) &&
                     parts[1].Length == 8 && parts[1].All(char.IsAsciiLetterOrDigit))
            {
                token = parts[1];
                isId = true;
            }
        }

        if (source is null || string.IsNullOrEmpty(token)) return null;
        if (!token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return null;
        return $"{resourceType}:{source}:{(isId ? "id:" + token : "slug:" + token.ToLowerInvariant())}";
    }

    public static HashSet<string> Keys(BrowseItem item)
    {
        var type = string.IsNullOrEmpty(item.ResourceType) ? "modpack" : item.ResourceType;
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!SupportedKinds.Contains(type)) return result;

        if (item.Source is "curseforge" or "modrinth")
        {
            if (!string.IsNullOrEmpty(item.ProjectId))
                result.Add($"{type}:{item.Source}:id:{item.ProjectId}");
            if (!string.IsNullOrEmpty(item.Slug))
                result.Add($"{type}:{item.Source}:slug:{item.Slug.ToLowerInvariant()}");
            var website = ProjectLink(item.Website, type);
            if (website is not null) result.Add(website);
        }
        else if (item.Source == "mcmod")
        {
            foreach (var url in EnumerateMcmodUrls(item))
            {
                var key = ProjectLink(url, type);
                if (key is not null) result.Add(key);
            }
        }
        return result;
    }

    private static IEnumerable<string> EnumerateMcmodUrls(BrowseItem item)
    {
        if (!string.IsNullOrEmpty(item.CurseForgeUrl)) yield return item.CurseForgeUrl;
        if (!string.IsNullOrEmpty(item.ModrinthUrl)) yield return item.ModrinthUrl;
        foreach (var link in item.Links)
            if (!string.IsNullOrEmpty(link.Url)) yield return link.Url;
    }

    public static List<BrowseItem> Merge(IReadOnlyList<BrowseItem> mcl, IReadOnlyList<BrowseItem> encyclopedia, IReadOnlyList<BrowseItem> platforms)
    {
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in encyclopedia)
            foreach (var key in Keys(item))
                covered.Add(key);

        var filtered = new List<BrowseItem>(platforms.Count);
        foreach (var item in platforms)
        {
            var isDup = false;
            foreach (var key in Keys(item))
            {
                if (covered.Contains(key)) { isDup = true; break; }
            }
            if (!isDup) filtered.Add(item);
        }

        // 按来源分桶做 round-robin：mcmod -> curseforge -> mcl -> modrinth -> 其他来源
        var mcmodBucket = encyclopedia.ToList();
        var cfBucket = new List<BrowseItem>();
        var mclBucket = mcl.ToList();
        var mrBucket = new List<BrowseItem>();
        var extra = new Dictionary<string, List<BrowseItem>>(StringComparer.Ordinal);
        var extraOrder = new List<List<BrowseItem>>();

        foreach (var item in filtered)
        {
            if (item.Source == "curseforge") cfBucket.Add(item);
            else if (item.Source == "modrinth") mrBucket.Add(item);
            else
            {
                if (!extra.TryGetValue(item.Source, out var bucket))
                {
                    bucket = [];
                    extra[item.Source] = bucket;
                    extraOrder.Add(bucket);
                }
                bucket.Add(item);
            }
        }

        var queues = new List<List<BrowseItem>>(4 + extraOrder.Count) { mcmodBucket, cfBucket, mclBucket, mrBucket };
        queues.AddRange(extraOrder);

        var result = new List<BrowseItem>(mcmodBucket.Count + mclBucket.Count + filtered.Count);
        for (var i = 0; ; i++)
        {
            var any = false;
            foreach (var bucket in queues)
            {
                if (i < bucket.Count)
                {
                    result.Add(bucket[i]);
                    any = true;
                }
            }
            if (!any) return result;
        }
    }
}

/// <summary>1:1 移植 app.js CATEGORY_LABELS 的中英双语分类标签映射。</summary>
internal static class CategoryLabelMapper
{
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["adventure"] = "冒险", ["challenging"] = "硬核", ["combat"] = "战斗",
        ["combat-pvp"] = "战斗 / PvP", ["combat/pvp"] = "战斗 / PvP", ["cursed"] = "诅咒",
        ["decoration"] = "装饰", ["economy"] = "经济", ["equipment"] = "装备",
        ["exploration"] = "探索", ["food"] = "食物", ["game-mechanics"] = "游戏机制",
        ["game mechanics"] = "游戏机制", ["library"] = "库", ["magic"] = "魔法",
        ["management"] = "管理", ["minigame"] = "小游戏", ["mini-game"] = "小游戏",
        ["mobs"] = "生物", ["multiplayer"] = "多人", ["optimization"] = "优化",
        ["quests"] = "任务", ["social"] = "社交", ["storage"] = "存储",
        ["technology"] = "科技", ["transportation"] = "交通", ["utility"] = "实用",
        ["worldgen"] = "世界生成", ["world-gen"] = "世界生成", ["world generation"] = "世界生成",
        ["kitchen"] = "厨房", ["kitchen-sink"] = "水槽包", ["kitchen sink"] = "水槽包",
        ["lightweight"] = "轻量", ["small / light"] = "轻量", ["small-light"] = "轻量",
        ["extra-large"] = "超大型", ["extensive"] = "大型",
        ["no-added-progression"] = "无额外进度", ["added-progression"] = "额外进度", ["added progression"] = "额外进度",
        ["vanilla"] = "原版向", ["vanilla+"] = "原版增强", ["vanilla-plus"] = "原版增强", ["modded"] = "模组向",
        ["realistic"] = "写实", ["fantasy"] = "奇幻", ["semi-realistic"] = "半写实",
        ["cartoon"] = "卡通", ["atmosphere"] = "氛围", ["bloom"] = "泛光",
        ["cartoonish"] = "卡通", ["colored"] = "彩色", ["colored-lighting"] = "彩色光照",
        ["path-tracing"] = "路径追踪", ["pbr"] = "PBR", ["reflections"] = "反射",
        ["shadows"] = "阴影", ["themed"] = "主题", ["modern"] = "现代",
        ["medieval"] = "中世纪", ["steampunk"] = "蒸汽朋克", ["photo-realistic"] = "照片级",
        ["photorealistic"] = "照片级", ["simplistic"] = "简约", ["traditional"] = "传统",
        ["fonts"] = "字体", ["gui"] = "界面", ["locale"] = "语言",
        ["models"] = "模型", ["mod-support"] = "模组支持", ["core-shaders"] = "核心着色器",
        ["tweaks"] = "微调", ["misc"] = "杂项", ["survival"] = "生存",
        ["creative"] = "创造", ["adventuremap"] = "冒险地图", ["parkour"] = "跑酷",
        ["puzzle"] = "解谜", ["pvp"] = "PvP", ["skyblock"] = "空岛",
        ["modded-world"] = "模组世界", ["datapack"] = "数据包", ["mod"] = "模组",
        ["modpack"] = "整合包", ["plugin"] = "插件", ["resourcepack"] = "材质包", ["shader"] = "光影"
    };

    public static string Format(string? value)
    {
        var name = (value ?? "").Trim();
        if (name.Length == 0) return "";
        return Labels.TryGetValue(name, out var zh) && !string.Equals(zh, name, StringComparison.OrdinalIgnoreCase)
            ? $"{zh} · {name}"
            : name;
    }
}

internal sealed class SourceLoadState
{
    public bool Loading { get; set; }
    public string Error { get; set; } = "";
    public string Notice { get; set; } = "";
    public int Page { get; set; } = 1;
    public int TotalPages { get; set; } = 1;
    public List<BrowseItem> Items { get; set; } = [];
    public List<BrowseItem> RetainedItems { get; set; } = [];
    public bool HasLoaded { get; set; }
}
