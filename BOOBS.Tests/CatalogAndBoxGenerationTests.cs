using System.Security.Cryptography;
using System.Text;
using BOOBS.Catalog;
using BOOBS.Core;
using BOOBS.Features;
using BOOBS.Tests.Fixtures;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using IoPath = System.IO.Path;

namespace BOOBS.Tests;

public sealed class CatalogAndBoxGenerationTests
{
    // =========================================================================
    // 1. TEMPLATE TRAVERSAL & CYCLIC / MAX-DEPTH GUARDS
    // =========================================================================

    [Fact]
    public void TemplateTraversal_HandlesValidHierarchyCyclesSelfLoopsAndDepthCap()
    {
        MongoId root = new("100000000000000000000001");
        MongoId branch = new("100000000000000000000002");
        MongoId leafItem = new("100000000000000000000003");
        MongoId leafNode = new("100000000000000000000004");

        MongoId selfLoop = new("200000000000000000000001");
        MongoId cycleA = new("200000000000000000000002");
        MongoId cycleB = new("200000000000000000000003");
        MongoId cycleC = new("200000000000000000000004");

        Dictionary<MongoId, TemplateItem> items = new()
        {
            [root] = new TemplateItem { Id = root, Parent = default, Type = "Node" },
            [branch] = new TemplateItem { Id = branch, Parent = root, Type = "Node" },
            [leafItem] = new TemplateItem { Id = leafItem, Parent = branch, Type = "Item" },
            [leafNode] = new TemplateItem { Id = leafNode, Parent = branch, Type = "Node" },
            [selfLoop] = new TemplateItem { Id = selfLoop, Parent = selfLoop, Type = "Item" },
            [cycleA] = new TemplateItem { Id = cycleA, Parent = cycleB, Type = "Item" },
            [cycleB] = new TemplateItem { Id = cycleB, Parent = cycleC, Type = "Node" },
            [cycleC] = new TemplateItem { Id = cycleC, Parent = cycleA, Type = "Node" }
        };

        // Build a 36-hop linear chain exceeding MaxTemplateParentTraversalDepth (32)
        MongoId chainTop = new("300000000000000000000000");
        items[chainTop] = new TemplateItem { Id = chainTop, Parent = default, Type = "Node" };
        MongoId prev = chainTop;
        MongoId depth32Child = default;
        MongoId depth35Child = default;
        for (int i = 1; i <= 35; i++)
        {
            MongoId cur = new($"3000000000000000000000{i:x2}");
            items[cur] = new TemplateItem { Id = cur, Parent = prev, Type = "Item" };
            if (i == 32)
            {
                depth32Child = cur;
            }
            if (i == 35)
            {
                depth35Child = cur;
            }
            prev = cur;
        }

        TemplateTraversal traversal = new(items);

        Assert.True(traversal.IsDescendantOf(leafItem, branch));
        Assert.True(traversal.IsDescendantOf(leafItem, root));
        Assert.False(traversal.IsDescendantOf(leafItem, leafItem));
        Assert.False(traversal.IsDescendantOf(root, branch));

        Assert.True(traversal.IsConcreteItemDescendantOf(leafItem, items[leafItem], root));
        Assert.False(traversal.IsConcreteItemDescendantOf(leafNode, items[leafNode], root));

        // Self-loop and 3-cycle terminate cleanly without treating nodes as their own strict ancestors
        Assert.False(traversal.IsDescendantOf(selfLoop, selfLoop));
        Assert.True(traversal.IsDescendantOf(cycleA, cycleB));
        Assert.True(traversal.IsDescendantOf(cycleA, cycleC));
        Assert.False(traversal.IsDescendantOf(cycleA, cycleA));

        // Exactly 32 hops succeeds; >32 hops is bounded by MaxTemplateParentTraversalDepth
        Assert.True(traversal.IsDescendantOf(depth32Child, chainTop));
        Assert.False(traversal.IsDescendantOf(depth35Child, chainTop));
    }

    // =========================================================================
    // 2. DETERMINISTIC ID GENERATOR & SHA-256 COLLISION FALLBACK
    // =========================================================================

    [Fact]
    public void DeterministicIdGenerator_PreservesAll173CuratedIds_ComputesSha256AndHandlesCollisionsIdempotently()
    {
        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();
        DeterministicIdGenerator generator = new(catalog);
        Dictionary<MongoId, TemplateItem> templates = [];

        // 1. All 173 curated bullets return exact catalog BoxMongoId
        foreach (CuratedAmmoBox curated in catalog.AmmoBoxes)
        {
            MongoId actual = generator.GetOrAssignBoxId(curated.BulletId, templates);
            Assert.Equal(curated.BoxMongoId, actual);
        }

        // 2. Modded bullet gets SHA256("com.jehree.boobs:ammobox:v1:" + bulletId)[0..24]
        MongoId moddedBullet1 = new("aa11bb22cc33dd44ee55ff01");
        byte[] expectedBytes0 = SHA256.HashData(Encoding.UTF8.GetBytes($"com.jehree.boobs:ammobox:v1:{moddedBullet1}"));
        MongoId expectedId0 = new(Convert.ToHexStringLower(expectedBytes0.AsSpan(0, 12)));

        Assert.Equal(expectedId0, DeterministicIdGenerator.ComputeHashId(moddedBullet1, 0));
        MongoId assigned1 = generator.GetOrAssignBoxId(moddedBullet1, templates);
        Assert.Equal(expectedId0, assigned1);

        // Delta catch-up idempotence: even after box is added to TemplateTable.Items, repeated lookup returns same ID!
        templates[assigned1] = new TemplateItem { Id = assigned1, Type = "Item" };
        Assert.Equal(expectedId0, generator.GetOrAssignBoxId(moddedBullet1, templates));

        // 3. Collision fallback (:1, :2) when base hash and :1 already exist in TemplateTable.Items
        MongoId moddedBullet2 = new("aa11bb22cc33dd44ee55ff02");
        MongoId cand0 = DeterministicIdGenerator.ComputeHashId(moddedBullet2, 0);
        MongoId cand1 = DeterministicIdGenerator.ComputeHashId(moddedBullet2, 1);
        MongoId cand2 = DeterministicIdGenerator.ComputeHashId(moddedBullet2, 2);

        templates[cand0] = new TemplateItem { Id = cand0, Type = "Item" };
        templates[cand1] = new TemplateItem { Id = cand1, Type = "Item" };

        MongoId resolvedCollision = generator.GetOrAssignBoxId(moddedBullet2, templates);
        Assert.Equal(cand2, resolvedCollision);

        // And remains idempotent once cand2 is registered into TemplateTable.Items
        templates[cand2] = new TemplateItem { Id = cand2, Type = "Item" };
        Assert.Equal(cand2, generator.GetOrAssignBoxId(moddedBullet2, templates));
    }

