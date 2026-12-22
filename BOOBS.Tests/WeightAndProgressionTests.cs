using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json;
using BOOBS.Catalog;
using BOOBS.Core;
using BOOBS.Features;
using BOOBS.Loot;
using BOOBS.Progression;
using BOOBS.Tests.Fixtures;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;

namespace BOOBS.Tests;

public sealed class WeightAndProgressionTests
{
    private static string RepoRoot => TestRepoHelper.RepoRoot;

    // =========================================================================
    // 1. MAP SLUG RESOLVER
    // =========================================================================

    [Theory]
    [InlineData("bigmap", "customs")]
    [InlineData("BIGMAP", "customs")]
    [InlineData("customs", "customs")]
    [InlineData("factory4_day", "factory_day")]
    [InlineData("Factory4Day", "factory_day")]
    [InlineData("factory4_night", "factory_night")]
    [InlineData("Factory4Night", "factory_night")]
    [InlineData("factory_event", "factory_event")]
    [InlineData("FactoryEvent", "factory_event")]
    [InlineData("icebreaker", "icebreaker")]
    [InlineData("Icebreaker", "icebreaker")]
    [InlineData("interchange", "interchange")]
    [InlineData("laboratory", "laboratory")]
    [InlineData("labs", "laboratory")]
    [InlineData("LABS", "laboratory")]
    [InlineData("laboratory_dark", "laboratory_dark")]
    [InlineData("LaboratoryDark", "laboratory_dark")]
    [InlineData("laboratory_event", "laboratory_event")]
    [InlineData("LaboratoryEvent", "laboratory_event")]
    [InlineData("labyrinth", "labyrinth")]
    [InlineData("lighthouse", "lighthouse")]
    [InlineData("rezervbase", "reserve")]
    [InlineData("sandbox", "ground_zero")]
    [InlineData("sandbox_high", "ground_zero_high")]
    [InlineData("SandboxHigh", "ground_zero_high")]
    [InlineData("shoreline", "shoreline")]
    [InlineData("tarkovstreets", "streets")]
    [InlineData("terminal", "terminal")]
    [InlineData("Terminal", "terminal")]
    [InlineData("TerminalUi", "terminal_ui")]
    [InlineData("SandboxStart", "sandbox_start")]
    [InlineData("woods", "woods")]
    [InlineData(" custom_mod_map ", "custom_mod_map")]
    public void MapSlugResolver_CanonicalizesAll18PlayableMapsAliasesAndModdedIds(string input, string expected)
    {
        Assert.Equal(18, MapSlugResolver.PlayableLocationIdToFriendlySlug.Count);
        Assert.Equal(expected, MapSlugResolver.CanonicalizeMapSlug(input));
    }

    [Fact]
    public void MapSlugResolver_ResolvesMultipliersCaseInsensitivelyAcrossInternalFriendlyAliasesAndFallbacks()
    {
        FrozenDictionary<string, double> multipliers = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["customs"] = 1.25,
            ["labs"] = 1.50,
            ["RezervBase"] = 0.80,
            ["mod_arena"] = 2.10
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(1.25, MapSlugResolver.ResolveMapMultiplier("bigmap", multipliers), precision: 9);
        Assert.Equal(1.25, MapSlugResolver.ResolveMapMultiplier("CUSTOMS", multipliers), precision: 9);
        Assert.Equal(1.50, MapSlugResolver.ResolveMapMultiplier("laboratory", multipliers), precision: 9);
        Assert.Equal(1.50, MapSlugResolver.ResolveMapMultiplier("LABS", multipliers), precision: 9);
        Assert.Equal(0.80, MapSlugResolver.ResolveMapMultiplier("reserve", multipliers), precision: 9);
        Assert.Equal(0.80, MapSlugResolver.ResolveMapMultiplier("rezervbase", multipliers), precision: 9);
        Assert.Equal(2.10, MapSlugResolver.ResolveMapMultiplier("MOD_ARENA", multipliers), precision: 9);
        Assert.Equal(1.0, MapSlugResolver.ResolveMapMultiplier("woods", multipliers), precision: 9);

        // Fallback map key applies when primary map ID has no match
        Assert.Equal(1.25, MapSlugResolver.ResolveMapMultiplier("unknown_id", multipliers, fallbackMapKey: "bigmap"), precision: 9);

        // Exact key wins over alias when both are explicitly configured
        FrozenDictionary<string, double> bothConfigured = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["bigmap"] = 1.80,
            ["customs"] = 1.10
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1.80, MapSlugResolver.ResolveMapMultiplier("bigmap", bothConfigured), precision: 9);
        Assert.Equal(1.10, MapSlugResolver.ResolveMapMultiplier("customs", bothConfigured), precision: 9);

