using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BOOBS.Core;
using BOOBS.Tests.Fixtures;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;

namespace BOOBS.Tests;

public sealed partial class ConfigAndSchemaTests
{
    private static string RepoRoot => TestRepoHelper.RepoRoot;

    // =========================================================================
    // 1. 173/173 LEGACY PARITY & BIJECTION AGAINST 0c60c75 + LIVE SPT_DATA
    // =========================================================================

    [GitCommitFact]
    public void CuratedCatalog_Preserves173LegacyAmmoBoxBijectionAgainst0c60c75()
    {
        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();
        CuratedCatalog diskCatalog = CuratedCatalogLoader.Load(RepoRoot);

        Assert.Equal(BoobsConstants.CurrentCatalogVersion, catalog.CatalogVersion);
        Assert.Equal(186, catalog.AmmoBoxes.Length);
        Assert.Equal(186, diskCatalog.AmmoBoxes.Length);

        Dictionary<string, string> legacyMongoMap = JsonSerializer.Deserialize<Dictionary<string, string>>(
            TestRepoHelper.GitShow(TestRepoHelper.LegacyBaselineCommit, "db/mongo_mappings.json"))!;
        Dictionary<string, List<LegacyAmmoBoxRecord>> legacyBoxesByCal = JsonSerializer.Deserialize<Dictionary<string, List<LegacyAmmoBoxRecord>>>(
            TestRepoHelper.GitShow(TestRepoHelper.LegacyBaselineCommit, "db/ammo_boxes.json"))!;
        LegacyTiersRoot legacyAmmoTiers = JsonSerializer.Deserialize<LegacyTiersRoot>(
            TestRepoHelper.GitShow(TestRepoHelper.LegacyBaselineCommit, "db/tiers_ammo_boxes.json"))!;
        LegacyBoxTypesRoot legacyBoxTypes = JsonSerializer.Deserialize<LegacyBoxTypesRoot>(
            TestRepoHelper.GitShow(TestRepoHelper.LegacyBaselineCommit, "db/box_type_info.json"))!;

        Assert.Equal(173, legacyMongoMap.Count);

        // Verify boxTypes match 0c60c75:db/box_type_info.json 1:1
        Assert.Equal(legacyBoxTypes.Types.Count, catalog.BoxTypes.Count);
        foreach (LegacyBoxTypeRecord legacyBt in legacyBoxTypes.Types)
        {
            Assert.True(catalog.BoxTypes.TryGetValue(legacyBt.Type, out BoxTypeDefinition? actual), $"Missing boxType '{legacyBt.Type}'");
            Assert.Equal(legacyBt.BundlePath, actual.BundlePath);
            Assert.Equal(legacyBt.SizeH, actual.Width);
            Assert.Equal(legacyBt.SizeV, actual.Height);
        }

        // Verify legacy tier mapping (handling the legacy duplicate 5_56x45_M856 cleanly)
        Dictionary<string, (string Caliber, string CategoryType, string Tier)> legacyTierLookup = new(StringComparer.Ordinal);
        foreach (LegacyTierCategory cat in legacyAmmoTiers.Categories)
        {
            foreach (var (tierName, keys) in cat.Tiers)
            {
                if (cat.Type == "Shell" && tierName == "PenVeryHigh")
                {
                    Assert.Empty(keys);
                    continue;
                }

                foreach (string key in keys)
                {
                    legacyTierLookup[key] = (cat.Name, cat.Type, tierName);
                }
            }
        }

        List<(string Caliber, LegacyAmmoBoxRecord Entry)> legacyBoxes = [];
        foreach (var (caliber, entries) in legacyBoxesByCal)
        {
            foreach (LegacyAmmoBoxRecord entry in entries)
            {
                legacyBoxes.Add((caliber, entry));
            }
        }

        Assert.Equal(173, legacyBoxes.Count);

        // Bijection: every legacy triple (BoxId, BulletId, MongoId) matches curated catalog 1:1
        HashSet<string> seenKeys = new(StringComparer.Ordinal);
        HashSet<MongoId> seenBoxIds = [];
        HashSet<MongoId> seenBulletIds = [];

        foreach (var (caliber, legacy) in legacyBoxes)
        {
            Assert.True(legacyMongoMap.TryGetValue(legacy.BoxId, out string? expectedMongoId));
            Assert.True(catalog.AmmoBoxesByKey.TryGetValue(legacy.BoxId, out CuratedAmmoBox? curated), $"Missing curated box '{legacy.BoxId}'");
            Assert.True(diskCatalog.AmmoBoxesByKey.TryGetValue(legacy.BoxId, out CuratedAmmoBox? diskCurated));

            Assert.Equal(legacy.BoxId, curated.Key);
            Assert.Equal(new MongoId(expectedMongoId!), curated.BoxMongoId);
            Assert.Equal(new MongoId(legacy.BulletId), curated.BulletId);
            Assert.Equal(caliber, curated.Caliber);
            Assert.Equal(legacy.BoxType, curated.BoxType);
            Assert.Equal(legacy.BulletCount, curated.BulletCount);

            var (tierCaliber, tierCatType, tierName) = legacyTierLookup[legacy.BoxId];
            Assert.Equal(caliber, tierCaliber);
            string expectedTierName = string.Equals(legacy.BoxId, "5_45x39_BP", StringComparison.Ordinal)
                ? nameof(AmmoTier.PenHigh) // Intentional catalog fix: 5.45x39 BP has 45 pen (above BT's 37 pen).
                : tierName;
            Assert.Equal(expectedTierName, curated.Tier.ToString());
            Assert.Equal(tierCatType == "Shell" ? AmmoCategoryType.Shell : AmmoCategoryType.Default, curated.CategoryType);

            // Reverse lookups & disk == embedded parity
            Assert.Equal(curated, catalog.AmmoBoxesByBoxId[curated.BoxMongoId]);
            Assert.Equal(curated, catalog.AmmoBoxesByBulletId[curated.BulletId]);
            Assert.Equal(curated, diskCurated);

            Assert.True(seenKeys.Add(curated.Key));
            Assert.True(seenBoxIds.Add(curated.BoxMongoId));
            Assert.True(seenBulletIds.Add(curated.BulletId));
        }

        Assert.Equal(173, seenKeys.Count);
        Assert.Equal(173, seenBoxIds.Count);
        Assert.Equal(173, seenBulletIds.Count);

        // Verify the 13 newly curated SPT 5.0 boxes are unique and match DeterministicIdGenerator.ComputeHashId(bulletId) 1:1
        int newSpt50Boxes = 0;
        foreach (CuratedAmmoBox curated in catalog.AmmoBoxes)
        {
            if (seenKeys.Contains(curated.Key))
            {
                continue;
            }

            Assert.Equal(DeterministicIdGenerator.ComputeHashId(curated.BulletId, 0), curated.BoxMongoId);
            Assert.Equal(curated, diskCatalog.AmmoBoxesByKey[curated.Key]);
            Assert.True(seenKeys.Add(curated.Key));
            Assert.True(seenBoxIds.Add(curated.BoxMongoId));
            Assert.True(seenBulletIds.Add(curated.BulletId));
            newSpt50Boxes++;
        }

        Assert.Equal(13, newSpt50Boxes);
        Assert.Equal(186, seenKeys.Count);
        Assert.Equal(186, seenBoxIds.Count);
        Assert.Equal(186, seenBulletIds.Count);
    }

    [GitCommitFact]
    public void ClassicPreset_Matches0c60c75ConfigWeightsAndMultipliers1To1()
    {
        LegacyConfigRoot legacy = JsonSerializer.Deserialize<LegacyConfigRoot>(
            TestRepoHelper.GitShow(TestRepoHelper.LegacyBaselineCommit, "config.json"))!;

        PresetDefinition classic = BoobsConstants.ClassicPreset;
        Assert.False(classic.EnableLevelScaling);
        Assert.False(classic.IncludeLooseAmmoSpawnpoints);
        Assert.Equal(legacy.GlobalSpawnChanceMultiplier, classic.BaseSpawnChanceMultiplier);

        Assert.Equal(28, legacy.CaliberWeightMultipliers.Count);
        Assert.Equal(31, classic.CaliberWeights.Count);
        foreach (var (caliber, weight) in legacy.CaliberWeightMultipliers)
        {
            Assert.True(classic.CaliberWeights.TryGetValue(caliber, out double actual), $"Missing caliber '{caliber}' in ClassicPreset");
            Assert.Equal(weight, actual, precision: 12);
        }

        Assert.Equal(0.80, classic.CaliberWeights["5_8x42"], precision: 12);
        Assert.Equal(0.70, classic.CaliberWeights["308me"], precision: 12);
        Assert.Equal(0.60, classic.CaliberWeights["9_3x64"], precision: 12);

        Dictionary<string, Dictionary<string, double>> legacyCatMults = legacy.CategoryWeightMultipliers
            .ToDictionary(static c => c.Type, static c => c.Multipliers, StringComparer.Ordinal);

        Assert.Equal(legacyCatMults["Default"]["Crap"], classic.TierMultipliers.Default.Crap);
        Assert.Equal(legacyCatMults["Default"]["FleshMedium"], classic.TierMultipliers.Default.FleshMedium);
        Assert.Equal(legacyCatMults["Default"]["FleshHigh"], classic.TierMultipliers.Default.FleshHigh);
        Assert.Equal(legacyCatMults["Default"]["PenMedium"], classic.TierMultipliers.Default.PenMedium);
        Assert.Equal(legacyCatMults["Default"]["PenHigh"], classic.TierMultipliers.Default.PenHigh);
        Assert.Equal(legacyCatMults["Default"]["PenVeryHigh"], classic.TierMultipliers.Default.PenVeryHigh);

        Assert.Equal(legacyCatMults["Shell"]["Crap"], classic.TierMultipliers.Shell.Crap);
        Assert.Equal(legacyCatMults["Shell"]["PenMedium"], classic.TierMultipliers.Shell.PenMedium);
        Assert.Equal(legacyCatMults["Shell"]["FleshMedium"], classic.TierMultipliers.Shell.FleshMedium);
        Assert.Equal(legacyCatMults["Shell"]["FleshHigh"], classic.TierMultipliers.Shell.FleshHigh);
        Assert.Equal(legacyCatMults["Shell"]["PenHigh"], classic.TierMultipliers.Shell.PenHigh);
        Assert.Equal(legacyCatMults["Shell"]["Util"], classic.TierMultipliers.Shell.Util);

        Assert.Equal(legacyCatMults["LooseItem"]["Low"], classic.TierMultipliers.LooseItem.Low);
        Assert.Equal(legacyCatMults["LooseItem"]["Medium"], classic.TierMultipliers.LooseItem.Medium);
        Assert.Equal(legacyCatMults["LooseItem"]["High"], classic.TierMultipliers.LooseItem.High);

        // Default blacklist matches 0c60c75:config.json
        Assert.Equal(legacy.SpawnpointItemBlacklist.Count, BoobsConstants.DefaultSpawnpointItemBlacklist.Count);
        IReadOnlySet<MongoId> blacklist = BoobsConstants.DefaultSpawnpointItemBlacklist;
        foreach (string id in legacy.SpawnpointItemBlacklist)
        {
            Assert.Contains(new MongoId(id), blacklist);
        }
    }

    [Fact]
    public void CuratedCatalog_Includes32LooseItemsWithFixedFlaresV40Rop30WhiteAndM8230()
    {
        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();

        Assert.Equal(32, catalog.LooseItems.Length);
        Assert.Equal(13, catalog.LooseItems.Count(static x => x.Category == LooseItemCategory.Grenades));
        Assert.Equal(7, catalog.LooseItems.Count(static x => x.Category == LooseItemCategory.UGL));
        Assert.Equal(12, catalog.LooseItems.Count(static x => x.Category == LooseItemCategory.Flares));

        Dictionary<string, CuratedLooseItem> byKey = catalog.LooseItems.ToDictionary(static x => x.Key, StringComparer.Ordinal);

        // SPT 4.1 + SPT 5.0 additions
        Assert.Equal(new MongoId("66dae7cbeb28f0f96809f325"), byKey["V40"].ItemId);
        Assert.Equal(LooseItemCategory.Grenades, byKey["V40"].Category);
        Assert.Equal(new MongoId("69f07893e761ac1c200ae15b"), byKey["M8230"].ItemId);
        Assert.Equal(LooseItemCategory.Grenades, byKey["M8230"].Category);
        Assert.Equal(LooseItemTier.Low, byKey["M8230"].Tier);
        Assert.Equal(new MongoId("62178be9d0050232da3485d9"), byKey["ROP-30_WHITE"].ItemId);
        Assert.Equal(LooseItemCategory.Flares, byKey["ROP-30_WHITE"].Category);

        // 3 fixed playable weapon_rsp30_* IDs replacing unfireable patron_rsp_* IDs
        Assert.Equal(new MongoId("66d98233302686954b0c6f81"), byKey["RSP-30_BLUE"].ItemId);
        Assert.Equal(new MongoId("66d9f1abb16d9aacf5068468"), byKey["RSP-30_YELLOW_SPECIAL"].ItemId);
        Assert.Equal(new MongoId("675ea3d6312c0a5c4e04e317"), byKey["RSP-30_FIREWORK"].ItemId);

        // Confirm none of the 3 unfireable patron_rsp_* IDs remain
        string[] unfireableIds =
        [
            "66d97834d2985e11480d5c1e",
            "66d9f3047b82b9a9aa055d81",
            "675ea4891b2579e8fe0250aa"
        ];
        foreach (string badId in unfireableIds)
        {
            Assert.False(catalog.LooseItemsByItemId.ContainsKey(new MongoId(badId)));
        }

        // All 28 boxed EFT caliber aliases present
        Assert.Equal(28, catalog.CaliberAliases.Count);
        Assert.Equal("5_45x39", catalog.CaliberAliases["Caliber545x39"]);
        Assert.Equal("5_8x42", catalog.CaliberAliases["Caliber58x42"]);
        Assert.Equal("308me", catalog.CaliberAliases["Caliber784x49"]);
        Assert.Equal("9_3x64", catalog.CaliberAliases["Caliber93x64"]);
        Assert.Equal("45", catalog.CaliberAliases["Caliber1143x23ACP"]);
        Assert.Equal("338lapua", catalog.CaliberAliases["Caliber86x70"]);
        Assert.Equal("50bmg", catalog.CaliberAliases["Caliber127x99"]);
        Assert.Equal("Disk", catalog.CaliberAliases["Caliber20x1mm"]);
        Assert.Equal("357", catalog.CaliberAliases["Caliber9x33R"]);
        Assert.Equal("50ae", catalog.CaliberAliases["Caliber127x33"]);
        Assert.Equal("300blk", catalog.CaliberAliases["Caliber762x35"]);
    }

