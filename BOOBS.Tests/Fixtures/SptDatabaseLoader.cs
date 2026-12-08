using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BOOBS.Core;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Items;
using SPTarkov.Server.Core.Services.Locales;
using SPTarkov.Server.Core.Services.Modding;
using SPTarkov.Server.Core.Services.Modding.Custom;
using SPTarkov.Server.Core.Services.Server;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Cloners;
using SPTarkov.Server.Core.Utils.Json;
using IoPath = System.IO.Path;
using SptFastCloner = SPTarkov.Server.Core.Utils.Cloners.FastCloner;

namespace BOOBS.Tests.Fixtures;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SptDataFactAttribute : FactAttribute
{
    public SptDataFactAttribute()
    {
        string? sptDataPath = Environment.GetEnvironmentVariable("SPT_DATA_PATH");
        if (string.IsNullOrWhiteSpace(sptDataPath) || !Directory.Exists(sptDataPath))
        {
            Skip = "SPT_DATA_PATH is not set or directory does not exist (set SPT_DATA_PATH to live SPT_Data to run live parity tests).";
        }
    }
}

public sealed class BoobsTestEnvironment
{
    public required string SourceLabel { get; init; }
    public required TemplateTable TemplateTable { get; init; }
    public required LocaleTable LocaleTable { get; init; }
    public required LocaleService LocaleService { get; init; }
    public required ItemBaseClassService ItemBaseClassService { get; init; }
    public required CustomItemService CustomItemService { get; init; }
    public required PmcConfig PmcConfig { get; init; }
    public required ICloner Cloner { get; init; }
    public required Dictionary<string, string> EnglishLocales { get; init; }

    public void AddHandbookPrice(MongoId itemId, MongoId parentCategoryId, double priceRoubles)
    {
        TemplateTable.Handbook.Items.RemoveAll(h => h.Id == itemId);
        TemplateTable.Handbook.Items.Add(new HandbookItem
        {
            Id = itemId,
            ParentId = parentCategoryId,
            Price = priceRoubles
        });
    }

    public TemplateItem AddAmmoTemplate(
        MongoId id,
        string name,
        string caliber,
        int penetrationPower,
        double damage,
        double? handbookPrice = 250.0,
        int stackMaxSize = 60,
        double? projectileCount = null,
        string ammoType = "bullet",
        bool unlootable = false,
        bool questItem = false,
        bool isLightAndSoundShot = false,
        string? localeName = null,
        string? localeShortName = null)
    {
        TemplateItem item = new()
        {
            Id = id,
            Name = name,
            Parent = BoobsConstants.AmmoBaseclassId,
            Type = "Item",
            Properties = new TemplateItemProperties
            {
                Name = localeName ?? name,
                ShortName = localeShortName ?? name,
                Caliber = caliber,
                PenetrationPower = penetrationPower,
                Damage = damage,
                StackMaxSize = stackMaxSize,
                ProjectileCount = projectileCount,
                BuckshotBullets = projectileCount,
                AmmoType = ammoType,
                Unlootable = unlootable,
                QuestItem = questItem,
                IsLightAndSoundShot = isLightAndSoundShot,
                Width = 1,
                Height = 1,
                CanSellOnRagfair = true
            }
        };

        TemplateTable.Items[id] = item;
        if (handbookPrice.HasValue)
        {
            AddHandbookPrice(id, new MongoId("5b47574386f77428ca22b33b"), handbookPrice.Value);
        }

        EnglishLocales[$"{id} Name"] = localeName ?? name;
        EnglishLocales[$"{id} ShortName"] = localeShortName ?? name;
        EnglishLocales[$"{id} Description"] = localeName ?? name;
        return item;
    }

