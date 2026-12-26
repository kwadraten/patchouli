using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Extensions.Contracts;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class MetadataLookupSettingsViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel _main;
    private bool _isDirty;
    private readonly Dictionary<string, ExtensionListItem> _customExtensions = new(StringComparer.Ordinal);

    public MetadataLookupSettingsViewModel(MainWindowViewModel main)
    {
        _main = main;
        RestoreDefaultsCommand = new RelayCommand(_ => Load(MetadataLookupAppSettings.Default(), true));
        SaveCommand = new AsyncCommand(SaveAsync);
        DiscardCommand = new AsyncCommand(DiscardAsync);
        RefreshCommand = new AsyncCommand(RefreshExtensionsAsync);
        Load(_main.GetEffectiveDeviceSettings().MetadataLookup, false);
    }

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<MetadataSourceSettingsRowViewModel> Sources { get; } = new();

    public RelayCommand RestoreDefaultsCommand { get; }
    public AsyncCommand SaveCommand { get; }
    public AsyncCommand DiscardCommand { get; }
    public AsyncCommand RefreshCommand { get; }

    public override Task LoadAsync(CancellationToken cancellationToken = default)
    {
        return _main.HasOpenRuntimeDatabase ? RefreshExtensionsAsync() : Task.CompletedTask;
    }

    public async Task RefreshExtensionsAsync()
    {
        using ExtensionSettingsViewModel editor = _main.Settings.CreateExtensionEditor();
        await editor.LoadAsync();
        foreach (ExtensionListItem item in editor.Extensions.Where(item => item.Kind == ExtensionKind.Metadata))
        {
            string sourceId = item.Id.StartsWith("metadata.", StringComparison.Ordinal)
                ? item.Id["metadata.".Length..]
                : item.Id;
            if (Definitions.ContainsKey(sourceId))
            {
                continue;
            }

            _customExtensions[sourceId] = item;
            if (!Sources.Any(row => row.SourceId == sourceId))
            {
                Sources.Add(new MetadataSourceSettingsRowViewModel(this, sourceId, item.Name + " · " + item.Id,
                    item.Description, false, item.Id));
            }
        }

        RefreshPositions();
    }

    public override bool SupportsEditing => true;

    [ExcludeFromDerivedGeneration] public override bool CanSave => IsDirty;

    [ExcludeFromDerivedGeneration] public override bool IsDirty => _isDirty;

    private void SetDirty(bool value)
    {
        if (_isDirty == value)
        {
            return;
        }

        _isDirty = value;
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    public override async Task SaveAsync()
    {
        SaveState = SettingsSaveState.Saving;
        Status = UiText.Get("Saving");
        MetadataLookupAppSettings settings = new(Sources
            .Select(source => new MetadataSourcePreference(source.SourceId, source.Enabled))
            .ToArray());
        SettingsSaveResult saved = await _main.SaveMetadataLookupSettingsAsync(settings);
        if (saved.IsSuccess)
        {
            SetDirty(!Sources.Select(source => new MetadataSourcePreference(source.SourceId, source.Enabled))
                .SequenceEqual(settings.Sources));
            SaveState = IsDirty ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
            ValidationState = SettingsValidationState.Valid;
            Status = UiText.Get("Saved");
            LastError = null;
        }
        else
        {
            SaveState = SettingsSaveState.Failed;
            Status = UiText.Format("SaveFailed", saved.ErrorMessage);
            LastError = saved.ErrorMessage;
        }
    }

    public override Task DiscardAsync()
    {
        Load(_main.GetEffectiveDeviceSettings().MetadataLookup, false);
        SaveState = SettingsSaveState.Clean;
        Status = UiText.Get("ChangesDiscarded");
        return Task.CompletedTask;
    }

    internal void ReloadFromEffectiveSettingsIfClean(MetadataLookupAppSettings settings)
    {
        if (!IsDirty)
        {
            Load(settings, false);
        }
    }

    internal void MarkDirty()
    {
        SetDirty(true);
        SaveState = SettingsSaveState.Dirty;
        Status = UiText.Get("UnsavedChanges");
    }

    internal void Move(MetadataSourceSettingsRowViewModel source, int offset)
    {
        int current = Sources.IndexOf(source);
        int destination = current + offset;
        if (current < 0 || destination < 0 || destination >= Sources.Count)
        {
            return;
        }

        Sources.Move(current, destination);
        RefreshPositions();
        MarkDirty();
    }

    private void Load(MetadataLookupAppSettings settings, bool dirty)
    {
        Sources.Clear();
        foreach (MetadataSourcePreference preference in MetadataLookupAppSettings.MergeWithDefaults(settings.Sources)
                     .Sources)
        {
            MetadataSourceDescriptor descriptor =
                Definitions.TryGetValue(preference.SourceId, out MetadataSourceDescriptor? definition)
                    ? definition
                    : new MetadataSourceDescriptor(preference.SourceId, UiText.Get("OtherIdentifierSources"));
            Sources.Add(new MetadataSourceSettingsRowViewModel(this, preference.SourceId, descriptor.Name,
                descriptor.Description, preference.Enabled,
                _customExtensions.GetValueOrDefault(preference.SourceId)?.Id));
        }

        RefreshPositions();
        SetDirty(dirty);
        SaveState = dirty ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
        Status = dirty ? UiText.Get("UnsavedChanges") : UiText.Get("Saved");
    }

    private void RefreshPositions()
    {
        for (int index = 0; index < Sources.Count; index++)
        {
            Sources[index].SetPosition(index == 0, index == Sources.Count - 1);
        }
    }

    private sealed record MetadataSourceDescriptor(string Name, string Description);

    private static readonly IReadOnlyDictionary<string, MetadataSourceDescriptor> Definitions =
        new Dictionary<string, MetadataSourceDescriptor>(StringComparer.OrdinalIgnoreCase)
        {
            ["calis"] = new(UiText.Get("CALISUnionCatalog"), UiText.Get("ISBNMainlandChineseUniversityUnionCatalog")),
            ["nlc"] = new(UiText.Get("NationalLibraryOfChina"), UiText.Get("ISBNNationalLibraryOfChinaPublicCatalog")),
            ["ndl"] = new(UiText.Get("NationalDietLibraryOfJapanNDL"), "NDLBibID、JPNO、NDLJP"),
            ["cinii"] = new("CiNii", "NCID、NAID、CRID"),
            ["library-of-congress"] = new("Library of Congress", "LCCN"),
            ["dnb"] = new("Deutsche Nationalbibliothek", "DNB ID、GND、URN:NBN:DE"),
            ["bnf"] = new("Bibliothèque nationale de France", "ARK、FRBNF"),
            ["pmc-id-converter"] = new("PMC ID Converter", "DOI、PMID、PMCID、MID"),
            ["pubmed"] = new("PubMed", "PMID"),
            ["arxiv"] = new("arXiv", "arXiv ID"),
            ["open-library"] = new("Open Library", "ISBN、OCLC、LCCN、OLID"),
            ["crossref"] = new("Crossref", "DOI"),
            ["datacite"] = new("DataCite", "DOI"),
            ["openalex"] = new("OpenAlex", "DOI、PMID、PMCID、MAG、OpenAlex"),
            ["semantic-scholar"] = new("Semantic Scholar", "Paper ID、DOI、arXiv、PMID"),
            ["google-books"] = new("Google Books", "ISBN、Google volume ID")
        };
}

