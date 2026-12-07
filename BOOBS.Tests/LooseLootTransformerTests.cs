using System.Reflection;
using System.Runtime.CompilerServices;
using BOOBS.Catalog;
using BOOBS.Core;
using BOOBS.Loot;
using BOOBS.Progression;
using BOOBS.Tests.Fixtures;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Json;
using IoPath = System.IO.Path;

namespace BOOBS.Tests;

public sealed class LooseLootTransformerTests
{
    private static readonly string[] PlayableSpt416LocationIds =
    [
        "bigmap",
        "factory4_day",
        "factory4_night",
        "interchange",
        "laboratory",
        "labyrinth",
        "lighthouse",
        "rezervbase",
        "sandbox",
        "sandbox_high",
        "shoreline",
        "tarkovstreets",
        "woods"
    ];

    // =========================================================================
    // 1. DI CONTRACT & CATCH-AND-LOG BOUNDARY SAFETY
    // =========================================================================

    [Fact]
    public void LooseLootTransformer_HasSinglePublicSingletonConstructor_AndRegisterCatchesExceptionsSafely()
    {
        Type type = typeof(LooseLootTransformer);
        Assert.True(typeof(ILooseLootTransformer).IsAssignableFrom(type));

        Injectable? attr = type.GetCustomAttribute<Injectable>();
        Assert.NotNull(attr);
        Assert.Equal(InjectionType.Singleton, attr.InjectionType);

        ConstructorInfo[] publicCtors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        Assert.Single(publicCtors);

        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Balanced) });
        StubConfigProvider cfgProvider = new(settings);
        ThrowingWeightCalculator throwingCalc = new();
        StubSessionLevelTracker levelTracker = new(15);
        ISptLogger<LooseLootTransformer> logger = CapturingLogger<LooseLootTransformer>.Create(out List<string> errors);

        LooseLootTransformer transformer = new(cfgProvider, throwingCalc, levelTracker, env.TemplateTable, logger);

        LooseLoot sourceLoose = new()
        {
            Spawnpoints = [CreateAmmoBoxSpawnpoint("sp_err", 0.5, ItemTpl.AMMOBOX_545X39_BP_30RND)]
        };
        Location location = CreateLocationWithLooseLoot("bigmap", sourceLoose);

        transformer.Register("bigmap", location);
        LooseLoot? result = location.LooseLoot!.Value;

        Assert.Same(sourceLoose, result);
        Assert.Single(errors);
        Assert.Contains("Simulated calculator failure", errors[0], StringComparison.Ordinal);
    }

    // =========================================================================
    // 2. ROOT-ONLY SPOT FILTERING & BLACKLIST ANCESTOR TRAVERSAL
    // =========================================================================

    [Fact]
    public void LooseLootTransformer_FiltersStrictlyOnRootItems_ProtectsWeaponRacksAndBlacklistedAncestors()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        AddBlacklistHierarchyTemplates(env, out MongoId keycardChildId, out MongoId containerChildId);

        ResolvedSettings defaultSettings = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Classic),
            IncludeLooseAmmoSpawnpoints = false
        });
        ResolvedSettings includeLooseSettings = defaultSettings with { IncludeLooseAmmoSpawnpoints = true };

        (LooseLootTransformer transformer, WeightedLootPool expectedPool) = CreateSyntheticTransformer(env, defaultSettings);
        MongoId bp545BulletId = env.TemplateTable.Items.Keys.First(id =>
            env.TemplateTable.Items[id].Parent == BoobsConstants.AmmoBaseclassId);
        MongoId weaponId = new("a00000000000000000000002");
        MongoId magId = new("a00000000000000000000001");

        // 1. Standard root ammo-box spot -> MATCHED
        Spawnpoint ammoBoxSpot = CreateAmmoBoxSpawnpoint("sp_ammo_box", 0.40, ItemTpl.AMMOBOX_545X39_BP_30RND);

        // 2. True root-level loose-round-only spot -> ONLY matched when includeLooseAmmoSpawnpoints == true
        Spawnpoint looseRoundSpot = CreateLooseRoundSpawnpoint("sp_loose_round", 0.35, bp545BulletId);

        // 3. Weapon rack with child magazine + grandchild cartridge (ParentId != null) -> NEVER matched!
        Spawnpoint weaponRackSpot = CreateWeaponWithChildAmmoSpawnpoint("sp_weapon_rack", 0.50, weaponId, magId, bp545BulletId);

        // 4. Blacklisted Marked Room spot (root ammo box + descendant of Keycard baseclass) -> NEVER matched!
        Spawnpoint blacklistedKeySpot = CreateMixedAmmoBoxAndItemSpawnpoint("sp_marked_key", 0.60, ItemTpl.AMMOBOX_545X39_BP_30RND, keycardChildId, isChildItem: false);

        // 5. Blacklisted container spot (root ammo box + child descendant of SimpleContainer baseclass) -> NEVER matched!
        Spawnpoint blacklistedContainerSpot = CreateMixedAmmoBoxAndItemSpawnpoint("sp_container_child", 0.60, ItemTpl.AMMOBOX_545X39_BP_30RND, containerChildId, isChildItem: true);

        // 6. Forced quest/event spawnpoint -> ALWAYS preserved untouched
        Spawnpoint forcedSpot = CreateAmmoBoxSpawnpoint("sp_forced_quest", 1.0, ItemTpl.AMMOBOX_545X39_BP_30RND);

        LooseLoot source = new()
        {
            SpawnpointsForced = [forcedSpot],
            Spawnpoints = [ammoBoxSpot, looseRoundSpot, weaponRackSpot, blacklistedKeySpot, blacklistedContainerSpot]
        };

        // Pass A: includeLooseAmmoSpawnpoints = false -> ONLY sp_ammo_box matched
        LooseLoot resDefault = transformer.TransformWithStats("bigmap", source, defaultSettings, partyLevel: null, out LooseLootTransformer.TransformStats statsDefault);
        Assert.Equal(1, statsDefault.MatchedAmmoBoxSpots);
        Assert.Equal(0, statsDefault.MatchedLooseRoundOnlySpots);
        Assert.Equal(2, statsDefault.BlacklistedCandidateSpots);
        Assert.Same(source.SpawnpointsForced, resDefault.SpawnpointsForced);

        Spawnpoint[] defaultSpots = resDefault.Spawnpoints!.ToArray();
        Assert.Equal(5, defaultSpots.Length);
        Assert.Equal(expectedPool.TotalCount, defaultSpots[0].ItemDistribution!.Count());
        Assert.Single(defaultSpots[1].ItemDistribution!); // looseRoundSpot untouched
        Assert.Single(defaultSpots[2].ItemDistribution!); // weaponRackSpot untouched
        Assert.Single(defaultSpots[3].ItemDistribution!); // blacklistedKeySpot untouched
        Assert.Single(defaultSpots[4].ItemDistribution!); // blacklistedContainerSpot untouched

        // Pass B: includeLooseAmmoSpawnpoints = true on SAME LooseLoot -> sp_ammo_box + sp_loose_round matched; weapon rack & blacklisted STILL untouched!
        LooseLoot resWithLoose = transformer.TransformWithStats("bigmap", source, includeLooseSettings, partyLevel: null, out LooseLootTransformer.TransformStats statsWithLoose);
        Assert.Equal(1, statsWithLoose.MatchedAmmoBoxSpots);
        Assert.Equal(1, statsWithLoose.MatchedLooseRoundOnlySpots);
        Assert.Equal(2, statsWithLoose.BlacklistedCandidateSpots);

        Spawnpoint[] looseSpots = resWithLoose.Spawnpoints!.ToArray();
        Assert.Equal(5, looseSpots.Length);
        Assert.Equal(expectedPool.TotalCount, looseSpots[0].ItemDistribution!.Count());
        Assert.Equal(expectedPool.TotalCount, looseSpots[1].ItemDistribution!.Count());
        Assert.Single(looseSpots[2].ItemDistribution!); // weaponRackSpot NEVER hijacked!
        Assert.Contains(looseSpots[2].Template!.Items!, i => i.Template == weaponId && string.IsNullOrEmpty(i.ParentId));
        Assert.Single(looseSpots[3].ItemDistribution!); // blacklistedKeySpot untouched
        Assert.Single(looseSpots[4].ItemDistribution!); // blacklistedContainerSpot untouched
    }

    // =========================================================================
    // 3. SPAWNPOINT TEMPLATE CLONE SAFETY & 3-RAID IDEMPOTENCE
    // =========================================================================

    [Fact]
    public void LooseLootTransformer_ClonesSpawnpointTemplateSafely_AndIsIdempotentAcross3RaidsWithInPlaceMutation()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Balanced),
            SpawnChanceMultiplier = 1.25,
            MapMultipliers = new Dictionary<string, double?>
            {
                ["customs"] = 0.80
            }
        });
        // Effective probability multiplier: 1.0 * 1.25 * 0.80 = 1.0 (or test non-1.0 below)
        settings = settings with { SpawnChanceMultiplier = 1.50 }; // 1.0 * 1.50 * 0.80 = 1.20x

        (LooseLootTransformer transformer, WeightedLootPool expectedPool) = CreateSyntheticTransformer(env, settings, partyLevel: 12);

        Spawnpoint matched1 = CreateAmmoBoxSpawnpoint("sp_match_1", 0.30, ItemTpl.AMMOBOX_545X39_BP_30RND);
        Spawnpoint matched2 = CreateAmmoBoxSpawnpoint("sp_match_2", 0.50, ItemTpl.AMMOBOX_545X39_BP_30RND);
        Spawnpoint unmatched = CreateWeaponWithChildAmmoSpawnpoint(
            "sp_unmatched",
            0.40,
            new MongoId("a00000000000000000000002"),
            new MongoId("a00000000000000000000001"),
            env.TemplateTable.Items.Keys.First(id => env.TemplateTable.Items[id].Parent == BoobsConstants.AmmoBaseclassId));

        string origRoot1 = matched1.Template!.Root!;
        string origRootUnmatched = unmatched.Template!.Root!;
        int origUnmatchedItemCount = unmatched.Template.Items!.Count();

        LooseLoot original = new()
        {
            Spawnpoints = [matched1, matched2, unmatched]
        };

        List<double[]> raidProbabilities = [];
        List<int[]> raidItemCounts = [];

        for (int raid = 0; raid < 3; raid++)
        {
            LooseLoot transformed = transformer.Transform("bigmap", original, settings, partyLevel: 12);
            Spawnpoint[] spots = transformed.Spawnpoints!.ToArray();
            Assert.Equal(3, spots.Length);

            // Clone safety: zero shared Spawnpoint or SpawnpointTemplate references with original
            Assert.NotSame(matched1, spots[0]);
            Assert.NotSame(matched1.Template, spots[0].Template);
            Assert.NotSame(matched2, spots[1]);
            Assert.NotSame(matched2.Template, spots[1].Template);
            Assert.NotSame(unmatched, spots[2]);
            Assert.NotSame(unmatched.Template, spots[2].Template);

            // Pure matched spots resolve Template.Root to a valid root item in Template.Items; unmatched spot preserves origRootUnmatched
            SpawnpointTemplate tpl0 = spots[0].Template!;
            SpawnpointTemplate tpl1 = spots[1].Template!;
            Assert.NotEqual(origRoot1, tpl0.Root);
            Assert.Contains(tpl0.Items!, i => string.IsNullOrEmpty(i.ParentId) && i.Id.ToString() == tpl0.Root);
            Assert.Contains(tpl1.Items!, i => string.IsNullOrEmpty(i.ParentId) && i.Id.ToString() == tpl1.Root);
            Assert.Equal(origRootUnmatched, spots[2].Template!.Root);
            Assert.Equal(origUnmatchedItemCount, spots[2].Template!.Items!.Count());

            // Exact scaled probabilities (0.30 * 1.20 = 0.36, 0.50 * 1.20 = 0.60, unmatched = 0.40)
            Assert.Equal(0.36, spots[0].Probability!.Value, precision: 9);
            Assert.Equal(0.60, spots[1].Probability!.Value, precision: 9);
            Assert.Equal(0.40, spots[2].Probability!.Value, precision: 9);

            // Unique per-spawnpoint MongoIDs (no shared instance IDs between matched1 and matched2)
            HashSet<MongoId> ids0 = spots[0].Template!.Items!.Select(static i => i.Id).ToHashSet();
            HashSet<MongoId> ids1 = spots[1].Template!.Items!.Select(static i => i.Id).ToHashSet();
            Assert.Equal((expectedPool.AmmoBoxes.Length * 2) + expectedPool.LooseItems.Length, ids0.Count);
            Assert.Empty(ids0.Intersect(ids1));

            // Zero 0.0-weight entries in ItemDistribution
            Assert.All(spots[0].ItemDistribution!, static d => Assert.True(d.RelativeProbability is > 0.0));

            raidProbabilities.Add(spots.Select(static s => s.Probability!.Value).ToArray());
            raidItemCounts.Add(spots.Select(static s => s.Template!.Items!.Count()).ToArray());

            // Simulate LocationLootGenerator.GenerateDynamicLoot mutating Template.Items, Template.Root, and Probability in place!
            foreach (Spawnpoint sp in spots)
            {
                sp.Probability = 0.9999;
                sp.Template!.Root = "MUTATED_BY_RAID";
                if (sp.Template.Items is List<SptLootItem> mutableItems)
                {
                    mutableItems.Clear();
                }
                sp.Template.Items = [];
                if (sp.ItemDistribution is List<LooseLootItemDistribution> mutableDist)
                {
                    mutableDist.Clear();
                }
            }

            // Original baseline remains 100% untouched after simulated in-place mutation
            Assert.Equal(0.30, matched1.Probability!.Value, precision: 9);
            Assert.Equal(origRoot1, matched1.Template!.Root);
            Assert.Equal(origRootUnmatched, unmatched.Template!.Root);
            Assert.Equal(origUnmatchedItemCount, unmatched.Template.Items!.Count());
        }

        // All 3 raids produced bit-for-bit identical probabilities and item counts
        Assert.Equal(raidProbabilities[0], raidProbabilities[1]);
        Assert.Equal(raidProbabilities[0], raidProbabilities[2]);
        Assert.Equal(raidItemCounts[0], raidItemCounts[1]);
        Assert.Equal(raidItemCounts[0], raidItemCounts[2]);
    }

    // =========================================================================
    // 4. ISALWAYSSPAWN, <= 0.0 OMISSION, CLAMPING & EMPTY POOL SAFETY
    // =========================================================================

    [Fact]
    public void LooseLootTransformer_PreservesIsAlwaysSpawn_OmitsZeroScaledSpots_ClampsAt1_AndHandlesEmptyPool()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        ResolvedSettings baseSettings = ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Abundant) });
        (LooseLootTransformer transformer, _) = CreateSyntheticTransformer(env, baseSettings);

        Spawnpoint guaranteedSpot = CreateAmmoBoxSpawnpoint("sp_always", 1.0, ItemTpl.AMMOBOX_545X39_BP_30RND, isAlwaysSpawn: true);
        Spawnpoint normalSpot = CreateAmmoBoxSpawnpoint("sp_normal", 0.45, ItemTpl.AMMOBOX_545X39_BP_30RND, isAlwaysSpawn: false);
        Spawnpoint zeroBaseSpot = CreateAmmoBoxSpawnpoint("sp_zero_base", 0.0, ItemTpl.AMMOBOX_545X39_BP_30RND, isAlwaysSpawn: false);

        LooseLoot source = new()
        {
            Spawnpoints = [guaranteedSpot, normalSpot, zeroBaseSpot]
        };

        // 1. When mapMultiplier == 0.0 (via "labs" alias on "laboratory"):
        //    - IsAlwaysSpawn spot is PRESERVED with its original 1.0 probability
        //    - Non-guaranteed spots with scaled probability <= 0.0 are OMITTED
        ResolvedSettings zeroMapSettings = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Balanced),
            MapMultipliers = new Dictionary<string, double?> { ["labs"] = 0.0 }
        });
        LooseLoot resZeroMap = transformer.TransformWithStats("laboratory", source, zeroMapSettings, partyLevel: 24, out LooseLootTransformer.TransformStats statsZero);
        Assert.Equal(1, statsZero.MatchedAmmoBoxSpots);
        Assert.Equal(2, statsZero.OmittedZeroProbSpots);
        Spawnpoint soleRemaining = Assert.Single(resZeroMap.Spawnpoints!);
        Assert.Equal("sp_always", soleRemaining.Template!.Id);
        Assert.Equal(1.0, soleRemaining.Probability!.Value, precision: 9);

        // 2. High multipliers clamp non-guaranteed probability to 1.0 (and still omit 0.0 base probability spots)
        ResolvedSettings highMultSettings = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Abundant), // base 1.40x
            SpawnChanceMultiplier = 3.0
        });
        LooseLoot resHigh = transformer.Transform("bigmap", source, highMultSettings, partyLevel: 24);
        Spawnpoint[] highSpots = resHigh.Spawnpoints!.ToArray();
        Assert.Equal(2, highSpots.Length); // zeroBaseSpot omitted
        Assert.Equal(1.0, highSpots[0].Probability!.Value, precision: 9);
        Assert.Equal(1.0, highSpots[1].Probability!.Value, precision: 9);

        // 3. Empty weighted pool (all categories disabled + all calibers 0x) leaves LooseLoot untouched rather than emitting empty ItemDistribution
        ResolvedSettings emptyPoolSettings = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Classic),
            EnableGrenades = false,
            EnableUglShells = false,
            EnableFlares = false,
            CaliberMultipliers = BoobsConstants.DefaultCaliberWeights.Keys.ToDictionary(static k => k, static _ => (double?)0.0)
        });
        LooseLoot resEmptyPool = transformer.Transform("bigmap", source, emptyPoolSettings, partyLevel: null);
        Assert.Same(source, resEmptyPool);
    }

    [Fact]
    public void LooseLootTransformer_MixedSpots_PreservesNonAmmoShareAndMultiHopAttachmentsLosslessly()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        ResolvedSettings baseSettings = ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Balanced) });
        (LooseLootTransformer transformer, _) = CreateSyntheticTransformer(env, baseSettings);

        // Mixed spot: P = 0.50, 90% multi-hop Weapon -> Magazine -> Cartridge + 10% vanilla AmmoBox -> Child Cartridge.
        MongoId weaponId = new();
        MongoId magId = new();
        MongoId magAmmoId = new();
        MongoId ammoBoxId = new();
        MongoId boxAmmoId = new();

        Spawnpoint mixedSpot = new()
        {
            LocationId = "sp_mixed_tree",
            Probability = 0.50,
            Template = new SpawnpointTemplate
            {
                Id = "sp_mixed_tree",
                IsAlwaysSpawn = false,
                Root = ammoBoxId.ToString(),
                Items =
                [
                    new SptLootItem { Id = weaponId, ComposedKey = weaponId.ToString(), Template = new MongoId("5ac4cd105acfc40016339859") },
                    new SptLootItem { Id = magId, ParentId = weaponId.ToString(), SlotId = "mod_magazine", Template = new MongoId("55d480c04bdc2d1d4e8b456a") },
                    new SptLootItem { Id = magAmmoId, ParentId = magId.ToString(), SlotId = "cartridges", Template = new MongoId("56dff3afd2720bba668b4567") },
                    new SptLootItem { Id = ammoBoxId, ComposedKey = ammoBoxId.ToString(), Template = ItemTpl.AMMOBOX_545X39_BP_30RND },
                    new SptLootItem { Id = boxAmmoId, ParentId = ammoBoxId.ToString(), SlotId = "cartridges", Template = new MongoId("56dfef82d2720bbd668b4567") }
                ]
            },
            ItemDistribution =
            [
                new LooseLootItemDistribution { ComposedKey = new ComposedKey { Key = weaponId.ToString() }, RelativeProbability = 90.0 },
                new LooseLootItemDistribution { ComposedKey = new ComposedKey { Key = ammoBoxId.ToString() }, RelativeProbability = 10.0 }
            ]
        };

        const double expectedNonAmmoProb = 0.50 * (90.0 / 100.0); // 0.45 exact invariant across ALL multipliers!

        foreach (double mult in new[] { 0.0, 0.5, 1.0, 1.4, 25.0 })
        {
            ResolvedSettings cfg = ConfigLoader.Resolve(new BoobsConfig
            {
                Preset = nameof(PresetName.Balanced),
                SpawnChanceMultiplier = mult
            });
            LooseLoot source = new() { Spawnpoints = [mixedSpot] };
            LooseLoot transformed = transformer.Transform("bigmap", source, cfg, partyLevel: 24);

            Spawnpoint outSpot = Assert.Single(transformed.Spawnpoints!);
            SptLootItem[] outItems = outSpot.Template!.Items!.ToArray();
            LooseLootItemDistribution[] outDists = outSpot.ItemDistribution!.ToArray();

            // Multi-hop weapon -> magazine -> cartridge tree stays intact; old vanilla ammo box + its child cartridge are removed.
            Assert.Contains(outItems, i => i.Id == weaponId);
            Assert.Contains(outItems, i => i.Id == magId && i.ParentId == weaponId.ToString());
            Assert.Contains(outItems, i => i.Id == magAmmoId && i.ParentId == magId.ToString());
            Assert.DoesNotContain(outItems, i => i.Id == ammoBoxId || i.Id == boxAmmoId);

            // Root was updated from replaced ammoBoxId to a valid remaining root item.
            Assert.Contains(outItems, i => i.Id.ToString() == outSpot.Template.Root);

            // Exact non-ammo lossless invariance: P_new * W_other / (W_other + W_boobs) == 0.45 even at M=0.0 and M=25.0!
            double totalRel = outDists.Sum(static d => d.RelativeProbability ?? 0.0);
            double weaponRel = outDists.Single(d => d.ComposedKey?.Key == weaponId.ToString()).RelativeProbability!.Value;
            double actualNonAmmoProb = outSpot.Probability!.Value * (weaponRel / totalRel);
            Assert.Equal(expectedNonAmmoProb, actualNonAmmoProb, precision: 9);

            if (mult == 0.0)
            {
                Assert.Single(outDists);
                Assert.Equal(0.45, outSpot.Probability!.Value, precision: 9);
            }
            else if (mult == 1.0)
            {
                Assert.Equal(0.50, outSpot.Probability!.Value, precision: 9);
                Assert.Equal(10.0, totalRel - weaponRel, precision: 6);
            }
            else if (mult == 25.0)
            {
                // Lossless M_max cap prevents non-ammo dilution even when M=25 would exceed P=1.0.
                Assert.Equal(1.0, outSpot.Probability!.Value, precision: 9);
            }
        }
    }

    [Fact]
    public void LooseLootTransformer_MixedSpot_ComposedKeyDiffersFromId_IsAlwaysSpawnAtZeroAndHardcore_AndInPlaceUpdMutationAcrossRaids()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        ResolvedSettings baseSettings = ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Balanced) });
        (LooseLootTransformer transformer, _) = CreateSyntheticTransformer(env, baseSettings);

        MongoId weaponId = new();
        MongoId ammoBoxId = new();
        MongoId unmatchedItemId = new();
        const string weaponComposedKey = "distinct_weapon_composed_key";
        const string ammoComposedKey = "distinct_ammo_composed_key";
        const string unmatchedComposedKey = "distinct_unmatched_composed_key";

        SptLootItem origWeaponItem = new()
        {
            Id = weaponId,
            ComposedKey = weaponComposedKey,
            Template = new MongoId("5ac4cd105acfc40016339859"),
            Upd = new Upd { StackObjectsCount = 1, SpawnedInSession = true }
        };
        SptLootItem origUnmatchedItem = new()
        {
            Id = unmatchedItemId,
            ComposedKey = unmatchedComposedKey,
            Template = new MongoId("5ac4cd105acfc40016339859"),
            Upd = new Upd { StackObjectsCount = 1, SpawnedInSession = true }
        };
        LooseLootItemDistribution origWeaponDist = new()
        {
            ComposedKey = new ComposedKey { Key = weaponComposedKey },
            RelativeProbability = 90.0
        };
        LooseLootItemDistribution origUnmatchedDist = new()
        {
            ComposedKey = new ComposedKey { Key = unmatchedComposedKey },
            RelativeProbability = 50.0
        };

        Spawnpoint alwaysMixedSpot = new()
        {
            LocationId = "sp_always_mixed_ck",
            Probability = 1.0,
            Template = new SpawnpointTemplate
            {
                Id = "sp_always_mixed_ck",
                IsAlwaysSpawn = true,
                Root = ammoBoxId.ToString(),
                Items =
                [
                    origWeaponItem,
                    new SptLootItem
                    {
                        Id = ammoBoxId,
                        ComposedKey = ammoComposedKey,
                        Template = ItemTpl.AMMOBOX_545X39_BP_30RND
                    }
                ]
            },
            ItemDistribution =
            [
                origWeaponDist,
                new LooseLootItemDistribution
                {
                    ComposedKey = new ComposedKey { Key = ammoComposedKey },
                    RelativeProbability = 10.0
                }
            ]
        };

        Spawnpoint unmatchedSpot = new()
        {
            LocationId = "sp_unmatched_upd",
            Probability = 0.5,
            Template = new SpawnpointTemplate
            {
                Id = "sp_unmatched_upd",
                IsAlwaysSpawn = false,
                Root = unmatchedItemId.ToString(),
                Items = [origUnmatchedItem]
            },
            ItemDistribution = [origUnmatchedDist]
        };

        LooseLoot source = new()
        {
            Spawnpoints = [alwaysMixedSpot, unmatchedSpot]
        };

        // 1. IsAlwaysSpawn=true mixed spot must preserve exact 0.90 non-ammo share even at 0.0x and Hardcore (0.75x)!
        foreach (ResolvedSettings cfg in new[]
                 {
                     ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Balanced), SpawnChanceMultiplier = 0.0 }),
                     ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Hardcore) })
                 })
        {
            LooseLoot transformed = transformer.Transform("bigmap", source, cfg, partyLevel: 24);
            Spawnpoint[] outSpots = transformed.Spawnpoints!.ToArray();
            Spawnpoint outMixed = outSpots[0];
            Spawnpoint outUnmatched = outSpots[1];

            Assert.Equal(1.0, outMixed.Probability!.Value, precision: 9);

            LooseLootItemDistribution[] mixedDists = outMixed.ItemDistribution!.ToArray();
            double totalRel = mixedDists.Sum(static d => d.RelativeProbability ?? 0.0);
            LooseLootItemDistribution preservedDist = Assert.Single(mixedDists, static d => d.ComposedKey?.Key == weaponComposedKey);
            double nonAmmoProb = outMixed.Probability.Value * (preservedDist.RelativeProbability!.Value / totalRel);
            Assert.Equal(0.90, nonAmmoProb, precision: 9);
            Assert.Equal(10.0, totalRel - preservedDist.RelativeProbability.Value, precision: 6);

            // 2. Verify cloned SptLootItem, Upd, LooseLootItemDistribution, and ComposedKey references are distinct from baseline!
            SptLootItem preservedWeapon = Assert.Single(outMixed.Template!.Items!, i => i.Id == weaponId);
            Assert.NotSame(origWeaponItem, preservedWeapon);
            Assert.NotSame(origWeaponItem.Upd, preservedWeapon.Upd);
            Assert.NotSame(origWeaponDist, preservedDist);
            Assert.NotSame(origWeaponDist.ComposedKey, preservedDist.ComposedKey);

            SptLootItem clonedUnmatchedItem = Assert.Single(outUnmatched.Template!.Items!);
            LooseLootItemDistribution clonedUnmatchedDist = Assert.Single(outUnmatched.ItemDistribution!);
            Assert.NotSame(origUnmatchedItem, clonedUnmatchedItem);
            Assert.NotSame(origUnmatchedItem.Upd, clonedUnmatchedItem.Upd);
            Assert.NotSame(origUnmatchedDist, clonedUnmatchedDist);
            Assert.NotSame(origUnmatchedDist.ComposedKey, clonedUnmatchedDist.ComposedKey);

            // 3. Mutate returned Upd, RelativeProbability, and ComposedKey.Key in place — next raid must stay pristine!
            preservedWeapon.Upd!.StackObjectsCount = 999;
            preservedDist.RelativeProbability = 12345.0;
            preservedDist.ComposedKey!.Key = "MUTATED_MIXED_KEY";

            clonedUnmatchedItem.Upd!.StackObjectsCount = 888;
            clonedUnmatchedDist.RelativeProbability = 54321.0;
            clonedUnmatchedDist.ComposedKey!.Key = "MUTATED_UNMATCHED_KEY";
        }

        // Verify a subsequent raid after in-place Upd / RelativeProbability / ComposedKey mutations is 100% clean
        LooseLoot raidAfterMutation = transformer.Transform("bigmap", source, baseSettings, partyLevel: 24);
        Spawnpoint[] postSpots = raidAfterMutation.Spawnpoints!.ToArray();

        SptLootItem postWeapon = Assert.Single(postSpots[0].Template!.Items!, i => i.Id == weaponId);
        LooseLootItemDistribution postWeaponDist = Assert.Single(postSpots[0].ItemDistribution!, static d => d.ComposedKey?.Key == weaponComposedKey);
        Assert.Equal(1.0, postWeapon.Upd!.StackObjectsCount);
        Assert.Equal(90.0, postWeaponDist.RelativeProbability!.Value, precision: 9);

        SptLootItem postUnmatchedItem = Assert.Single(postSpots[1].Template!.Items!);
        LooseLootItemDistribution postUnmatchedDist = Assert.Single(postSpots[1].ItemDistribution!);
        Assert.Equal(1.0, postUnmatchedItem.Upd!.StackObjectsCount);
        Assert.Equal(50.0, postUnmatchedDist.RelativeProbability!.Value, precision: 9);
        Assert.Equal(unmatchedComposedKey, postUnmatchedDist.ComposedKey!.Key);
    }

    // =========================================================================
    // 5. REGISTER() DYNAMIC LEVEL TRACKING ACROSS RAIDS
    // =========================================================================

    [Fact]
    public void LooseLootTransformer_Register_DynamicallyScalesPoolAsSessionLevelChangesAcrossRaids()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        ResolvedSettings balanced = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Balanced),
            MapMultipliers = new Dictionary<string, double?> { ["customs"] = 1.50 }
        });

        StubConfigProvider cfgProvider = new(balanced);
        AmmoCatalogService catalog = new(cfgProvider, env.TemplateTable, CapturingLogger<AmmoCatalogService>.Create(out _));
        catalog.HydrateOrCatchUp();
        LootWeightCalculator calculator = new(catalog);
        StubSessionLevelTracker levelTracker = new(partyLevel: 1);
        LooseLootTransformer transformer = new(
            cfgProvider,
            calculator,
            levelTracker,
            env.TemplateTable,
            CapturingLogger<LooseLootTransformer>.Create(out _));

        LooseLoot sharedLoose = new()
        {
            Spawnpoints = [CreateAmmoBoxSpawnpoint("sp_dyn", 0.40, ItemTpl.AMMOBOX_545X39_BP_30RND)]
        };
        Location location = CreateLocationWithLooseLoot("bigmap", sharedLoose);
        transformer.Register("bigmap", location);

        MongoId hybridBoxId = catalog.CuratedCatalog.AmmoBoxesByKey["6_8x51_HYBRID"].BoxMongoId;

        // Raid 1 at Level 1
        LooseLoot raid1 = location.LooseLoot!.Value!;
        double prob1 = raid1.Spawnpoints!.Single().Probability!.Value;
        double hybridWeightL1 = FindWeightForBox(raid1.Spawnpoints!.Single(), hybridBoxId);

        // Raid 2 at Level 42 on same Location.LooseLoot
        levelTracker.PartyLevel = 42;
        LooseLoot raid2 = location.LooseLoot!.Value!;
        double prob2 = raid2.Spawnpoints!.Single().Probability!.Value;
        double hybridWeightL42 = FindWeightForBox(raid2.Spawnpoints!.Single(), hybridBoxId);

        Assert.Equal(0.60, prob1, precision: 9); // 0.40 * 1.50
        Assert.Equal(0.60, prob2, precision: 9); // no probability compounding!
        // 6_8x51 (2 boxes: FMJ PenMedium + HYBRID PenHigh) uses BalancedCaliberWeights (0.25), sqrt(2/6) small-pool damping,
        // and the full 6-tier Default base sum floor (3.13) so Lv1 HYBRID stays properly rare and scales 5.4x by Lv42.
        DefaultTierMultipliers d = BoobsConstants.BalancedPreset.TierMultipliers.Default;
        double fullBaseSum = d.Crap + d.FleshMedium + d.FleshHigh + d.PenMedium + d.PenHigh + d.PenVeryHigh;
        double damped68Pool = BoobsConstants.BalancedCaliberWeights["6_8x51"] * BoobsConstants.CaliberWeightScaleFactor * Math.Sqrt(2.0 / 6.0);
        Assert.Equal((d.PenHigh * BoobsConstants.BalancedPreset.LevelCurve.PenHighAtMin / fullBaseSum) * damped68Pool, hybridWeightL1, precision: 6);
        Assert.Equal((d.PenHigh * BoobsConstants.BalancedPreset.LevelCurve.HighTierAtMax / fullBaseSum) * damped68Pool, hybridWeightL42, precision: 6);
        Assert.True(hybridWeightL42 > hybridWeightL1 * 5.0);
    }

    // =========================================================================
    // 6. LIVE SPT_DATA VERIFICATION ACROSS ALL 13 PLAYABLE MAPS
    // =========================================================================

    [SptDataFact]
    public void LiveSptData_All13PlayableMaps_VerifyExactSpotCountsBlacklistGunRackSafetyAnd3RaidIdempotence()
    {
        string sptDataPath = SptDatabaseLoader.GetLiveSptDataPathOrThrow();
        BoobsTestEnvironment env = SptDatabaseLoader.CreateLiveEnvironment(sptDataPath);
        JsonUtil jsonUtil = SptDatabaseLoader.CreateSptJsonUtil();

        ResolvedSettings defaultSettings = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Balanced),
            IncludeLooseAmmoSpawnpoints = false
        });
        ResolvedSettings withLooseSettings = defaultSettings with { IncludeLooseAmmoSpawnpoints = true };

        StubConfigProvider cfgProvider = new(defaultSettings);
        AmmoCatalogService catalog = new(cfgProvider, env.TemplateTable, CapturingLogger<AmmoCatalogService>.Create(out _));
        catalog.HydrateOrCatchUp();
        LootWeightCalculator calculator = new(catalog);
        LooseLootTransformer transformer = new(
            cfgProvider,
            calculator,
            new StubSessionLevelTracker(24),
            env.TemplateTable,
            CapturingLogger<LooseLootTransformer>.Create(out _));

        TemplateTraversal traversal = new(env.TemplateTable.Items);

        int totalSpawnpoints = 0;
        int totalActiveAmmoBoxSpots = 0;
        int totalBlacklistedAmmoBoxSpots = 0;
        int totalRootLooseRoundOnlySpots = 0;
        int totalWeaponMagChildAmmoSpots = 0;
        Dictionary<string, int> blacklistedByMap = new(StringComparer.OrdinalIgnoreCase);

        LooseLoot? customsLoose = null;
        LooseLoot? streetsLoose = null;

        foreach (string mapId in PlayableSpt416LocationIds)
        {
            string loosePath = IoPath.Combine(sptDataPath, "database", "locations", mapId, "looseLoot.json");
            Assert.True(File.Exists(loosePath), $"Expected live SPT_Data looseLoot.json at '{loosePath}'.");

            LooseLoot mapLoose = jsonUtil.DeserializeFromFile<LooseLoot>(loosePath)
                ?? throw new InvalidDataException($"Failed deserializing '{loosePath}'.");

            if (mapId == "bigmap")
            {
                customsLoose = mapLoose;
            }
            else if (mapId == "tarkovstreets")
            {
                streetsLoose = mapLoose;
            }

            // Count weapon/magazine spawnpoints that contain child AMMO items (ParentId != null)
            // and have NO root AMMO_BOX / root AMMO so we can prove BOOBS never touches them.
            // Key by cloned root SptLootItem.Id (unique per EFT spawnpoint and preserved on unmatched clones).
            Spawnpoint[] originalSpots = mapLoose.Spawnpoints?.ToArray() ?? [];
            Dictionary<MongoId, int> gunRackDistCountByRootItemId = [];
            foreach (Spawnpoint sp in originalSpots)
            {
                if (sp?.Template?.Items == null)
                {
                    continue;
                }

                bool hasRootAmmoOrBox = false;
                bool hasChildAmmo = false;
                MongoId firstRootItemId = default;
                foreach (SptLootItem item in sp.Template.Items)
                {
                    if (item == null || item.Template.IsEmpty)
                    {
                        continue;
                    }

                    bool isAmmoBox = item.Template == BoobsConstants.AmmoBoxBaseclassId
                                     || traversal.IsDescendantOf(item.Template, BoobsConstants.AmmoBoxBaseclassId);
                    bool isAmmo = item.Template == BoobsConstants.AmmoBaseclassId
                                  || traversal.IsDescendantOf(item.Template, BoobsConstants.AmmoBaseclassId);

                    if (string.IsNullOrEmpty(item.ParentId))
                    {
                        if (firstRootItemId.IsEmpty && !item.Id.IsEmpty)
                        {
                            firstRootItemId = item.Id;
                        }

                        if (isAmmoBox || isAmmo)
                        {
                            hasRootAmmoOrBox = true;
                        }
                    }
                    else if (isAmmo)
                    {
                        hasChildAmmo = true;
                    }
                }

                if (!hasRootAmmoOrBox && hasChildAmmo)
                {
                    Assert.False(firstRootItemId.IsEmpty);
                    gunRackDistCountByRootItemId.Add(firstRootItemId, sp.ItemDistribution?.Count() ?? 0);
                    totalWeaponMagChildAmmoSpots++;
                }
            }

            LooseLoot transformedDefault = transformer.TransformWithStats(
                mapId,
                mapLoose,
                defaultSettings,
                partyLevel: 24,
                out LooseLootTransformer.TransformStats statsDefault);

            LooseLoot transformedWithLoose = transformer.TransformWithStats(
                mapId,
                mapLoose,
                withLooseSettings,
                partyLevel: 24,
                out LooseLootTransformer.TransformStats statsWithLoose);

            totalSpawnpoints += statsDefault.TotalSpawnpoints;
            totalActiveAmmoBoxSpots += statsDefault.MatchedAmmoBoxSpots;
            totalBlacklistedAmmoBoxSpots += statsDefault.BlacklistedCandidateSpots;
            totalRootLooseRoundOnlySpots += statsWithLoose.MatchedLooseRoundOnlySpots;

            if (statsDefault.BlacklistedCandidateSpots > 0)
            {
                blacklistedByMap[mapId] = statsDefault.BlacklistedCandidateSpots;
            }

            // Verify zero gun-rack spots were overwritten even with includeLooseAmmoSpawnpoints: true
            Spawnpoint[] withLooseSpots = transformedWithLoose.Spawnpoints!.ToArray();
            if (statsWithLoose.OmittedZeroProbSpots == 0)
            {
                Assert.Equal(originalSpots.Length, withLooseSpots.Length);
            }

            if (gunRackDistCountByRootItemId.Count > 0)
            {
                Dictionary<MongoId, int> actualDistCountByRootItemId = new(withLooseSpots.Length);
                foreach (Spawnpoint sp in withLooseSpots)
                {
                    if (sp.Template?.Items == null)
                    {
                        continue;
                    }

                    int distCount = sp.ItemDistribution?.Count() ?? 0;
                    foreach (SptLootItem item in sp.Template.Items)
                    {
                        if (item != null && string.IsNullOrEmpty(item.ParentId) && !item.Id.IsEmpty)
                        {
                            actualDistCountByRootItemId[item.Id] = distCount;
                        }
                    }
                }

                foreach (var (rootItemId, expectedDistCount) in gunRackDistCountByRootItemId)
                {
                    Assert.True(actualDistCountByRootItemId.TryGetValue(rootItemId, out int actualDistCount));
                    Assert.Equal(expectedDistCount, actualDistCount);
                }
            }

            Assert.Same(mapLoose.SpawnpointsForced, transformedDefault.SpawnpointsForced);
        }

        // Exact live SPT 4.1.6 invariants across all 13 playable maps
        Assert.Equal(30_286, totalSpawnpoints);
        Assert.Equal(8_845, totalActiveAmmoBoxSpots);
        Assert.Equal(36, totalBlacklistedAmmoBoxSpots);
        Assert.Equal(8_881, totalActiveAmmoBoxSpots + totalBlacklistedAmmoBoxSpots);
        Assert.Equal(74, totalRootLooseRoundOnlySpots);
        Assert.Equal(1_809, totalWeaponMagChildAmmoSpots);
        Assert.Equal(3, blacklistedByMap.Count);
        Assert.Equal(2, blacklistedByMap["bigmap"]);
        Assert.Equal(23, blacklistedByMap["tarkovstreets"]);
        Assert.Equal(11, blacklistedByMap["woods"]);

        // 3-raid idempotence with simulated in-place Template.Root & Template.Items mutation on live Customs & Streets
        AssertThreeRaidIdempotenceOnLiveMap(transformer, "bigmap", customsLoose!, defaultSettings);
        AssertThreeRaidIdempotenceOnLiveMap(transformer, "tarkovstreets", streetsLoose!, defaultSettings);
    }

    private static void AssertThreeRaidIdempotenceOnLiveMap(
        LooseLootTransformer transformer,
        string mapId,
        LooseLoot liveLooseLoot,
        ResolvedSettings settings)
    {
        ResolvedSettings scaledSettings = settings with { SpawnChanceMultiplier = 1.15 };
        double[]? expectedProbs = null;
        int[]? expectedDistCounts = null;

        for (int raid = 0; raid < 3; raid++)
        {
            LooseLoot transformed = transformer.Transform(mapId, liveLooseLoot, scaledSettings, partyLevel: 24);
            Spawnpoint[] spots = transformed.Spawnpoints!.ToArray();

            double[] probs = spots.Select(static s => s.Probability ?? 0.0).ToArray();
            int[] distCounts = spots.Select(static s => s.ItemDistribution?.Count() ?? 0).ToArray();

            foreach (Spawnpoint sp in spots)
            {
                Assert.NotEqual("SIMULATED_RAID_MUTATION", sp.Template?.Root);
                if (sp.Template?.Items != null && sp.Template.Items.Any(static i => i != null && string.IsNullOrEmpty(i.ParentId)))
                {
                    Assert.Contains(
                        sp.Template.Items,
                        i => i != null && string.IsNullOrEmpty(i.ParentId) && i.Id.ToString() == sp.Template.Root);
                }
            }

            if (raid == 0)
            {
                expectedProbs = probs;
                expectedDistCounts = distCounts;

                // Validate injected matched entries have strictly positive weights and populated cartridge children
                Spawnpoint sampleMatched = spots.First(s => s.ItemDistribution?.Count() == distCounts.Max());
                Assert.All(sampleMatched.ItemDistribution!, static d => Assert.True(d.RelativeProbability is > 0.0));
                Assert.Contains(
                    sampleMatched.Template!.Items!,
                    static i => !string.IsNullOrEmpty(i.ParentId)
                                && string.Equals(i.SlotId, "cartridges", StringComparison.Ordinal)
                                && i.Upd?.StackObjectsCount is > 0);
            }
            else
            {
                Assert.Equal(expectedProbs, probs);
                Assert.Equal(expectedDistCounts, distCounts);
            }

            // Simulate LocationLootGenerator mutating Template.Root, Template.Items, and Probability in place
            foreach (Spawnpoint sp in spots)
            {
                sp.Probability = 0.01;
                if (sp.Template != null)
                {
                    sp.Template.Root = "SIMULATED_RAID_MUTATION";
                    if (sp.Template.Items is List<SptLootItem> list)
                    {
                        list.Clear();
                    }

                    sp.Template.Items = [];
                }
            }
        }
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private static (LooseLootTransformer Transformer, WeightedLootPool ExpectedPool) CreateSyntheticTransformer(
        BoobsTestEnvironment env,
        ResolvedSettings settings,
        int? partyLevel = null)
    {
        StubConfigProvider cfgProvider = new(settings);
        AmmoCatalogService catalog = new(cfgProvider, env.TemplateTable, CapturingLogger<AmmoCatalogService>.Create(out _));
        catalog.HydrateOrCatchUp();
        LootWeightCalculator calculator = new(catalog);
        WeightedLootPool expectedPool = calculator.ComputePool(settings, partyLevel);
        LooseLootTransformer transformer = new(
            cfgProvider,
            calculator,
            new StubSessionLevelTracker(partyLevel),
            env.TemplateTable,
            CapturingLogger<LooseLootTransformer>.Create(out _));
        return (transformer, expectedPool);
    }

    private static void AddBlacklistHierarchyTemplates(
        BoobsTestEnvironment env,
        out MongoId keycardChildId,
        out MongoId containerChildId)
    {
        MongoId itemNodeId = new("54009119af1c881c0700002a");
        env.TemplateTable.Items[BoobsConstants.KeycardBaseclassId] = new TemplateItem
        {
            Id = BoobsConstants.KeycardBaseclassId,
            Name = "Keycard",
            Parent = itemNodeId,
            Type = "Node"
        };
        env.TemplateTable.Items[BoobsConstants.SimpleContainerBaseclassId] = new TemplateItem
        {
            Id = BoobsConstants.SimpleContainerBaseclassId,
            Name = "SimpleContainer",
            Parent = itemNodeId,
            Type = "Node"
        };

        keycardChildId = new MongoId("c00000000000000000000001");
        env.TemplateTable.Items[keycardChildId] = new TemplateItem
        {
            Id = keycardChildId,
            Name = "item_keycard_red",
            Parent = BoobsConstants.KeycardBaseclassId,
            Type = "Item"
        };

        containerChildId = new MongoId("c00000000000000000000002");
        env.TemplateTable.Items[containerChildId] = new TemplateItem
        {
            Id = containerChildId,
            Name = "item_container_ammo_case",
            Parent = BoobsConstants.SimpleContainerBaseclassId,
            Type = "Item"
        };
    }

    private static Spawnpoint CreateAmmoBoxSpawnpoint(
        string id,
        double probability,
        MongoId boxTemplateId,
        bool isAlwaysSpawn = false)
    {
        MongoId rootItemId = new();
        return new Spawnpoint
        {
            LocationId = id,
            Probability = probability,
            Template = new SpawnpointTemplate
            {
                Id = id,
                IsAlwaysSpawn = isAlwaysSpawn,
                Root = rootItemId,
                Items =
                [
                    new SptLootItem
                    {
                        Id = rootItemId,
                        ComposedKey = rootItemId,
                        Template = boxTemplateId
                    }
                ]
            },
            ItemDistribution =
            [
                new LooseLootItemDistribution
                {
                    ComposedKey = new ComposedKey { Key = rootItemId },
                    RelativeProbability = 1.0
                }
            ]
        };
    }

    private static Spawnpoint CreateLooseRoundSpawnpoint(string id, double probability, MongoId bulletTemplateId)
    {
        MongoId rootItemId = new();
        return new Spawnpoint
        {
            LocationId = id,
            Probability = probability,
            Template = new SpawnpointTemplate
            {
                Id = id,
                IsAlwaysSpawn = false,
                Root = rootItemId,
                Items =
                [
                    new SptLootItem
                    {
                        Id = rootItemId,
                        ComposedKey = rootItemId,
                        Template = bulletTemplateId
                    }
                ]
            },
            ItemDistribution =
            [
                new LooseLootItemDistribution
                {
                    ComposedKey = new ComposedKey { Key = rootItemId },
                    RelativeProbability = 1.0
                }
            ]
        };
    }

    private static Spawnpoint CreateWeaponWithChildAmmoSpawnpoint(
        string id,
        double probability,
        MongoId weaponId,
        MongoId magId,
        MongoId bulletId)
    {
        MongoId rootWeaponId = new();
        MongoId childMagId = new();
        MongoId grandchildAmmoId = new();
        return new Spawnpoint
        {
            LocationId = id,
            Probability = probability,
            Template = new SpawnpointTemplate
            {
                Id = id,
                IsAlwaysSpawn = false,
                Root = rootWeaponId,
                Items =
                [
                    new SptLootItem { Id = rootWeaponId, ComposedKey = rootWeaponId, Template = weaponId },
                    new SptLootItem { Id = childMagId, ParentId = rootWeaponId, Template = magId, SlotId = "mod_magazine" },
                    new SptLootItem { Id = grandchildAmmoId, ParentId = childMagId, Template = bulletId, SlotId = "cartridges" }
                ]
            },
            ItemDistribution =
            [
                new LooseLootItemDistribution
                {
                    ComposedKey = new ComposedKey { Key = rootWeaponId },
                    RelativeProbability = 1.0
                }
            ]
        };
    }

    private static Spawnpoint CreateMixedAmmoBoxAndItemSpawnpoint(
        string id,
        double probability,
        MongoId boxTemplateId,
        MongoId otherTemplateId,
        bool isChildItem)
    {
        MongoId rootBoxId = new();
        MongoId otherId = new();
        return new Spawnpoint
        {
            LocationId = id,
            Probability = probability,
            Template = new SpawnpointTemplate
            {
                Id = id,
                IsAlwaysSpawn = false,
                Root = rootBoxId,
                Items =
                [
                    new SptLootItem { Id = rootBoxId, ComposedKey = rootBoxId, Template = boxTemplateId },
                    new SptLootItem
                    {
                        Id = otherId,
                        ParentId = isChildItem ? (string?)rootBoxId : null,
                        ComposedKey = isChildItem ? null : (string?)otherId,
                        Template = otherTemplateId
                    }
                ]
            },
            ItemDistribution =
            [
                new LooseLootItemDistribution
                {
                    ComposedKey = new ComposedKey { Key = rootBoxId },
                    RelativeProbability = 1.0
                }
            ]
        };
    }

    private static Location CreateLocationWithLooseLoot(string mapId, LooseLoot looseLoot)
    {
        Location location = (Location)RuntimeHelpers.GetUninitializedObject(typeof(Location));
        typeof(Location).GetProperty(nameof(Location.Base))!.SetValue(
            location,
            new LocationBase { Id = mapId });
        typeof(Location).GetProperty(nameof(Location.LooseLoot))!.SetValue(
            location,
            new LazyLoad<LooseLoot>(() => looseLoot, false));
        return location;
    }

    private static double FindWeightForBox(Spawnpoint sp, MongoId boxMongoId)
    {
        SptLootItem boxItem = sp.Template!.Items!.Single(i => i.Template == boxMongoId && string.IsNullOrEmpty(i.ParentId));
        LooseLootItemDistribution dist = sp.ItemDistribution!.Single(d => d.ComposedKey?.Key == boxItem.ComposedKey);
        return dist.RelativeProbability!.Value;
    }

    private sealed class StubConfigProvider(ResolvedSettings settings) : IConfigProvider
    {
        public ResolvedSettings Settings => settings;
        public string ModDirectory => AppContext.BaseDirectory;
    }

    private sealed class StubSessionLevelTracker(int? partyLevel) : ISessionLevelTracker
    {
        public int? PartyLevel { get; set; } = partyLevel;
        public int? GetCurrentPartyLevel() => PartyLevel;
    }

    private sealed class ThrowingWeightCalculator : ILootWeightCalculator
    {
        public WeightedLootPool ComputePool(ResolvedSettings settings, int? partyLevel) =>
            throw new InvalidOperationException("Simulated calculator failure");

        public WeightedLootPool ComputePool(
            IReadOnlyList<ResolvedAmmoBox> ammoBoxes,
            IReadOnlyList<ResolvedLooseItem> looseItems,
            ResolvedSettings settings,
            int? partyLevel) =>
            throw new InvalidOperationException("Simulated calculator failure");
    }

#pragma warning disable CA1852
    private class CapturingLogger<T> : DispatchProxy
#pragma warning restore CA1852
    {
        private List<string> _messages = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod != null
                && (targetMethod.Name.Contains("Warning", StringComparison.OrdinalIgnoreCase)
                    || targetMethod.Name.Contains("Error", StringComparison.OrdinalIgnoreCase))
                && args is { Length: > 0 }
                && args[0] is string msg)
            {
                _messages.Add(msg);
            }

            Type? ret = targetMethod?.ReturnType;
            if (ret == null || ret == typeof(void))
            {
                return null;
            }

            return ret.IsValueType ? Activator.CreateInstance(ret) : null;
        }

        public static ISptLogger<T> Create(out List<string> messages)
        {
            ISptLogger<T> proxy = Create<ISptLogger<T>, CapturingLogger<T>>();
            List<string> list = [];
            ((CapturingLogger<T>)(object)proxy)._messages = list;
            messages = list;
            return proxy;
        }
    }
}
