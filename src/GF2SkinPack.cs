// GF2 Skin Pack for SPT 5.0 - standalone (no WTT-CommonLib needed).
// Reads the same db/CustomClothing and db/CustomHeads JSON format that the
// SPT 4.1 version passed to WTT-CommonLib, and adds the entries to the database.
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using Range = SemanticVersioning.Range;
using Version = SemanticVersioning.Version;

namespace GF2.SkinPack;

public record GF2SkinPackMod : IModMetadata
{
    public string ModGuid { get; init; } = "com.gf2.skinpack";
    public string Name { get; init; } = "GF2 Skin Pack";
    public string Author { get; init; } = "kido";
    public List<string>? Contributors { get; init; }
    public Version Version { get; init; } = new("1.4.0");
    public Range SptVersion { get; init; } = new("~5.0.0");
    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, Range>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public string License { get; init; } = "MIT";
}

public class ClothingLocale
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
}

public class ClothingConfig
{
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("suiteId")] public string SuiteId { get; set; } = "";
    [JsonPropertyName("outfitId")] public string OutfitId { get; set; } = "";
    [JsonPropertyName("topId")] public string? TopId { get; set; }
    [JsonPropertyName("handsId")] public string? HandsId { get; set; }
    [JsonPropertyName("bottomId")] public string? BottomId { get; set; }
    [JsonPropertyName("locales")] public Dictionary<string, ClothingLocale>? Locales { get; set; }
    [JsonPropertyName("topBundlePath")] public string? TopBundlePath { get; set; }
    [JsonPropertyName("handsBundlePath")] public string? HandsBundlePath { get; set; }
    [JsonPropertyName("bottomBundlePath")] public string? BottomBundlePath { get; set; }
    [JsonPropertyName("side")] public List<string>? Side { get; set; }
    [JsonPropertyName("traderId")] public string TraderId { get; set; } = "RAGMAN";
    [JsonPropertyName("loyaltyLevel")] public int LoyaltyLevel { get; set; } = 1;
    [JsonPropertyName("profileLevel")] public double ProfileLevel { get; set; } = 1;
    [JsonPropertyName("standing")] public double Standing { get; set; }
    [JsonPropertyName("currencyId")] public string CurrencyId { get; set; } = "5449016a4bdc2d6f028b456f";
    [JsonPropertyName("price")] public double Price { get; set; }
}

public class HeadConfig
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("addHeadToPlayer")] public bool AddHeadToPlayer { get; set; }
    [JsonPropertyName("side")] public List<string> Side { get; set; } = ["Bear", "Usec"];
    [JsonPropertyName("locales")] public Dictionary<string, string>? Locales { get; set; }
    [JsonPropertyName("availableAsDefault")] public bool? AvailableAsDefault { get; set; }
}