    [SptDataFact]
    public void LiveSptData_ContainsAll186BulletIdsAnd32CuratedLooseItemIdsWithZeroBoxIdCollisions()
    {
        string sptDataPath = Environment.GetEnvironmentVariable("SPT_DATA_PATH")!;
        string itemsPath = Path.Combine(sptDataPath, "database", "templates", "items.json");
        Assert.True(File.Exists(itemsPath), $"SPT_DATA_PATH was set but '{itemsPath}' does not exist.");

        using JsonDocument itemsDoc = JsonDocument.Parse(File.ReadAllText(itemsPath, Encoding.UTF8));
        JsonElement root = itemsDoc.RootElement;
        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();

        foreach (CuratedAmmoBox box in catalog.AmmoBoxes)
        {
            Assert.True(
                root.TryGetProperty(box.BulletId.ToString(), out JsonElement bullet),
                $"Curated bullet '{box.Key}' ({box.BulletId}) missing from live SPT 5.0 items.json");
            Assert.Equal(BoobsConstants.AmmoBaseclassId.ToString(), bullet.GetProperty("_parent").GetString());
            Assert.False(
                root.TryGetProperty(box.BoxMongoId.ToString(), out _),
                $"Curated boxMongoId '{box.BoxMongoId}' for '{box.Key}' collided with existing vanilla template in live SPT 5.0 items.json");
        }

        foreach (CuratedLooseItem item in catalog.LooseItems)
        {
            Assert.True(
                root.TryGetProperty(item.ItemId.ToString(), out JsonElement looseEl),
                $"Curated loose item '{item.Key}' ({item.ItemId}) missing from live SPT 5.0 items.json");
            string itemName = looseEl.GetProperty("_name").GetString() ?? string.Empty;
            Assert.False(
                itemName.StartsWith("patron_rsp_", StringComparison.OrdinalIgnoreCase),
                $"Loose item '{item.Key}' must not point to unfireable '{itemName}'");
        }
    }

    // =========================================================================
    // 2. DRAFT 2020-12 & ECMA-262 SCHEMA STRICTNESS (VIA PWSH TEST-JSON)
    // =========================================================================

    [Fact]
    public void Schemas_ValidateRepoConfigAndCatalogWithPwshTestJson()
    {
        string configSchema = Path.Combine(RepoRoot, "schemas", "config.schema.json");
        string catalogSchema = Path.Combine(RepoRoot, "schemas", "ammo_catalog.schema.json");
        string configJson = StripJsoncToJson(File.ReadAllText(Path.Combine(RepoRoot, "config.jsonc"), Encoding.UTF8));
        string catalogJson = StripJsoncToJson(File.ReadAllText(Path.Combine(RepoRoot, "data", "ammo_catalog.jsonc"), Encoding.UTF8));

        Assert.True(RunPwshTestJson(configJson, configSchema), "config.jsonc failed Draft 2020-12 schema validation.");
        Assert.True(RunPwshTestJson(catalogJson, catalogSchema), "data/ammo_catalog.jsonc failed Draft 2020-12 schema validation.");
    }

    [Fact]
    public void Schemas_EnforceStrictAdditionalPropertiesAndDomainConstraints()
    {
        string configSchema = Path.Combine(RepoRoot, "schemas", "config.schema.json");
        string catalogSchema = Path.Combine(RepoRoot, "schemas", "ammo_catalog.schema.json");

        // Negative config cases
        Assert.False(RunPwshTestJson("""{"configVersion":1,"enabled":true,"preset":"Balanced","typoKey":123}""", configSchema));
        Assert.False(RunPwshTestJson("""{"configVersion":2,"enabled":true,"preset":"Balanced"}""", configSchema));
        Assert.False(RunPwshTestJson("""{"configVersion":1,"enabled":true,"preset":"UltraHard"}""", configSchema));
        Assert.False(RunPwshTestJson("""{"configVersion":1,"enabled":true,"preset":"Balanced","spawnChanceMultiplier":-0.1}""", configSchema));
        Assert.False(RunPwshTestJson("""{"configVersion":1,"enabled":true,"preset":"Balanced","excludedItems":["not-a-mongoid"]}""", configSchema));
        Assert.False(RunPwshTestJson("""{"configVersion":1,"enabled":true,"preset":"Balanced","mapMultipliers":{"   ":1.0}}""", configSchema));
        Assert.False(RunPwshTestJson("""{"configVersion":1,"enabled":true,"preset":"Custom","custom":{"tierMultipliers":{"shell":{"PenVeryHigh":0.1}}}}""", configSchema));

        // Positive user-style null clearing passes schema when required fields present
        Assert.True(RunPwshTestJson(
            """{"configVersion":1,"enabled":true,"preset":"Balanced","mapMultipliers":{"customs":null},"caliberMultipliers":{"5_56x45":null},"itemMultipliers":{"56dff3afd2720bba668b4567":null}}""",
            configSchema));

        // Negative catalog cases: Shell + PenVeryHigh and Medium + Util must be rejected
        JsonObject validCat = JsonNode.Parse(
            StripJsoncToJson(File.ReadAllText(Path.Combine(RepoRoot, "data", "ammo_catalog.jsonc"), Encoding.UTF8)))!.AsObject();

        JsonObject badShell = validCat.DeepClone().AsObject();
        badShell["ammoBoxes"]!.AsArray()[0] = JsonNode.Parse(
            """{"key":"bad_shell","boxMongoId":"6761ec4be75d0da748000001","bulletId":"5c0d591486f7744c505b416f","caliber":"12x70","boxType":"Shell","bulletCount":10,"tier":"PenVeryHigh"}""");
        Assert.False(RunPwshTestJson(badShell.ToJsonString(), catalogSchema));

        JsonObject badDefault = validCat.DeepClone().AsObject();
        badDefault["ammoBoxes"]!.AsArray()[0] = JsonNode.Parse(
            """{"key":"bad_def","boxMongoId":"6761ec4be75d0da748000001","bulletId":"5e81f423763d9f754677bf2e","caliber":"45","boxType":"Small","bulletCount":10,"tier":"Util"}""");
        Assert.False(RunPwshTestJson(badDefault.ToJsonString(), catalogSchema));

        JsonObject extraProp = validCat.DeepClone().AsObject();
        extraProp["unexpectedField"] = true;
        Assert.False(RunPwshTestJson(extraProp.ToJsonString(), catalogSchema));
    }

