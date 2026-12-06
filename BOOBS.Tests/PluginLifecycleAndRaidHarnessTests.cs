using System.Collections.Frozen;
using System.Reflection;
using System.Runtime.CompilerServices;
using BOOBS.Catalog;
using BOOBS.Core;
using BOOBS.Features;
using BOOBS.Loot;
using BOOBS.Progression;
using BOOBS.Tests.Fixtures;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Generators.Loot;
using SPTarkov.Server.Core.Helpers.InRaid;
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
using SPTarkov.Server.Core.Services.Server;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Cloners;
using SPTarkov.Server.Core.Utils.Json;
using IoPath = System.IO.Path;

namespace BOOBS.Tests;

public sealed class PluginLifecycleAndRaidHarnessTests
{
    // =========================================================================
    // 1. FORGE METADATA & SPT 4.1.6 DI / REFLECTION CONTRACT
    // =========================================================================

    [Fact]
    public void AssemblyDiContract_ForgeMetadataSinglePublicConstructorsAndInjectableLifetimes()
    {
        Assembly modAssembly = typeof(ModMetadata).Assembly;

        // 1. Forge static scanner expects a single concrete IModMetadata with parameterless constructor.
        Type[] metadataTypes = modAssembly.GetTypes()
            .Where(static t => !t.IsAbstract && !t.IsInterface && typeof(IModMetadata).IsAssignableFrom(t))
            .ToArray();
        Type metadataType = Assert.Single(metadataTypes);
        Assert.Equal(typeof(ModMetadata), metadataType);

        IModMetadata metadata = Assert.IsAssignableFrom<IModMetadata>(Activator.CreateInstance(metadataType));
        Assert.Equal(BoobsConstants.ModGuid, metadata.ModGuid);
        Assert.Equal(BoobsConstants.ModName, metadata.Name);
        Assert.Equal(BoobsConstants.ModAuthor, metadata.Author);
        Assert.Equal(BoobsConstants.ModVersion, metadata.Version.ToString());
        Assert.Equal(BoobsConstants.SptVersionRange, metadata.SptVersion.ToString());
        Assert.Equal(BoobsConstants.ModLicense, metadata.License);
        Assert.Equal(BoobsConstants.ModUrl, metadata.Url);
        Assert.Contains("TerribleTurtle", metadata.Contributors ?? []);

        // 2. Every [Injectable] class in BOOBS.dll must expose exactly one public instance constructor.
        Type[] injectableTypes = modAssembly.GetTypes()
            .Where(static t => t.GetCustomAttribute<Injectable>() != null)
            .OrderBy(static t => t.Name, StringComparer.Ordinal)
            .ToArray();

        Type[] expectedInjectables =
        [
            typeof(AmmoCatalogService),
            typeof(BoobsEarlyPlugin),
            typeof(BoobsLatePlugin),
            typeof(BoobsPreSavePlugin),
            typeof(ConfigProvider),
            typeof(CustomAmmoBoxService),
            typeof(LooseLootTransformer),
            typeof(LootWeightCalculator),
            typeof(SessionLevelTracker)
        ];
        Assert.Equal(expectedInjectables, injectableTypes);

        foreach (Type type in injectableTypes)
        {
            ConstructorInfo[] publicCtors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            Assert.True(
                publicCtors.Length == 1,
                $"Expected exactly 1 public constructor on [Injectable] type '{type.FullName}', found {publicCtors.Length}.");
        }

        // 3. Service singletons must be InjectionType.Singleton.
        Type[] expectedSingletons =
        [
            typeof(ConfigProvider),
            typeof(AmmoCatalogService),
            typeof(CustomAmmoBoxService),
            typeof(SessionLevelTracker),
            typeof(LootWeightCalculator),
            typeof(LooseLootTransformer)
        ];

        foreach (Type singletonType in expectedSingletons)
        {
            Injectable attr = singletonType.GetCustomAttribute<Injectable>()!;
            Assert.Equal(InjectionType.Singleton, attr.InjectionType);
        }

        Assert.Equal(
            BoobsConstants.SessionRouterPriority,
            typeof(SessionLevelTracker).GetCustomAttribute<Injectable>()!.TypePriority);

        // 4. Exactly 3 IOnLoad lifecycle hooks with strict pre-Handbook / pre-Save / PostLoad ordering.
        Type[] onLoadTypes = modAssembly.GetTypes()
            .Where(static t => !t.IsAbstract && !t.IsInterface && typeof(IOnLoad).IsAssignableFrom(t))
            .OrderBy(static t => t.GetCustomAttribute<Injectable>()?.TypePriority ?? int.MaxValue)
            .ToArray();

        Assert.Equal(
            [typeof(BoobsEarlyPlugin), typeof(BoobsPreSavePlugin), typeof(BoobsLatePlugin)],
            onLoadTypes);

        int earlyPrio = typeof(BoobsEarlyPlugin).GetCustomAttribute<Injectable>()!.TypePriority;
        int preSavePrio = typeof(BoobsPreSavePlugin).GetCustomAttribute<Injectable>()!.TypePriority;
        int latePrio = typeof(BoobsLatePlugin).GetCustomAttribute<Injectable>()!.TypePriority;

        Assert.Equal(499_950, earlyPrio);
        Assert.Equal(599_990, preSavePrio);
        Assert.Equal(1_000_000, latePrio);
        Assert.True(earlyPrio < OnLoadOrder.HandbookCallbacks);
        Assert.True(OnLoadOrder.HandbookCallbacks < preSavePrio);
        Assert.True(preSavePrio < OnLoadOrder.SaveCallbacks);
        Assert.Equal(OnLoadOrder.PostLoad, latePrio);
    }

    // =========================================================================
    // 2. ENABLED: FALSE SAVE-FILE SAFETY (CUSTOM BOXES REGISTERED, LOOT UNTOUCHED)
    // =========================================================================

    [Fact]
    public async Task Lifecycle_DisabledMod_RegistersAllCustomBoxesForSaveSafety_WithoutMutatingLooseLoot()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        ResolvedSettings disabledSettings = ConfigLoader.Resolve(new BoobsConfig
        {
            Enabled = false,
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = true
        });
        StubConfigProvider cfgProvider = new(disabledSettings);

        AmmoCatalogService catalogService = new(
            cfgProvider,
            env.TemplateTable,
            RecordingLogger<AmmoCatalogService>.Create(out _));
        CustomAmmoBoxService boxService = new(
            catalogService,
            env.TemplateTable,
            env.LocaleTable,
            env.LocaleService,
            env.CustomItemService,
            RecordingLogger<CustomAmmoBoxService>.Create(out _));
        LootWeightCalculator weightCalc = new(catalogService, boxService);
        StubSessionLevelTracker levelTracker = new(20);
        LooseLootTransformer transformer = new(
            cfgProvider,
            weightCalc,
            levelTracker,
            env.TemplateTable,
            RecordingLogger<LooseLootTransformer>.Create(out _));

        LooseLoot originalLoose = CreateSimpleAmmoBoxLooseLoot("sp_disabled_customs");
        LocationTable locationTable = CreateLocationTableWith(("Bigmap", "bigmap", originalLoose));

        BoobsEarlyPlugin early = new(
            cfgProvider,
            catalogService,
            boxService,
            RecordingLogger<BoobsEarlyPlugin>.Create(out LogCapture earlyLogs));
        BoobsPreSavePlugin preSave = new(
            cfgProvider,
            catalogService,
            boxService,
            RecordingLogger<BoobsPreSavePlugin>.Create(out LogCapture preSaveLogs));
        BoobsLatePlugin late = new(
            cfgProvider,
            catalogService,
            boxService,
            transformer,
            locationTable,
            RecordingLogger<BoobsLatePlugin>.Create(out LogCapture lateLogs));

