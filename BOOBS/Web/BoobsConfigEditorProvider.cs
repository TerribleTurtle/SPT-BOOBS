using BOOBS.Core;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Web.Models.Configs;
using SPTarkov.Server.Web.Services;

namespace BOOBS.Web;

/// <summary>
/// Registers BOOBS in SPT's built-in Server Information Center <c>/configs</c> Mods tab,
/// routing reads, comment-preserving <c>config.user.jsonc</c> saves, and atomic live runtime swaps
/// through <see cref="BoobsConfigService"/> using per-request isolated snapshots.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class BoobsConfigEditorProvider(BoobsConfigService configService) : IConfigEditorConfigProvider
{
    public IEnumerable<ConfigEditorConfigRegistration> GetConfigs()
    {
        BoobsConfig registrationSnapshot = configService.CreateRuntimeRawSnapshot();

        yield return new ConfigEditorConfigRegistration
        {
            Id = BoobsConstants.SicConfigEditorId,
            DisplayName = BoobsConstants.SicConfigEditorDisplayName,
            RuntimeConfig = registrationSnapshot,
            RuntimeType = typeof(BoobsConfig),
            FileName = ConfigLoader.UserConfigFileName,
            LoadFromDiskAsync = _ => ValueTask.FromResult<object?>(configService.LoadEffectiveRawConfig()),
            SaveToDiskAsync = (configObj, _) =>
            {
                if (configObj is BoobsConfig edited)
                {
                    configService.SaveToDiskOnly(edited, includeCustomBlock: true);
                }

                return ValueTask.CompletedTask;
            },
            ApplyToRuntimeAsync = (configObj, _) =>
            {
                if (configObj is BoobsConfig edited)
                {
                    BoobsConfig applied = configService.ApplyToRuntimeOnly(edited);
                    BoobsConfigService.CopyRawConfigFields(applied, registrationSnapshot);
                }

                return ValueTask.CompletedTask;
            }
        };
    }
}