    [Fact]
    public void Schemas_UseOnlyEcma262PortableRegexPatternsAndDraft202012()
    {
        string[] schemaPaths =
        [
            Path.Combine(RepoRoot, "schemas", "config.schema.json"),
            Path.Combine(RepoRoot, "schemas", "config.user.schema.json"),
            Path.Combine(RepoRoot, "schemas", "ammo_catalog.schema.json")
        ];

        string[] nonEcmaTokens = ["(?i)", "(?m)", "(?s)", "(?x)", "(?P<", "\\A", "\\Z", "\\z", "++", "*+"];

        foreach (string path in schemaPaths)
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            Assert.Equal("https://json-schema.org/draft/2020-12/schema", doc.RootElement.GetProperty("$schema").GetString());

            List<string> patterns = [];
            CollectPatterns(doc.RootElement, patterns);
            Assert.NotEmpty(patterns);

            foreach (string pattern in patterns)
            {
                foreach (string forbidden in nonEcmaTokens)
                {
                    Assert.DoesNotContain(forbidden, pattern, StringComparison.Ordinal);
                }

                // Confirm valid regex compilation
                Regex compiled = new(pattern, RegexOptions.ECMAScript);
                Assert.NotNull(compiled);
            }
        }
    }

    // =========================================================================
    // 3. EMBEDDED RESOURCES, CONSTANTS & LIFECYCLE PRIORITIES
    // =========================================================================

    [Fact]
    public void ConstantsAndEmbeddedResources_MatchV4Contract()
    {
        Assert.Equal(499_950, BoobsConstants.EarlyLoadPriority);
        Assert.Equal(599_990, BoobsConstants.PreSaveCatchupPriority);
        Assert.Equal(1_100_000, BoobsConstants.LateLoadPriority);
        Assert.Equal(0, BoobsConstants.SessionRouterPriority);
        Assert.Equal("com.jehree.boobs:ammobox:v1:", BoobsConstants.DeterministicIdNamespace);
        Assert.Equal(OnLoadOrder.HandbookCallbacks - 50, BoobsConstants.EarlyLoadPriority);
        Assert.Equal(OnLoadOrder.SaveCallbacks - 10, BoobsConstants.PreSaveCatchupPriority);
        Assert.Equal(OnLoadOrder.PostLoad + 100_000, BoobsConstants.LateLoadPriority);

        string embeddedConfig = ConfigLoader.ReadEmbeddedDefaultConfig();
        string repoConfig = File.ReadAllText(Path.Combine(RepoRoot, "config.jsonc"), Encoding.UTF8);
        Assert.Equal(NormalizeLineEndings(repoConfig), NormalizeLineEndings(embeddedConfig));

        string embeddedCatalog = ConfigLoader.ReadEmbeddedText(BoobsConstants.EmbeddedDefaultCatalogResourceName);
        string repoCatalog = File.ReadAllText(Path.Combine(RepoRoot, "data", "ammo_catalog.jsonc"), Encoding.UTF8);
        Assert.Equal(NormalizeLineEndings(repoCatalog), NormalizeLineEndings(embeddedCatalog));
    }

    // =========================================================================
    // 4. CONFIGLOADER: WRITE-ONCE NO-BOM, FAULT TOLERANCE, DOM MERGE & NULL CLEARING
    // =========================================================================

    [Fact]
    public void ConfigLoader_WritesUtf8NoBomWhenMissingAndLeavesExistingUntouched()
    {
        using TempDir dir = new();
        var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();

        ResolvedSettings resolved = ConfigLoader.Load(dir.Path, logger);

        string configPath = Path.Combine(dir.Path, "config.jsonc");
        Assert.True(File.Exists(configPath));
        byte[] rawBytes = File.ReadAllBytes(configPath);
        Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF, "config.jsonc must be UTF-8 without BOM.");

        string userConfigPath = Path.Combine(dir.Path, "config.user.jsonc");
        Assert.True(File.Exists(userConfigPath), "config.user.jsonc starter template should be written on first boot.");
        byte[] userRawBytes = File.ReadAllBytes(userConfigPath);
        Assert.False(userRawBytes.Length >= 3 && userRawBytes[0] == 0xEF && userRawBytes[1] == 0xBB && userRawBytes[2] == 0xBF, "config.user.jsonc must be UTF-8 without BOM.");
        string userTemplateText = File.ReadAllText(userConfigPath, Encoding.UTF8);
        Assert.Contains("\"preset\": \"Hardcore\"", userTemplateText, StringComparison.Ordinal);

        Assert.True(resolved.Enabled);
        Assert.Equal(PresetName.Balanced, resolved.Preset);
        Assert.DoesNotContain(recorder.Entries, static e => e.Level == "Warning");
        Assert.DoesNotContain(recorder.Entries, static e => e.Message.Contains("Applied user overrides", StringComparison.Ordinal));

        // Second boot with untouched starter template remains silent and leaves the template untouched.
        var (logger2, recorder2) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ResolvedSettings secondLoad = ConfigLoader.Load(dir.Path, logger2);
        Assert.Equal(PresetName.Balanced, secondLoad.Preset);
        Assert.Equal(userTemplateText, File.ReadAllText(userConfigPath, Encoding.UTF8));
        Assert.DoesNotContain(recorder2.Entries, static e => e.Level == "Warning");
        Assert.DoesNotContain(recorder2.Entries, static e => e.Message.Contains("Applied user overrides", StringComparison.Ordinal));
    }

    [Fact]
    public void ConfigLoader_MalformedOrWrongVersionBaseConfig_LeavesFileUntouchedAndFallsBack()
    {
        using TempDir dir1 = new();
        string badJsonPath = Path.Combine(dir1.Path, "config.jsonc");
        const string malformed = "{ \"configVersion\": 1, \"enabled\": tru ";
        File.WriteAllText(badJsonPath, malformed, new UTF8Encoding(false));

        var (logger1, rec1) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ResolvedSettings s1 = ConfigLoader.Load(dir1.Path, logger1);

        Assert.Equal(malformed, File.ReadAllText(badJsonPath, Encoding.UTF8));
        Assert.Equal(PresetName.Balanced, s1.Preset);
        Assert.Contains(rec1.Entries, static e => e.Level == "Warning" && e.Message.Contains("Malformed", StringComparison.OrdinalIgnoreCase));

        using TempDir dir2 = new();
        string wrongVerPath = Path.Combine(dir2.Path, "config.jsonc");
        const string wrongVer = """{ "configVersion": 99, "enabled": false, "preset": "Hardcore" }""";
        File.WriteAllText(wrongVerPath, wrongVer, new UTF8Encoding(false));

        var (logger2, rec2) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ResolvedSettings s2 = ConfigLoader.Load(dir2.Path, logger2);

        Assert.Equal(wrongVer, File.ReadAllText(wrongVerPath, Encoding.UTF8));
        Assert.True(s2.Enabled);
        Assert.Equal(PresetName.Balanced, s2.Preset);
        Assert.Contains(rec2.Entries, static e => e.Level == "Warning" && e.Message.Contains("configVersion", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ConfigLoader_UserOverrides_DeepMergeCaseInsensitiveAndNullClearing()
    {
        using TempDir dir = new();
        string bulletA = "56dff3afd2720bba668b4567";
        string bulletB = "54527a984bdc2d4e668b4567";

        File.WriteAllText(
            Path.Combine(dir.Path, "config.jsonc"),
            $$"""
            {
              "configVersion": 1,
              "enabled": true,
              "preset": "Custom",
              "spawnChanceMultiplier": 1.0,
              "mapMultipliers": {
                "customs": 1.5,
                "streets": 2.0,
                "reserve": 1.25
              },
              "caliberMultipliers": {
                "5_56x45": 1.4,
                "9x19": 0.8
              },
              "itemMultipliers": {
                "{{bulletA}}": 3.0,
                "{{bulletB}}": 2.0
              },
              "custom": {
                "baseSpawnChanceMultiplier": 1.1,
                "levelCurve": {
                  "minLevel": 1,
                  "fullLevel": 24,
                  "maxLevel": 42,
                  "highTierAtMax": 1.35
                },
                "caliberWeights": {
                  "5_56x45": 2.5,
                  "customModCal": 0.9
                },
                "tierMultipliers": {
                  "default": {
                    "Crap": 1.0,
                    "PenVeryHigh": 0.15
                  }
                }
              }
            }
            """,
            new UTF8Encoding(false));

        File.WriteAllText(
            Path.Combine(dir.Path, "config.user.jsonc"),
            $$"""
            {
              // Case-insensitive override + null clearing + partial nested object merge
              "spawnChanceMultiplier": 1.75,
              "mapMultipliers": {
                "CUSTOMS": 2.25,
                " streets ": null,
                "labs": 1.8
              },
              "caliberMultipliers": {
                "5_56X45": null,
                "9X19": 1.2
              },
              "itemMultipliers": {
                "{{bulletA.ToUpperInvariant()}}": null,
                "{{bulletB.ToUpperInvariant()}}": 4.5
              },
              "custom": {
                "levelCurve": {
                  "maxLevel": 50
                },
                "caliberWeights": {
                  "5_56X45": null,
                  "CUSTOMMODCAL": null,
                  "7_62X51": 1.6
                },
                "tierMultipliers": {
                  "default": {
                    "PenVeryHigh": 0.25
                  }
                }
              }
            }
            """,
            new UTF8Encoding(false));

        var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ResolvedSettings resolved = ConfigLoader.Load(dir.Path, logger);

        Assert.Equal(PresetName.Custom, resolved.Preset);
        Assert.Equal(1.75, resolved.SpawnChanceMultiplier);

        // mapMultipliers: CUSTOMS updated, streets cleared via null, reserve preserved, labs added
        Assert.Equal(2.25, resolved.MapMultipliers["customs"]);
        Assert.False(resolved.MapMultipliers.ContainsKey("streets"));
        Assert.Equal(1.25, resolved.MapMultipliers["reserve"]);
        Assert.Equal(1.8, resolved.MapMultipliers["labs"]);

        // caliberMultipliers: 5_56x45 cleared, 9x19 updated
        Assert.False(resolved.CaliberMultipliers.ContainsKey("5_56x45"));
        Assert.Equal(1.2, resolved.CaliberMultipliers["9x19"]);

        // itemMultipliers: bulletA cleared, bulletB updated case-insensitively
        Assert.False(resolved.ItemMultipliers.ContainsKey(new MongoId(bulletA)));
        Assert.Equal(4.5, resolved.ItemMultipliers[new MongoId(bulletB)]);

        // Nested custom merge preserved sibling fields while updating targeted ones
        Assert.Equal(1.1, resolved.BaseSpawnChanceMultiplier);
        Assert.Equal(1, resolved.LevelCurve.MinLevel);
        Assert.Equal(24, resolved.LevelCurve.FullLevel);
        Assert.Equal(50, resolved.LevelCurve.MaxLevel);
        Assert.Equal(1.35, resolved.LevelCurve.HighTierAtMax);
        Assert.Equal(1.0, resolved.TierMultipliers.Default.Crap);
        Assert.Equal(0.25, resolved.TierMultipliers.Default.PenVeryHigh);

        // caliberWeights null-clearing reverted 5_56x45 to Balanced default (1.0), removed customModCal, and set 7_62x51
        Assert.Equal(1.0, resolved.CaliberWeights["5_56x45"]);
        Assert.False(resolved.CaliberWeights.ContainsKey("customModCal"));
        Assert.Equal(1.6, resolved.CaliberWeights["7_62x51"]);

        Assert.DoesNotContain(recorder.Entries, static e => e.Level == "Warning");
    }

    [Fact]
    public void ConfigLoader_UserOverrides_WholeDictionaryNullClearsAllBaseEntries()
    {
        using TempDir dir = new();
        File.WriteAllText(
            Path.Combine(dir.Path, "config.jsonc"),
            """
            {
              "configVersion": 1,
              "enabled": true,
              "preset": "Balanced",
              "mapMultipliers": { "customs": 2.0, "woods": 1.5 }
            }
            """,
            new UTF8Encoding(false));
        File.WriteAllText(
            Path.Combine(dir.Path, "config.user.jsonc"),
            """{ "mapMultipliers": null }""",
            new UTF8Encoding(false));

        ResolvedSettings resolved = ConfigLoader.Load(dir.Path);
        Assert.Empty(resolved.MapMultipliers);
    }

    [Theory]
    [InlineData("{ broken json")]
    [InlineData("[1, 2, 3]")]
    [InlineData("""{"configVersion": 2, "preset": "Hardcore"}""")]
    [InlineData("""{"configVersion": "1", "preset": "Hardcore"}""")]
    [InlineData("""{"configVersion": null, "preset": "Hardcore"}""")]
    [InlineData("""{"enabled": "not-a-bool"}""")]
    [InlineData("""{"spawnChanceMultiplier": null}""")]
    [InlineData("""{"preset": null}""")]
    [InlineData("""{"preset": 123}""")]
    public void ConfigLoader_InvalidUserConfig_LeavesBothFilesUntouchedAndFallsBackToBase(string badUserContent)
    {
        using TempDir dir = new();
        string basePath = Path.Combine(dir.Path, "config.jsonc");
        string userPath = Path.Combine(dir.Path, "config.user.jsonc");
        const string baseContent = """{"configVersion": 1, "enabled": true, "preset": "Classic", "spawnChanceMultiplier": 1.5}""";

        File.WriteAllText(basePath, baseContent, new UTF8Encoding(false));
        File.WriteAllText(userPath, badUserContent, new UTF8Encoding(false));

        var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ResolvedSettings resolved = ConfigLoader.Load(dir.Path, logger);

        Assert.Equal(baseContent, File.ReadAllText(basePath, Encoding.UTF8));
        Assert.Equal(badUserContent, File.ReadAllText(userPath, Encoding.UTF8));
        Assert.Equal(PresetName.Classic, resolved.Preset);
        Assert.Equal(1.5, resolved.SpawnChanceMultiplier);
        Assert.Contains(recorder.Entries, static e => e.Level == "Warning");
    }

    [Fact]
    public void ConfigLoader_UnknownExtensionKeys_LogsWarningsAtAllNestedLevels()
    {
        using TempDir dir = new();
        File.WriteAllText(
            Path.Combine(dir.Path, "config.jsonc"),
            """
            {
              "configVersion": 1,
              "enabled": true,
              "preset": "Custom",
              "rootTypo": 1,
              "custom": {
                "customTypo": 2,
                "levelCurve": { "curveTypo": 3 },
                "tierMultipliers": {
                  "tierBlockTypo": 4,
                  "default": { "defTypo": 5 },
                  "shell": { "PenVeryHigh": 0.1 },
                  "looseItem": { "looseTypo": 6 }
                }
              }
            }
            """,
            new UTF8Encoding(false));

        var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        _ = ConfigLoader.Load(dir.Path, logger);

        List<string> warnings = [.. recorder.Entries.Where(static e => e.Level == "Warning").Select(static e => e.Message)];
        Assert.Contains(warnings, static m => m.Contains("rootTypo", StringComparison.Ordinal));
        Assert.Contains(warnings, static m => m.Contains("customTypo", StringComparison.Ordinal));
        Assert.Contains(warnings, static m => m.Contains("curveTypo", StringComparison.Ordinal));
        Assert.Contains(warnings, static m => m.Contains("tierBlockTypo", StringComparison.Ordinal));
        Assert.Contains(warnings, static m => m.Contains("defTypo", StringComparison.Ordinal));
        Assert.Contains(warnings, static m => m.Contains("PenVeryHigh", StringComparison.Ordinal));
        Assert.Contains(warnings, static m => m.Contains("looseTypo", StringComparison.Ordinal));
    }

    // =========================================================================
    // 5. ALL 5 PRESETS, SECTION 3 PRECEDENCE & SANITIZATION / CONFLICTS
    // =========================================================================

    [Theory]
    [InlineData("Classic", PresetName.Classic, 1.0, false, 0.10)]
    [InlineData("hardcore", PresetName.Hardcore, 0.75, true, 0.04)]
    [InlineData("BALANCED", PresetName.Balanced, 1.0, true, 0.08)]
    [InlineData("Abundant", PresetName.Abundant, 1.40, true, 0.18)]
    [InlineData("Custom", PresetName.Custom, 1.0, true, 0.08)]
    public void ConfigLoader_ResolvesAllFivePresetsCorrectly(
        string rawPreset,
        PresetName expectedPreset,
        double expectedBaseSpawn,
        bool expectedLevelScaling,
        double expectedPenVeryHigh)
    {
        var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        BoobsConfig raw = new() { ConfigVersion = 1, Preset = rawPreset };

        ResolvedSettings resolved = ConfigLoader.Resolve(raw, logger);

        Assert.Equal(expectedPreset, resolved.Preset);
        Assert.Equal(expectedBaseSpawn, resolved.BaseSpawnChanceMultiplier);
        Assert.Equal(expectedLevelScaling, resolved.EnableLevelScaling);
        Assert.Equal(expectedPenVeryHigh, resolved.TierMultipliers.Default.PenVeryHigh);
        Assert.DoesNotContain(recorder.Entries, static e => e.Level == "Warning");
    }

    [Fact]
    public void ConfigLoader_UnknownPresetFallsBackToBalancedAndLogsWarning()
    {
        var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ResolvedSettings resolved = ConfigLoader.Resolve(new BoobsConfig { ConfigVersion = 1, Preset = "NonExistent" }, logger);

        Assert.Equal(PresetName.Balanced, resolved.Preset);
        Assert.Contains(recorder.Entries, static e => e.Level == "Warning" && e.Message.Contains("Unknown preset", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ConfigLoader_Section3OverridesCustomAndLogsWarning()
    {
        var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        BoobsConfig raw = new()
        {
            ConfigVersion = 1,
            Preset = "Custom",
            EnableLevelScaling = false,
            IncludeLooseAmmoSpawnpoints = true,
            Custom = new CustomPresetConfig
            {
                EnableLevelScaling = true,
                IncludeLooseAmmoSpawnpoints = false
            }
        };

        ResolvedSettings resolved = ConfigLoader.Resolve(raw, logger);

        Assert.False(resolved.EnableLevelScaling);
        Assert.True(resolved.IncludeLooseAmmoSpawnpoints);
        Assert.Contains(recorder.Entries, static e => e.Level == "Warning" && e.Message.Contains("Section 3", StringComparison.Ordinal));
    }

    [Fact]
    public void ConfigLoader_SanitizesClampsConflictsAndEmptyBlacklist()
    {
        string idExcl = "56dff3afd2720bba668b4567";
        string idZero = "54527a984bdc2d4e668b4567";
        string idHigh = "560d5e524bdc2d25448b4571";

        var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        BoobsConfig raw = new()
        {
            ConfigVersion = 1,
            Preset = "Custom",
            SpawnChanceMultiplier = -2.0,
            ExcludedItems = [idExcl, "bad-id", null, idExcl],
            IncludedItems = [idExcl, idZero],
            ItemMultipliers = new Dictionary<string, double?>
            {
                [idExcl] = 5.0,
                [idZero] = 0.0,
                [idHigh] = 5000.0,
                ["malformed"] = 2.0
            },
            SpawnpointItemBlacklist = [],
            Custom = new CustomPresetConfig
            {
                LevelCurve = new LevelCurveDto
                {
                    MinLevel = 0,
                    FullLevel = -5,
                    MaxLevel = 0,
                    PenHighAtMin = double.NaN
                }
            }
        };

        ResolvedSettings resolved = ConfigLoader.Resolve(raw, logger);

        Assert.Equal(0.0, resolved.SpawnChanceMultiplier);
        Assert.True(resolved.IsItemExcluded(new MongoId(idExcl)));
        Assert.True(resolved.IsItemExcluded(new MongoId(idZero)));
        Assert.Equal(0.0, resolved.GetItemMultiplier(new MongoId(idExcl)));
        Assert.Equal(0.0, resolved.GetItemMultiplier(new MongoId(idZero)));
        Assert.Equal(BoobsConstants.MaxPerItemMultiplier, resolved.GetItemMultiplier(new MongoId(idHigh)));
        Assert.Empty(resolved.IncludedItems);
        Assert.Empty(resolved.SpawnpointItemBlacklist);
        Assert.Equal(1, resolved.LevelCurve.MinLevel);
        Assert.Equal(1, resolved.LevelCurve.FullLevel);
        Assert.Equal(1, resolved.LevelCurve.MaxLevel);
        Assert.Equal(BoobsConstants.BalancedPreset.LevelCurve.PenHighAtMin, resolved.LevelCurve.PenHighAtMin);
        Assert.True(recorder.Entries.Count(static e => e.Level == "Warning") >= 6);
    }

    [Fact]
    public void CuratedCatalogLoader_MalformedDiskCatalogFallsBackToEmbeddedWithoutTouchingDisk()
    {
        using TempDir dir = new();
        string dataDir = Path.Combine(dir.Path, "data");
        Directory.CreateDirectory(dataDir);
        string diskPath = Path.Combine(dataDir, "ammo_catalog.jsonc");
        const string broken = """{"catalogVersion": 999, "ammoBoxes": []}""";
        File.WriteAllText(diskPath, broken, new UTF8Encoding(false));

        List<string> warnings = [];
        CuratedCatalog loaded = CuratedCatalogLoader.Load(dir.Path, warnings.Add);

        Assert.Equal(broken, File.ReadAllText(diskPath, Encoding.UTF8));
        Assert.Equal(186, loaded.AmmoBoxes.Length);
        Assert.Equal(32, loaded.LooseItems.Length);
        Assert.Single(warnings);
    }

    [Theory]
    [InlineData("ammoBoxes", "tier", "99")]
    [InlineData("ammoBoxes", "tier", "0")]
    [InlineData("ammoBoxes", "tier", "-1")]
    [InlineData("looseItems", "category", "42")]
    [InlineData("looseItems", "category", "0")]
    [InlineData("looseItems", "tier", "99")]
    [InlineData("looseItems", "tier", "0")]
    public void CuratedCatalogLoader_RejectsNumericEnumStringsAndFallsBackToEmbedded(
        string arrayName,
        string propertyName,
        string numericValue)
    {
        JsonObject doc = JsonNode.Parse(
            StripJsoncToJson(ConfigLoader.ReadEmbeddedText(BoobsConstants.EmbeddedDefaultCatalogResourceName)))!.AsObject();
        doc[arrayName]!.AsArray()[0]!.AsObject()[propertyName] = numericValue;
        string tampered = doc.ToJsonString();

        Assert.Throws<InvalidDataException>(() => CuratedCatalogLoader.ParseAndValidate(tampered, "tampered.jsonc"));

        using TempDir dir = new();
        string dataDir = Path.Combine(dir.Path, "data");
        Directory.CreateDirectory(dataDir);
        string diskPath = Path.Combine(dataDir, "ammo_catalog.jsonc");
        File.WriteAllText(diskPath, tampered, new UTF8Encoding(false));

        List<string> warnings = [];
        CuratedCatalog loaded = CuratedCatalogLoader.Load(dir.Path, warnings.Add);

        Assert.Equal(tampered, File.ReadAllText(diskPath, Encoding.UTF8));
        Assert.Equal(186, loaded.AmmoBoxes.Length);
        Assert.Equal(32, loaded.LooseItems.Length);
        Assert.Single(warnings);
    }

    // =========================================================================
    // 6. REGRESSION TESTS (BLACKLIST UNION/NULL, PROVENANCE, ERGONOMICS, RELEASE GATE)
    // =========================================================================

    [Fact]
    public void ConfigLoader_UserOverrides_UnionMergesSpawnpointBlacklistCaseInsensitively_AndExplicitNullClears()
    {
        string extraA = "aaaaaaaaaaaaaaaaaaaaaaaa";
        string extraB = "bbbbbbbbbbbbbbbbbbbbbbbb";

        // 1. Extending spawnpointItemBlacklist in config.user.jsonc unions with the 4 built-in protections
        //    and deduplicates case-insensitively without spurious duplicate warnings.
        using (TempDir dirUnion = new())
        {
            _ = ConfigLoader.Load(dirUnion.Path); // writes default config.jsonc (with 4 defaults)
            File.WriteAllText(
                Path.Combine(dirUnion.Path, "config.user.jsonc"),
                $$"""
                {
                  "spawnpointItemBlacklist": [
                    "{{BoobsConstants.KeycardBaseclassId.ToString().ToUpperInvariant()}}",
                    "  {{BoobsConstants.KeyMechanicalBaseclassId}}  ",
                    "{{extraA}}",
                    "{{extraA.ToUpperInvariant()}}"
                  ]
                }
                """,
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            ResolvedSettings unionResolved = ConfigLoader.Load(dirUnion.Path, logger);

            Assert.Equal(5, unionResolved.SpawnpointItemBlacklist.Count);
            foreach (MongoId defaultId in BoobsConstants.DefaultSpawnpointItemBlacklist)
            {
                Assert.Contains(defaultId, (IReadOnlySet<MongoId>)unionResolved.SpawnpointItemBlacklist);
            }
            Assert.Contains(new MongoId(extraA), (IReadOnlySet<MongoId>)unionResolved.SpawnpointItemBlacklist);
            Assert.DoesNotContain(recorder.Entries, static e => e.Level == "Warning");
        }

        // 2. Empty array in config.user.jsonc keeps the 4 base protections intact.
        using (TempDir dirEmptyArr = new())
        {
            _ = ConfigLoader.Load(dirEmptyArr.Path);
            File.WriteAllText(
                Path.Combine(dirEmptyArr.Path, "config.user.jsonc"),
                """{ "spawnpointItemBlacklist": [] }""",
                new UTF8Encoding(false));

            ResolvedSettings emptyArrResolved = ConfigLoader.Load(dirEmptyArr.Path);
            Assert.Equal(4, emptyArrResolved.SpawnpointItemBlacklist.Count);
            Assert.Equal(BoobsConstants.DefaultSpawnpointItemBlacklist, emptyArrResolved.SpawnpointItemBlacklist);
        }

        // 3. Minimal base config omitting spawnpointItemBlacklist + user array still unions onto the 4 built-in defaults.
        using (TempDir dirOmittedBase = new())
        {
            File.WriteAllText(
                Path.Combine(dirOmittedBase.Path, "config.jsonc"),
                """{ "configVersion": 1, "enabled": true, "preset": "Balanced" }""",
                new UTF8Encoding(false));
            File.WriteAllText(
                Path.Combine(dirOmittedBase.Path, "config.user.jsonc"),
                $$"""{ "spawnpointItemBlacklist": ["{{extraB}}"] }""",
                new UTF8Encoding(false));

            ResolvedSettings omittedBaseResolved = ConfigLoader.Load(dirOmittedBase.Path);
            Assert.Equal(5, omittedBaseResolved.SpawnpointItemBlacklist.Count);
            Assert.Contains(BoobsConstants.KeycardBaseclassId, (IReadOnlySet<MongoId>)omittedBaseResolved.SpawnpointItemBlacklist);
            Assert.Contains(new MongoId(extraB), (IReadOnlySet<MongoId>)omittedBaseResolved.SpawnpointItemBlacklist);
        }

        // 4. Setting "spawnpointItemBlacklist": null in config.user.jsonc clears it explicitly to empty!
        using (TempDir dirNullClear = new())
        {
            _ = ConfigLoader.Load(dirNullClear.Path);
            File.WriteAllText(
                Path.Combine(dirNullClear.Path, "config.user.jsonc"),
                """{ "spawnpointItemBlacklist": null }""",
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            ResolvedSettings nullCleared = ConfigLoader.Load(dirNullClear.Path, logger);

            Assert.Empty(nullCleared.SpawnpointItemBlacklist);
            Assert.DoesNotContain(recorder.Entries, static e => e.Level == "Warning");
        }

        // 5. Invalid non-array or non-string array element in config.user.jsonc logs warning and falls back to base 4 protections.
        foreach (string badOverlay in new[] { """{"spawnpointItemBlacklist": 123}""", """{"spawnpointItemBlacklist": [123]}""" })
        {
            using TempDir dirBad = new();
            _ = ConfigLoader.Load(dirBad.Path);
            File.WriteAllText(Path.Combine(dirBad.Path, "config.user.jsonc"), badOverlay, new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            ResolvedSettings fallbackResolved = ConfigLoader.Load(dirBad.Path, logger);

            Assert.Equal(4, fallbackResolved.SpawnpointItemBlacklist.Count);
            Assert.Contains(recorder.Entries, static e => e.Level == "Warning");
        }
    }

    [Fact]
    public void ConfigLoader_LegacyConfigJsonNotice_RefreshedUserTemplate_AndOverlayProvenanceDiagnostics()
    {
        // 1. Starter config.user.jsonc template includes all expected commented fields and stays warning-free.
        using (TempDir dirTemplate = new())
        {
            // Also drop a legacy v3.2.1 config.json alongside to verify the 1-line Info migration notice (zero warnings).
            File.WriteAllText(Path.Combine(dirTemplate.Path, "config.json"), """{"GlobalSpawnChanceMultiplier": 1.0}""", new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Load(dirTemplate.Path, logger);

            string userTemplate = File.ReadAllText(Path.Combine(dirTemplate.Path, "config.user.jsonc"), Encoding.UTF8);
            Assert.Contains("\"enabled\": true", userTemplate, StringComparison.Ordinal);
            Assert.Contains("\"enableAutoDiscovery\": true", userTemplate, StringComparison.Ordinal);
            Assert.Contains("\"debugLogs\": false", userTemplate, StringComparison.Ordinal);
            Assert.Contains("\"itemMultipliers\": {}", userTemplate, StringComparison.Ordinal);
            Assert.Contains("\"includedItems\": []", userTemplate, StringComparison.Ordinal);
            Assert.Contains("remove the leading //", userTemplate, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("data/ammo_catalog.jsonc", userTemplate, StringComparison.Ordinal);
            Assert.Contains("db.sp-tarkov.com", userTemplate, StringComparison.Ordinal);
            Assert.Contains("null = inherit", userTemplate, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("config.jsonc", userTemplate, StringComparison.Ordinal);

            var legacyNotice = Assert.Single(
                recorder.Entries,
                static e => e.Level == "Info" && e.Message.Contains("config.json", StringComparison.Ordinal));
            Assert.Contains("config.jsonc", legacyNotice.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(recorder.Entries, static e => e.Level is "Warning" or "Error");
        }

        // 2. Overlay provenance: unknown keys and validation clamps from config.user.jsonc blame config.user.jsonc,
        //    while base typos in config.jsonc still blame config.jsonc.
        using (TempDir dirProv = new())
        {
            File.WriteAllText(
                Path.Combine(dirProv.Path, "config.jsonc"),
                """
                {
                  "configVersion": 1,
                  "enabled": true,
                  "preset": "Balanced",
                  "baseRootTypo": 1
                }
                """,
                new UTF8Encoding(false));

            File.WriteAllText(
                Path.Combine(dirProv.Path, "config.user.jsonc"),
                """
                {
                  "userRootTypo": 2,
                  "preset": "NotAPreset",
                  "spawnChanceMultiplier": -1.5,
                  "mapMultipliers": { "customs": -2.0 },
                  "itemMultipliers": {
                    "not-a-hex-id": 2.0,
                    "56dff3afd2720bba668b4567": 9999.0
                  },
                  "excludedItems": ["bad-excluded-id"],
                  "spawnpointItemBlacklist": ["bad-blacklist-id"],
                  "custom": {
                    "customUserTypo": 3,
                    "levelCurve": {
                      "curveUserTypo": 4,
                      "minLevel": 0,
                      "penHighAtMin": -0.5
                    }
                  }
                }
                """,
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Load(dirProv.Path, logger);

            List<string> warnings = [.. recorder.Entries.Where(static e => e.Level == "Warning").Select(static e => e.Message)];

            Assert.Contains(warnings, static w => w.Contains("baseRootTypo", StringComparison.Ordinal)
                                                  && w.Contains("root config.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("userRootTypo", StringComparison.Ordinal)
                                                  && w.Contains("root config.user.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("customUserTypo", StringComparison.Ordinal)
                                                  && w.Contains("config.user.jsonc 'custom'", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("curveUserTypo", StringComparison.Ordinal)
                                                  && w.Contains("config.user.jsonc 'custom.levelCurve'", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("NotAPreset", StringComparison.Ordinal)
                                                  && w.Contains("config.user.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("spawnChanceMultiplier", StringComparison.Ordinal)
                                                  && w.Contains("config.user.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("mapMultipliers.customs", StringComparison.Ordinal)
                                                  && w.Contains("config.user.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("not-a-hex-id", StringComparison.Ordinal)
                                                  && w.Contains("config.user.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("itemMultipliers.56dff3afd2720bba668b4567", StringComparison.Ordinal)
                                                  && w.Contains("config.user.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("bad-excluded-id", StringComparison.Ordinal)
                                                  && w.Contains("config.user.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("bad-blacklist-id", StringComparison.Ordinal)
                                                  && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        }

        // 3. Also test Custom preset levelCurve clamping provenance when preset="Custom" in config.user.jsonc.
        using (TempDir dirCustomProv = new())
        {
            _ = ConfigLoader.Load(dirCustomProv.Path);
            File.WriteAllText(
                Path.Combine(dirCustomProv.Path, "config.user.jsonc"),
                """
                {
                  "preset": "Custom",
                  "custom": {
                    "levelCurve": {
                      "minLevel": 0,
                      "penHighAtMin": -0.5
                    }
                  }
                }
                """,
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Load(dirCustomProv.Path, logger);

            List<string> warnings = [.. recorder.Entries.Where(static e => e.Level == "Warning").Select(static e => e.Message)];
            Assert.Contains(warnings, static w => w.Contains("custom.levelCurve.minLevel", StringComparison.Ordinal)
                                                  && w.Contains("config.user.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("custom.levelCurve.penHighAtMin", StringComparison.Ordinal)
                                                  && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void SchemasAndReleaseScript_EnforceMainBranchSchemaIds_ChangelogVersionGate_AndReadmeScopeDocs()
    {
        // 1. All 3 schemas must point $id to main (zero feature-branch URLs).
        using (JsonDocument cfgSchemaDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot, "schemas", "config.schema.json"), Encoding.UTF8)))
        {
            Assert.Equal(
                "https://raw.githubusercontent.com/TerribleTurtle/spt-boobs/main/schemas/config.schema.json",
                cfgSchemaDoc.RootElement.GetProperty("$id").GetString());
        }

        using (JsonDocument userCfgSchemaDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot, "schemas", "config.user.schema.json"), Encoding.UTF8)))
        {
            Assert.Equal(
                "https://raw.githubusercontent.com/TerribleTurtle/spt-boobs/main/schemas/config.user.schema.json",
                userCfgSchemaDoc.RootElement.GetProperty("$id").GetString());
        }

        using (JsonDocument catSchemaDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot, "schemas", "ammo_catalog.schema.json"), Encoding.UTF8)))
        {
            Assert.Equal(
                "https://raw.githubusercontent.com/TerribleTurtle/spt-boobs/main/schemas/ammo_catalog.schema.json",
                catSchemaDoc.RootElement.GetProperty("$id").GetString());
        }

        // 2. README.md must document includedItems and BOOBS's loose-loot-only scope.
        string readme = File.ReadAllText(Path.Combine(RepoRoot, "README.md"), Encoding.UTF8);
        Assert.Contains("includedItems", readme, StringComparison.Ordinal);
        Assert.Contains("static container", readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trader", readme, StringComparison.OrdinalIgnoreCase);

        // 3. release.ps1 must fail fast if a schema contains a feature-branch $id or if CHANGELOG.md / README.md drift on version or zip name.
        using (TempDir tempFeatureIdRepo = CreateMinimalReleaseValidationFixture())
        {
            string schemaFile = Path.Combine(tempFeatureIdRepo.Path, "schemas", "config.schema.json");
            string tamperedSchema = File.ReadAllText(schemaFile, Encoding.UTF8).Replace(
                "/main/schemas/config.schema.json",
                "/feat/spt-4.1-rewrite/schemas/config.schema.json",
                StringComparison.Ordinal);
            File.WriteAllText(schemaFile, tamperedSchema, new UTF8Encoding(false));

            var (exitCode, output) = RunReleaseScriptValidation(tempFeatureIdRepo.Path);
            Assert.NotEqual(0, exitCode);
            Assert.Contains("$id", output, StringComparison.Ordinal);
        }

        using (TempDir tempUserSchemaFeatureIdRepo = CreateMinimalReleaseValidationFixture())
        {
            string userSchemaFile = Path.Combine(tempUserSchemaFeatureIdRepo.Path, "schemas", "config.user.schema.json");
            string tamperedUserSchema = File.ReadAllText(userSchemaFile, Encoding.UTF8).Replace(
                "/main/schemas/config.user.schema.json",
                "/feat/spt-4.1-rewrite/schemas/config.user.schema.json",
                StringComparison.Ordinal);
            File.WriteAllText(userSchemaFile, tamperedUserSchema, new UTF8Encoding(false));

            var (exitCode, output) = RunReleaseScriptValidation(tempUserSchemaFeatureIdRepo.Path);
            Assert.NotEqual(0, exitCode);
            Assert.Contains("$id", output, StringComparison.Ordinal);
        }

        using (TempDir tempSchemaDriftRepo = CreateMinimalReleaseValidationFixture())
        {
            string userSchemaFile = Path.Combine(tempSchemaDriftRepo.Path, "schemas", "config.user.schema.json");
            string tamperedUserSchema = File.ReadAllText(userSchemaFile, Encoding.UTF8).Replace(
                "\"minimum\": 0.0,",
                "\"minimum\": 0.1,",
                StringComparison.Ordinal);
            File.WriteAllText(userSchemaFile, tamperedUserSchema, new UTF8Encoding(false));

            var (exitCode, output) = RunReleaseScriptValidation(tempSchemaDriftRepo.Path);
            Assert.NotEqual(0, exitCode);
            Assert.Contains("parity", output, StringComparison.OrdinalIgnoreCase);
        }

        using (TempDir tempMissingChangelogVerRepo = CreateMinimalReleaseValidationFixture())
        {
            File.WriteAllText(
                Path.Combine(tempMissingChangelogVerRepo.Path, "CHANGELOG.md"),
                "# Changelog\n\n## [3.2.1]\n- Old entry\n",
                new UTF8Encoding(false));

            var (exitCode, output) = RunReleaseScriptValidation(tempMissingChangelogVerRepo.Path);
            Assert.NotEqual(0, exitCode);
            Assert.Contains("CHANGELOG.md", output, StringComparison.Ordinal);
            Assert.Contains(BoobsConstants.ModVersion, output, StringComparison.Ordinal);
        }

        using (TempDir tempStaleReadmeZipRepo = CreateMinimalReleaseValidationFixture())
        {
            string readmeFile = Path.Combine(tempStaleReadmeZipRepo.Path, "README.md");
            string tamperedReadme = File.ReadAllText(readmeFile, Encoding.UTF8).Replace(
                $"BOOBS-{BoobsConstants.ModVersion}.zip",
                "BOOBS-3.9.9.zip",
                StringComparison.Ordinal);
            File.WriteAllText(readmeFile, tamperedReadme, new UTF8Encoding(false));

            var (exitCode, output) = RunReleaseScriptValidation(tempStaleReadmeZipRepo.Path);
            Assert.NotEqual(0, exitCode);
            Assert.Contains("README.md", output, StringComparison.Ordinal);
            Assert.Contains($"BOOBS-{BoobsConstants.ModVersion}.zip", output, StringComparison.Ordinal);
        }

        using (TempDir tempStaleChangelogZipRepo = CreateMinimalReleaseValidationFixture())
        {
            string changelogFile = Path.Combine(tempStaleChangelogZipRepo.Path, "CHANGELOG.md");
            string tamperedChangelog = File.ReadAllText(changelogFile, Encoding.UTF8).Replace(
                $"BOOBS-{BoobsConstants.ModVersion}.zip",
                "BOOBS-3.9.9.zip",
                StringComparison.Ordinal);
            File.WriteAllText(changelogFile, tamperedChangelog, new UTF8Encoding(false));

            var (exitCode, output) = RunReleaseScriptValidation(tempStaleChangelogZipRepo.Path);
            Assert.NotEqual(0, exitCode);
            Assert.Contains("CHANGELOG.md", output, StringComparison.Ordinal);
            Assert.Contains($"BOOBS-{BoobsConstants.ModVersion}.zip", output, StringComparison.Ordinal);
        }

        using (TempDir tempStaleBugReportVerRepo = CreateMinimalReleaseValidationFixture())
        {
            string bugReportFile = Path.Combine(tempStaleBugReportVerRepo.Path, ".github", "ISSUE_TEMPLATE", "bug_report.yml");
            string tamperedBugReport = File.ReadAllText(bugReportFile, Encoding.UTF8).Replace(
                $"placeholder: \"{BoobsConstants.ModVersion}\"",
                "placeholder: \"3.9.9\"",
                StringComparison.Ordinal);
            File.WriteAllText(bugReportFile, tamperedBugReport, new UTF8Encoding(false));

            var (exitCode, output) = RunReleaseScriptValidation(tempStaleBugReportVerRepo.Path);
            Assert.NotEqual(0, exitCode);
            Assert.Contains("mod-version placeholder", output, StringComparison.Ordinal);
            Assert.Contains(BoobsConstants.ModVersion, output, StringComparison.Ordinal);
        }

        using (TempDir tempBumpRepo = CreateMinimalReleaseValidationFixture())
        {
            const string NextVer = "4.0.1";
            var (bumpExit, bumpOutput) = RunReleaseScriptArgs(tempBumpRepo.Path, "-BumpVersion", NextVer);
            Assert.True(bumpExit == 0, $"Expected -BumpVersion {NextVer} to exit 0, got {bumpExit}: {bumpOutput}");

            string bumpedBugReport = File.ReadAllText(
                Path.Combine(tempBumpRepo.Path, ".github", "ISSUE_TEMPLATE", "bug_report.yml"),
                Encoding.UTF8);
            Assert.DoesNotContain("\r", bumpedBugReport, StringComparison.Ordinal);
            Assert.Contains("placeholder: \"5.0.0\"", bumpedBugReport, StringComparison.Ordinal);
            Assert.Contains($"placeholder: \"{NextVer}\"", bumpedBugReport, StringComparison.Ordinal);

            string bumpedChangelog = File.ReadAllText(
                Path.Combine(tempBumpRepo.Path, "CHANGELOG.md"),
                Encoding.UTF8);
            Assert.Contains("SPT `5.0.x`", bumpedChangelog, StringComparison.Ordinal);
        }
    }

    // =========================================================================
    // 7. CONFIG UX POLISH: ALIAS MERGE, $SCHEMA, PER-FIELD SALVAGE, 1-BASED PARSE, PROVENANCE & HINTS
    // =========================================================================

    [Fact]
    public void ConfigLoader_MergeMapMultipliers_DeduplicatesAll8CanonicalAliasPairs_AndPreservesOverarchingFactory()
    {
        using TempDir dir = new();
        File.WriteAllText(
            Path.Combine(dir.Path, "config.jsonc"),
            """
            {
              "configVersion": 1,
              "enabled": true,
              "preset": "Balanced",
              "mapMultipliers": {
                "laboratory": 1.1,
                "bigmap": 1.2,
                "rezervbase": 1.3,
                "tarkovstreets": 1.4,
                "sandbox": 1.5,
                "ground_zero_high": 1.6,
                "factory4_day": 1.7,
                "factory_night": 1.8
              }
            }
            """,
            new UTF8Encoding(false));

        File.WriteAllText(
            Path.Combine(dir.Path, "config.user.jsonc"),
            """
            {
              "mapMultipliers": {
                "labs": 2.1,
                "customs": 2.2,
                "reserve": 2.3,
                "streets": 2.4,
                "ground_zero": null,
                "sandbox_high": null,
                "factory_day": null,
                "factory4_night": null
              }
            }
            """,
            new UTF8Encoding(false));

        var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ResolvedSettings resolved = ConfigLoader.Load(dir.Path, logger);

        Assert.Equal(4, resolved.MapMultipliers.Count);
        Assert.Equal(2.1, MapSlugResolver.ResolveMapMultiplier("laboratory", resolved.MapMultipliers), precision: 9);
        Assert.Equal(2.2, MapSlugResolver.ResolveMapMultiplier("bigmap", resolved.MapMultipliers), precision: 9);
        Assert.Equal(2.3, MapSlugResolver.ResolveMapMultiplier("rezervbase", resolved.MapMultipliers), precision: 9);
        Assert.Equal(2.4, MapSlugResolver.ResolveMapMultiplier("tarkovstreets", resolved.MapMultipliers), precision: 9);
        Assert.Equal(1.0, MapSlugResolver.ResolveMapMultiplier("sandbox", resolved.MapMultipliers), precision: 9);
        Assert.Equal(1.0, MapSlugResolver.ResolveMapMultiplier("sandbox_high", resolved.MapMultipliers), precision: 9);
        Assert.Equal(1.0, MapSlugResolver.ResolveMapMultiplier("factory4_day", resolved.MapMultipliers), precision: 9);
        Assert.Equal(1.0, MapSlugResolver.ResolveMapMultiplier("factory4_night", resolved.MapMultipliers), precision: 9);
        Assert.DoesNotContain(recorder.Entries, static e => e.Level == "Warning");

        // Overarching "factory" in base stays active for day while specific "factory_night" in user overrides night
        using TempDir dirFactory = new();
        File.WriteAllText(
            Path.Combine(dirFactory.Path, "config.jsonc"),
            """
            {
              "configVersion": 1,
              "enabled": true,
              "preset": "Balanced",
              "mapMultipliers": { "factory": 1.5 }
            }
            """,
            new UTF8Encoding(false));
        File.WriteAllText(
            Path.Combine(dirFactory.Path, "config.user.jsonc"),
            """{ "mapMultipliers": { "factory_night": 2.2 } }""",
            new UTF8Encoding(false));

        ResolvedSettings factoryResolved = ConfigLoader.Load(dirFactory.Path);
        Assert.Equal(1.5, MapSlugResolver.ResolveMapMultiplier("factory4_day", factoryResolved.MapMultipliers), precision: 9);
        Assert.Equal(2.2, MapSlugResolver.ResolveMapMultiplier("factory4_night", factoryResolved.MapMultipliers), precision: 9);

        // Also deduplicates aliases inside config.user.jsonc when base omitted mapMultipliers
        using TempDir dirOmittedBase = new();
        File.WriteAllText(
            Path.Combine(dirOmittedBase.Path, "config.jsonc"),
            """{ "configVersion": 1, "enabled": true, "preset": "Balanced" }""",
            new UTF8Encoding(false));
        File.WriteAllText(
            Path.Combine(dirOmittedBase.Path, "config.user.jsonc"),
            """{ "mapMultipliers": { "labs": 1.2, "laboratory": 1.9 } }""",
            new UTF8Encoding(false));

        ResolvedSettings omittedResolved = ConfigLoader.Load(dirOmittedBase.Path);
        Assert.Single(omittedResolved.MapMultipliers);
        Assert.Equal(1.9, MapSlugResolver.ResolveMapMultiplier("labs", omittedResolved.MapMultipliers), precision: 9);
    }

    [Fact]
    public void ConfigLoader_SchemaPropertyInUserOverlay_IsIgnoredInEmptyCheckMergeAndProvenance()
    {
        foreach (string untouchedOverlay in new[]
                 {
                     """{ "$schema": "./schemas/config.user.schema.json" }""",
                     """{ "$schema": "./schemas/config.user.schema.json", "configVersion": 1 }"""
                 })
        {
            using TempDir dir = new();
            _ = ConfigLoader.Load(dir.Path);
            File.WriteAllText(Path.Combine(dir.Path, "config.user.jsonc"), untouchedOverlay, new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            ResolvedSettings resolved = ConfigLoader.Load(dir.Path, logger);

            Assert.Equal(PresetName.Balanced, resolved.Preset);
            Assert.False(ConfigLoader.IsSettingFromUserOverlay(resolved, "$schema"));
            Assert.DoesNotContain(recorder.Entries, static e => e.Level == "Warning");
            Assert.DoesNotContain(recorder.Entries, static e => e.Message.Contains("Applied user overrides", StringComparison.Ordinal));
        }

        using (TempDir dirActive = new())
        {
            _ = ConfigLoader.Load(dirActive.Path);
            File.WriteAllText(
                Path.Combine(dirActive.Path, "config.user.jsonc"),
                """
                {
                  "$schema": "./schemas/config.user.schema.json",
                  "preset": "Hardcore"
                }
                """,
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            ResolvedSettings resolved = ConfigLoader.Load(dirActive.Path, logger);

            Assert.Equal(PresetName.Hardcore, resolved.Preset);
            Assert.False(ConfigLoader.IsSettingFromUserOverlay(resolved, "$schema"));
            Assert.True(ConfigLoader.IsSettingFromUserOverlay(resolved, "preset"));
            Assert.DoesNotContain(recorder.Entries, static e => e.Level == "Warning");
            Assert.Contains(recorder.Entries, static e => e.Level == "Info" && e.Message.Contains("Applied user overrides", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ConfigLoader_UserOverrides_PerFieldSalvage_DropsOnlyInvalidFieldsWhileKeepingValidSiblings()
    {
        string baseExclId = "56dff3afd2720bba668b4567";
        string userInclId = "54527a984bdc2d4e668b4567";

        using TempDir dir = new();
        File.WriteAllText(
            Path.Combine(dir.Path, "config.jsonc"),
            $$"""
            {
              "configVersion": 1,
              "enabled": true,
              "preset": "Classic",
              "spawnChanceMultiplier": 1.5,
              "enableGrenades": true,
              "mapMultipliers": { "woods": 1.25 },
              "excludedItems": ["{{baseExclId}}"]
            }
            """,
            new UTF8Encoding(false));

        File.WriteAllText(
            Path.Combine(dir.Path, "config.user.jsonc"),
            $$"""
            {
              "$schema": "./schemas/config.user.schema.json",
              "preset": "Custom",
              "enabled": "not-a-bool",
              "spawnChanceMultiplier": null,
              "enableGrenades": false,
              "enableLevelScaling": 123,
              "mapMultipliers": {
                "customs": 1.8,
                "woods": "high"
              },
              "includedItems": ["{{userInclId}}", 999],
              "excludedItems": [false],
              "custom": {
                "enableLevelScaling": false,
                "baseSpawnChanceMultiplier": "bad",
                "levelCurve": {
                  "minLevel": 1.5,
                  "maxLevel": 50
                },
                "tierMultipliers": {
                  "default": {
                    "PenHigh": "bad",
                    "PenVeryHigh": 0.25
                  }
                }
              }
            }
            """,
            new UTF8Encoding(false));

        var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ResolvedSettings resolved = ConfigLoader.Load(dir.Path, logger);

        // Valid sibling overrides survived
        Assert.Equal(PresetName.Custom, resolved.Preset);
        Assert.False(resolved.EnableGrenades);
        Assert.False(resolved.EnableLevelScaling);
        Assert.Equal(1.8, resolved.MapMultipliers["customs"], precision: 9);
        Assert.Contains(new MongoId(userInclId), (IReadOnlySet<MongoId>)resolved.IncludedItems);
        Assert.Equal(50, resolved.LevelCurve.MaxLevel);
        Assert.Equal(0.25, resolved.TierMultipliers.Default.PenVeryHigh, precision: 9);

        // Invalid fields fell back cleanly to base / preset defaults
        Assert.True(resolved.Enabled);
        Assert.Equal(1.5, resolved.SpawnChanceMultiplier, precision: 9);
        Assert.Equal(1.25, resolved.MapMultipliers["woods"], precision: 9);
        Assert.Contains(new MongoId(baseExclId), (IReadOnlySet<MongoId>)resolved.ExcludedItems);
        Assert.Equal(1, resolved.LevelCurve.MinLevel);
        Assert.Equal(BoobsConstants.BalancedPreset.TierMultipliers.Default.PenHigh, resolved.TierMultipliers.Default.PenHigh, precision: 9);

        List<string> warnings = [.. recorder.Entries.Where(static e => e.Level == "Warning").Select(static e => e.Message)];
        Assert.Contains(warnings, static w => w.Contains("enabled", StringComparison.Ordinal) && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        Assert.Contains(warnings, static w => w.Contains("spawnChanceMultiplier", StringComparison.Ordinal) && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        Assert.Contains(warnings, static w => w.Contains("enableLevelScaling", StringComparison.Ordinal) && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        Assert.Contains(warnings, static w => w.Contains("mapMultipliers.woods", StringComparison.Ordinal) && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        Assert.Contains(warnings, static w => w.Contains("includedItems", StringComparison.Ordinal) && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        Assert.Contains(warnings, static w => w.Contains("excludedItems", StringComparison.Ordinal) && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        Assert.Contains(warnings, static w => w.Contains("custom.baseSpawnChanceMultiplier", StringComparison.Ordinal) && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        Assert.Contains(warnings, static w => w.Contains("custom.levelCurve.minLevel", StringComparison.Ordinal) && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        Assert.Contains(warnings, static w => w.Contains("custom.tierMultipliers.default.PenHigh", StringComparison.Ordinal) && w.Contains("config.user.jsonc", StringComparison.Ordinal));
    }

    [Fact]
    public void ConfigLoader_MalformedJsonParseWarnings_Report1BasedLineAndColumn()
    {
        using (TempDir dirBase = new())
        {
            File.WriteAllText(
                Path.Combine(dirBase.Path, "config.jsonc"),
                "{\n  \"configVersion\": 1,\n  \"enabled\": tru\n}\n",
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Load(dirBase.Path, logger);

            string warning = Assert.Single(recorder.Entries, static e => e.Level == "Warning").Message;
            Assert.Contains("config.jsonc", warning, StringComparison.Ordinal);
            Assert.Contains("line 3, column ", warning, StringComparison.Ordinal);
            Assert.DoesNotContain("LineNumber:", warning, StringComparison.Ordinal);
        }

        using (TempDir dirUser = new())
        {
            _ = ConfigLoader.Load(dirUser.Path);
            File.WriteAllText(
                Path.Combine(dirUser.Path, "config.user.jsonc"),
                "{\n  // comment\n  \"preset\": \"Hardcore\",\n  \"enabled\": tru\n}\n",
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Load(dirUser.Path, logger);

            string warning = Assert.Single(recorder.Entries, static e => e.Level == "Warning").Message;
            Assert.Contains("config.user.jsonc", warning, StringComparison.Ordinal);
            Assert.Contains("line 4, column ", warning, StringComparison.Ordinal);
            Assert.DoesNotContain("LineNumber:", warning, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ConfigLoader_ProvenanceWarningsAndDidYouMeanHints_CoverIgnoredCustomSection3SplitItemConflictsAndTypos()
    {
        string itemA = "56dff3afd2720bba668b4567";
        string itemB = "54527a984bdc2d4e668b4567";
        string itemC = "560d5e524bdc2d25448b4571";

        // 1. Track provenance for enabled, custom.caliberWeights.*, excludedItems.*, includedItems.*, itemMultipliers.*
        using (TempDir dirTrack = new())
        {
            _ = ConfigLoader.Load(dirTrack.Path);
            File.WriteAllText(
                Path.Combine(dirTrack.Path, "config.user.jsonc"),
                $$"""
                {
                  "enabled": false,
                  "preset": "Custom",
                  "excludedItems": ["  {{itemA.ToUpperInvariant()}}  "],
                  "includedItems": ["{{itemB.ToUpperInvariant()}}"],
                  "itemMultipliers": { "{{itemC.ToUpperInvariant()}}": 2.0 },
                  "custom": {
                    "caliberWeights": { " 5_45X39 ": 1.4, "9x19": null }
                  }
                }
                """,
                new UTF8Encoding(false));

            ResolvedSettings tracked = ConfigLoader.Load(dirTrack.Path);
            Assert.Equal("config.user.jsonc", ConfigLoader.GetSettingSourceFile(tracked, "enabled"));
            Assert.Equal("config.jsonc", ConfigLoader.GetSettingSourceFile(tracked, "enableGrenades"));
            Assert.Equal("config.user.jsonc", ConfigLoader.GetSettingSourceFile(tracked, "custom.caliberWeights.5_45x39"));
            Assert.Equal("config.jsonc", ConfigLoader.GetSettingSourceFile(tracked, "custom.caliberWeights.9x19"));
            Assert.False(ConfigLoader.IsSettingFromUserOverlay(tracked, "custom.caliberWeights.9x19"));
            Assert.Equal("config.user.jsonc", ConfigLoader.GetSettingSourceFile(tracked, $"excludedItems.{itemA}"));
            Assert.Equal("config.user.jsonc", ConfigLoader.GetSettingSourceFile(tracked, $"includedItems.{itemB}"));
            Assert.Equal("config.user.jsonc", ConfigLoader.GetSettingSourceFile(tracked, $"itemMultipliers.{itemC}"));
        }

        // 2. Warn when preset != Custom and user overlay specifies "custom", but NOT when "custom": null or untouched base
        using (TempDir dirIgnoredCustom = new())
        {
            _ = ConfigLoader.Load(dirIgnoredCustom.Path);
            File.WriteAllText(
                Path.Combine(dirIgnoredCustom.Path, "config.user.jsonc"),
                """
                {
                  "preset": "Balanced",
                  "custom": { "baseSpawnChanceMultiplier": 2.0 }
                }
                """,
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Load(dirIgnoredCustom.Path, logger);

            Assert.Contains(
                recorder.Entries,
                static e => e.Level == "Warning"
                            && e.Message.Contains("custom", StringComparison.Ordinal)
                            && e.Message.Contains("config.user.jsonc", StringComparison.Ordinal)
                            && e.Message.Contains("Balanced", StringComparison.Ordinal));

            File.WriteAllText(
                Path.Combine(dirIgnoredCustom.Path, "config.user.jsonc"),
                """{ "preset": "Balanced", "custom": null }""",
                new UTF8Encoding(false));
            var (loggerNull, recorderNull) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Load(dirIgnoredCustom.Path, loggerNull);
            Assert.DoesNotContain(recorderNull.Entries, static e => e.Level == "Warning");
        }

        // 3. Split LogCustomSection3Overrides per source file (config.jsonc keeps "Section 3", config.user.jsonc uses plain wording)
        using (TempDir dirMixedSec3 = new())
        {
            File.WriteAllText(
                Path.Combine(dirMixedSec3.Path, "config.jsonc"),
                """
                {
                  "configVersion": 1,
                  "enabled": true,
                  "preset": "Custom",
                  "enableLevelScaling": false,
                  "includeLooseAmmoSpawnpoints": null,
                  "custom": { "enableLevelScaling": true, "includeLooseAmmoSpawnpoints": false }
                }
                """,
                new UTF8Encoding(false));
            File.WriteAllText(
                Path.Combine(dirMixedSec3.Path, "config.user.jsonc"),
                """{ "includeLooseAmmoSpawnpoints": true }""",
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Load(dirMixedSec3.Path, logger);

            List<string> warnings = [.. recorder.Entries.Where(static e => e.Level == "Warning").Select(static e => e.Message)];
            string baseWarn = Assert.Single(warnings, static w => w.Contains("config.jsonc", StringComparison.Ordinal));
            Assert.Contains("Section 3", baseWarn, StringComparison.Ordinal);
            Assert.Contains("enableLevelScaling", baseWarn, StringComparison.Ordinal);
            Assert.DoesNotContain("includeLooseAmmoSpawnpoints", baseWarn, StringComparison.Ordinal);

            string userWarn = Assert.Single(warnings, static w => w.Contains("config.user.jsonc", StringComparison.Ordinal));
            Assert.DoesNotContain("Section 3", userWarn, StringComparison.Ordinal);
            Assert.Contains("includeLooseAmmoSpawnpoints", userWarn, StringComparison.Ordinal);
            Assert.DoesNotContain("enableLevelScaling", userWarn, StringComparison.Ordinal);
        }

        // 4. Per-item conflicts attribute source files, and unknown presets/keys emit "did you mean" hints
        using (TempDir dirHints = new())
        {
            File.WriteAllText(
                Path.Combine(dirHints.Path, "config.jsonc"),
                $$"""
                {
                  "configVersion": 1,
                  "enabled": true,
                  "preset": "Balanced",
                  "excludedItems": ["{{itemA}}", "{{itemB}}"],
                  "includedItems": ["{{itemC}}"]
                }
                """,
                new UTF8Encoding(false));
            File.WriteAllText(
                Path.Combine(dirHints.Path, "config.user.jsonc"),
                $$"""
                {
                  "preset": "Balnced",
                  "spwanChanceMultiplier": 1.5,
                  "Preset": "Hardcore",
                  "includedItems": ["{{itemA}}", "{{itemC}}"],
                  "itemMultipliers": {
                    "{{itemB}}": 2.0,
                    "{{itemC}}": 0.0
                  },
                  "custom": {
                    "levelCurve": { "maxLvl": 50 }
                  }
                }
                """,
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Load(dirHints.Path, logger);

            List<string> warnings = [.. recorder.Entries.Where(static e => e.Level == "Warning").Select(static e => e.Message)];
            Assert.Contains(warnings, static w => w.Contains("Balnced", StringComparison.Ordinal) && w.Contains("did you mean 'Balanced'", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("spwanChanceMultiplier (did you mean 'spawnChanceMultiplier'?)", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("Preset (did you mean 'preset'?)", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("maxLvl (did you mean 'maxLevel'?)", StringComparison.Ordinal));

            Assert.Contains(warnings, w => w.Contains(itemA, StringComparison.Ordinal)
                                           && w.Contains("excludedItems", StringComparison.Ordinal)
                                           && w.Contains("config.jsonc", StringComparison.Ordinal)
                                           && w.Contains("config.user.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, w => w.Contains(itemB, StringComparison.Ordinal)
                                           && w.Contains("itemMultipliers", StringComparison.Ordinal)
                                           && w.Contains("config.jsonc", StringComparison.Ordinal)
                                           && w.Contains("config.user.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, w => w.Contains(itemC, StringComparison.Ordinal)
                                           && w.Contains("includedItems", StringComparison.Ordinal)
                                           && w.Contains("config.user.jsonc", StringComparison.Ordinal));
        }
    }

    // =========================================================================
    // 8. SCHEMA PARITY, USER OVERLAY TEST-JSON & PRESET / STARTER GUARDS
    // =========================================================================

    [Fact]
    public void Schemas_ConfigAndUserSchema_StayInStructuralParity_HaveTooltipsAndTypedKeys()
    {
        string configSchemaPath = Path.Combine(RepoRoot, "schemas", "config.schema.json");
        string userSchemaPath = Path.Combine(RepoRoot, "schemas", "config.user.schema.json");
        Assert.True(File.Exists(userSchemaPath), $"Expected self-contained user schema at '{userSchemaPath}'.");

        JsonObject cfgRoot = JsonNode.Parse(File.ReadAllText(configSchemaPath, Encoding.UTF8))!.AsObject();
        JsonObject usrRoot = JsonNode.Parse(File.ReadAllText(userSchemaPath, Encoding.UTF8))!.AsObject();

        Assert.Equal("https://json-schema.org/draft/2020-12/schema", cfgRoot["$schema"]?.GetValue<string>());
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", usrRoot["$schema"]?.GetValue<string>());
        Assert.Equal("https://raw.githubusercontent.com/TerribleTurtle/spt-boobs/main/schemas/config.schema.json", cfgRoot["$id"]?.GetValue<string>());
        Assert.Equal("https://raw.githubusercontent.com/TerribleTurtle/spt-boobs/main/schemas/config.user.schema.json", usrRoot["$id"]?.GetValue<string>());
        Assert.Equal("object", usrRoot["type"]?.GetValue<string>());
        Assert.False(usrRoot["additionalProperties"]!.GetValue<bool>());

        string[] cfgRequired = [.. cfgRoot["required"]!.AsArray().Select(static n => n!.GetValue<string>())];
        string[] usrRequired = [.. usrRoot["required"]!.AsArray().Select(static n => n!.GetValue<string>())];
        Assert.Equal(["configVersion", "enabled", "preset"], cfgRequired);
        Assert.Empty(usrRequired);

        // Zero cross-file $ref in either schema; every $ref must resolve inside local #/$defs/
        foreach ((string label, JsonObject root) in new[] { ("config.schema.json", cfgRoot), ("config.user.schema.json", usrRoot) })
        {
            JsonObject defs = root["$defs"]!.AsObject();
            List<string> refs = [];
            CollectRefs(root, refs);
            Assert.NotEmpty(refs);
            foreach (string r in refs)
            {
                Assert.StartsWith("#/$defs/", r, StringComparison.Ordinal);
                string defKey = r["#/$defs/".Length..];
                Assert.True(defs.ContainsKey(defKey), $"{label} contains unresolved local $ref '{r}'.");
            }
        }

        // Exact structural & tooltip parity across properties and $defs
        Assert.True(
            JsonNode.DeepEquals(cfgRoot["properties"], usrRoot["properties"]),
            "schemas/config.user.schema.json 'properties' drifted from schemas/config.schema.json.");
        Assert.True(
            JsonNode.DeepEquals(cfgRoot["$defs"], usrRoot["$defs"]),
            "schemas/config.user.schema.json '$defs' drifted from schemas/config.schema.json.");

        // Every root property and every $defs object property must carry a non-empty description
        JsonObject props = cfgRoot["properties"]!.AsObject();
        foreach (var (propName, propNode) in props)
        {
            string? desc = propNode?["description"]?.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(desc), $"Root property '{propName}' is missing a description.");
        }

        string includedDesc = props["includedItems"]!["description"]!.GetValue<string>();
        Assert.Contains("enableAutoDiscovery", includedDesc, StringComparison.Ordinal);

        JsonObject cfgDefs = cfgRoot["$defs"]!.AsObject();
        string[] objectDefNames =
        [
            "levelCurve",
            "defaultTierMultipliers",
            "shellTierMultipliers",
            "looseItemTierMultipliers",
            "tierMultipliers",
            "customPresetSettings"
        ];
        int describedDefProps = 0;
        foreach (string defName in objectDefNames)
        {
            JsonObject defProps = cfgDefs[defName]!["properties"]!.AsObject();
            foreach (var (subName, subNode) in defProps)
            {
                string? desc = subNode?["description"]?.GetValue<string>();
                Assert.False(string.IsNullOrWhiteSpace(desc), $"$defs.{defName}.properties.{subName} is missing a description.");
                describedDefProps++;
            }
        }
        Assert.Equal(33, describedDefProps); // 32 newly documented + caliberWeights

        // Typed mapMultipliers properties: overarching "factory" + all 18 canonical slugs + aliases (27 total)
        HashSet<string> expectedMapKeys = new(StringComparer.Ordinal) { "factory", "labs" };
        expectedMapKeys.UnionWith(MapSlugResolver.PlayableLocationIdToFriendlySlug.Values);
        expectedMapKeys.UnionWith(MapSlugResolver.PlayableLocationIdToFriendlySlug.Keys);
        Assert.Equal(27, expectedMapKeys.Count);

        AssertTypedMultiplierObjectSchema(props["mapMultipliers"]!.AsObject(), cfgDefs, expectedMapKeys, "mapMultipliers");

        // Typed caliberMultipliers & custom.caliberWeights properties: all 31 canonical calibers & categories
        HashSet<string> expectedCaliberKeys = new(BoobsConstants.BalancedCaliberWeights.Keys, StringComparer.Ordinal);
        Assert.Equal(31, expectedCaliberKeys.Count);

        AssertTypedMultiplierObjectSchema(props["caliberMultipliers"]!.AsObject(), cfgDefs, expectedCaliberKeys, "caliberMultipliers");
        AssertTypedMultiplierObjectSchema(
            cfgDefs["customPresetSettings"]!["properties"]!["caliberWeights"]!.AsObject(),
            cfgDefs,
            expectedCaliberKeys,
            "custom.caliberWeights");
    }

    [Fact]
    public void UserSchema_PwshTestJson_AcceptsPartialSnippetsAndReadme_AndRejectsInvalidTypes()
    {
        string configSchema = Path.Combine(RepoRoot, "schemas", "config.schema.json");
        string userSchema = Path.Combine(RepoRoot, "schemas", "config.user.schema.json");

        string readme = File.ReadAllText(Path.Combine(RepoRoot, "README.md"), Encoding.UTF8);
        Match snippetMatch = Regex.Match(readme, @"```jsonc\r?\n([\s\S]*?)```");
        Assert.True(snippetMatch.Success, "Could not locate ```jsonc snippet in README.md.");
        string readmeJson = StripJsoncToJson(snippetMatch.Groups[1].Value);

        // Generated starter template (both untouched and with every commented setting uncommented)
        using TempDir starterDir = new();
        _ = ConfigLoader.Load(starterDir.Path);
        string starterRaw = File.ReadAllText(Path.Combine(starterDir.Path, "config.user.jsonc"), Encoding.UTF8);
        Assert.DoesNotContain("\r", starterRaw, StringComparison.Ordinal);
        Assert.Contains("\"$schema\": \"./schemas/config.user.schema.json\"", starterRaw, StringComparison.Ordinal);
        Assert.Contains("enableLevelScaling", starterRaw, StringComparison.Ordinal);
        Assert.Contains("spawnpointItemBlacklist", starterRaw, StringComparison.Ordinal);
        Assert.Contains("\"factory\"", starterRaw, StringComparison.Ordinal);

        string starterUntouchedJson = StripJsoncToJson(starterRaw);
        string starterUncommentedJsonc = Regex.Replace(starterRaw, @"(?m)^(\s*)//\s*(\""[A-Za-z0-9_$]+\""\s*:.*)$", "$1$2");
        string starterUncommentedJson = StripJsoncToJson(starterUncommentedJsonc);

        AssertPwshTestJsonCases(
        [
            ("empty object", "{}", userSchema, true),
            ("bare $schema", """{"$schema":"./schemas/config.user.schema.json"}""", userSchema, true),
            ("$schema + preset", """{"$schema":"./schemas/config.user.schema.json","preset":"Hardcore"}""", userSchema, true),
            ("starter untouched", starterUntouchedJson, userSchema, true),
            ("starter all uncommented", starterUncommentedJson, userSchema, true),
            ("README snippet", readmeJson, userSchema, true),
            ("null clearing + modded keys", """{"mapMultipliers":{"factory":1.15,"customs":null,"modded_map":1.5},"caliberMultipliers":{"UGL":0.75,"5_45x39":null,"modded_cal":0.8},"spawnpointItemBlacklist":null}""", userSchema, true),
            ("partial custom block", """{"preset":"Custom","custom":{"levelCurve":{"maxLevel":50},"caliberWeights":{"12x70":1.1,"Disk":null}}}""", userSchema, true),
            ("preset '2' in user schema", """{"preset":"2"}""", userSchema, false),
            ("preset '2' in base schema", """{"configVersion":1,"enabled":true,"preset":"2"}""", configSchema, false),
            ("declared map bad string (user)", """{"mapMultipliers":{"factory":"high"}}""", userSchema, false),
            ("declared map bad string (base)", """{"configVersion":1,"enabled":true,"preset":"Balanced","mapMultipliers":{"factory":"high"}}""", configSchema, false),
            ("declared map negative", """{"mapMultipliers":{"customs":-0.1}}""", userSchema, false),
            ("declared caliber bad string", """{"caliberMultipliers":{"5_45x39":"lots"}}""", userSchema, false),
            ("declared UGL negative", """{"caliberMultipliers":{"UGL":-0.5}}""", userSchema, false),
            ("declared caliberWeights bool", """{"custom":{"caliberWeights":{"12x70":true}}}""", userSchema, false),
            ("unknown root key", """{"typoKey":1}""", userSchema, false),
            ("null spawnChanceMultiplier", """{"spawnChanceMultiplier":null}""", userSchema, false),
            ("null enabled", """{"enabled":null}""", userSchema, false),
            ("null preset", """{"preset":null}""", userSchema, false)
        ]);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    [InlineData("4")]
    [InlineData("-1")]
    [InlineData("+2")]
    [InlineData("99")]
    [InlineData("Classic, Hardcore")]
    public void ConfigLoader_RejectsNumericAndCommaPresetStrings_LogsWarningAndFallsBackToBalanced(string invalidPreset)
    {
        var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ResolvedSettings direct = ConfigLoader.Resolve(new BoobsConfig { ConfigVersion = 1, Preset = invalidPreset }, logger);
        Assert.Equal(PresetName.Balanced, direct.Preset);
        Assert.Contains(
            recorder.Entries,
            e => e.Level == "Warning"
                 && e.Message.Contains("Unknown preset", StringComparison.Ordinal)
                 && e.Message.Contains(invalidPreset, StringComparison.Ordinal));

        using TempDir dir = new();
        File.WriteAllText(
            Path.Combine(dir.Path, "config.jsonc"),
            """{"configVersion": 1, "enabled": true, "preset": "Classic"}""",
            new UTF8Encoding(false));
        File.WriteAllText(
            Path.Combine(dir.Path, "config.user.jsonc"),
            $$"""{"preset": "{{invalidPreset}}"}""",
            new UTF8Encoding(false));

        var (overlayLogger, overlayRecorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ResolvedSettings fromDisk = ConfigLoader.Load(dir.Path, overlayLogger);
        Assert.Equal(PresetName.Balanced, fromDisk.Preset);
        Assert.Contains(
            overlayRecorder.Entries,
            e => e.Level == "Warning"
                 && e.Message.Contains("Unknown preset", StringComparison.Ordinal)
                 && e.Message.Contains("config.user.jsonc", StringComparison.Ordinal));
    }

    [Fact]
    public void RepoConfigJsonc_PreservesShellTierOrder_AndDocumentsPresetsMapsAndUglVsShell()
    {
        string rawConfig = File.ReadAllText(Path.Combine(RepoRoot, "config.jsonc"), Encoding.UTF8);
        Assert.DoesNotContain("\r", rawConfig, StringComparison.Ordinal);

        // Offline reference comments: overarching "factory" + all 13 canonical slugs + "UGL" vs "shell"
        Assert.Contains("\"factory\"", rawConfig, StringComparison.Ordinal);
        foreach (string slug in MapSlugResolver.PlayableLocationIdToFriendlySlug.Values)
        {
            Assert.Contains(slug, rawConfig, StringComparison.Ordinal);
        }
        Assert.Contains("UGL", rawConfig, StringComparison.Ordinal);
        Assert.Contains("12x70", rawConfig, StringComparison.Ordinal);

        // Preserve exact tierMultipliers.shell key ordering (PenMedium before FleshMedium)
        JsonObject root = JsonNode.Parse(StripJsoncToJson(rawConfig))!.AsObject();
        JsonObject shellTiers = root["custom"]!["tierMultipliers"]!["shell"]!.AsObject();
        string[] shellKeys = [.. shellTiers.Select(static kv => kv.Key)];
        Assert.Equal(["Crap", "PenMedium", "FleshMedium", "FleshHigh", "PenHigh", "Util"], shellKeys);
    }

    [Fact]
    public void CuratedCatalogLoader_RejectsCommaSeparatedEnumStringsInAmmoBoxesAndLooseItems()
    {
        string defaultCatalog = ConfigLoader.ReadEmbeddedText(BoobsConstants.EmbeddedDefaultCatalogResourceName);

        // Comma-separated AmmoTier ("Crap, PenMedium" -> bitwise OR 0 | 3 = 3 == PenMedium in .NET Enum.TryParse)
        string badAmmoTier = defaultCatalog.Replace("\"tier\": \"PenHigh\"", "\"tier\": \"Crap, PenMedium\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => CuratedCatalogLoader.ParseAndValidate(badAmmoTier, "bad_ammo_tier.jsonc"));

        // Comma-separated LooseItemCategory ("Grenades, Flares" -> 0 | 2 = 2 == Flares)
        string badLooseCat = defaultCatalog.Replace("\"category\": \"Grenades\"", "\"category\": \"Grenades, Flares\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => CuratedCatalogLoader.ParseAndValidate(badLooseCat, "bad_loose_cat.jsonc"));

        // Comma-separated LooseItemTier ("Low, High" -> 0 | 2 = 2 == High)
        string badLooseTier = defaultCatalog.Replace("\"tier\": \"Medium\"", "\"tier\": \"Low, High\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => CuratedCatalogLoader.ParseAndValidate(badLooseTier, "bad_loose_tier.jsonc"));
    }

    [Fact]
    public void ConfigLoader_BaseConfig_DeduplicatesMapAliasesAndPerFieldSalvagesInvalidFields()
    {
        string validInclId = "54527a984bdc2d4e668b4567";

        // 1. Canonical map alias deduplication in config.jsonc WITHOUT any config.user.jsonc
        using (TempDir dirAliases = new())
        {
            File.WriteAllText(
                Path.Combine(dirAliases.Path, "config.jsonc"),
                """
                {
                  "configVersion": 1,
                  "enabled": true,
                  "preset": "Balanced",
                  "mapMultipliers": {
                    "bigmap": 1.2,
                    "customs": 1.8,
                    "labs": 1.1,
                    "laboratory": 1.9,
                    "factory": 1.4,
                    "factory4_day": 1.6,
                    "factory_day": 2.1
                  }
                }
                """,
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            ResolvedSettings resolved = ConfigLoader.Load(dirAliases.Path, logger);

            Assert.Equal(4, resolved.MapMultipliers.Count);
            Assert.Equal(1.8, MapSlugResolver.ResolveMapMultiplier("bigmap", resolved.MapMultipliers), precision: 9);
            Assert.Equal(1.8, MapSlugResolver.ResolveMapMultiplier("customs", resolved.MapMultipliers), precision: 9);
            Assert.Equal(1.9, MapSlugResolver.ResolveMapMultiplier("labs", resolved.MapMultipliers), precision: 9);
            Assert.Equal(1.9, MapSlugResolver.ResolveMapMultiplier("laboratory", resolved.MapMultipliers), precision: 9);
            Assert.Equal(2.1, MapSlugResolver.ResolveMapMultiplier("factory4_day", resolved.MapMultipliers), precision: 9);
            Assert.Equal(1.4, MapSlugResolver.ResolveMapMultiplier("factory4_night", resolved.MapMultipliers), precision: 9);
            Assert.DoesNotContain(recorder.Entries, static e => e.Level == "Warning");
        }

        // 2. Per-field salvage on config.jsonc drops only invalid-type fields while preserving valid siblings
        using (TempDir dirSalvage = new())
        {
            File.WriteAllText(
                Path.Combine(dirSalvage.Path, "config.jsonc"),
                $$"""
                {
                  "configVersion": 1,
                  "enabled": "not-a-bool",
                  "preset": "Custom",
                  "spawnChanceMultiplier": null,
                  "enableGrenades": false,
                  "enableLevelScaling": 123,
                  "mapMultipliers": {
                    "customs": 1.75,
                    "woods": "high"
                  },
                  "includedItems": ["{{validInclId}}", 999],
                  "excludedItems": [false],
                  "custom": {
                    "enableLevelScaling": false,
                    "baseSpawnChanceMultiplier": "bad",
                    "levelCurve": {
                      "minLevel": 1.5,
                      "maxLevel": 52
                    },
                    "tierMultipliers": {
                      "default": {
                        "PenHigh": "bad",
                        "PenVeryHigh": 0.22
                      }
                    }
                  }
                }
                """,
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            ResolvedSettings resolved = ConfigLoader.Load(dirSalvage.Path, logger);

            // Valid siblings survived instead of whole-file Balanced fallback
            Assert.Equal(PresetName.Custom, resolved.Preset);
            Assert.False(resolved.EnableGrenades);
            Assert.False(resolved.EnableLevelScaling);
            Assert.Equal(1.75, resolved.MapMultipliers["customs"], precision: 9);
            Assert.False(resolved.MapMultipliers.ContainsKey("woods"));
            Assert.Contains(new MongoId(validInclId), (IReadOnlySet<MongoId>)resolved.IncludedItems);
            Assert.Equal(52, resolved.LevelCurve.MaxLevel);
            Assert.Equal(0.22, resolved.TierMultipliers.Default.PenVeryHigh, precision: 9);

            // Invalid fields fell back cleanly to defaults
            Assert.True(resolved.Enabled);
            Assert.Equal(1.0, resolved.SpawnChanceMultiplier, precision: 9);
            Assert.Empty(resolved.ExcludedItems);
            Assert.Equal(1, resolved.LevelCurve.MinLevel);
            Assert.Equal(BoobsConstants.BalancedPreset.TierMultipliers.Default.PenHigh, resolved.TierMultipliers.Default.PenHigh, precision: 9);

            List<string> warnings = [.. recorder.Entries.Where(static e => e.Level == "Warning").Select(static e => e.Message)];
            Assert.Contains(warnings, static w => w.Contains("enabled", StringComparison.Ordinal) && w.Contains("config.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("mapMultipliers.woods", StringComparison.Ordinal) && w.Contains("config.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("includedItems[1]", StringComparison.Ordinal) && w.Contains("config.jsonc", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("custom.levelCurve.minLevel", StringComparison.Ordinal) && w.Contains("config.jsonc", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ConfigLoader_WarningAccuracy_UserSchemaRef_ListElementDropWording_AndCustomSection3MismatchOnly()
    {
        string validInclId = "54527a984bdc2d4e668b4567";

        // 1. Unknown key in config.user.jsonc cites schemas/config.user.schema.json; config.jsonc cites schemas/config.schema.json
        // 2. Partial list-element drop does NOT claim "keeping config.jsonc value"
        using (TempDir dir = new())
        {
            File.WriteAllText(
                Path.Combine(dir.Path, "config.jsonc"),
                """
                {
                  "configVersion": 1,
                  "enabled": true,
                  "preset": "Balanced",
                  "baseTypoKey": 1
                }
                """,
                new UTF8Encoding(false));
            File.WriteAllText(
                Path.Combine(dir.Path, "config.user.jsonc"),
                $$"""
                {
                  "userTypoKey": 2,
                  "includedItems": ["{{validInclId}}", 999],
                  "excludedItems": [false]
                }
                """,
                new UTF8Encoding(false));

            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Load(dir.Path, logger);

            List<string> warnings = [.. recorder.Entries.Where(static e => e.Level == "Warning").Select(static e => e.Message)];
            Assert.Contains(warnings, static w => w.Contains("baseTypoKey", StringComparison.Ordinal)
                                                  && w.Contains("schemas/config.schema.json", StringComparison.Ordinal));
            Assert.Contains(warnings, static w => w.Contains("userTypoKey", StringComparison.Ordinal)
                                                  && w.Contains("schemas/config.user.schema.json", StringComparison.Ordinal));

            string partialListWarn = Assert.Single(warnings, static w => w.Contains("includedItems[1]", StringComparison.Ordinal));
            Assert.DoesNotContain("keeping config.jsonc value", partialListWarn, StringComparison.Ordinal);

            string allInvalidListWarn = Assert.Single(warnings, static w => w.Contains("excludedItems[0]", StringComparison.Ordinal));
            Assert.Contains("keeping config.jsonc value", allInvalidListWarn, StringComparison.Ordinal);
        }

        // 3. LogCustomSection3Overrides warns ONLY when raw.Custom is non-null AND the matching custom.* field is set and differs
        {
            // raw.Custom == null -> no warning
            var (loggerNull, recNull) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Resolve(new BoobsConfig { ConfigVersion = 1, Preset = "Custom", EnableLevelScaling = false, Custom = null }, loggerNull);
            Assert.DoesNotContain(recNull.Entries, static e => e.Level == "Warning");

            // raw.Custom has null matching fields -> no warning
            var (loggerUnset, recUnset) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Resolve(
                new BoobsConfig
                {
                    ConfigVersion = 1,
                    Preset = "Custom",
                    EnableLevelScaling = false,
                    IncludeLooseAmmoSpawnpoints = true,
                    Custom = new CustomPresetConfig { BaseSpawnChanceMultiplier = 1.2 }
                },
                loggerUnset);
            Assert.DoesNotContain(recUnset.Entries, static e => e.Level == "Warning");

            // raw.Custom has EQUAL matching values -> no warning
            var (loggerSame, recSame) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Resolve(
                new BoobsConfig
                {
                    ConfigVersion = 1,
                    Preset = "Custom",
                    EnableLevelScaling = false,
                    IncludeLooseAmmoSpawnpoints = true,
                    Custom = new CustomPresetConfig { EnableLevelScaling = false, IncludeLooseAmmoSpawnpoints = true }
                },
                loggerSame);
            Assert.DoesNotContain(recSame.Entries, static e => e.Level == "Warning");

            // Only one field differs -> warns ONLY for the differing field
            var (loggerDiff, recDiff) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            _ = ConfigLoader.Resolve(
                new BoobsConfig
                {
                    ConfigVersion = 1,
                    Preset = "Custom",
                    EnableLevelScaling = false,
                    IncludeLooseAmmoSpawnpoints = true,
                    Custom = new CustomPresetConfig { EnableLevelScaling = true, IncludeLooseAmmoSpawnpoints = true }
                },
                loggerDiff);
            string diffWarn = Assert.Single(recDiff.Entries, static e => e.Level == "Warning").Message;
            Assert.Contains("enableLevelScaling", diffWarn, StringComparison.Ordinal);
            Assert.DoesNotContain("includeLooseAmmoSpawnpoints", diffWarn, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ConfigProvider_DiConstructor_LoadsModDirectoryAndResolvedSettings()
    {
        string expectedDir = Path.GetDirectoryName(typeof(ConfigProvider).Assembly.Location)
            ?? AppContext.BaseDirectory;
        string generatedUserConfig = Path.Combine(expectedDir, "config.user.jsonc");
        bool existedBefore = File.Exists(generatedUserConfig);

        try
        {
            var (logger, recorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
            ConfigProvider provider = new(logger);

            Assert.Equal(expectedDir, provider.ModDirectory);
            Assert.NotNull(provider.Settings);
            Assert.Equal(PresetName.Balanced, provider.Settings.Preset);
            Assert.True(provider.Settings.Enabled);
            Assert.Empty(recorder.Capture.Errors);
        }
        finally
        {
            if (!existedBefore && File.Exists(generatedUserConfig))
            {
                File.Delete(generatedUserConfig);
            }
        }

        // Also verify clean directory bootstrap via ConfigLoader.Load in an isolated TempDir (independent of bin/ state)
        using TempDir isolatedDir = new();
        var (isolatedLogger, isolatedRecorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ConfigProvider isolatedProvider = new(isolatedLogger, () => isolatedDir.Path, ConfigLoader.Load);

        Assert.Equal(isolatedDir.Path, isolatedProvider.ModDirectory);
        Assert.Equal(PresetName.Balanced, isolatedProvider.Settings.Preset);
        Assert.True(isolatedProvider.Settings.Enabled);
        Assert.True(File.Exists(Path.Combine(isolatedDir.Path, "config.jsonc")));
        Assert.True(File.Exists(Path.Combine(isolatedDir.Path, "config.user.jsonc")));
        Assert.Empty(isolatedRecorder.Capture.Errors);
    }

    [Fact]
    public void ConfigProvider_DiConstructorFallback_CatchesLoaderAndDirectoryExceptionsAndLogsError()
    {
        ResolvedSettings defaultBalanced = ConfigLoader.Resolve(new BoobsConfig());

        // 1. ConfigLoader.Load throws after ModDirectory is resolved -> preserves ModDirectory, logs error, falls back to default Balanced
        var (loadLogger, loadRecorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ConfigProvider loadFailureProvider = new(
            loadLogger,
            static () => @"C:\simulated\mod\dir",
            static (_, _) => throw new IOException("Simulated loader boom"));

        Assert.Equal(@"C:\simulated\mod\dir", loadFailureProvider.ModDirectory);
        Assert.Equal(defaultBalanced.Preset, loadFailureProvider.Settings.Preset);
        Assert.Equal(defaultBalanced.Enabled, loadFailureProvider.Settings.Enabled);
        Assert.Equal(defaultBalanced.BaseSpawnChanceMultiplier, loadFailureProvider.Settings.BaseSpawnChanceMultiplier, precision: 12);
        Assert.Equal(defaultBalanced.SpawnChanceMultiplier, loadFailureProvider.Settings.SpawnChanceMultiplier, precision: 12);
        string loadErr = Assert.Single(loadRecorder.Capture.Errors);
        Assert.Contains("Unhandled error initializing ConfigProvider", loadErr, StringComparison.Ordinal);
        Assert.Contains("Simulated loader boom", loadErr, StringComparison.Ordinal);
        Assert.Contains("falling back to default Balanced settings", loadErr, StringComparison.Ordinal);

        // 2. Directory resolver throws before ModDirectory is set -> falls back ModDirectory to AppContext.BaseDirectory, logs error, resolves defaults
        var (dirLogger, dirRecorder) = TestLoggerProxy.CreateRecording<ConfigProvider>();
        ConfigProvider dirFailureProvider = new(
            dirLogger,
            static () => throw new InvalidOperationException("Simulated assembly-dir boom"),
            static (_, _) => throw new Xunit.Sdk.XunitException("loadSettings must not run when resolveModDirectory throws."));

        Assert.Equal(AppContext.BaseDirectory, dirFailureProvider.ModDirectory);
        Assert.Equal(PresetName.Balanced, dirFailureProvider.Settings.Preset);
        Assert.True(dirFailureProvider.Settings.Enabled);
        string dirErr = Assert.Single(dirRecorder.Capture.Errors);
        Assert.Contains("Simulated assembly-dir boom", dirErr, StringComparison.Ordinal);

        // 3. Null logger during exception -> never throws NullReferenceException and still falls back cleanly
        ConfigProvider nullLoggerProvider = new(
            logger: null,
            static () => string.Empty,
            static (_, _) => throw new InvalidOperationException("Null-logger boom"));

        Assert.Equal(AppContext.BaseDirectory, nullLoggerProvider.ModDirectory);
        Assert.Equal(PresetName.Balanced, nullLoggerProvider.Settings.Preset);
        Assert.True(nullLoggerProvider.Settings.Enabled);
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private static string StripJsoncToJson(string jsonc)
    {
        JsonDocumentOptions opts = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        JsonNode node = JsonNode.Parse(jsonc, nodeOptions: null, opts)
                        ?? throw new JsonException("JSONC parsed to null.");
        return node.ToJsonString();
    }

    private static bool RunPwshTestJson(string json, string schemaFilePath)
    {
        string tempJsonPath = Path.Combine(Path.GetTempPath(), $"boobs_schema_test_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempJsonPath, json, new UTF8Encoding(false));
            string cmd = $"$ErrorActionPreference='SilentlyContinue'; $ok = Test-Json -Path '{tempJsonPath.Replace("'", "''", StringComparison.Ordinal)}' -SchemaFile '{schemaFilePath.Replace("'", "''", StringComparison.Ordinal)}'; if ($ok) {{ exit 0 }} else {{ exit 1 }}";
            ProcessStartInfo psi = new("pwsh", $"-NoProfile -NonInteractive -Command \"{cmd}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start pwsh.");
            _ = proc.StandardOutput.ReadToEnd();
            _ = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            return proc.ExitCode == 0;
        }
        finally
        {
            if (File.Exists(tempJsonPath))
            {
                File.Delete(tempJsonPath);
            }
        }
    }

    private static void AssertPwshTestJsonCases(IReadOnlyList<(string Label, string Json, string SchemaPath, bool ExpectedValid)> cases)
    {
        using TempDir batchDir = new();
        StringBuilder script = new();
        script.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        script.AppendLine("$failures = @()");

        for (int i = 0; i < cases.Count; i++)
        {
            var (label, json, schemaPath, expected) = cases[i];
            string jsonPath = Path.Combine(batchDir.Path, $"case_{i}.json");
            File.WriteAllText(jsonPath, json, new UTF8Encoding(false));
            string escapedJsonPath = jsonPath.Replace("'", "''", StringComparison.Ordinal);
            string escapedSchemaPath = schemaPath.Replace("'", "''", StringComparison.Ordinal);
            string escapedLabel = label.Replace("'", "''", StringComparison.Ordinal);
            string expectedLiteral = expected ? "$true" : "$false";
            script.AppendLine(CultureInfo.InvariantCulture, $"$ok = [bool](Test-Json -Path '{escapedJsonPath}' -SchemaFile '{escapedSchemaPath}')");
            script.AppendLine(CultureInfo.InvariantCulture, $"if ($ok -ne {expectedLiteral}) {{ $failures += '{escapedLabel} (expected={expected}, actual=' + $ok + ')' }}");
        }

        script.AppendLine("if ($failures.Count -gt 0) { $failures -join '; '; exit 1 }");
        string scriptPath = Path.Combine(batchDir.Path, "run_cases.ps1");
        File.WriteAllText(scriptPath, script.ToString(), new UTF8Encoding(false));

        ProcessStartInfo psi = new("pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed starting pwsh.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"pwsh Test-Json batch failed: {stdout} {stderr}".Trim());
    }

    private static void CollectPatterns(JsonElement element, List<string> patterns)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (prop.Name == "pattern" && prop.Value.ValueKind == JsonValueKind.String)
                    {
                        patterns.Add(prop.Value.GetString()!);
                    }
                    else
                    {
                        CollectPatterns(prop.Value, patterns);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectPatterns(item, patterns);
                }
                break;
        }
    }

    private static void CollectRefs(JsonNode? node, List<string> refs)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, child) in obj)
                {
                    if (name == "$ref" && child is JsonValue val && val.TryGetValue<string>(out string? refStr))
                    {
                        refs.Add(refStr);
                    }
                    else
                    {
                        CollectRefs(child, refs);
                    }
                }
                break;
            case JsonArray arr:
                foreach (JsonNode? item in arr)
                {
                    CollectRefs(item, refs);
                }
                break;
        }
    }

    private static void AssertTypedMultiplierObjectSchema(
        JsonObject schemaObj,
        JsonObject defs,
        HashSet<string> expectedKeys,
        string label)
    {
        const string expectedRef = "#/$defs/nullableNonNegativeNumber";
        JsonObject nullableNumberDef = defs["nullableNonNegativeNumber"]?.AsObject()
            ?? throw new Xunit.Sdk.XunitException("Schema is missing '$defs.nullableNonNegativeNumber'.");
        string[] defTypes = [.. nullableNumberDef["type"]!.AsArray().Select(static t => t!.GetValue<string>())];
        Assert.Equal(["number", "null"], defTypes);
        Assert.Equal(0.0, nullableNumberDef["minimum"]!.GetValue<double>());

        Assert.NotNull(schemaObj["propertyNames"]);
        JsonObject additionalProps = schemaObj["additionalProperties"]?.AsObject()
            ?? throw new Xunit.Sdk.XunitException($"{label} is missing 'additionalProperties'.");
        Assert.Equal(expectedRef, additionalProps["$ref"]?.GetValue<string>());

        JsonObject typedProps = schemaObj["properties"]?.AsObject()
            ?? throw new Xunit.Sdk.XunitException($"{label} is missing typed 'properties'.");

        HashSet<string> actualKeys = [.. typedProps.Select(static kv => kv.Key)];
        Assert.Equal(expectedKeys, actualKeys);

        foreach (string key in expectedKeys)
        {
            JsonObject entry = typedProps[key]!.AsObject();
            Assert.Equal(expectedRef, entry["$ref"]?.GetValue<string>());
            Assert.False(string.IsNullOrWhiteSpace(entry["description"]?.GetValue<string>()), $"{label}.properties.{key} is missing a description.");
        }
    }

    private static string NormalizeLineEndings(string s) => s.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static TempDir CreateMinimalReleaseValidationFixture()
    {
        TempDir dir = new();
        Directory.CreateDirectory(Path.Combine(dir.Path, ".github", "ISSUE_TEMPLATE"));
        Directory.CreateDirectory(Path.Combine(dir.Path, "BOOBS", "Core"));
        Directory.CreateDirectory(Path.Combine(dir.Path, "data"));
        Directory.CreateDirectory(Path.Combine(dir.Path, "schemas"));

        File.Copy(Path.Combine(RepoRoot, "release.ps1"), Path.Combine(dir.Path, "release.ps1"));
        File.Copy(Path.Combine(RepoRoot, ".github", "ISSUE_TEMPLATE", "bug_report.yml"), Path.Combine(dir.Path, ".github", "ISSUE_TEMPLATE", "bug_report.yml"));
        File.Copy(Path.Combine(RepoRoot, "config.jsonc"), Path.Combine(dir.Path, "config.jsonc"));
        File.Copy(Path.Combine(RepoRoot, "data", "ammo_catalog.jsonc"), Path.Combine(dir.Path, "data", "ammo_catalog.jsonc"));
        File.Copy(Path.Combine(RepoRoot, "schemas", "config.schema.json"), Path.Combine(dir.Path, "schemas", "config.schema.json"));
        File.Copy(Path.Combine(RepoRoot, "schemas", "config.user.schema.json"), Path.Combine(dir.Path, "schemas", "config.user.schema.json"));
        File.Copy(Path.Combine(RepoRoot, "schemas", "ammo_catalog.schema.json"), Path.Combine(dir.Path, "schemas", "ammo_catalog.schema.json"));
        File.Copy(Path.Combine(RepoRoot, "BOOBS", "BOOBS.csproj"), Path.Combine(dir.Path, "BOOBS", "BOOBS.csproj"));
        File.Copy(Path.Combine(RepoRoot, "BOOBS", "Core", "BoobsConstants.cs"), Path.Combine(dir.Path, "BOOBS", "Core", "BoobsConstants.cs"));
        File.Copy(Path.Combine(RepoRoot, "BOOBS", "BoobsPlugin.cs"), Path.Combine(dir.Path, "BOOBS", "BoobsPlugin.cs"));
        File.Copy(Path.Combine(RepoRoot, "README.md"), Path.Combine(dir.Path, "README.md"));
        File.Copy(Path.Combine(RepoRoot, "CHANGELOG.md"), Path.Combine(dir.Path, "CHANGELOG.md"));
        return dir;
    }

    private static (int ExitCode, string Output) RunReleaseScriptValidation(string fixtureRoot) =>
        RunReleaseScriptArgs(fixtureRoot, "-SkipTests");

    private static (int ExitCode, string Output) RunReleaseScriptArgs(string fixtureRoot, params string[] args)
    {
        string scriptPath = Path.Combine(fixtureRoot, "release.ps1");
        ProcessStartInfo psi = new("pwsh")
        {
            WorkingDirectory = fixtureRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed starting pwsh.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout + "\n" + stderr);
    }
}