// Runs after the database is loaded (GameCallbacks = 200000) and before trader callbacks.
[Injectable(TypePriority = OnLoadOrder.TraderRegistration + 1)]
public class GF2SkinPackLoader(
    ISptLogger<GF2SkinPackLoader> logger,
    ModHelper modHelper,
    TemplateTable templateTable,
    TradersTable tradersTable,
    LocaleTable localeTable
) : IOnLoad
{
    // Parent and prototype ids, as in the SPT 5.0 customization.json.
    const string HeadParent = "5cc085e214c02e000c6bea67";
    const string BodyParent = "5cc0868e14c02e000c6bea68";
    const string HandsParent = "5cc086a314c02e000c6bea69";
    const string FeetParent = "5cc0869814c02e000a4cad94";
    const string UpperSuiteParent = "5cd944ca1388ce03a44dc2a4";
    const string LowerSuiteParent = "5cd944d01388ce000a659df9";

    static readonly Dictionary<string, string> TraderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PRAPOR"] = "54cb50c76803fa8b248b4571",
        ["THERAPIST"] = "54cb57776803fa99248b456e",
        ["FENCE"] = "579dc571d53a0658a154fbec",
        ["SKIER"] = "58330581ace78e27b8b10cee",
        ["PEACEKEEPER"] = "5935c25fb3acc3127c3d8cd9",
        ["MECHANIC"] = "5a7c2eca46aef81a7ca2145d",
        ["RAGMAN"] = "5ac3b934156ae10c4430e83c",
        ["JAEGER"] = "5c0647fdd443bc2504c2d371",
    };

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        var modPath = modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
        var heads = 0;
        var outfits = 0;
        var icons = new List<(string BundlePath, string Id)>();

        foreach (var file in JsonFiles(System.IO.Path.Combine(modPath, "db", "CustomHeads")))
        {
            var dict = Read<Dictionary<string, HeadConfig>>(file);
            if (dict == null) continue;
            foreach (var (id, cfg) in dict)
            {
                try { if (AddHead(id, cfg)) heads++; }
                catch (Exception ex) { logger.Error($"[GF2 Skin Pack] head {id}: {ex.Message}"); }
            }
        }

        foreach (var file in JsonFiles(System.IO.Path.Combine(modPath, "db", "CustomClothing")))
        {
            var list = Read<List<ClothingConfig>>(file);
            if (list == null) continue;
            foreach (var cfg in list)
            {
                try
                {
                    var ok = cfg.Type.ToLowerInvariant() switch
                    {
                        "top" => AddTop(cfg),
                        "bottom" => AddBottom(cfg),
                        _ => throw new InvalidOperationException($"unknown type '{cfg.Type}'"),
                    };
                    if (ok)
                    {
                        outfits++;
                        icons.Add(cfg.TopId != null ? (cfg.TopBundlePath!, cfg.TopId) : (cfg.BottomBundlePath!, cfg.BottomId!));
                    }
                }
                catch (Exception ex) { logger.Error($"[GF2 Skin Pack] outfit {cfg.OutfitId}: {ex.Message}"); }
            }
        }

        logger.Success($"[GF2 Skin Pack] added {heads} head(s) and {outfits} outfit(s)");

        try
        {
            // <SPT_Runtime>/user/mods/<this mod> -> <SPT_Runtime>/user/sptappdata/live/Clothing
            var userDir = new DirectoryInfo(modPath).Parent!.Parent!.FullName;
            var cache = System.IO.Path.Combine(userDir, "sptappdata", "live", "Clothing");
            var written = OutfitIconCache.Install(System.IO.Path.Combine(modPath, "icons"), cache, icons);
            logger.Success($"[GF2 Skin Pack] outfit icons checked, {written} written");
        }
        catch (Exception ex) { logger.Warning($"[GF2 Skin Pack] outfit icons not written: {ex.Message}"); }

        return Task.CompletedTask;
    }

    IEnumerable<string> JsonFiles(string dir)
    {
        if (!Directory.Exists(dir))
        {
            logger.Warning($"[GF2 Skin Pack] folder not found: {dir}");
            return [];
        }
        return Directory.GetFiles(dir, "*.json").Concat(Directory.GetFiles(dir, "*.jsonc")).OrderBy(f => f);
    }

    T? Read<T>(string file) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(file), JsonOpts);
        }
        catch (Exception ex)
        {
            logger.Error($"[GF2 Skin Pack] cannot read {file}: {ex.Message}");
            return null;
        }
    }

    bool Exists(string id, string what)
    {
        if (!templateTable.Customization.ContainsKey(new MongoId(id))) return false;
        logger.Error($"[GF2 Skin Pack] {what} id {id} already exists, skipped");
        return true;
    }

    static CustomizationProperties Props(string name, List<string> side, string bodyPart, string bundlePath) => new()
    {
        Name = name,
        ShortName = name,
        Description = name,
        Side = side,
        BodyPart = bodyPart,
        IntegratedArmorVest = false,
        AvailableAsDefault = false,
        ProfileVersions = [],
        ProfileVersionsIgnoresSide = [],
        ShopCustomizationUrl = "",
        Prefab = new PrefabOrName(new Prefab { Path = bundlePath, Rcid = "" }),
        WatchPrefab = new Prefab { Path = "", Rcid = "" },
        WatchPosition = new SPTarkov.Server.Core.Models.Eft.Common.Vector3 { X = 0, Y = 0, Z = 0 },
        WatchRotation = new SPTarkov.Server.Core.Models.Eft.Common.Vector3 { X = 0, Y = 0, Z = 0 },
    };

    static CustomizationItem Item(string id, string parent, CustomizationProperties props) => new()
    {
        Id = new MongoId(id),
        Name = props.Name,
        Parent = new MongoId(parent),
        Type = "Item",
        Properties = props,
    };

    bool AddHead(string id, HeadConfig cfg)
    {
        if (Exists(id, "head")) return false;
        var props = Props(id, cfg.Side, "Head", cfg.Path);
        props.AvailableAsDefault = cfg.AvailableAsDefault ?? true;
        templateTable.Customization[new MongoId(id)] = Item(id, HeadParent, props);

        if (cfg.AddHeadToPlayer)
        {
            if (!templateTable.Character.Contains(id)) templateTable.Character.Add(id);
            templateTable.CustomisationStorage.Add(new CustomisationStorage
            {
                Id = new MongoId(id),
                Source = CustomisationSource.DEFAULT,
                Type = CustomisationType.HEAD,
            });
        }

        if (cfg.Locales != null)
        {
            AddLocale(code => cfg.Locales.GetValueOrDefault(code) ?? cfg.Locales.GetValueOrDefault("en"),
                (data, name) => { data[$"{id} Name"] = name; data[id] = name; });
        }
        return true;
    }

    bool AddTop(ClothingConfig cfg)
    {
        if (cfg.TopId == null || cfg.HandsId == null || cfg.TopBundlePath == null || cfg.HandsBundlePath == null)
            throw new InvalidOperationException("top needs topId, handsId, topBundlePath and handsBundlePath");
        if (Exists(cfg.TopId, "top") || Exists(cfg.HandsId, "hands") || Exists(cfg.SuiteId, "suite")) return false;

        var side = cfg.Side ?? ["Usec", "Bear"];
        templateTable.Customization[new MongoId(cfg.TopId)] = Item(cfg.TopId, BodyParent, Props(cfg.TopId, side, "Body", cfg.TopBundlePath));
        templateTable.Customization[new MongoId(cfg.HandsId)] = Item(cfg.HandsId, HandsParent, Props(cfg.HandsId, side, "Hands", cfg.HandsBundlePath));

        var suite = new CustomizationProperties
        {
            Name = cfg.SuiteId, ShortName = cfg.SuiteId, Description = cfg.SuiteId,
            Side = side, AvailableAsDefault = false, ProfileVersions = [], ProfileVersionsIgnoresSide = [],
            ShopCustomizationUrl = "", Game = ["regular", "arena"],
            Body = new MongoId(cfg.TopId), Hands = new MongoId(cfg.HandsId),
        };
        templateTable.Customization[new MongoId(cfg.SuiteId)] = Item(cfg.SuiteId, UpperSuiteParent, suite);
        AddSuitLocale(cfg);
        AddToTrader(cfg);
        return true;
    }

    bool AddBottom(ClothingConfig cfg)
    {
        if (cfg.BottomId == null || cfg.BottomBundlePath == null)
            throw new InvalidOperationException("bottom needs bottomId and bottomBundlePath");
        if (Exists(cfg.BottomId, "bottom") || Exists(cfg.SuiteId, "suite")) return false;

        var side = cfg.Side ?? ["Usec", "Bear"];
        templateTable.Customization[new MongoId(cfg.BottomId)] = Item(cfg.BottomId, FeetParent, Props(cfg.BottomId, side, "Feet", cfg.BottomBundlePath));

        var suite = new CustomizationProperties
        {
            Name = cfg.SuiteId, ShortName = cfg.SuiteId, Description = cfg.SuiteId,
            Side = side, AvailableAsDefault = false, ProfileVersions = [], ProfileVersionsIgnoresSide = [],
            ShopCustomizationUrl = "", Game = ["regular", "arena"],
            Feet = new MongoId(cfg.BottomId),
        };
        templateTable.Customization[new MongoId(cfg.SuiteId)] = Item(cfg.SuiteId, LowerSuiteParent, suite);
        AddSuitLocale(cfg);
        AddToTrader(cfg);
        return true;
    }

    void AddToTrader(ClothingConfig cfg)
    {
        var traderId = TraderNames.TryGetValue(cfg.TraderId, out var known) ? known : cfg.TraderId;
        if (!MongoId.IsValidMongoId(traderId) || !tradersTable.TryGetValue(new MongoId(traderId), out var trader))
        {
            logger.Error($"[GF2 Skin Pack] trader '{cfg.TraderId}' not found; {cfg.SuiteId} is not for sale");
            return;
        }

        trader.Base.CustomizationSeller = true;
        trader.Suits ??= [];
        trader.Suits.Add(new Suit
        {
            Id = new MongoId(cfg.OutfitId),
            Tid = new MongoId(traderId),
            SuiteId = new MongoId(cfg.SuiteId),
            IsActive = true,
            IsHiddenInPVE = false,
            ExternalObtain = false,
            InternalObtain = true,
            Requirements = new SuitRequirements
            {
                LoyaltyLevel = cfg.LoyaltyLevel,
                ProfileLevel = cfg.ProfileLevel,
                Standing = cfg.Standing,
                SkillRequirements = [],
                QuestRequirements = [],
                AchievementRequirements = [],
                ItemRequirements =
                [
                    new ItemRequirement
                    {
                        Id = null,
                        Type = "ItemRequirement",
                        Count = cfg.Price,
                        Tpl = new MongoId(CurrencyTpl(cfg.CurrencyId)),
                        OnlyFunctional = true,
                    },
                ],
                RequiredTid = new MongoId(traderId),
            },
        });
    }

    static string CurrencyTpl(string id) => id.ToUpperInvariant() switch
    {
        "MONEY_ROUBLES" or "RUB" or "ROUBLES" => "5449016a4bdc2d6f028b456f",
        "MONEY_DOLLARS" or "USD" or "DOLLARS" => "5696686a4bdc2da3298b456a",
        "MONEY_EUROS" or "EUR" or "EUROS" => "569668774bdc2da2298b4568",
        _ => id,
    };

    void AddSuitLocale(ClothingConfig cfg)
    {
        if (cfg.Locales == null) return;
        AddLocale(code => cfg.Locales.GetValueOrDefault(code) ?? cfg.Locales.GetValueOrDefault("en"),
            (data, loc) =>
            {
                data[cfg.SuiteId] = loc.Name ?? "";
                data[$"{cfg.SuiteId} Name"] = loc.Name ?? "";
                data[$"{cfg.SuiteId} Description"] = loc.Description ?? "";
            });
    }

    void AddLocale<T>(Func<string, T?> pick, Action<Dictionary<string, string>, T> write) where T : class
    {
        foreach (var (code, lazy) in localeTable.Global)
        {
            var value = pick(code);
            if (value == null) continue;
            lazy.AddTransformer(data =>
            {
                if (data != null) write(data, value);
                return data;
            });
        }
    }
}
