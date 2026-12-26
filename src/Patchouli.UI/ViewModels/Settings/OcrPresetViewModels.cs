using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Ocr;

namespace Patchouli.UI.ViewModels.Settings;

public sealed record OcrPresetOption(
    string PresetId,
    string DisplayName,
    string EngineId,
    string? VersionSummary = null,
    bool IsUnavailable = false)
{
    public static readonly OcrPresetOption Automatic = new(string.Empty, UiText.Get("AutoEngineDefault"), "");

    public static OcrPresetOption Unavailable(string presetId)
    {
        string shortId = presetId.Length > 8 ? presetId[..8] : presetId;
        return new OcrPresetOption(presetId, UiText.Format("UnavailableTruncated", shortId), "", IsUnavailable: true);
    }
}

public sealed record OcrTextLayerProviderOption(
    string ProviderId,
    string DisplayName,
    bool IsUnavailable = false)
{
    public static readonly OcrTextLayerProviderOption Disabled = new("disabled", UiText.Get("IgnoreTextLayer"));

    public static OcrTextLayerProviderOption Unavailable(string providerId)
    {
        return new OcrTextLayerProviderOption(providerId, UiText.Format("UnavailableWithReason", providerId),
            true);
    }
}

public sealed class OcrEngineOption
{
    public OcrEngineOption(string engineId, string displayName, bool isUnavailable = false)
    {
        EngineId = engineId;
        DisplayName = displayName;
        IsUnavailable = isUnavailable;
    }

    public string EngineId { get; }
    public string DisplayName { get; }
    public bool IsUnavailable { get; }

    public static OcrEngineOption Unavailable(string engineId)
    {
        return new OcrEngineOption(engineId, UiText.Format("UnavailableWithReason", engineId), true);
    }
}

public sealed partial class OcrPresetScopePickerViewModel : ViewModelBase
{
    public OcrPresetScopePickerViewModel(OcrScope scope, string scopeLabel)
    {
        Scope = scope;
        ScopeLabel = scopeLabel;
        Options = new ObservableCollection<OcrPresetOption> { OcrPresetOption.Automatic };
    }

    public OcrScope Scope { get; }
    public string ScopeLabel { get; }
    public ObservableCollection<OcrPresetOption> Options { get; }
    [ObservableProperty] public partial OcrPresetOption SelectedOption { get; set; } = OcrPresetOption.Automatic;

    public void Apply(IEnumerable<OcrPresetOption> presets, string? storedPresetId)
    {
        Options.Clear();
        Options.Add(OcrPresetOption.Automatic);
        foreach (OcrPresetOption option in presets)
        {
            Options.Add(option);
        }

        OcrPresetOption? match = Options.FirstOrDefault(o =>
            string.Equals(o.PresetId, storedPresetId ?? string.Empty, StringComparison.Ordinal));
        if (match is null && !string.IsNullOrWhiteSpace(storedPresetId))
        {
            match = OcrPresetOption.Unavailable(storedPresetId);
            Options.Add(match);
        }

        SelectedOption = match ?? OcrPresetOption.Automatic;
    }
}
