using System.Collections.Frozen;
using System.Reflection;
using System.Runtime.CompilerServices;
using BOOBS.Core;
using BOOBS.Features;
using BOOBS.Progression;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Services.Locales;
using SPTarkov.Server.Core.Services.Server;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Json;

namespace BOOBS.Tests.Fixtures;

public sealed class StubConfigProvider(ResolvedSettings settings, string? modDirectory = null) : IConfigProvider
{
    public ResolvedSettings Settings { get; set; } = settings;
    public ResolvedSettings StartupSettings { get; set; } = settings;
    public string ModDirectory { get; } = modDirectory ?? AppContext.BaseDirectory;
    public void UpdateSettings(ResolvedSettings nextSettings) => Settings = nextSettings;
}

public sealed class StubSessionLevelTracker(int? level = null) : ISessionLevelTracker
{
    public int? Level { get; set; } = level;
    public int? GetCurrentPartyLevel() => Level;
}

public sealed class StubRegisteredBoxService(
    bool hasRunRegistration = false,
    IEnumerable<MongoId>? registeredIds = null) : ICustomAmmoBoxService
{
    public bool HasRunRegistration { get; } = hasRunRegistration;
    public IReadOnlySet<MongoId> RegisteredBoxIds { get; } = (registeredIds ?? []).ToFrozenSet();
    public BoxRegistrationSummary RegisterPendingBoxes() => new(0, RegisteredBoxIds.Count);
}

public sealed class InMemoryServerLocalisationService(
    RandomUtil rand,
    LocaleService localeSvc,
    JsonUtil jsonUtil,
    Dictionary<string, string> enLocales)
    : ServerLocalisationService(
        TestLoggerProxy.CreateNoOp<ServerLocalisationService>(),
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

public static class TestReflectionHelpers
{
    public static T CreateUninitialized<T>() where T : class =>
        (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    public static void SetInitProperty<TTarget>(TTarget target, string propertyName, object? value)
        where TTarget : class
    {
        PropertyInfo prop = typeof(TTarget).GetProperty(propertyName)
            ?? throw new InvalidOperationException($"Missing property '{propertyName}' on {typeof(TTarget).Name}.");
        prop.SetValue(target, value);
    }
}
