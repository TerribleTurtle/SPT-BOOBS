using System.Globalization;
using BOOBS.Core;
using BOOBS.Web.Shell;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using SPTarkov.Server.Core.Models.Common;

namespace BOOBS.Web.Pages;

public partial class BoobsConfigPage : ComponentBase
{
    private sealed record PresetOption(string Key, string Label, string Summary);

    private static readonly IReadOnlyList<PresetOption> PresetOptions =
    [
        new(
            nameof(PresetName.Classic),
            "Classic",
            "1.0x base · Jehree's v3.2.1 flat weights · level scaling off by default (opt-in 1/24/42)."),
        new(
            nameof(PresetName.Hardcore),
            "Hardcore",
            "0.75x base · stricter early-wipe AP suppression · slower 1 / 30 / 48 level curve."),
        new(
            nameof(PresetName.Balanced),
            "Balanced (Default)",
            "1.0x base · smooth solo/FIKA progression · 1 / 24 / 42 level curve · dialed exotic calibers."),
        new(
            nameof(PresetName.Abundant),
            "Abundant",
            "1.40x base · richer AP & ordnance odds · faster 1 / 18 / 36 level ramp."),
        new(
            nameof(PresetName.Custom),
            "Custom",
            "Full manual control via Section 5 (custom) in config.user.jsonc or SIC /configs.")
    ];