    public TemplateItem AddMagazineTemplate(
        MongoId id,
        string name,
        IEnumerable<MongoId> allowedAmmoIds,
        bool unlootable = false,
        bool isStationaryMag = false)
    {
        TemplateItem mag = new()
        {
            Id = id,
            Name = name,
            Parent = BoobsConstants.MagazineBaseclassId,
            Type = "Item",
            Properties = new TemplateItemProperties
            {
                Name = name,
                ShortName = name,
                Unlootable = unlootable,
                IsMagazineForStationaryWeapon = isStationaryMag,
                Cartridges =
                [
                    SptDatabaseLoader.CreateSlot("cartridges", allowedAmmoIds, parent: id.ToString(), maxCount: 30)
                ]
            }
        };

        TemplateTable.Items[id] = mag;
        return mag;
    }

    public TemplateItem AddWeaponTemplate(
        MongoId id,
        string name,
        string ammoCaliber,
        IEnumerable<MongoId>? chamberAmmoIds = null,
        IEnumerable<MongoId>? compatibleMagazineIds = null,
        MongoId? parentId = null,
        bool unlootable = false,
        bool isStationaryWeapon = false)
    {
        List<Slot> chambers = [];
        if (chamberAmmoIds != null)
        {
            HashSet<MongoId> chamberSet = [.. chamberAmmoIds];
            if (chamberSet.Count > 0)
            {
                chambers.Add(SptDatabaseLoader.CreateSlot("patron_in_weapon", chamberSet, parent: id.ToString()));
            }
        }

        List<Slot> slots = [];
        if (compatibleMagazineIds != null)
        {
            HashSet<MongoId> magSet = [.. compatibleMagazineIds];
            if (magSet.Count > 0)
            {
                slots.Add(SptDatabaseLoader.CreateSlot("mod_magazine", magSet, parent: id.ToString()));
            }
        }

        TemplateItem weapon = new()
        {
            Id = id,
            Name = name,
            Parent = parentId ?? BoobsConstants.WeaponBaseclassId,
            Type = "Item",
            Properties = new TemplateItemProperties
            {
                Name = name,
                ShortName = name,
                AmmoCaliber = ammoCaliber,
                Unlootable = unlootable,
                IsStationaryWeapon = isStationaryWeapon,
                Chambers = chambers,
                Slots = slots
            }
        };

        TemplateTable.Items[id] = weapon;
        return weapon;
    }

    public TemplateItem AddAmmoBoxTemplate(
        MongoId id,
        string name,
        MongoId bulletId,
        int maxCount,
        int width,
        int height,
        string bundlePath)
    {
        TemplateItem box = new()
        {
            Id = id,
            Name = name,
            Parent = BoobsConstants.AmmoBoxBaseclassId,
            Type = "Item",
            Properties = new TemplateItemProperties
            {
                Name = name,
                ShortName = name,
                Width = width,
                Height = height,
                CanSellOnRagfair = true,
                ExaminedByDefault = true,
                Unlootable = false,
                QuestItem = false,
                Prefab = new Prefab
                {
                    Path = bundlePath,
                    Rcid = string.Empty
                },
                StackSlots =
                [
                    new StackSlot
                    {
                        Id = new MongoId().ToString(),
                        Name = "cartridges",
                        Parent = id.ToString(),
                        MaxCount = maxCount,
                        Prototype = "5748538b2459770af276a261",
                        Properties = new StackSlotProperties
                        {
                            Filters =
                            [
                                new SlotFilter
                                {
                                    Filter = [bulletId]
                                }
                            ]
                        }
                    }
                ]
            }
        };

        TemplateTable.Items[id] = box;
        AddHandbookPrice(id, new MongoId("5b47574386f77428ca22b33c"), 1000.0);
        return box;
    }

