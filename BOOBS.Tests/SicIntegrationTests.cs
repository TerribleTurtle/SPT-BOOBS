using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BOOBS.Catalog;
using BOOBS.Core;
using BOOBS.Features;
using BOOBS.Loot;
using BOOBS.Progression;
using BOOBS.Tests.Fixtures;
using BOOBS.Web;
using BOOBS.Web.Pages;
using BOOBS.Web.Shell;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SPTarkov.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils.Json;
using SPTarkov.Server.Web;
using SPTarkov.Server.Web.Layout;
using SPTarkov.Server.Web.Models.Configs;
using SPTarkov.Server.Web.Services;

namespace BOOBS.Tests;

public sealed class SicIntegrationTests
{
    private static readonly CuratedCatalog EmbeddedCatalog = CuratedCatalogLoader.LoadEmbeddedDefault();
    private static readonly MongoId Bullet545BpId = EmbeddedCatalog.AmmoBoxesByKey["5_45x39_BP"].BulletId;
    private static readonly MongoId Bullet545BsId = EmbeddedCatalog.AmmoBoxesByKey["5_45x39_BS"].BulletId;
    private static readonly MongoId UnhydratedCustomId = new("deadbeefdeadbeefdeadbeef");

    [Fact]
    public void ModMetadata_AndBlazorPage_ShouldPassSptModRouteValidatorLayoutAndAuthContracts()
    {
        ModMetadata meta = new();
        Assert.IsAssignableFrom<IModMetadata>(meta);
        Assert.IsAssignableFrom<IModBlazorMetadata>(meta);

        Assert.Null(meta.WWWRootUrl);
        Assert.Equal(BoobsConstants.SicHomePageRoute, meta.HomePage);
        Assert.False(string.IsNullOrWhiteSpace(meta.HomePageDescription));

        Type pageType = typeof(BoobsConfigPage);
        Assert.True(typeof(IComponent).IsAssignableFrom(pageType));

        RouteAttribute route = Assert.Single(pageType.GetCustomAttributes<RouteAttribute>(inherit: false));
        Assert.Equal(meta.HomePage, route.Template);

        LayoutAttribute layout = Assert.Single(pageType.GetCustomAttributes<LayoutAttribute>(inherit: false));
        Assert.Equal(typeof(BaseMudBlazorLayout), layout.LayoutType);

        AuthorizeAttribute authorize = Assert.Single(pageType.GetCustomAttributes<AuthorizeAttribute>(inherit: false));
        Assert.Equal("Administrator", authorize.Policy);

        // Validate against SPT's real ModRouteValidator alongside all built-in SIC pages
        ServiceCollection routingServices = new();
        routingServices.AddRouting();
        using ServiceProvider routeProvider = routingServices.BuildServiceProvider();

        List<Type> routableComponents = ModRouteValidator.GetRoutableComponents([typeof(SPTWeb).Assembly, typeof(ModMetadata).Assembly]);
        Assert.Contains(pageType, routableComponents);
        string? routeError = ModRouteValidator.FindRouteError(routableComponents, routeProvider);
        Assert.Null(routeError);
    }

