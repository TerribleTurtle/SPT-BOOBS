using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using BOOBS.Catalog;
using BOOBS.Core;
using BOOBS.Features;
using BOOBS.Loot;
using BOOBS.Tests.Fixtures;
using SPTarkov.Server.Core.Generators.Loot;
using SPTarkov.Server.Core.Helpers.InRaid;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Items;
using SPTarkov.Server.Core.Services.Server;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Json;
using Xunit.Abstractions;
using IoPath = System.IO.Path;

namespace BOOBS.Tests;

/// <summary>
/// Empirical balance verification and reporting against live SPT 5.0 data comparing
/// Vanilla EFT, Jehree's Classic (v3.2.1), and v4.0.0 level-scaled presets across
/// wipe milestones and all 18 playable maps, including per-round AP economics,
/// lossless mixed-spot invariants, and symmetric Monte Carlo verification with mean +/- SE.
/// </summary>
public sealed class BalanceSimulationTests(ITestOutputHelper output)
{
    private static readonly (string MapId, string FriendlySlug, string LocationProp)[] PlayableMaps =
    [
        ("bigmap", "customs", nameof(LocationTable.Bigmap)),
        ("rezervbase", "reserve", nameof(LocationTable.RezervBase)),
        ("tarkovstreets", "streets", nameof(LocationTable.TarkovStreets)),
        ("woods", "woods", nameof(LocationTable.Woods)),
        ("shoreline", "shoreline", nameof(LocationTable.Shoreline)),
        ("interchange", "interchange", nameof(LocationTable.Interchange)),
        ("lighthouse", "lighthouse", nameof(LocationTable.Lighthouse)),
        ("laboratory", "laboratory", nameof(LocationTable.Laboratory)),
        ("laboratory_dark", "laboratory_dark", nameof(LocationTable.LaboratoryDark)),
        ("laboratory_event", "laboratory_event", nameof(LocationTable.LaboratoryEvent)),
        ("labyrinth", "labyrinth", nameof(LocationTable.Labyrinth)),
        ("sandbox", "ground_zero", nameof(LocationTable.Sandbox)),
        ("sandbox_high", "ground_zero_high", nameof(LocationTable.SandboxHigh)),
        ("factory4_day", "factory_day", nameof(LocationTable.Factory4Day)),
        ("factory4_night", "factory_night", nameof(LocationTable.Factory4Night)),
        ("factory_event", "factory_event", nameof(LocationTable.FactoryEvent)),
        ("icebreaker", "icebreaker", nameof(LocationTable.Icebreaker)),
        ("terminal", "terminal", nameof(LocationTable.Terminal))
    ];