    [Inject] private BoobsConfigService ConfigService { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;
    [Inject] private IDialogService DialogService { get; set; } = default!;

    private BoobsConfig _draft = new();
    private IReadOnlyList<BoobsCatalogItemView> _catalogItems = [];
    private IReadOnlyList<string> _discoveredModdedCalibers = [];
    private HashSet<string> _excludedItemSet = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _includedItemSet = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, double> _itemMultiplierMap = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, double> _caliberMultiplierMap = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, double> _baseCaliberMultiplierMap = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, double> _mapMultiplierMap = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, double> _baseMapMultiplierMap = new(StringComparer.OrdinalIgnoreCase);
    private bool _isDirty;
    private bool _isBusy;
    private bool _isConfirmingReset;
    private bool _hasUserOverrides;
    private bool _hasRuntimeDiskDivergence;

    protected override void OnInitialized()
    {
        RefreshCatalogSnapshot();
        LoadFromService();
    }

    private void RefreshCatalogSnapshot()
    {
        _catalogItems = ConfigService.GetCatalogItemsSnapshot();
        _discoveredModdedCalibers = ConfigService.GetDiscoveredModdedCalibers();
    }

    private bool IsCustomPreset =>
        string.Equals(_draft.Preset, nameof(PresetName.Custom), StringComparison.OrdinalIgnoreCase);

    private PresetDefinition ActivePresetDefinition =>
        ConfigLoader.ResolveEffectivePresetDefaults(_draft.Preset, _draft.Custom);

    private bool DraftHasPendingRestart =>
        ConfigService.GetPendingRestartReasonsForDraft(BuildDraftConfigForSave()).Count > 0;

    private int ActiveItemOverrideCount
    {
        get
        {
            Dictionary<string, string> boxToPrimary = new(StringComparer.OrdinalIgnoreCase);
            foreach (BoobsCatalogItemView item in _catalogItems)
            {
                if (!string.IsNullOrEmpty(item.SecondaryBoxId))
                {
                    boxToPrimary[item.SecondaryBoxId] = item.PrimaryId;
                }
            }

            HashSet<string> distinct = new(StringComparer.OrdinalIgnoreCase);
            foreach (string id in _excludedItemSet
                         .Concat(_includedItemSet)
                         .Concat(_itemMultiplierMap.Keys))
            {
                distinct.Add(boxToPrimary.TryGetValue(id, out string? primary) ? primary : id);
            }

            return distinct.Count;
        }
    }

    private int ActiveCaliberAndMapOverrideCount
    {
        get
        {
            int count = 0;

            foreach (string key in _caliberMultiplierMap.Keys.Union(_baseCaliberMultiplierMap.Keys, StringComparer.OrdinalIgnoreCase))
            {
                double baseVal = _baseCaliberMultiplierMap.GetValueOrDefault(key, BoobsConstants.NeutralMultiplier);
                double currentVal = _caliberMultiplierMap.GetValueOrDefault(key, BoobsConstants.NeutralMultiplier);
                if (Math.Abs(currentVal - baseVal) > 1e-9 || (!_baseCaliberMultiplierMap.ContainsKey(key) && Math.Abs(currentVal - BoobsConstants.NeutralMultiplier) > 1e-9))
                {
                    count++;
                }
            }

            foreach (string slug in _mapMultiplierMap.Keys.Union(_baseMapMultiplierMap.Keys, StringComparer.OrdinalIgnoreCase))
            {
                bool inBase = _baseMapMultiplierMap.TryGetValue(slug, out double baseVal);
                bool inCurrent = _mapMultiplierMap.TryGetValue(slug, out double currentVal);
                if (inBase != inCurrent)
                {
                    if (inBase)
                    {
                        count++;
                    }
                    else
                    {
                        double parent = BoobsConfigService.GetInheritedParentMapMultiplier(slug, _mapMultiplierMap);
                        if (Math.Abs(currentVal - parent) > 1e-9)
                        {
                            count++;
                        }
                    }
                }
                else if (inBase && Math.Abs(currentVal - baseVal) > 1e-9)
                {
                    count++;
                }
            }

            return count;
        }
    }

    private IReadOnlyList<ModStatPill> HeaderStats
    {
        get
        {
            int boxCount = _catalogItems.Count(static i => i.Kind == BoobsCatalogItemKind.AmmoBox);
            int ordnanceCount = _catalogItems.Count - boxCount;
            return
            [
                new("Status", _draft.Enabled ? "Enabled" : "Disabled", _draft.Enabled ? null : "spt-accent"),
                new("Preset", _draft.Preset),
                new("Catalog", string.Create(CultureInfo.InvariantCulture, $"{boxCount} boxes · {ordnanceCount} ord")),
                new("Item Overrides", ActiveItemOverrideCount.ToString(CultureInfo.InvariantCulture))
            ];
        }
    }

    private IReadOnlyList<string> EffectiveRestartReasons =>
        ConfigService.GetPendingRestartReasons();

    private string ActionBarStatusText =>
        _hasRuntimeDiskDivergence
            ? "Live memory differs from disk — save to persist or load disk config"
            : _hasUserOverrides
                ? "Overrides stored in config.user.jsonc (config.jsonc untouched)"
                : "Using config.jsonc defaults (no active config.user.jsonc overrides)";

    private void LoadFromService()
    {
        _draft = ConfigService.CreateRuntimeRawSnapshot();
        _hasUserOverrides = ConfigService.HasUserOverrides;
        _hasRuntimeDiskDivergence = ConfigService.HasRuntimeDiskDivergence();
        LoadBaseDictionaries();
        SyncEditableCollectionsFromDraft();
        _isDirty = false;
    }

    private void LoadDiskConfigIntoDraft()
    {
        _draft = ConfigService.LoadEffectiveRawConfig();
        _hasUserOverrides = ConfigService.HasUserOverrides;
        LoadBaseDictionaries();
        SyncEditableCollectionsFromDraft();
        _isDirty = true;
        Snackbar.Add("Loaded saved disk config into editor — click Save & Apply Live to apply it to live memory.", Severity.Info);
    }

    private void LoadBaseDictionaries()
    {
        BoobsConfig baseRaw = ConfigService.LoadBaseRawConfig();

        _baseMapMultiplierMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (baseRaw.MapMultipliers != null)
        {
            foreach (var (rawMap, rawVal) in baseRaw.MapMultipliers)
            {
                if (!string.IsNullOrWhiteSpace(rawMap) && rawVal.HasValue && double.IsFinite(rawVal.Value))
                {
                    _baseMapMultiplierMap[MapSlugResolver.CanonicalizeMapSlug(rawMap)] = Math.Max(0.0, rawVal.Value);
                }
            }
        }

        _baseCaliberMultiplierMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (baseRaw.CaliberMultipliers != null)
        {
            foreach (var (rawCal, rawVal) in baseRaw.CaliberMultipliers)
            {
                if (!string.IsNullOrWhiteSpace(rawCal) && rawVal.HasValue && double.IsFinite(rawVal.Value))
                {
                    _baseCaliberMultiplierMap[rawCal.Trim()] = Math.Max(0.0, rawVal.Value);
                }
            }
        }
    }

    private void SyncEditableCollectionsFromDraft()
    {
        _excludedItemSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_draft.ExcludedItems != null)
        {
            foreach (string? entry in _draft.ExcludedItems)
            {
                if (ConfigLoader.TryParseMongoId(entry, out MongoId id))
                {
                    _excludedItemSet.Add(id.ToString());
                }
            }
        }

        _includedItemSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_draft.IncludedItems != null)
        {
            foreach (string? entry in _draft.IncludedItems)
            {
                if (ConfigLoader.TryParseMongoId(entry, out MongoId id))
                {
                    string idText = id.ToString();
                    if (!_excludedItemSet.Contains(idText))
                    {
                        _includedItemSet.Add(idText);
                    }
                }
            }
        }