public sealed partial class MetadataSourceSettingsRowViewModel : ViewModelBase
{
    private readonly MetadataLookupSettingsViewModel _parent;
    private bool _isConstructing;

    internal MetadataSourceSettingsRowViewModel(MetadataLookupSettingsViewModel parent, string sourceId, string name,
        string description, bool enabled, string? extensionId = null)
    {
        _isConstructing = true;
        _parent = parent;
        SourceId = sourceId;
        ExtensionId = extensionId ?? "metadata." + sourceId;
        Name = name;
        Description = description;
        Enabled = enabled;
        MoveUpCommand = new RelayCommand(_ => _parent.Move(this, -1));
        MoveDownCommand = new RelayCommand(_ => _parent.Move(this, 1));
        _isConstructing = false;
    }

    public string SourceId { get; }
    public string Name { get; }
    public string Description { get; }
    public RelayCommand MoveUpCommand { get; }
    public RelayCommand MoveDownCommand { get; }

    public string ExtensionId { get; }

    [ObservableProperty] public partial bool Enabled { get; set; }

    partial void OnEnabledChanged(bool value)
    {
        if (_isConstructing)
        {
            return;
        }

        _parent.MarkDirty();
    }

    [ObservableProperty] private partial bool IsFirst { get; set; }

    [ObservableProperty] private partial bool IsLast { get; set; }

    public bool CanMoveUp => !IsFirst;
    public bool CanMoveDown => !IsLast;

    internal void SetPosition(bool isFirst, bool isLast)
    {
        IsFirst = isFirst;
        IsLast = isLast;
    }
}