        // 1. Early load (499,950): registers all 173 curated custom boxes even when enabled: false.
        await early.OnLoadAsync(CancellationToken.None);
        Assert.Equal(173, boxService.RegisteredBoxIds.Count);
        Assert.Contains(earlyLogs.Warnings, static w => w.Contains("enabled: false", StringComparison.OrdinalIgnoreCase)
                                                        && w.Contains("save-file safety", StringComparison.OrdinalIgnoreCase));

        // 2. Late modded round arrives at 525,000; pre-save catch-up (599,990) still registers it for save safety.
        MongoId lateModBulletId = InjectModdedRifleAndAmmo(env, "65creedmoor_disabled", "Caliber65Creedmoor", pen: 30, dmg: 75);
        await preSave.OnLoadAsync(CancellationToken.None);

        Assert.Equal(174, boxService.RegisteredBoxIds.Count);
        Assert.True(catalogService.AmmoBoxesByBulletId.TryGetValue(lateModBulletId, out ResolvedAmmoBox? moddedBox));
        Assert.True(env.TemplateTable.Items.ContainsKey(moddedBox.BoxMongoId));
        Assert.Contains(preSaveLogs.Infos, static m => m.Contains("1 late modded box", StringComparison.Ordinal));

        // 3. PostLoad (1,000,000): skips completely so LooseLoot is untouched and zero Ready log emitted.
        await late.OnLoadAsync(CancellationToken.None);
        LooseLoot? readBack = locationTable.Bigmap!.LooseLoot!.Value;
        Assert.Same(originalLoose, readBack);
        Assert.Empty(lateLogs.Successes);
        Assert.Empty(lateLogs.Errors);
    }

    // =========================================================================
    // 3. PRE-SAVE CATCH-UP (599,990), POST-LOAD RE-TIER & OVERRIDE DIAGNOSTICS
    // =========================================================================

    [Fact]
    public async Task Lifecycle_PreSaveCatchUp_PostLoadStatRefresh_AndOverrideDiagnostics()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        CuratedCatalog curated = CuratedCatalogLoader.LoadEmbeddedDefault();
        CuratedAmmoBox bp545 = curated.AmmoBoxesByKey["5_45x39_BP"];
        CuratedAmmoBox bs545 = curated.AmmoBoxesByKey["5_45x39_BS"];
        MongoId unresolvedOverrideId = new("deadbeefdeadbeefdeadbeef");
        MongoId unresolvedIncludeId = new("cafebabecafebabecafebabe");

        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig
        {
            Enabled = true,
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = true,
            EnableFlares = false,
            MapMultipliers = new Dictionary<string, double?>
            {
                ["customs"] = 1.25,
                ["atlantis_typo"] = 2.0
            },
            CaliberMultipliers = new Dictionary<string, double?>
            {
                ["5_45x39"] = 1.5,
                ["Flares"] = 2.0,
                ["99x99_nonexistent"] = 3.0
            },
            ExcludedItems =
            [
                bp545.BulletId.ToString(),
                bs545.BoxMongoId.ToString()
            ],
            IncludedItems =
            [
                unresolvedIncludeId.ToString()
            ],
            ItemMultipliers = new Dictionary<string, double?>
            {
                [bp545.BulletId.ToString()] = 4.0,       // direct same-ID conflict (warned by ConfigLoader)
                [bp545.BoxMongoId.ToString()] = 2.5,     // cross-ID sibling conflict via AmmoBoxesByBoxId (bullet excluded)
                [bs545.BulletId.ToString()] = 3.0,       // cross-ID sibling conflict via AmmoBoxesByBulletId (box excluded)
                [unresolvedOverrideId.ToString()] = 2.0  // absent from catalog
            }
        }, RecordingLogger<ConfigProvider>.Create(out LogCapture configLogs));
        StubConfigProvider cfgProvider = new(settings);

        AmmoCatalogService catalogService = new(
            cfgProvider,
            env.TemplateTable,
            RecordingLogger<AmmoCatalogService>.Create(out _));
        CustomAmmoBoxService boxService = new(
            catalogService,
            env.TemplateTable,
            env.LocaleTable,
            env.LocaleService,
            env.CustomItemService,
            RecordingLogger<CustomAmmoBoxService>.Create(out _));
        LootWeightCalculator weightCalc = new(catalogService, boxService);
        StubSessionLevelTracker levelTracker = new(24);
        LooseLootTransformer transformer = new(
            cfgProvider,
            weightCalc,
            levelTracker,
            env.TemplateTable,
            RecordingLogger<LooseLootTransformer>.Create(out _));

        LooseLoot customsLoose = CreateSimpleAmmoBoxLooseLoot("sp_customs_box");
        LocationTable locationTable = CreateLocationTableWith(("Bigmap", "bigmap", customsLoose));

        BoobsEarlyPlugin early = new(
            cfgProvider,
            catalogService,
            boxService,
            RecordingLogger<BoobsEarlyPlugin>.Create(out LogCapture earlyLogs));
        BoobsPreSavePlugin preSave = new(
            cfgProvider,
            catalogService,
            boxService,
            RecordingLogger<BoobsPreSavePlugin>.Create(out LogCapture preSaveLogs));
        BoobsLatePlugin late = new(
            cfgProvider,
            catalogService,
            boxService,
            transformer,
            locationTable,
            RecordingLogger<BoobsLatePlugin>.Create(out LogCapture lateLogs));

        // Phase 1: Early load (499,950)
        await early.OnLoadAsync(CancellationToken.None);
        Assert.Equal(173, boxService.RegisteredBoxIds.Count);
        Assert.Empty(earlyLogs.Errors);

        // Phase 2: Modded weapon & round added between 499,951 and 599,989 (initially Crap tier)
        MongoId lateBulletId = InjectModdedRifleAndAmmo(env, "65creedmoor_late", "Caliber65Creedmoor", pen: 18, dmg: 50);
        await preSave.OnLoadAsync(CancellationToken.None);

        Assert.Equal(174, boxService.RegisteredBoxIds.Count);
        Assert.True(catalogService.AmmoBoxesByBulletId.TryGetValue(lateBulletId, out ResolvedAmmoBox? beforeRetier));
        Assert.Equal(AmmoTier.Crap, beforeRetier.Tier);
        Assert.Equal(
            DeterministicIdGenerator.ComputeHashId(lateBulletId),
            beforeRetier.BoxMongoId);
        Assert.True(env.TemplateTable.Items.ContainsKey(beforeRetier.BoxMongoId));
        Assert.Contains(preSaveLogs.Infos, static m => m.Contains("1 late modded box", StringComparison.Ordinal));
        Assert.Empty(preSaveLogs.Errors);

        // Phase 3: Late rebalance mod raises pen to 55 before PostLoad (1,000,000)
        env.TemplateTable.Items[lateBulletId].Properties!.PenetrationPower = 55;
        await late.OnLoadAsync(CancellationToken.None);

        Assert.Empty(lateLogs.Errors);
        Assert.Equal(AmmoTier.PenVeryHigh, catalogService.AmmoBoxesByBulletId[lateBulletId].Tier);

        // Verify diagnostics: warnings for bad map, bad caliber, disabled Flares, unresolved ID, and excluded/multiplier conflicts.
        Assert.Contains(lateLogs.Warnings, static w => w.Contains("mapMultipliers entry 'atlantis_typo'", StringComparison.Ordinal));
        Assert.DoesNotContain(lateLogs.Warnings, static w => w.Contains("mapMultipliers entry 'customs'", StringComparison.Ordinal));
        Assert.Contains(lateLogs.Warnings, static w => w.Contains("caliberMultipliers entry '99x99_nonexistent'", StringComparison.Ordinal));
        Assert.DoesNotContain(lateLogs.Warnings, static w => w.Contains("caliberMultipliers entry '5_45x39'", StringComparison.Ordinal));
        Assert.Contains(lateLogs.Warnings, static w => w.Contains("'Flares'", StringComparison.Ordinal)
                                                       && w.Contains("disabled", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(lateLogs.Warnings, w => w.Contains(unresolvedOverrideId.ToString(), StringComparison.Ordinal)
                                                && w.Contains(unresolvedIncludeId.ToString(), StringComparison.Ordinal));
        Assert.Contains(configLogs.Warnings, w => w.Contains("excludedItems", StringComparison.Ordinal)
                                                  && w.Contains(bp545.BulletId.ToString(), StringComparison.Ordinal));
        Assert.Contains(lateLogs.Warnings, w => w.Contains("excludedItems", StringComparison.Ordinal)
                                                && w.Contains(bp545.BoxMongoId.ToString(), StringComparison.Ordinal)
                                                && w.Contains(bs545.BulletId.ToString(), StringComparison.Ordinal));

        // Exactly 1 readiness success line reporting preset, counts, locations, and retiered count.
        string readyLine = Assert.Single(lateLogs.Successes);
        Assert.Contains("Ready v4.0.0", readyLine, StringComparison.Ordinal);
        Assert.Contains("boxes: 174", readyLine, StringComparison.Ordinal);
        Assert.Contains("locations: 1", readyLine, StringComparison.Ordinal);
        Assert.Contains("retiered: 1", readyLine, StringComparison.Ordinal);

        // Confirm transformer is actually attached to Customs LooseLoot and respects the 1.25x map multiplier.
        LooseLoot? transformed = locationTable.Bigmap!.LooseLoot!.Value;
        Assert.NotNull(transformed);
        Assert.NotSame(customsLoose, transformed);
        Spawnpoint transformedSpot = Assert.Single(transformed.Spawnpoints!);
        Assert.Equal(0.50 * 1.25, transformedSpot.Probability!.Value, precision: 6);
        Assert.Contains(transformedSpot.Template!.Items!, item => item.Template == beforeRetier.BoxMongoId);
    }

    // =========================================================================
    // 4. CATCH-AND-LOG BOUNDARY ISOLATION ACROSS ALL THREE HOOKS
    // =========================================================================

    [Fact]
    public async Task Lifecycle_CatchAndLogBoundaries_IsolatesPluginAndPerMapFailures()
    {
        ResolvedSettings enabledSettings = ConfigLoader.Resolve(new BoobsConfig { Enabled = true });
        StubConfigProvider cfgProvider = new(enabledSettings);

        ThrowingCatalogService throwingCatalog = new();
        StubBoxService stubBoxes = new();

        BoobsEarlyPlugin early = new(
            cfgProvider,
            throwingCatalog,
            stubBoxes,
            RecordingLogger<BoobsEarlyPlugin>.Create(out LogCapture earlyLogs));
        BoobsPreSavePlugin preSave = new(
            cfgProvider,
            throwingCatalog,
            stubBoxes,
            RecordingLogger<BoobsPreSavePlugin>.Create(out LogCapture preSaveLogs));

        // Early and PreSave must never throw out of OnLoadAsync.
        await early.OnLoadAsync(CancellationToken.None);
        await preSave.OnLoadAsync(CancellationToken.None);
        Assert.Contains(earlyLogs.Errors, static e => e.Contains("Simulated catalog failure", StringComparison.Ordinal));
        Assert.Contains(preSaveLogs.Errors, static e => e.Contains("Simulated catalog failure", StringComparison.Ordinal));

        // Late plugin must survive RefreshStatsAtPostLoad throwing AND isolate per-map Register failures.
        LooseLoot customsLoose = CreateSimpleAmmoBoxLooseLoot("sp_1");
        LooseLoot streetsLoose = CreateSimpleAmmoBoxLooseLoot("sp_2");
        LocationTable locationTable = CreateLocationTableWith(
            ("Bigmap", "bigmap", customsLoose),
            ("TarkovStreets", "tarkovstreets", streetsLoose));

        FlakyTransformer flakyTransformer = new(failMapId: "bigmap");
        BoobsLatePlugin late = new(
            cfgProvider,
            throwingCatalog,
            stubBoxes,
            flakyTransformer,
            locationTable,
            RecordingLogger<BoobsLatePlugin>.Create(out LogCapture lateLogs));

        await late.OnLoadAsync(CancellationToken.None);

        Assert.Contains(lateLogs.Errors, static e => e.Contains("Simulated post-load refresh failure", StringComparison.Ordinal));
        Assert.Contains(lateLogs.Errors, static e => e.Contains("Simulated map registration failure", StringComparison.Ordinal));
        Assert.Equal(["tarkovstreets"], flakyTransformer.RegisteredMapIds);
        string readyLine = Assert.Single(lateLogs.Successes);
        Assert.Contains("locations: 1", readyLine, StringComparison.Ordinal);
    }

    // =========================================================================
    // 5. LIVE SPT 4.1.6 LOCATIONLOOTGENERATOR.GENERATEDYNAMICLOOT RAID HARNESS
    // =========================================================================

    [SptDataFact]
    public async Task LiveSptData_LocationLootGenerator_CustomsAndStreets_SpawnsPopulatedBoxesWithUniqueInstanceIds()
    {
        string sptDataRoot = SptDatabaseLoader.GetLiveSptDataPathOrThrow();
        BoobsTestEnvironment env = SptDatabaseLoader.CreateLiveEnvironment(sptDataRoot);
        JsonUtil jsonUtil = SptDatabaseLoader.CreateSptJsonUtil();

        // Wire live Locations (Customs + Streets) and real SPT 4.1.6 LocationLootGenerator.
        Location bigmap = LoadLiveLocation(sptDataRoot, "bigmap", jsonUtil);
        Location streets = LoadLiveLocation(sptDataRoot, "tarkovstreets", jsonUtil);

        LocationTable locationTable = CreateUninitialized<LocationTable>();
        SetInitProperty(locationTable, nameof(LocationTable.Bigmap), bigmap);
        SetInitProperty(locationTable, nameof(LocationTable.TarkovStreets), streets);

        GlobalTable globalTable = jsonUtil.DeserializeFromFile<GlobalTable>(
            IoPath.Combine(sptDataRoot, "database", "globals.json"))
            ?? throw new InvalidDataException("Failed to deserialize live globals.json.");

        LocationConfig locationConfig = jsonUtil.DeserializeFromFile<LocationConfig>(
            IoPath.Combine(sptDataRoot, "configs", "location.json"))
            ?? throw new InvalidDataException("Failed to deserialize live configs/location.json.");

        SeasonalEventConfig seasonalEventConfig = jsonUtil.DeserializeFromFile<SeasonalEventConfig>(
            IoPath.Combine(sptDataRoot, "configs", "seasonalevents.json"))
            ?? throw new InvalidDataException("Failed to deserialize live configs/seasonalevents.json.");
        seasonalEventConfig.EnableSeasonalEventDetection = false;
        seasonalEventConfig.Events = [];

        ItemConfig itemConfig = jsonUtil.DeserializeFromFile<ItemConfig>(
            IoPath.Combine(sptDataRoot, "configs", "item.json"))
            ?? throw new InvalidDataException("Failed to deserialize live configs/item.json.");

        RandomUtil randomUtil = new(RecordingLogger<RandomUtil>.Create(out _), env.Cloner);
        InMemoryServerLocalisationService serverLoc = new(randomUtil, env.LocaleService, jsonUtil, env.EnglishLocales);
        ItemFilterService itemFilterService = new(itemConfig);

        Type hbHelperType = typeof(ItemHelper).GetConstructors()[0].GetParameters()[3].ParameterType;
        object hbHelper = RuntimeHelpers.GetUninitializedObject(hbHelperType);

        ItemHelper itemHelper = (ItemHelper)Activator.CreateInstance(
            typeof(ItemHelper),
            [
                RecordingLogger<ItemHelper>.Create(out _),
                env.TemplateTable,
                randomUtil,
                hbHelper,
                env.ItemBaseClassService,
                itemFilterService,
                serverLoc,
                env.LocaleService,
                env.Cloner
            ])!;

        PresetHelper presetHelper = new(globalTable, itemHelper, env.Cloner);

        BotTable botTable = CreateUninitialized<BotTable>();
        SetInitProperty(botTable, nameof(BotTable.Types), new Dictionary<string, BotType>());

        SeasonalEventService seasonalEventService = new(
            RecordingLogger<SeasonalEventService>.Create(out _),
            env.LocaleTable,
            globalTable,
            botTable,
            locationTable,
            new TimeUtil(),
            null!,
            serverLoc,
            null!,
            CreateUninitialized<HttpConfig>(),
            locationConfig,
            CreateUninitialized<QuestConfig>(),
            seasonalEventConfig,
            CreateUninitialized<WeatherConfig>(),
            randomUtil);

        CounterTrackerHelper counterTrackerHelper = new();

        LocationLootGenerator lootGenerator = new(
            RecordingLogger<LocationLootGenerator>.Create(out LogCapture generatorLogs),
            locationTable,
            randomUtil,
            itemHelper,
            presetHelper,
            serverLoc,
            seasonalEventService,
            itemFilterService,
            locationConfig,
            seasonalEventConfig,
            counterTrackerHelper,
            env.Cloner);

        // Execute the complete 3-stage BOOBS plugin lifecycle on Balanced preset.
        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig
        {
            Enabled = true,
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = true
        });
        StubConfigProvider cfgProvider = new(settings);

        AmmoCatalogService catalogService = new(
            cfgProvider,
            env.TemplateTable,
            RecordingLogger<AmmoCatalogService>.Create(out _));
        CustomAmmoBoxService boxService = new(
            catalogService,
            env.TemplateTable,
            env.LocaleTable,
            env.LocaleService,
            env.CustomItemService,
            RecordingLogger<CustomAmmoBoxService>.Create(out _));
        LootWeightCalculator weightCalc = new(catalogService, boxService);
        StubSessionLevelTracker levelTracker = new(24);
        LooseLootTransformer transformer = new(
            cfgProvider,
            weightCalc,
            levelTracker,
            env.TemplateTable,
            RecordingLogger<LooseLootTransformer>.Create(out _));

        BoobsEarlyPlugin early = new(cfgProvider, catalogService, boxService, RecordingLogger<BoobsEarlyPlugin>.Create(out LogCapture earlyLogs));
        BoobsPreSavePlugin preSave = new(cfgProvider, catalogService, boxService, RecordingLogger<BoobsPreSavePlugin>.Create(out LogCapture preSaveLogs));
        BoobsLatePlugin late = new(cfgProvider, catalogService, boxService, transformer, locationTable, RecordingLogger<BoobsLatePlugin>.Create(out LogCapture lateLogs));

        await early.OnLoadAsync(CancellationToken.None);
        await preSave.OnLoadAsync(CancellationToken.None);
        await late.OnLoadAsync(CancellationToken.None);

        Assert.Empty(earlyLogs.Errors);
        Assert.Empty(preSaveLogs.Errors);
        Assert.Empty(lateLogs.Errors);
        CuratedCatalog curated = CuratedCatalogLoader.LoadEmbeddedDefault();
        Assert.True(boxService.RegisteredBoxIds.Count >= curated.AmmoBoxes.Length);
        foreach (CuratedAmmoBox curatedBox in curated.AmmoBoxes)
        {
            Assert.Contains(curatedBox.BoxMongoId, boxService.RegisteredBoxIds);
        }
        Assert.Single(lateLogs.Successes);

        // Generate 2 consecutive raids on both Customs and Streets via real SPT LocationLootGenerator.GenerateDynamicLoot.
        (string MapId, Location Location)[] targets =
        [
            ("bigmap", bigmap),
            ("tarkovstreets", streets)
        ];

        foreach ((string mapId, Location location) in targets)
        {
            Dictionary<string, IEnumerable<StaticAmmoDetails>> staticAmmo = location.StaticAmmo ?? [];

            for (int raid = 1; raid <= 2; raid++)
            {
                LooseLoot raidLooseLoot = location.LooseLoot!.Value!;
                List<SpawnpointTemplate> generatedSpots = lootGenerator.GenerateDynamicLoot(raidLooseLoot, staticAmmo, mapId);

                Assert.NotEmpty(generatedSpots);

                HashSet<MongoId> allInstanceIds = [];
                int spawnedBoobsBoxCount = 0;

                foreach (SpawnpointTemplate spot in generatedSpots)
                {
                    SptLootItem[] items = spot.Items?.ToArray() ?? [];
                    Assert.NotEmpty(items);

                    foreach (SptLootItem item in items)
                    {
                        Assert.False(item.Id.IsEmpty, $"Empty item instance ID on {mapId} raid {raid} spot '{spot.Id}'.");
                        Assert.True(
                            allInstanceIds.Add(item.Id),
                            $"Duplicate item instance ID '{item.Id}' generated on {mapId} raid {raid} spot '{spot.Id}'.");
                    }

                    SptLootItem? rootItem = items.FirstOrDefault(i => i.Id.ToString() == spot.Root)
                        ?? items.FirstOrDefault(static i => string.IsNullOrEmpty(i.ParentId));
                    if (rootItem == null)
                    {
                        continue;
                    }

                    if (!boxService.RegisteredBoxesById.TryGetValue(rootItem.Template, out RegisteredBoxRecord? registeredBox))
                    {
                        continue;
                    }

                    spawnedBoobsBoxCount++;

                    SptLootItem[] cartridges = items
                        .Where(i => string.Equals(i.ParentId, rootItem.Id.ToString(), StringComparison.Ordinal)
                                    && string.Equals(i.SlotId, "cartridges", StringComparison.Ordinal))
                        .ToArray();

                    Assert.NotEmpty(cartridges);

                    double totalRounds = 0.0;
                    foreach (SptLootItem stack in cartridges)
                    {
                        Assert.Equal(registeredBox.BulletId, stack.Template);
                        double stackCount = stack.Upd?.StackObjectsCount ?? 1.0;
                        Assert.True(
                            stackCount >= 1.0 && stackCount <= registeredBox.BulletCount,
                            $"Unexpected cartridge stack count {stackCount} for box '{registeredBox.BoxMongoId}' (max {registeredBox.BulletCount}) on {mapId} raid {raid}.");
                        totalRounds += stackCount;
                    }

                    Assert.Equal(registeredBox.BulletCount, (int)Math.Round(totalRounds));
                }

                Assert.True(
                    spawnedBoobsBoxCount > 0,
                    $"Expected at least 1 BOOBS custom ammo box to spawn on {mapId} raid {raid}, got 0 out of {generatedSpots.Count} spots.");
            }
        }

        Assert.Empty(generatorLogs.Errors);
    }

    [SptDataFact]
    public async Task LiveSptData_LocationLootGenerator_All13PlayableMaps_GenerateValidPopulatedBoxes()
    {
        string sptDataRoot = SptDatabaseLoader.GetLiveSptDataPathOrThrow();

        (string MapId, string PropertyName)[] all13Maps =
        [
            ("bigmap", nameof(LocationTable.Bigmap)),
            ("factory4_day", nameof(LocationTable.Factory4Day)),
            ("factory4_night", nameof(LocationTable.Factory4Night)),
            ("interchange", nameof(LocationTable.Interchange)),
            ("laboratory", nameof(LocationTable.Laboratory)),
            ("labyrinth", nameof(LocationTable.Labyrinth)),
            ("lighthouse", nameof(LocationTable.Lighthouse)),
            ("rezervbase", nameof(LocationTable.RezervBase)),
            ("sandbox", nameof(LocationTable.Sandbox)),
            ("sandbox_high", nameof(LocationTable.SandboxHigh)),
            ("shoreline", nameof(LocationTable.Shoreline)),
            ("tarkovstreets", nameof(LocationTable.TarkovStreets)),
            ("woods", nameof(LocationTable.Woods))
        ];

        BoobsTestEnvironment env = SptDatabaseLoader.CreateLiveEnvironment(sptDataRoot);
        JsonUtil jsonUtil = SptDatabaseLoader.CreateSptJsonUtil();

        LocationTable locationTable = CreateUninitialized<LocationTable>();
        List<(string MapId, Location Location)> loadedMaps = [];
        foreach ((string mapId, string propName) in all13Maps)
        {
            Location loc = LoadLiveLocation(sptDataRoot, mapId, jsonUtil);
            SetInitProperty(locationTable, propName, loc);
            loadedMaps.Add((mapId, loc));
        }

        GlobalTable globalTable = jsonUtil.DeserializeFromFile<GlobalTable>(
            IoPath.Combine(sptDataRoot, "database", "globals.json"))
            ?? throw new InvalidDataException("Failed to deserialize live globals.json.");
        LocationConfig locationConfig = jsonUtil.DeserializeFromFile<LocationConfig>(
            IoPath.Combine(sptDataRoot, "configs", "location.json"))
            ?? throw new InvalidDataException("Failed to deserialize live configs/location.json.");
        SeasonalEventConfig seasonalEventConfig = jsonUtil.DeserializeFromFile<SeasonalEventConfig>(
            IoPath.Combine(sptDataRoot, "configs", "seasonalevents.json"))
            ?? throw new InvalidDataException("Failed to deserialize live configs/seasonalevents.json.");
        seasonalEventConfig.EnableSeasonalEventDetection = false;
        seasonalEventConfig.Events = [];
        ItemConfig itemConfig = jsonUtil.DeserializeFromFile<ItemConfig>(
            IoPath.Combine(sptDataRoot, "configs", "item.json"))
            ?? throw new InvalidDataException("Failed to deserialize live configs/item.json.");

        RandomUtil randomUtil = new(RecordingLogger<RandomUtil>.Create(out _), env.Cloner);
        InMemoryServerLocalisationService serverLoc = new(randomUtil, env.LocaleService, jsonUtil, env.EnglishLocales);
        ItemFilterService itemFilterService = new(itemConfig);
        Type hbHelperType = typeof(ItemHelper).GetConstructors()[0].GetParameters()[3].ParameterType;
        object hbHelper = RuntimeHelpers.GetUninitializedObject(hbHelperType);
        ItemHelper itemHelper = (ItemHelper)Activator.CreateInstance(
            typeof(ItemHelper),
            [
                RecordingLogger<ItemHelper>.Create(out _),
                env.TemplateTable,
                randomUtil,
                hbHelper,
                env.ItemBaseClassService,
                itemFilterService,
                serverLoc,
                env.LocaleService,
                env.Cloner
            ])!;
        PresetHelper presetHelper = new(globalTable, itemHelper, env.Cloner);
        BotTable botTable = CreateUninitialized<BotTable>();
        SetInitProperty(botTable, nameof(BotTable.Types), new Dictionary<string, BotType>());
        SeasonalEventService seasonalEventService = new(
            RecordingLogger<SeasonalEventService>.Create(out _),
            env.LocaleTable,
            globalTable,
            botTable,
            locationTable,
            new TimeUtil(),
            null!,
            serverLoc,
            null!,
            CreateUninitialized<HttpConfig>(),
            locationConfig,
            CreateUninitialized<QuestConfig>(),
            seasonalEventConfig,
            CreateUninitialized<WeatherConfig>(),
            randomUtil);
        LocationLootGenerator lootGenerator = new(
            RecordingLogger<LocationLootGenerator>.Create(out LogCapture generatorLogs),
            locationTable,
            randomUtil,
            itemHelper,
            presetHelper,
            serverLoc,
            seasonalEventService,
            itemFilterService,
            locationConfig,
            seasonalEventConfig,
            new CounterTrackerHelper(),
            env.Cloner);

        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig
        {
            Enabled = true,
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = true
        });
        StubConfigProvider cfgProvider = new(settings);
        AmmoCatalogService catalogService = new(cfgProvider, env.TemplateTable, RecordingLogger<AmmoCatalogService>.Create(out _));
        CustomAmmoBoxService boxService = new(catalogService, env.TemplateTable, env.LocaleTable, env.LocaleService, env.CustomItemService, RecordingLogger<CustomAmmoBoxService>.Create(out _));
        LootWeightCalculator weightCalc = new(catalogService, boxService);
        LooseLootTransformer transformer = new(cfgProvider, weightCalc, new StubSessionLevelTracker(24), env.TemplateTable, RecordingLogger<LooseLootTransformer>.Create(out _));

        BoobsEarlyPlugin early = new(cfgProvider, catalogService, boxService, RecordingLogger<BoobsEarlyPlugin>.Create(out LogCapture earlyLogs));
        BoobsPreSavePlugin preSave = new(cfgProvider, catalogService, boxService, RecordingLogger<BoobsPreSavePlugin>.Create(out LogCapture preSaveLogs));
        BoobsLatePlugin late = new(cfgProvider, catalogService, boxService, transformer, locationTable, RecordingLogger<BoobsLatePlugin>.Create(out LogCapture lateLogs));

        await early.OnLoadAsync(CancellationToken.None);
        await preSave.OnLoadAsync(CancellationToken.None);
        await late.OnLoadAsync(CancellationToken.None);

        Assert.Empty(earlyLogs.Errors);
        Assert.Empty(preSaveLogs.Errors);
        Assert.Empty(lateLogs.Errors);

        int mapsWithSpawnedBoobsBoxes = 0;
        foreach ((string mapId, Location location) in loadedMaps)
        {
            Dictionary<string, IEnumerable<StaticAmmoDetails>> staticAmmo = location.StaticAmmo ?? [];
            LooseLoot raidLooseLoot = location.LooseLoot!.Value!;
            List<SpawnpointTemplate> generatedSpots = lootGenerator.GenerateDynamicLoot(raidLooseLoot, staticAmmo, mapId);

            Assert.NotEmpty(generatedSpots);

            HashSet<MongoId> allInstanceIds = [];
            int boobsBoxesOnMap = 0;

            foreach (SpawnpointTemplate spot in generatedSpots)
            {
                SptLootItem[] items = spot.Items?.ToArray() ?? [];
                Assert.NotEmpty(items);

                foreach (SptLootItem item in items)
                {
                    Assert.False(item.Id.IsEmpty, $"Empty instance ID on {mapId} spot '{spot.Id}'.");
                    Assert.True(allInstanceIds.Add(item.Id), $"Duplicate instance ID '{item.Id}' on {mapId}.");
                }

                SptLootItem? rootItem = items.FirstOrDefault(i => i.Id.ToString() == spot.Root)
                    ?? items.FirstOrDefault(static i => string.IsNullOrEmpty(i.ParentId));
                if (rootItem == null || !boxService.RegisteredBoxesById.TryGetValue(rootItem.Template, out RegisteredBoxRecord? box))
                {
                    continue;
                }

                boobsBoxesOnMap++;

                SptLootItem[] cartridges = items
                    .Where(i => string.Equals(i.ParentId, rootItem.Id.ToString(), StringComparison.Ordinal)
                                && string.Equals(i.SlotId, "cartridges", StringComparison.Ordinal))
                    .ToArray();
                Assert.NotEmpty(cartridges);
                double totalRounds = cartridges.Sum(static c => c.Upd?.StackObjectsCount ?? 1.0);
                Assert.Equal(box.BulletCount, (int)Math.Round(totalRounds));
            }

            if (boobsBoxesOnMap > 0)
            {
                mapsWithSpawnedBoobsBoxes++;
            }
        }

        Assert.True(mapsWithSpawnedBoobsBoxes >= 10, $"Expected BOOBS boxes on at least 10/13 maps, got {mapsWithSpawnedBoobsBoxes}.");
        Assert.Empty(generatorLogs.Errors);
    }

    [Fact]
    public void RealismModSimulation_PostLoadTemplateRemovalAndPenMutation_RetiersSafelyWithoutCrash()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        MongoId bulletA = InjectModdedRifleAndAmmo(env, "65_fmj", "Caliber65Creedmoor", pen: 24, dmg: 78);
        MongoId bulletB = new("b00000000000000000000021");
        MongoId magB = new("b00000000000000000000022");
        MongoId weaponB = new("b00000000000000000000023");
        env.AddAmmoTemplate(
            id: bulletB,
            name: "patron_65_ap",
            caliber: "Caliber65Creedmoor",
            penetrationPower: 38,
            damage: 70,
            handbookPrice: 900.0,
            stackMaxSize: 40,
            localeName: "6.5 AP",
            localeShortName: "65AP");
        env.AddMagazineTemplate(magB, "mag_65_ap", [bulletB]);
        env.AddWeaponTemplate(
            weaponB,
            "weap_65_ap",
            "Caliber65Creedmoor",
            chamberAmmoIds: [bulletB],
            compatibleMagazineIds: [magB]);
        env.ItemBaseClassService.HydrateItemBaseClassCache();

        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig
        {
            Enabled = true,
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = true
        });
        AmmoCatalogService catalogService = new(
            new StubConfigProvider(settings),
            env.TemplateTable,
            RecordingLogger<AmmoCatalogService>.Create(out LogCapture logs));

        catalogService.HydrateOrCatchUp();
        Assert.Equal(AmmoTier.FleshMedium, catalogService.AmmoBoxesByBulletId[bulletA].Tier);
        Assert.Equal(AmmoTier.PenHigh, catalogService.AmmoBoxesByBulletId[bulletB].Tier);

        // Simulate a Realism/Ballistics mod raising bulletA pen to AP and removing bulletB from TemplateTable before PostLoad.
        env.TemplateTable.Items[bulletA].Properties!.PenetrationPower = 52;
        env.TemplateTable.Items.Remove(bulletB);

        int retiered = catalogService.RefreshStatsAtPostLoad();

        Assert.Equal(1, retiered);
        Assert.Equal(AmmoTier.PenVeryHigh, catalogService.AmmoBoxesByBulletId[bulletA].Tier);
        Assert.Equal(AmmoTier.PenHigh, catalogService.AmmoBoxesByBulletId[bulletB].Tier);
        Assert.Empty(logs.Errors);
    }

    [Fact]
    public async Task Lifecycle_EnableAutoDiscoveryFalse_RegistersModdedBoxesPreSave_AndNeverSpawnsThemInLooseLoot()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        MongoId earlyModBulletId = new("f10000000000000000000001");
        MongoId earlyModGunId = new("f10000000000000000000002");
        env.AddAmmoTemplate(earlyModBulletId, "patron_early_nodisc", "Caliber65Creedmoor", penetrationPower: 40, damage: 70, handbookPrice: 700.0);
        env.AddWeaponTemplate(earlyModGunId, "weapon_early_nodisc", "Caliber65Creedmoor", chamberAmmoIds: [earlyModBulletId]);
        env.ItemBaseClassService.HydrateItemBaseClassCache();

        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig
        {
            Enabled = true,
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = false
        });
        StubConfigProvider cfgProvider = new(settings);

        AmmoCatalogService catalogService = new(cfgProvider, env.TemplateTable, RecordingLogger<AmmoCatalogService>.Create(out _));
        CustomAmmoBoxService boxService = new(catalogService, env.TemplateTable, env.LocaleTable, env.LocaleService, env.CustomItemService, RecordingLogger<CustomAmmoBoxService>.Create(out _));
        LootWeightCalculator weightCalc = new(catalogService, boxService);
        LooseLootTransformer transformer = new(cfgProvider, weightCalc, new StubSessionLevelTracker(24), env.TemplateTable, RecordingLogger<LooseLootTransformer>.Create(out _));

        LooseLoot customsLoose = CreateSimpleAmmoBoxLooseLoot("sp_nodisc_customs");
        LocationTable locationTable = CreateLocationTableWith(("Bigmap", "bigmap", customsLoose));

        BoobsEarlyPlugin early = new(cfgProvider, catalogService, boxService, RecordingLogger<BoobsEarlyPlugin>.Create(out LogCapture earlyLogs));
        BoobsPreSavePlugin preSave = new(cfgProvider, catalogService, boxService, RecordingLogger<BoobsPreSavePlugin>.Create(out LogCapture preSaveLogs));
        BoobsLatePlugin late = new(cfgProvider, catalogService, boxService, transformer, locationTable, RecordingLogger<BoobsLatePlugin>.Create(out LogCapture lateLogs));

        // Phase 1 (499,950): registers 173 curated + 1 early modded box template for Stash save safety.
        await early.OnLoadAsync(CancellationToken.None);
        MongoId earlyBoxId = DeterministicIdGenerator.ComputeHashId(earlyModBulletId, 0);
        Assert.Equal(174, boxService.RegisteredBoxIds.Count);
        Assert.Contains(earlyBoxId, boxService.RegisteredBoxIds);
        Assert.True(env.TemplateTable.Items.ContainsKey(earlyBoxId));

        // Phase 2 (599,990): late modded round arrives before SaveCallbacks -> ALSO registers its custom box template.
        MongoId lateModBulletId = InjectModdedRifleAndAmmo(env, "late_nodisc", "Caliber65Creedmoor", pen: 50, dmg: 65);
        await preSave.OnLoadAsync(CancellationToken.None);
        MongoId lateBoxId = DeterministicIdGenerator.ComputeHashId(lateModBulletId, 0);
        Assert.Equal(175, boxService.RegisteredBoxIds.Count);
        Assert.Contains(lateBoxId, boxService.RegisteredBoxIds);
        Assert.True(env.TemplateTable.Items.ContainsKey(lateBoxId));

        // Phase 3 (1,000,000): LooseLoot pool MUST NOT spawn either uncurated modded box!
        await late.OnLoadAsync(CancellationToken.None);
        LooseLoot transformed = locationTable.Bigmap!.LooseLoot!.Value!;
        Spawnpoint spot = Assert.Single(transformed.Spawnpoints!);
        Assert.DoesNotContain(spot.Template!.Items!, i => i.Template == earlyBoxId || i.Template == lateBoxId);
        Assert.Contains(spot.Template.Items!, i => i.Template == catalogService.CuratedCatalog.AmmoBoxesByKey["5_45x39_BP"].BoxMongoId);
        Assert.Empty(earlyLogs.Errors);
        Assert.Empty(preSaveLogs.Errors);
        Assert.Empty(lateLogs.Errors);
    }

    // =========================================================================
    // 6. WAVE 4.2 REGRESSION TESTS (REGISTERED-BOX LOOT GATE & LIFECYCLE INTEGRATION)
    // =========================================================================

    [Fact]
    public async Task Lifecycle_CollidedBoxIdInTemplateTable_ExcludedFromLooseLootSpawnPool()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        CuratedCatalog curated = CuratedCatalogLoader.LoadEmbeddedDefault();
        CuratedAmmoBox collidedBp = curated.AmmoBoxesByKey["5_45x39_BP"];
        CuratedAmmoBox validBt = curated.AmmoBoxesByKey["5_45x39_BT"];

        // Pre-populate a colliding third-party template on 5_45x39_BP's BoxMongoId before BOOBS loads.
        env.TemplateTable.Items[collidedBp.BoxMongoId] = new TemplateItem
        {
            Id = collidedBp.BoxMongoId,
            Name = "third_party_colliding_item",
            Parent = BoobsConstants.AmmoBoxBaseclassId,
            Type = "Item"
        };

        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig
        {
            Enabled = true,
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = true
        });
        StubConfigProvider cfgProvider = new(settings);

        AmmoCatalogService catalogService = new(cfgProvider, env.TemplateTable, RecordingLogger<AmmoCatalogService>.Create(out _));
        CustomAmmoBoxService boxService = new(catalogService, env.TemplateTable, env.LocaleTable, env.LocaleService, env.CustomItemService, RecordingLogger<CustomAmmoBoxService>.Create(out LogCapture boxLogs));
        LootWeightCalculator weightCalc = new(catalogService, boxService);
        LooseLootTransformer transformer = new(cfgProvider, weightCalc, new StubSessionLevelTracker(24), env.TemplateTable, RecordingLogger<LooseLootTransformer>.Create(out _));

        LooseLoot customsLoose = CreateSimpleAmmoBoxLooseLoot("sp_collided_customs");
        LocationTable locationTable = CreateLocationTableWith(("Bigmap", "bigmap", customsLoose));

        BoobsEarlyPlugin early = new(cfgProvider, catalogService, boxService, RecordingLogger<BoobsEarlyPlugin>.Create(out _));
        BoobsPreSavePlugin preSave = new(cfgProvider, catalogService, boxService, RecordingLogger<BoobsPreSavePlugin>.Create(out _));
        BoobsLatePlugin late = new(cfgProvider, catalogService, boxService, transformer, locationTable, RecordingLogger<BoobsLatePlugin>.Create(out _));

        await early.OnLoadAsync(CancellationToken.None);
        await preSave.OnLoadAsync(CancellationToken.None);
        await late.OnLoadAsync(CancellationToken.None);

        Assert.Contains(boxLogs.Warnings, w => w.Contains(collidedBp.BoxMongoId.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain(collidedBp.BoxMongoId, boxService.RegisteredBoxIds);
        Assert.Contains(validBt.BoxMongoId, boxService.RegisteredBoxIds);
        Assert.Equal(172, boxService.RegisteredBoxIds.Count);

        LooseLoot transformed = locationTable.Bigmap!.LooseLoot!.Value!;
        Spawnpoint spot = Assert.Single(transformed.Spawnpoints!);
        Assert.DoesNotContain(spot.Template!.Items!, i => i.Template == collidedBp.BoxMongoId);
        Assert.Contains(spot.Template.Items!, i => i.Template == validBt.BoxMongoId);
    }

    [Fact]
    public async Task Lifecycle_UserOverlayTyposInMapAndCaliberMultipliers_BlameConfigUserJsoncAtPostLoad()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        string tempModDir = IoPath.Combine(IoPath.GetTempPath(), $"boobs_late_prov_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempModDir);
        try
        {
            _ = ConfigLoader.Load(tempModDir);
            File.WriteAllText(
                IoPath.Combine(tempModDir, "config.user.jsonc"),
                """
                {
                  "mapMultipliers": { "user_map_typo": 1.5 },
                  "caliberMultipliers": { "user_cal_typo": 2.0 }
                }
                """);

            ResolvedSettings settings = ConfigLoader.Load(tempModDir, RecordingLogger<ConfigProvider>.Create(out _));
            StubConfigProvider cfgProvider = new(settings);

            AmmoCatalogService catalogService = new(cfgProvider, env.TemplateTable, RecordingLogger<AmmoCatalogService>.Create(out _));
            CustomAmmoBoxService boxService = new(catalogService, env.TemplateTable, env.LocaleTable, env.LocaleService, env.CustomItemService, RecordingLogger<CustomAmmoBoxService>.Create(out _));
            LootWeightCalculator weightCalc = new(catalogService, boxService);
            LooseLootTransformer transformer = new(cfgProvider, weightCalc, new StubSessionLevelTracker(24), env.TemplateTable, RecordingLogger<LooseLootTransformer>.Create(out _));
            LocationTable locationTable = CreateLocationTableWith(("Bigmap", "bigmap", CreateSimpleAmmoBoxLooseLoot("sp_prov")));

            await new BoobsEarlyPlugin(cfgProvider, catalogService, boxService, RecordingLogger<BoobsEarlyPlugin>.Create(out _)).OnLoadAsync(CancellationToken.None);
            await new BoobsLatePlugin(cfgProvider, catalogService, boxService, transformer, locationTable, RecordingLogger<BoobsLatePlugin>.Create(out LogCapture lateLogs)).OnLoadAsync(CancellationToken.None);

            Assert.Contains(lateLogs.Warnings, static w => w.Contains("user_map_typo", StringComparison.Ordinal)
                                                           && w.Contains("config.user.jsonc", StringComparison.Ordinal));
            Assert.Contains(lateLogs.Warnings, static w => w.Contains("user_cal_typo", StringComparison.Ordinal)
                                                           && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempModDir))
            {
                Directory.Delete(tempModDir, recursive: true);
            }
        }
    }

    // =========================================================================
    // TEST HELPERS
    // =========================================================================

    private static Location LoadLiveLocation(string sptDataRoot, string mapId, JsonUtil jsonUtil)
    {
        string mapDir = IoPath.Combine(sptDataRoot, "database", "locations", mapId);
        LocationBase locationBase = jsonUtil.DeserializeFromFile<LocationBase>(IoPath.Combine(mapDir, "base.json"))
            ?? throw new InvalidDataException($"Failed to deserialize {mapId}/base.json.");
        LooseLoot looseLoot = jsonUtil.DeserializeFromFile<LooseLoot>(IoPath.Combine(mapDir, "looseLoot.json"))
            ?? throw new InvalidDataException($"Failed to deserialize {mapId}/looseLoot.json.");
        Dictionary<string, IEnumerable<StaticAmmoDetails>> staticAmmo =
            jsonUtil.DeserializeFromFile<Dictionary<string, IEnumerable<StaticAmmoDetails>>>(
                IoPath.Combine(mapDir, "staticAmmo.json"))
            ?? [];

        Location location = CreateUninitialized<Location>();
        SetInitProperty(location, nameof(Location.Base), locationBase);
        SetInitProperty(location, nameof(Location.LooseLoot), new LazyLoad<LooseLoot>(() => looseLoot, false));
        SetInitProperty(location, nameof(Location.StaticAmmo), staticAmmo);
        return location;
    }

    private static MongoId InjectModdedRifleAndAmmo(
        BoobsTestEnvironment env,
        string keySuffix,
        string eftCaliber,
        int pen,
        double dmg)
    {
        MongoId bulletId = new("b00000000000000000000011");
        MongoId magId = new("b00000000000000000000012");
        MongoId weaponId = new("b00000000000000000000013");

        env.AddAmmoTemplate(
            id: bulletId,
            name: $"patron_{keySuffix}",
            caliber: eftCaliber,
            penetrationPower: pen,
            damage: dmg,
            handbookPrice: 500.0,
            stackMaxSize: 40,
            localeName: $"6.5 Creedmoor {keySuffix}",
            localeShortName: keySuffix);
        env.AddMagazineTemplate(magId, $"mag_{keySuffix}", [bulletId]);
        env.AddWeaponTemplate(
            weaponId,
            $"weapon_{keySuffix}",
            eftCaliber,
            chamberAmmoIds: [bulletId],
            compatibleMagazineIds: [magId]);
        env.ItemBaseClassService.HydrateItemBaseClassCache();
        return bulletId;
    }

    private static LooseLoot CreateSimpleAmmoBoxLooseLoot(string spotId)
    {
        MongoId itemId = new();
        SptLootItem item = new()
        {
            Id = itemId,
            Template = ItemTpl.AMMOBOX_545X39_BP_30RND,
            ComposedKey = itemId.ToString()
        };

        return new LooseLoot
        {
            Spawnpoints =
            [
                new Spawnpoint
                {
                    LocationId = spotId,
                    Probability = 0.50,
                    Template = new SpawnpointTemplate
                    {
                        Id = spotId,
                        IsAlwaysSpawn = false,
                        Root = itemId.ToString(),
                        Items = [item]
                    },
                    ItemDistribution =
                    [
                        new LooseLootItemDistribution
                        {
                            ComposedKey = new ComposedKey { Key = itemId.ToString() },
                            RelativeProbability = 1.0
                        }
                    ]
                }
            ]
        };
    }

    private static LocationTable CreateLocationTableWith(params (string PropertyName, string BaseId, LooseLoot LooseLoot)[] maps)
    {
        LocationTable table = CreateUninitialized<LocationTable>();
        foreach ((string propertyName, string baseId, LooseLoot looseLoot) in maps)
        {
            LocationBase locBase = CreateUninitialized<LocationBase>();
            locBase.Id = baseId;

            Location location = CreateUninitialized<Location>();
            SetInitProperty(location, nameof(Location.Base), locBase);
            SetInitProperty(location, nameof(Location.LooseLoot), new LazyLoad<LooseLoot>(() => looseLoot, false));
            SetInitProperty(table, propertyName, location);
        }

        return table;
    }

    private static T CreateUninitialized<T>() where T : class =>
        (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void SetInitProperty<TTarget>(TTarget target, string propertyName, object? value)
        where TTarget : class
    {
        PropertyInfo prop = typeof(TTarget).GetProperty(propertyName)
            ?? throw new InvalidOperationException($"Missing property '{propertyName}' on {typeof(TTarget).Name}.");
        prop.SetValue(target, value);
    }

    private sealed class StubConfigProvider(ResolvedSettings settings) : IConfigProvider
    {
        public ResolvedSettings Settings => settings;
        public string ModDirectory => AppContext.BaseDirectory;
    }

    private sealed class StubSessionLevelTracker(int? level) : ISessionLevelTracker
    {
        public int? GetCurrentPartyLevel() => level;
    }

    private sealed class ThrowingCatalogService : IAmmoCatalogService
    {
        public CuratedCatalog CuratedCatalog => CuratedCatalogLoader.LoadEmbeddedDefault();
        public IReadOnlyList<ResolvedAmmoBox> AmmoBoxes => [];
        public IReadOnlyList<ResolvedLooseItem> LooseItems => [];
        public FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBoxId => FrozenDictionary<MongoId, ResolvedAmmoBox>.Empty;
        public FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBulletId => FrozenDictionary<MongoId, ResolvedAmmoBox>.Empty;
        public FrozenDictionary<MongoId, ResolvedLooseItem> LooseItemsByItemId => FrozenDictionary<MongoId, ResolvedLooseItem>.Empty;
        public IReadOnlySet<MongoId> PlayableAmmoIds => FrozenSet<MongoId>.Empty;
        public IReadOnlySet<MongoId> RejectedAmmoIds => FrozenSet<MongoId>.Empty;

        public CatalogHydrationDelta HydrateOrCatchUp() =>
            throw new InvalidOperationException("Simulated catalog failure.");

        public int RefreshStatsAtPostLoad() =>
            throw new InvalidOperationException("Simulated post-load refresh failure.");
    }

    private sealed class StubBoxService : ICustomAmmoBoxService
    {
        public IReadOnlySet<MongoId> RegisteredBoxIds => FrozenSet<MongoId>.Empty;
        public FrozenDictionary<MongoId, RegisteredBoxRecord> RegisteredBoxesById => FrozenDictionary<MongoId, RegisteredBoxRecord>.Empty;
        public BoxRegistrationSummary RegisterPendingBoxes() => new(0, 0);
    }

    private sealed class FlakyTransformer(string failMapId) : ILooseLootTransformer
    {
        public List<string> RegisteredMapIds { get; } = [];

        public void Register(string mapId, Location location, string? fallbackMapKey = null)
        {
            if (string.Equals(mapId, failMapId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Simulated map registration failure.");
            }

            RegisteredMapIds.Add(mapId);
        }

        public LooseLoot Transform(
            string mapId,
            LooseLoot looseLoot,
            ResolvedSettings settings,
            int? partyLevel,
            string? fallbackMapKey = null) => looseLoot;
    }

    private sealed class InMemoryServerLocalisationService(
        RandomUtil rand,
        LocaleService localeSvc,
        JsonUtil jsonUtil,
        Dictionary<string, string> enLocales)
        : ServerLocalisationService(
            RecordingLogger<ServerLocalisationService>.Create(out _),
            rand,
            localeSvc,
            jsonUtil,
            null!)
    {
        protected override void LoadLocales()
        {
            LoadedLocales["en"] = new LazyLoad<Dictionary<string, string>>(() => new Dictionary<string, string>(enLocales), true);
            LocalesHydrated = true;
        }
    }

    private sealed class LogCapture
    {
        public List<string> Infos { get; } = [];
        public List<string> Warnings { get; } = [];
        public List<string> Errors { get; } = [];
        public List<string> Successes { get; } = [];
    }

#pragma warning disable CA1852 // DispatchProxy.Create<T, TProxy> requires an unsealed proxy class at runtime.
    private class RecordingLogger<T> : DispatchProxy
#pragma warning restore CA1852
    {
        private LogCapture _capture = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            string message = args is { Length: > 0 } ? args[0]?.ToString() ?? string.Empty : string.Empty;
            switch (targetMethod?.Name)
            {
                case "Info":
                    _capture.Infos.Add(message);
                    break;
                case "Warning":
                    _capture.Warnings.Add(message);
                    break;
                case "Error":
                case "Critical":
                    _capture.Errors.Add(message);
                    break;
                case "Success":
                    _capture.Successes.Add(message);
                    break;
            }

            Type? ret = targetMethod?.ReturnType;
            if (ret == null || ret == typeof(void))
            {
                return null;
            }

            return ret.IsValueType ? Activator.CreateInstance(ret) : null;
        }

        public static ISptLogger<T> Create(out LogCapture capture)
        {
            ISptLogger<T> proxy = Create<ISptLogger<T>, RecordingLogger<T>>();
            capture = new LogCapture();
            ((RecordingLogger<T>)(object)proxy)._capture = capture;
            return proxy;
        }
    }
}