    [SptDataFact]
    public async Task LiveSptData_EmpiricalBalanceAudit_VanillaVsClassicVsPresetsAcrossLevels()
    {
        string sptDataRoot = SptDatabaseLoader.GetLiveSptDataPathOrThrow();
        BoobsTestEnvironment env = SptDatabaseLoader.CreateLiveEnvironment(sptDataRoot);
        JsonUtil jsonUtil = SptDatabaseLoader.CreateSptJsonUtil();
        LocationConfig locationConfig = jsonUtil.DeserializeFromFile<LocationConfig>(
            IoPath.Combine(sptDataRoot, "configs", "location.json"))
            ?? throw new InvalidDataException("Failed to deserialize live configs/location.json.");
        TemplateTraversal traversal = new(env.TemplateTable.Items);

        ResolvedSettings balancedBase = ConfigLoader.Resolve(new BoobsConfig
        {
            Enabled = true,
            Preset = nameof(PresetName.Balanced),
            EnableAutoDiscovery = true
        });
        AmmoCatalogService catalogService = new(
            new StubConfigProvider(balancedBase),
            env.TemplateTable,
            TestLoggerProxy.CreateNoOp<AmmoCatalogService>());
        catalogService.HydrateOrCatchUp();
        LootWeightCalculator weightCalc = new(catalogService);

        StringBuilder sb = new();
        sb.AppendLine("# BOOBS v4.0.0 Empirical Balance Audit (Live SPT 5.0 SPT_Data)");
        sb.AppendLine();

        // ---------------------------------------------------------------------
        // 1. VANILLA SPT 5.0 BASELINE & LOSSLESS MIXED-SPOT MODEL (ALL 18 MAPS)
        // ---------------------------------------------------------------------
        Dictionary<string, double> vanillaCaliberWeight = new(StringComparer.OrdinalIgnoreCase);
        double[] vanillaBoxPenBuckets = new double[5];
        double[] vanillaRoundPenBuckets = new double[5];
        double vanillaTotalBoxWeight = 0.0;

        Dictionary<string, (int PureSpots, int MixedSpots, int BlacklistedSpots, double VanillaBoxes, double Boobs10x, double Boobs075x, double Boobs140x, double NonAmmoDriftMax)> mapStats = [];

        foreach ((string mapId, string slug, _) in PlayableMaps)
        {
            string loosePath = IoPath.Combine(sptDataRoot, "database", "locations", mapId, "looseLoot.json");
            LooseLoot looseLoot = jsonUtil.DeserializeFromFile<LooseLoot>(loosePath)
                ?? throw new InvalidDataException($"Failed to deserialize {loosePath}.");

            int pureSpots = 0, mixedSpots = 0, blacklistedSpots = 0;
            double expVanilla = 0.0, exp10 = 0.0, exp075 = 0.0, exp140 = 0.0;
            double maxNonAmmoDrift = 0.0;

            foreach (Spawnpoint sp in looseLoot.Spawnpoints ?? [])
            {
                if (sp?.Template?.Items == null)
                {
                    continue;
                }

                bool hasBlacklisted = false;
                bool hasRootAmmoBox = false;
                Dictionary<string, MongoId> keyToRootTpl = new(StringComparer.Ordinal);
                HashSet<string> ammoBoxKeys = new(StringComparer.Ordinal);

                foreach (SptLootItem item in sp.Template.Items)
                {
                    if (item == null || item.Template.IsEmpty)
                    {
                        continue;
                    }

                    if (BoobsConstants.DefaultSpawnpointItemBlacklist.Contains(item.Template)
                        || BoobsConstants.DefaultSpawnpointItemBlacklist.Any(b => traversal.IsDescendantOf(item.Template, b)))
                    {
                        hasBlacklisted = true;
                    }

                    if (string.IsNullOrEmpty(item.ParentId))
                    {
                        string joinKey = !string.IsNullOrEmpty(item.ComposedKey) ? item.ComposedKey : item.Id.ToString();
                        if (!string.IsNullOrEmpty(joinKey))
                        {
                            keyToRootTpl[joinKey] = item.Template;
                        }

                        if (item.Template == BoobsConstants.AmmoBoxBaseclassId
                            || traversal.IsDescendantOf(item.Template, BoobsConstants.AmmoBoxBaseclassId))
                        {
                            hasRootAmmoBox = true;
                            if (!string.IsNullOrEmpty(joinKey))
                            {
                                ammoBoxKeys.Add(joinKey);
                            }
                        }
                    }
                }

                if (!hasRootAmmoBox)
                {
                    continue;
                }

                if (hasBlacklisted)
                {
                    blacklistedSpots++;
                    continue;
                }

                bool isAlways = sp.Template.IsAlwaysSpawn == true;
                double pBase = isAlways ? 1.0 : Math.Clamp(sp.Probability ?? 0.0, 0.0, 1.0);
                LooseLootItemDistribution[] dists = sp.ItemDistribution?.ToArray() ?? [];

                double wAmmo = 0.0;
                double wOther = 0.0;
                foreach (LooseLootItemDistribution d in dists)
                {
                    double rel = Math.Max(0.0, d.RelativeProbability ?? 0.0);
                    if (rel <= 0.0)
                    {
                        continue;
                    }

                    string key = d.ComposedKey?.Key ?? string.Empty;
                    if (ammoBoxKeys.Contains(key))
                    {
                        wAmmo += rel;
                    }
                    else
                    {
                        wOther += rel;
                    }
                }

                double wTotal = wAmmo + wOther;
                if (wTotal <= 0.0 || wAmmo <= 0.0)
                {
                    continue;
                }

                if (wOther > 0.0)
                {
                    mixedSpots++;
                }
                else
                {
                    pureSpots++;
                }

                double vanillaAmmoProb = pBase * (wAmmo / wTotal);
                double vanillaOtherProb = pBase * (wOther / wTotal);
                expVanilla += vanillaAmmoProb;

                // Compute exact post-transform ammo probability & verify 0.0 non-ammo drift across M = 0.75, 1.0, 1.40.
                exp075 += ComputePostTransformAmmoProb(isAlways, pBase, wOther, wAmmo, 0.75, out double other075);
                exp10 += ComputePostTransformAmmoProb(isAlways, pBase, wOther, wAmmo, 1.00, out double other10);
                exp140 += ComputePostTransformAmmoProb(isAlways, pBase, wOther, wAmmo, 1.40, out double other140);
                maxNonAmmoDrift = Math.Max(maxNonAmmoDrift, Math.Abs(other075 - vanillaOtherProb));
                maxNonAmmoDrift = Math.Max(maxNonAmmoDrift, Math.Abs(other10 - vanillaOtherProb));
                maxNonAmmoDrift = Math.Max(maxNonAmmoDrift, Math.Abs(other140 - vanillaOtherProb));

                // Accumulate Vanilla box & round penetration distribution.
                foreach (LooseLootItemDistribution d in dists)
                {
                    double rel = Math.Max(0.0, d.RelativeProbability ?? 0.0);
                    string key = d.ComposedKey?.Key ?? string.Empty;
                    if (rel <= 0.0 || !ammoBoxKeys.Contains(key) || !keyToRootTpl.TryGetValue(key, out MongoId boxTplId))
                    {
                        continue;
                    }

                    double itemExpected = pBase * (rel / wTotal);
                    vanillaTotalBoxWeight += itemExpected;

                    if (TryResolveVanillaBoxBullet(env.TemplateTable.Items, boxTplId, out TemplateItem? bulletTpl, out int boxRounds))
                    {
                        string cal = NormalizeCaliberDisplay(bulletTpl!.Properties?.Caliber);
                        vanillaCaliberWeight[cal] = vanillaCaliberWeight.GetValueOrDefault(cal) + itemExpected;
                        int bracket = GetPenBracketIndex(bulletTpl.Properties?.PenetrationPower ?? 0);
                        vanillaBoxPenBuckets[bracket] += itemExpected;
                        vanillaRoundPenBuckets[bracket] += itemExpected * Math.Max(1, boxRounds);
                    }
                }
            }

            Assert.True(maxNonAmmoDrift <= 1e-12, $"Non-ammo loot drift detected on {slug}: {maxNonAmmoDrift:E}.");
            mapStats[slug] = (pureSpots, mixedSpots, blacklistedSpots, expVanilla, exp10, exp075, exp140, maxNonAmmoDrift);
        }

        sb.AppendLine("## 1. Per-Map Active Spots & Lossless Expected Ammo-Box Draws (All 18 Maps)");
        sb.AppendLine("| Map | Pure Spots | Mixed Spots | Blacklisted | Vanilla Exp. | BOOBS 1.0x | BOOBS Hardcore 0.75x | BOOBS Abundant 1.4x |");
        sb.AppendLine("| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: |");
        foreach ((_, string slug, _) in PlayableMaps)
        {
            var m = mapStats[slug];
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {slug} | {m.PureSpots} | {m.MixedSpots} | {m.BlacklistedSpots} | {m.VanillaBoxes:F1} | {m.Boobs10x:F1} | {m.Boobs075x:F1} | {m.Boobs140x:F1} |"));
        }

        // Assert exact 1.0x parity with Vanilla expected ammo box draws
        // plus active-spot coverage across all 17 ammo-bearing maps (icebreaker has 0 vanilla ammo-box spots in SPT 5.0)
        // and monotonic spawn-chance scaling (0.75x <= 1.0x <= 1.40x) across all 18 maps.
        foreach ((_, string slug, _) in PlayableMaps)
        {
            var m = mapStats[slug];
            if (string.Equals(slug, "icebreaker", StringComparison.Ordinal))
            {
                Assert.Equal(0, m.PureSpots + m.MixedSpots);
            }
            else
            {
                Assert.True(m.PureSpots + m.MixedSpots > 0, $"Expected at least one active ammo-box spawnpoint on {slug}.");
            }
            Assert.Equal(m.VanillaBoxes, m.Boobs10x, precision: 6);
            Assert.True(
                m.Boobs075x <= m.Boobs10x + 1e-9 && m.Boobs10x <= m.Boobs140x + 1e-9,
                $"Expected monotonic spawn scaling on {slug}: 0.75x={m.Boobs075x:F4}, 1.0x={m.Boobs10x:F4}, 1.40x={m.Boobs140x:F4}.");
        }

        // ---------------------------------------------------------------------
        // 2. PENETRATION BRACKETS (BOTH PER-BOX AND PER-ROUND ECONOMICS!)
        // ---------------------------------------------------------------------
        sb.AppendLine();
        sb.AppendLine("## 2. Penetration Bracket & Per-Round AP Economics (Vanilla vs. Classic vs. v4.0.0 Presets)");
        sb.AppendLine("| Source / Preset @ Level | Pen <20 | Pen 20-29 | Pen 30-39 | Pen 40-49 | Pen 50+ | 40+ Pen (Boxes) | 40+ Pen (Rounds) | Avg Rounds/Box |");
        sb.AppendLine("| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |");

        double vBoxSum = vanillaBoxPenBuckets.Sum();
        double vRoundSum = vanillaRoundPenBuckets.Sum();
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| Vanilla SPT 5.0 (flat) | {Pct(vanillaBoxPenBuckets[0], vBoxSum)} | {Pct(vanillaBoxPenBuckets[1], vBoxSum)} | {Pct(vanillaBoxPenBuckets[2], vBoxSum)} | {Pct(vanillaBoxPenBuckets[3], vBoxSum)} | {Pct(vanillaBoxPenBuckets[4], vBoxSum)} | {Pct(vanillaBoxPenBuckets[3] + vanillaBoxPenBuckets[4], vBoxSum)} | {Pct(vanillaRoundPenBuckets[3] + vanillaRoundPenBuckets[4], vRoundSum)} | {(vBoxSum > 0 ? vRoundSum / vBoxSum : 0.0):F1} |"));

        (string Label, PresetName Preset, int? Level)[] profiles =
        [
            ("Classic (Jehree v3.2.1)", PresetName.Classic, 1),
            ("Hardcore @ Lv 1", PresetName.Hardcore, 1),
            ("Hardcore @ Lv 15", PresetName.Hardcore, 15),
            ("Hardcore @ Lv 30", PresetName.Hardcore, 30),
            ("Hardcore @ Lv 48", PresetName.Hardcore, 48),
            ("Balanced @ Lv 1", PresetName.Balanced, 1),
            ("Balanced @ Lv 10", PresetName.Balanced, 10),
            ("Balanced @ Lv 15", PresetName.Balanced, 15),
            ("Balanced @ Lv 24", PresetName.Balanced, 24),
            ("Balanced @ Lv 32", PresetName.Balanced, 32),
            ("Balanced @ Lv 42", PresetName.Balanced, 42),
            ("Abundant @ Lv 1", PresetName.Abundant, 1),
            ("Abundant @ Lv 18", PresetName.Abundant, 18),
            ("Abundant @ Lv 36", PresetName.Abundant, 36)
        ];

        Dictionary<string, double> balancedPen40ByLevel = [];
        Dictionary<string, double> balancedPen40RoundsByLevel = [];
        Dictionary<string, double> hardcorePen40ByLevel = [];
        Dictionary<string, double> abundantPen40ByLevel = [];

        foreach ((string label, PresetName preset, int? level) in profiles)
        {
            ResolvedSettings cfg = ConfigLoader.Resolve(new BoobsConfig { Enabled = true, Preset = preset.ToString(), EnableAutoDiscovery = true });
            WeightedLootPool pool = weightCalc.ComputePool(cfg, level);

            double[] boxBuckets = new double[5];
            double[] roundBuckets = new double[5];
            foreach (WeightedAmmoBoxEntry entry in pool.AmmoBoxes)
            {
                int pen = env.TemplateTable.Items.TryGetValue(entry.Box.BulletId, out TemplateItem? tpl)
                    ? (tpl.Properties?.PenetrationPower ?? 0)
                    : 0;
                int bracket = GetPenBracketIndex(pen);
                boxBuckets[bracket] += entry.Weight;
                roundBuckets[bracket] += entry.Weight * Math.Max(1, entry.Box.BulletCount);
            }

            double boxSum = boxBuckets.Sum();
            double roundSum = roundBuckets.Sum();
            Assert.True(boxSum > 0.0 && roundSum > 0.0, $"Expected positive weighted ammo pool for {label}.");

            double pen40BoxPct = 100.0 * (boxBuckets[3] + boxBuckets[4]) / boxSum;
            double pen40RoundPct = 100.0 * (roundBuckets[3] + roundBuckets[4]) / roundSum;
            if (level.HasValue)
            {
                string lvKey = $"Lv{level.Value}";
                switch (preset)
                {
                    case PresetName.Balanced:
                        balancedPen40ByLevel[lvKey] = pen40BoxPct;
                        balancedPen40RoundsByLevel[lvKey] = pen40RoundPct;
                        break;
                    case PresetName.Hardcore:
                        hardcorePen40ByLevel[lvKey] = pen40BoxPct;
                        break;
                    case PresetName.Abundant:
                        abundantPen40ByLevel[lvKey] = pen40BoxPct;
                        break;
                }
            }

            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {label} | {Pct(boxBuckets[0], boxSum)} | {Pct(boxBuckets[1], boxSum)} | {Pct(boxBuckets[2], boxSum)} | {Pct(boxBuckets[3], boxSum)} | {Pct(boxBuckets[4], boxSum)} | {pen40BoxPct:F1}% | {pen40RoundPct:F1}% | {(roundSum / boxSum):F1} |"));
        }

        Assert.True(balancedPen40ByLevel["Lv1"] < balancedPen40ByLevel["Lv10"]);
        Assert.True(balancedPen40ByLevel["Lv10"] < balancedPen40ByLevel["Lv15"]);
        Assert.True(balancedPen40ByLevel["Lv15"] < balancedPen40ByLevel["Lv24"]);
        Assert.True(balancedPen40ByLevel["Lv24"] < balancedPen40ByLevel["Lv42"]);
        Assert.True(balancedPen40RoundsByLevel["Lv1"] < balancedPen40RoundsByLevel["Lv24"]);
        Assert.True(balancedPen40RoundsByLevel["Lv24"] < balancedPen40RoundsByLevel["Lv42"]);

        Assert.True(hardcorePen40ByLevel["Lv1"] < hardcorePen40ByLevel["Lv15"]);
        Assert.True(hardcorePen40ByLevel["Lv15"] < hardcorePen40ByLevel["Lv30"]);
        Assert.True(hardcorePen40ByLevel["Lv30"] < hardcorePen40ByLevel["Lv48"]);

        Assert.True(abundantPen40ByLevel["Lv1"] < abundantPen40ByLevel["Lv18"]);
        Assert.True(abundantPen40ByLevel["Lv18"] < abundantPen40ByLevel["Lv36"]);

        Assert.True(hardcorePen40ByLevel["Lv1"] < balancedPen40ByLevel["Lv1"]);
        Assert.True(balancedPen40ByLevel["Lv1"] < abundantPen40ByLevel["Lv1"]);

        // ---------------------------------------------------------------------
        // 3. TOP CALIBER & ITEM SANITY CHECK ON BALANCED (Lv 1 vs Lv 24 vs Lv 42)
        // ---------------------------------------------------------------------
        sb.AppendLine();
        sb.AppendLine("## 3. Balanced Caliber & Top-10 Box Sanity Check (Post-Fix)");
        foreach (int lv in new[] { 1, 24, 42 })
        {
            WeightedLootPool pool = weightCalc.ComputePool(balancedBase, lv);
            double total = pool.AmmoBoxes.Sum(static e => e.Weight) + pool.LooseItems.Sum(static e => e.Weight);

            var calShares = pool.AmmoBoxes
                .GroupBy(static e => e.Box.Caliber, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Caliber: g.Key, BoxCount: g.Count(), Weight: g.Sum(static x => x.Weight)))
                .OrderByDescending(static x => x.Weight)
                .ToArray();

            var topItems = pool.AmmoBoxes
                .Select(e => (Name: $"{e.Box.Key} [{e.Box.Tier}, x{e.Box.BulletCount}]", e.Weight))
                .Concat(pool.LooseItems.Select(e => (Name: $"{e.Item.Key} [{e.Item.Category}/{e.Item.Tier}]", e.Weight)))
                .OrderByDescending(static x => x.Weight)
                .Take(10)
                .ToArray();

            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"### Balanced @ Level {lv}"));
            sb.AppendLine("Top 8 calibers: " + string.Join(", ", calShares.Take(8).Select(c =>
                string.Create(CultureInfo.InvariantCulture, $"{c.Caliber} {100.0 * c.Weight / total:F1}% ({c.BoxCount} boxes)"))));
            sb.AppendLine("Top 10 items: " + string.Join("; ", topItems.Select(x =>
                string.Create(CultureInfo.InvariantCulture, $"{x.Name} ({100.0 * x.Weight / total:F2}%)"))));

            // Verify 6_8x51_FMJ is NO LONGER in the Top 10 most common boxes!
            Assert.True(total > 0.0);
            Assert.NotEmpty(calShares);
            Assert.DoesNotContain(topItems, static x => x.Name.StartsWith("6_8x51_", StringComparison.Ordinal));
            sb.AppendLine();
        }

        // ---------------------------------------------------------------------
        // 4. SYMMETRIC LIVE LocationLootGenerator MONTE CARLO (MEAN +/- SE)
        // ---------------------------------------------------------------------
        string? outPath = Environment.GetEnvironmentVariable("BOOBS_BALANCE_REPORT_PATH");
        int raidsPerBucket = ResolveSimulationRaidCount(hasReportOutputPath: !string.IsNullOrWhiteSpace(outPath));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"## 4. Symmetric Live LocationLootGenerator {raidsPerBucket}-Raid Simulation (Mean +/- SE)"));
        sb.AppendLine("| Map | Mode | Total Loose Spots | All Ammo Boxes | 40+ Pen Boxes | 40+ Pen Rounds | Grenades/UGL/Flares |");
        sb.AppendLine("| :--- | :--- | :---: | :---: | :---: | :---: | :---: |");

        await RunSymmetricMonteCarloAsync(sptDataRoot, jsonUtil, locationConfig, raidsPerBucket, sb);

        string report = sb.ToString();
        output.WriteLine(report);

        if (!string.IsNullOrWhiteSpace(outPath))
        {
            string? dir = IoPath.GetDirectoryName(outPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(outPath, report, new UTF8Encoding(false));
        }

        Assert.True(vanillaTotalBoxWeight > 0.0);
    }

    [SptDataFact]
    public void LiveSptData_DirectLooseLootTransformer_ZeroNonAmmoDriftAcrossAll18Maps()
    {
        string sptDataRoot = SptDatabaseLoader.GetLiveSptDataPathOrThrow();
        BoobsTestEnvironment env = SptDatabaseLoader.CreateLiveEnvironment(sptDataRoot);
        JsonUtil jsonUtil = SptDatabaseLoader.CreateSptJsonUtil();
        TemplateTraversal traversal = new(env.TemplateTable.Items);

        ResolvedSettings balanced = ConfigLoader.Resolve(new BoobsConfig { Enabled = true, Preset = nameof(PresetName.Balanced), EnableAutoDiscovery = true });
        ResolvedSettings hardcore = ConfigLoader.Resolve(new BoobsConfig { Enabled = true, Preset = nameof(PresetName.Hardcore), EnableAutoDiscovery = true });
        ResolvedSettings abundant = ConfigLoader.Resolve(new BoobsConfig { Enabled = true, Preset = nameof(PresetName.Abundant), EnableAutoDiscovery = true });

        AmmoCatalogService catalogService = new(new StubConfigProvider(balanced), env.TemplateTable, TestLoggerProxy.CreateNoOp<AmmoCatalogService>());
        catalogService.HydrateOrCatchUp();
        LootWeightCalculator weightCalc = new(catalogService);
        LooseLootTransformer transformer = new(
            new StubConfigProvider(balanced),
            weightCalc,
            new StubSessionLevelTracker(24),
            env.TemplateTable,
            TestLoggerProxy.CreateNoOp<LooseLootTransformer>());

        int totalCheckedMixedSpots = 0;
        foreach ((string mapId, string slug, _) in PlayableMaps)
        {
            string loosePath = IoPath.Combine(sptDataRoot, "database", "locations", mapId, "looseLoot.json");
            LooseLoot vanillaLoose = jsonUtil.DeserializeFromFile<LooseLoot>(loosePath)
                ?? throw new InvalidDataException($"Failed to deserialize {loosePath}.");

            Dictionary<string, (double ExpectedNonAmmo, HashSet<string> NonAmmoKeys)> vanillaBySpot =
                CaptureVanillaNonAmmoBySpot(vanillaLoose, traversal);
            totalCheckedMixedSpots += vanillaBySpot.Count;

            foreach (ResolvedSettings presetCfg in new[] { hardcore, balanced, abundant })
            {
                LooseLoot transformed = transformer.Transform(mapId, vanillaLoose, presetCfg, partyLevel: 24);
                Dictionary<string, double> postNonAmmoBySpot = ComputePostTransformNonAmmoBySpot(transformed, vanillaBySpot);

                foreach (var (spotKey, (expectedNonAmmo, _)) in vanillaBySpot)
                {
                    double actualNonAmmo = postNonAmmoBySpot.GetValueOrDefault(spotKey, 0.0);
                    double drift = Math.Abs(actualNonAmmo - expectedNonAmmo);
                    Assert.True(
                        drift <= 1e-9,
                        $"Direct LooseLootTransformer non-ammo drift on {slug} ({presetCfg.Preset}) spot '{spotKey}': vanilla={expectedNonAmmo:R}, actual={actualNonAmmo:R}, drift={drift:E}.");
                }
            }
        }

        Assert.True(totalCheckedMixedSpots > 0, "Expected at least one mixed ammo/non-ammo spawnpoint across the 18 live maps.");
    }

    private static Dictionary<string, (double ExpectedNonAmmo, HashSet<string> NonAmmoKeys)> CaptureVanillaNonAmmoBySpot(
        LooseLoot looseLoot,
        TemplateTraversal traversal)
    {
        Dictionary<string, (double ExpectedNonAmmo, HashSet<string> NonAmmoKeys)> result = new(StringComparer.Ordinal);
        Spawnpoint[] spots = looseLoot.Spawnpoints?.ToArray() ?? [];
        for (int idx = 0; idx < spots.Length; idx++)
        {
            Spawnpoint sp = spots[idx];
            if (sp?.Template?.Items == null || sp.ItemDistribution == null)
            {
                continue;
            }

            HashSet<string> ammoBoxKeys = new(StringComparer.Ordinal);
            foreach (SptLootItem item in sp.Template.Items)
            {
                if (item == null || !string.IsNullOrEmpty(item.ParentId) || item.Template.IsEmpty)
                {
                    continue;
                }

                if (item.Template == BoobsConstants.AmmoBoxBaseclassId
                    || traversal.IsDescendantOf(item.Template, BoobsConstants.AmmoBoxBaseclassId))
                {
                    string key = !string.IsNullOrEmpty(item.ComposedKey) ? item.ComposedKey : item.Id.ToString();
                    if (!string.IsNullOrEmpty(key))
                    {
                        ammoBoxKeys.Add(key);
                    }
                }
            }

            if (ammoBoxKeys.Count == 0)
            {
                continue;
            }

            HashSet<string> nonAmmoKeys = new(StringComparer.Ordinal);
            double wAmmo = 0.0;
            double wOther = 0.0;
            foreach (LooseLootItemDistribution dist in sp.ItemDistribution)
            {
                double rel = dist?.RelativeProbability ?? 0.0;
                if (!double.IsFinite(rel) || rel <= 0.0)
                {
                    continue;
                }

                string key = dist?.ComposedKey?.Key ?? string.Empty;
                if (ammoBoxKeys.Contains(key))
                {
                    wAmmo += rel;
                }
                else
                {
                    wOther += rel;
                    nonAmmoKeys.Add(key);
                }
            }

            if (wOther <= 0.0)
            {
                continue;
            }

            double pEff = sp.Template.IsAlwaysSpawn == true ? 1.0 : Math.Clamp(sp.Probability ?? 0.0, 0.0, 1.0);
            string spotKey = $"{sp.Template.Id}@{idx}";
            result[spotKey] = (pEff * (wOther / (wAmmo + wOther)), nonAmmoKeys);
        }

        return result;
    }

    private static Dictionary<string, double> ComputePostTransformNonAmmoBySpot(
        LooseLoot transformed,
        Dictionary<string, (double ExpectedNonAmmo, HashSet<string> NonAmmoKeys)> vanillaBySpot)
    {
        Dictionary<string, double> nonAmmoBySpot = new(StringComparer.Ordinal);
        Spawnpoint[] spots = transformed.Spawnpoints?.ToArray() ?? [];
        for (int idx = 0; idx < spots.Length; idx++)
        {
            Spawnpoint sp = spots[idx];
            if (sp?.Template == null || sp.ItemDistribution == null)
            {
                continue;
            }

            string spotKey = $"{sp.Template.Id}@{idx}";
            if (!vanillaBySpot.TryGetValue(spotKey, out var baseline))
            {
                continue;
            }

            double wOther = 0.0;
            double wTotal = 0.0;
            foreach (LooseLootItemDistribution dist in sp.ItemDistribution)
            {
                double rel = dist?.RelativeProbability ?? 0.0;
                if (!double.IsFinite(rel) || rel <= 0.0)
                {
                    continue;
                }

                wTotal += rel;
                string key = dist?.ComposedKey?.Key ?? string.Empty;
                if (baseline.NonAmmoKeys.Contains(key))
                {
                    wOther += rel;
                }
            }

            double pEff = sp.Template.IsAlwaysSpawn == true ? 1.0 : Math.Clamp(sp.Probability ?? 0.0, 0.0, 1.0);
            nonAmmoBySpot[spotKey] = wTotal > 0.0 ? pEff * (wOther / wTotal) : 0.0;
        }

        return nonAmmoBySpot;
    }

    private static int ResolveSimulationRaidCount(bool hasReportOutputPath)
    {
        string? raw = Environment.GetEnvironmentVariable("BOOBS_SIM_RAIDS");
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 1)
        {
            return Math.Clamp(parsed, 1, 200);
        }

        // Default to 1 raid/bucket so live LocationLootGenerator assertions always execute in standard runs;
        // full multi-raid Mean +/- SE reports use 5 (or explicit BOOBS_SIM_RAIDS up to 200).
        return hasReportOutputPath ? 5 : 1;
    }

    private static double ComputePostTransformAmmoProb(
        bool isAlwaysSpawn,
        double pBase,
        double wOther,
        double wAmmo,
        double mult,
        out double postOtherProb)
    {
        double wTotal = wOther + wAmmo;
        if (wOther <= 0.0)
        {
            postOtherProb = 0.0;
            return isAlwaysSpawn ? 1.0 : Math.Clamp(pBase * mult, 0.0, 1.0);
        }

        double mEff;
        if (isAlwaysSpawn)
        {
            mEff = 1.0;
        }
        else
        {
            double mMax = pBase >= 1.0 || pBase <= 0.0
                ? 1.0
                : 1.0 + (((1.0 - pBase) * wTotal) / (pBase * wAmmo));
            mEff = Math.Clamp(mult, 0.0, mMax);
        }
        double pNew = isAlwaysSpawn ? 1.0 : Math.Clamp(pBase * (wOther + (wAmmo * mEff)) / wTotal, 0.0, 1.0);
        double newTotal = wOther + (wAmmo * mEff);
        postOtherProb = newTotal > 0.0 ? pNew * (wOther / newTotal) : 0.0;
        return newTotal > 0.0 ? pNew * ((wAmmo * mEff) / newTotal) : 0.0;
    }

    private static async Task RunSymmetricMonteCarloAsync(
        string sptDataRoot,
        JsonUtil jsonUtil,
        LocationConfig locationConfig,
        int raidsPerBucket,
        StringBuilder sb)
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateLiveEnvironment(sptDataRoot);
        TemplateTraversal traversal = new(env.TemplateTable.Items);

        Location customs = LoadLocation(sptDataRoot, "bigmap", jsonUtil);
        Location reserve = LoadLocation(sptDataRoot, "rezervbase", jsonUtil);
        Location labyrinth = LoadLocation(sptDataRoot, "labyrinth", jsonUtil);
        LocationTable locTable = TestReflectionHelpers.CreateUninitialized<LocationTable>();
        TestReflectionHelpers.SetInitProperty(locTable, nameof(LocationTable.Bigmap), customs);
        TestReflectionHelpers.SetInitProperty(locTable, nameof(LocationTable.RezervBase), reserve);
        TestReflectionHelpers.SetInitProperty(locTable, nameof(LocationTable.Labyrinth), labyrinth);

        GlobalTable globalTable = SptDatabaseLoader.DeserializeGlobalTableForLoot(
            jsonUtil,
            IoPath.Combine(sptDataRoot, "database", "globals.json"));
        SeasonalEventConfig seasonalEventConfig = jsonUtil.DeserializeFromFile<SeasonalEventConfig>(IoPath.Combine(sptDataRoot, "configs", "seasonalevents.json"))!;
        seasonalEventConfig.EnableSeasonalEventDetection = false;
        seasonalEventConfig.Events = [];
        ItemConfig itemConfig = jsonUtil.DeserializeFromFile<ItemConfig>(IoPath.Combine(sptDataRoot, "configs", "item.json"))!;

        RandomUtil randomUtil = new(TestLoggerProxy.CreateNoOp<RandomUtil>(), env.Cloner);
        InMemoryServerLocalisationService serverLoc = new(randomUtil, env.LocaleService, jsonUtil, env.EnglishLocales);
        ItemFilterService itemFilterService = new(itemConfig);
        Type hbHelperType = typeof(ItemHelper).GetConstructors()[0].GetParameters()[3].ParameterType;
        object hbHelper = RuntimeHelpers.GetUninitializedObject(hbHelperType);
        ItemHelper itemHelper = (ItemHelper)Activator.CreateInstance(
            typeof(ItemHelper),
            [TestLoggerProxy.CreateNoOp<ItemHelper>(), env.TemplateTable, randomUtil, hbHelper, env.ItemBaseClassService, itemFilterService, serverLoc, env.LocaleService, env.Cloner])!;
        PresetHelper presetHelper = new(globalTable, itemHelper, env.Cloner);
        SeasonalEventService seasonalEventService = SptDatabaseLoader.CreateTestSeasonalEventService(seasonalEventConfig);
        LocationLootGenerator lootGenerator = new(
            TestLoggerProxy.CreateNoOp<LocationLootGenerator>(), locTable, randomUtil, itemHelper, presetHelper,
            serverLoc, seasonalEventService, itemFilterService, locationConfig, seasonalEventConfig,
            new CounterTrackerHelper(), env.Cloner);

        // Pre-hydrate catalog so Vanilla & BOOBS share the exact same symmetric explosive/flare ID set.
        ResolvedSettings balanced = ConfigLoader.Resolve(new BoobsConfig { Enabled = true, Preset = nameof(PresetName.Balanced), EnableAutoDiscovery = true });
        StubConfigProvider cfgProvider = new(balanced);
        AmmoCatalogService catalogService = new(cfgProvider, env.TemplateTable, TestLoggerProxy.CreateNoOp<AmmoCatalogService>());
        catalogService.HydrateOrCatchUp();
        HashSet<MongoId> symmetricSpecialIds = catalogService.LooseItems.Select(static x => x.ItemId).ToHashSet();

        (string MapId, string Slug, Location Loc)[] simMaps =
        [
            ("bigmap", "customs", customs),
            ("rezervbase", "reserve", reserve),
            ("labyrinth", "labyrinth", labyrinth)
        ];

        // 1. Vanilla baseline (symmetric counters: all AMMO_BOX roots + all grenades/UGL/flares).
        foreach ((string mapId, string slug, Location loc) in simMaps)
        {
            LooseLoot vanillaSource = loc.LooseLoot!.Value!;
            double[] spots = new double[raidsPerBucket];
            double[] boxes = new double[raidsPerBucket];
            double[] pen40Boxes = new double[raidsPerBucket];
            double[] pen40Rounds = new double[raidsPerBucket];
            double[] specials = new double[raidsPerBucket];

            for (int r = 0; r < raidsPerBucket; r++)
            {
                LooseLoot raidCopy = env.Cloner.Clone(vanillaSource)!;
                List<SpawnpointTemplate> spawned = lootGenerator.GenerateDynamicLoot(raidCopy, loc.StaticAmmo ?? [], mapId);
                MeasureSymmetricRaid(spawned, env.TemplateTable.Items, traversal, null, symmetricSpecialIds,
                    out spots[r], out boxes[r], out _, out pen40Boxes[r], out pen40Rounds[r], out specials[r]);
            }

            Assert.All(spots, s => Assert.True(s > 0.0, $"Expected positive dynamic loot spots for Vanilla on {slug}."));
            Assert.True(boxes.Sum() > 0.0, $"Expected at least one Vanilla ammo box spawned across {raidsPerBucket} raids on {slug}.");
            Assert.All(pen40Boxes, static v => Assert.True(double.IsFinite(v) && v >= 0.0));
            Assert.All(pen40Rounds, static v => Assert.True(double.IsFinite(v) && v >= 0.0));
            Assert.All(specials, static v => Assert.True(double.IsFinite(v) && v >= 0.0));

            sb.AppendLine(CultureInfo.InvariantCulture, $"| {slug} | Vanilla SPT 5.0 | {MeanSe(spots)} | {MeanSe(boxes)} | {MeanSe(pen40Boxes)} | {MeanSe(pen40Rounds)} | {MeanSe(specials)} |");
        }

        // 2. BOOBS Balanced at Level 1, 24, 42 (identical symmetric counters, including any untouched/blacklisted vanilla boxes).
        CustomAmmoBoxService boxService = new(catalogService, env.TemplateTable, env.LocaleTable, env.LocaleService, env.CustomItemService, TestLoggerProxy.CreateNoOp<CustomAmmoBoxService>());
        LootWeightCalculator weightCalc = new(catalogService);
        StubSessionLevelTracker levelTracker = new(1);
        LooseLootTransformer transformer = new(cfgProvider, weightCalc, levelTracker, env.TemplateTable, TestLoggerProxy.CreateNoOp<LooseLootTransformer>());

        BoobsEarlyPlugin early = new(cfgProvider, catalogService, boxService, TestLoggerProxy.CreateNoOp<BoobsEarlyPlugin>());
        BoobsPreSavePlugin preSave = new(cfgProvider, catalogService, boxService, TestLoggerProxy.CreateNoOp<BoobsPreSavePlugin>());
        BoobsLatePlugin late = new(cfgProvider, catalogService, boxService, weightCalc, transformer, locTable, TestLoggerProxy.CreateNoOp<BoobsLatePlugin>());
        await early.OnLoadAsync(CancellationToken.None);
        await preSave.OnLoadAsync(CancellationToken.None);
        await late.OnLoadAsync(CancellationToken.None);

        TemplateTraversal postBoobsTraversal = new(env.TemplateTable.Items);

        foreach (int lv in new[] { 1, 24, 42 })
        {
            levelTracker.Level = lv;
            foreach ((string mapId, string slug, Location loc) in simMaps)
            {
                double[] spots = new double[raidsPerBucket];
                double[] boxes = new double[raidsPerBucket];
                double[] registeredBoobsBoxes = new double[raidsPerBucket];
                double[] pen40Boxes = new double[raidsPerBucket];
                double[] pen40Rounds = new double[raidsPerBucket];
                double[] specials = new double[raidsPerBucket];

                for (int r = 0; r < raidsPerBucket; r++)
                {
                    LooseLoot raidLoot = loc.LooseLoot!.Value!;
                    List<SpawnpointTemplate> spawned = lootGenerator.GenerateDynamicLoot(raidLoot, loc.StaticAmmo ?? [], mapId);
                    MeasureSymmetricRaid(spawned, env.TemplateTable.Items, postBoobsTraversal, boxService, symmetricSpecialIds,
                        out spots[r], out boxes[r], out registeredBoobsBoxes[r], out pen40Boxes[r], out pen40Rounds[r], out specials[r]);
                }

                Assert.All(spots, s => Assert.True(s > 0.0, $"Expected positive dynamic loot spots for BOOBS Balanced @ Lv {lv} on {slug}."));
                Assert.True(boxes.Sum() > 0.0, $"Expected at least one ammo box spawned for BOOBS Balanced @ Lv {lv} on {slug}.");
                Assert.True(registeredBoobsBoxes.Sum() > 0.0, $"Expected registered BOOBS ammo boxes to spawn for Balanced @ Lv {lv} on {slug}.");
                Assert.All(pen40Boxes, static v => Assert.True(double.IsFinite(v) && v >= 0.0));
                Assert.All(pen40Rounds, static v => Assert.True(double.IsFinite(v) && v >= 0.0));
                Assert.All(specials, static v => Assert.True(double.IsFinite(v) && v >= 0.0));

                sb.AppendLine(CultureInfo.InvariantCulture, $"| {slug} | BOOBS Balanced @ Lv {lv} | {MeanSe(spots)} | {MeanSe(boxes)} | {MeanSe(pen40Boxes)} | {MeanSe(pen40Rounds)} | {MeanSe(specials)} |");
            }
        }
    }

    private static void MeasureSymmetricRaid(
        List<SpawnpointTemplate> spawned,
        Dictionary<MongoId, TemplateItem> items,
        TemplateTraversal traversal,
        CustomAmmoBoxService? boxService,
        HashSet<MongoId> specialIds,
        out double totalSpots,
        out double totalBoxes,
        out double registeredBoobsBoxes,
        out double totalPen40Boxes,
        out double totalPen40Rounds,
        out double totalSpecials)
    {
        totalSpots = spawned.Count;
        totalBoxes = 0;
        registeredBoobsBoxes = 0;
        totalPen40Boxes = 0;
        totalPen40Rounds = 0;
        totalSpecials = 0;

        foreach (SpawnpointTemplate sp in spawned)
        {
            SptLootItem? root = sp.Items?.FirstOrDefault(i => i.Id.ToString() == sp.Root)
                ?? sp.Items?.FirstOrDefault(static i => string.IsNullOrEmpty(i.ParentId));
            if (root == null)
            {
                continue;
            }

            if (boxService != null && boxService.RegisteredBoxesById.TryGetValue(root.Template, out RegisteredBoxRecord? regBox))
            {
                totalBoxes++;
                registeredBoobsBoxes++;
                if (items.TryGetValue(regBox.BulletId, out TemplateItem? bTpl)
                    && (bTpl.Properties?.PenetrationPower ?? 0) >= 40)
                {
                    totalPen40Boxes++;
                    totalPen40Rounds += regBox.BulletCount;
                }
            }
            else if (root.Template == BoobsConstants.AmmoBoxBaseclassId
                     || traversal.IsDescendantOf(root.Template, BoobsConstants.AmmoBoxBaseclassId))
            {
                totalBoxes++;
                if (TryResolveVanillaBoxBullet(items, root.Template, out TemplateItem? bTpl, out int boxRounds)
                    && (bTpl!.Properties?.PenetrationPower ?? 0) >= 40)
                {
                    totalPen40Boxes++;
                    totalPen40Rounds += boxRounds;
                }
            }
            else if (specialIds.Contains(root.Template)
                     || traversal.IsDescendantOf(root.Template, BoobsConstants.ThrowWeapBaseclassId))
            {
                totalSpecials++;
            }
        }
    }

    private static string MeanSe(double[] samples)
    {
        if (samples.Length == 0)
        {
            return "0.0 +/- 0.0";
        }

        double mean = samples.Average();
        if (samples.Length == 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{mean:F1} +/- 0.0");
        }

        double sumSq = samples.Sum(x => (x - mean) * (x - mean));
        double se = Math.Sqrt(sumSq / (samples.Length - 1)) / Math.Sqrt(samples.Length);
        return string.Create(CultureInfo.InvariantCulture, $"{mean:F1} +/- {se:F1}");
    }

    private static bool TryResolveVanillaBoxBullet(
        Dictionary<MongoId, TemplateItem> items,
        MongoId boxId,
        out TemplateItem? bulletTpl,
        out int bulletCount)
    {
        bulletTpl = null;
        bulletCount = 1;
        if (!items.TryGetValue(boxId, out TemplateItem? boxTpl))
        {
            return false;
        }

        StackSlot? slot = boxTpl.Properties?.StackSlots?.FirstOrDefault();
        bulletCount = Math.Max(1, (int)Math.Round(slot?.MaxCount ?? 1.0));
        MongoId? bulletId = slot?.Properties?.Filters?
            .FirstOrDefault()?.Filter?
            .FirstOrDefault();

        return bulletId.HasValue && items.TryGetValue(bulletId.Value, out bulletTpl);
    }

    private static int GetPenBracketIndex(int pen) => pen switch
    {
        < 20 => 0,
        < 30 => 1,
        < 40 => 2,
        < 50 => 3,
        _ => 4
    };

    private static string Pct(double part, double total) =>
        total > 0.0
            ? string.Create(CultureInfo.InvariantCulture, $"{100.0 * part / total:F1}%")
            : "0.0%";

    private static string NormalizeCaliberDisplay(string? rawCaliber)
    {
        if (string.IsNullOrWhiteSpace(rawCaliber))
        {
            return "Unknown";
        }

        return rawCaliber.StartsWith("Caliber", StringComparison.OrdinalIgnoreCase)
            ? rawCaliber["Caliber".Length..]
            : rawCaliber;
    }

    private static Location LoadLocation(string sptDataRoot, string mapId, JsonUtil jsonUtil)
    {
        string mapDir = IoPath.Combine(sptDataRoot, "database", "locations", mapId);
        LocationBase locationBase = jsonUtil.DeserializeFromFile<LocationBase>(IoPath.Combine(mapDir, "base.json"))!;
        LooseLoot looseLoot = jsonUtil.DeserializeFromFile<LooseLoot>(IoPath.Combine(mapDir, "looseLoot.json"))!;
        Dictionary<string, IEnumerable<StaticAmmoDetails>> staticAmmo =
            jsonUtil.DeserializeFromFile<Dictionary<string, IEnumerable<StaticAmmoDetails>>>(
                IoPath.Combine(mapDir, "staticAmmo.json")) ?? [];

        Location location = TestReflectionHelpers.CreateUninitialized<Location>();
        TestReflectionHelpers.SetInitProperty(location, nameof(Location.Base), locationBase);
        TestReflectionHelpers.SetInitProperty(location, nameof(Location.LooseLoot), new LazyLoad<LooseLoot>(() => looseLoot, false));
        TestReflectionHelpers.SetInitProperty(location, nameof(Location.StaticAmmo), staticAmmo);
        return location;
    }
}