    // =========================================================================
    // 3. AMMO TIER CLASSIFIER & AUTO-BOX SIZING
    // =========================================================================

    [Theory]
    [InlineData(55, 42.0, AmmoTier.PenVeryHigh)]
    [InlineData(48, 40.0, AmmoTier.PenVeryHigh)]
    [InlineData(47, 90.0, AmmoTier.PenHigh)]
    [InlineData(37, 50.0, AmmoTier.PenHigh)]
    [InlineData(36, 95.0, AmmoTier.PenMedium)]
    [InlineData(25, 50.0, AmmoTier.PenMedium)]
    [InlineData(18, 80.0, AmmoTier.FleshHigh)]
    [InlineData(12, 65.0, AmmoTier.FleshMedium)]
    [InlineData(20, 64.0, AmmoTier.Crap)]
    public void AmmoTierClassifier_ClassifiesDefaultBulletsByPenAndFleshThresholds(
        int pen,
        double damage,
        AmmoTier expected)
    {
        TemplateItem item = new()
        {
            Id = new MongoId("aa0000000000000000000001"),
            Properties = new TemplateItemProperties
            {
                PenetrationPower = pen,
                Damage = damage
            }
        };

        Assert.Equal(expected, AmmoTierClassifier.ClassifyAmmoTier(item, AmmoCategoryType.Default));
    }

    [Theory]
    [InlineData(0, 0.0, 1.0, false, AmmoTier.Util)]
    [InlineData(12, 15.0, 1.0, false, AmmoTier.Util)]
    [InlineData(16, 154.0, 1.0, true, AmmoTier.Util)]
    [InlineData(28, 150.0, 1.0, false, AmmoTier.PenHigh)]
    [InlineData(20, 150.0, 1.0, false, AmmoTier.PenMedium)]
    [InlineData(3, 40.0, 8.0, false, AmmoTier.FleshHigh)]
    [InlineData(3, 30.0, 7.0, false, AmmoTier.FleshMedium)]
    [InlineData(14, 190.0, 1.0, false, AmmoTier.Crap)]
    public void AmmoTierClassifier_ClassifiesShellsByUtilPenAndTotalPelletDamage(
        int pen,
        double damage,
        double projectiles,
        bool isLightAndSound,
        AmmoTier expected)
    {
        TemplateItem shell = new()
        {
            Id = new MongoId("aa0000000000000000000002"),
            Properties = new TemplateItemProperties
            {
                PenetrationPower = pen,
                Damage = damage,
                ProjectileCount = projectiles,
                IsLightAndSoundShot = isLightAndSound
            }
        };

        Assert.Equal(expected, AmmoTierClassifier.ClassifyAmmoTier(shell, AmmoCategoryType.Shell));
    }

    [Fact]
    public void AmmoTierClassifier_TapersAndClampsAutoBoxCapacities()
    {
        TemplateItem stack60 = new()
        {
            Id = new MongoId("aa0000000000000000000003"),
            Properties = new TemplateItemProperties { StackMaxSize = 60 }
        };
        TemplateItem stack6 = new()
        {
            Id = new MongoId("aa0000000000000000000004"),
            Properties = new TemplateItemProperties { StackMaxSize = 6 }
        };
        TemplateItem stack200 = new()
        {
            Id = new MongoId("aa0000000000000000000005"),
            Properties = new TemplateItemProperties { StackMaxSize = 200 }
        };

        Assert.Equal(30, AmmoTierClassifier.ComputeAutoBulletCount(stack60, AmmoTier.PenVeryHigh, siblingMedianCapacity: 60));
        Assert.Equal(45, AmmoTierClassifier.ComputeAutoBulletCount(stack60, AmmoTier.PenHigh, siblingMedianCapacity: 60));
        Assert.Equal(60, AmmoTierClassifier.ComputeAutoBulletCount(stack60, AmmoTier.PenMedium, siblingMedianCapacity: 60));
        Assert.Equal(5, AmmoTierClassifier.ComputeAutoBulletCount(stack6, AmmoTier.PenVeryHigh, siblingMedianCapacity: null));
        Assert.Equal(100, AmmoTierClassifier.ComputeAutoBulletCount(stack200, AmmoTier.Crap, siblingMedianCapacity: null));
    }

    // =========================================================================
    // 4. PLAYABLE AUTO-DISCOVERY, DELTA CATCH-UP & POST-LOAD REFRESH
    // =========================================================================

    [Fact]
    public void AmmoCatalogService_SyntheticModdedDiscovery_RejectsNonPlayable_SupportsCatchupAndPostLoadRefresh()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();

        // Inject non-playable traps into synthetic DB:
        // 1. Shrapnel with price > 0
        MongoId shrapnelId = new("b00000000000000000000001");
        env.AddAmmoTemplate(shrapnelId, "shrapnel_synth", "Caliber9x18PM", 5, 100.0, handbookPrice: 100.0);

        // 2. Stationary 12.7x108 NSV weapon + round with price > 0
        MongoId nsvRoundId = new("b00000000000000000000002");
        MongoId nsvWeaponId = new("b00000000000000000000003");
        env.AddAmmoTemplate(nsvRoundId, "patron_127x108_synth", "Caliber127x108", 88, 182.0, handbookPrice: 1200.0);
        env.AddWeaponTemplate(nsvWeaponId, "weapon_nsv_synth", "Caliber545x39", chamberAmmoIds: [nsvRoundId], isStationaryWeapon: true);

        // 3. Airsoft BB (6241c316234b593b5676b637)
        MongoId airsoftId = new("6241c316234b593b5676b637");
        env.AddAmmoTemplate(airsoftId, "patron_6mm_airsoft", "Caliber556x45NATO", 0, 1.0, handbookPrice: 94.0);

