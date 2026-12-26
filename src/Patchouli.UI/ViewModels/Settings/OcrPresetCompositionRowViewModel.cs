using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Ids;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class OcrPresetCompositionRowViewModel : ViewModelBase
{
    private const string MissingTextPageOcr = "page-ocr";
    private const string MissingTextFail = "fail";

    private readonly OcrProviderSettingsViewModel _owner;
    private int _editRevision;
    private bool _isApplying;

    private string _persistedName = "";
    private string? _persistedEngineId;
    private string? _persistedProviderId;
    private string? _persistedDescription;
    private string _persistedMissingTextPolicy = MissingTextPageOcr;
    private DeviceOcrPresetVersion? _baselineVersion;

    internal OcrPresetCompositionRowViewModel(OcrProviderSettingsViewModel owner,
        IReadOnlyList<OcrEngineOption> engines, IReadOnlyList<OcrTextLayerProviderOption> providers)
        : this(owner)
    {
        RebuildEngineOptions(engines, null);
        RebuildProviderOptions(providers, null);
        Name = "";
        SelectedEngine = EngineOptions.FirstOrDefault();
        SelectedProvider = ProviderOptions.FirstOrDefault();
        IsDirty = true;
        StatusText = UiText.Get("NewPresetUnsaved");
    }

    internal OcrPresetCompositionRowViewModel(OcrProviderSettingsViewModel owner,
        IReadOnlyList<OcrEngineOption> engines, IReadOnlyList<OcrTextLayerProviderOption> providers,
        DeviceOcrPresetRow snapshot, string? statusOverride)
        : this(owner)
    {
        ApplyPersisted(snapshot, engines, providers, statusOverride);
    }

    private OcrPresetCompositionRowViewModel(OcrProviderSettingsViewModel owner)
    {
        _owner = owner;
        SaveCommand = new AsyncCommand(() => _owner.SavePresetRowAsync(this),
            () => CanSave && !IsBusy);
        RefreshConfigCommand = new AsyncCommand(() => _owner.RefreshPresetRowConfigAsync(this),
            () => CanEdit && !IsBusy);
        ArchiveCommand = new AsyncCommand(() => _owner.ArchivePresetRowAsync(this),
            () => !IsBusy && !IsArchived);
    }

    public OcrPresetId? PresetId { get; private set; }
    public bool IsNew => PresetId is null;

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial OcrEngineOption? SelectedEngine { get; set; }
    [ObservableProperty] public partial OcrTextLayerProviderOption? SelectedProvider { get; set; }

    [ObservableProperty] public partial bool MissingTextFallback { get; set; } = true;

    [ObservableProperty] public partial string StatusText { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsDirty { get; private set; }
    [ObservableProperty] public partial bool IsArchived { get; private set; }
    [ObservableProperty] public partial bool IsRemoved { get; private set; }
    [ObservableProperty] public partial bool HasError { get; private set; }

    public ObservableCollection<OcrEngineOption> EngineOptions { get; } = new();
    public ObservableCollection<OcrTextLayerProviderOption> ProviderOptions { get; } = new();

    public AsyncCommand SaveCommand { get; }
    public AsyncCommand RefreshConfigCommand { get; }
    public AsyncCommand ArchiveCommand { get; }

    public bool CanEdit => !IsArchived && !IsRemoved;

    [ExcludeFromDerivedGeneration]
    public bool CanChooseMissingTextFallback => CanEdit && SelectedProvider is { IsUnavailable: false }
                                                        && !string.Equals(NormalizeProviderId(SelectedProviderId),
                                                            OcrTextLayerProviderOption.Disabled.ProviderId,
                                                            StringComparison.Ordinal);

    public bool CanSave => CanEdit && IsDirty;

    [ExcludeFromDerivedGeneration] internal int EditRevision => _editRevision;

    [ExcludeFromDerivedGeneration] internal OcrPresetVersionId? BaselineVersionId => _baselineVersion?.VersionId;

    [ExcludeFromDerivedGeneration] internal string? PersistedDescription => _persistedDescription;

    [ExcludeFromDerivedGeneration] internal bool PersistedApplyOnSuccess => _baselineVersion?.ApplyOnSuccess ?? true;

    [ExcludeFromDerivedGeneration] internal string? PersistedEngineId => _persistedEngineId;
    [ExcludeFromDerivedGeneration] internal string? PersistedProviderId => _persistedProviderId;
    internal string SelectedEngineId => SelectedEngine?.EngineId ?? "";
    internal string? SelectedProviderId => SelectedProvider?.ProviderId;

    internal string SelectedMissingTextPolicy => MissingTextFallback
        ? MissingTextPageOcr
        : MissingTextFail;

    [ExcludeFromDerivedGeneration]
    internal string PersistedMissingTextPolicy =>
        _persistedMissingTextPolicy;

    internal static string NormalizeProviderId(string? providerId)
    {
        return string.IsNullOrWhiteSpace(providerId)
            ? OcrTextLayerProviderOption.Disabled.ProviderId
            : providerId.Trim();
    }

    partial void OnNameChanged(string value)
    {
        if (!_isApplying)
        {
            _editRevision++;
            UpdateDirty();
        }
    }

    partial void OnSelectedEngineChanged(OcrEngineOption? value)
    {
        if (!_isApplying)
        {
            _editRevision++;
            UpdateDirty();
        }
    }

    partial void OnSelectedProviderChanged(OcrTextLayerProviderOption? value)
    {
        Raise(nameof(CanChooseMissingTextFallback));
        if (!_isApplying)
        {
            _editRevision++;
            UpdateDirty();
        }
    }

    partial void OnMissingTextFallbackChanged(bool value)
    {
        if (!_isApplying)
        {
            _editRevision++;
            UpdateDirty();
        }
    }

    partial void OnIsBusyChanged(bool value)
    {
        SaveCommand.NotifyCanExecuteChanged();
        RefreshConfigCommand.NotifyCanExecuteChanged();
        ArchiveCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsDirtyChanged(bool value)
    {
        Raise(nameof(CanSave));
        SaveCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsArchivedChanged(bool value)
    {
        Raise(nameof(CanEdit));
        Raise(nameof(CanSave));
        Raise(nameof(CanChooseMissingTextFallback));
        SaveCommand.NotifyCanExecuteChanged();
        RefreshConfigCommand.NotifyCanExecuteChanged();
        ArchiveCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsRemovedChanged(bool value)
    {
        Raise(nameof(CanEdit));
        Raise(nameof(CanSave));
        Raise(nameof(CanChooseMissingTextFallback));
        SaveCommand.NotifyCanExecuteChanged();
        RefreshConfigCommand.NotifyCanExecuteChanged();
    }

    private void UpdateDirty()
    {
        IsDirty = IsNew ||
                  !string.Equals(Name.Trim(), _persistedName, StringComparison.Ordinal) ||
                  !string.Equals(SelectedEngineId, _persistedEngineId ?? "",
                      StringComparison.Ordinal) ||
                  !string.Equals(NormalizeProviderId(SelectedProviderId),
                      NormalizeProviderId(_persistedProviderId), StringComparison.Ordinal) ||
                  !string.Equals(SelectedMissingTextPolicy, _persistedMissingTextPolicy,
                      StringComparison.Ordinal);
        if (IsDirty && !HasError)
        {
            StatusText = UiText.Get("UnsavedChanges");
        }
    }

    private void RebuildEngineOptions(IReadOnlyList<OcrEngineOption> engines, string? persistedEngineId)
    {
        EngineOptions.Clear();
        foreach (OcrEngineOption option in engines)
        {
            EngineOptions.Add(option);
        }

        if (!string.IsNullOrWhiteSpace(persistedEngineId) && EngineOptions.All(option =>
                !string.Equals(option.EngineId, persistedEngineId, StringComparison.Ordinal)))
        {
            EngineOptions.Add(OcrEngineOption.Unavailable(persistedEngineId));
        }
    }

    private void RebuildProviderOptions(IReadOnlyList<OcrTextLayerProviderOption> providers,
        string? persistedProviderId)
    {
        ProviderOptions.Clear();
        foreach (OcrTextLayerProviderOption option in providers)
        {
            ProviderOptions.Add(option);
        }

        if (!string.IsNullOrWhiteSpace(persistedProviderId) &&
            !string.Equals(persistedProviderId, OcrTextLayerProviderOption.Disabled.ProviderId,
                StringComparison.Ordinal) &&
            ProviderOptions.All(option =>
                !string.Equals(option.ProviderId, persistedProviderId, StringComparison.Ordinal)))
        {
            ProviderOptions.Add(OcrTextLayerProviderOption.Unavailable(persistedProviderId));
        }
    }

    internal void ApplyPersisted(DeviceOcrPresetRow snapshot, IReadOnlyList<OcrEngineOption> engines,
        IReadOnlyList<OcrTextLayerProviderOption> providers, string? statusOverride = null, bool preserveEdits = false)
    {
        DeviceOcrPresetVersion? version = snapshot.Version;
        DeviceOcrPresetComposition? composition = snapshot.Composition;
        string? providerId = composition is { IsValid: true } ? composition.TextLayerProviderId : _persistedProviderId;
        string? engineId = version?.EngineId ?? _persistedEngineId;

        _isApplying = true;
        try
        {
            PresetId = snapshot.PresetId;
            _persistedName = snapshot.Name;
            _persistedDescription = snapshot.Description;
            _persistedEngineId = engineId;
            _persistedProviderId = providerId;
            _baselineVersion = version ?? _baselineVersion;
            _persistedMissingTextPolicy = version?.MissingTextPolicy ?? _persistedMissingTextPolicy;
            IsArchived = snapshot.Archived;
            IsRemoved = false;
            HasError = false;

            if (!preserveEdits)
            {
                Name = snapshot.Name;
                MissingTextFallback = !string.Equals(_persistedMissingTextPolicy,
                    MissingTextFail, StringComparison.Ordinal);
                RebuildEngineOptions(engines, engineId);
                RebuildProviderOptions(providers, providerId);
                SelectedEngine = EngineOptions.FirstOrDefault(option =>
                    string.Equals(option.EngineId, engineId, StringComparison.Ordinal));
                SelectedProvider = ProviderOptions.FirstOrDefault(option =>
                                       string.Equals(option.ProviderId, NormalizeProviderId(providerId),
                                           StringComparison.Ordinal)) ??
                                   OcrTextLayerProviderOption.Disabled;
            }
        }
        finally
        {
            _isApplying = false;
        }

        if (preserveEdits)
        {
            UpdateDirty();
        }
        else
        {
            IsDirty = IsNew;
        }

        StatusText = statusOverride ?? ComposeStatus(version, composition);
    }

    internal void MarkRemoved()
    {
        IsRemoved = true;
        HasError = true;
        StatusText = UiText.Get("PresetMissingFromLibrary");
    }

    internal void MarkArchived()
    {
        IsArchived = true;
        HasError = false;
        StatusText = UiText.Get("ArchivedVersionHistoryRetained");
    }

    internal void MarkFailed(string message)
    {
        HasError = true;
        StatusText = message;
        UpdateDirty();
    }

    internal void MarkConflict(string message)
    {
        HasError = true;
        StatusText = message;
        UpdateDirty();
    }

    private string ComposeStatus(DeviceOcrPresetVersion? version, DeviceOcrPresetComposition? composition)
    {
        if (IsArchived)
        {
            return UiText.Get("Archived");
        }

        if (version is null)
        {
            return UiText.Get("NoRunnableVersion");
        }

        if (composition is null)
        {
            return UiText.Format("VersionFormat", ShortId(version.VersionId.ToString()));
        }

        if (!composition.IsValid)
        {
            return UiText.Format("CorruptConfiguration", composition.ParseError);
        }

        if (!composition.EngineAvailable)
        {
            return UiText.Format("EngineUnavailable", composition.EngineId);
        }

        if (!composition.ProviderAvailable)
        {
            return UiText.Format("TextLayerProviderUnavailable", composition.TextLayerProviderId);
        }

        string provider = NormalizeProviderId(composition.TextLayerProviderId);
        string providerName = provider == OcrTextLayerProviderOption.Disabled.ProviderId
            ? UiText.Get("NoTextLayer")
            : provider;
        return UiText.Format("VersionWithDetail", ShortId(version.VersionId.ToString()), providerName);
    }

    private static string ShortId(string id)
    {
        return id.Length > 8 ? id[..8] : id;
    }
}