        _itemMultiplierMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (_draft.ItemMultipliers != null)
        {
            foreach (var (rawKey, rawVal) in _draft.ItemMultipliers)
            {
                if (!ConfigLoader.TryParseMongoId(rawKey, out MongoId id))
                {
                    continue;
                }

                string idText = id.ToString();
                if (!rawVal.HasValue || !double.IsFinite(rawVal.Value))
                {
                    _itemMultiplierMap.Remove(idText);
                    continue;
                }

                double val = Math.Clamp(rawVal.Value, 0.0, BoobsConstants.MaxPerItemMultiplier);
                if (val <= 0.0)
                {
                    _excludedItemSet.Add(idText);
                    _includedItemSet.Remove(idText);
                    _itemMultiplierMap.Remove(idText);
                }
                else if (!_excludedItemSet.Contains(idText))
                {
                    _itemMultiplierMap[idText] = val;
                }
            }
        }

        _mapMultiplierMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (_draft.MapMultipliers != null)
        {
            foreach (var (rawMap, rawVal) in _draft.MapMultipliers)
            {
                if (!string.IsNullOrWhiteSpace(rawMap) && rawVal.HasValue && double.IsFinite(rawVal.Value))
                {
                    _mapMultiplierMap[MapSlugResolver.CanonicalizeMapSlug(rawMap)] = Math.Max(0.0, rawVal.Value);
                }
            }
        }