        // 4. Zero-handbook-price round even when chambered in a playable weapon
        MongoId zeroPriceRoundId = new("b00000000000000000000004");
        MongoId moddedGunId = new("b00000000000000000000005");
        env.AddAmmoTemplate(zeroPriceRoundId, "patron_556_debug_zero", "Caliber556x45NATO", 40, 55.0, handbookPrice: 0.0);

        // 5. Unreferenced round (not in any weapon or magazine)
        MongoId orphanRoundId = new("b00000000000000000000006");
        env.AddAmmoTemplate(orphanRoundId, "patron_orphan_flare", "Caliber26x75", 0, 35.0, handbookPrice: 74.0);

        // 6. Valid modded 5.56x45 round + brand-new modded caliber round
        MongoId modded556Id = new("b00000000000000000000007");
        MongoId moddedNewCalId = new("b00000000000000000000008");
        env.AddAmmoTemplate(modded556Id, "patron_556_mod_ap", "Caliber556x45NATO", 30, 58.0, handbookPrice: 650.0, stackMaxSize: 60);
        env.AddAmmoTemplate(moddedNewCalId, "patron_50beowulf_fmj", "Caliber50Beowulf", 39, 92.0, handbookPrice: 900.0, stackMaxSize: 40);
        env.AddWeaponTemplate(moddedGunId, "weapon_mod_ar", "Caliber556x45NATO", chamberAmmoIds: [zeroPriceRoundId, modded556Id, moddedNewCalId, airsoftId]);

        // 7. Event grenade (rejected unless in IncludedItems) + RocketLauncher RShG-2 (rejected)
        MongoId eventGrenadeId = new("b00000000000000000000009");
        MongoId rshgRocketLauncherId = new("b0000000000000000000000a");
        env.AddThrowWeapTemplate(eventGrenadeId, "weapon_grenade_f1_event", handbookPrice: 7300.0);
        env.AddHandheldFlareTemplate(
            rshgRocketLauncherId,
            "weapon_bazalt_rshg2_725",
            parentId: new MongoId("67446d4f04141c10630604e7"),
            handbookPrice: 45_000.0,
            width: 4,
            height: 1);