    public TemplateItem AddThrowWeapTemplate(
        MongoId id,
        string name,
        double? handbookPrice = 6500.0,
        int fragmentsCount = 60,
        double fuzeArmTimeSec = 3.5,
        bool unlootable = false,
        bool questItem = false)
    {
        TemplateItem grenade = new()
        {
            Id = id,
            Name = name,
            Parent = BoobsConstants.ThrowWeapBaseclassId,
            Type = "Item",
            Properties = new TemplateItemProperties
            {
                Name = name,
                ShortName = name,
                FragmentsCount = fragmentsCount,
                FuzeArmTimeSec = fuzeArmTimeSec,
                Unlootable = unlootable,
                QuestItem = questItem,
                Width = 1,
                Height = 1
            }
        };

        TemplateTable.Items[id] = grenade;
        if (handbookPrice.HasValue)
        {
            AddHandbookPrice(id, new MongoId("5b47574386f77428ca22b339"), handbookPrice.Value);
        }

        return grenade;
    }

    public TemplateItem AddHandheldFlareTemplate(
        MongoId id,
        string name,
        MongoId? parentId = null,
        double? handbookPrice = 8000.0,
        bool unlootable = false,
        bool questItem = false,
        int width = 1,
        int height = 2)
    {
        TemplateItem flare = new()
        {
            Id = id,
            Name = name,
            Parent = parentId ?? BoobsConstants.GrenadeLauncherBaseclassId,
            Type = "Item",
            Properties = new TemplateItemProperties
            {
                Name = name,
                ShortName = name,
                Unlootable = unlootable,
                QuestItem = questItem,
                Width = width,
                Height = height
            }
        };

        TemplateTable.Items[id] = flare;
        if (handbookPrice.HasValue)
        {
            AddHandbookPrice(id, new MongoId("5b47574386f77428ca22b339"), handbookPrice.Value);
        }

        return flare;
    }
}

public static class SptDatabaseLoader
{
    private sealed record CachedLiveRawData(
        Dictionary<MongoId, TemplateItem> Items,
        HandbookBase Handbook,
        Dictionary<MongoId, double> Prices,
        Dictionary<string, string> EnglishLocales,
        LocaleConfig LocaleConfig);

    private static readonly Lock Sync = new();
    private static readonly Dictionary<string, CachedLiveRawData> LiveCache = new(StringComparer.OrdinalIgnoreCase);

    public static string GetLiveSptDataPathOrThrow()
    {
        string? raw = Environment.GetEnvironmentVariable("SPT_DATA_PATH");
        if (string.IsNullOrWhiteSpace(raw) || !Directory.Exists(raw))
        {
            throw new DirectoryNotFoundException($"SPT_DATA_PATH is not configured or missing: '{raw}'.");
        }

        return IoPath.GetFullPath(raw);
    }

    public static BoobsTestEnvironment CreateLiveEnvironment(string? sptDataPath = null)
    {
        string fullRoot = IoPath.GetFullPath(sptDataPath ?? GetLiveSptDataPathOrThrow());
        CachedLiveRawData raw = LoadOrGetCachedLiveRaw(fullRoot);
        SptFastCloner cloner = new();

        Dictionary<MongoId, TemplateItem> clonedItems = cloner.Clone(raw.Items)
            ?? throw new InvalidOperationException("Failed cloning live TemplateTable.Items.");
        HandbookBase clonedHandbook = cloner.Clone(raw.Handbook)
            ?? throw new InvalidOperationException("Failed cloning live HandbookBase.");
        Dictionary<MongoId, double> clonedPrices = new(raw.Prices);
        Dictionary<string, string> clonedEnLocales = new(raw.EnglishLocales, StringComparer.Ordinal);
        LocaleConfig clonedLocaleCfg = cloner.Clone(raw.LocaleConfig)
            ?? CreateDefaultLocaleConfig();

        return WireEnvironment(
            $"LiveSPT ({fullRoot})",
            clonedItems,
            clonedHandbook,
            clonedPrices,
            clonedEnLocales,
            clonedLocaleCfg,
            cloner);
    }