        _caliberMultiplierMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (_draft.CaliberMultipliers != null)
        {
            foreach (var (rawCal, rawVal) in _draft.CaliberMultipliers)
            {
                if (!string.IsNullOrWhiteSpace(rawCal) && rawVal.HasValue && double.IsFinite(rawVal.Value))
                {
                    _caliberMultiplierMap[rawCal.Trim()] = Math.Max(0.0, rawVal.Value);
                }
            }
        }
    }

    private BoobsConfig BuildDraftConfigForSave()
    {
        BoobsConfig copy = BoobsConfigService.CloneRawConfig(_draft);
        copy.ExcludedItems = _excludedItemSet
            .OrderBy(static id => id, StringComparer.Ordinal)
            .Cast<string?>()
            .ToList();

        copy.IncludedItems = _includedItemSet
            .Where(id => !_excludedItemSet.Contains(id))
            .OrderBy(static id => id, StringComparer.Ordinal)
            .Cast<string?>()
            .ToList();

        copy.ItemMultipliers = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, mult) in _itemMultiplierMap.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (!_excludedItemSet.Contains(id))
            {
                copy.ItemMultipliers[id] = mult;
            }
        }

        copy.MapMultipliers = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (slug, mult) in _mapMultiplierMap.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            double parent = BoobsConfigService.GetInheritedParentMapMultiplier(slug, _mapMultiplierMap);
            if (_baseMapMultiplierMap.ContainsKey(slug) || Math.Abs(mult - parent) > 1e-9)
            {
                copy.MapMultipliers[slug] = mult;
            }
        }

        copy.CaliberMultipliers = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cal, mult) in _caliberMultiplierMap.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (_baseCaliberMultiplierMap.ContainsKey(cal) || Math.Abs(mult - BoobsConstants.NeutralMultiplier) > 1e-9)
            {
                copy.CaliberMultipliers[cal] = mult;
            }
        }

        return copy;
    }

    private void SelectPreset(string presetKey)
    {
        if (string.Equals(_draft.Preset, presetKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        MutateDraft(() => _draft.Preset = presetKey);
    }

    private void MutateDraft(Action apply)
    {
        apply();
        _isDirty = true;
    }

    private void HandleItemExclusionChanged((string PrimaryId, string? SecondaryBoxId, bool Excluded) change)
    {
        if (change.Excluded)
        {
            _excludedItemSet.Add(change.PrimaryId);
            _includedItemSet.Remove(change.PrimaryId);
            _itemMultiplierMap.Remove(change.PrimaryId);
            if (!string.IsNullOrEmpty(change.SecondaryBoxId))
            {
                _includedItemSet.Remove(change.SecondaryBoxId);
                _itemMultiplierMap.Remove(change.SecondaryBoxId);
            }
        }
        else
        {
            _excludedItemSet.Remove(change.PrimaryId);
            if (!string.IsNullOrEmpty(change.SecondaryBoxId))
            {
                _excludedItemSet.Remove(change.SecondaryBoxId);
            }
        }

        _isDirty = true;
    }

    private void HandleItemMultiplierChanged((string PrimaryId, string? SecondaryBoxId, double? Multiplier) change)
    {
        if (change.Multiplier.HasValue && !double.IsFinite(change.Multiplier.Value))
        {
            return;
        }

        if (!string.IsNullOrEmpty(change.SecondaryBoxId))
        {
            _itemMultiplierMap.Remove(change.SecondaryBoxId);
        }

        if (!change.Multiplier.HasValue || Math.Abs(change.Multiplier.Value - BoobsConstants.NeutralMultiplier) <= 1e-9)
        {
            _itemMultiplierMap.Remove(change.PrimaryId);
        }
        else if (change.Multiplier.Value <= 0.0)
        {
            _excludedItemSet.Add(change.PrimaryId);
            _includedItemSet.Remove(change.PrimaryId);
            _itemMultiplierMap.Remove(change.PrimaryId);
            if (!string.IsNullOrEmpty(change.SecondaryBoxId))
            {
                _includedItemSet.Remove(change.SecondaryBoxId);
                _excludedItemSet.Remove(change.SecondaryBoxId);
            }
        }
        else
        {
            _excludedItemSet.Remove(change.PrimaryId);
            if (!string.IsNullOrEmpty(change.SecondaryBoxId))
            {
                _excludedItemSet.Remove(change.SecondaryBoxId);
            }

            _itemMultiplierMap[change.PrimaryId] = ClampFinite(
                change.Multiplier.Value,
                0.0,
                BoobsConstants.MaxPerItemMultiplier,
                BoobsConstants.NeutralMultiplier);
        }

        _isDirty = true;
    }

    private void HandleItemIncludeChanged((string PrimaryId, string? SecondaryBoxId, bool Included) change)
    {
        if (change.Included)
        {
            _excludedItemSet.Remove(change.PrimaryId);
            if (!string.IsNullOrEmpty(change.SecondaryBoxId))
            {
                _excludedItemSet.Remove(change.SecondaryBoxId);
            }

            _includedItemSet.Add(change.PrimaryId);
        }
        else
        {
            _includedItemSet.Remove(change.PrimaryId);
            if (!string.IsNullOrEmpty(change.SecondaryBoxId))
            {
                _includedItemSet.Remove(change.SecondaryBoxId);
            }
        }

        _isDirty = true;
    }

    private void HandleResetSingleItem((string PrimaryId, string? SecondaryBoxId) target)
    {
        _excludedItemSet.Remove(target.PrimaryId);
        _includedItemSet.Remove(target.PrimaryId);
        _itemMultiplierMap.Remove(target.PrimaryId);

        if (!string.IsNullOrEmpty(target.SecondaryBoxId))
        {
            _excludedItemSet.Remove(target.SecondaryBoxId);
            _includedItemSet.Remove(target.SecondaryBoxId);
            _itemMultiplierMap.Remove(target.SecondaryBoxId);
        }

        _isDirty = true;
    }

    private void HandleClearAllItemOverrides()
    {
        if (_excludedItemSet.Count == 0 && _includedItemSet.Count == 0 && _itemMultiplierMap.Count == 0)
        {
            return;
        }

        _excludedItemSet.Clear();
        _includedItemSet.Clear();
        _itemMultiplierMap.Clear();
        _isDirty = true;
    }

    private void HandleCaliberMultiplierChanged((string CaliberKey, double Multiplier) change)
    {
        string key = change.CaliberKey.Trim();
        if (string.IsNullOrEmpty(key) || !double.IsFinite(change.Multiplier))
        {
            return;
        }

        double clamped = ClampFinite(change.Multiplier, 0.0, 100.0, BoobsConstants.NeutralMultiplier);
        if (!_baseCaliberMultiplierMap.ContainsKey(key) && Math.Abs(clamped - BoobsConstants.NeutralMultiplier) <= 1e-9)
        {
            _caliberMultiplierMap.Remove(key);
        }
        else
        {
            _caliberMultiplierMap[key] = clamped;
        }

        _isDirty = true;
    }

    private void HandleCaliberMultiplierReset(string caliberKey)
    {
        string key = caliberKey.Trim();
        if (_baseCaliberMultiplierMap.TryGetValue(key, out double baseVal))
        {
            _caliberMultiplierMap[key] = baseVal;
        }
        else
        {
            _caliberMultiplierMap.Remove(key);
        }

        _isDirty = true;
    }

    private void HandleMapMultiplierChanged((string MapSlug, double Multiplier) change)
    {
        string slug = MapSlugResolver.CanonicalizeMapSlug(change.MapSlug);
        if (string.IsNullOrEmpty(slug) || !double.IsFinite(change.Multiplier))
        {
            return;
        }

        double clamped = ClampFinite(change.Multiplier, 0.0, 100.0, BoobsConstants.NeutralMultiplier);
        double parent = BoobsConfigService.GetInheritedParentMapMultiplier(slug, _mapMultiplierMap);
        if (!_baseMapMultiplierMap.ContainsKey(slug) && Math.Abs(clamped - parent) <= 1e-9)
        {
            _mapMultiplierMap.Remove(slug);
        }
        else
        {
            _mapMultiplierMap[slug] = clamped;
        }

        _isDirty = true;
    }

    private void HandleMapMultiplierReset(string mapSlug)
    {
        string slug = MapSlugResolver.CanonicalizeMapSlug(mapSlug);
        if (_baseMapMultiplierMap.TryGetValue(slug, out double baseVal))
        {
            _mapMultiplierMap[slug] = baseVal;
        }
        else
        {
            _mapMultiplierMap.Remove(slug);
        }

        _isDirty = true;
    }

    private async Task SaveAsync()
    {
        if (_isBusy)
        {
            return;
        }

        _isBusy = true;
        await Task.Yield();
        try
        {
            BoobsConfig toSave = BuildDraftConfigForSave();
            // Persist live custom & blacklist values when resolving runtime-vs-disk divergence from /configs.
            bool persistAdvancedBlocks = _hasRuntimeDiskDivergence;
            SaveConfigResult result = ConfigService.SaveAndApply(toSave, includeCustomBlock: persistAdvancedBlocks);
            LoadFromService();

            if (result.RestartRequired)
            {
                Snackbar.Add(
                    "Saved to config.user.jsonc and applied live — restart SPT for startup-only changes.",
                    Severity.Warning);
            }
            else
            {
                Snackbar.Add(
                    "Saved to config.user.jsonc and applied live for your next raid.",
                    Severity.Success);
            }
        }
        catch (Exception ex)
        {
            Snackbar.Add($"Failed to save BOOBS settings: {ex.Message}", Severity.Error);
        }
        finally
        {
            _isBusy = false;
        }
    }

    private void DiscardChanges()
    {
        LoadFromService();
        Snackbar.Add("Discarded unsaved changes.", Severity.Info);
    }

    private async Task ResetToDefaultsAsync()
    {
        if (_isBusy || _isConfirmingReset || !_hasUserOverrides)
        {
            return;
        }

        bool? confirmed;
        _isConfirmingReset = true;
        try
        {
            confirmed = await DialogService.ShowMessageBoxAsync(
                "Reset user overrides?",
                "This resets config.user.jsonc back to the clean starter template and reloads defaults from config.jsonc immediately. Any custom presets, caliber/map multipliers, or per-item overrides stored in config.user.jsonc will be permanently removed.",
                yesText: "Reset config.user.jsonc",
                cancelText: "Cancel");
        }
        finally
        {
            _isConfirmingReset = false;
        }

        if (confirmed != true || _isBusy || !_hasUserOverrides)
        {
            return;
        }

        _isBusy = true;
        await Task.Yield();
        try
        {
            SaveConfigResult result = ConfigService.ResetToDefaults();
            LoadFromService();
            Snackbar.Add(
                result.RestartRequired
                    ? "Reset config.user.jsonc and reloaded config.jsonc — restart SPT for startup-only changes."
                    : "Reset config.user.jsonc and reloaded config.jsonc live.",
                result.RestartRequired ? Severity.Warning : Severity.Success);
        }
        catch (Exception ex)
        {
            Snackbar.Add($"Failed to reset BOOBS overrides: {ex.Message}", Severity.Error);
        }
        finally
        {
            _isBusy = false;
        }
    }

    private static double ClampFinite(double value, double min, double max, double fallback) =>
        double.IsNaN(value) || double.IsInfinity(value)
            ? fallback
            : Math.Clamp(value, min, max);
}