        string repoRoot = IoPath.GetFullPath(IoPath.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig()), repoRoot);
        var (logger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, logger);

        CatalogHydrationDelta pass1 = catalogSvc.HydrateOrCatchUp();
        Assert.Equal(175, pass1.TotalAmmoBoxes); // 173 curated + 2 valid modded rounds
        Assert.Equal(31, pass1.TotalLooseItems);

        Assert.Contains(modded556Id, catalogSvc.PlayableAmmoIds);
        Assert.Contains(moddedNewCalId, catalogSvc.PlayableAmmoIds);
        Assert.Contains(shrapnelId, catalogSvc.RejectedAmmoIds);
        Assert.Contains(nsvRoundId, catalogSvc.RejectedAmmoIds);
        Assert.Contains(airsoftId, catalogSvc.RejectedAmmoIds);
        Assert.Contains(zeroPriceRoundId, catalogSvc.RejectedAmmoIds);
        Assert.Contains(orphanRoundId, catalogSvc.RejectedAmmoIds);
        Assert.False(catalogSvc.LooseItemsByItemId.ContainsKey(eventGrenadeId));
        Assert.False(catalogSvc.LooseItemsByItemId.ContainsKey(rshgRocketLauncherId));

        ResolvedAmmoBox resolved556 = catalogSvc.AmmoBoxesByBulletId[modded556Id];
        Assert.False(resolved556.IsCurated);
        Assert.Equal("5_56x45", resolved556.Caliber);
        Assert.Equal("Medium", resolved556.BoxType);
        Assert.Equal(AmmoTier.PenMedium, resolved556.Tier);
        Assert.Equal(60, resolved556.BulletCount);
        Assert.Equal(DeterministicIdGenerator.ComputeHashId(modded556Id, 0), resolved556.BoxMongoId);

        ResolvedAmmoBox resolvedBeowulf = catalogSvc.AmmoBoxesByBulletId[moddedNewCalId];
        Assert.Equal("Caliber50Beowulf", resolvedBeowulf.Caliber);
        Assert.Equal(AmmoTier.PenHigh, resolvedBeowulf.Tier);
        Assert.Equal(30, resolvedBeowulf.BulletCount); // 40 * 0.75

        // Re-running HydrateOrCatchUp with no DB changes is 100% idempotent
        CatalogHydrationDelta noOpCatchup = catalogSvc.HydrateOrCatchUp();
        Assert.Equal(0, noOpCatchup.NewAmmoBoxesAdded);
        Assert.Equal(0, noOpCatchup.NewLooseItemsAdded);
        Assert.Equal(175, catalogSvc.AmmoBoxes.Count);

        // Simulate late mod (500,000..599,989) adding a new magazine + round before SaveCallbacks
        MongoId lateRoundId = new("b0000000000000000000000b");
        MongoId lateMagId = new("b0000000000000000000000c");
        env.AddAmmoTemplate(lateRoundId, "patron_9x19_late_ap", "Caliber9x19PARA", 50, 48.0, handbookPrice: 800.0);
        env.AddMagazineTemplate(lateMagId, "mag_late_9x19", [lateRoundId]);
        env.TemplateTable.Items[moddedGunId].Properties!.Slots =
        [
            new Slot
            {
                Name = "mod_magazine",
                Properties = new SlotProperties { Filters = [new SlotFilter { Filter = [lateMagId] }] }
            }
        ];

        CatalogHydrationDelta pass2 = catalogSvc.HydrateOrCatchUp();
        Assert.Equal(1, pass2.NewAmmoBoxesAdded);
        Assert.Equal(176, pass2.TotalAmmoBoxes);
        Assert.Equal(AmmoTier.PenVeryHigh, catalogSvc.AmmoBoxesByBulletId[lateRoundId].Tier);

        // Simulate realism/rebalance mod at 800,000 buffing modded556Id penetration from 30 -> 51
        env.TemplateTable.Items[modded556Id].Properties!.PenetrationPower = 51;
        int refreshed = catalogSvc.RefreshStatsAtPostLoad();
        Assert.Equal(1, refreshed);
        Assert.Equal(AmmoTier.PenVeryHigh, catalogSvc.AmmoBoxesByBulletId[modded556Id].Tier);
        // BoxMongoId and pre-save BulletCount stay 100% stable after profiles load
        Assert.Equal(resolved556.BoxMongoId, catalogSvc.AmmoBoxesByBulletId[modded556Id].BoxMongoId);
        Assert.Equal(resolved556.BulletCount, catalogSvc.AmmoBoxesByBulletId[modded556Id].BulletCount);
    }

    [SptDataFact]
    public void AmmoCatalogService_LiveSptData_Discovers185PlayableAmmoAndRejects23NonPlayableItems()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateLiveEnvironment();
        string repoRoot = IoPath.GetFullPath(IoPath.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig()), repoRoot);
        var (logger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, logger);

        CatalogHydrationDelta delta = catalogSvc.HydrateOrCatchUp();

        // Exact SPT 4.1.6 ground truth: 208 concrete AMMO items = 185 playable + 23 non-playable
        Assert.Equal(185, catalogSvc.PlayableAmmoIds.Count);
        Assert.Equal(23, catalogSvc.RejectedAmmoIds.Count);
        Assert.Equal(173, delta.TotalAmmoBoxes);
        Assert.Equal(31, delta.TotalLooseItems);

        // Verify V40, ROP-30_WHITE, and the 3 fixed weapon_rsp30_* flares are present
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("66dae7cbeb28f0f96809f325"))); // V40
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("62178be9d0050232da3485d9"))); // ROP-30_WHITE
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("66d98233302686954b0c6f81"))); // RSP-30_BLUE
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("66d9f1abb16d9aacf5068468"))); // RSP-30_YELLOW_SPECIAL
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("675ea3d6312c0a5c4e04e317"))); // RSP-30_FIREWORK

        // Verify unfireable patron_rsp_*, airsoft, emplacement NSV/AGS, RShG-2 rocket, and event F1 are rejected
        Assert.Contains(new MongoId("66d97834d2985e11480d5c1e"), catalogSvc.RejectedAmmoIds); // patron_rsp_blue
        Assert.Contains(new MongoId("66d9f3047b82b9a9aa055d81"), catalogSvc.RejectedAmmoIds); // patron_rsp_yellow_event
        Assert.Contains(new MongoId("675ea4891b2579e8fe0250aa"), catalogSvc.RejectedAmmoIds); // patron_rsp_newyear
        Assert.Contains(new MongoId("6241c316234b593b5676b637"), catalogSvc.RejectedAmmoIds); // patron_6mm_airsoft
        Assert.Contains(new MongoId("5d2f2ab648f03550091993ca"), catalogSvc.RejectedAmmoIds); // 12.7x108 BZT
        Assert.Contains(new MongoId("5d70e500a4b9364de70d38ce"), catalogSvc.RejectedAmmoIds); // 30x29 VOG-30
        Assert.Contains(new MongoId("67446fdd752be02c220f27b3"), catalogSvc.RejectedAmmoIds); // patron_725 rocket
        Assert.False(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("67b49e7335dec48e3e05e057"))); // weapon_grenade_f1_event
        Assert.False(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("676bf44c5539167c3603e869"))); // weapon_bazalt_rshg2_725
    }

    [Fact]
    public void AmmoCatalogService_HonorsIncludedItemsEvenWhenAutoDiscoveryDisabled()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        MongoId eventGrenadeId = new("c00000000000000000000001");
        MongoId customRoundId = new("c00000000000000000000002");
        MongoId ignoredModRoundId = new("c00000000000000000000003");
        MongoId gunId = new("c00000000000000000000004");
        MongoId reloadableLauncherWeaponId = new("c00000000000000000000005");

        env.AddThrowWeapTemplate(eventGrenadeId, "weapon_grenade_f1_event", handbookPrice: 7300.0);
        env.AddAmmoTemplate(customRoundId, "patron_custom_optin", "Caliber545x39", 40, 52.0, handbookPrice: 500.0);
        env.AddAmmoTemplate(ignoredModRoundId, "patron_custom_skipped", "Caliber545x39", 40, 52.0, handbookPrice: 500.0);
        env.AddWeaponTemplate(gunId, "weapon_optin_ak", "Caliber545x39", chamberAmmoIds: [customRoundId, ignoredModRoundId]);
        env.AddWeaponTemplate(
            reloadableLauncherWeaponId,
            "weapon_fn_40gl_s",
            "Caliber40x46",
            chamberAmmoIds: [customRoundId],
            parentId: BoobsConstants.GrenadeLauncherBaseclassId);

        BoobsConfig rawCfg = new()
        {
            ConfigVersion = BoobsConstants.CurrentConfigVersion,
            EnableAutoDiscovery = false,
            IncludedItems = [eventGrenadeId.ToString(), customRoundId.ToString(), reloadableLauncherWeaponId.ToString()]
        };

        string repoRoot = IoPath.GetFullPath(IoPath.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        ConfigProvider configProvider = new(ConfigLoader.Resolve(rawCfg), repoRoot);
        var (logger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, logger);

        CatalogHydrationDelta delta = catalogSvc.HydrateOrCatchUp();

        Assert.Equal(174, delta.TotalAmmoBoxes); // 173 curated + 1 opted-in round (ignoredModRoundId skipped)
        Assert.Equal(32, delta.TotalLooseItems); // 31 curated + 1 opted-in _event grenade (reloadable GL gun NOT added as flare)
        Assert.True(catalogSvc.AmmoBoxesByBulletId.ContainsKey(customRoundId));
        Assert.False(catalogSvc.AmmoBoxesByBulletId.ContainsKey(ignoredModRoundId));
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(eventGrenadeId));
        Assert.False(catalogSvc.LooseItemsByItemId.ContainsKey(reloadableLauncherWeaponId));
    }

    // =========================================================================
    // 5. CUSTOM AMMO BOX REGISTRATION, DONOR ISOLATION & DELTA CATCH-UP
    // =========================================================================

    [Fact]
    public void CustomAmmoBoxService_SyntheticCatchup_UsesSiblingCaliberDonor_EnforcesFleaPolicyAndSaveSafetyWhenDisabled()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();

        // Add a modded 5.45x39 round (should inherit 1x1 5.45x39 sibling box prefab, ignoring _damaged 2x1 box)
        MongoId modded545Id = new("d00000000000000000000001");
        MongoId moddedGunId = new("d00000000000000000000002");
        env.AddAmmoTemplate(modded545Id, "patron_545_mod_7n99", "Caliber545x39", 55, 44.0, handbookPrice: 950.0, localeName: "5.45x39mm 7N99", localeShortName: "7N99");
        env.AddWeaponTemplate(moddedGunId, "weapon_mod_ak12", "Caliber545x39", chamberAmmoIds: [modded545Id]);

        // Even when Enabled = false in config, custom boxes MUST still register for save-file safety!
        BoobsConfig disabledCfg = new()
        {
            ConfigVersion = BoobsConstants.CurrentConfigVersion,
            Enabled = false
        };
        string repoRoot = IoPath.GetFullPath(IoPath.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        ConfigProvider configProvider = new(ConfigLoader.Resolve(disabledCfg), repoRoot);
        var (catLogger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        var (boxLogger, _) = TestLoggerProxy.CreateRecording<CustomAmmoBoxService>();

        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, catLogger);
        CustomAmmoBoxService boxSvc = new(
            catalogSvc,
            env.TemplateTable,
            env.LocaleService,
            env.CustomItemService,
            boxLogger);

        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary pass1 = boxSvc.RegisterPendingBoxes();

        Assert.Equal(174, pass1.NewlyRegisteredCount);
        Assert.Equal(174, pass1.TotalRegisteredCount);

        ResolvedAmmoBox moddedBox = catalogSvc.AmmoBoxesByBulletId[modded545Id];
        RegisteredBoxRecord moddedRecord = boxSvc.RegisteredBoxesById[moddedBox.BoxMongoId];
        Assert.Equal(DonorMatchKind.CaliberSiblingMatchingGrid, moddedRecord.MatchKind);
        Assert.Equal("assets/content/items/ammo/boxes/item_ammo_box_545x39_30.bundle", moddedRecord.PrefabPath);

        TemplateItem createdTpl = env.TemplateTable.Items[moddedBox.BoxMongoId];
        Assert.Equal(BoobsConstants.AmmoBoxBaseclassId, createdTpl.Parent);
        Assert.False(createdTpl.Properties!.CanSellOnRagfair);
        Assert.False(env.TemplateTable.Prices.ContainsKey(moddedBox.BoxMongoId));

        HandbookItem hbEntry = Assert.Single(env.TemplateTable.Handbook.Items, h => h.Id == moddedBox.BoxMongoId);
        Assert.Equal(new MongoId("5b47574386f77428ca22b33c"), hbEntry.ParentId);
        Assert.Equal(BoobsConstants.CustomBoxHandbookPriceRoubles, hbEntry.Price);

        Dictionary<string, string> enDb = env.LocaleService.GetLocaleDb("en");
        Assert.Equal("Cardboard box holding 5.45x39mm 7N99 rounds.", enDb[$"{moddedBox.BoxMongoId} Name"]);
        Assert.Equal("7N99 - 5.45x39", enDb[$"{moddedBox.BoxMongoId} ShortName"]);

        // Re-running RegisterPendingBoxes with no new items is a strict no-op
        BoxRegistrationSummary repeatPass = boxSvc.RegisterPendingBoxes();
        Assert.Equal(0, repeatPass.NewlyRegisteredCount);
        Assert.Equal(174, repeatPass.TotalRegisteredCount);

        // Late pre-save catch-up (599,990): add a brand-new modded caliber round and verify only delta=1 registers
        MongoId lateBulletId = new("d00000000000000000000003");
        env.AddAmmoTemplate(lateBulletId, "patron_late_408cheytac", "Caliber408CheyTac", 62, 160.0, handbookPrice: 2500.0, stackMaxSize: 20);
        env.TemplateTable.Items[moddedGunId].Properties!.Chambers =
        [
            new Slot
            {
                Name = "patron_in_weapon",
                Properties = new SlotProperties { Filters = [new SlotFilter { Filter = [modded545Id, lateBulletId] }] }
            }
        ];

        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary pass2 = boxSvc.RegisterPendingBoxes();
        Assert.Equal(1, pass2.NewlyRegisteredCount);
        Assert.Equal(175, pass2.TotalRegisteredCount);

        MongoId lateBoxId = catalogSvc.AmmoBoxesByBulletId[lateBulletId].BoxMongoId;
        Assert.Equal(DonorMatchKind.FallbackBoxTypeBundle, boxSvc.RegisteredBoxesById[lateBoxId].MatchKind);
    }

    [SptDataFact]
    public void CustomAmmoBoxService_LiveSptData_Inherits168VanillaPrefabs_PreservesDonorIsolationAndFleaPolicy()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateLiveEnvironment();
        TemplateTraversal preTraversal = new(env.TemplateTable.Items);

        // Snapshot every pre-existing concrete AMMO_BOX donor before BOOBS runs
        var donorSnapshots = new Dictionary<MongoId, (
            int? Width,
            int? Height,
            bool? CanSellOnRagfair,
            Prefab? PrefabRef,
            string? PrefabPath,
            StackSlot? FirstSlotRef,
            double? SlotMaxCount,
            string? SlotParent,
            SlotFilter? FirstFilterRef,
            MongoId[] FilterBullets)>();

        foreach (var (id, tpl) in env.TemplateTable.Items)
        {
            if (!preTraversal.IsConcreteItemDescendantOf(id, tpl, BoobsConstants.AmmoBoxBaseclassId))
            {
                continue;
            }

            StackSlot? firstSlot = tpl.Properties?.StackSlots?.FirstOrDefault();
            SlotFilter? firstFilter = firstSlot?.Properties?.Filters?.FirstOrDefault();
            donorSnapshots[id] = (
                Width: tpl.Properties?.Width,
                Height: tpl.Properties?.Height,
                CanSellOnRagfair: tpl.Properties?.CanSellOnRagfair,
                PrefabRef: tpl.Properties?.Prefab,
                PrefabPath: tpl.Properties?.Prefab?.Path,
                FirstSlotRef: firstSlot,
                SlotMaxCount: firstSlot?.MaxCount,
                SlotParent: firstSlot?.Parent,
                FirstFilterRef: firstFilter,
                FilterBullets: firstFilter?.Filter?.OrderBy(static x => x).ToArray() ?? []);
        }

        Assert.Equal(213, donorSnapshots.Count);

        string repoRoot = IoPath.GetFullPath(IoPath.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig()), repoRoot);
        var (catLogger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        var (boxLogger, boxRecorder) = TestLoggerProxy.CreateRecording<CustomAmmoBoxService>();

        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, catLogger);
        CustomAmmoBoxService boxSvc = new(
            catalogSvc,
            env.TemplateTable,
            env.LocaleService,
            env.CustomItemService,
            boxLogger);

        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary summary = boxSvc.RegisterPendingBoxes();

        Assert.Equal(173, summary.NewlyRegisteredCount);
        Assert.Equal(173, summary.TotalRegisteredCount);
        Assert.DoesNotContain(boxRecorder.Entries, static e => e.Level is "Warning" or "Error");

        // Verify exact donor resolution breakdown on SPT 4.1.6: 148 exact WxH + 20 any-grid = 168/173 vanilla + 5/173 fallback
        int exactGridCount = boxSvc.RegisteredBoxesById.Values.Count(static r => r.MatchKind == DonorMatchKind.ExactBulletAndGrid);
        int anyGridCount = boxSvc.RegisteredBoxesById.Values.Count(static r => r.MatchKind == DonorMatchKind.ExactBulletAnyGrid);
        int fallbackCount = boxSvc.RegisteredBoxesById.Values.Count(static r => r.MatchKind == DonorMatchKind.FallbackBoxTypeBundle);

        Assert.Equal(148, exactGridCount);
        Assert.Equal(20, anyGridCount);
        Assert.Equal(168, exactGridCount + anyGridCount);
        Assert.Equal(5, fallbackCount);

        Dictionary<MongoId, double> hbPriceById = env.TemplateTable.Handbook.Items
            .Where(static h => h.Price.HasValue)
            .GroupBy(static h => h.Id)
            .ToDictionary(static g => g.Key, static g => g.Last().Price!.Value);
        Dictionary<string, string> enLocales = env.LocaleService.GetLocaleDb("en");

        // Verify every single registered BOOBS box obeys SPT 4.1.6 policy and owns fresh reference instances
        foreach (CuratedAmmoBox curated in catalogSvc.CuratedCatalog.AmmoBoxes)
        {
            Assert.True(env.TemplateTable.Items.TryGetValue(curated.BoxMongoId, out TemplateItem? customTpl));
            RegisteredBoxRecord rec = boxSvc.RegisteredBoxesById[curated.BoxMongoId];
            BoxTypeDefinition boxTypeDef = catalogSvc.CuratedCatalog.BoxTypes[curated.BoxType];

            Assert.Equal(BoobsConstants.AmmoBoxBaseclassId, customTpl.Parent);
            Assert.Equal(boxTypeDef.Width, customTpl.Properties!.Width);
            Assert.Equal(boxTypeDef.Height, customTpl.Properties.Height);
            Assert.False(customTpl.Properties.CanSellOnRagfair);
            Assert.False(env.TemplateTable.Prices.ContainsKey(curated.BoxMongoId));
            Assert.Equal(BoobsConstants.CustomBoxHandbookPriceRoubles, hbPriceById[curated.BoxMongoId]);

            StackSlot slot = Assert.Single(customTpl.Properties.StackSlots!);
            Assert.Equal(curated.BulletCount, slot.MaxCount);
            Assert.Equal(curated.BoxMongoId.ToString(), slot.Parent);
            SlotFilter filter = Assert.Single(slot.Properties!.Filters!);
            MongoId soleBullet = Assert.Single(filter.Filter!);
            Assert.Equal(curated.BulletId, soleBullet);

            // Never inherit a _damaged prefab
            Assert.DoesNotContain("_damaged", customTpl.Properties.Prefab!.Path, StringComparison.OrdinalIgnoreCase);

            // Fresh clone references vs donor
            var donorSnap = donorSnapshots[rec.DonorTemplateId];
            Assert.NotSame(donorSnap.PrefabRef, customTpl.Properties.Prefab);
            Assert.NotSame(donorSnap.FirstSlotRef, slot);
            Assert.NotSame(donorSnap.FirstFilterRef, filter);

            Assert.StartsWith("Cardboard box holding ", enLocales[$"{curated.BoxMongoId} Name"], StringComparison.Ordinal);
        }

        // Verify all 213 pre-existing donor AMMO_BOX templates are 100% unmutated!
        foreach (var (donorId, before) in donorSnapshots)
        {
            TemplateItem after = env.TemplateTable.Items[donorId];
            StackSlot? afterSlot = after.Properties?.StackSlots?.FirstOrDefault();
            SlotFilter? afterFilter = afterSlot?.Properties?.Filters?.FirstOrDefault();

            Assert.Equal(before.Width, after.Properties?.Width);
            Assert.Equal(before.Height, after.Properties?.Height);
            Assert.Equal(before.CanSellOnRagfair, after.Properties?.CanSellOnRagfair);
            Assert.Same(before.PrefabRef, after.Properties?.Prefab);
            Assert.Equal(before.PrefabPath, after.Properties?.Prefab?.Path);
            Assert.Same(before.FirstSlotRef, afterSlot);
            Assert.Equal(before.SlotMaxCount, afterSlot?.MaxCount);
            Assert.Equal(before.SlotParent, afterSlot?.Parent);
            Assert.Same(before.FirstFilterRef, afterFilter);
            Assert.Equal(before.FilterBullets, afterFilter?.Filter?.OrderBy(static x => x).ToArray() ?? []);
        }
    }

    // =========================================================================
    // 6. WAVE 4.1 REGRESSION TESTS (SAVE SAFETY, MODDED SHOTGUNS & DONOR FLAGS)
    // =========================================================================

    [Fact]
    public void EnableAutoDiscoveryFalse_StillRegistersAllPlayableBoxesPreSave_AndHonorsBoxMongoIdInIncludedItems()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        MongoId earlyModBulletId = new("e10000000000000000000001");
        MongoId optedInByBoxIdBullet = new("e10000000000000000000002");
        MongoId lateModBulletId = new("e10000000000000000000003");
        MongoId modGunId = new("e10000000000000000000004");

        env.AddAmmoTemplate(earlyModBulletId, "patron_mod_early_556", "Caliber556x45NATO", 40, 52.0, handbookPrice: 600.0);
        env.AddAmmoTemplate(optedInByBoxIdBullet, "patron_mod_optin_boxid", "Caliber556x45NATO", 44, 48.0, handbookPrice: 700.0);
        env.AddWeaponTemplate(modGunId, "weapon_mod_save_safety", "Caliber556x45NATO", chamberAmmoIds: [earlyModBulletId, optedInByBoxIdBullet]);

        MongoId optedInBoxMongoId = DeterministicIdGenerator.ComputeHashId(optedInByBoxIdBullet, 0);
        MongoId earlyModBoxMongoId = DeterministicIdGenerator.ComputeHashId(earlyModBulletId, 0);
        MongoId lateModBoxMongoId = DeterministicIdGenerator.ComputeHashId(lateModBulletId, 0);

        BoobsConfig cfg = new()
        {
            ConfigVersion = BoobsConstants.CurrentConfigVersion,
            Enabled = true,
            EnableAutoDiscovery = false,
            IncludedItems = [optedInBoxMongoId.ToString()]
        };

        string repoRoot = IoPath.GetFullPath(IoPath.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        ConfigProvider configProvider = new(ConfigLoader.Resolve(cfg), repoRoot);
        var (catLogger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        var (boxLogger, _) = TestLoggerProxy.CreateRecording<CustomAmmoBoxService>();

        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, catLogger);
        CustomAmmoBoxService boxSvc = new(catalogSvc, env.TemplateTable, env.LocaleService, env.CustomItemService, boxLogger);

        // Pass 1 (499,950): all playable boxes (173 curated + 2 playable modded) are registered for Stash save safety,
        // while active loot catalog only exposes curated + explicitly included (via BoxMongoId).
        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary pass1 = boxSvc.RegisterPendingBoxes();

        Assert.Equal(175, pass1.TotalRegisteredCount);
        Assert.Contains(earlyModBoxMongoId, boxSvc.RegisteredBoxIds);
        Assert.Contains(optedInBoxMongoId, boxSvc.RegisteredBoxIds);
        Assert.True(env.TemplateTable.Items.ContainsKey(earlyModBoxMongoId));
        Assert.True(env.TemplateTable.Items.ContainsKey(optedInBoxMongoId));

        Assert.Equal(174, catalogSvc.AmmoBoxes.Count);
        Assert.True(catalogSvc.AmmoBoxesByBoxId.ContainsKey(optedInBoxMongoId));
        Assert.False(catalogSvc.AmmoBoxesByBoxId.ContainsKey(earlyModBoxMongoId));

        // Pass 2 (599,990 pre-save catch-up): late modded playable ammo MUST ALSO register template before SaveCallbacks.
        env.AddAmmoTemplate(lateModBulletId, "patron_mod_late_556", "Caliber556x45NATO", 50, 45.0, handbookPrice: 900.0);
        env.TemplateTable.Items[modGunId].Properties!.Chambers =
        [
            new Slot
            {
                Name = "patron_in_weapon",
                Properties = new SlotProperties
                {
                    Filters = [new SlotFilter { Filter = [earlyModBulletId, optedInByBoxIdBullet, lateModBulletId] }]
                }
            }
        ];

        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary pass2 = boxSvc.RegisterPendingBoxes();

        Assert.Equal(1, pass2.NewlyRegisteredCount);
        Assert.Equal(176, pass2.TotalRegisteredCount);
        Assert.Contains(lateModBoxMongoId, boxSvc.RegisteredBoxIds);
        Assert.True(env.TemplateTable.Items.ContainsKey(lateModBoxMongoId));
        Assert.False(catalogSvc.AmmoBoxesByBoxId.ContainsKey(lateModBoxMongoId));
    }

    [Fact]
    public void AmmoCatalogService_ModdedShotgunCaliber_ClassifiesBuckshotSlugAndUtilAsShellConsistently()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        MongoId buckshotId = new("e20000000000000000000001");
        MongoId slugId = new("e20000000000000000000002");
        MongoId flashId = new("e20000000000000000000003");
        MongoId shotgunId = new("e20000000000000000000004");

        // Modded 10-gauge shotgun caliber: buckshot + non-buckshot slug (AmmoType="bullet") + flashbang shell.
        // All rounds in the caliber must resolve to BoxType="Shell" so slug doesn't split into a Default bucket.
        env.AddAmmoTemplate(buckshotId, "patron_10g_buck", "Caliber10Gauge", penetrationPower: 3, damage: 45.0, handbookPrice: 200.0, stackMaxSize: 20, projectileCount: 8.0, ammoType: "buckshot");
        env.AddAmmoTemplate(slugId, "patron_10g_ap_slug", "Caliber10Gauge", penetrationPower: 30, damage: 165.0, handbookPrice: 600.0, stackMaxSize: 20, projectileCount: 1.0, ammoType: "bullet");
        env.AddAmmoTemplate(flashId, "patron_10g_flash", "Caliber10Gauge", penetrationPower: 0, damage: 0.0, handbookPrice: 400.0, stackMaxSize: 20, projectileCount: 1.0, ammoType: "bullet", isLightAndSoundShot: true);
        env.AddWeaponTemplate(shotgunId, "weapon_mod_10g", "Caliber10Gauge", chamberAmmoIds: [buckshotId, slugId, flashId]);

        string repoRoot = IoPath.GetFullPath(IoPath.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true }), repoRoot);
        var (logger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, logger);

        catalogSvc.HydrateOrCatchUp();

        ResolvedAmmoBox buckBox = catalogSvc.AmmoBoxesByBulletId[buckshotId];
        ResolvedAmmoBox slugBox = catalogSvc.AmmoBoxesByBulletId[slugId];
        ResolvedAmmoBox flashBox = catalogSvc.AmmoBoxesByBulletId[flashId];

        Assert.Equal("Shell", buckBox.BoxType);
        Assert.Equal(AmmoCategoryType.Shell, buckBox.CategoryType);
        Assert.Equal(AmmoTier.FleshHigh, buckBox.Tier);

        Assert.Equal("Shell", slugBox.BoxType);
        Assert.Equal(AmmoCategoryType.Shell, slugBox.CategoryType);
        Assert.Equal(AmmoTier.PenHigh, slugBox.Tier); // Shell threshold >= 28 pen (would be PenMedium under Default!)

        Assert.Equal("Shell", flashBox.BoxType);
        Assert.Equal(AmmoCategoryType.Shell, flashBox.CategoryType);
        Assert.Equal(AmmoTier.Util, flashBox.Tier);
    }

    [Fact]
    public void CustomAmmoBoxService_SkipsFlaggedModdedDonors_AndForcesSafeOverrideFlags()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        MongoId modBulletId = new("e30000000000000000000001");
        MongoId siblingBulletId = new("e30000000000000000000002");
        MongoId modGunId = new("e30000000000000000000003");

        env.AddAmmoTemplate(modBulletId, "patron_mod_donor_test", "CaliberModDonor", 40, 60.0, handbookPrice: 500.0, stackMaxSize: 30);
        env.AddAmmoTemplate(siblingBulletId, "patron_mod_donor_sib", "CaliberModDonor", 20, 60.0, handbookPrice: 300.0, stackMaxSize: 30);
        env.AddWeaponTemplate(modGunId, "weapon_mod_donor", "CaliberModDonor", chamberAmmoIds: [modBulletId, siblingBulletId]);

        // Add 3 flagged exact-bullet donors (Unlootable, QuestItem, ExaminedByDefault=false) + 1 clean caliber sibling donor
        TemplateItem unlootableDonor = env.AddAmmoBoxTemplate(
            new MongoId("e30000000000000000000011"),
            "item_ammo_box_mod_unlootable",
            modBulletId,
            maxCount: 30,
            width: 1,
            height: 1,
            bundlePath: "assets/mod/bad_unlootable.bundle");
        unlootableDonor.Properties!.Unlootable = true;
        unlootableDonor.Properties.ExaminedByDefault = true;

        TemplateItem questDonor = env.AddAmmoBoxTemplate(
            new MongoId("e30000000000000000000012"),
            "item_ammo_box_mod_quest",
            modBulletId,
            maxCount: 30,
            width: 1,
            height: 1,
            bundlePath: "assets/mod/bad_quest.bundle");
        questDonor.Properties!.QuestItem = true;
        questDonor.Properties.ExaminedByDefault = true;

        TemplateItem unexaminedDonor = env.AddAmmoBoxTemplate(
            new MongoId("e30000000000000000000013"),
            "item_ammo_box_mod_unexamined",
            modBulletId,
            maxCount: 30,
            width: 1,
            height: 1,
            bundlePath: "assets/mod/bad_unexamined.bundle");
        unexaminedDonor.Properties!.ExaminedByDefault = false;

        TemplateItem cleanSiblingDonor = env.AddAmmoBoxTemplate(
            new MongoId("e30000000000000000000014"),
            "item_ammo_box_mod_clean",
            siblingBulletId,
            maxCount: 30,
            width: 1,
            height: 1,
            bundlePath: "assets/mod/clean_sibling.bundle");
        cleanSiblingDonor.Properties!.ExaminedByDefault = true;
        cleanSiblingDonor.Properties.Unlootable = false;
        cleanSiblingDonor.Properties.QuestItem = false;

        string repoRoot = IoPath.GetFullPath(IoPath.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true }), repoRoot);
        var (catLogger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        var (boxLogger, _) = TestLoggerProxy.CreateRecording<CustomAmmoBoxService>();

        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, catLogger);
        CustomAmmoBoxService boxSvc = new(catalogSvc, env.TemplateTable, env.LocaleService, env.CustomItemService, boxLogger);

        catalogSvc.HydrateOrCatchUp();
        boxSvc.RegisterPendingBoxes();

        MongoId createdBoxId = catalogSvc.AmmoBoxesByBulletId[modBulletId].BoxMongoId;
        RegisteredBoxRecord record = boxSvc.RegisteredBoxesById[createdBoxId];

        Assert.Equal(DonorMatchKind.CaliberSiblingMatchingGrid, record.MatchKind);
        Assert.Equal("assets/mod/clean_sibling.bundle", record.PrefabPath);

        TemplateItem createdTpl = env.TemplateTable.Items[createdBoxId];
        Assert.True(createdTpl.Properties!.ExaminedByDefault);
        Assert.False(createdTpl.Properties.Unlootable);
        Assert.False(createdTpl.Properties.QuestItem);

        // Even when the only available fallback donor has bad flags, OverrideProperties must sanitize them cleanly.
        BoobsTestEnvironment fallbackEnv = SptDatabaseLoader.CreateSyntheticEnvironment();
        TemplateItem fallbackDonor = fallbackEnv.TemplateTable.Items[SPTarkov.Server.Core.Models.Enums.ItemTpl.AMMOBOX_545X39_BP_30RND];
        fallbackDonor.Properties!.Unlootable = true;
        fallbackDonor.Properties.QuestItem = true;
        fallbackDonor.Properties.ExaminedByDefault = false;

        AmmoCatalogService fallbackCatalog = new(configProvider, fallbackEnv.TemplateTable, catLogger);
        CustomAmmoBoxService fallbackBoxSvc = new(fallbackCatalog, fallbackEnv.TemplateTable, fallbackEnv.LocaleService, fallbackEnv.CustomItemService, boxLogger);
        fallbackCatalog.HydrateOrCatchUp();
        BoxRegistrationSummary fallbackSummary = fallbackBoxSvc.RegisterPendingBoxes();

        Assert.Equal(173, fallbackSummary.TotalRegisteredCount);
        MongoId bpBoxId = fallbackCatalog.CuratedCatalog.AmmoBoxesByKey["5_45x39_BP"].BoxMongoId;
        TemplateItem bpCreated = fallbackEnv.TemplateTable.Items[bpBoxId];
        Assert.Equal(DonorMatchKind.FallbackBoxTypeBundle, fallbackBoxSvc.RegisteredBoxesById[bpBoxId].MatchKind);
        Assert.True(bpCreated.Properties!.ExaminedByDefault);
        Assert.False(bpCreated.Properties.Unlootable);
        Assert.False(bpCreated.Properties.QuestItem);
    }
}