    public static BoobsTestEnvironment CreateSyntheticEnvironment()
    {
        SptFastCloner cloner = new();
        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();

        Dictionary<MongoId, TemplateItem> items = new(512);
        HandbookBase handbook = new()
        {
            Categories = [],
            Items = []
        };
        Dictionary<MongoId, double> prices = [];
        Dictionary<string, string> enLocales = new(StringComparer.Ordinal);

        MongoId rootId = new("54009119af1c881c07000029");
        MongoId itemNodeId = new("54009119af1c881c0700002a");
        MongoId assaultRifleNodeId = new("5447b5f14bdc2d61278b4567");
        MongoId machineGunNodeId = new("5447bed64bdc2d97278b4568");
        MongoId rocketLauncherNodeId = new("67446d4f04141c10630604e7");

        void AddNode(MongoId id, MongoId parent, string name)
        {
            items[id] = new TemplateItem
            {
                Id = id,
                Name = name,
                Parent = parent,
                Type = "Node",
                Properties = new TemplateItemProperties { Name = name }
            };
        }

        AddNode(rootId, default, "Root");
        AddNode(itemNodeId, rootId, "Item");
        AddNode(BoobsConstants.AmmoBaseclassId, itemNodeId, "Ammo");
        AddNode(BoobsConstants.AmmoBoxBaseclassId, itemNodeId, "AmmoBox");
        AddNode(BoobsConstants.ThrowWeapBaseclassId, itemNodeId, "ThrowWeap");
        AddNode(BoobsConstants.WeaponBaseclassId, itemNodeId, "Weapon");
        AddNode(BoobsConstants.MagazineBaseclassId, itemNodeId, "Magazine");
        AddNode(BoobsConstants.GrenadeLauncherBaseclassId, BoobsConstants.WeaponBaseclassId, "GrenadeLauncher");
        AddNode(assaultRifleNodeId, BoobsConstants.WeaponBaseclassId, "AssaultRifle");
        AddNode(machineGunNodeId, BoobsConstants.WeaponBaseclassId, "MachineGun");
        AddNode(rocketLauncherNodeId, BoobsConstants.WeaponBaseclassId, "RocketLauncher");

        BoobsTestEnvironment env = WireEnvironment(
            "SyntheticFixture",
            items,
            handbook,
            prices,
            enLocales,
            CreateDefaultLocaleConfig(),
            cloner);

        Dictionary<string, string> canonicalToEftCaliber = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (eftCal, canonical) in catalog.CaliberAliases)
        {
            canonicalToEftCaliber.TryAdd(canonical, eftCal);
        }

        List<MongoId> allPlayableBulletIds = new(catalog.AmmoBoxes.Length + 16);

        foreach (CuratedAmmoBox box in catalog.AmmoBoxes)
        {
            string eftCaliber = canonicalToEftCaliber.GetValueOrDefault(box.Caliber, $"Caliber{box.Caliber}");
            bool isShell = box.CategoryType == AmmoCategoryType.Shell;
            int pen = box.Tier switch
            {
                AmmoTier.PenVeryHigh => 52,
                AmmoTier.PenHigh => isShell ? 32 : 42,
                AmmoTier.PenMedium => isShell ? 24 : 30,
                _ => 12
            };
            double dmg = box.Tier switch
            {
                AmmoTier.Util => 0.0,
                AmmoTier.FleshHigh => isShell ? 50.0 : 88.0,
                AmmoTier.FleshMedium => isShell ? 35.0 : 70.0,
                _ => 50.0
            };
            double? proj = isShell && box.Tier is AmmoTier.FleshHigh or AmmoTier.FleshMedium ? 8.0 : null;

            string displayCal = box.Caliber.Replace('_', '.');
            string shortLabel = box.Key.Contains('_', StringComparison.Ordinal)
                ? box.Key[(box.Key.LastIndexOf('_') + 1)..]
                : box.Key;

            env.AddAmmoTemplate(
                id: box.BulletId,
                name: $"patron_{box.Key.ToLowerInvariant()}",
                caliber: eftCaliber,
                penetrationPower: pen,
                damage: dmg,
                handbookPrice: 300.0,
                stackMaxSize: Math.Clamp(box.BulletCount, 10, 60),
                projectileCount: proj,
                ammoType: isShell && proj.HasValue ? "buckshot" : "bullet",
                isLightAndSoundShot: box.Tier == AmmoTier.Util,
                localeName: $"{displayCal}mm {shortLabel}",
                localeShortName: shortLabel);

            allPlayableBulletIds.Add(box.BulletId);
        }