        // Case-insensitive fallback works even when dictionary was constructed with default ordinal comparer
        FrozenDictionary<string, double> ordinalDict = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["Labs"] = 1.75
        }.ToFrozenDictionary(StringComparer.Ordinal);
        Assert.Equal(1.75, MapSlugResolver.ResolveMapMultiplier("laboratory", ordinalDict), precision: 9);

        HashSet<string> matchable = new(StringComparer.OrdinalIgnoreCase);
        MapSlugResolver.CollectMatchableMapSlugs(matchable, "laboratory");
        Assert.Contains("laboratory", matchable);
        Assert.Contains("labs", matchable);
    }

    [Fact]
    public void MapSlugResolver_OverarchingFactorySlug_CoversDayNightAndEventWhileSpecificVariantWins()
    {
        Assert.Equal(18, MapSlugResolver.PlayableLocationIdToFriendlySlug.Count);
        Assert.Equal("factory", MapSlugResolver.CanonicalizeMapSlug(" FACTORY "));
        Assert.Equal("factory_day", MapSlugResolver.CanonicalizeMapSlug("factory4_day"));
        Assert.Equal("factory_night", MapSlugResolver.CanonicalizeMapSlug("factory4_night"));
        Assert.Equal("factory_event", MapSlugResolver.CanonicalizeMapSlug("factory_event"));
        Assert.Equal("factory_event", MapSlugResolver.CanonicalizeMapSlug("FactoryEvent"));

        FrozenDictionary<string, double> factoryOnly = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["factory"] = 1.60
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(1.60, MapSlugResolver.ResolveMapMultiplier("factory4_day", factoryOnly), precision: 9);
        Assert.Equal(1.60, MapSlugResolver.ResolveMapMultiplier("factory_day", factoryOnly), precision: 9);
        Assert.Equal(1.60, MapSlugResolver.ResolveMapMultiplier("FACTORY4_NIGHT", factoryOnly), precision: 9);
        Assert.Equal(1.60, MapSlugResolver.ResolveMapMultiplier("factory_night", factoryOnly), precision: 9);
        Assert.Equal(1.60, MapSlugResolver.ResolveMapMultiplier("factory_event", factoryOnly), precision: 9);
        Assert.Equal(1.60, MapSlugResolver.ResolveMapMultiplier("FactoryEvent", factoryOnly), precision: 9);
        Assert.Equal(1.60, MapSlugResolver.ResolveMapMultiplier("factory", factoryOnly), precision: 9);
        Assert.Equal(1.60, MapSlugResolver.ResolveMapMultiplier("unknown_id", factoryOnly, fallbackMapKey: "factory4_night"), precision: 9);
        Assert.Equal(1.60, MapSlugResolver.ResolveMapMultiplier("unknown_id", factoryOnly, fallbackMapKey: "FactoryEvent"), precision: 9);

        // Specific day/night/event keys override overarching "factory" (including 0.0) while siblings keep "factory"
        FrozenDictionary<string, double> factoryWithNightAndEventOverride = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["factory"] = 1.60,
            ["factory_night"] = 0.0,
            ["FactoryEvent"] = 2.40
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1.60, MapSlugResolver.ResolveMapMultiplier("factory4_day", factoryWithNightAndEventOverride), precision: 9);
        Assert.Equal(0.0, MapSlugResolver.ResolveMapMultiplier("factory4_night", factoryWithNightAndEventOverride), precision: 9);
        Assert.Equal(0.0, MapSlugResolver.ResolveMapMultiplier("factory_night", factoryWithNightAndEventOverride), precision: 9);
        Assert.Equal(2.40, MapSlugResolver.ResolveMapMultiplier("factory_event", factoryWithNightAndEventOverride), precision: 9);
        Assert.Equal(2.40, MapSlugResolver.ResolveMapMultiplier("FactoryEvent", factoryWithNightAndEventOverride), precision: 9);

        FrozenDictionary<string, double> factoryWithInternalDayOverride = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["FACTORY"] = 1.40,
            ["factory4_day"] = 2.20
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2.20, MapSlugResolver.ResolveMapMultiplier("factory_day", factoryWithInternalDayOverride), precision: 9);
        Assert.Equal(1.40, MapSlugResolver.ResolveMapMultiplier("factory_night", factoryWithInternalDayOverride), precision: 9);
        Assert.Equal(1.40, MapSlugResolver.ResolveMapMultiplier("factory_event", factoryWithInternalDayOverride), precision: 9);

        // CollectMatchableMapSlugs registers "factory" only when a Factory location loads (including factory_event)
        HashSet<string> nonFactorySlugs = new(StringComparer.OrdinalIgnoreCase);
        MapSlugResolver.CollectMatchableMapSlugs(nonFactorySlugs, "bigmap");
        Assert.DoesNotContain("factory", nonFactorySlugs);

        HashSet<string> dayFactorySlugs = new(StringComparer.OrdinalIgnoreCase);
        MapSlugResolver.CollectMatchableMapSlugs(dayFactorySlugs, "factory4_day");
        Assert.Contains("factory4_day", dayFactorySlugs);
        Assert.Contains("factory_day", dayFactorySlugs);
        Assert.Contains("Factory4Day", dayFactorySlugs);
        Assert.Contains("factory", dayFactorySlugs);

        HashSet<string> nightFactorySlugs = new(StringComparer.OrdinalIgnoreCase);
        MapSlugResolver.CollectMatchableMapSlugs(nightFactorySlugs, "factory4_night");
        Assert.Contains("factory4_night", nightFactorySlugs);
        Assert.Contains("factory_night", nightFactorySlugs);
        Assert.Contains("Factory4Night", nightFactorySlugs);
        Assert.Contains("factory", nightFactorySlugs);

        HashSet<string> eventFactorySlugs = new(StringComparer.OrdinalIgnoreCase);
        MapSlugResolver.CollectMatchableMapSlugs(eventFactorySlugs, "factory_event");
        Assert.Contains("factory_event", eventFactorySlugs);
        Assert.Contains("FactoryEvent", eventFactorySlugs);
        Assert.Contains("factory", eventFactorySlugs);
    }

    [Fact]
    public void MapSlugResolver_LaboratoryVariantsAndPascalCaseAliases_InheritLaboratoryAndLabs_DedupeCleanly_AndDetectTutorialMap()
    {
        // 1. Overarching "laboratory" or "labs" covers laboratory_dark and laboratory_event
        FrozenDictionary<string, double> labsOnly = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["labs"] = 1.75
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(1.75, MapSlugResolver.ResolveMapMultiplier("laboratory", labsOnly), precision: 9);
        Assert.Equal(1.75, MapSlugResolver.ResolveMapMultiplier("laboratory_dark", labsOnly), precision: 9);
        Assert.Equal(1.75, MapSlugResolver.ResolveMapMultiplier("LaboratoryDark", labsOnly), precision: 9);
        Assert.Equal(1.75, MapSlugResolver.ResolveMapMultiplier("laboratory_event", labsOnly), precision: 9);
        Assert.Equal(1.75, MapSlugResolver.ResolveMapMultiplier("LaboratoryEvent", labsOnly), precision: 9);

        FrozenDictionary<string, double> laboratoryOnly = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["laboratory"] = 1.45
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1.45, MapSlugResolver.ResolveMapMultiplier("laboratory_dark", laboratoryOnly), precision: 9);
        Assert.Equal(1.45, MapSlugResolver.ResolveMapMultiplier("laboratory_event", laboratoryOnly), precision: 9);

        // 2. Specific variant overrides (snake_case or PascalCase LocationTable key, including 0.0) win over "laboratory"/"labs"
        using TempDir dir = new();
        File.WriteAllText(
            System.IO.Path.Combine(dir.Path, "config.jsonc"),
            """
            {
              "configVersion": 1,
              "enabled": true,
              "preset": "Balanced",
              "mapMultipliers": {
                "labs": 1.35,
                "laboratory_dark": 0.50,
                "factory": 1.25,
                "factory_event": 0.80
              }
            }
            """);
        File.WriteAllText(
            System.IO.Path.Combine(dir.Path, "config.user.jsonc"),
            """
            {
              "mapMultipliers": {
                "LaboratoryDark": 2.10,
                "FactoryEvent": 0.0
              }
            }
            """);

        ResolvedSettings merged = ConfigLoader.Load(dir.Path);
        Assert.Equal(4, merged.MapMultipliers.Count);
        Assert.Equal(1.35, MapSlugResolver.ResolveMapMultiplier("laboratory", merged.MapMultipliers), precision: 9);
        Assert.Equal(1.35, MapSlugResolver.ResolveMapMultiplier("laboratory_event", merged.MapMultipliers), precision: 9);
        Assert.Equal(2.10, MapSlugResolver.ResolveMapMultiplier("laboratory_dark", merged.MapMultipliers), precision: 9);
        Assert.Equal(2.10, MapSlugResolver.ResolveMapMultiplier("LaboratoryDark", merged.MapMultipliers), precision: 9);
        Assert.Equal(1.25, MapSlugResolver.ResolveMapMultiplier("factory4_day", merged.MapMultipliers), precision: 9);
        Assert.Equal(0.0, MapSlugResolver.ResolveMapMultiplier("factory_event", merged.MapMultipliers), precision: 9);

        // 3. CollectMatchableMapSlugs registers "laboratory" & "labs" even when only a Labs variant is loaded
        HashSet<string> darkLabsSlugs = new(StringComparer.OrdinalIgnoreCase);
        MapSlugResolver.CollectMatchableMapSlugs(darkLabsSlugs, "laboratory_dark");
        Assert.Contains("laboratory_dark", darkLabsSlugs);
        Assert.Contains("LaboratoryDark", darkLabsSlugs);
        Assert.Contains("laboratory", darkLabsSlugs);
        Assert.Contains("labs", darkLabsSlugs);

        // 4. Tutorial sandbox_start detection (snake_case, mixed-case base.Id, and PascalCase LocationTable property)
        Assert.True(MapSlugResolver.IsTutorialMapId("sandbox_start"));
        Assert.True(MapSlugResolver.IsTutorialMapId("Sandbox_start"));
        Assert.True(MapSlugResolver.IsTutorialMapId("SandboxStart"));
        Assert.True(MapSlugResolver.IsTutorialMapId(" SANDBOX_START "));
        Assert.False(MapSlugResolver.IsTutorialMapId("sandbox"));
        Assert.False(MapSlugResolver.IsTutorialMapId("sandbox_high"));
        Assert.False(MapSlugResolver.IsTutorialMapId("terminal"));
        Assert.False(MapSlugResolver.IsTutorialMapId(""));
        Assert.False(MapSlugResolver.IsTutorialMapId(null));
    }

    // =========================================================================
    // 2. SESSION LEVEL TRACKER (SOLO + FIKA + HEADLESS EXCLUSION)
    // =========================================================================

    [Fact]
    public void SessionLevelTracker_HasSinglePublicDiConstructor_StaticRouterPriorityZero_AndAll6Routes()
    {
        Type trackerType = typeof(SessionLevelTracker);
        Assert.True(typeof(StaticRouter).IsAssignableFrom(trackerType));
        Assert.True(typeof(ISessionLevelTracker).IsAssignableFrom(trackerType));

        Injectable? attr = trackerType.GetCustomAttribute<Injectable>();
        Assert.NotNull(attr);
        Assert.Equal(InjectionType.Singleton, attr.InjectionType);
        Assert.Equal(BoobsConstants.SessionRouterPriority, attr.TypePriority);

        ConstructorInfo[] publicCtors = trackerType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        Assert.Single(publicCtors);
        Type[] paramTypes = publicCtors[0].GetParameters().Select(static p => p.ParameterType).ToArray();
        Assert.Equal(
            [typeof(JsonUtil), typeof(SaveServer), typeof(ISptLogger<SessionLevelTracker>)],
            paramTypes);

        SessionLevelTracker tracker = new(
            SptDatabaseLoader.CreateSptJsonUtil(),
            () => null,
            TestLoggerProxy.CreateNoOp<SessionLevelTracker>());

        string[] expected =
        [
            SessionLevelTracker.ClientGameStartRoute,
            SessionLevelTracker.LocalRaidEndRoute,
            SessionLevelTracker.LocalRaidStartRoute,
            SessionLevelTracker.FikaRaidCreateRoute,
            SessionLevelTracker.FikaRaidJoinRoute,
            SessionLevelTracker.FikaRaidLeaveRoute
        ];
        foreach (string route in expected)
        {
            Assert.True(tracker.CanHandle(route, partialMatch: false), $"Expected tracker to handle '{route}'.");
        }
        Assert.False(tracker.CanHandle("/client/unrelated/route", partialMatch: false));
    }

    [Fact]
    public async Task SessionLevelTracker_RouteActionsArePassThroughObservers_AndTrackSoloFikaHeadlessAndRounding()
    {
        MongoId playerA = new("111111111111111111111111");
        MongoId playerB = new("222222222222222222222222");
        MongoId headlessByFlag = new("333333333333333333333333");
        MongoId headlessByName = new("444444444444444444444444");

        Dictionary<MongoId, SptProfile> profiles = new()
        {
            [playerA] = CreateProfile("PlayerA", level: 10, MemberCategory.Default),
            [playerB] = CreateProfile("PlayerB", level: 21, MemberCategory.Unheard),
            [headlessByFlag] = CreateProfile("DedicatedHost", level: 60, MemberCategory.UnitTest),
            [headlessByName] = CreateProfile("headless_worker1", level: 55, MemberCategory.Default)
        };

        Assert.False(SessionLevelTracker.IsFikaHeadless(profiles[playerA]));
        Assert.False(SessionLevelTracker.IsFikaHeadless(profiles[playerB]));
        Assert.True(SessionLevelTracker.IsFikaHeadless(profiles[headlessByFlag]));
        Assert.True(SessionLevelTracker.IsFikaHeadless(profiles[headlessByName]));

        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        SessionLevelTracker tracker = new(
            SptDatabaseLoader.CreateSptJsonUtil(),
            () => profiles,
            TestLoggerProxy.CreateCapturingWarningsAndErrors<SessionLevelTracker>(out List<string> warnings));
        tracker.SetClockForTest(() => now);

        // 1. Before any route fires, returns null (does not blindly average offline profiles on disk)
        Assert.Null(tracker.GetCurrentPartyLevel());

        // 2. /client/game/start tracks recently active human session via real StaticRouter dispatch
        object? passThrough1 = await tracker.HandleStaticAsync(
            SessionLevelTracker.ClientGameStartRoute,
            "{}",
            playerA,
            "{\"ok\":true}",
            CancellationToken.None);
        Assert.Equal("{\"ok\":true}", passThrough1);
        Assert.Equal(10, tracker.GetCurrentPartyLevel());

        // 3. Solo /client/match/local/start isolates solo player even if PlayerB logged into menu too
        tracker.RecordRouteObservation(SessionLevelTracker.ClientGameStartRoute, playerB, timestampUtc: now);
        object? passThrough2 = await tracker.HandleStaticAsync(
            SessionLevelTracker.LocalRaidStartRoute,
            "{}",
            playerA,
            "local-start-payload",
            CancellationToken.None);
        Assert.Equal("local-start-payload", passThrough2);
        Assert.Equal(10, tracker.GetCurrentPartyLevel());

        // 4. Solo /client/match/local/end clears solo mode cleanly
        tracker.RecordRouteObservation(SessionLevelTracker.LocalRaidEndRoute, playerA, timestampUtc: now.AddMinutes(10));

        // 5. FIKA Headless host + two human guests (10 & 21 -> mean 15.5 -> AwayFromZero = 16) via real StaticRouter JSON parsing
        now = now.AddMinutes(11);
        string fikaBody = "{\"serverId\":\"fika-srv-1\"}";
        Assert.Equal("fika-create", await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, fikaBody, headlessByFlag, "fika-create", CancellationToken.None));
        Assert.Equal("fika-join-a", await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, fikaBody, playerA, "fika-join-a", CancellationToken.None));
        Assert.Equal("fika-join-b", await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, fikaBody, playerB, "fika-join-b", CancellationToken.None));
        Assert.Equal("fika-join-h", await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, fikaBody, headlessByName, "fika-join-h", CancellationToken.None));
        // Host calling /client/match/local/start after /fika/raid/create preserves FIKA squad!
        Assert.Equal("host-local-start", await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", headlessByFlag, "host-local-start", CancellationToken.None));

        Assert.Equal(16, tracker.GetCurrentPartyLevel());

        // 6. PlayerB leaves FIKA -> remaining human squad is PlayerA (level 10)
        now = now.AddMinutes(1);
        Assert.Equal("fika-leave-b", await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidLeaveRoute, fikaBody, playerB, "fika-leave-b", CancellationToken.None));
        Assert.Equal(10, tracker.GetCurrentPartyLevel());

        // 7. Host leaves FIKA -> entire server squad cleared cleanly; PlayerB solo raid now isolates PlayerB (level 21)
        now = now.AddMinutes(1);
        Assert.Equal("fika-leave-host", await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidLeaveRoute, fikaBody, headlessByFlag, "fika-leave-host", CancellationToken.None));
        now = now.AddMinutes(1);
        Assert.Equal("solo-b", await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", playerB, "solo-b", CancellationToken.None));
        Assert.Equal(21, tracker.GetCurrentPartyLevel());

        Assert.Empty(warnings);
    }

    [Fact]
    public void SessionLevelTracker_CatchesAndLogsSaveServerExceptions_ReturningNullSafely()
    {
        SessionLevelTracker tracker = new(
            SptDatabaseLoader.CreateSptJsonUtil(),
            () => throw new InvalidOperationException("Simulated SaveServer failure"),
            TestLoggerProxy.CreateCapturingWarningsAndErrors<SessionLevelTracker>(out List<string> warnings));

        Assert.Null(tracker.GetCurrentPartyLevel());
        Assert.Single(warnings);
        Assert.Contains("Simulated SaveServer failure", warnings[0], StringComparison.Ordinal);
    }

    // =========================================================================
    // 3. CLASSIC 0c60c75 EXACT MATHEMATICAL PARITY
    // =========================================================================

    [GitCommitFact]
    public void LootWeightCalculator_ClassicPreset_Reproduces0c60c75ItemWeightServiceWithin1e9()
    {
        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();
        List<ResolvedAmmoBox> curatedBoxes = catalog.AmmoBoxes
            .Select(static b => new ResolvedAmmoBox(b.Key, b.BoxMongoId, b.BulletId, b.Caliber, b.BoxType, b.BulletCount, b.Tier, IsCurated: true))
            .ToList();
        List<ResolvedLooseItem> curatedLoose = catalog.LooseItems
            .Select(static i => new ResolvedLooseItem(i.Key, i.ItemId, i.Category, i.Tier, IsCurated: true))
            .ToList();

        ResolvedSettings classicSettings = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Classic),
            EnableAutoDiscovery = false
        });

        // Compute exact reference weights using legacy 0c60c75 ItemWeightService formula on 0c60c75 JSON files
        Dictionary<string, double> legacyWeights = ComputeLegacy0c60c75Weights();

        LootWeightCalculator calculator = CreateCalculator(curatedBoxes, curatedLoose);
        WeightedLootPool poolNull = calculator.ComputePool(classicSettings, partyLevel: null);
        WeightedLootPool poolL1 = calculator.ComputePool(classicSettings, partyLevel: 1);
        WeightedLootPool poolL42 = calculator.ComputePool(classicSettings, partyLevel: 42);

        Assert.Equal(186, poolNull.AmmoBoxes.Length);
        Assert.Equal(32, poolNull.LooseItems.Length);

        // Classic disables level scaling: PartyLevel has zero effect
        Dictionary<string, double> actualBoxByKey = poolNull.AmmoBoxes.ToDictionary(static e => e.Box.Key, static e => e.Weight, StringComparer.Ordinal);
        Dictionary<string, double> actualBoxL1 = poolL1.AmmoBoxes.ToDictionary(static e => e.Box.Key, static e => e.Weight, StringComparer.Ordinal);
        Dictionary<string, double> actualBoxL42 = poolL42.AmmoBoxes.ToDictionary(static e => e.Box.Key, static e => e.Weight, StringComparer.Ordinal);
        foreach (var (key, weight) in actualBoxByKey)
        {
            Assert.Equal(weight, actualBoxL1[key], precision: 12);
            Assert.Equal(weight, actualBoxL42[key], precision: 12);
        }

        // All 140 unchanged legacy boxes match legacy 0c60c75 within 1e-9;
        // deduplicated 5_56x45.Crap (4 boxes vs legacy duplicate 5) matches exact 5/4 ratio;
        // 12x70 (17 boxes) matches exact 3.1/3.0 ratio (unused Util=0.1 omitted);
        // 5_45x39 PenMedium/PenHigh (5 boxes) matches exact 3/2 and 2/3 ratios after 5_45x39_BP retier;
        // SPT 5.0 expanded 7_62x25 PenMedium (2 -> 4) & PenHigh (1 -> 2) (6 boxes) matches exact 1/2 ratio;
        // SPT 5.0 expanded 50ae (+PenVeryHigh 50ae_FMJBULL, 5 boxes) scales legacy 4 by exact 1.3/1.4 and FMJBULL = 0.1/1.4 * 8000;
        // 3 new SPT 5.0 calibers (5_8x42, 308me, 9_3x64 = 9 boxes) match exact Classic ItemWeightService formula within 1e-9.
        int unchangedBoxCount = 0;
        int deduped556CrapCount = 0;
        int fixed12x70Count = 0;
        int fixed545BpRetierCount = 0;
        int expanded762x25PenCount = 0;
        int expanded50aeCount = 0;
        int newSpt50CaliberBoxCount = 0;
        foreach (ResolvedAmmoBox box in curatedBoxes)
        {
            double actual = actualBoxByKey[box.Key];

            if (string.Equals(box.Caliber, "5_56x45", StringComparison.OrdinalIgnoreCase) && box.Tier == AmmoTier.Crap)
            {
                double expectedDeduped = legacyWeights[box.Key] * 5.0 / 4.0;
                Assert.True(
                    Math.Abs(actual - expectedDeduped) <= 1e-9,
                    $"5_56x45.Crap box '{box.Key}': expected {expectedDeduped:R}, got {actual:R}");
                deduped556CrapCount++;
            }
            else if (string.Equals(box.Caliber, "12x70", StringComparison.OrdinalIgnoreCase))
            {
                double expectedFixed = legacyWeights[box.Key] * 3.1 / 3.0;
                Assert.True(
                    Math.Abs(actual - expectedFixed) <= 1e-9,
                    $"12x70 box '{box.Key}': expected {expectedFixed:R}, got {actual:R}");
                fixed12x70Count++;
            }
            else if (string.Equals(box.Caliber, "5_45x39", StringComparison.OrdinalIgnoreCase)
                     && box.Tier is AmmoTier.PenMedium or AmmoTier.PenHigh)
            {
                // Intentional catalog fix: 5_45x39_BP (45 pen) moved from PenMedium (3 -> 2) to PenHigh (2 -> 3).
                double expectedFixed = box.Tier == AmmoTier.PenMedium
                    ? legacyWeights[box.Key] * 3.0 / 2.0
                    : legacyWeights["5_45x39_BT"] * 2.0 / 3.0;
                Assert.True(
                    Math.Abs(actual - expectedFixed) <= 1e-9,
                    $"5_45x39 retiered box '{box.Key}' ({box.Tier}): expected {expectedFixed:R}, got {actual:R}");
                fixed545BpRetierCount++;
            }
            else if (string.Equals(box.Caliber, "7_62x25", StringComparison.OrdinalIgnoreCase)
                     && box.Tier is AmmoTier.PenMedium or AmmoTier.PenHigh)
            {
                double expectedExpanded = box.Tier == AmmoTier.PenMedium
                    ? legacyWeights["7_62x25_P"] * 2.0 / 4.0
                    : legacyWeights["7_62x25_PST"] * 1.0 / 2.0;
                Assert.True(
                    Math.Abs(actual - expectedExpanded) <= 1e-9,
                    $"7_62x25 expanded box '{box.Key}' ({box.Tier}): expected {expectedExpanded:R}, got {actual:R}");
                expanded762x25PenCount++;
            }
            else if (string.Equals(box.Caliber, "50ae", StringComparison.OrdinalIgnoreCase))
            {
                double expected50ae = legacyWeights.TryGetValue(box.Key, out double legacy50ae)
                    ? legacy50ae * (1.3 / 1.4)
                    : (0.1 / 1.4) * (0.80 * 10_000.0);
                Assert.True(
                    Math.Abs(actual - expected50ae) <= 1e-9,
                    $"50ae box '{box.Key}' ({box.Tier}): expected {expected50ae:R}, got {actual:R}");
                expanded50aeCount++;
            }
            else if (string.Equals(box.Caliber, "5_8x42", StringComparison.OrdinalIgnoreCase))
            {
                double expected58 = box.Tier switch
                {
                    AmmoTier.PenMedium => (0.5 / 0.8) * (0.80 * 10_000.0),
                    AmmoTier.PenHigh => (0.2 / 0.8) * (0.80 * 10_000.0) / 2.0,
                    AmmoTier.PenVeryHigh => (0.1 / 0.8) * (0.80 * 10_000.0),
                    _ => throw new Xunit.Sdk.XunitException($"Unexpected 5_8x42 tier {box.Tier}")
                };
                Assert.True(
                    Math.Abs(actual - expected58) <= 1e-9,
                    $"5_8x42 box '{box.Key}' ({box.Tier}): expected {expected58:R}, got {actual:R}");
                newSpt50CaliberBoxCount++;
            }
            else if (string.Equals(box.Caliber, "308me", StringComparison.OrdinalIgnoreCase))
            {
                double expected308me = box.Tier switch
                {
                    AmmoTier.FleshHigh => (0.6 / 0.8) * (0.70 * 10_000.0),
                    AmmoTier.PenHigh => (0.2 / 0.8) * (0.70 * 10_000.0),
                    _ => throw new Xunit.Sdk.XunitException($"Unexpected 308me tier {box.Tier}")
                };
                Assert.True(
                    Math.Abs(actual - expected308me) <= 1e-9,
                    $"308me box '{box.Key}' ({box.Tier}): expected {expected308me:R}, got {actual:R}");
                newSpt50CaliberBoxCount++;
            }
            else if (string.Equals(box.Caliber, "9_3x64", StringComparison.OrdinalIgnoreCase))
            {
                double expected93 = box.Tier switch
                {
                    AmmoTier.PenHigh => (0.2 / 0.3) * (0.60 * 10_000.0) / 2.0,
                    AmmoTier.PenVeryHigh => (0.1 / 0.3) * (0.60 * 10_000.0),
                    _ => throw new Xunit.Sdk.XunitException($"Unexpected 9_3x64 tier {box.Tier}")
                };
                Assert.True(
                    Math.Abs(actual - expected93) <= 1e-9,
                    $"9_3x64 box '{box.Key}' ({box.Tier}): expected {expected93:R}, got {actual:R}");
                newSpt50CaliberBoxCount++;
            }
            else
            {
                double legacy = legacyWeights[box.Key];
                Assert.True(
                    Math.Abs(actual - legacy) <= 1e-9,
                    $"Unchanged box '{box.Key}' ({box.Caliber}.{box.Tier}): expected {legacy:R}, got {actual:R}");
                unchangedBoxCount++;
            }
        }

        Assert.Equal(140, unchangedBoxCount);
        Assert.Equal(4, deduped556CrapCount);
        Assert.Equal(17, fixed12x70Count);
        Assert.Equal(5, fixed545BpRetierCount);
        Assert.Equal(6, expanded762x25PenCount);
        Assert.Equal(5, expanded50aeCount);
        Assert.Equal(9, newSpt50CaliberBoxCount);

        // Verify all 32 loose items: UGL (7/7) and unchanged Grenade/Flare tiers match 0c60c75 within 1e-9;
        // expanded tiers (+M8230 in Grenades.Low, +V40 in Grenades.Medium, +ROP-30_WHITE in Flares.Low) match exact updated counts.
        Dictionary<string, double> actualLooseByKey = poolNull.LooseItems.ToDictionary(static e => e.Item.Key, static e => e.Weight, StringComparer.Ordinal);
        int unchangedLooseCount = 0;
        int expandedGrenadeLowCount = 0;
        int expandedGrenadeMediumCount = 0;
        int expandedFlareLowCount = 0;

        foreach (ResolvedLooseItem item in curatedLoose)
        {
            double actual = actualLooseByKey[item.Key];
            if (item.Category == LooseItemCategory.Grenades && item.Tier == LooseItemTier.Low)
            {
                // Legacy Grenades.Low had 4 items; +M8230 makes 5 items
                double expected = (1.0 / (1.0 + 0.6 + 0.2)) * (0.4 * 10_000.0) / 5.0;
                Assert.True(Math.Abs(actual - expected) <= 1e-9, $"Grenades.Low '{item.Key}': expected {expected:R}, got {actual:R}");
                expandedGrenadeLowCount++;
            }
            else if (item.Category == LooseItemCategory.Grenades && item.Tier == LooseItemTier.Medium)
            {
                // Legacy Grenades.Medium had 3 items; +V40 makes 4 items
                double expected = (0.6 / (1.0 + 0.6 + 0.2)) * (0.4 * 10_000.0) / 4.0;
                Assert.True(Math.Abs(actual - expected) <= 1e-9, $"Grenades.Medium '{item.Key}': expected {expected:R}, got {actual:R}");
                expandedGrenadeMediumCount++;
            }
            else if (item.Category == LooseItemCategory.Flares && item.Tier == LooseItemTier.Low)
            {
                // Legacy Flares.Low had 4 items; +ROP-30_WHITE makes 5 items
                double expected = (1.0 / (1.0 + 0.6 + 0.2)) * (0.2 * 10_000.0) / 5.0;
                Assert.True(Math.Abs(actual - expected) <= 1e-9, $"Flares.Low '{item.Key}': expected {expected:R}, got {actual:R}");
                expandedFlareLowCount++;
            }
            else
            {
                double legacy = legacyWeights[item.Key];
                Assert.True(
                    Math.Abs(actual - legacy) <= 1e-9,
                    $"Unchanged loose item '{item.Key}' ({item.Category}.{item.Tier}): expected {legacy:R}, got {actual:R}");
                unchangedLooseCount++;
            }
        }

        Assert.Equal(5, expandedGrenadeLowCount);
        Assert.Equal(4, expandedGrenadeMediumCount);
        Assert.Equal(5, expandedFlareLowCount);
        Assert.Equal(18, unchangedLooseCount);
    }

    [Fact]
    public void LootWeightCalculator_ClassicPreset_OptInEnableLevelScaling_UsesBalancedCurveOnClassicWeights()
    {
        Assert.False(BoobsConstants.ClassicPreset.EnableLevelScaling);
        Assert.Equal(BoobsConstants.BalancedPreset.LevelCurve, BoobsConstants.ClassicPreset.LevelCurve);

        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();
        List<ResolvedAmmoBox> boxes = catalog.AmmoBoxes
            .Select(static b => new ResolvedAmmoBox(b.Key, b.BoxMongoId, b.BulletId, b.Caliber, b.BoxType, b.BulletCount, b.Tier, IsCurated: true))
            .ToList();
        List<ResolvedLooseItem> loose = catalog.LooseItems
            .Select(static i => new ResolvedLooseItem(i.Key, i.ItemId, i.Category, i.Tier, IsCurated: true))
            .ToList();

        ResolvedSettings classicScaled = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Classic),
            EnableLevelScaling = true
        });

        Assert.True(classicScaled.EnableLevelScaling);
        Assert.Equal(BoobsConstants.DefaultCaliberWeights, classicScaled.CaliberWeights);
        Assert.Equal(BoobsConstants.ClassicPreset.TierMultipliers, classicScaled.TierMultipliers);
        Assert.Equal(BoobsConstants.BalancedPreset.LevelCurve, classicScaled.LevelCurve);

        LootWeightCalculator calculator = CreateCalculator(boxes, loose);
        WeightedLootPool poolL1 = calculator.ComputePool(classicScaled, partyLevel: 1);
        WeightedLootPool poolL24 = calculator.ComputePool(classicScaled, partyLevel: 24);
        WeightedLootPool poolL42 = calculator.ComputePool(classicScaled, partyLevel: 42);

        double igolnikL1 = poolL1.AmmoBoxes.Single(static e => e.Box.Key == "5_45x39_IGOLNIK").Weight;
        double igolnikL24 = poolL24.AmmoBoxes.Single(static e => e.Box.Key == "5_45x39_IGOLNIK").Weight;
        double igolnikL42 = poolL42.AmmoBoxes.Single(static e => e.Box.Key == "5_45x39_IGOLNIK").Weight;
        Assert.Equal(12.5, igolnikL1, precision: 9);
        Assert.Equal(156.25, igolnikL24, precision: 9);
        Assert.Equal((0.10 * 1.35 / 3.305) * 10_000.0 / 2.0, igolnikL42, precision: 9);
        Assert.True(igolnikL1 < igolnikL24 && igolnikL24 < igolnikL42);

        double ap20L1 = poolL1.AmmoBoxes.Single(static e => e.Box.Key == "12x70_AP20SLUG").Weight;
        double ap20L24 = poolL24.AmmoBoxes.Single(static e => e.Box.Key == "12x70_AP20SLUG").Weight;
        double ap20L42 = poolL42.AmmoBoxes.Single(static e => e.Box.Key == "12x70_AP20SLUG").Weight;
        Assert.True(ap20L1 < ap20L24 && ap20L24 < ap20L42);

        double highLooseL1 = poolL1.LooseItems.First(static e => e.Item.Tier == LooseItemTier.High).Weight;
        double highLooseL24 = poolL24.LooseItems.First(static e => e.Item.Tier == LooseItemTier.High).Weight;
        double highLooseL42 = poolL42.LooseItems.First(static e => e.Item.Tier == LooseItemTier.High).Weight;
        Assert.True(highLooseL1 < highLooseL24 && highLooseL24 < highLooseL42);
    }

    // =========================================================================
    // 4. LEVEL SCALING CURVES & PURE-AP MODDED CALIBER SUPPRESSION
    // =========================================================================

    [Theory]
    [InlineData(PresetName.Balanced)]
    [InlineData(PresetName.Hardcore)]
    [InlineData(PresetName.Abundant)]
    public void LootWeightCalculator_LevelScaledPresets_ProgressSmoothlyWithoutStarvingAnyVanillaCaliber(PresetName presetName)
    {
        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();
        List<ResolvedAmmoBox> boxes = catalog.AmmoBoxes
            .Select(static b => new ResolvedAmmoBox(b.Key, b.BoxMongoId, b.BulletId, b.Caliber, b.BoxType, b.BulletCount, b.Tier, IsCurated: true))
            .ToList();
        List<ResolvedLooseItem> loose = catalog.LooseItems
            .Select(static i => new ResolvedLooseItem(i.Key, i.ItemId, i.Category, i.Tier, IsCurated: true))
            .ToList();

        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig { Preset = presetName.ToString() });
        LevelCurveSettings curve = settings.LevelCurve;

        // - PenMedium (Default & Shell) climbs linearly from PenMediumAtMin -> 1.0 and caps at 1.0 above fullLevel
        Assert.Equal(curve.PenMediumAtMin, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Default, AmmoTier.PenMedium, curve, true, curve.MinLevel), precision: 9);
        Assert.Equal(1.0, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Default, AmmoTier.PenMedium, curve, true, curve.FullLevel), precision: 9);
        Assert.Equal(1.0, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Default, AmmoTier.PenMedium, curve, true, curve.MaxLevel), precision: 9);
        Assert.Equal(1.0, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Default, AmmoTier.PenMedium, curve, true, curve.MaxLevel + 20), precision: 9);
        Assert.Equal(curve.PenMediumAtMin, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Shell, AmmoTier.PenMedium, curve, true, curve.MinLevel), precision: 9);
        Assert.Equal(1.0, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Shell, AmmoTier.PenMedium, curve, true, curve.FullLevel), precision: 9);
        Assert.Equal(1.0, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Shell, AmmoTier.PenMedium, curve, true, curve.MaxLevel), precision: 9);

        // - PenHigh (Default & Shell, t^1.5), PenVeryHigh (Default, t^2), LooseItem.High (t^1.5) climb convexly to 1.0 then to HighTierAtMax
        Assert.Equal(curve.PenHighAtMin, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Default, AmmoTier.PenHigh, curve, true, curve.MinLevel), precision: 9);
        Assert.Equal(curve.HighTierAtMax, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Default, AmmoTier.PenHigh, curve, true, curve.MaxLevel), precision: 9);
        Assert.Equal(curve.PenHighAtMin, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Shell, AmmoTier.PenHigh, curve, true, curve.MinLevel), precision: 9);
        Assert.Equal(curve.HighTierAtMax, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Shell, AmmoTier.PenHigh, curve, true, curve.MaxLevel), precision: 9);
        Assert.Equal(curve.PenVeryHighAtMin, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Default, AmmoTier.PenVeryHigh, curve, true, curve.MinLevel), precision: 9);
        Assert.Equal(curve.HighTierAtMax, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Default, AmmoTier.PenVeryHigh, curve, true, curve.MaxLevel), precision: 9);
        Assert.Equal(curve.HighLooseAtMin, LootWeightCalculator.ComputeLooseLevelTierFactor(LooseItemTier.High, curve, true, curve.MinLevel), precision: 9);
        Assert.Equal(curve.HighTierAtMax, LootWeightCalculator.ComputeLooseLevelTierFactor(LooseItemTier.High, curve, true, curve.MaxLevel), precision: 9);

        // Convexity check: midpoint between minLevel and fullLevel stays strictly below the linear midpoint
        int midLevel = (curve.MinLevel + curve.FullLevel) / 2;
        double linearMidVh = (curve.PenVeryHighAtMin + 1.0) / 2.0;
        double actualMidVh = LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Default, AmmoTier.PenVeryHigh, curve, true, midLevel);
        Assert.True(actualMidVh < linearMidVh, $"Expected convex PenVeryHigh factor ({actualMidVh:F3}) < linear midpoint ({linearMidVh:F3}) at Lv {midLevel}.");

        // - Unscaled tiers remain at 1.0 across all levels
        Assert.Equal(1.0, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Default, AmmoTier.Crap, curve, true, curve.MinLevel), precision: 9);
        Assert.Equal(1.0, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Default, AmmoTier.FleshHigh, curve, true, curve.MaxLevel), precision: 9);
        Assert.Equal(1.0, LootWeightCalculator.ComputeAmmoLevelTierFactor(AmmoCategoryType.Shell, AmmoTier.Util, curve, true, curve.MaxLevel), precision: 9);
        Assert.Equal(1.0, LootWeightCalculator.ComputeLooseLevelTierFactor(LooseItemTier.Low, curve, true, curve.MinLevel), precision: 9);
        Assert.Equal(1.0, LootWeightCalculator.ComputeLooseLevelTierFactor(LooseItemTier.Medium, curve, true, curve.MaxLevel), precision: 9);

        LootWeightCalculator calculator = CreateCalculator(boxes, loose);
        WeightedLootPool poolMin = calculator.ComputePool(settings, curve.MinLevel);
        WeightedLootPool poolFull = calculator.ComputePool(settings, curve.FullLevel);
        WeightedLootPool poolMax = calculator.ComputePool(settings, curve.MaxLevel);
        WeightedLootPool poolNull = calculator.ComputePool(settings, partyLevel: null);

        // PartyLevel == null matches fullLevel identically
        Assert.Equal(
            poolFull.AmmoBoxes.ToDictionary(static e => e.Box.Key, static e => e.Weight),
            poolNull.AmmoBoxes.ToDictionary(static e => e.Box.Key, static e => e.Weight));

        // Zero caliber starvation & bounded caliber budgets (full-tier denominator floor + small-pool damping never overshoots W_caliber * 10,000)
        foreach (string caliber in boxes.Select(static b => b.Caliber).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            double maxCap = settings.CaliberWeights[caliber] * BoobsConstants.CaliberWeightScaleFactor;
            double sumMin = poolMin.AmmoBoxes.Where(e => e.Box.Caliber.Equals(caliber, StringComparison.OrdinalIgnoreCase)).Sum(static e => e.Weight);
            double sumFull = poolFull.AmmoBoxes.Where(e => e.Box.Caliber.Equals(caliber, StringComparison.OrdinalIgnoreCase)).Sum(static e => e.Weight);
            double sumMax = poolMax.AmmoBoxes.Where(e => e.Box.Caliber.Equals(caliber, StringComparison.OrdinalIgnoreCase)).Sum(static e => e.Weight);

            Assert.True(sumMin > 0.0 && sumMin <= maxCap + 1e-6, $"Caliber '{caliber}' LvMin sum {sumMin} out of bounds (0, {maxCap}].");
            Assert.True(sumFull >= sumMin - 1e-6 && sumFull <= maxCap + 1e-6, $"Caliber '{caliber}' LvFull sum {sumFull} out of bounds.");
            Assert.True(sumMax >= sumFull - 1e-6 && sumMax <= maxCap + 1e-6, $"Caliber '{caliber}' LvMax sum {sumMax} out of bounds.");
        }

        // 2-tier 6_8x51 (PenMedium FMJ + PenVeryHigh HYBRID) stays damped vs 5_45x39 and progresses cleanly
        double hybridMin = poolMin.AmmoBoxes.Single(static e => e.Box.Key == "6_8x51_HYBRID").Weight;
        double hybridFull = poolFull.AmmoBoxes.Single(static e => e.Box.Key == "6_8x51_HYBRID").Weight;
        double hybridMax = poolMax.AmmoBoxes.Single(static e => e.Box.Key == "6_8x51_HYBRID").Weight;
        double btMin = poolMin.AmmoBoxes.Single(static e => e.Box.Key == "5_45x39_BT").Weight;
        Assert.True(hybridMin < btMin, $"Expected 6_8x51_HYBRID ({hybridMin:F2}) < 5_45x39_BT ({btMin:F2}) at Lv1 on {presetName}.");
        Assert.True(hybridMin < hybridFull, $"Expected 6_8x51_HYBRID to rise from min ({hybridMin}) to full ({hybridFull}) on {presetName}.");
        Assert.True(hybridFull < hybridMax, $"Expected 6_8x51_HYBRID to keep rising from full ({hybridFull}) to max ({hybridMax}) on {presetName}.");

        // Shell PenHigh (12x70_AP20SLUG) and LooseItem.High (VOG25) also progress smoothly
        double ap20Min = poolMin.AmmoBoxes.Single(static e => e.Box.Key == "12x70_AP20SLUG").Weight;
        double ap20Full = poolFull.AmmoBoxes.Single(static e => e.Box.Key == "12x70_AP20SLUG").Weight;
        double ap20Max = poolMax.AmmoBoxes.Single(static e => e.Box.Key == "12x70_AP20SLUG").Weight;
        Assert.True(ap20Min < ap20Full && ap20Full < ap20Max);

        double highLooseMin = poolMin.LooseItems.First(static e => e.Item.Tier == LooseItemTier.High).Weight;
        double highLooseFull = poolFull.LooseItems.First(static e => e.Item.Tier == LooseItemTier.High).Weight;
        double highLooseMax = poolMax.LooseItems.First(static e => e.Item.Tier == LooseItemTier.High).Weight;
        Assert.True(highLooseMin < highLooseFull && highLooseFull < highLooseMax);
    }

    [Fact]
    public void LootWeightCalculator_PureHighPenModdedCaliber_UsesUnscaledBaseDenominatorToSuppressAtLevel1()
    {
        ResolvedAmmoBox moddedApBox = new(
            Key: "AUTO_CaliberModdedAP_HyperAP",
            BoxMongoId: new MongoId("aaaaaaaaaaaaaaaaaaaaaa01"),
            BulletId: new MongoId("bbbbbbbbbbbbbbbbbbbbbb01"),
            Caliber: "CaliberModdedAP",
            BoxType: "Medium",
            BulletCount: 15,
            Tier: AmmoTier.PenVeryHigh,
            IsCurated: false);

        ResolvedSettings balanced = ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Balanced) });
        LootWeightCalculator calculator = CreateCalculator([moddedApBox], []);

        WeightedLootPool poolL1 = calculator.ComputePool(balanced, partyLevel: 1);
        WeightedLootPool poolL24 = calculator.ComputePool(balanced, partyLevel: 24);
        WeightedLootPool poolL42 = calculator.ComputePool(balanced, partyLevel: 42);

        // Full-tier denominator floor + sqrt(1/6) small-pool damping keeps a 1-box pure-AP modded caliber properly rare.
        DefaultTierMultipliers d = balanced.TierMultipliers.Default;
        double fullBaseSum = d.Crap + d.FleshMedium + d.FleshHigh + d.PenMedium + d.PenHigh + d.PenVeryHigh;
        double dampedPool = balanced.DefaultModdedCaliberWeight * BoobsConstants.CaliberWeightScaleFactor * Math.Sqrt(1.0 / 6.0);
        double wL1 = poolL1.AmmoBoxes.Single().Weight;
        double wL24 = poolL24.AmmoBoxes.Single().Weight;
        double wL42 = poolL42.AmmoBoxes.Single().Weight;

        Assert.Equal((d.PenVeryHigh * balanced.LevelCurve.PenVeryHighAtMin / fullBaseSum) * dampedPool, wL1, precision: 6);
        Assert.Equal((d.PenVeryHigh / fullBaseSum) * dampedPool, wL24, precision: 6);
        Assert.Equal((d.PenVeryHigh * balanced.LevelCurve.HighTierAtMax / fullBaseSum) * dampedPool, wL42, precision: 6);
        Assert.True(wL1 < wL24 && wL24 < wL42);
    }

    [Fact]
    public void LootWeightCalculator_DegenerateOrInvertedCustomLevelCurve_DoesNotThrowOrProduceNaN()
    {
        ResolvedSettings custom = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Custom),
            Custom = new CustomPresetConfig
            {
                EnableLevelScaling = true,
                LevelCurve = new LevelCurveDto
                {
                    MinLevel = 20,
                    FullLevel = 20,
                    MaxLevel = 20,
                    PenHighAtMin = 0.2,
                    HighTierAtMax = 1.5
                }
            }
        });

        double factor = LootWeightCalculator.ComputeAmmoLevelTierFactor(
            AmmoCategoryType.Default,
            AmmoTier.PenHigh,
            custom.LevelCurve,
            enableLevelScaling: true,
            partyLevel: 20);
        Assert.Equal(1.0, factor, precision: 9);

        // Inverted bounds (MinLevel > MaxLevel) constructed programmatically must never throw from Math.Clamp.
        LevelCurveSettings inverted = new(MinLevel: 40, FullLevel: 24, MaxLevel: 10, 0.75, 0.25, 0.08, 0.25, 1.35);
        double invertedFactor = LootWeightCalculator.ComputeAmmoLevelTierFactor(
            AmmoCategoryType.Default,
            AmmoTier.PenVeryHigh,
            inverted,
            enableLevelScaling: true,
            partyLevel: 20);
        Assert.True(double.IsFinite(invertedFactor) && invertedFactor > 0.0);
    }

    // =========================================================================
    // 5. ITEM OVERRIDE PRECEDENCE, CALIBER MULTIPLIERS & CATEGORY TOGGLES
    // =========================================================================

    [Fact]
    public void LootWeightCalculator_EnforcesItemOverridePrecedenceAcrossBoxIdAndBulletId()
    {
        MongoId box1Id = new("100000000000000000000001");
        MongoId bullet1Id = new("200000000000000000000001");
        MongoId box2Id = new("100000000000000000000002");
        MongoId bullet2Id = new("200000000000000000000002");
        MongoId box3Id = new("100000000000000000000003");
        MongoId bullet3Id = new("200000000000000000000003");
        MongoId box4Id = new("100000000000000000000004");
        MongoId bullet4Id = new("200000000000000000000004");
        MongoId box5Id = new("100000000000000000000005");
        MongoId bullet5Id = new("200000000000000000000005");

        List<ResolvedAmmoBox> boxes =
        [
            new("CAL_B1", box1Id, bullet1Id, "5_45x39", "Medium", 30, AmmoTier.Crap, true),
            new("CAL_B2", box2Id, bullet2Id, "5_45x39", "Medium", 30, AmmoTier.Crap, true),
            new("CAL_B3", box3Id, bullet3Id, "5_45x39", "Medium", 30, AmmoTier.Crap, true),
            new("CAL_B4", box4Id, bullet4Id, "5_45x39", "Medium", 30, AmmoTier.Crap, true),
            new("CAL_B5", box5Id, bullet5Id, "5_45x39", "Medium", 30, AmmoTier.Crap, true)
        ];

        ResolvedSettings baselineSettings = ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Classic) });
        LootWeightCalculator calculator = CreateCalculator(boxes, []);
        double baseWeightPerBox = calculator.ComputePool(baselineSettings, null).AmmoBoxes[0].Weight;
        Assert.Equal(2000.0, baseWeightPerBox, precision: 6); // 1.0 * 10000 / 5

        // Configure every precedence combination simultaneously:
        // - Box 1: BulletId excluded + BoxMongoId has positive 5.0x -> EXCLUDED (exclusion wins)
        // - Box 2: BoxMongoId excluded + BulletId has positive 5.0x -> EXCLUDED (exclusion wins)
        // - Box 3: BulletId = 0.0 (folded into excluded) + BoxMongoId = 4.0 -> EXCLUDED (0x wins)
        // - Box 4: Both BoxMongoId = 3.0 and BulletId = 2.5 -> BoxMongoId (3.0x) takes precedence (not multiplied to 7.5x)
        // - Box 5: Only BulletId = 2.5 -> 2.5x applied cleanly
        ResolvedSettings overrideSettings = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Classic),
            ExcludedItems = [bullet1Id.ToString(), box2Id.ToString()],
            ItemMultipliers = new Dictionary<string, double?>
            {
                [box1Id.ToString()] = 5.0,
                [bullet2Id.ToString()] = 5.0,
                [bullet3Id.ToString()] = 0.0,
                [box3Id.ToString()] = 4.0,
                [box4Id.ToString()] = 3.0,
                [bullet4Id.ToString()] = 2.5,
                [bullet5Id.ToString()] = 2.5
            }
        });

        WeightedLootPool pool = calculator.ComputePool(overrideSettings, null);
        Assert.Equal(2, pool.AmmoBoxes.Length);
        Assert.DoesNotContain(pool.AmmoBoxes, e => e.Box.BoxMongoId == box1Id);
        Assert.DoesNotContain(pool.AmmoBoxes, e => e.Box.BoxMongoId == box2Id);
        Assert.DoesNotContain(pool.AmmoBoxes, e => e.Box.BoxMongoId == box3Id);

        double w4 = pool.AmmoBoxes.Single(e => e.Box.BoxMongoId == box4Id).Weight;
        double w5 = pool.AmmoBoxes.Single(e => e.Box.BoxMongoId == box5Id).Weight;
        Assert.Equal(baseWeightPerBox * 3.0, w4, precision: 6);
        Assert.Equal(baseWeightPerBox * 2.5, w5, precision: 6);

        // Also test direct ResolvedSettings (bypassing ConfigLoader folding) where ItemMultipliers has raw 0.0 on BulletId
        ResolvedSettings rawZeroSettings = baselineSettings with
        {
            ItemMultipliers = new Dictionary<MongoId, double>
            {
                [box4Id] = 3.0,
                [bullet4Id] = 0.0
            }.ToFrozenDictionary()
        };
        Assert.Equal(0.0, LootWeightCalculator.ResolveBoxItemMultiplier(boxes[3], rawZeroSettings));
    }

    [Fact]
    public void LootWeightCalculator_HonorsCategoryTogglesAndCaliberMultipliers()
    {
        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();
        List<ResolvedAmmoBox> boxes = catalog.AmmoBoxes
            .Select(static b => new ResolvedAmmoBox(b.Key, b.BoxMongoId, b.BulletId, b.Caliber, b.BoxType, b.BulletCount, b.Tier, IsCurated: true))
            .ToList();
        List<ResolvedLooseItem> loose = catalog.LooseItems
            .Select(static i => new ResolvedLooseItem(i.Key, i.ItemId, i.Category, i.Tier, IsCurated: true))
            .ToList();

        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Classic),
            EnableGrenades = false,
            EnableUglShells = true,
            EnableFlares = false,
            CaliberMultipliers = new Dictionary<string, double?>
            {
                ["5_45x39"] = 2.0,
                ["9x18"] = 0.0,
                ["ugl"] = 3.0
            }
        });

        LootWeightCalculator calculator = CreateCalculator(boxes, loose);
        WeightedLootPool basePool = calculator.ComputePool(ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Classic) }), null);
        WeightedLootPool modPool = calculator.ComputePool(settings, null);

        Assert.DoesNotContain(modPool.LooseItems, static e => e.Item.Category == LooseItemCategory.Grenades);
        Assert.DoesNotContain(modPool.LooseItems, static e => e.Item.Category == LooseItemCategory.Flares);
        Assert.Contains(modPool.LooseItems, static e => e.Item.Category == LooseItemCategory.UGL);
        Assert.DoesNotContain(modPool.AmmoBoxes, static e => e.Box.Caliber == "9x18");

        double baseBp = basePool.AmmoBoxes.Single(static e => e.Box.Key == "5_45x39_BP").Weight;
        double modBp = modPool.AmmoBoxes.Single(static e => e.Box.Key == "5_45x39_BP").Weight;
        Assert.Equal(baseBp * 2.0, modBp, precision: 6);

        double baseUgl = basePool.LooseItems.First(static e => e.Item.Category == LooseItemCategory.UGL).Weight;
        double modUgl = modPool.LooseItems.First(static e => e.Item.Category == LooseItemCategory.UGL).Weight;
        Assert.Equal(baseUgl * 3.0, modUgl, precision: 6);

        Assert.All(modPool.AmmoBoxes, static e => Assert.True(double.IsFinite(e.Weight) && e.Weight > 0.0));
        Assert.All(modPool.LooseItems, static e => Assert.True(double.IsFinite(e.Weight) && e.Weight > 0.0));
    }

    // =========================================================================
    // 6. REGRESSION TESTS (FIKA MULTI-RAID, EMPTY TIER, CLASSIC MODDED, AUTO-DISCOVERY GATE)
    // =========================================================================

    [Fact]
    public async Task SessionLevelTracker_MultiRaidFikaOver20Minutes_HostReconnect_FallbackKeys_AndConcurrentSoloFika()
    {
        MongoId hostHuman = new("511111111111111111111111");
        MongoId playerA = new("522222222222222222222222");
        MongoId playerB = new("533333333333333333333333");
        MongoId soloPlayerC = new("544444444444444444444444");
        MongoId headless1 = new("555555555555555555555555");
        MongoId headless2 = new("566666666666666666666666");

        Dictionary<MongoId, SptProfile> profiles = new()
        {
            [hostHuman] = CreateProfile("HostHuman", level: 10, MemberCategory.Default),
            [playerA] = CreateProfile("PlayerA", level: 12, MemberCategory.Default),
            [playerB] = CreateProfile("PlayerB", level: 28, MemberCategory.Default),
            [soloPlayerC] = CreateProfile("SoloC", level: 40, MemberCategory.Default),
            [headless1] = CreateProfile("headless_1", level: 60, MemberCategory.UnitTest),
            [headless2] = CreateProfile("headless_2", level: 60, MemberCategory.UnitTest)
        };

        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        SessionLevelTracker tracker = new(
            SptDatabaseLoader.CreateSptJsonUtil(),
            () => profiles,
            TestLoggerProxy.CreateCapturingWarningsAndErrors<SessionLevelTracker>(out List<string> warnings));
        tracker.SetClockForTest(() => now);

        // 1. Multi-raid FIKA Headless >20m after /client/game/start:
        //    Players launch at t=0, join Raid 1 at t=5m, leave Raid 1 at t=35m.
        //    Headless creates Raid 2 at t=45m before humans join -> must retain mean(12, 28) = 20 via 6h active-session TTL!
        await tracker.HandleStaticAsync(SessionLevelTracker.ClientGameStartRoute, "{}", playerA, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.ClientGameStartRoute, "{}", playerB, "ok", CancellationToken.None);

        now = now.AddMinutes(5);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"raidId\":\"raid-1\"}", headless1, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, $"{{\"raidId\":\"raid-1\",\"playerId\":\"{playerA}\"}}", headless1, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, $"{{\"raidId\":\"raid-1\",\"playerId\":\"{playerB}\"}}", headless1, "ok", CancellationToken.None);
        Assert.Equal(20, tracker.GetCurrentPartyLevel());

        now = now.AddMinutes(30); // t=35m
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidLeaveRoute, $"{{\"raidId\":\"raid-1\",\"playerId\":\"{playerA}\"}}", headless1, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidLeaveRoute, $"{{\"raidId\":\"raid-1\",\"playerId\":\"{playerB}\"}}", headless1, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidLeaveRoute, "{\"raidId\":\"raid-1\"}", headless1, "ok", CancellationToken.None);

        now = now.AddMinutes(10); // t=45m (>20m after game start!)
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"raidId\":\"raid-2\"}", headless1, "ok", CancellationToken.None);
        Assert.Equal(20, tracker.GetCurrentPartyLevel());

        // Still active at 5h59m after last activity, expires after >6h
        now = now.AddHours(5).AddMinutes(40); // t=6h25m (5h50m since t=35m leave)
        Assert.Equal(20, tracker.GetCurrentPartyLevel());
        now = now.AddMinutes(20); // t=6h45m (>6h since t=35m leave)
        Assert.Null(tracker.GetCurrentPartyLevel());

        // 2. Host /client/game/start reconnect must keep active FIKA host squad intact
        tracker.ResetForTest();
        now = new DateTimeOffset(2026, 6, 2, 12, 0, 0, TimeSpan.Zero);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-host\"}", hostHuman, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-host\"}", playerB, "ok", CancellationToken.None);
        Assert.Equal(19, tracker.GetCurrentPartyLevel()); // mean(10, 28) = 19

        now = now.AddMinutes(2);
        await tracker.HandleStaticAsync(SessionLevelTracker.ClientGameStartRoute, "{}", hostHuman, "ok", CancellationToken.None);
        Assert.Equal(19, tracker.GetCurrentPartyLevel());

        // 3. Concurrent solo raid starts & ends while FIKA server is active -> restores RaidMode.Fika + active server!
        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", soloPlayerC, "ok", CancellationToken.None);
        Assert.Equal(40, tracker.GetCurrentPartyLevel());

        now = now.AddMinutes(5);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidEndRoute, "{}", soloPlayerC, "ok", CancellationToken.None);
        Assert.Equal(19, tracker.GetCurrentPartyLevel());

        // 4. Multiple concurrent FIKA servers: when server 2 ends, active server restores to remaining server 1!
        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-second\"}", headless2, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-second\"}", playerA, "ok", CancellationToken.None);
        Assert.Equal(12, tracker.GetCurrentPartyLevel());

        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidLeaveRoute, "{\"serverId\":\"srv-second\"}", headless2, "ok", CancellationToken.None);
        Assert.Equal(19, tracker.GetCurrentPartyLevel());

        Assert.Empty(warnings);
    }

    [Fact]
    public async Task SessionLevelTracker_FikaHostRaidSwitch_EvictsCrashedLobbies_ClearsHostFlag_SupportsSoloSwitch_AndPreservesTwoHosts()
    {
        MongoId hostA = new("611111111111111111111111");
        MongoId hostB = new("622222222222222222222222");
        MongoId guest1 = new("633333333333333333333333");
        MongoId guest2 = new("644444444444444444444444");
        MongoId soloC = new("655555555555555555555555");
        MongoId headless = new("666666666666666666666666");

        Dictionary<MongoId, SptProfile> profiles = new()
        {
            [hostA] = CreateProfile("HostA", level: 10, MemberCategory.Default),
            [hostB] = CreateProfile("HostB", level: 30, MemberCategory.Default),
            [guest1] = CreateProfile("Guest1", level: 28, MemberCategory.Default),
            [guest2] = CreateProfile("Guest2", level: 40, MemberCategory.Default),
            [soloC] = CreateProfile("SoloC", level: 42, MemberCategory.Default),
            [headless] = CreateProfile("headless_srv", level: 60, MemberCategory.UnitTest)
        };

        DateTimeOffset now = new(2026, 6, 3, 12, 0, 0, TimeSpan.Zero);
        SessionLevelTracker tracker = new(
            SptDatabaseLoader.CreateSptJsonUtil(),
            () => profiles,
            TestLoggerProxy.CreateCapturingWarningsAndErrors<SessionLevelTracker>(out List<string> warnings));
        tracker.SetClockForTest(() => now);

        // 1. Host self-join on same serverId preserves existing guests, while re-creating same serverId evicts stale guests
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-1\"}", hostA, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-1\"}", guest1, "ok", CancellationToken.None);
        Assert.Equal(19, tracker.GetCurrentPartyLevel()); // mean(10, 28) = 19

        now = now.AddSeconds(15);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-1\"}", hostA, "ok", CancellationToken.None);
        Assert.Equal(19, tracker.GetCurrentPartyLevel());

        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"SRV-1\"}", hostA, "ok", CancellationToken.None);
        Assert.Equal(10, tracker.GetCurrentPartyLevel()); // stale guest1 evicted on fresh /fika/raid/create
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-1\"}", guest1, "ok", CancellationToken.None);
        Assert.Equal(19, tracker.GetCurrentPartyLevel());

        // 2. Crashed-lobby host raid-switch via FikaRaidCreateRoute:
        //    srv-1 crashes without leave; hostA creates srv-2 alone -> guest1 (28) is evicted and never revives when srv-2 ends;
        //    hostA is also cleared from _fikaHostByServer once srv-2 ends so /client/game/start removes hostA when later acting as a guest.
        now = now.AddMinutes(5);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-2\"}", hostA, "ok", CancellationToken.None);
        Assert.Equal(10, tracker.GetCurrentPartyLevel());

        now = now.AddMinutes(5);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidLeaveRoute, "{\"serverId\":\"srv-2\"}", hostA, "ok", CancellationToken.None);
        // Fallback to _recentGameStarts (hostA=10 + guest1=28 -> 19) would fire if both were recent, so expire guest1's 6h window or test active srv-3:
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-3\"}", hostB, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-3\"}", hostA, "ok", CancellationToken.None);
        Assert.Equal(20, tracker.GetCurrentPartyLevel()); // mean(30, 10) = 20

        // /client/game/start on hostA must treat hostA as a non-host guest (removing hostA from srv-3 -> 30)!
        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.ClientGameStartRoute, "{}", hostA, "ok", CancellationToken.None);
        Assert.Equal(30, tracker.GetCurrentPartyLevel());

        // When hostB leaves srv-3 within 15m (well inside 6h TTL), RaidMode clears to None (fallback mean(10, 28, 30) = 23)
        // instead of reviving stale srv-1 in RaidMode.Fika with guest1 alone (28)!
        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidLeaveRoute, "{\"serverId\":\"srv-3\"}", hostB, "ok", CancellationToken.None);
        Assert.Equal(23, tracker.GetCurrentPartyLevel());

        // 3. Two-host preservation + crashed-lobby host raid-switch via FikaRaidJoinRoute:
        tracker.ResetForTest();
        now = new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-a\"}", hostA, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-a\"}", guest1, "ok", CancellationToken.None);
        Assert.Equal(19, tracker.GetCurrentPartyLevel()); // srv-a: mean(10, 28) = 19

        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-b\"}", hostB, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-b\"}", guest2, "ok", CancellationToken.None);
        Assert.Equal(35, tracker.GetCurrentPartyLevel()); // srv-b: mean(30, 40) = 35 (srv-a still preserved underneath!)

        // Third host headless spins up srv-c briefly and leaves -> restores srv-b (35), and if srv-b leaves -> srv-a (19) would restore;
        // verify srv-a is still alive first by creating & leaving srv-c:
        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-c\"}", headless, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidLeaveRoute, "{\"serverId\":\"srv-c\"}", headless, "ok", CancellationToken.None);
        Assert.Equal(35, tracker.GetCurrentPartyLevel());

        // Now srv-a crashed; hostA joins srv-b directly -> evicts srv-a & guest1 (28), clears hostA's host flag!
        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-b\"}", hostA, "ok", CancellationToken.None);
        Assert.Equal(27, tracker.GetCurrentPartyLevel()); // mean(30, 40, 10) = 26.67 -> 27

        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.ClientGameStartRoute, "{}", hostA, "ok", CancellationToken.None);
        Assert.Equal(35, tracker.GetCurrentPartyLevel()); // hostA removed as guest because IsFikaHostLocked(hostA) is false!

        // When hostB leaves srv-b within 5m, RaidMode clears to None (fallback mean(10, 28, 30, 40) = 27)
        // instead of reviving crashed srv-a with guest1 alone (28)!
        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidLeaveRoute, "{\"serverId\":\"srv-b\"}", hostB, "ok", CancellationToken.None);
        Assert.Equal(27, tracker.GetCurrentPartyLevel());

        // 4. Host-to-solo switch (LocalRaidStartRoute) & orphaned _fikaHostByServer pruning:
        tracker.ResetForTest();
        now = new DateTimeOffset(2026, 6, 5, 12, 0, 0, TimeSpan.Zero);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-keep\"}", hostB, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-keep\"}", guest2, "ok", CancellationToken.None);

        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-crashed\"}", hostA, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-crashed\"}", guest1, "ok", CancellationToken.None);
        Assert.Equal(19, tracker.GetCurrentPartyLevel());

        // soloC enters solo mode, then active FIKA hostA fires /client/match/local/start -> preserves srv-crashed (19)!
        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", soloC, "ok", CancellationToken.None);
        Assert.Equal(42, tracker.GetCurrentPartyLevel());

        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", hostA, "ok", CancellationToken.None);
        Assert.Equal(19, tracker.GetCurrentPartyLevel());

        // Ending hostA's FIKA raid evicts srv-crashed and restores surviving srv-keep (35);
        // hostA can then start and end a solo raid (10) and still restore srv-keep (35).
        now = now.AddMinutes(5);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidEndRoute, "{}", hostA, "ok", CancellationToken.None);
        Assert.Equal(35, tracker.GetCurrentPartyLevel());

        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", hostA, "ok", CancellationToken.None);
        Assert.Equal(10, tracker.GetCurrentPartyLevel());

        now = now.AddMinutes(5);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidEndRoute, "{}", hostA, "ok", CancellationToken.None);
        Assert.Equal(35, tracker.GetCurrentPartyLevel());

        // Orphaned _fikaHostByServer entry (host leaves with mismatched serverId) is pruned on next observation:
        tracker.ResetForTest();
        now = new DateTimeOffset(2026, 6, 6, 13, 0, 0, TimeSpan.Zero);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-orphan\"}", hostA, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-orphan\"}", guest1, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidLeaveRoute, "{\"serverId\":\"wrong-server-id\"}", hostA, "ok", CancellationToken.None);

        // Next call runs PruneExpiredLocked -> sees srv-orphan's hostA is no longer in _fikaMembers and prunes srv-orphan + guest1!
        now = now.AddMinutes(1);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", soloC, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidEndRoute, "{}", soloC, "ok", CancellationToken.None);
        // With srv-orphan + guest1 pruned, mode is None and fallback averages recent starts (hostA=10, guest1=28, soloC=42 -> 80/3 = 27, NOT stuck on guest1=28)!
        Assert.Equal(27, tracker.GetCurrentPartyLevel());

        Assert.Empty(warnings);
    }

    [Fact]
    public async Task SessionLevelTracker_SameServerRecreateEvictsStaleMembers_LocalStartPreservesFikaAcrossSolo_AndBackwardClockStepDoesNotWipe()
    {
        MongoId hostA = new("711111111111111111111111");
        MongoId guest1 = new("722222222222222222222222");
        MongoId soloC = new("733333333333333333333333");

        Dictionary<MongoId, SptProfile> profiles = new()
        {
            [hostA] = CreateProfile("HostA", level: 10, MemberCategory.Default),
            [guest1] = CreateProfile("Guest1", level: 30, MemberCategory.Default),
            [soloC] = CreateProfile("SoloC", level: 44, MemberCategory.Default)
        };

        DateTimeOffset now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);
        SessionLevelTracker tracker = new(
            SptDatabaseLoader.CreateSptJsonUtil(),
            () => profiles,
            TestLoggerProxy.CreateCapturingWarningsAndErrors<SessionLevelTracker>(out List<string> warnings));
        tracker.SetClockForTest(() => now);

        // 1. /fika/raid/create on the same resolvedServerId (explicit or defaulted to hostSession)
        //    must evict stale squadmates from crashed raids immediately instead of letting them linger 6h.
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-reused\"}", hostA, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-reused\"}", guest1, "ok", CancellationToken.None);
        Assert.Equal(20, tracker.GetCurrentPartyLevel()); // mean(10, 30) = 20

        now = now.AddMinutes(10);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"SRV-REUSED\"}", hostA, "ok", CancellationToken.None);
        Assert.Equal(10, tracker.GetCurrentPartyLevel()); // guest1 evicted; only hostA (10) remains

        // Omitted serverId (defaults to hostSession.ToString()) also evicts stale squadmates on re-create:
        tracker.ResetForTest();
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{}", hostA, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{}", guest1, "ok", CancellationToken.None);
        Assert.Equal(20, tracker.GetCurrentPartyLevel());

        now = now.AddMinutes(5);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{}", hostA, "ok", CancellationToken.None);
        Assert.Equal(10, tracker.GetCurrentPartyLevel());

        // 2. /client/match/local/start from an active FIKA host or member preserves their FIKA lobby
        //    even after another player's solo raid flipped _mode to RaidMode.Solo.
        tracker.ResetForTest();
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidCreateRoute, "{\"serverId\":\"srv-live\"}", hostA, "ok", CancellationToken.None);
        await tracker.HandleStaticAsync(SessionLevelTracker.FikaRaidJoinRoute, "{\"serverId\":\"srv-live\"}", guest1, "ok", CancellationToken.None);
        Assert.Equal(20, tracker.GetCurrentPartyLevel());

        now = now.AddSeconds(30);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", soloC, "ok", CancellationToken.None);
        Assert.Equal(44, tracker.GetCurrentPartyLevel());

        now = now.AddSeconds(5);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", hostA, "ok", CancellationToken.None);
        Assert.Equal(20, tracker.GetCurrentPartyLevel()); // FIKA squad srv-live preserved (NOT demoted to solo 10!)

        // Also preserve when a FIKA guest fires /client/match/local/start after another player's solo start:
        now = now.AddSeconds(5);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", soloC, "ok", CancellationToken.None);
        Assert.Equal(44, tracker.GetCurrentPartyLevel());

        now = now.AddSeconds(5);
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", guest1, "ok", CancellationToken.None);
        Assert.Equal(20, tracker.GetCurrentPartyLevel());

        // 3. Backward wall-clock (NTP) step must NOT wipe active FIKA squads, solo sessions, or recent game starts.
        now = now.AddMinutes(-15); // NTP backward jump
        Assert.Equal(20, tracker.GetCurrentPartyLevel());

        // Active solo session also survives a backward clock step:
        await tracker.HandleStaticAsync(SessionLevelTracker.LocalRaidStartRoute, "{}", soloC, "ok", CancellationToken.None);
        Assert.Equal(44, tracker.GetCurrentPartyLevel());
        now = now.AddMinutes(-30);
        Assert.Equal(44, tracker.GetCurrentPartyLevel());

        // Recent game start fallback also survives a backward clock step:
        tracker.ResetForTest();
        now = new DateTimeOffset(2026, 6, 10, 14, 0, 0, TimeSpan.Zero);
        await tracker.HandleStaticAsync(SessionLevelTracker.ClientGameStartRoute, "{}", guest1, "ok", CancellationToken.None);
        now = now.AddHours(-2);
        Assert.Equal(30, tracker.GetCurrentPartyLevel());

        // Forward expiration (>6h past recorded timestamp) still prunes cleanly:
        now = new DateTimeOffset(2026, 6, 10, 20, 1, 0, TimeSpan.Zero);
        Assert.Null(tracker.GetCurrentPartyLevel());

        Assert.Empty(warnings);
    }

    [Fact]
    public void LootWeightCalculator_EmptyTierExclusion_PreservesCategoryBudgetWithoutInflatingNonEmptyTierSiblings()
    {
        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();
        List<ResolvedAmmoBox> boxes = catalog.AmmoBoxes
            .Select(static b => new ResolvedAmmoBox(b.Key, b.BoxMongoId, b.BulletId, b.Caliber, b.BoxType, b.BulletCount, b.Tier, IsCurated: true))
            .ToList();
        List<ResolvedLooseItem> loose = catalog.LooseItems
            .Select(static i => new ResolvedLooseItem(i.Key, i.ItemId, i.Category, i.Tier, IsCurated: true))
            .ToList();

        LootWeightCalculator calculator = CreateCalculator(boxes, loose);
        CuratedLooseItem uglShot = catalog.LooseItems.Single(static i => i.Key == "40x46_M576-SHOT");
        CuratedLooseItem uglM406 = catalog.LooseItems.Single(static i => i.Key == "40x46_M406-HE");

        // 1. Excluding 40x46_M576-SHOT (sole item in UGL.Low) must omit UGL.Low from denominator
        //    so UGL keeps 100% of its 1000.0 category budget instead of losing 55.6% (555.56).
        ResolvedSettings classicBase = ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Classic) });
        ResolvedSettings classicExcludeShot = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Classic),
            ExcludedItems = [uglShot.ItemId.ToString()]
        });

        WeightedLootPool basePool = calculator.ComputePool(classicBase, partyLevel: null);
        WeightedLootPool excludedShotPool = calculator.ComputePool(classicExcludeShot, partyLevel: null);

        double uglTotalBase = basePool.LooseItems.Where(static e => e.Item.Category == LooseItemCategory.UGL).Sum(static e => e.Weight);
        double uglTotalAfter = excludedShotPool.LooseItems.Where(static e => e.Item.Category == LooseItemCategory.UGL).Sum(static e => e.Weight);
        Assert.Equal(1000.0, uglTotalBase, precision: 9);
        Assert.Equal(1000.0, uglTotalAfter, precision: 9);

        // Literal expected Classic weights after omitting empty UGL.Low (denom = 0.6 + 0.2 = 0.8):
        // Medium (3 items): (0.6 / 0.8) * 1000 / 3 = 250.0; High (3 items): (0.2 / 0.8) * 1000 / 3 = 83.33333333333333
        double m406After = excludedShotPool.LooseItems.Single(static e => e.Item.Key == "40x46_M406-HE").Weight;
        double m381After = excludedShotPool.LooseItems.Single(static e => e.Item.Key == "40x46_M381-HE").Weight;
        Assert.Equal(250.0, m406After, precision: 9);
        Assert.Equal(83.33333333333333, m381After, precision: 9);

        // 2. Excluding 1 of 3 siblings in non-empty UGL.Medium must NOT inflate the remaining 2 Medium siblings.
        ResolvedSettings classicExcludeOneMedium = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Classic),
            ExcludedItems = [uglM406.ItemId.ToString()]
        });
        WeightedLootPool excludedOneMediumPool = calculator.ComputePool(classicExcludeOneMedium, partyLevel: null);
        double m386Base = basePool.LooseItems.Single(static e => e.Item.Key == "40x46_M386-HE").Weight;
        double m386After = excludedOneMediumPool.LooseItems.Single(static e => e.Item.Key == "40x46_M386-HE").Weight;
        Assert.Equal(111.11111111111111, m386Base, precision: 9);
        Assert.Equal(m386Base, m386After, precision: 9);

        // 3. Empty box tier exclusion on Classic: exclude sole PenHigh box in 6_8x51 (6_8x51_HYBRID) ->
        //    6_8x51_FMJ (PenMedium) keeps full 6_8x51 budget (0.8 * 10,000 = 8000.0) instead of drifting to 0.5/0.7 * 8000!
        CuratedAmmoBox hybrid68 = catalog.AmmoBoxesByKey["6_8x51_HYBRID"];
        ResolvedSettings classicExcludeHybrid = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Classic),
            ExcludedItems = [hybrid68.BulletId.ToString()]
        });
        WeightedLootPool excludedHybridPool = calculator.ComputePool(classicExcludeHybrid, partyLevel: null);
        double fmj68Weight = excludedHybridPool.AmmoBoxes.Single(static e => e.Box.Key == "6_8x51_FMJ").Weight;
        Assert.Equal(8000.0, fmj68Weight, precision: 9);
    }

    [Fact]
    public void LootWeightCalculator_ClassicPreset_DampsUncuratedModdedPureApCaliberWithLiteralExpectedWeight()
    {
        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();
        List<ResolvedAmmoBox> boxes = catalog.AmmoBoxes
            .Select(static b => new ResolvedAmmoBox(b.Key, b.BoxMongoId, b.BulletId, b.Caliber, b.BoxType, b.BulletCount, b.Tier, IsCurated: true))
            .ToList();

        ResolvedAmmoBox moddedApBox = new(
            Key: "AUTO_CaliberModdedAP_Railgun",
            BoxMongoId: new MongoId("aaaaaaaaaaaaaaaaaaaaaa91"),
            BulletId: new MongoId("bbbbbbbbbbbbbbbbbbbbbb91"),
            Caliber: "CaliberModdedAP",
            BoxType: "Medium",
            BulletCount: 15,
            Tier: AmmoTier.PenVeryHigh,
            IsCurated: false);
        boxes.Add(moddedApBox);

        ResolvedSettings classic = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Classic),
            EnableAutoDiscovery = true
        });
        LootWeightCalculator calculator = CreateCalculator(boxes, []);
        WeightedLootPool pool = calculator.ComputePool(classic, partyLevel: 1);

        // Literal expected weight on Classic for 1-box uncurated PenVeryHigh modded caliber:
        // DefaultModdedCaliberWeight (0.70) * 10,000 * sqrt(1/6) * (0.1 / 3.2) = 89.30431353897004
        double actualModded = pool.AmmoBoxes.Single(e => e.Box.BoxMongoId == moddedApBox.BoxMongoId).Weight;
        Assert.Equal(89.30431353897004, actualModded, precision: 9);

        // Curated 6_8x51 (2 boxes) still keeps exact Classic 0c60c75 parity (no sqrt(2/6) damping, no 3.2 floor):
        // FMJ (0.5 / 0.7 * 8000 = 5714.285714285715), HYBRID (0.2 / 0.7 * 8000 = 2285.7142857142858)
        Assert.Equal(5714.285714285715, pool.AmmoBoxes.Single(static e => e.Box.Key == "6_8x51_FMJ").Weight, precision: 9);
        Assert.Equal(2285.7142857142858, pool.AmmoBoxes.Single(static e => e.Box.Key == "6_8x51_HYBRID").Weight, precision: 9);

        // Literal expected weights on Balanced Lv 1 & Lv 42 for 6_8x51_HYBRID (non-tautological check):
        ResolvedSettings balanced = ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Balanced) });
        WeightedLootPool balL1 = calculator.ComputePool(balanced, partyLevel: 1);
        WeightedLootPool balL42 = calculator.ComputePool(balanced, partyLevel: 42);
        Assert.Equal(23.0571193765825, balL1.AmmoBoxes.Single(static e => e.Box.Key == "6_8x51_HYBRID").Weight, precision: 9);
        Assert.Equal(124.5084446335455, balL42.AmmoBoxes.Single(static e => e.Box.Key == "6_8x51_HYBRID").Weight, precision: 9);
    }

    [Fact]
    public void LootWeightCalculator_EnableAutoDiscoveryFalse_GatesUncuratedBoxesAndLooseItemsUnlessIncluded()
    {
        ResolvedAmmoBox curatedBox = new("CURATED_1", new MongoId("100000000000000000000101"), new MongoId("200000000000000000000101"), "5_45x39", "Medium", 30, AmmoTier.Crap, IsCurated: true);
        ResolvedAmmoBox uncuratedBoxA = new("AUTO_A", new MongoId("100000000000000000000102"), new MongoId("200000000000000000000102"), "5_45x39", "Medium", 30, AmmoTier.PenHigh, IsCurated: false);
        ResolvedAmmoBox uncuratedBoxB = new("AUTO_B", new MongoId("100000000000000000000103"), new MongoId("200000000000000000000103"), "5_45x39", "Medium", 30, AmmoTier.PenHigh, IsCurated: false);
        ResolvedLooseItem curatedLoose = new("CURATED_G", new MongoId("300000000000000000000101"), LooseItemCategory.Grenades, LooseItemTier.Medium, IsCurated: true);
        ResolvedLooseItem uncuratedLooseA = new("AUTO_G_A", new MongoId("300000000000000000000102"), LooseItemCategory.Grenades, LooseItemTier.High, IsCurated: false);
        ResolvedLooseItem uncuratedLooseB = new("AUTO_G_B", new MongoId("300000000000000000000103"), LooseItemCategory.Grenades, LooseItemTier.High, IsCurated: false);

        LootWeightCalculator calculator = CreateCalculator([curatedBox, uncuratedBoxA, uncuratedBoxB], [curatedLoose, uncuratedLooseA, uncuratedLooseB]);

        // 1. EnableAutoDiscovery = false, empty IncludedItems -> only curated items enter pool
        ResolvedSettings disabledAuto = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = false
        });
        WeightedLootPool gatedPool = calculator.ComputePool(disabledAuto, partyLevel: 24);
        Assert.Equal([curatedBox.BoxMongoId], gatedPool.AmmoBoxes.Select(static e => e.Box.BoxMongoId).ToArray());
        Assert.Equal([curatedLoose.ItemId], gatedPool.LooseItems.Select(static e => e.Item.ItemId).ToArray());

        // 2. Opt in uncuratedBoxA via BulletId, uncuratedBoxB via BoxMongoId, uncuratedLooseA via ItemId
        ResolvedSettings optedIn = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = false,
            IncludedItems =
            [
                uncuratedBoxA.BulletId.ToString(),
                uncuratedBoxB.BoxMongoId.ToString(),
                uncuratedLooseA.ItemId.ToString()
            ]
        });
        WeightedLootPool optInPool = calculator.ComputePool(optedIn, partyLevel: 24);
        Assert.Contains(optInPool.AmmoBoxes, e => e.Box.BoxMongoId == uncuratedBoxA.BoxMongoId);
        Assert.Contains(optInPool.AmmoBoxes, e => e.Box.BoxMongoId == uncuratedBoxB.BoxMongoId);
        Assert.Contains(optInPool.LooseItems, e => e.Item.ItemId == uncuratedLooseA.ItemId);
        Assert.DoesNotContain(optInPool.LooseItems, e => e.Item.ItemId == uncuratedLooseB.ItemId);
    }

    [Fact]
    public void LootWeightCalculator_RegisteredBoxGate_ExcludesUnregisteredAndCollidedBoxesOnceRegistrationRuns()
    {
        ResolvedAmmoBox box1 = new("CAL_OK", new MongoId("100000000000000000000201"), new MongoId("200000000000000000000201"), "5_45x39", "Medium", 30, AmmoTier.Crap, IsCurated: true);
        ResolvedAmmoBox box2Collided = new("CAL_COLLIDED_SIB", new MongoId("100000000000000000000202"), new MongoId("200000000000000000000202"), "5_45x39", "Medium", 30, AmmoTier.Crap, IsCurated: true);
        ResolvedAmmoBox box3FailedTier = new("CAL_FAILED_AP", new MongoId("100000000000000000000203"), new MongoId("200000000000000000000203"), "5_45x39", "Medium", 30, AmmoTier.PenHigh, IsCurated: true);
        ResolvedLooseItem grenade = new("F1_TEST", new MongoId("300000000000000000000201"), LooseItemCategory.Grenades, LooseItemTier.Medium, IsCurated: true);

        StubAmmoCatalogService catalog = new([box1, box2Collided, box3FailedTier], [grenade]);
        ResolvedSettings classic = ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Classic) });

        // 1. Before registration has run: all 3 boxes are included (unit-test pre-registration safety).
        StubRegisteredBoxService preRegService = new(hasRunRegistration: false, []);
        LootWeightCalculator preRegCalc = new(catalog, preRegService);
        WeightedLootPool preRegPool = preRegCalc.ComputePool(classic, partyLevel: null);
        Assert.Equal(3, preRegPool.AmmoBoxes.Length);

        // 2. Once registration has run with only box1 registered (box2 & box3 failed/collided):
        //    Only box1 enters pool, and on Classic it receives the full 5_45x39 budget (10,000.0) without losing
        //    budget to failed sibling box2 or dead PenHigh bucket box3.
        StubRegisteredBoxService partialRegService = new(hasRunRegistration: true, [box1.BoxMongoId]);
        LootWeightCalculator partialRegCalc = new(catalog, partialRegService);
        WeightedLootPool partialPool = partialRegCalc.ComputePool(classic, partyLevel: null);

        WeightedAmmoBoxEntry soleEntry = Assert.Single(partialPool.AmmoBoxes);
        Assert.Equal(box1.BoxMongoId, soleEntry.Box.BoxMongoId);
        Assert.Equal(10_000.0, soleEntry.Weight, precision: 9);
        Assert.Single(partialPool.LooseItems);

        // 3. Direct overload taking IReadOnlyList<ResolvedAmmoBox> remains unaffected by service gate.
        WeightedLootPool directOverloadPool = LootWeightCalculator.ComputePool([box1, box2Collided, box3FailedTier], [grenade], classic, partyLevel: null);
        Assert.Equal(3, directOverloadPool.AmmoBoxes.Length);

        // 4. Total registration failure (HasRunRegistration == true, RegisteredBoxIds empty, e.g. ProfilesLoaded lock):
        //    Zero unregistered boxes leak into WeightedLootPool, while loose items still compute normally.
        StubRegisteredBoxService totalFailService = new(hasRunRegistration: true, []);
        LootWeightCalculator totalFailCalc = new(catalog, totalFailService);
        WeightedLootPool totalFailPool = totalFailCalc.ComputePool(classic, partyLevel: null);

        Assert.Empty(totalFailPool.AmmoBoxes);
        Assert.Single(totalFailPool.LooseItems);
    }

    [Fact]
    public void AmmoCatalogService_Step5SaveSafetyDedupAndSinglePassMagazineScan_PreventDuplicateLooseRegistrationAndPreserveShotgunMagClassification()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        MongoId saveSafetyRoundId = new("d10000000000000000000001");
        MongoId shotgunOnlyRoundId = new("d10000000000000000000002");
        MongoId sharedMagRoundId = new("d10000000000000000000003");
        MongoId shotgunOnlyMagId = new("d10000000000000000000011");
        MongoId sharedHybridMagId = new("d10000000000000000000012");
        MongoId shotgunBaseId = new("5447b6094bdc2dc3278b4567");
        MongoId weaponId = new("d10000000000000000000021");
        MongoId shotgunWeaponId = new("d10000000000000000000022");

        env.TemplateTable.Items[shotgunBaseId] = SptDatabaseLoader.CreateTemplateItem(
            shotgunBaseId,
            parent: BoobsConstants.WeaponBaseclassId,
            type: "Node",
            name: "Shotgun");

        env.AddAmmoTemplate(saveSafetyRoundId, "patron_save_safety_only", "Caliber545x39", 40, 50.0);
        env.AddAmmoTemplate(shotgunOnlyRoundId, "patron_modded_slug", "CaliberModdedSlug", 35, 160.0);
        env.AddAmmoTemplate(sharedMagRoundId, "patron_modded_hybrid", "CaliberModdedHybrid", 35, 65.0);
        env.AddMagazineTemplate(shotgunOnlyMagId, "mag_shotgun_only", [shotgunOnlyRoundId]);
        env.AddMagazineTemplate(sharedHybridMagId, "mag_shared_hybrid", [sharedMagRoundId]);
        env.AddWeaponTemplate(weaponId, "weapon_rifle_mod", "Caliber545x39", chamberAmmoIds: [saveSafetyRoundId], compatibleMagazineIds: [sharedHybridMagId]);
        env.AddWeaponTemplate(shotgunWeaponId, "weapon_shotgun_mod", "Caliber12g", compatibleMagazineIds: [shotgunOnlyMagId, sharedHybridMagId], parentId: shotgunBaseId);

        StubConfigProvider cfgProvider = new(ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = false
        }), RepoRoot);
        AmmoCatalogService catalogSvc = new(cfgProvider, env.TemplateTable, TestLoggerProxy.CreateNoOp<AmmoCatalogService>());

        // Pass 1 (enableAutoDiscovery: false): saveSafetyRoundId enters AllTemplateAmmoBoxes ONLY (not active AmmoBoxes)
        catalogSvc.HydrateOrCatchUp();
        Assert.True(catalogSvc.AllTemplateAmmoBoxesByBulletId.ContainsKey(saveSafetyRoundId));
        Assert.False(catalogSvc.AmmoBoxesByBulletId.ContainsKey(saveSafetyRoundId));

        // Pass 2: another mod mutates saveSafetyRoundId into ThrowWeap and auto-discovery turns on -> Step 5 must skip it via _allTemplateBoxIndexByBulletId
        env.TemplateTable.Items[saveSafetyRoundId].Parent = BoobsConstants.ThrowWeapBaseclassId;
        cfgProvider.Settings = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = true
        });
        catalogSvc.HydrateOrCatchUp();

        Assert.False(catalogSvc.LooseItemsByItemId.ContainsKey(saveSafetyRoundId));
        Assert.Equal(AmmoCategoryType.Shell, catalogSvc.AllTemplateAmmoBoxesByBulletId[shotgunOnlyRoundId].CategoryType);
        Assert.Equal(AmmoCategoryType.Default, catalogSvc.AllTemplateAmmoBoxesByBulletId[sharedMagRoundId].CategoryType);
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private static LootWeightCalculator CreateCalculator(
        IReadOnlyList<ResolvedAmmoBox> boxes,
        IReadOnlyList<ResolvedLooseItem> loose) =>
        new(new StubAmmoCatalogService(boxes, loose));

    private static SptProfile CreateProfile(string username, int level, MemberCategory memberCategory) =>
        new()
        {
            ProfileInfo = new SPTarkov.Server.Core.Models.Eft.Profile.Info
            {
                Username = username
            },
            CharacterData = new Characters
            {
                PmcData = new PmcData
                {
                    Info = new SPTarkov.Server.Core.Models.Eft.Common.Tables.Info
                    {
                        Level = level,
                        MemberCategory = memberCategory,
                        Nickname = username
                    }
                }
            }
        };

    private static Dictionary<string, double> ComputeLegacy0c60c75Weights()
    {
        LegacyConfigRoot legacyCfg = JsonSerializer.Deserialize<LegacyConfigRoot>(
            TestRepoHelper.GitShow(TestRepoHelper.LegacyBaselineCommit, "config.json"))!;
        LegacyTiersRoot legacyAmmoTiers = JsonSerializer.Deserialize<LegacyTiersRoot>(
            TestRepoHelper.GitShow(TestRepoHelper.LegacyBaselineCommit, "db/tiers_ammo_boxes.json"))!;
        LegacyTiersRoot legacyLooseTiers = JsonSerializer.Deserialize<LegacyTiersRoot>(
            TestRepoHelper.GitShow(TestRepoHelper.LegacyBaselineCommit, "db/tiers_loose_items.json"))!;

        List<LegacyTierCategory> allCategories = [.. legacyAmmoTiers.Categories, .. legacyLooseTiers.Categories];
        Dictionary<string, double> itemWeights = new(StringComparer.Ordinal);

        foreach (LegacyTierCategory category in allCategories)
        {
            Dictionary<string, double> multipliers = new(
                legacyCfg.CategoryWeightMultipliers.First(c => c.Type == category.Type).Multipliers);
            foreach (var (tierName, itemsInTier) in category.Tiers)
            {
                if (itemsInTier.Count == 0)
                {
                    multipliers[tierName] = 0.0;
                }
            }

            double sumOfMultipliers = multipliers.Values.Sum();
            double categoryWeightTotal = legacyCfg.CaliberWeightMultipliers[category.Name] * 10000.0;

            foreach (var (tierName, itemsInTier) in category.Tiers)
            {
                if (itemsInTier.Count == 0)
                {
                    continue;
                }

                double tierWeight = (multipliers[tierName] / sumOfMultipliers) * categoryWeightTotal;
                double itemWeight = tierWeight / itemsInTier.Count;
                foreach (string itemName in itemsInTier)
                {
                    itemWeights[itemName] = itemWeight;
                }
            }
        }

        return itemWeights;
    }

    private sealed class StubAmmoCatalogService(
        IReadOnlyList<ResolvedAmmoBox> boxes,
        IReadOnlyList<ResolvedLooseItem> loose) : IAmmoCatalogService
    {
        public CuratedCatalog CuratedCatalog { get; } = CuratedCatalogLoader.LoadEmbeddedDefault();
        public IReadOnlyList<ResolvedAmmoBox> AmmoBoxes { get; } = boxes;
        public IReadOnlyList<ResolvedLooseItem> LooseItems { get; } = loose;
        public FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBoxId { get; } = boxes.ToFrozenDictionary(static b => b.BoxMongoId);
        public FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBulletId { get; } = boxes.ToFrozenDictionary(static b => b.BulletId);
        public FrozenDictionary<MongoId, ResolvedLooseItem> LooseItemsByItemId { get; } = loose.ToFrozenDictionary(static i => i.ItemId);
        public CatalogHydrationDelta HydrateOrCatchUp() => new(0, 0, AmmoBoxes.Count, LooseItems.Count);
        public int RefreshStatsAtPostLoad() => 0;
    }
}
