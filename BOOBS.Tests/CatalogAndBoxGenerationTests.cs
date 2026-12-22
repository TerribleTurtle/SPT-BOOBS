using System.Security.Cryptography;
using System.Text;
using BOOBS.Catalog;
using BOOBS.Core;
using BOOBS.Features;
using BOOBS.Loot;
using BOOBS.Tests.Fixtures;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils.Json;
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
            [root] = SptDatabaseLoader.CreateTemplateItem(root, default, "Node"),
            [branch] = SptDatabaseLoader.CreateTemplateItem(branch, root, "Node"),
            [leafItem] = SptDatabaseLoader.CreateTemplateItem(leafItem, branch, "Item"),
            [leafNode] = SptDatabaseLoader.CreateTemplateItem(leafNode, branch, "Node"),
            [selfLoop] = SptDatabaseLoader.CreateTemplateItem(selfLoop, selfLoop, "Item"),
            [cycleA] = SptDatabaseLoader.CreateTemplateItem(cycleA, cycleB, "Item"),
            [cycleB] = SptDatabaseLoader.CreateTemplateItem(cycleB, cycleC, "Node"),
            [cycleC] = SptDatabaseLoader.CreateTemplateItem(cycleC, cycleA, "Node")
        };

        // Build a 36-hop linear chain exceeding MaxTemplateParentTraversalDepth (32)
        MongoId chainTop = new("300000000000000000000000");
        items[chainTop] = SptDatabaseLoader.CreateTemplateItem(chainTop, default, "Node");
        MongoId prev = chainTop;
        MongoId depth32Child = default;
        MongoId depth35Child = default;
        for (int i = 1; i <= 35; i++)
        {
            MongoId cur = new($"3000000000000000000000{i:x2}");
            items[cur] = SptDatabaseLoader.CreateTemplateItem(cur, prev, "Item");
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
    public void DeterministicIdGenerator_PreservesAll186CuratedIds_Matches13NewSpt50Hashes1To1_AndHandlesCollisionsIdempotently()
    {
        CuratedCatalog catalog = CuratedCatalogLoader.LoadEmbeddedDefault();
        DeterministicIdGenerator generator = new(catalog);
        Dictionary<MongoId, TemplateItem> templates = [];

        // 1. All 186 curated bullets return exact catalog BoxMongoId
        foreach (CuratedAmmoBox curated in catalog.AmmoBoxes)
        {
            MongoId actual = generator.GetOrAssignBoxId(curated.BulletId, templates);
            Assert.Equal(curated.BoxMongoId, actual);
        }

        // 1b. All 13 newly curated SPT 5.0 boxes match DeterministicIdGenerator.ComputeHashId(bulletId, 0) 1:1
        (string Key, string ExpectedBoxId, string BulletId)[] spt50CuratedBoxes =
        [
            ("5_8x42_DBX95", "fd08a1471f04b33f9771b50b", "6a42661705016139300b2085"),
            ("5_8x42_DBP191", "138fc17629b081d048001e7f", "6a07208057b2695f9d001e63"),
            ("5_8x42_DVX12", "9d75f8a5fe9bc5c65b75ee32", "6a426637ddc63098d100ae67"),
            ("5_8x42_DVC12", "8152652c5b8cef0c8d7cd0ce", "6a42662fcb506840dd053827"),
            ("308me_LOKT", "d11a736abdb1c7b211569c8a", "67c540cfb032bbdb530201b8"),
            ("308me_ME", "5c8fda04b3a266810024b697", "67c540c3d0538d12ec036c08"),
            ("9_3x64_SP", "bd1437896dd3f85774d2fe07", "68aeed8a8906b00bc800fdd6"),
            ("9_3x64_FMJ", "3f4af479b27afd7330c1fe0b", "68bac6ca653ee6b1e406d978"),
            ("9_3x64_7N33", "efdb3804d0f7125772f65a44", "68bad8376cb22acf1107a586"),
            ("7_62x25_TTM856A1", "bdbfced96bafce8cd2cd1f6e", "68c15b4bb30038a118088bd6"),
            ("7_62x25_TTM855A1", "46f938a3de6f6d47c098a5ae", "68c15a033173b556890b5959"),
            ("7_62x25_TTM995", "d1a487f9a2a03837d915d2c9", "68c15f77ed3d7df9220debd6"),
            ("50ae_FMJBULL", "b1b2c8fc828a5feedeef704d", "6a60f36fb3d057447a095aee")
        ];
        foreach (var (key, expectedBoxHex, bulletHex) in spt50CuratedBoxes)
        {
            CuratedAmmoBox entry = catalog.AmmoBoxesByKey[key];
            MongoId expectedBoxId = new(expectedBoxHex);
            MongoId bulletId = new(bulletHex);
            Assert.Equal(bulletId, entry.BulletId);
            Assert.Equal(expectedBoxId, entry.BoxMongoId);
            Assert.Equal(expectedBoxId, DeterministicIdGenerator.ComputeHashId(bulletId, 0));
        }

        // 2. Modded bullet gets SHA256("com.jehree.boobs:ammobox:v1:" + bulletId)[0..24]
        MongoId moddedBullet1 = new("aa11bb22cc33dd44ee55ff01");
        byte[] expectedBytes0 = SHA256.HashData(Encoding.UTF8.GetBytes($"com.jehree.boobs:ammobox:v1:{moddedBullet1}"));
        MongoId expectedId0 = new(Convert.ToHexStringLower(expectedBytes0.AsSpan(0, 12)));

        Assert.Equal(expectedId0, DeterministicIdGenerator.ComputeHashId(moddedBullet1, 0));
        MongoId assigned1 = generator.GetOrAssignBoxId(moddedBullet1, templates);
        Assert.Equal(expectedId0, assigned1);

        // Delta catch-up idempotence: even after box is added to TemplateTable.Items, repeated lookup returns same ID!
        templates[assigned1] = SptDatabaseLoader.CreateTemplateItem(assigned1);
        Assert.Equal(expectedId0, generator.GetOrAssignBoxId(moddedBullet1, templates));

        // 3. Collision fallback (:1, :2) when base hash and :1 already exist in TemplateTable.Items
        MongoId moddedBullet2 = new("aa11bb22cc33dd44ee55ff02");
        MongoId cand0 = DeterministicIdGenerator.ComputeHashId(moddedBullet2, 0);
        MongoId cand1 = DeterministicIdGenerator.ComputeHashId(moddedBullet2, 1);
        MongoId cand2 = DeterministicIdGenerator.ComputeHashId(moddedBullet2, 2);

        templates[cand0] = SptDatabaseLoader.CreateTemplateItem(cand0);
        templates[cand1] = SptDatabaseLoader.CreateTemplateItem(cand1);

        MongoId resolvedCollision = generator.GetOrAssignBoxId(moddedBullet2, templates);
        Assert.Equal(cand2, resolvedCollision);

        // And remains idempotent once cand2 is registered into TemplateTable.Items
        templates[cand2] = SptDatabaseLoader.CreateTemplateItem(cand2);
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

    [Theory]
    [InlineData(10, 199.0, 0.0, false, LooseItemTier.High)]    // Zero-fuze impact HE UGL shell
    [InlineData(15, 199.0, 0.05, false, LooseItemTier.High)]   // Short-fuze HE UGL (VOG-25 / M441)
    [InlineData(10, 199.0, 0.26, false, LooseItemTier.Medium)] // Standard-fuze HE UGL (M406 / M433)
    [InlineData(0, 200.0, 0.0, false, LooseItemTier.Medium)]   // Non-fragmenting heavy UGL shell stays Medium, not High
    [InlineData(0, 160.0, 0.0, false, LooseItemTier.Low)]      // Buckshot UGL (M576)
    [InlineData(10, 199.0, 0.04, true, LooseItemTier.Low)]     // Flash/light-and-sound UGL
    public void AmmoTierClassifier_ClassifiesUglShellsByImpactFuzeAndFragments(
        int fragments,
        double damage,
        double fuzeArmTimeSec,
        bool isLightAndSound,
        LooseItemTier expected)
    {
        TemplateItem uglShell = new()
        {
            Id = new MongoId("aa0000000000000000000006"),
            Properties = new TemplateItemProperties
            {
                FragmentsCount = fragments,
                Damage = damage,
                FuzeArmTimeSec = fuzeArmTimeSec,
                IsLightAndSoundShot = isLightAndSound
            }
        };

        Assert.Equal(expected, AmmoTierClassifier.ClassifyLooseItemTier(uglShell, LooseItemCategory.UGL));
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

        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig()), repoRoot);
        var (logger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, logger);

        CatalogHydrationDelta pass1 = catalogSvc.HydrateOrCatchUp();
        Assert.Equal(188, pass1.TotalAmmoBoxes); // 186 curated + 2 valid modded rounds
        Assert.Equal(32, pass1.TotalLooseItems);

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
        Assert.Equal(188, catalogSvc.AmmoBoxes.Count);

        // Simulate late mod (500,000..599,989) adding a new magazine + round before SaveCallbacks
        MongoId lateRoundId = new("b0000000000000000000000b");
        MongoId lateMagId = new("b0000000000000000000000c");
        env.AddAmmoTemplate(lateRoundId, "patron_9x19_late_ap", "Caliber9x19PARA", 50, 48.0, handbookPrice: 800.0);
        env.AddMagazineTemplate(lateMagId, "mag_late_9x19", [lateRoundId]);
        env.TemplateTable.Items[moddedGunId].Properties!.Slots =
        [
            SptDatabaseLoader.CreateSlot("mod_magazine", [lateMagId], parent: moddedGunId.ToString())
        ];

        CatalogHydrationDelta pass2 = catalogSvc.HydrateOrCatchUp();
        Assert.Equal(1, pass2.NewAmmoBoxesAdded);
        Assert.Equal(189, pass2.TotalAmmoBoxes);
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
    public void AmmoCatalogService_LiveSptData_Discovers198PlayableAmmoAndRejects23NonPlayableItems()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateLiveEnvironment();
        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig()), repoRoot);
        var (logger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, logger);

        CatalogHydrationDelta delta = catalogSvc.HydrateOrCatchUp();

        // Exact SPT 5.0 ground truth: 221 concrete AMMO items = 198 playable + 23 non-playable
        Assert.Equal(198, catalogSvc.PlayableAmmoIds.Count);
        Assert.Equal(23, catalogSvc.RejectedAmmoIds.Count);
        Assert.Equal(186, delta.TotalAmmoBoxes);
        Assert.Equal(32, delta.TotalLooseItems);

        // Verify V40, M8230 CS gas, ROP-30_WHITE, and the 3 fixed weapon_rsp30_* flares are present
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("66dae7cbeb28f0f96809f325"))); // V40
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("69f07893e761ac1c200ae15b"))); // M8230
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("62178be9d0050232da3485d9"))); // ROP-30_WHITE
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("66d98233302686954b0c6f81"))); // RSP-30_BLUE
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("66d9f1abb16d9aacf5068468"))); // RSP-30_YELLOW_SPECIAL
        Assert.True(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("675ea3d6312c0a5c4e04e317"))); // RSP-30_FIREWORK

        // Verify unfireable patron_rsp_*, airsoft, emplacement NSV/AGS, RShG-2 rocket, event F1, and _hell26 vaccine grenades are rejected
        Assert.Contains(new MongoId("66d97834d2985e11480d5c1e"), catalogSvc.RejectedAmmoIds); // patron_rsp_blue
        Assert.Contains(new MongoId("66d9f3047b82b9a9aa055d81"), catalogSvc.RejectedAmmoIds); // patron_rsp_yellow_event
        Assert.Contains(new MongoId("675ea4891b2579e8fe0250aa"), catalogSvc.RejectedAmmoIds); // patron_rsp_newyear
        Assert.Contains(new MongoId("6241c316234b593b5676b637"), catalogSvc.RejectedAmmoIds); // patron_6mm_airsoft
        Assert.Contains(new MongoId("5d2f2ab648f03550091993ca"), catalogSvc.RejectedAmmoIds); // 12.7x108 BZT
        Assert.Contains(new MongoId("5d70e500a4b9364de70d38ce"), catalogSvc.RejectedAmmoIds); // 30x29 VOG-30
        Assert.Contains(new MongoId("67446fdd752be02c220f27b3"), catalogSvc.RejectedAmmoIds); // patron_725 rocket
        Assert.False(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("67b49e7335dec48e3e05e057"))); // weapon_grenade_f1_event
        Assert.False(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("6a9854955358fa10380b8509"))); // weapon_grenade_rde78_green_hell26
        Assert.False(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("6a9854e0788619fe8502a6b7"))); // weapon_grenade_rde68_yellow_hell26
        Assert.False(catalogSvc.LooseItemsByItemId.ContainsKey(new MongoId("676bf44c5539167c3603e869"))); // weapon_bazalt_rshg2_725
    }

    [Fact]
    public void AmmoCatalogService_IsAutoEligibleThrowWeap_RejectsHellDigitHalloweenVariants_WhilePreservingIncludedItemsOptIn()
    {
        static (MongoId Id, TemplateItem Tpl, Dictionary<MongoId, double> Prices) BuildThrowWeap(
            string name,
            double handbookPrice = 5000.0,
            bool unlootable = false,
            bool questItem = false)
        {
            MongoId id = new();
            TemplateItem tpl = new()
            {
                Id = id,
                Name = name,
                Parent = BoobsConstants.ThrowWeapBaseclassId,
                Type = "Item",
                Properties = new TemplateItemProperties
                {
                    Name = name,
                    Unlootable = unlootable,
                    QuestItem = questItem
                }
            };
            Dictionary<MongoId, double> prices = handbookPrice > 0.0
                ? new Dictionary<MongoId, double> { [id] = handbookPrice }
                : [];
            return (id, tpl, prices);
        }

        static bool CheckEligible(string name, double handbookPrice = 5000.0, bool unlootable = false, bool questItem = false)
        {
            var (id, tpl, prices) = BuildThrowWeap(name, handbookPrice, unlootable, questItem);
            return AmmoCatalogService.IsAutoEligibleThrowWeap(id, tpl, prices);
        }

        // 1. Direct boundary checks on IsAutoEligibleThrowWeap
        Assert.False(CheckEligible("weapon_grenade_rde68_yellow_hell26"));
        Assert.False(CheckEligible("weapon_grenade_rde78_green_hell26"));
        Assert.False(CheckEligible("weapon_grenade_custom_HELL2027"));
        Assert.False(CheckEligible("weapon_grenade_custom_hell9"));
        Assert.False(CheckEligible("weapon_grenade_f1_event"));
        Assert.False(CheckEligible("weapon_grenade_f1_EVENT"));
        Assert.False(CheckEligible("weapon_grenade_m67", unlootable: true));
        Assert.False(CheckEligible("weapon_grenade_m67", questItem: true));
        Assert.False(CheckEligible("weapon_grenade_m67", handbookPrice: 0.0));

        // Non-event grenades with partial substring overlap ("_shell26", digitless "_hell", non-terminal "_hell26_smoke") remain eligible
        Assert.True(CheckEligible("weapon_grenade_m8230"));
        Assert.True(CheckEligible("weapon_grenade_shell26"));
        Assert.True(CheckEligible("weapon_grenade_hell"));
        Assert.True(CheckEligible("weapon_grenade_hell26_smoke"));

        // 2. End-to-end catalog & pool gate: _hell26 is skipped under auto-discovery, but opts in via includedItems even when auto-discovery is off
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        MongoId hellGreenId = new("6a9854955358fa10380b8509");
        MongoId hellYellowId = new("6a9854e0788619fe8502a6b7");
        env.AddThrowWeapTemplate(hellGreenId, "weapon_grenade_rde78_green_hell26", handbookPrice: 5000.0, fragmentsCount: 0);
        env.AddThrowWeapTemplate(hellYellowId, "weapon_grenade_rde68_yellow_hell26", handbookPrice: 5000.0, fragmentsCount: 0);

        string repoRoot = TestRepoHelper.RepoRoot;
        ResolvedSettings autoSettings = ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true });
        AmmoCatalogService autoCatalog = new(new ConfigProvider(autoSettings, repoRoot), env.TemplateTable, TestLoggerProxy.CreateNoOp<AmmoCatalogService>());
        CatalogHydrationDelta autoDelta = autoCatalog.HydrateOrCatchUp();
        Assert.Equal(32, autoDelta.TotalLooseItems);
        Assert.False(autoCatalog.LooseItemsByItemId.ContainsKey(hellGreenId));
        Assert.False(autoCatalog.LooseItemsByItemId.ContainsKey(hellYellowId));

        ResolvedSettings optInSettings = ConfigLoader.Resolve(new BoobsConfig
        {
            EnableAutoDiscovery = false,
            IncludedItems = [hellGreenId.ToString()]
        });
        AmmoCatalogService optInCatalog = new(new ConfigProvider(optInSettings, repoRoot), env.TemplateTable, TestLoggerProxy.CreateNoOp<AmmoCatalogService>());
        CatalogHydrationDelta optInDelta = optInCatalog.HydrateOrCatchUp();
        Assert.Equal(33, optInDelta.TotalLooseItems);
        Assert.True(optInCatalog.LooseItemsByItemId.TryGetValue(hellGreenId, out ResolvedLooseItem? optedInHell));
        Assert.Equal(LooseItemCategory.Grenades, optedInHell.Category);
        Assert.False(optInCatalog.LooseItemsByItemId.ContainsKey(hellYellowId));

        WeightedLootPool optInPool = new LootWeightCalculator(optInCatalog).ComputePool(optInSettings, partyLevel: 24);
        Assert.Contains(optInPool.LooseItems, e => e.Item.ItemId == hellGreenId && e.Weight > 0.0);
        Assert.DoesNotContain(optInPool.LooseItems, e => e.Item.ItemId == hellYellowId);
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

        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(rawCfg), repoRoot);
        var (logger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, logger);

        CatalogHydrationDelta delta = catalogSvc.HydrateOrCatchUp();

        Assert.Equal(187, delta.TotalAmmoBoxes); // 186 curated + 1 opted-in round (ignoredModRoundId skipped)
        Assert.Equal(33, delta.TotalLooseItems); // 32 curated + 1 opted-in _event grenade (reloadable GL gun NOT added as flare)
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
        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(disabledCfg), repoRoot);
        var (catLogger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        var (boxLogger, _) = TestLoggerProxy.CreateRecording<CustomAmmoBoxService>();

        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, catLogger);
        CustomAmmoBoxService boxSvc = new(
            catalogSvc,
            env.TemplateTable,
            env.LocaleTable,
            env.LocaleService,
            env.CustomItemService,
            boxLogger);

        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary pass1 = boxSvc.RegisterPendingBoxes();

        Assert.Equal(187, pass1.NewlyRegisteredCount);
        Assert.Equal(187, pass1.TotalRegisteredCount);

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
        Assert.Equal("5.45x39mm 7N99 ammo pack (30 pcs)", enDb[$"{moddedBox.BoxMongoId} Name"]);
        Assert.Equal("7N99 - 5.45x39", enDb[$"{moddedBox.BoxMongoId} ShortName"]);
        Assert.Equal("Cardboard box holding 5.45x39mm 7N99 rounds (30 pcs).", enDb[$"{moddedBox.BoxMongoId} Description"]);

        // Re-running RegisterPendingBoxes with no new items is a strict no-op
        BoxRegistrationSummary repeatPass = boxSvc.RegisterPendingBoxes();
        Assert.Equal(0, repeatPass.NewlyRegisteredCount);
        Assert.Equal(187, repeatPass.TotalRegisteredCount);

        // Late pre-save catch-up (599,990): add a brand-new modded caliber round and verify only delta=1 registers
        MongoId lateBulletId = new("d00000000000000000000003");
        env.AddAmmoTemplate(lateBulletId, "patron_late_408cheytac", "Caliber408CheyTac", 62, 160.0, handbookPrice: 2500.0, stackMaxSize: 20);
        env.TemplateTable.Items[moddedGunId].Properties!.Chambers =
        [
            SptDatabaseLoader.CreateSlot("patron_in_weapon", [modded545Id, lateBulletId], parent: moddedGunId.ToString())
        ];

        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary pass2 = boxSvc.RegisterPendingBoxes();
        Assert.Equal(1, pass2.NewlyRegisteredCount);
        Assert.Equal(188, pass2.TotalRegisteredCount);

        MongoId lateBoxId = catalogSvc.AmmoBoxesByBulletId[lateBulletId].BoxMongoId;
        Assert.Equal(DonorMatchKind.FallbackBoxTypeBundle, boxSvc.RegisteredBoxesById[lateBoxId].MatchKind);
    }

    [SptDataFact]
    public void CustomAmmoBoxService_LiveSptData_Inherits185VanillaPrefabs_PreservesDonorIsolationAndFleaPolicy()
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

        Assert.Equal(229, donorSnapshots.Count);

        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig()), repoRoot);
        var (catLogger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        var (boxLogger, boxRecorder) = TestLoggerProxy.CreateRecording<CustomAmmoBoxService>();

        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, catLogger);
        CustomAmmoBoxService boxSvc = new(
            catalogSvc,
            env.TemplateTable,
            env.LocaleTable,
            env.LocaleService,
            env.CustomItemService,
            boxLogger);

        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary summary = boxSvc.RegisterPendingBoxes();

        Assert.Equal(186, summary.NewlyRegisteredCount);
        Assert.Equal(186, summary.TotalRegisteredCount);
        Assert.DoesNotContain(boxRecorder.Entries, static e => e.Level is "Warning" or "Error");

        // Verify exact donor resolution breakdown on SPT 5.0: 157 exact WxH + 1 sibling WxH + 27 any-grid = 185/186 vanilla + 1/186 fallback (Disk)
        int exactGridCount = boxSvc.RegisteredBoxesById.Values.Count(static r => r.MatchKind == DonorMatchKind.ExactBulletAndGrid);
        int siblingGridCount = boxSvc.RegisteredBoxesById.Values.Count(static r => r.MatchKind == DonorMatchKind.CaliberSiblingMatchingGrid);
        int anyGridCount = boxSvc.RegisteredBoxesById.Values.Count(static r => r.MatchKind == DonorMatchKind.ExactBulletAnyGrid);
        int fallbackCount = boxSvc.RegisteredBoxesById.Values.Count(static r => r.MatchKind == DonorMatchKind.FallbackBoxTypeBundle);

        Assert.Equal(157, exactGridCount);
        Assert.Equal(1, siblingGridCount);
        Assert.Equal(27, anyGridCount);
        Assert.Equal(185, exactGridCount + siblingGridCount + anyGridCount);
        Assert.Equal(1, fallbackCount);
        Assert.Equal(DonorMatchKind.FallbackBoxTypeBundle, boxSvc.RegisteredBoxesById[catalogSvc.CuratedCatalog.AmmoBoxesByKey["Disk"].BoxMongoId].MatchKind);
        Assert.Equal(DonorMatchKind.ExactBulletAnyGrid, boxSvc.RegisteredBoxesById[catalogSvc.CuratedCatalog.AmmoBoxesByKey["50bmg_M33"].BoxMongoId].MatchKind);

        Dictionary<MongoId, double> hbPriceById = env.TemplateTable.Handbook.Items
            .Where(static h => h.Price.HasValue)
            .GroupBy(static h => h.Id)
            .ToDictionary(static g => g.Key, static g => g.Last().Price!.Value);
        Dictionary<string, string> enLocales = env.LocaleService.GetLocaleDb("en");

        // Verify every single registered BOOBS box obeys SPT 5.0 policy and owns fresh reference instances
        foreach (CuratedAmmoBox curated in catalogSvc.CuratedCatalog.AmmoBoxes)
        {
            Assert.True(env.TemplateTable.Items.TryGetValue(curated.BoxMongoId, out TemplateItem? customTpl));
            RegisteredBoxRecord rec = boxSvc.RegisteredBoxesById[curated.BoxMongoId];
            BoxTypeDefinition boxTypeDef = catalogSvc.CuratedCatalog.BoxTypes[curated.BoxType];
            var donorSnap = donorSnapshots[rec.DonorTemplateId];
            int expectedWidth = rec.MatchKind == DonorMatchKind.FallbackBoxTypeBundle
                ? boxTypeDef.Width
                : donorSnap.Width!.Value;
            int expectedHeight = rec.MatchKind == DonorMatchKind.FallbackBoxTypeBundle
                ? boxTypeDef.Height
                : donorSnap.Height!.Value;

            Assert.Equal(BoobsConstants.AmmoBoxBaseclassId, customTpl.Parent);
            Assert.Equal(expectedWidth, customTpl.Properties!.Width);
            Assert.Equal(expectedHeight, customTpl.Properties.Height);
            Assert.Equal(expectedWidth, rec.Width);
            Assert.Equal(expectedHeight, rec.Height);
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
            Assert.NotSame(donorSnap.PrefabRef, customTpl.Properties.Prefab);
            Assert.NotSame(donorSnap.FirstSlotRef, slot);
            Assert.NotSame(donorSnap.FirstFilterRef, filter);

            Assert.EndsWith($" ammo pack ({curated.BulletCount} pcs)", enLocales[$"{curated.BoxMongoId} Name"], StringComparison.Ordinal);
            Assert.StartsWith("Cardboard box holding ", enLocales[$"{curated.BoxMongoId} Description"], StringComparison.Ordinal);
            Assert.Contains($" rounds ({curated.BulletCount} pcs).", enLocales[$"{curated.BoxMongoId} Description"], StringComparison.Ordinal);
            if (string.Equals(curated.Key, "Disk", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Contains("collector's item", enLocales[$"{curated.BoxMongoId} Description"], StringComparison.Ordinal);
            }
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
    // 6. REGRESSION TESTS (SAVE SAFETY, MODDED SHOTGUNS & DONOR FLAGS)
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

        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(cfg), repoRoot);
        var (catLogger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        var (boxLogger, _) = TestLoggerProxy.CreateRecording<CustomAmmoBoxService>();

        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, catLogger);
        CustomAmmoBoxService boxSvc = new(catalogSvc, env.TemplateTable, env.LocaleTable, env.LocaleService, env.CustomItemService, boxLogger);

        // Pass 1 (499,950): all playable boxes (186 curated + 2 playable modded) are registered for Stash save safety,
        // while active loot catalog only exposes curated + explicitly included (via BoxMongoId).
        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary pass1 = boxSvc.RegisterPendingBoxes();

        Assert.Equal(188, pass1.TotalRegisteredCount);
        Assert.Contains(earlyModBoxMongoId, boxSvc.RegisteredBoxIds);
        Assert.Contains(optedInBoxMongoId, boxSvc.RegisteredBoxIds);
        Assert.True(env.TemplateTable.Items.ContainsKey(earlyModBoxMongoId));
        Assert.True(env.TemplateTable.Items.ContainsKey(optedInBoxMongoId));

        Assert.Equal(187, catalogSvc.AmmoBoxes.Count);
        Assert.True(catalogSvc.AmmoBoxesByBoxId.ContainsKey(optedInBoxMongoId));
        Assert.False(catalogSvc.AmmoBoxesByBoxId.ContainsKey(earlyModBoxMongoId));

        // Pass 2 (599,990 pre-save catch-up): late modded playable ammo MUST ALSO register template before SaveCallbacks.
        env.AddAmmoTemplate(lateModBulletId, "patron_mod_late_556", "Caliber556x45NATO", 50, 45.0, handbookPrice: 900.0);
        env.TemplateTable.Items[modGunId].Properties!.Chambers =
        [
            SptDatabaseLoader.CreateSlot("patron_in_weapon", [earlyModBulletId, optedInByBoxIdBullet, lateModBulletId], parent: modGunId.ToString())
        ];

        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary pass2 = boxSvc.RegisterPendingBoxes();

        Assert.Equal(1, pass2.NewlyRegisteredCount);
        Assert.Equal(189, pass2.TotalRegisteredCount);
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

        string repoRoot = TestRepoHelper.RepoRoot;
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

        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true }), repoRoot);
        var (catLogger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        var (boxLogger, _) = TestLoggerProxy.CreateRecording<CustomAmmoBoxService>();

        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, catLogger);
        CustomAmmoBoxService boxSvc = new(catalogSvc, env.TemplateTable, env.LocaleTable, env.LocaleService, env.CustomItemService, boxLogger);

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
        CustomAmmoBoxService fallbackBoxSvc = new(fallbackCatalog, fallbackEnv.TemplateTable, fallbackEnv.LocaleTable, fallbackEnv.LocaleService, fallbackEnv.CustomItemService, boxLogger);
        fallbackCatalog.HydrateOrCatchUp();
        BoxRegistrationSummary fallbackSummary = fallbackBoxSvc.RegisterPendingBoxes();

        Assert.Equal(186, fallbackSummary.TotalRegisteredCount);
        MongoId bpBoxId = fallbackCatalog.CuratedCatalog.AmmoBoxesByKey["5_45x39_BP"].BoxMongoId;
        TemplateItem bpCreated = fallbackEnv.TemplateTable.Items[bpBoxId];
        Assert.Equal(DonorMatchKind.FallbackBoxTypeBundle, fallbackBoxSvc.RegisteredBoxesById[bpBoxId].MatchKind);
        Assert.True(bpCreated.Properties!.ExaminedByDefault);
        Assert.False(bpCreated.Properties.Unlootable);
        Assert.False(bpCreated.Properties.QuestItem);
    }

    // =========================================================================
    // 7. REGRESSION TESTS (GRID STRETCH, MULTI-LOCALE, BALLISTICS RETIER, RECURSIVE/SHOTGUN DISCOVERY)
    // =========================================================================

    [Fact]
    public void CustomAmmoBoxService_GridMatching_PrefersCaliberSiblingMatchingGridOverMismatchedBulletDonor_AndAdoptsDonorGridOnExactBulletAnyGrid()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();

        // Case 1: CaliberGridTest has two 1x1 (Medium, StackMaxSize=30) bullets:
        //   - modBulletA has ONLY a 2x1 exact-bullet donor, while sibling modBulletSib has a 1x1 donor.
        //   - modBulletA MUST prefer CaliberSiblingMatchingGrid (1x1) over mismatched ExactBulletAnyGrid (2x1).
        MongoId modBulletA = new("e40000000000000000000001");
        MongoId modBulletSib = new("e40000000000000000000002");
        MongoId gun1 = new("e40000000000000000000003");
        env.AddAmmoTemplate(modBulletA, "patron_grid_a", "CaliberGridTest", 35, 60.0, handbookPrice: 500.0, stackMaxSize: 30);
        env.AddAmmoTemplate(modBulletSib, "patron_grid_sib", "CaliberGridTest", 25, 60.0, handbookPrice: 400.0, stackMaxSize: 30);
        env.AddWeaponTemplate(gun1, "weapon_grid_1", "CaliberGridTest", chamberAmmoIds: [modBulletA, modBulletSib]);

        TemplateItem wideExactDonorA = env.AddAmmoBoxTemplate(
            new MongoId("e40000000000000000000011"),
            "item_box_grid_a_2x1",
            modBulletA,
            maxCount: 30,
            width: 2,
            height: 1,
            bundlePath: "assets/mod/grid_a_2x1.bundle");
        wideExactDonorA.Properties!.ExaminedByDefault = true;

        TemplateItem matchingSibDonor = env.AddAmmoBoxTemplate(
            new MongoId("e40000000000000000000012"),
            "item_box_grid_sib_1x1",
            modBulletSib,
            maxCount: 30,
            width: 1,
            height: 1,
            bundlePath: "assets/mod/grid_sib_1x1.bundle");
        matchingSibDonor.Properties!.ExaminedByDefault = true;

        // Case 2: CaliberOnlyWide has a 1x1 (Medium, StackMaxSize=30) bullet whose ONLY donor is 2x1 (no 1x1 sibling exists).
        //   - Falls back to ExactBulletAnyGrid AND adopts the donor's 2x1 Width/Height so the icon never stretches,
        //     while keeping BulletCount intact!
        MongoId modBulletWideOnly = new("e40000000000000000000004");
        MongoId gun2 = new("e40000000000000000000005");
        env.AddAmmoTemplate(modBulletWideOnly, "patron_wide_only", "CaliberOnlyWide", 30, 65.0, handbookPrice: 550.0, stackMaxSize: 30);
        env.AddWeaponTemplate(gun2, "weapon_grid_2", "CaliberOnlyWide", chamberAmmoIds: [modBulletWideOnly]);

        TemplateItem wideOnlyDonor = env.AddAmmoBoxTemplate(
            new MongoId("e40000000000000000000013"),
            "item_box_wide_only_2x1",
            modBulletWideOnly,
            maxCount: 15,
            width: 2,
            height: 1,
            bundlePath: "assets/mod/wide_only_2x1.bundle");
        wideOnlyDonor.Properties!.ExaminedByDefault = true;

        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true }), repoRoot);
        var (catLogger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        var (boxLogger, _) = TestLoggerProxy.CreateRecording<CustomAmmoBoxService>();

        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, catLogger);
        CustomAmmoBoxService boxSvc = new(catalogSvc, env.TemplateTable, env.LocaleTable, env.LocaleService, env.CustomItemService, boxLogger);

        catalogSvc.HydrateOrCatchUp();
        boxSvc.RegisterPendingBoxes();

        // Verify Case 1: CaliberSiblingMatchingGrid beat mismatched ExactBulletAnyGrid
        MongoId boxAId = catalogSvc.AmmoBoxesByBulletId[modBulletA].BoxMongoId;
        RegisteredBoxRecord recA = boxSvc.RegisteredBoxesById[boxAId];
        TemplateItem tplA = env.TemplateTable.Items[boxAId];
        Assert.Equal(DonorMatchKind.CaliberSiblingMatchingGrid, recA.MatchKind);
        Assert.Equal("assets/mod/grid_sib_1x1.bundle", recA.PrefabPath);
        Assert.Equal(1, recA.Width);
        Assert.Equal(1, recA.Height);
        Assert.Equal(1, tplA.Properties!.Width);
        Assert.Equal(1, tplA.Properties.Height);

        // Verify Case 2: ExactBulletAnyGrid adopted donor 2x1 Width/Height while preserving 30-round BulletCount
        ResolvedAmmoBox resolvedWide = catalogSvc.AmmoBoxesByBulletId[modBulletWideOnly];
        RegisteredBoxRecord recWide = boxSvc.RegisteredBoxesById[resolvedWide.BoxMongoId];
        TemplateItem tplWide = env.TemplateTable.Items[resolvedWide.BoxMongoId];
        Assert.Equal(DonorMatchKind.ExactBulletAnyGrid, recWide.MatchKind);
        Assert.Equal("assets/mod/wide_only_2x1.bundle", recWide.PrefabPath);
        Assert.Equal(2, recWide.Width);
        Assert.Equal(1, recWide.Height);
        Assert.Equal(2, tplWide.Properties!.Width);
        Assert.Equal(1, tplWide.Properties.Height);
        Assert.Equal(30, tplWide.Properties.StackSlots!.Single().MaxCount);
    }

    [Fact]
    public void CustomAmmoBoxService_MultiLocaleRegistration_PopulatesAllGlobalLocalesWithLocalizedNamesAndEnglishFallback()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        CuratedAmmoBox bt545 = CuratedCatalogLoader.LoadEmbeddedDefault().AmmoBoxesByKey["5_45x39_BT"];
        CuratedAmmoBox buck12 = CuratedCatalogLoader.LoadEmbeddedDefault().AmmoBoxesByKey["12x70_7BUCK"];

        MongoId modEnOnlyBullet = new("e50000000000000000000001");
        MongoId modGun = new("e50000000000000000000002");
        env.AddAmmoTemplate(
            modEnOnlyBullet,
            "patron_65_en_only",
            "Caliber65Creedmoor",
            penetrationPower: 42,
            damage: 68.0,
            handbookPrice: 700.0,
            localeName: "6.5mm Creedmoor AP",
            localeShortName: "6.5 AP");
        env.AddWeaponTemplate(modGun, "weapon_65_locale", "Caliber65Creedmoor", chamberAmmoIds: [modEnOnlyBullet]);

        // Ensure English 12x70 buckshot has realistic EFT name for German non-digit fallback check
        env.EnglishLocales[$"{buck12.BulletId} Name"] = "12/70 7mm buckshot";
        env.EnglishLocales[$"{buck12.BulletId} ShortName"] = "7mm";

        // Register Russian, Chinese, German in both Languages and Global, French ONLY in Global (missing from Languages),
        // and a broken locale lazy loader that throws to verify fault tolerance.
        env.LocaleTable.Languages["ru"] = "Русский";
        env.LocaleTable.Languages["ch"] = "Chinese";
        env.LocaleTable.Languages["ge"] = "German";
        env.LocaleTable.Languages["broken"] = "Broken";

        env.LocaleTable.Global["ru"] = new LazyLoad<GlobalLocaleDictionary>(() => new GlobalLocaleDictionary
        {
            [$"{bt545.BulletId} Name"] = "5.45x39мм БТ гс",
            [$"{bt545.BulletId} ShortName"] = "БТ",
            [$"{modEnOnlyBullet} Name"] = "   ", // whitespace must fall back to English
            [$"{modEnOnlyBullet} ShortName"] = ""
        }, false);

        env.LocaleTable.Global["ch"] = new LazyLoad<GlobalLocaleDictionary>(() => new GlobalLocaleDictionary
        {
            [$"{bt545.BulletId} Name"] = "5.45x39毫米 BT",
            [$"{bt545.BulletId} ShortName"] = "BT"
        }, false);

        env.LocaleTable.Global["ge"] = new LazyLoad<GlobalLocaleDictionary>(() => new GlobalLocaleDictionary
        {
            [$"{buck12.BulletId} Name"] = "Kaliber 12 7mm Postenschrot",
            [$"{buck12.BulletId} ShortName"] = "7mm"
        }, false);

        env.LocaleTable.Global["fr"] = new LazyLoad<GlobalLocaleDictionary>(() => new GlobalLocaleDictionary(), false);

        env.LocaleTable.Global["broken"] = new LazyLoad<GlobalLocaleDictionary>(
            () => throw new InvalidDataException("Simulated corrupted locale JSON"),
            false);

        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true }), repoRoot);
        var (catLogger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        var (boxLogger, boxRecorder) = TestLoggerProxy.CreateRecording<CustomAmmoBoxService>();

        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, catLogger);
        CustomAmmoBoxService boxSvc = new(catalogSvc, env.TemplateTable, env.LocaleTable, env.LocaleService, env.CustomItemService, boxLogger);

        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary summary = boxSvc.RegisterPendingBoxes();
        Assert.Equal(187, summary.NewlyRegisteredCount);

        MongoId modBoxId = catalogSvc.AmmoBoxesByBulletId[modEnOnlyBullet].BoxMongoId;

        GlobalLocaleDictionary ruDb = env.LocaleTable.Global["ru"].Value!;
        Assert.Equal("5.45x39мм БТ гс (60)", ruDb[$"{bt545.BoxMongoId} Name"]);
        Assert.Equal("БТ - 5.45x39", ruDb[$"{bt545.BoxMongoId} ShortName"]);
        Assert.Equal("5.45x39мм БТ гс (60)", ruDb[$"{bt545.BoxMongoId} Description"]);
        Assert.Equal("6.5mm Creedmoor AP ammo pack (45 pcs)", ruDb[$"{modBoxId} Name"]);
        Assert.Equal("6.5 AP - 6.5", ruDb[$"{modBoxId} ShortName"]);
        Assert.Equal("Cardboard box holding 6.5mm Creedmoor AP rounds (45 pcs).", ruDb[$"{modBoxId} Description"]);

        GlobalLocaleDictionary chDb = env.LocaleTable.Global["ch"].Value!;
        Assert.Equal("5.45x39毫米 BT (60)", chDb[$"{bt545.BoxMongoId} Name"]);
        Assert.Equal("BT - 5.45x39", chDb[$"{bt545.BoxMongoId} ShortName"]);
        Assert.Equal("5.45x39毫米 BT (60)", chDb[$"{bt545.BoxMongoId} Description"]);

        GlobalLocaleDictionary geDb = env.LocaleTable.Global["ge"].Value!;
        Assert.Equal("Kaliber 12 7mm Postenschrot (25)", geDb[$"{buck12.BoxMongoId} Name"]);
        Assert.Equal("7mm - 12/70", geDb[$"{buck12.BoxMongoId} ShortName"]);
        Assert.Equal("Kaliber 12 7mm Postenschrot (25)", geDb[$"{buck12.BoxMongoId} Description"]);

        // French (present only in LocaleTable.Global, absent from LocaleTable.Languages) still gets English fallback!
        GlobalLocaleDictionary frDb = env.LocaleTable.Global["fr"].Value!;
        Assert.Equal("6.5mm Creedmoor AP ammo pack (45 pcs)", frDb[$"{modBoxId} Name"]);
        Assert.Equal("6.5 AP - 6.5", frDb[$"{modBoxId} ShortName"]);
        Assert.Equal("Cardboard box holding 6.5mm Creedmoor AP rounds (45 pcs).", frDb[$"{modBoxId} Description"]);

        Assert.Contains(boxRecorder.Entries, static e => e.Level == "Warning" && e.Message.Contains("broken", StringComparison.OrdinalIgnoreCase));
    }

    [SptDataFact]
    public void CustomAmmoBoxService_LiveSptData_MultiLocaleGlobal_PopulatesRealRussianChineseAndGermanLocales()
    {
        string sptDataRoot = SptDatabaseLoader.GetLiveSptDataPathOrThrow();
        BoobsTestEnvironment env = SptDatabaseLoader.CreateLiveEnvironment(sptDataRoot);
        var jsonUtil = SptDatabaseLoader.CreateSptJsonUtil();

        foreach (string lang in new[] { "ru", "ch", "ge", "fr", "pl" })
        {
            string localePath = IoPath.Combine(sptDataRoot, "database", "locales", "global", $"{lang}.json");
            Dictionary<string, string> rawLocale = jsonUtil.DeserializeFromFile<Dictionary<string, string>>(localePath)
                ?? throw new InvalidDataException($"Failed loading live {lang}.json");
            env.LocaleTable.Languages[lang] = lang;
            env.LocaleTable.Global[lang] = new LazyLoad<GlobalLocaleDictionary>(() =>
            {
                GlobalLocaleDictionary dict = [];
                foreach (var (k, v) in rawLocale)
                {
                    dict[k] = v;
                }
                return dict;
            }, true);
        }

        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig()), repoRoot);
        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, TestLoggerProxy.CreateRecording<AmmoCatalogService>().Logger);
        CustomAmmoBoxService boxSvc = new(
            catalogSvc,
            env.TemplateTable,
            env.LocaleTable,
            env.LocaleService,
            env.CustomItemService,
            TestLoggerProxy.CreateRecording<CustomAmmoBoxService>().Logger);

        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary summary = boxSvc.RegisterPendingBoxes();
        Assert.Equal(186, summary.TotalRegisteredCount);

        foreach (string lang in new[] { "en", "ru", "ch", "ge", "fr", "pl" })
        {
            GlobalLocaleDictionary localeDb = env.LocaleTable.Global[lang].Value!;
            bool isNonEnglish = !string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
            foreach (CuratedAmmoBox curated in catalogSvc.CuratedCatalog.AmmoBoxes)
            {
                string boxName = localeDb[$"{curated.BoxMongoId} Name"];
                string boxShort = localeDb[$"{curated.BoxMongoId} ShortName"];
                string boxDesc = localeDb[$"{curated.BoxMongoId} Description"];

                Assert.False(string.IsNullOrWhiteSpace(boxName));
                Assert.False(string.IsNullOrWhiteSpace(boxShort));
                Assert.False(string.IsNullOrWhiteSpace(boxDesc));

                if (isNonEnglish)
                {
                    Assert.DoesNotContain("ammo pack", boxName, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(" pcs)", boxName, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("Cardboard box holding", boxName, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("Cardboard box holding", boxDesc, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("collector's item", boxDesc, StringComparison.OrdinalIgnoreCase);
                    Assert.EndsWith($" ({curated.BulletCount})", boxName, StringComparison.Ordinal);
                    Assert.Equal(boxName, boxDesc);
                }
            }
        }

        CuratedAmmoBox bt545 = catalogSvc.CuratedCatalog.AmmoBoxesByKey["5_45x39_BT"];
        Assert.Contains("5.45x39мм", env.LocaleTable.Global["ru"].Value![$"{bt545.BoxMongoId} Name"], StringComparison.Ordinal);
        Assert.Contains("5.45x39毫米", env.LocaleTable.Global["ch"].Value![$"{bt545.BoxMongoId} Name"], StringComparison.Ordinal);
        CuratedAmmoBox buck12 = catalogSvc.CuratedCatalog.AmmoBoxesByKey["12x70_7BUCK"];
        Assert.DoesNotContain("Kaliber", env.LocaleTable.Global["ge"].Value![$"{buck12.BoxMongoId} ShortName"], StringComparison.OrdinalIgnoreCase);

        CuratedAmmoBox ae50Fmj = catalogSvc.CuratedCatalog.AmmoBoxesByKey["50ae_FMJ"];
        CuratedAmmoBox bmg50Hp = catalogSvc.CuratedCatalog.AmmoBoxesByKey["50bmg_HP"];
        CuratedAmmoBox snb54R = catalogSvc.CuratedCatalog.AmmoBoxesByKey["7_62x54R_SNB"];
        CuratedAmmoBox diskBox = catalogSvc.CuratedCatalog.AmmoBoxesByKey["Disk"];
        CuratedAmmoBox dbp58 = catalogSvc.CuratedCatalog.AmmoBoxesByKey["5_8x42_DBP191"];
        CuratedAmmoBox me308 = catalogSvc.CuratedCatalog.AmmoBoxesByKey["308me_ME"];
        CuratedAmmoBox n3393 = catalogSvc.CuratedCatalog.AmmoBoxesByKey["9_3x64_7N33"];
        foreach (string lang in new[] { "en", "ru", "ch", "ge", "fr", "pl" })
        {
            GlobalLocaleDictionary db = env.LocaleTable.Global[lang].Value!;
            Assert.EndsWith(" - .50 AE", db[$"{ae50Fmj.BoxMongoId} ShortName"], StringComparison.Ordinal);
            Assert.EndsWith(" - .50 BMG", db[$"{bmg50Hp.BoxMongoId} ShortName"], StringComparison.Ordinal);
            Assert.EndsWith(" - 7.62x54R", db[$"{snb54R.BoxMongoId} ShortName"], StringComparison.Ordinal);
            Assert.EndsWith(" - 20x1", db[$"{diskBox.BoxMongoId} ShortName"], StringComparison.Ordinal);
            Assert.EndsWith(" - 5.8x42", db[$"{dbp58.BoxMongoId} ShortName"], StringComparison.Ordinal);
            Assert.EndsWith(" - .308 ME", db[$"{me308.BoxMongoId} ShortName"], StringComparison.Ordinal);
            Assert.EndsWith(" - 9.3x64", db[$"{n3393.BoxMongoId} ShortName"], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AmmoCatalogService_PostLoadBallisticsRetiering_RetiersModifiedCuratedBoxesOnNonClassic_PreservesClassicParityAndBulletCounts()
    {
        string repoRoot = TestRepoHelper.RepoRoot;
        CuratedCatalog curated = CuratedCatalogLoader.LoadEmbeddedDefault();
        CuratedAmmoBox sp5939 = curated.AmmoBoxesByKey["9x39_SP5"];       // Curated Tier = Crap (vanilla Pen=28 -> ClassifyAmmoTier=PenMedium)
        CuratedAmmoBox prs545 = curated.AmmoBoxesByKey["5_45x39_PRS"];    // Curated Tier = Crap, BulletCount = 30
        CuratedAmmoBox bs545 = curated.AmmoBoxesByKey["5_45x39_BS"];      // Curated Tier = PenVeryHigh, BulletCount = 30
        CuratedAmmoBox pso919 = curated.AmmoBoxesByKey["9x19_PSO"];       // Curated Tier = Crap, BulletCount = 50
        CuratedAmmoBox lead12 = curated.AmmoBoxesByKey["12x70_LEADSLUG"]; // Curated Tier = Crap (Shell), BulletCount = 10

        // 1. Vanilla / minor sub-threshold tweak on Balanced: hand-tuned curated tiers stay 100% untouched!
        BoobsTestEnvironment envBalanced = SptDatabaseLoader.CreateSyntheticEnvironment();
        // Give 9x39_SP5 realistic vanilla EFT stats (Pen=28, Dmg=71 -> ClassifyAmmoTier=PenMedium, whereas curated=Crap)
        envBalanced.TemplateTable.Items[sp5939.BulletId].Properties!.PenetrationPower = 28;
        envBalanced.TemplateTable.Items[sp5939.BulletId].Properties!.Damage = 71.0;

        ConfigProvider balancedCfg = new(ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Balanced) }), repoRoot);
        AmmoCatalogService balancedCatalog = new(balancedCfg, envBalanced.TemplateTable, TestLoggerProxy.CreateRecording<AmmoCatalogService>().Logger);
        balancedCatalog.HydrateOrCatchUp();

        // Unchanged stats -> 0 retiered; 9x39_SP5 stays Crap
        Assert.Equal(0, balancedCatalog.RefreshStatsAtPostLoad());
        Assert.Equal(AmmoTier.Crap, balancedCatalog.AmmoBoxesByBulletId[sp5939.BulletId].Tier);

        // Trivial +3 damage nudge within same stat band -> still 0 retiered; 9x39_SP5 stays Crap
        envBalanced.TemplateTable.Items[sp5939.BulletId].Properties!.Damage = 74.0;
        Assert.Equal(0, balancedCatalog.RefreshStatsAtPostLoad());
        Assert.Equal(AmmoTier.Crap, balancedCatalog.AmmoBoxesByBulletId[sp5939.BulletId].Tier);

        // 2. Material ballistics overhaul on Balanced: retiers modified curated boxes while preserving BoxMongoId and BulletCount!
        envBalanced.TemplateTable.Items[prs545.BulletId].Properties!.PenetrationPower = 50; // Crap -> PenVeryHigh
        envBalanced.TemplateTable.Items[bs545.BulletId].Properties!.PenetrationPower = 28;  // PenVeryHigh -> PenMedium
        envBalanced.TemplateTable.Items[pso919.BulletId].Properties!.Damage = 88.0;         // Crap -> FleshHigh
        envBalanced.TemplateTable.Items[lead12.BulletId].Properties!.PenetrationPower = 31; // Shell.Crap -> Shell.PenHigh

        int retieredCount = balancedCatalog.RefreshStatsAtPostLoad();
        Assert.Equal(4, retieredCount);

        ResolvedAmmoBox refreshedPrs = balancedCatalog.AmmoBoxesByBulletId[prs545.BulletId];
        ResolvedAmmoBox refreshedBs = balancedCatalog.AmmoBoxesByBulletId[bs545.BulletId];
        ResolvedAmmoBox refreshedPso = balancedCatalog.AmmoBoxesByBulletId[pso919.BulletId];
        ResolvedAmmoBox refreshedLead = balancedCatalog.AmmoBoxesByBulletId[lead12.BulletId];

        Assert.Equal(AmmoTier.PenVeryHigh, refreshedPrs.Tier);
        Assert.Equal(prs545.BoxMongoId, refreshedPrs.BoxMongoId);
        Assert.Equal(prs545.BulletCount, refreshedPrs.BulletCount);
        Assert.True(refreshedPrs.IsCurated);

        Assert.Equal(AmmoTier.PenMedium, refreshedBs.Tier);
        Assert.Equal(bs545.BulletCount, refreshedBs.BulletCount);
        Assert.Equal(AmmoTier.FleshHigh, refreshedPso.Tier);
        Assert.Equal(pso919.BulletCount, refreshedPso.BulletCount);
        Assert.Equal(AmmoTier.PenHigh, refreshedLead.Tier);
        Assert.Equal(lead12.BulletCount, refreshedLead.BulletCount);

        // Second RefreshStatsAtPostLoad call is idempotent
        Assert.Equal(0, balancedCatalog.RefreshStatsAtPostLoad());

        // 3. Classic preset immunity: identical ballistics mutations leave ALL 186 curated tiers & Classic weights untouched (<= 1e-9)!
        BoobsTestEnvironment envClassicClean = SptDatabaseLoader.CreateSyntheticEnvironment();
        BoobsTestEnvironment envClassicModded = SptDatabaseLoader.CreateSyntheticEnvironment();
        ResolvedSettings classicSettings = ConfigLoader.Resolve(new BoobsConfig
        {
            Preset = nameof(PresetName.Classic),
            EnableAutoDiscovery = false
        });
        ConfigProvider classicCfg = new(classicSettings, repoRoot);

        AmmoCatalogService cleanClassicCatalog = new(classicCfg, envClassicClean.TemplateTable, TestLoggerProxy.CreateRecording<AmmoCatalogService>().Logger);
        AmmoCatalogService moddedClassicCatalog = new(classicCfg, envClassicModded.TemplateTable, TestLoggerProxy.CreateRecording<AmmoCatalogService>().Logger);

        cleanClassicCatalog.HydrateOrCatchUp();
        moddedClassicCatalog.HydrateOrCatchUp();

        envClassicModded.TemplateTable.Items[prs545.BulletId].Properties!.PenetrationPower = 55;
        envClassicModded.TemplateTable.Items[bs545.BulletId].Properties!.PenetrationPower = 10;
        envClassicModded.TemplateTable.Items[pso919.BulletId].Properties!.Damage = 120.0;
        envClassicModded.TemplateTable.Items[lead12.BulletId].Properties!.PenetrationPower = 40;

        Assert.Equal(0, moddedClassicCatalog.RefreshStatsAtPostLoad());

        WeightedLootPool cleanPool = new LootWeightCalculator(cleanClassicCatalog).ComputePool(classicSettings, partyLevel: 1);
        WeightedLootPool moddedPool = new LootWeightCalculator(moddedClassicCatalog).ComputePool(classicSettings, partyLevel: 1);
        Dictionary<MongoId, double> cleanWeights = cleanPool.AmmoBoxes.ToDictionary(static e => e.Box.BoxMongoId, static e => e.Weight);

        foreach (WeightedAmmoBoxEntry entry in moddedPool.AmmoBoxes)
        {
            Assert.True(Math.Abs(entry.Weight - cleanWeights[entry.Box.BoxMongoId]) <= 1e-9);
        }
    }

    [Fact]
    public void AmmoCatalogService_RecursiveWeaponSlots_DiscoversNestedMagsAndUglsWithinDepth4_GuardsCycles_AndClassifiesSlugOnlyShotgunsAsShell()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        MongoId launcherModBaseId = new("55818b014bdc2ddc698b456b");
        MongoId modBaseNodeId = new("55802f3e4bdc2de7118b4584");
        env.TemplateTable.Items[modBaseNodeId] = SptDatabaseLoader.CreateTemplateItem(
            modBaseNodeId,
            parent: new MongoId("54009119af1c881c0700002a"),
            type: "Node",
            name: "Mod");
        env.TemplateTable.Items[launcherModBaseId] = SptDatabaseLoader.CreateTemplateItem(
            launcherModBaseId,
            parent: modBaseNodeId,
            type: "Node",
            name: "Launcher");

        // 1. Nested weapon slots (depth <= 4):
        //    Weapon (slot depth 1) -> Receiver (depth 2) -> Handguard (depth 3) -> Adapter (depth 4) -> [NestedMag, NestedM203Ugl]
        MongoId nestedBulletId = new("e60000000000000000000001");
        MongoId nestedUglShellId = new("e60000000000000000000002");
        MongoId tooDeepBulletId = new("e60000000000000000000003");
        MongoId shortPathBulletId = new("e60000000000000000000004");

        env.AddAmmoTemplate(nestedBulletId, "patron_nested_556", "Caliber556x45NATO", 40, 52.0, handbookPrice: 600.0);
        env.AddAmmoTemplate(nestedUglShellId, "patron_nested_40mm_he", "CaliberMod40mm", 1, 220.0, handbookPrice: 9000.0, stackMaxSize: 1);
        env.AddAmmoTemplate(tooDeepBulletId, "patron_toodeep_556", "Caliber556x45NATO", 40, 52.0, handbookPrice: 600.0);
        env.AddAmmoTemplate(shortPathBulletId, "patron_shortpath_556", "Caliber556x45NATO", 38, 55.0, handbookPrice: 600.0);

        MongoId nestedMagId = new("e60000000000000000000011");
        MongoId tooDeepMagId = new("e60000000000000000000012");
        MongoId shortPathMagId = new("e60000000000000000000013");
        MongoId nestedUglModId = new("e60000000000000000000014");
        env.AddMagazineTemplate(nestedMagId, "mag_nested_d4", [nestedBulletId]);
        env.AddMagazineTemplate(tooDeepMagId, "mag_toodeep_d5", [tooDeepBulletId]);
        env.AddMagazineTemplate(shortPathMagId, "mag_shortpath", [shortPathBulletId]);

        env.TemplateTable.Items[nestedUglModId] = new TemplateItem
        {
            Id = nestedUglModId,
            Name = "launcher_nested_m203",
            Parent = launcherModBaseId,
            Type = "Item",
            Properties = new TemplateItemProperties
            {
                Chambers =
                [
                    SptDatabaseLoader.CreateSlot("patron_in_weapon", [nestedUglShellId], parent: nestedUglModId.ToString())
                ]
            }
        };

        static TemplateItem CreateAttachment(MongoId id, MongoId parent, string name, params MongoId[] slotFilterIds) =>
            new()
            {
                Id = id,
                Name = name,
                Parent = parent,
                Type = "Item",
                Properties = new TemplateItemProperties
                {
                    Slots =
                    [
                        SptDatabaseLoader.CreateSlot("mod_mount", slotFilterIds, parent: id.ToString())
                    ]
                }
            };

        MongoId depth5ExtraRailId = new("e60000000000000000000020");
        MongoId sharedAdapterId = new("e60000000000000000000021");
        MongoId adapterD3Id = new("e60000000000000000000022");
        MongoId handguardD2Id = new("e60000000000000000000023");
        MongoId receiverD1Id = new("e60000000000000000000024");
        MongoId cycleAId = new("e60000000000000000000025");
        MongoId cycleBId = new("e60000000000000000000026");

        // depth5ExtraRail -> tooDeepMag (will sit at depth 5, beyond cap 4)
        env.TemplateTable.Items[depth5ExtraRailId] = CreateAttachment(depth5ExtraRailId, modBaseNodeId, "rail_d4", tooDeepMagId);
        // sharedAdapter -> shortPathMag (first visited at depth 4 via adapterD3 where children would be depth 5, THEN visited at depth 2 via weapon slot 2!)
        env.TemplateTable.Items[sharedAdapterId] = CreateAttachment(sharedAdapterId, modBaseNodeId, "shared_adapter", shortPathMagId);
        // adapterD3 (at depth 3) -> nestedMag, nestedUglMod, depth5ExtraRail, sharedAdapter (all inspected at depth 4!)
        env.TemplateTable.Items[adapterD3Id] = CreateAttachment(adapterD3Id, modBaseNodeId, "adapter_d3", nestedMagId, nestedUglModId, depth5ExtraRailId, sharedAdapterId);
        env.TemplateTable.Items[handguardD2Id] = CreateAttachment(handguardD2Id, modBaseNodeId, "hg_d2", adapterD3Id);
        env.TemplateTable.Items[receiverD1Id] = CreateAttachment(receiverD1Id, modBaseNodeId, "rec_d1", handguardD2Id);

        // Cyclic attachment pair: cycleA <-> cycleB
        env.TemplateTable.Items[cycleAId] = CreateAttachment(cycleAId, modBaseNodeId, "cycle_a", cycleBId);
        env.TemplateTable.Items[cycleBId] = CreateAttachment(cycleBId, modBaseNodeId, "cycle_b", cycleAId);

        MongoId modularRifleId = new("e60000000000000000000030");
        TemplateItem modularRifle = env.AddWeaponTemplate(modularRifleId, "weapon_modular_ar", "Caliber556x45NATO");
        modularRifle.Properties!.Slots =
        [
            SptDatabaseLoader.CreateSlot("mod_reciever", [receiverD1Id, cycleAId], parent: modularRifleId.ToString()),
            SptDatabaseLoader.CreateSlot("mod_handguard_direct", [sharedAdapterId], parent: modularRifleId.ToString())
        ];

        // 2. Slug-only modded shotguns (zero buckshot rounds in either caliber):
        //    - Shotgun A has WeapClass == "shotgun" with non-obvious caliber name "CaliberModSabot"
        //    - Shotgun B has generic WeapClass == null with shotgun caliber hint "Caliber410Bore"
        MongoId sabotSlugId = new("e60000000000000000000041");
        MongoId sabotShotgunId = new("e60000000000000000000042");
        env.AddAmmoTemplate(sabotSlugId, "patron_mod_sabot_slug", "CaliberModSabot", penetrationPower: 30, damage: 175.0, handbookPrice: 750.0, stackMaxSize: 20, ammoType: "bullet");
        TemplateItem sabotShotgun = env.AddWeaponTemplate(sabotShotgunId, "weapon_mod_sabot_sg", "CaliberModSabot", chamberAmmoIds: [sabotSlugId]);
        sabotShotgun.Properties!.WeapClass = "shotgun";

        MongoId bore410SlugId = new("e60000000000000000000043");
        MongoId bore410GunId = new("e60000000000000000000044");
        env.AddAmmoTemplate(bore410SlugId, "patron_410_slug", "Caliber410Bore", penetrationPower: 22, damage: 125.0, handbookPrice: 450.0, stackMaxSize: 20, ammoType: "bullet");
        env.AddWeaponTemplate(bore410GunId, "weapon_saiga_410", "Caliber410Bore", chamberAmmoIds: [bore410SlugId]);

        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true }), repoRoot);
        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, TestLoggerProxy.CreateRecording<AmmoCatalogService>().Logger);

        catalogSvc.HydrateOrCatchUp();

        // Depth <= 4 nested mag, nested UGL, and shorter-path shared adapter all discovered; depth 5 rejected!
        Assert.Contains(nestedBulletId, catalogSvc.PlayableAmmoIds);
        Assert.True(catalogSvc.AmmoBoxesByBulletId.ContainsKey(nestedBulletId));
        Assert.Contains(nestedUglShellId, catalogSvc.PlayableAmmoIds);
        Assert.Equal(LooseItemCategory.UGL, catalogSvc.LooseItemsByItemId[nestedUglShellId].Category);
        Assert.Contains(shortPathBulletId, catalogSvc.PlayableAmmoIds);
        Assert.True(catalogSvc.AmmoBoxesByBulletId.ContainsKey(shortPathBulletId));
        Assert.Contains(tooDeepBulletId, catalogSvc.RejectedAmmoIds);
        Assert.False(catalogSvc.AmmoBoxesByBulletId.ContainsKey(tooDeepBulletId));

        // Both slug-only shotgun calibers classified as Shell (not Default)!
        ResolvedAmmoBox sabotBox = catalogSvc.AmmoBoxesByBulletId[sabotSlugId];
        Assert.Equal("Shell", sabotBox.BoxType);
        Assert.Equal(AmmoCategoryType.Shell, sabotBox.CategoryType);
        Assert.Equal(AmmoTier.PenHigh, sabotBox.Tier); // >= 28 pen is PenHigh for Shell (would be PenMedium under Default!)

        ResolvedAmmoBox bore410Box = catalogSvc.AmmoBoxesByBulletId[bore410SlugId];
        Assert.Equal("Shell", bore410Box.BoxType);
        Assert.Equal(AmmoCategoryType.Shell, bore410Box.CategoryType);
        Assert.Equal(AmmoTier.PenMedium, bore410Box.Tier); // >= 20 pen is PenMedium for Shell (would be FleshHigh under Default!)
    }

    // =========================================================================
    // 8. REGRESSION TESTS (CALIBER SHORT LABELS, NON-EN WRAPPER ISOLATION & COLLISION CATCH-UP)
    // =========================================================================

    [Fact]
    public void CustomAmmoBoxService_CanonicalCaliberShortLabels_SpacedModdedCaliber_AndNonEnglishWrapperIsolation()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        CuratedCatalog curated = CuratedCatalogLoader.LoadEmbeddedDefault();
        CuratedAmmoBox ae50 = curated.AmmoBoxesByKey["50ae_FMJ"];
        CuratedAmmoBox bmg50 = curated.AmmoBoxesByKey["50bmg_HP"];
        CuratedAmmoBox snb54R = curated.AmmoBoxesByKey["7_62x54R_SNB"];
        CuratedAmmoBox buck20 = curated.AmmoBoxesByKey["20x70_75BUCK"];
        CuratedAmmoBox disk = curated.AmmoBoxesByKey["Disk"];

        env.EnglishLocales[$"{ae50.BulletId} Name"] = ".50 AE FMJ";
        env.EnglishLocales[$"{ae50.BulletId} ShortName"] = "FMJ";
        env.EnglishLocales[$"{bmg50.BulletId} Name"] = ".50 BMG HP";
        env.EnglishLocales[$"{bmg50.BulletId} ShortName"] = "HP";
        env.EnglishLocales[$"{snb54R.BulletId} Name"] = "7.62x54mm R SNB gzh";
        env.EnglishLocales[$"{snb54R.BulletId} ShortName"] = "SNB";
        env.EnglishLocales[$"{buck20.BulletId} Name"] = "20/70 7.5mm buckshot";
        env.EnglishLocales[$"{buck20.BulletId} ShortName"] = "7.5mm";
        env.EnglishLocales[$"{disk.BulletId} Name"] = "20x1mm disk";
        env.EnglishLocales[$"{disk.BulletId} ShortName"] = "Disk";

        // Add an uncurated modded caliber whose localized name uses French/Polish spaced "5,45 x 39" style dimensions
        MongoId spacedModBulletId = new("e70000000000000000000001");
        MongoId spacedModGunId = new("e70000000000000000000002");
        env.AddAmmoTemplate(
            spacedModBulletId,
            "patron_545_mod_custom_cal",
            "CaliberMod545Spaced",
            penetrationPower: 38,
            damage: 54.0,
            handbookPrice: 650.0,
            stackMaxSize: 40,
            localeName: "5,45 x 39 mm ModAP",
            localeShortName: "ModAP");
        env.AddWeaponTemplate(spacedModGunId, "weapon_mod_spaced", "CaliberMod545Spaced", chamberAmmoIds: [spacedModBulletId]);

        env.LocaleTable.Languages["fr"] = "French";
        env.LocaleTable.Languages["pl"] = "Polish";
        env.LocaleTable.Global["fr"] = new LazyLoad<GlobalLocaleDictionary>(() => new GlobalLocaleDictionary
        {
            // Even when localized bullet Name is identical to English (".50 AE FMJ"), non-en must NOT emit English wrapper words!
            [$"{ae50.BulletId} Name"] = ".50 AE FMJ",
            [$"{ae50.BulletId} ShortName"] = "FMJ",
            [$"{snb54R.BulletId} Name"] = "7,62 x 54 mm R SNB gzh",
            [$"{snb54R.BulletId} ShortName"] = "SNB",
            [$"{disk.BulletId} Name"] = "Disque 20 x 1 mm",
            [$"{disk.BulletId} ShortName"] = "Disque",
            [$"{spacedModBulletId} Name"] = "5,45 x 39 mm ModAP",
            [$"{spacedModBulletId} ShortName"] = "ModAP"
        }, false);

        env.LocaleTable.Global["pl"] = new LazyLoad<GlobalLocaleDictionary>(() => new GlobalLocaleDictionary
        {
            [$"{buck20.BulletId} Name"] = "Amunicja śrutowa 20/70 7,5 mm",
            [$"{buck20.BulletId} ShortName"] = "7,5 mm",
            [$"{disk.BulletId} Name"] = "Dysk 20 x 1 mm",
            [$"{disk.BulletId} ShortName"] = "Dysk"
        }, false);

        string repoRoot = TestRepoHelper.RepoRoot;
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true }), repoRoot);
        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, TestLoggerProxy.CreateRecording<AmmoCatalogService>().Logger);
        CustomAmmoBoxService boxSvc = new(
            catalogSvc,
            env.TemplateTable,
            env.LocaleTable,
            env.LocaleService,
            env.CustomItemService,
            TestLoggerProxy.CreateRecording<CustomAmmoBoxService>().Logger);

        catalogSvc.HydrateOrCatchUp();
        boxSvc.RegisterPendingBoxes();

        MongoId spacedModBoxId = catalogSvc.AmmoBoxesByBulletId[spacedModBulletId].BoxMongoId;

        Dictionary<string, string> enDb = env.LocaleService.GetLocaleDb("en");
        Assert.Equal(".50 AE FMJ ammo pack (30 pcs)", enDb[$"{ae50.BoxMongoId} Name"]);
        Assert.Equal("FMJ - .50 AE", enDb[$"{ae50.BoxMongoId} ShortName"]);
        Assert.Equal(".50 BMG HP ammo pack (25 pcs)", enDb[$"{bmg50.BoxMongoId} Name"]);
        Assert.Equal("HP - .50 BMG", enDb[$"{bmg50.BoxMongoId} ShortName"]);
        Assert.Equal("SNB - 7.62x54R", enDb[$"{snb54R.BoxMongoId} ShortName"]);
        Assert.Equal("7.5mm - 20/70", enDb[$"{buck20.BoxMongoId} ShortName"]);
        Assert.Equal("20x1mm disk ammo pack (100 pcs)", enDb[$"{disk.BoxMongoId} Name"]);
        Assert.Equal("Disk - 20x1", enDb[$"{disk.BoxMongoId} ShortName"]);
        Assert.Equal(
            "Cardboard box holding 20x1mm disk rounds (100 pcs). The disk ammo box is incredibly rare! You should probably keep it as a collector's item...",
            enDb[$"{disk.BoxMongoId} Description"]);
        Assert.Equal("ModAP - 5.45x39", enDb[$"{spacedModBoxId} ShortName"]);

        GlobalLocaleDictionary frDb = env.LocaleTable.Global["fr"].Value!;
        Assert.Equal(".50 AE FMJ (30)", frDb[$"{ae50.BoxMongoId} Name"]);
        Assert.Equal(".50 AE FMJ (30)", frDb[$"{ae50.BoxMongoId} Description"]);
        Assert.Equal("FMJ - .50 AE", frDb[$"{ae50.BoxMongoId} ShortName"]);
        Assert.Equal("7,62 x 54 mm R SNB gzh (20)", frDb[$"{snb54R.BoxMongoId} Name"]);
        Assert.Equal("SNB - 7.62x54R", frDb[$"{snb54R.BoxMongoId} ShortName"]);
        Assert.Equal("Disque 20 x 1 mm (100)", frDb[$"{disk.BoxMongoId} Name"]);
        Assert.Equal("Disque 20 x 1 mm (100)", frDb[$"{disk.BoxMongoId} Description"]);
        Assert.Equal("Disque - 20x1", frDb[$"{disk.BoxMongoId} ShortName"]);
        Assert.Equal("ModAP - 5.45x39", frDb[$"{spacedModBoxId} ShortName"]);

        GlobalLocaleDictionary plDb = env.LocaleTable.Global["pl"].Value!;
        Assert.Equal("Amunicja śrutowa 20/70 7,5 mm (30)", plDb[$"{buck20.BoxMongoId} Name"]);
        Assert.Equal("7,5 mm - 20/70", plDb[$"{buck20.BoxMongoId} ShortName"]);
        Assert.Equal("Dysk 20 x 1 mm (100)", plDb[$"{disk.BoxMongoId} Name"]);
        Assert.Equal("Dysk 20 x 1 mm (100)", plDb[$"{disk.BoxMongoId} Description"]);
    }

    [Fact]
    public void CustomAmmoBoxService_CollidedBoxMongoId_WarnsOnceAcrossPreSaveCatchUp_AndStaysOutOfRegisteredBoxIds()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        CuratedCatalog curated = CuratedCatalogLoader.LoadEmbeddedDefault();
        CuratedAmmoBox collidedBp = curated.AmmoBoxesByKey["5_45x39_BP"];

        env.TemplateTable.Items[collidedBp.BoxMongoId] = SptDatabaseLoader.CreateTemplateItem(
            collidedBp.BoxMongoId,
            parent: BoobsConstants.AmmoBoxBaseclassId,
            type: "Item",
            name: "external_colliding_box");

        string repoRoot = TestRepoHelper.RepoRoot;
        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true });
        ConfigProvider configProvider = new(settings, repoRoot);
        var (catLogger, _) = TestLoggerProxy.CreateRecording<AmmoCatalogService>();
        var (boxLogger, boxRecorder) = TestLoggerProxy.CreateRecording<CustomAmmoBoxService>();

        AmmoCatalogService catalogSvc = new(configProvider, env.TemplateTable, catLogger);
        CustomAmmoBoxService boxSvc = new(catalogSvc, env.TemplateTable, env.LocaleTable, env.LocaleService, env.CustomItemService, boxLogger);

        // Pass 1 (499,950): registers 185 boxes and warns once on collidedBp
        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary pass1 = boxSvc.RegisterPendingBoxes();
        Assert.Equal(185, pass1.NewlyRegisteredCount);
        Assert.Equal(185, pass1.TotalRegisteredCount);
        Assert.DoesNotContain(collidedBp.BoxMongoId, boxSvc.RegisteredBoxIds);
        Assert.False(boxSvc.RegisteredBoxesById.ContainsKey(collidedBp.BoxMongoId));
        Assert.Single(boxRecorder.Entries, e => e.Level == "Warning" && e.Message.Contains(collidedBp.BoxMongoId.ToString(), StringComparison.Ordinal));

        // Pass 2 (599,990 catch-up): repeat + late modded bullet must NOT re-warn on collidedBp or leak it into RegisteredBoxIds
        BoxRegistrationSummary repeat = boxSvc.RegisterPendingBoxes();
        Assert.Equal(0, repeat.NewlyRegisteredCount);
        Assert.Single(boxRecorder.Entries, e => e.Level == "Warning" && e.Message.Contains(collidedBp.BoxMongoId.ToString(), StringComparison.Ordinal));

        MongoId lateBulletId = new("e70000000000000000000011");
        MongoId lateGunId = new("e70000000000000000000012");
        env.AddAmmoTemplate(lateBulletId, "patron_late_catchup_check", "Caliber556x45NATO", 40, 50.0, handbookPrice: 600.0);
        env.AddWeaponTemplate(lateGunId, "weapon_late_catchup_check", "Caliber556x45NATO", chamberAmmoIds: [lateBulletId]);

        catalogSvc.HydrateOrCatchUp();
        BoxRegistrationSummary pass2 = boxSvc.RegisterPendingBoxes();
        Assert.Equal(1, pass2.NewlyRegisteredCount);
        Assert.Equal(186, pass2.TotalRegisteredCount);
        Assert.DoesNotContain(collidedBp.BoxMongoId, boxSvc.RegisteredBoxIds);
        Assert.Single(boxRecorder.Entries, e => e.Level == "Warning" && e.Message.Contains(collidedBp.BoxMongoId.ToString(), StringComparison.Ordinal));

        WeightedLootPool pool = new LootWeightCalculator(catalogSvc, boxSvc).ComputePool(settings, partyLevel: 24);
        Assert.DoesNotContain(pool.AmmoBoxes, e => e.Box.BoxMongoId == collidedBp.BoxMongoId);
    }

    [Fact]
    public void CustomAmmoBoxService_PartialAndTotalRegistrationExceptions_PublishStateAndNeverFailOpen()
    {
        CuratedCatalog curated = CuratedCatalogLoader.LoadEmbeddedDefault();
        CuratedAmmoBox bp545 = curated.AmmoBoxesByKey["5_45x39_BP"];
        CuratedAmmoBox bs545 = curated.AmmoBoxesByKey["5_45x39_BS"];
        ResolvedAmmoBox box1 = new(bp545.Key, bp545.BoxMongoId, bp545.BulletId, bp545.Caliber, bp545.BoxType, bp545.BulletCount, bp545.Tier, IsCurated: true);
        ResolvedAmmoBox box2 = new(bs545.Key, bs545.BoxMongoId, bs545.BulletId, bs545.Caliber, bs545.BoxType, bs545.BulletCount, bs545.Tier, IsCurated: true);

        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig { Preset = nameof(PresetName.Balanced) });

        // 1. Total failure before any box registers: HasRunRegistration must STILL become true
        //    so LootWeightCalculator.ComputePool returns 0 boxes instead of failing open.
        BoobsTestEnvironment envTotal = SptDatabaseLoader.CreateSyntheticEnvironment();
        ThrowingCatalogStub throwingCatalog = new(curated, [box1, box2], throwOnCuratedCatalog: true);
        CustomAmmoBoxService totalFailSvc = new(
            throwingCatalog,
            envTotal.TemplateTable,
            envTotal.LocaleTable,
            envTotal.LocaleService,
            envTotal.CustomItemService,
            TestLoggerProxy.CreateRecording<CustomAmmoBoxService>().Logger);

        Assert.Throws<InvalidOperationException>(() => totalFailSvc.RegisterPendingBoxes());
        Assert.True(totalFailSvc.HasRunRegistration);
        Assert.Empty(totalFailSvc.RegisteredBoxIds);

        WeightedLootPool totalFailPool = new LootWeightCalculator(throwingCatalog, totalFailSvc).ComputePool(settings, partyLevel: 24);
        Assert.Empty(totalFailPool.AmmoBoxes);

        // 2. Partial failure mid-loop: box1 succeeds, then box2 throws during registration.
        //    HasRunRegistration must become true with ONLY box1 published, and ComputePool must emit only box1.
        BoobsTestEnvironment envPartial = SptDatabaseLoader.CreateSyntheticEnvironment();
        ResolvedAmmoBox throwingBox2 = box2 with { BoxType = null! };
        ThrowingCatalogStub partialCatalog = new(curated, [box1, throwingBox2], throwOnCuratedCatalog: false);
        CustomAmmoBoxService partialFailSvc = new(
            partialCatalog,
            envPartial.TemplateTable,
            envPartial.LocaleTable,
            envPartial.LocaleService,
            envPartial.CustomItemService,
            TestLoggerProxy.CreateRecording<CustomAmmoBoxService>().Logger);

        Assert.Throws<ArgumentNullException>(() => partialFailSvc.RegisterPendingBoxes());
        Assert.True(partialFailSvc.HasRunRegistration);
        MongoId soleRegisteredId = Assert.Single(partialFailSvc.RegisteredBoxIds);
        Assert.Equal(box1.BoxMongoId, soleRegisteredId);
        Assert.True(partialFailSvc.RegisteredBoxesById.ContainsKey(box1.BoxMongoId));
        Assert.False(partialFailSvc.RegisteredBoxesById.ContainsKey(box2.BoxMongoId));

        WeightedLootPool partialPool = new LootWeightCalculator(partialCatalog, partialFailSvc).ComputePool(settings, partyLevel: 24);
        WeightedAmmoBoxEntry solePoolEntry = Assert.Single(partialPool.AmmoBoxes);
        Assert.Equal(box1.BoxMongoId, solePoolEntry.Box.BoxMongoId);
    }

    [Fact]
    public void AmmoCatalogService_IncludedItemsByDeterministicBoxMongoId_OptsInNonAutoEligibleAmmoEvenWhenAutoDiscoveryDisabled()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        MongoId orphanBulletId = new("e80000000000000000000001");
        env.AddAmmoTemplate(
            orphanBulletId,
            "patron_orphan_optin_by_boxid",
            "Caliber556x45NATO",
            penetrationPower: 42,
            damage: 54.0,
            handbookPrice: null); // non-auto-eligible: no handbook price AND no weapon reference

        MongoId deterministicBoxId = DeterministicIdGenerator.ComputeHashId(orphanBulletId);
        string repoRoot = TestRepoHelper.RepoRoot;

        // Control: without includedItems, orphanBulletId is rejected
        ResolvedSettings controlSettings = ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true });
        AmmoCatalogService controlCatalog = new(
            new ConfigProvider(controlSettings, repoRoot),
            env.TemplateTable,
            TestLoggerProxy.CreateRecording<AmmoCatalogService>().Logger);
        controlCatalog.HydrateOrCatchUp();
        Assert.Contains(orphanBulletId, controlCatalog.RejectedAmmoIds);
        Assert.False(controlCatalog.AllTemplateAmmoBoxesByBulletId.ContainsKey(orphanBulletId));

        // Opt-in via deterministic BoxMongoId with enableAutoDiscovery: false must discover, register, and spawn it
        ResolvedSettings optInSettings = ConfigLoader.Resolve(new BoobsConfig
        {
            EnableAutoDiscovery = false,
            IncludedItems = [deterministicBoxId.ToString()]
        });
        AmmoCatalogService optInCatalog = new(
            new ConfigProvider(optInSettings, repoRoot),
            env.TemplateTable,
            TestLoggerProxy.CreateRecording<AmmoCatalogService>().Logger);
        CustomAmmoBoxService optInBoxes = new(
            optInCatalog,
            env.TemplateTable,
            env.LocaleTable,
            env.LocaleService,
            env.CustomItemService,
            TestLoggerProxy.CreateRecording<CustomAmmoBoxService>().Logger);

        optInCatalog.HydrateOrCatchUp();
        optInBoxes.RegisterPendingBoxes();

        Assert.Contains(orphanBulletId, optInCatalog.PlayableAmmoIds);
        Assert.DoesNotContain(orphanBulletId, optInCatalog.RejectedAmmoIds);
        Assert.True(optInCatalog.AmmoBoxesByBoxId.TryGetValue(deterministicBoxId, out ResolvedAmmoBox? resolvedBox));
        Assert.Equal(orphanBulletId, resolvedBox.BulletId);
        Assert.Contains(deterministicBoxId, optInBoxes.RegisteredBoxIds);

        WeightedLootPool pool = new LootWeightCalculator(optInCatalog, optInBoxes).ComputePool(optInSettings, partyLevel: 24);
        Assert.Contains(pool.AmmoBoxes, e => e.Box.BoxMongoId == deterministicBoxId);
    }

    [Fact]
    public void AmmoCatalogService_SlotFilterNodeExpansion_DiscoversConcreteDescendantModsMagazinesLauncherModsAndAmmo()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();

        MongoId customAmmoNodeId = new("e90000000000000000000001");
        MongoId customMagAmmoNodeId = new("e90000000000000000000002");
        MongoId customMagNodeId = new("e90000000000000000000003");
        MongoId customModNodeId = new("e90000000000000000000004");
        MongoId customLauncherNodeId = new("e90000000000000000000005");
        MongoId launcherModBaseId = new("55818b014bdc2ddc698b456b");
        MongoId modRootBaseId = new("5448fe124bdc2da5018b4567");

        env.TemplateTable.Items[modRootBaseId] = SptDatabaseLoader.CreateTemplateItem(modRootBaseId, default, "Node", "Mod");
        env.TemplateTable.Items[launcherModBaseId] = SptDatabaseLoader.CreateTemplateItem(launcherModBaseId, modRootBaseId, "Node", "Launcher");
        env.TemplateTable.Items[customAmmoNodeId] = SptDatabaseLoader.CreateTemplateItem(customAmmoNodeId, BoobsConstants.AmmoBaseclassId, "Node", "CustomAmmoNode");
        env.TemplateTable.Items[customMagAmmoNodeId] = SptDatabaseLoader.CreateTemplateItem(customMagAmmoNodeId, BoobsConstants.AmmoBaseclassId, "Node", "CustomMagAmmoNode");
        env.TemplateTable.Items[customMagNodeId] = SptDatabaseLoader.CreateTemplateItem(customMagNodeId, BoobsConstants.MagazineBaseclassId, "Node", "CustomMagNode");
        env.TemplateTable.Items[customModNodeId] = SptDatabaseLoader.CreateTemplateItem(customModNodeId, modRootBaseId, "Node", "CustomHandguardNode");
        env.TemplateTable.Items[customLauncherNodeId] = SptDatabaseLoader.CreateTemplateItem(customLauncherNodeId, launcherModBaseId, "Node", "CustomLauncherModNode");

        MongoId chamberBulletId = new("e90000000000000000000011");
        MongoId unlootableChamberBulletId = new("e90000000000000000000012");
        MongoId magDirectBulletId = new("e90000000000000000000013");
        MongoId magNodeBulletId = new("e90000000000000000000014");
        MongoId unlootableMagBulletId = new("e90000000000000000000015");
        MongoId uglNodeShellId = new("e90000000000000000000016");

        TemplateItem chamberBullet = env.AddAmmoTemplate(chamberBulletId, "patron_node_chamber", "Caliber68x51Mod", 38, 62.0, handbookPrice: 500.0);
        chamberBullet.Parent = customAmmoNodeId;
        TemplateItem unlootableChamberBullet = env.AddAmmoTemplate(unlootableChamberBulletId, "patron_node_unlootable", "Caliber68x51Mod", 99, 99.0, handbookPrice: 500.0, unlootable: true);
        unlootableChamberBullet.Parent = customAmmoNodeId;

        env.AddAmmoTemplate(magDirectBulletId, "patron_node_mag_direct", "Caliber68x51Mod", 32, 68.0, handbookPrice: 400.0);
        TemplateItem magNodeBullet = env.AddAmmoTemplate(magNodeBulletId, "patron_node_mag_nested", "Caliber68x51Mod", 45, 58.0, handbookPrice: 700.0);
        magNodeBullet.Parent = customMagAmmoNodeId;
        env.AddAmmoTemplate(unlootableMagBulletId, "patron_node_unlootable_mag", "Caliber68x51Mod", 50, 50.0, handbookPrice: 700.0);
        env.AddAmmoTemplate(uglNodeShellId, "patron_node_ugl_shell", "Caliber40mmMod", 5, 180.0, handbookPrice: 3000.0);

        // Concrete magazines under customMagNodeId (one valid referencing both direct bullet and customMagAmmoNodeId, one unlootable)
        MongoId validMagId = new("e90000000000000000000021");
        TemplateItem validMag = env.AddMagazineTemplate(validMagId, "mag_node_valid", [magDirectBulletId, customMagAmmoNodeId]);
        validMag.Parent = customMagNodeId;

        MongoId unlootableMagId = new("e90000000000000000000022");
        TemplateItem unlootableMag = env.AddMagazineTemplate(unlootableMagId, "mag_node_unlootable", [unlootableMagBulletId], unlootable: true);
        unlootableMag.Parent = customMagNodeId;

        // Concrete handguard under customModNodeId whose slot references customLauncherNodeId
        MongoId handguardId = new("e90000000000000000000031");
        env.TemplateTable.Items[handguardId] = new TemplateItem
        {
            Id = handguardId,
            Name = "handguard_node_descendant",
            Parent = customModNodeId,
            Type = "Item",
            Properties = new TemplateItemProperties
            {
                Slots =
                [
                    SptDatabaseLoader.CreateSlot("mod_launcher", [customLauncherNodeId], parent: handguardId.ToString())
                ]
            }
        };

        // Concrete UGL attachment under customLauncherNodeId whose chamber references uglNodeShellId
        MongoId uglAttachmentId = new("e90000000000000000000032");
        env.TemplateTable.Items[uglAttachmentId] = new TemplateItem
        {
            Id = uglAttachmentId,
            Name = "ugl_node_descendant",
            Parent = customLauncherNodeId,
            Type = "Item",
            Properties = new TemplateItemProperties
            {
                Chambers =
                [
                    SptDatabaseLoader.CreateSlot("patron_in_weapon", [uglNodeShellId], parent: uglAttachmentId.ToString())
                ]
            }
        };

        // Modded rifle referencing ONLY Node IDs in Chambers and Slots
        MongoId rifleId = new("e90000000000000000000041");
        env.TemplateTable.Items[rifleId] = new TemplateItem
        {
            Id = rifleId,
            Name = "weapon_modded_node_filters",
            Parent = BoobsConstants.WeaponBaseclassId,
            Type = "Item",
            Properties = new TemplateItemProperties
            {
                AmmoCaliber = "Caliber68x51Mod",
                Chambers =
                [
                    SptDatabaseLoader.CreateSlot("patron_in_weapon", [customAmmoNodeId], parent: rifleId.ToString())
                ],
                Slots =
                [
                    SptDatabaseLoader.CreateSlot("mod_magazine", [customMagNodeId], parent: rifleId.ToString()),
                    SptDatabaseLoader.CreateSlot("mod_handguard", [customModNodeId], parent: rifleId.ToString())
                ]
            }
        };

        string repoRoot = TestRepoHelper.RepoRoot;
        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true });
        AmmoCatalogService catalog = new(
            new ConfigProvider(settings, repoRoot),
            env.TemplateTable,
            TestLoggerProxy.CreateRecording<AmmoCatalogService>().Logger);

        catalog.HydrateOrCatchUp();

        Assert.True(catalog.AmmoBoxesByBulletId.ContainsKey(chamberBulletId));
        Assert.True(catalog.AmmoBoxesByBulletId.ContainsKey(magDirectBulletId));
        Assert.True(catalog.AmmoBoxesByBulletId.ContainsKey(magNodeBulletId));
        Assert.True(catalog.LooseItemsByItemId.TryGetValue(uglNodeShellId, out ResolvedLooseItem? resolvedUgl));
        Assert.Equal(LooseItemCategory.UGL, resolvedUgl.Category);

        Assert.Contains(unlootableChamberBulletId, catalog.RejectedAmmoIds);
        Assert.Contains(unlootableMagBulletId, catalog.RejectedAmmoIds);
    }

    [Fact]
    public void AmmoCatalogService_DeferredWttCaliberFiltersAtPostLoad_PreRegistersSaveSafeAndPromotesOnlyPlayable()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();

        // Simulate WTT-CommonLib mods (LotsOfAmmo + MSGA): ammo templates exist at Preload,
        // while addCaliberToAllCloneLocations defers weapon/mag filter patching until PostLoad (1,000,000).
        MongoId wtt9x19Id = new("ea0000000000000000000001");
        MongoId wttFrag12Id = new("ea0000000000000000000002");
        MongoId orphanBeowulfId = new("ea0000000000000000000003");
        MongoId pistolId = new("ea0000000000000000000010");
        MongoId shotgunId = new("ea0000000000000000000011");

        MongoId shotgunBaseId = new("5447b6094bdc2dc3278b4567");
        env.TemplateTable.Items[shotgunBaseId] = new TemplateItem
        {
            Id = shotgunBaseId,
            Name = "Shotgun",
            Parent = BoobsConstants.WeaponBaseclassId,
            Type = "Node",
            Properties = new TemplateItemProperties()
        };

        env.AddAmmoTemplate(wtt9x19Id, "patron_9x19_loa_ftx", "Caliber9x19PARA", penetrationPower: 10, damage: 78.0, handbookPrice: 260.0);
        env.AddAmmoTemplate(wttFrag12Id, "patron_12g_frag12", "Caliber12g", penetrationPower: 30, damage: 203.0, handbookPrice: 1200.0);
        env.AddAmmoTemplate(orphanBeowulfId, "patron_50beowulf_orphan", "Caliber127x42", penetrationPower: 45, damage: 110.0, handbookPrice: 1050.0);
        env.AddWeaponTemplate(pistolId, "weapon_test_9x19", "Caliber9x19PARA", chamberAmmoIds: []);
        env.AddWeaponTemplate(
            shotgunId,
            "weapon_test_12g_shotgun",
            "Caliber12g",
            parentId: shotgunBaseId,
            chamberAmmoIds: []);

        string repoRoot = TestRepoHelper.RepoRoot;
        ResolvedSettings settings = ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = true });
        AmmoCatalogService catalog = new(
            new ConfigProvider(settings, repoRoot),
            env.TemplateTable,
            TestLoggerProxy.CreateRecording<AmmoCatalogService>().Logger);
        CustomAmmoBoxService boxSvc = new(
            catalog,
            env.TemplateTable,
            env.LocaleTable,
            env.LocaleService,
            env.CustomItemService,
            TestLoggerProxy.CreateRecording<CustomAmmoBoxService>().Logger);

        // Pre-save passes (499,950 & 599,990): none of the 3 are in weapon filters yet.
        // Box templates are pre-registered dormant for save-file safety, NOT active in the loot pool.
        catalog.HydrateOrCatchUp();
        boxSvc.RegisterPendingBoxes();

        Assert.False(catalog.AmmoBoxesByBulletId.ContainsKey(wtt9x19Id));
        Assert.False(catalog.AmmoBoxesByBulletId.ContainsKey(wttFrag12Id));
        Assert.False(catalog.AmmoBoxesByBulletId.ContainsKey(orphanBeowulfId));
        Assert.True(catalog.AllTemplateAmmoBoxesByBulletId.ContainsKey(wtt9x19Id));
        Assert.True(catalog.AllTemplateAmmoBoxesByBulletId.ContainsKey(wttFrag12Id));
        Assert.True(catalog.AllTemplateAmmoBoxesByBulletId.ContainsKey(orphanBeowulfId));
        Assert.Contains(catalog.AllTemplateAmmoBoxesByBulletId[wtt9x19Id].BoxMongoId, boxSvc.RegisteredBoxIds);
        Assert.Contains(catalog.AllTemplateAmmoBoxesByBulletId[wttFrag12Id].BoxMongoId, boxSvc.RegisteredBoxIds);
        Assert.Contains(wtt9x19Id, catalog.RejectedAmmoIds);
        Assert.Contains(wttFrag12Id, catalog.RejectedAmmoIds);
        Assert.Contains(orphanBeowulfId, catalog.RejectedAmmoIds);

        // Simulate SaveCallbacks lock (600,000) and WTTServerCommonLibPostSptLoad (1,000,000):
        // WTT wires 9x19 and FRAG-12 into weapon filters, while Beowulf still has no gun installed.
        env.TemplateTable.Items[pistolId].Properties!.Chambers =
        [
            new Slot
            {
                Id = "ea0000000000000000000020",
                Parent = pistolId,
                Properties = new SlotProperties { Filters = [new SlotFilter { Filter = [wtt9x19Id] }] }
            }
        ];
        env.TemplateTable.Items[shotgunId].Properties!.Chambers =
        [
            new Slot
            {
                Id = "ea0000000000000000000021",
                Parent = shotgunId,
                Properties = new SlotProperties { Filters = [new SlotFilter { Filter = [wttFrag12Id] }] }
            }
        ];

        // PostLoad+100,000 (1,100,000): RefreshStatsAtPostLoad promotes newly wired bullets into active pool.
        int retiered = catalog.RefreshStatsAtPostLoad();
        Assert.Equal(0, retiered);
        Assert.Equal(2, catalog.PostLoadPromotedCount);

        Assert.True(catalog.AmmoBoxesByBulletId.TryGetValue(wtt9x19Id, out ResolvedAmmoBox? promoted9x19));
        Assert.True(catalog.AmmoBoxesByBulletId.TryGetValue(wttFrag12Id, out ResolvedAmmoBox? promotedFrag12));
        Assert.Equal("9x19", promoted9x19.Caliber);
        Assert.Equal("12x70", promotedFrag12.Caliber);
        Assert.Equal(AmmoCategoryType.Shell, promotedFrag12.CategoryType);
        Assert.Contains(wtt9x19Id, catalog.PlayableAmmoIds);
        Assert.Contains(wttFrag12Id, catalog.PlayableAmmoIds);
        Assert.DoesNotContain(wtt9x19Id, catalog.RejectedAmmoIds);
        Assert.DoesNotContain(wttFrag12Id, catalog.RejectedAmmoIds);

        // Unfireable Beowulf round stays dormant and excluded from active loot pool.
        Assert.False(catalog.AmmoBoxesByBulletId.ContainsKey(orphanBeowulfId));
        Assert.Contains(orphanBeowulfId, catalog.RejectedAmmoIds);

        WeightedLootPool pool = new LootWeightCalculator(catalog, boxSvc).ComputePool(settings, partyLevel: 24);
        Assert.Contains(pool.AmmoBoxes, e => e.Box.BulletId == wtt9x19Id);
        Assert.Contains(pool.AmmoBoxes, e => e.Box.BulletId == wttFrag12Id);
        Assert.DoesNotContain(pool.AmmoBoxes, e => e.Box.BulletId == orphanBeowulfId);

        // Second PostLoad refresh is idempotent.
        Assert.Equal(0, catalog.RefreshStatsAtPostLoad());
        Assert.Equal(0, catalog.PostLoadPromotedCount);

        // Verify enableAutoDiscovery: false keeps deferred boxes dormant even after PostLoad wiring.
        ResolvedSettings disabledAutoSettings = ConfigLoader.Resolve(new BoobsConfig { EnableAutoDiscovery = false });
        AmmoCatalogService disabledCatalog = new(
            new ConfigProvider(disabledAutoSettings, repoRoot),
            env.TemplateTable,
            TestLoggerProxy.CreateRecording<AmmoCatalogService>().Logger);
        env.TemplateTable.Items[pistolId].Properties!.Chambers = [];
        disabledCatalog.HydrateOrCatchUp();
        env.TemplateTable.Items[pistolId].Properties!.Chambers =
        [
            new Slot
            {
                Id = "ea0000000000000000000020",
                Parent = pistolId,
                Properties = new SlotProperties { Filters = [new SlotFilter { Filter = [wtt9x19Id] }] }
            }
        ];
        disabledCatalog.RefreshStatsAtPostLoad();
        Assert.False(disabledCatalog.AmmoBoxesByBulletId.ContainsKey(wtt9x19Id));
        Assert.True(disabledCatalog.AllTemplateAmmoBoxesByBulletId.ContainsKey(wtt9x19Id));
    }

    private sealed class ThrowingCatalogStub(
        CuratedCatalog curated,
        IReadOnlyList<ResolvedAmmoBox> boxes,
        bool throwOnCuratedCatalog) : IAmmoCatalogService
    {
        public CuratedCatalog CuratedCatalog => throwOnCuratedCatalog
            ? throw new InvalidOperationException("Simulated catalog failure")
            : curated;
        public IReadOnlyList<ResolvedAmmoBox> AmmoBoxes => boxes;
        public IReadOnlyList<ResolvedLooseItem> LooseItems => [];
        public System.Collections.Frozen.FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBoxId { get; } =
            System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(boxes, static b => b.BoxMongoId);
        public System.Collections.Frozen.FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBulletId { get; } =
            System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(boxes, static b => b.BulletId);
        public System.Collections.Frozen.FrozenDictionary<MongoId, ResolvedLooseItem> LooseItemsByItemId =>
            System.Collections.Frozen.FrozenDictionary<MongoId, ResolvedLooseItem>.Empty;
        public CatalogHydrationDelta HydrateOrCatchUp() => new(0, 0, boxes.Count, 0);
        public int RefreshStatsAtPostLoad() => 0;
    }
}