        foreach (CuratedLooseItem loose in catalog.LooseItems)
        {
            switch (loose.Category)
            {
                case LooseItemCategory.Grenades:
                    env.AddThrowWeapTemplate(loose.ItemId, $"weapon_grenade_{loose.Key.ToLowerInvariant()}");
                    break;
                case LooseItemCategory.UGL:
                    string uglCaliber = loose.Key.StartsWith("40x53", StringComparison.OrdinalIgnoreCase)
                        ? "Caliber40mmRU"
                        : "Caliber40x46";
                    env.AddAmmoTemplate(
                        loose.ItemId,
                        $"patron_{loose.Key.ToLowerInvariant()}",
                        uglCaliber,
                        penetrationPower: 1,
                        damage: 199.0,
                        handbookPrice: 12_000.0,
                        stackMaxSize: 1);
                    allPlayableBulletIds.Add(loose.ItemId);
                    break;
                case LooseItemCategory.Flares:
                    if (loose.Key.StartsWith("26x75_", StringComparison.OrdinalIgnoreCase))
                    {
                        env.AddAmmoTemplate(
                            loose.ItemId,
                            $"patron_{loose.Key.ToLowerInvariant()}",
                            "Caliber26x75",
                            penetrationPower: 0,
                            damage: 37.0,
                            handbookPrice: 5_000.0,
                            stackMaxSize: 1);
                        allPlayableBulletIds.Add(loose.ItemId);
                    }
                    else
                    {
                        env.AddHandheldFlareTemplate(
                            loose.ItemId,
                            $"weapon_rsp30_{loose.Key.ToLowerInvariant()}");
                    }
                    break;
            }
        }

        CuratedAmmoBox bp545 = catalog.AmmoBoxesByKey["5_45x39_BP"];
        env.AddAmmoBoxTemplate(
            ItemTpl.AMMOBOX_545X39_BP_30RND,
            "item_ammo_box_545x39_30_BP",
            bp545.BulletId,
            maxCount: 30,
            width: 1,
            height: 1,
            bundlePath: "assets/content/items/ammo/boxes/item_ammo_box_545x39_30.bundle");
        env.AddAmmoBoxTemplate(
            ItemTpl.AMMOBOX_545X39_BP_120RND_DAMAGED,
            "item_ammo_box_545x39_120_BP_damaged",
            bp545.BulletId,
            maxCount: 120,
            width: 2,
            height: 1,
            bundlePath: "assets/content/items/ammo/boxes/item_ammo_box_545x39_120_damaged.bundle");

        MongoId synthMagId = new("a00000000000000000000001");
        MongoId synthRifleId = new("a00000000000000000000002");
        env.AddMagazineTemplate(synthMagId, "mag_synth_universal", allPlayableBulletIds);
        env.AddWeaponTemplate(
            synthRifleId,
            "weapon_synth_universal",
            "Caliber545x39",
            chamberAmmoIds: allPlayableBulletIds,
            compatibleMagazineIds: [synthMagId],
            parentId: assaultRifleNodeId);