    [Fact]
    public void ReusableSicShell_ShouldRemainDecoupledFromBoobsDomainTypes()
    {
        Type[] shellTypes = typeof(SptModPageShell).Assembly
            .GetTypes()
            .Where(static t => string.Equals(t.Namespace, typeof(SptModPageShell).Namespace, StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(shellTypes);
        Assert.Contains(typeof(SptModPageShell), shellTypes);
        Assert.Contains(typeof(SptModThemeStyles), shellTypes);
        Assert.Contains(typeof(SptActionBar), shellTypes);
        Assert.Contains(typeof(SptSettingSection), shellTypes);
        Assert.Contains(typeof(SptRestartBadge), shellTypes);
        Assert.Contains(typeof(SptNullableToggle), shellTypes);
        Assert.Contains(typeof(SptNullableNumber), shellTypes);
        Assert.DoesNotContain(typeof(BoobsPageStyles), shellTypes);
        Assert.Equal(typeof(BoobsConfigPage).Namespace, typeof(BoobsPageStyles).Namespace);

        foreach (Type shellType in shellTypes)
        {
            foreach (PropertyInfo prop in shellType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                AssertNotBoobsDomainType(shellType, prop.PropertyType, prop.Name);
            }

            foreach (FieldInfo field in shellType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                AssertNotBoobsDomainType(shellType, field.FieldType, field.Name);
            }
        }
    }

    [Fact]
    public void SptDependencyInjection_ShouldResolveSicConfigServiceAndIsolatedConfigEditorSnapshots()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();

        ServiceCollection services = new();
        services.AddSingleton(env.TemplateTable);
        services.AddSingleton(env.LocaleTable);
        services.AddSingleton(env.LocaleService);
        services.AddSingleton(env.CustomItemService);
        services.AddSingleton(TestReflectionHelpers.CreateUninitialized<LocationTable>());
        services.AddSingleton(SptDatabaseLoader.CreateSptJsonUtil());
        services.AddSingleton((SaveServer)RuntimeHelpers.GetUninitializedObject(typeof(SaveServer)));
        services.AddSingleton(TestLoggerProxy.CreateNoOp<ConfigProvider>());
        services.AddSingleton(TestLoggerProxy.CreateNoOp<AmmoCatalogService>());
        services.AddSingleton(TestLoggerProxy.CreateNoOp<CustomAmmoBoxService>());
        services.AddSingleton(TestLoggerProxy.CreateNoOp<SessionLevelTracker>());
        services.AddSingleton(TestLoggerProxy.CreateNoOp<LooseLootTransformer>());
        services.AddSingleton(TestLoggerProxy.CreateNoOp<BoobsEarlyPlugin>());
        services.AddSingleton(TestLoggerProxy.CreateNoOp<BoobsPreSavePlugin>());
        services.AddSingleton(TestLoggerProxy.CreateNoOp<BoobsLatePlugin>());

        DependencyInjectionHandler diHandler = new(services);
        diHandler.AddInjectableTypesFromAssembly(typeof(ModMetadata).Assembly);
        diHandler.InjectAll();

        using ServiceProvider provider = services.BuildServiceProvider(validateScopes: true);

        IConfigEditorConfigProvider editorProvider = Assert.Single(provider.GetServices<IConfigEditorConfigProvider>());
        Assert.Same(provider.GetRequiredService<BoobsConfigEditorProvider>(), editorProvider);

        ConfigEditorConfigRegistration reg1 = Assert.Single(editorProvider.GetConfigs());
        ConfigEditorConfigRegistration reg2 = Assert.Single(editorProvider.GetConfigs());
        Assert.Equal(BoobsConstants.SicConfigEditorId, reg1.Id);
        Assert.Equal(BoobsConstants.SicConfigEditorDisplayName, reg1.DisplayName);
        Assert.Equal(typeof(BoobsConfig), reg1.RuntimeType);
        Assert.NotSame(reg1.RuntimeConfig, reg2.RuntimeConfig);
        Assert.NotNull(reg1.LoadFromDiskAsync);
        Assert.NotNull(reg1.SaveToDiskAsync);
        Assert.NotNull(reg1.ApplyToRuntimeAsync);
    }

    [Fact]
    public void SaveAndApply_ShouldPreserveConfigJsoncComments_KeepMinimalCustomOverrides_AndSwapAtomically()
    {
        string tempDir = CreateTempModDirectory();
        try
        {
            string baseConfigPath = Path.Combine(tempDir, ConfigLoader.BaseConfigFileName);
            string userConfigPath = Path.Combine(tempDir, ConfigLoader.UserConfigFileName);

            string commentedBaseConfig = ConfigLoader.ReadEmbeddedDefaultConfig();
            commentedBaseConfig = commentedBaseConfig.Replace(
                "\"itemMultipliers\": {}",
                $"\"itemMultipliers\": {{ \"{Bullet545BpId}\": 2.5 }}",
                StringComparison.Ordinal);
            File.WriteAllText(baseConfigPath, commentedBaseConfig, new UTF8Encoding(false));
            byte[] originalBaseBytes = File.ReadAllBytes(baseConfigPath);

            // Seed existing hand-written minimal custom override in config.user.jsonc
            File.WriteAllText(
                userConfigPath,
                """
                {
                  "$schema": "./schemas/config.user.schema.json",
                  "configVersion": 1,
                  "custom": {
                    "levelCurve": {
                      "fullLevel": 30
                    }
                  }
                }
                """,
                new UTF8Encoding(false));

            var logger = TestLoggerProxy.CreateNoOp<ConfigProvider>();
            ResolvedSettings initial = ConfigLoader.Load(tempDir, logger);
            ConfigProvider configProvider = new(initial, tempDir);
            BoobsConfigService service = new(configProvider, logger);

            Assert.Equal(PresetName.Balanced, configProvider.Settings.Preset);
            Assert.Equal(2.5, configProvider.Settings.ItemMultipliers[Bullet545BpId], precision: 6);
            Assert.True(service.HasUserOverrides);

            // Edit from the 3-tab UI (includeCustomBlock: false)
            BoobsConfig edited = service.CreateRuntimeRawSnapshot();
            edited.Preset = nameof(PresetName.Hardcore);
            edited.SpawnChanceMultiplier = 1.6;
            edited.EnableFlares = false;
            edited.MapMultipliers = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase)
            {
                ["reserve"] = 1.35
            };
            edited.CaliberMultipliers = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase)
            {
                ["5_45x39"] = 1.25
            };
            edited.ExcludedItems = [Bullet545BsId.ToString()];
            edited.ItemMultipliers = []; // cleared Bullet545BpId from base

            SaveConfigResult result = service.SaveAndApply(edited, includeCustomBlock: false);

            // 1. config.jsonc is byte-for-byte untouched (all comments preserved)
            Assert.Equal(originalBaseBytes, File.ReadAllBytes(baseConfigPath));

            // 2. Runtime IConfigProvider.Settings swapped atomically while StartupSettings stayed at boot snapshot
            Assert.Equal(PresetName.Balanced, configProvider.StartupSettings.Preset);
            Assert.Equal(PresetName.Hardcore, configProvider.Settings.Preset);
            Assert.Equal(1.6, configProvider.Settings.SpawnChanceMultiplier, precision: 6);
            Assert.False(configProvider.Settings.EnableFlares);
            Assert.Equal(1.35, configProvider.Settings.MapMultipliers["reserve"], precision: 6);
            Assert.Equal(1.25, configProvider.Settings.CaliberMultipliers["5_45x39"], precision: 6);
            Assert.Contains(Bullet545BsId, (IReadOnlySet<MongoId>)configProvider.Settings.ExcludedItems);
            Assert.DoesNotContain(Bullet545BpId, configProvider.Settings.ItemMultipliers.Keys);
            Assert.False(result.RestartRequired);
            Assert.True(result.HasUserOverrides);
            Assert.False(service.HasRuntimeDiskDivergence());

            // 3. config.user.jsonc keeps valid $schema, pure LF, minimal diff + preserved custom.levelCurve.fullLevel
            string userText = File.ReadAllText(userConfigPath, Encoding.UTF8);
            Assert.DoesNotContain("\r", userText, StringComparison.Ordinal);
            Assert.Contains("// BOOBS user overrides", userText, StringComparison.Ordinal);

            JsonObject userJson = ParseJsoncObject(userText);
            Assert.Equal("./schemas/config.user.schema.json", userJson["$schema"]?.GetValue<string>());
            Assert.Equal(1, userJson["configVersion"]?.GetValue<int>());
            Assert.Equal("Hardcore", userJson["preset"]?.GetValue<string>());
            Assert.Equal(1.6, userJson["spawnChanceMultiplier"]!.GetValue<double>(), precision: 6);
            Assert.False(userJson["enableFlares"]!.GetValue<bool>());
            Assert.Null(userJson["enableGrenades"]); // unchanged scalar omitted
            Assert.Equal(30, userJson["custom"]?["levelCurve"]?["fullLevel"]?.GetValue<int>()); // advanced custom block preserved
            Assert.True(userJson["itemMultipliers"] is JsonObject im && im.ContainsKey(Bullet545BpId.ToString()) && im[Bullet545BpId.ToString()] is null);

            // 4. Reloading from disk reproduces exact live ResolvedSettings
            ResolvedSettings reloaded = ConfigLoader.Load(tempDir, logger);
            Assert.Equal(PresetName.Hardcore, reloaded.Preset);
            Assert.Equal(1.6, reloaded.SpawnChanceMultiplier, precision: 6);
            Assert.False(reloaded.EnableFlares);
            Assert.Contains(Bullet545BsId, (IReadOnlySet<MongoId>)reloaded.ExcludedItems);
            Assert.DoesNotContain(Bullet545BpId, reloaded.ItemMultipliers.Keys);

            // 5. Saving values identical to config.jsonc (with includeCustomBlock: true) restores clean starter config.user.jsonc
            BoobsConfig matchingBase = service.LoadBaseRawConfig();
            SaveConfigResult emptyDiffResult = service.SaveAndApply(matchingBase, includeCustomBlock: true);
            Assert.True(File.Exists(userConfigPath));
            Assert.False(emptyDiffResult.HasUserOverrides);
            Assert.False(service.HasUserOverrides);
            Assert.Equal(PresetName.Balanced, configProvider.Settings.Preset);
            Assert.Equal(2.5, configProvider.Settings.ItemMultipliers[Bullet545BpId], precision: 6);
        }
        finally
        {
            CleanupTempDirectory(tempDir);
        }
    }

    [Fact]
    public async Task ConfigEditorService_EndToEnd_ShouldPreserveMinimalCustomDiffs_DetectRuntimeDiskDivergence_AndApplyInPlace()
    {
        string tempDir = CreateTempModDirectory();
        try
        {
            string baseConfigPath = Path.Combine(tempDir, ConfigLoader.BaseConfigFileName);
            string userConfigPath = Path.Combine(tempDir, ConfigLoader.UserConfigFileName);
            File.WriteAllText(baseConfigPath, ConfigLoader.ReadEmbeddedDefaultConfig(), new UTF8Encoding(false));
            byte[] originalBaseBytes = File.ReadAllBytes(baseConfigPath);

            File.WriteAllText(
                userConfigPath,
                """
                {
                  "$schema": "./schemas/config.user.schema.json",
                  "configVersion": 1,
                  "custom": {
                    "baseSpawnChanceMultiplier": 1.25
                  }
                }
                """,
                new UTF8Encoding(false));

            var logger = TestLoggerProxy.CreateNoOp<ConfigProvider>();
            ConfigProvider configProvider = new(ConfigLoader.Load(tempDir, logger), tempDir);
            BoobsConfigService service = new(configProvider, logger);
            BoobsConfigEditorProvider editorProvider = new(service);

            using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
            ConfigEditorService editorService = new(
                sp,
                SptDatabaseLoader.CreateSptJsonUtil(),
                [editorProvider],
                NullLogger<ConfigEditorService>.Instance);

            // 1. Snapshot via real SPT ConfigEditorService
            ConfigEditorSnapshot snapshot = await editorService.GetSnapshotAsync(BoobsConstants.SicConfigEditorId);
            Assert.True(snapshot.Summary.IsRegisteredConfig);
            Assert.False(snapshot.ModifiedByMods);
            Assert.False(service.HasRuntimeDiskDivergence());

            // 2. Edit spawnChanceMultiplier via /configs JSON and SaveToDiskAsync (includeCustomBlock: true)
            JsonObject editedJson = Assert.IsType<JsonObject>(JsonNode.Parse(snapshot.RuntimeJson));
            editedJson["spawnChanceMultiplier"] = 1.8;
            string editedJsonText = editedJson.ToJsonString();

            await editorService.SaveToDiskAsync(BoobsConstants.SicConfigEditorId, editedJsonText);
            Assert.Equal(originalBaseBytes, File.ReadAllBytes(baseConfigPath));

            // Custom block stayed minimal (ONLY baseSpawnChanceMultiplier: 1.25, NOT full Section 5)
            JsonObject savedUser = ParseJsoncObject(File.ReadAllText(userConfigPath, Encoding.UTF8));
            JsonObject savedCustom = Assert.IsType<JsonObject>(savedUser["custom"]);
            Assert.Single(savedCustom);
            Assert.Equal(1.25, savedCustom["baseSpawnChanceMultiplier"]!.GetValue<double>(), precision: 6);
            Assert.Equal(1.8, savedUser["spawnChanceMultiplier"]!.GetValue<double>(), precision: 6);

            // Disk saved without Apply -> runtime vs disk divergence detected
            Assert.Equal(1.0, configProvider.Settings.SpawnChanceMultiplier, precision: 6);
            Assert.True(service.HasRuntimeDiskDivergence());

            // 3. ApplyToRuntimeAsync updates runtime atomically and returns fresh JSON containing 1.8
            string appliedJson = await editorService.ApplyToRuntimeAsync(BoobsConstants.SicConfigEditorId, editedJsonText);
            Assert.Equal(1.8, configProvider.Settings.SpawnChanceMultiplier, precision: 6);
            Assert.False(service.HasRuntimeDiskDivergence());

            JsonObject appliedObj = Assert.IsType<JsonObject>(JsonNode.Parse(appliedJson));
            Assert.Equal(1.8, appliedObj["spawnChanceMultiplier"]!.GetValue<double>(), precision: 6);

            // 4. Runtime-only Apply of another change triggers HasRuntimeDiskDivergence until saved or reset
            editedJson["preset"] = "Abundant";
            await editorService.ApplyToRuntimeAsync(BoobsConstants.SicConfigEditorId, editedJson.ToJsonString());
            Assert.Equal(PresetName.Abundant, configProvider.Settings.Preset);
            Assert.True(service.HasRuntimeDiskDivergence());

            // 5. ResetToDefaults restores clean starter template and brings runtime + disk back in sync
            SaveConfigResult reset = service.ResetToDefaults();
            Assert.False(reset.HasUserOverrides);
            Assert.False(service.HasRuntimeDiskDivergence());
            Assert.Equal(PresetName.Balanced, configProvider.Settings.Preset);
        }
        finally
        {
            CleanupTempDirectory(tempDir);
        }
    }

    [Fact]
    public void SaveAndApply_ShouldResolveCustomDefaults_AndHandleBlacklistNullClearCleanly()
    {
        string tempDir = CreateTempModDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, ConfigLoader.BaseConfigFileName),
                ConfigLoader.ReadEmbeddedDefaultConfig(),
                new UTF8Encoding(false));

            var logger = TestLoggerProxy.CreateNoOp<ConfigProvider>();
            ConfigProvider configProvider = new(ConfigLoader.Load(tempDir, logger), tempDir);
            BoobsConfigService service = new(configProvider, logger);

            CustomPresetConfig customBlock = new()
            {
                BaseSpawnChanceMultiplier = 1.35,
                EnableLevelScaling = false,
                IncludeLooseAmmoSpawnpoints = true,
                LevelCurve = new LevelCurveDto { MinLevel = 5, FullLevel = 20, MaxLevel = 40 }
            };

            PresetDefinition customDefaults = ConfigLoader.ResolveEffectivePresetDefaults("Custom", customBlock);
            Assert.Equal(1.35, customDefaults.BaseSpawnChanceMultiplier, precision: 6);
            Assert.False(customDefaults.EnableLevelScaling);
            Assert.True(customDefaults.IncludeLooseAmmoSpawnpoints);
            Assert.Equal(5, customDefaults.LevelCurve.MinLevel);
            Assert.Equal(20, customDefaults.LevelCurve.FullLevel);
            Assert.Equal(40, customDefaults.LevelCurve.MaxLevel);

            // Clearing spawnpointItemBlacklist to empty writes explicit null so base defaults are cleared on reload
            BoobsConfig clearBlacklist = service.CreateRuntimeRawSnapshot();
            clearBlacklist.SpawnpointItemBlacklist = [];
            service.SaveAndApply(clearBlacklist, includeCustomBlock: true);

            JsonObject userJson = ParseJsoncObject(File.ReadAllText(Path.Combine(tempDir, ConfigLoader.UserConfigFileName), Encoding.UTF8));
            Assert.True(userJson.ContainsKey("spawnpointItemBlacklist") && userJson["spawnpointItemBlacklist"] is null);
            ResolvedSettings reloaded = ConfigLoader.Load(tempDir, logger);
            Assert.Empty(reloaded.SpawnpointItemBlacklist);

            // Runtime-only Apply with null SpawnpointItemBlacklist matches disk null-clear with zero divergence
            BoobsConfig nullBlacklistApply = service.CreateRuntimeRawSnapshot();
            nullBlacklistApply.SpawnpointItemBlacklist = null;
            service.ApplyToRuntimeOnly(nullBlacklistApply);
            Assert.Empty(configProvider.Settings.SpawnpointItemBlacklist);
            Assert.False(service.HasRuntimeDiskDivergence());
        }
        finally
        {
            CleanupTempDirectory(tempDir);
        }
    }

    [Fact]
    public void SaveAndApply_ShouldPreserveParentFallbackChildOverrides_AndNormalizeDivergenceAndCaliberWeightCasing()
    {
        string tempDir = CreateTempModDirectory();
        try
        {
            string baseConfigPath = Path.Combine(tempDir, ConfigLoader.BaseConfigFileName);
            string userConfigPath = Path.Combine(tempDir, ConfigLoader.UserConfigFileName);
            File.WriteAllText(baseConfigPath, ConfigLoader.ReadEmbeddedDefaultConfig(), new UTF8Encoding(false));

            var logger = TestLoggerProxy.CreateNoOp<ConfigProvider>();
            ConfigProvider configProvider = new(ConfigLoader.Load(tempDir, logger), tempDir);
            BoobsConfigService service = new(configProvider, logger);

            // 1. Setting factory = 1.5 and factory_day = 1.0 must preserve explicit factory_day = 1.0
            BoobsConfig childOverride = service.CreateRuntimeRawSnapshot();
            childOverride.MapMultipliers = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase)
            {
                ["factory"] = 1.5,
                ["factory_day"] = 1.0
            };
            service.SaveAndApply(childOverride, includeCustomBlock: false);

            JsonObject savedUser = ParseJsoncObject(File.ReadAllText(userConfigPath, Encoding.UTF8));
            Assert.Equal(1.5, savedUser["mapMultipliers"]?["factory"]?.GetValue<double>() ?? -1.0, precision: 6);
            Assert.Equal(1.0, savedUser["mapMultipliers"]?["factory_day"]?.GetValue<double>() ?? -1.0, precision: 6);
            ResolvedSettings reloadedChild = ConfigLoader.Load(tempDir, logger);
            Assert.Equal(1.0, MapSlugResolver.ResolveMapMultiplier("factory4_day", reloadedChild.MapMultipliers), precision: 6);
            Assert.Equal(1.5, MapSlugResolver.ResolveMapMultiplier("factory4_night", reloadedChild.MapMultipliers), precision: 6);

            // 2. Alias ("labs") + case-only custom.caliberWeights ("7_62x54r": 0.8) stay normalized with zero divergence
            BoobsConfig aliasEdit = service.LoadBaseRawConfig();
            aliasEdit.MapMultipliers = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase) { ["labs"] = 1.4 };
            aliasEdit.Custom!.CaliberWeights!.Remove("7_62x54R");
            aliasEdit.Custom.CaliberWeights["7_62x54r"] = 0.8;
            service.SaveToDiskOnly(aliasEdit, includeCustomBlock: true);
            service.ApplyToRuntimeOnly(aliasEdit);

            Assert.False(service.HasRuntimeDiskDivergence());
            JsonObject aliasUser = ParseJsoncObject(File.ReadAllText(userConfigPath, Encoding.UTF8));
            Assert.Null(aliasUser["custom"]); // case-only identical caliberWeights produced zero spurious diff
            Assert.Equal(1.4, aliasUser["mapMultipliers"]?["laboratory"]?.GetValue<double>() ?? -1.0, precision: 6);
        }
        finally
        {
            CleanupTempDirectory(tempDir);
        }
    }

    [Fact]
    public void RestartDetection_ShouldFlagStartupOnlyDisabledAutoDiscoveryAndUnhydratedIncludedItems()
    {
        ResolvedSettings balanced = ConfigLoader.Resolve(new BoobsConfig { Enabled = true, Preset = "Balanced", EnableAutoDiscovery = true });
        ResolvedSettings hardcore = ConfigLoader.Resolve(new BoobsConfig { Enabled = true, Preset = "Hardcore", EnableAutoDiscovery = true });
        ResolvedSettings classic = ConfigLoader.Resolve(new BoobsConfig { Enabled = true, Preset = "Classic", EnableAutoDiscovery = true });
        ResolvedSettings disabled = ConfigLoader.Resolve(new BoobsConfig { Enabled = false, Preset = "Balanced", EnableAutoDiscovery = true });
        ResolvedSettings noAutoDisc = ConfigLoader.Resolve(new BoobsConfig { Enabled = true, Preset = "Balanced", EnableAutoDiscovery = false });
        ResolvedSettings withNewInclude = ConfigLoader.Resolve(new BoobsConfig
        {
            Enabled = true,
            Preset = "Balanced",
            EnableAutoDiscovery = true,
            IncludedItems = [UnhydratedCustomId.ToString()]
        });

        // Live-safe preset swaps and turning enabled or auto-discovery OFF need zero restart
        Assert.Empty(BoobsConfigService.GetPendingRestartReasons(balanced, hardcore));
        Assert.Empty(BoobsConfigService.GetPendingRestartReasons(balanced, classic));
        Assert.Empty(BoobsConfigService.GetPendingRestartReasons(balanced, disabled));
        Assert.Empty(BoobsConfigService.GetPendingRestartReasons(balanced, noAutoDisc));

        // Booted disabled -> enabled requires restart
        IReadOnlyList<string> disabledBootReasons = BoobsConfigService.GetPendingRestartReasons(disabled, balanced);
        Assert.Contains(disabledBootReasons, static r => r.Contains("enabled: false", StringComparison.OrdinalIgnoreCase));

        // Booted with enableAutoDiscovery: false -> enabled requires restart
        IReadOnlyList<string> autoDiscReasons = BoobsConfigService.GetPendingRestartReasons(noAutoDisc, balanced);
        Assert.Contains(autoDiscReasons, static r => r.Contains("auto-discovery", StringComparison.OrdinalIgnoreCase));

        // Newly added includedItems ID not in active catalog requires restart; already-active ID does not
        IReadOnlyList<string> unhydratedIncludeReasons = BoobsConfigService.GetPendingRestartReasons(
            balanced,
            withNewInclude,
            isInActiveCatalog: _ => false);
        Assert.Contains(unhydratedIncludeReasons, static r => r.Contains("includedItems", StringComparison.Ordinal));

        Assert.Empty(BoobsConfigService.GetPendingRestartReasons(
            balanced,
            withNewInclude,
            isInActiveCatalog: id => id == UnhydratedCustomId));
    }

    [Fact]
    public void CatalogSnapshot_ShouldReturnCuratedFallbackBeforeHydration_AndResolveDisplayNames()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        ConfigProvider configProvider = new(ConfigLoader.Resolve(new BoobsConfig()), AppContext.BaseDirectory);
        AmmoCatalogService catalog = new(configProvider, env.TemplateTable, TestLoggerProxy.CreateNoOp<AmmoCatalogService>());
        BoobsConfigService service = new(configProvider, catalog, env.TemplateTable, env.LocaleTable, TestLoggerProxy.CreateNoOp<ConfigProvider>());

        Assert.Empty(catalog.AmmoBoxes);
        Assert.Empty(catalog.LooseItems);

        IReadOnlyList<BoobsCatalogItemView> items = service.GetCatalogItemsSnapshot();
        Assert.Equal(186 + 32, items.Count);
        BoobsCatalogItemView bpBox = Assert.Single(items, i => i.PrimaryId == Bullet545BpId.ToString());
        Assert.Equal(BoobsCatalogItemKind.AmmoBox, bpBox.Kind);
        Assert.Equal("5_45x39", bpBox.CaliberOrCategory);
        Assert.False(string.IsNullOrWhiteSpace(bpBox.SecondaryBoxId));
        Assert.False(string.IsNullOrWhiteSpace(bpBox.DisplayName));
    }

    [Fact]
    public void LiveConfigSwap_ShouldApplyOnNextRaidLooseLootTransformWithoutReregistration()
    {
        BoobsTestEnvironment env = SptDatabaseLoader.CreateSyntheticEnvironment();
        ResolvedSettings initial = ConfigLoader.Resolve(new BoobsConfig { Enabled = true, Preset = "Balanced" });
        ConfigProvider configProvider = new(initial, AppContext.BaseDirectory);

        AmmoCatalogService catalog = new(configProvider, env.TemplateTable, TestLoggerProxy.CreateNoOp<AmmoCatalogService>());
        catalog.HydrateOrCatchUp();
        CustomAmmoBoxService boxService = new(
            catalog,
            env.TemplateTable,
            env.LocaleTable,
            env.LocaleService,
            env.CustomItemService,
            TestLoggerProxy.CreateNoOp<CustomAmmoBoxService>());
        boxService.RegisterPendingBoxes();

        LootWeightCalculator weightCalc = new(catalog, boxService);
        StubSessionLevelTracker levelTracker = new(24);
        LooseLootTransformer transformer = new(
            configProvider,
            weightCalc,
            levelTracker,
            env.TemplateTable,
            TestLoggerProxy.CreateNoOp<LooseLootTransformer>());

        MongoId bpBoxId = catalog.AmmoBoxesByBulletId[Bullet545BpId].BoxMongoId;
        LooseLoot looseLoot = CreateAmmoBoxSpotLooseLoot();
        LocationBase locBase = TestReflectionHelpers.CreateUninitialized<LocationBase>();
        locBase.Id = "bigmap";
        Location location = TestReflectionHelpers.CreateUninitialized<Location>();
        TestReflectionHelpers.SetInitProperty(location, nameof(Location.Base), locBase);
        TestReflectionHelpers.SetInitProperty(location, nameof(Location.LooseLoot), new LazyLoad<LooseLoot>(() => looseLoot, false));
        transformer.Register("bigmap", location, "Bigmap");

        // 1. Before swap: 5.45x39 BP custom box is present in transformed loose loot
        LooseLoot raid1 = location.LooseLoot!.Value!;
        Spawnpoint sp1 = Assert.Single(raid1.Spawnpoints!);
        Assert.Contains(sp1.Template!.Items!, i => i.Template == bpBoxId);

        // 2. Atomically exclude 5.45x39 BP via UpdateSettings — next raid drops it immediately
        ResolvedSettings excludeBp = ConfigLoader.Resolve(new BoobsConfig
        {
            Enabled = true,
            Preset = "Balanced",
            ExcludedItems = [Bullet545BpId.ToString()]
        });
        configProvider.UpdateSettings(excludeBp);

        LooseLoot raid2 = location.LooseLoot!.Value!;
        Spawnpoint sp2 = Assert.Single(raid2.Spawnpoints!);
        Assert.DoesNotContain(sp2.Template!.Items!, i => i.Template == bpBoxId);

        // 3. Atomically disable BOOBS live — next raid returns untouched vanilla LooseLoot
        configProvider.UpdateSettings(ConfigLoader.Resolve(new BoobsConfig { Enabled = false, Preset = "Balanced" }));
        LooseLoot raid3 = location.LooseLoot!.Value!;
        Assert.Same(looseLoot, raid3);
    }

    private static LooseLoot CreateAmmoBoxSpotLooseLoot()
    {
        MongoId rootId = new();
        SptLootItem item = new()
        {
            Id = rootId,
            ComposedKey = rootId.ToString(),
            Template = ItemTpl.AMMOBOX_545X39_BP_30RND
        };

        return new LooseLoot
        {
            Spawnpoints =
            [
                new Spawnpoint
                {
                    LocationId = "sp_sic_live_test",
                    Probability = 0.5,
                    Template = SptDatabaseLoader.CreateSpawnpointTemplate(
                        id: "sp_sic_live_test",
                        root: rootId.ToString(),
                        items: [item],
                        isAlwaysSpawn: false),
                    ItemDistribution =
                    [
                        new LooseLootItemDistribution
                        {
                            ComposedKey = new ComposedKey { Key = rootId },
                            RelativeProbability = 1.0
                        }
                    ]
                }
            ]
        };
    }

    private static JsonObject ParseJsoncObject(string jsonc) =>
        Assert.IsType<JsonObject>(JsonNode.Parse(
            jsonc,
            nodeOptions: null,
            new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            }));

    private static void AssertNotBoobsDomainType(Type ownerType, Type memberType, string memberName)
    {
        string? ns = memberType.Namespace;
        Assert.False(
            ns != null
            && (ns.StartsWith("BOOBS.Core", StringComparison.Ordinal)
                || ns.StartsWith("BOOBS.Catalog", StringComparison.Ordinal)
                || ns.StartsWith("BOOBS.Features", StringComparison.Ordinal)
                || ns.StartsWith("BOOBS.Loot", StringComparison.Ordinal)
                || ns.StartsWith("BOOBS.Progression", StringComparison.Ordinal)),
            $"Reusable shell type '{ownerType.Name}.{memberName}' must stay decoupled from BOOBS domain type '{memberType.FullName}'.");

        if (memberType.IsGenericType)
        {
            foreach (Type arg in memberType.GetGenericArguments())
            {
                AssertNotBoobsDomainType(ownerType, arg, memberName);
            }
        }
    }

    private static string CreateTempModDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"BOOBS_SicTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore transient test-cleanup locks
        }
    }
}