        env.ItemBaseClassService.HydrateItemBaseClassCache();
        return env;
    }

    private static BoobsTestEnvironment WireEnvironment(
        string sourceLabel,
        Dictionary<MongoId, TemplateItem> items,
        HandbookBase handbook,
        Dictionary<MongoId, double> prices,
        Dictionary<string, string> enLocales,
        LocaleConfig localeConfig,
        ICloner cloner)
    {
        TemplateTable templateTable = TestReflectionHelpers.CreateUninitialized<TemplateTable>();
        TestReflectionHelpers.SetInitProperty(templateTable, nameof(TemplateTable.Items), items);
        TestReflectionHelpers.SetInitProperty(templateTable, nameof(TemplateTable.Handbook), handbook);
        TestReflectionHelpers.SetInitProperty(templateTable, nameof(TemplateTable.Prices), prices);

        LocaleTable localeTable = TestReflectionHelpers.CreateUninitialized<LocaleTable>();
        TestReflectionHelpers.SetInitProperty(localeTable, nameof(LocaleTable.Languages), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = "English"
        });
        TestReflectionHelpers.SetInitProperty(localeTable, nameof(LocaleTable.Menu), new Dictionary<string, Dictionary<string, object>>());
        TestReflectionHelpers.SetInitProperty(localeTable, nameof(LocaleTable.Global), new Dictionary<string, LazyLoad<GlobalLocaleDictionary>>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = new LazyLoad<GlobalLocaleDictionary>(() =>
            {
                GlobalLocaleDictionary d = [];
                foreach (var (k, v) in enLocales)
                {
                    d[k] = v;
                }
                return d;
            }, false)
        });

        JsonUtil jsonUtil = CreateSptJsonUtil();
        RandomUtil randomUtil = new(TestLoggerProxy.CreateNoOp<RandomUtil>(), cloner);
        LocaleService localeService = new(TestLoggerProxy.CreateNoOp<LocaleService>(), localeTable, localeConfig);
        InMemoryServerLocalisationService serverLoc = new(randomUtil, localeService, jsonUtil, enLocales);

        ItemBaseClassService itemBaseClassService = new(
            TestLoggerProxy.CreateNoOp<ItemBaseClassService>(),
            templateTable,
            serverLoc);
        if (items.Count > 0)
        {
            itemBaseClassService.HydrateItemBaseClassCache();
        }

        ItemConfig itemConfig = TestReflectionHelpers.CreateUninitialized<ItemConfig>();
        itemConfig.Blacklist = [];
        itemConfig.LootableItemBlacklist = [];
        ItemFilterService itemFilterService = new(itemConfig);

        Type hbHelperType = typeof(ItemHelper).GetConstructors()[0].GetParameters()[3].ParameterType;
        object hbHelper = RuntimeHelpers.GetUninitializedObject(hbHelperType);

        ItemHelper itemHelper = (ItemHelper)Activator.CreateInstance(
            typeof(ItemHelper),
            [
                TestLoggerProxy.CreateNoOp<ItemHelper>(),
                templateTable,
                randomUtil,
                hbHelper,
                itemBaseClassService,
                itemFilterService,
                serverLoc,
                localeService,
                cloner
            ])!;

        PmcConfig pmcConfig = TestReflectionHelpers.CreateUninitialized<PmcConfig>();
        pmcConfig.GlobalLootBlacklist = [];

        BotTable botTable = TestReflectionHelpers.CreateUninitialized<BotTable>();
        TestReflectionHelpers.SetInitProperty(botTable, nameof(BotTable.Types), new Dictionary<string, BotType>());

        SptMod boobsMod = TestReflectionHelpers.CreateUninitialized<SptMod>();
        TestReflectionHelpers.SetInitProperty(boobsMod, nameof(SptMod.Directory), AppContext.BaseDirectory);
        TestReflectionHelpers.SetInitProperty(boobsMod, nameof(SptMod.ModMetadata), new ModMetadata());
        TestReflectionHelpers.SetInitProperty(boobsMod, nameof(SptMod.Assemblies), new List<Assembly> { typeof(BoobsConstants).Assembly });

        ModItemCacheService modItemCacheService = new(
            TestLoggerProxy.CreateNoOp<ModItemCacheService>(),
            [boobsMod]);

        CustomItemService customItemService = new(
            TestLoggerProxy.CreateNoOp<CustomItemService>(),
            templateTable,
            localeTable,
            botTable,
            itemHelper,
            pmcConfig,
            itemBaseClassService,
            modItemCacheService,
            cloner);

        return new BoobsTestEnvironment
        {
            SourceLabel = sourceLabel,
            TemplateTable = templateTable,
            LocaleTable = localeTable,
            LocaleService = localeService,
            ItemBaseClassService = itemBaseClassService,
            CustomItemService = customItemService,
            PmcConfig = pmcConfig,
            Cloner = cloner,
            EnglishLocales = enLocales
        };
    }

    private static CachedLiveRawData LoadOrGetCachedLiveRaw(string fullRoot)
    {
        lock (Sync)
        {
            if (LiveCache.TryGetValue(fullRoot, out CachedLiveRawData? cached))
            {
                return cached;
            }

            JsonUtil jsonUtil = CreateSptJsonUtil();
            Dictionary<MongoId, TemplateItem> items = jsonUtil.DeserializeFromFile<Dictionary<MongoId, TemplateItem>>(
                IoPath.Combine(fullRoot, "database", "templates", "items.json"))
                ?? throw new InvalidDataException("Failed to deserialize items.json.");
            HandbookBase handbook = jsonUtil.DeserializeFromFile<HandbookBase>(
                IoPath.Combine(fullRoot, "database", "templates", "handbook.json"))
                ?? throw new InvalidDataException("Failed to deserialize handbook.json.");
            Dictionary<MongoId, double> prices = jsonUtil.DeserializeFromFile<Dictionary<MongoId, double>>(
                IoPath.Combine(fullRoot, "database", "templates", "prices.json"))
                ?? [];
            Dictionary<string, string> enLocales = jsonUtil.DeserializeFromFile<Dictionary<string, string>>(
                IoPath.Combine(fullRoot, "database", "locales", "global", "en.json"))
                ?? [];

            string localeConfigPath = IoPath.Combine(fullRoot, "configs", "locale.json");
            LocaleConfig localeConfig = File.Exists(localeConfigPath)
                ? (jsonUtil.DeserializeFromFile<LocaleConfig>(localeConfigPath) ?? CreateDefaultLocaleConfig())
                : CreateDefaultLocaleConfig();

            CachedLiveRawData loaded = new(items, handbook, prices, enLocales, localeConfig);
            LiveCache[fullRoot] = loaded;
            return loaded;
        }
    }

    private static LocaleConfig CreateDefaultLocaleConfig()
    {
        LocaleConfig cfg = TestReflectionHelpers.CreateUninitialized<LocaleConfig>();
        cfg.GameLocale = "en";
        cfg.ServerLocale = "en";
        cfg.ServerSupportedLocales = ["en"];
        cfg.Fallbacks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = "en"
        };
        return cfg;
    }

    // SPTarkov.Server.Core.Utils.JsonUtil mutates a process-wide static JsonSerializerOptions in its constructor;
    // constructing it once per test process (matching SPT's DI singleton) avoids read-only races under parallel xUnit runs.
    private static readonly Lazy<JsonUtil> SharedSptJsonUtil = new(static () =>
    {
        Assembly asm = typeof(JsonUtil).Assembly;
        List<IJsonConverterRegistrator> registrators = asm.GetTypes()
            .Where(static t => !t.IsAbstract
                               && !t.IsInterface
                               && typeof(IJsonConverterRegistrator).IsAssignableFrom(t)
                               && t.GetConstructors().Any(static c => c.GetParameters().Length == 0))
            .Select(static t => (IJsonConverterRegistrator)Activator.CreateInstance(t)!)
            .ToList();

        return new JsonUtil(registrators);
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    public static JsonUtil CreateSptJsonUtil() => SharedSptJsonUtil.Value;

    public static Slot CreateSlot(
        string name,
        IEnumerable<MongoId> filterIds,
        string? parent = null,
        double? maxCount = null) =>
        new()
        {
            Id = new MongoId().ToString(),
            Name = name,
            Parent = parent ?? new MongoId().ToString(),
            MaxCount = maxCount,
            Properties = new SlotProperties
            {
                Filters =
                [
                    new SlotFilter
                    {
                        Filter = [.. filterIds]
                    }
                ]
            }
        };

    public static TemplateItem CreateTemplateItem(
        MongoId id,
        MongoId parent = default,
        string type = "Item",
        string? name = null,
        TemplateItemProperties? properties = null) =>
        new()
        {
            Id = id,
            Name = name ?? id.ToString(),
            Parent = parent,
            Type = type,
            Properties = properties ?? new TemplateItemProperties()
        };

    public static SpawnpointTemplate CreateSpawnpointTemplate(
        string id,
        string? root,
        IEnumerable<SptLootItem> items,
        bool isAlwaysSpawn = false,
        bool isContainer = false,
        bool isGroupPosition = false) =>
        new()
        {
            Id = id,
            IsContainer = isContainer,
            UseGravity = false,
            RandomRotation = false,
            Position = default,
            Rotation = default,
            IsAlwaysSpawn = isAlwaysSpawn,
            IsGroupPosition = isGroupPosition,
            GroupPositions = [],
            Root = root,
            Items = items
        };

    public static LocationBase CreateLocationBase(string id)
    {
        LocationBase locBase = TestReflectionHelpers.CreateUninitialized<LocationBase>();
        locBase.Id = id;
        return locBase;
    }

    public static GlobalTable DeserializeGlobalTableForLoot(JsonUtil jsonUtil, string globalsPath)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(globalsPath));
        GlobalTable gt = TestReflectionHelpers.CreateUninitialized<GlobalTable>();
        if (doc.RootElement.TryGetProperty("ItemPresets", out JsonElement presetsEl))
        {
            Dictionary<MongoId, Preset> presets = jsonUtil.Deserialize<Dictionary<MongoId, Preset>>(presetsEl.GetRawText()) ?? [];
            TestReflectionHelpers.SetInitProperty(gt, nameof(GlobalTable.ItemPresets), presets);
        }

        PropertyInfo cfgProp = typeof(GlobalTable).GetProperty(nameof(GlobalTable.Configuration))!;
        object cfgObj = RuntimeHelpers.GetUninitializedObject(cfgProp.PropertyType);
        PropertyInfo? eventTypeProp = cfgProp.PropertyType.GetProperty("EventType");
        if (eventTypeProp != null)
        {
            object? emptyEvents = Activator.CreateInstance(eventTypeProp.PropertyType);
            eventTypeProp.SetValue(cfgObj, emptyEvents);
        }

        cfgProp.SetValue(gt, cfgObj);
        return gt;
    }

    public static SeasonalEventService CreateTestSeasonalEventService(SeasonalEventConfig? seasonalConfig = null)
    {
        ConstructorInfo ctor = typeof(SeasonalEventService).GetConstructors()[0];
        ParameterInfo[] parameters = ctor.GetParameters();
        object?[] args = new object?[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            Type pType = parameters[i].ParameterType;
            if (pType == typeof(ISptLogger<SeasonalEventService>))
            {
                args[i] = TestLoggerProxy.CreateNoOp<SeasonalEventService>();
            }
            else if (pType == typeof(SeasonalEventConfig) && seasonalConfig != null)
            {
                args[i] = seasonalConfig;
            }
            else if (pType == typeof(TimeUtil))
            {
                args[i] = new TimeUtil();
            }
            else if (pType.IsGenericType && pType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                args[i] = Array.CreateInstance(pType.GetGenericArguments()[0], 0);
            }
        }

        return (SeasonalEventService)ctor.Invoke(args);
    }
}
