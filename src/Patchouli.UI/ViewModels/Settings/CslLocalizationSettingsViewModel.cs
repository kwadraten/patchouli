using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Csl;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class CslLocalizationSettingsViewModel : SettingsSectionViewModelBase
{
    private static readonly IReadOnlyList<CslLanguageOption> KnownLanguages =
    [
        new("zh", UiText.Get("ChineseZh")), new("en", UiText.Get("EnglishEn")), new("ja", UiText.Get("JapaneseJa")),
        new("ko", UiText.Get("KoreanKo")), new("de", UiText.Get("GermanDe")), new("fr", UiText.Get("FrenchFr")),
        new("es", UiText.Get("SpanishEs")), new("pt", UiText.Get("PortuguesePt")), new("ru", UiText.Get("RussianRu")),
        new("it", UiText.Get("ItalianIt")), new("nl", UiText.Get("DutchNl")), new("ar", UiText.Get("ArabicAr")),
        new("cs", UiText.Get("CzechCs")), new("da", UiText.Get("DanishDa")), new("el", UiText.Get("GreekEl")),
        new("fi", UiText.Get("FinnishFi")), new("he", UiText.Get("HebrewHe")), new("hi", UiText.Get("HindiHi")),
        new("hu", UiText.Get("HungarianHu")), new("id", UiText.Get("IndonesianId")),
        new("no", UiText.Get("NorwegianNo")),
        new("pl", UiText.Get("PolishPl")), new("ro", UiText.Get("RomanianRo")), new("sv", UiText.Get("SwedishSv")),
        new("th", UiText.Get("ThaiTh")), new("tr", UiText.Get("TurkishTr")), new("uk", UiText.Get("UkrainianUk")),
        new("vi", UiText.Get("VietnameseVi"))
    ];

    private static readonly IReadOnlyList<CslLocaleOption> KnownLocales =
    [
        new("", UiText.Get("UseDefaultOutput")),
        new("zh-CN", UiText.Get("ChineseSimplifiedChinaZhCN")),
        new("zh-TW", UiText.Get("ChineseTraditionalTaiwanZhTW")),
        new("zh-HK", UiText.Get("ChineseTraditionalHongKongZhHK")),
        new("zh-Hans", UiText.Get("ChineseSimplifiedZhHans")),
        new("zh-Hant", UiText.Get("ChineseTraditionalZhHant")), new("en-US", UiText.Get("EnglishUSEnUS")),
        new("en-GB", UiText.Get("EnglishUKEnGB")), new("ja-JP", UiText.Get("JapaneseJapanJaJP")),
        new("ko-KR", UiText.Get("KoreanSouthKoreaKoKR")), new("de-DE", UiText.Get("GermanGermanyDeDE")),
        new("de-AT", UiText.Get("GermanAustriaDeAT")), new("de-CH", UiText.Get("GermanSwitzerlandDeCH")),
        new("fr-FR", UiText.Get("FrenchFranceFrFR")), new("fr-CA", UiText.Get("FrenchCanadaFrCA")),
        new("es-ES", UiText.Get("SpanishSpainEsES")), new("es-MX", UiText.Get("SpanishMexicoEsMX")),
        new("pt-BR", UiText.Get("PortugueseBrazilPtBR")), new("pt-PT", UiText.Get("PortuguesePortugalPtPT")),
        new("ru-RU", UiText.Get("RussianRussiaRuRU")), new("it-IT", UiText.Get("ItalianItalyItIT")),
        new("nl-NL", UiText.Get("DutchNetherlandsNlNL")), new("ar-SA", UiText.Get("ArabicSaudiArabiaArSA")),
        new("hi-IN", UiText.Get("HindiIndiaHiIN")), new("id-ID", UiText.Get("IndonesianIndonesiaIdID")),
        new("sv-SE", UiText.Get("SwedishSwedenSvSE")), new("th-TH", UiText.Get("ThaiThailandThTH")),
        new("tr-TR", UiText.Get("TurkishTRkiyeTrTR")), new("vi-VN", UiText.Get("VietnameseVietnamViVN")),
        new("cs-CZ", UiText.Get("CzechCzechiaCsCZ")), new("da-DK", UiText.Get("DanishDenmarkDaDK")),
        new("el-GR", UiText.Get("GreekGreeceElGR")), new("fi-FI", UiText.Get("FinnishFinlandFiFI")),
        new("he-IL", UiText.Get("HebrewIsraelHeIL")), new("hu-HU", UiText.Get("HungarianHungaryHuHU")),
        new("no-NO", UiText.Get("NorwegianNorwayNoNO")), new("pl-PL", UiText.Get("PolishPolandPlPL")),
        new("ro-RO", UiText.Get("RomanianRomaniaRoRO")), new("uk-UA", UiText.Get("UkrainianUkraineUkUA"))
    ];

    private readonly MainWindowViewModel _main;
    private readonly HashSet<CslLanguageLocaleMappingRowViewModel> _observedRows = new();
    private Dictionary<string, string> _persistedMappings = new(StringComparer.OrdinalIgnoreCase);
    private string _persistedLocale = "";
    private CslLocaleOption _selectedDefaultLocale;
    private long _editVersion;
    private bool _isLoading;

    public CslLocalizationSettingsViewModel(MainWindowViewModel main)
    {
        _main = main;
        DefaultLocaleOptions = new ObservableCollection<CslLocaleOption>(KnownLocales.Skip(1));
        DefaultLocaleOptions.Insert(0, new CslLocaleOption("", UiText.Get("UseStyleDefault")));
        _selectedDefaultLocale = DefaultLocaleOptions[0];
        Rows.CollectionChanged += OnRowsCollectionChanged;
        foreach ((string language, string locale) in CslSettings.DefaultLanguageLocaleMappings)
        {
            Rows.Add(CreateRow(language, locale));
        }

        _persistedMappings = BuildMappings();
        AddMappingCommand = new RelayCommand(_ => AddMapping());
        RefreshValidationAndState();
    }

    public override bool SupportsEditing => true;

    [ExcludeFromDerivedGeneration]
    public override bool IsDirty => !_isLoading && (!TryBuildMappings(out Dictionary<string, string> mappings) ||
                                                    !MappingsEqual(mappings, _persistedMappings) ||
                                                    SelectedDefaultLocale.Locale != _persistedLocale);

    [ExcludeFromDerivedGeneration]
    public override bool CanSave => IsDirty && ValidationState != SettingsValidationState.Invalid && !IsSaving;

    public ObservableCollection<CslLanguageLocaleMappingRowViewModel> Rows { get; } = new();

    public ObservableCollection<CslLocaleOption> DefaultLocaleOptions { get; }

    public CslLocaleOption SelectedDefaultLocale
    {
        get => _selectedDefaultLocale;
        set
        {
            if (value is not null && SetProperty(ref _selectedDefaultLocale, value))
            {
                RefreshValidationAndState();
            }
        }
    }

    public RelayCommand AddMappingCommand { get; }

    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (IsDirty || IsSaving)
        {
            return;
        }

        await LoadCoreAsync(cancellationToken);
    }

    private async Task LoadCoreAsync(CancellationToken cancellationToken = default)
    {
        long editVersion = _editVersion;
        try
        {
            HostServices services = await _main.ServicesAsync();
            int generation = _main.LibraryGeneration;
            Result<CslSettings> result = await Task.Run(() => services.CslStore.GetSettingsAsync(cancellationToken),
                cancellationToken);
            if (!_main.IsCurrentLibraryContext(services, generation))
            {
                return;
            }

            if (result.IsFailure)
            {
                ReportSaveFailure(result.ErrorMessage ?? UiText.Get("CannotReadCitationLocalizationRules"));
                return;
            }

            if (_editVersion != editVersion || IsSaving)
            {
                return;
            }

            _isLoading = true;
            string savedLocale = result.Value.Locale ?? "";
            CslLocaleOption? selected = DefaultLocaleOptions.FirstOrDefault(option => option.Locale == savedLocale);
            if (selected is null)
            {
                selected = new CslLocaleOption(savedLocale, UiText.Format("KeepExistingLocale", savedLocale));
                DefaultLocaleOptions.Add(selected);
            }

            SelectedDefaultLocale = selected;
            _persistedLocale = savedLocale;
            Rows.Clear();
            foreach ((string language, string locale) in result.Value.EffectiveLanguageLocaleMappings)
            {
                Rows.Add(CreateRow(language, locale));
            }

            _persistedMappings = BuildMappings();
            ValidationState = SettingsValidationState.Valid;
            SaveState = SettingsSaveState.Clean;
            LastError = null;
            Status = UiText.Get("CitationLocalizationRulesLoaded");
        }
        finally
        {
            _isLoading = false;
            RefreshValidationAndState();
            Raise(nameof(IsDirty));
            Raise(nameof(CanSave));
        }
    }

    public override async Task SaveAsync()
    {
        if (!CanSave || !TryBuildMappings(out Dictionary<string, string> snapshot))
        {
            RefreshValidationAndState();
            return;
        }

        SaveState = SettingsSaveState.Saving;
        LastError = null;
        string localeSnapshot = SelectedDefaultLocale.Locale;
        try
        {
            HostServices services = await _main.ServicesAsync();
            int generation = _main.LibraryGeneration;
            Result<CslSettings> result =
                await Task.Run(() => services.CslStore.SaveLocalizationAsync(localeSnapshot, snapshot));
            if (!_main.IsCurrentLibraryContext(services, generation))
            {
                return;
            }

            if (result.IsFailure)
            {
                ReportSaveFailure(result.ErrorMessage ?? UiText.Get("CannotSaveCitationLocalizationRules"));
                return;
            }

            _persistedMappings = new Dictionary<string, string>(snapshot, StringComparer.OrdinalIgnoreCase);
            _persistedLocale = localeSnapshot;
            bool hasNewEdits = IsDirty;
            SaveState = hasNewEdits ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
            Status = hasNewEdits
                ? UiText.Get("OriginalCitationRulesSavedNewChangesPending")
                : UiText.Get("CitationLocalizationRulesSaved");
            Raise(nameof(IsDirty));
            Raise(nameof(CanSave));
            await _main.RefreshCslPreviewsAsync();
        }
        catch (Exception ex)
        {
            ReportSaveFailure(ex.Message);
        }
    }

    public override Task DiscardAsync()
    {
        return LoadCoreAsync();
    }

    private CslLanguageLocaleMappingRowViewModel CreateRow(string language, string locale)
    {
        return new CslLanguageLocaleMappingRowViewModel(
            CreateLanguageOptions(language), CreateLocaleOptions(locale), language, locale, RemoveMapping);
    }

    private static ObservableCollection<CslLanguageOption> CreateLanguageOptions(string selectedCode)
    {
        ObservableCollection<CslLanguageOption> options = new()
            { new CslLanguageOption("", UiText.Get("ChooseLanguage")) };
        foreach (CslLanguageOption option in KnownLanguages)
        {
            options.Add(option);
        }

        if (selectedCode.Length > 0 && !options.Any(option =>
                string.Equals(option.Code, selectedCode, StringComparison.OrdinalIgnoreCase)))
        {
            string? normalized = ItemLanguage.Normalize(selectedCode);
            string? primary = ItemLanguage.GetPrimaryLanguage(normalized);
            CslLanguageOption? known = KnownLanguages.FirstOrDefault(option =>
                string.Equals(option.Code, primary, StringComparison.OrdinalIgnoreCase));
            options.Add(new CslLanguageOption(selectedCode,
                known is null
                    ? UiText.Format("KeepOriginalLanguageCode", selectedCode)
                    : UiText.Format("OriginalFormat", known.DisplayName, selectedCode)));
        }

        return options;
    }

    private static ObservableCollection<CslLocaleOption> CreateLocaleOptions(string selectedLocale)
    {
        ObservableCollection<CslLocaleOption> options = new(KnownLocales);
        if (!options.Any(option => string.Equals(option.Locale, selectedLocale, StringComparison.Ordinal)))
        {
            options.Add(new CslLocaleOption(selectedLocale, UiText.Format("KeepExistingLocaleFormat", selectedLocale)));
        }

        return options;
    }

    private void AddMapping()
    {
        Rows.Add(CreateRow("", "en-US"));
    }

    private void RemoveMapping(CslLanguageLocaleMappingRowViewModel row)
    {
        Rows.Remove(row);
    }

    private void OnRowsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (CslLanguageLocaleMappingRowViewModel row in _observedRows.ToArray())
        {
            if (!Rows.Contains(row))
            {
                row.PropertyChanged -= OnRowPropertyChanged;
                _observedRows.Remove(row);
            }
        }

        foreach (CslLanguageLocaleMappingRowViewModel row in Rows)
        {
            if (_observedRows.Add(row))
            {
                row.PropertyChanged += OnRowPropertyChanged;
            }
        }

        RefreshValidationAndState();
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CslLanguageLocaleMappingRowViewModel.SelectedLanguage) or
            nameof(CslLanguageLocaleMappingRowViewModel.SelectedLocale))
        {
            RefreshValidationAndState();
        }
    }

    private void RefreshValidationAndState()
    {
        if (_isLoading)
        {
            return;
        }

        _editVersion++;
        if (!TryBuildMappings(out _))
        {
            ValidationState = SettingsValidationState.Invalid;
            Status = HasDuplicateLanguage()
                ? UiText.Get("KeepOnlyOneMappingPerSourceLanguage")
                : UiText.Get("SelectASourceLanguageForEachRule");
        }
        else
        {
            ValidationState = SettingsValidationState.Valid;
            Status = IsDirty
                ? UiText.Get("UnsavedCitationLocalizationRules")
                : UiText.Get("CitationLocalizationRulesSaved");
        }

        if (SaveState is not (SettingsSaveState.Saving or SettingsSaveState.Failed))
        {
            SaveState = IsDirty ? SettingsSaveState.Dirty : SettingsSaveState.Clean;
        }

        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    private bool TryBuildMappings(out Dictionary<string, string> mappings)
    {
        mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenLanguages = new(StringComparer.OrdinalIgnoreCase);
        foreach (CslLanguageLocaleMappingRowViewModel row in Rows)
        {
            string? source = row.SelectedLanguage?.Code.Trim();
            if (string.IsNullOrEmpty(source))
            {
                return false;
            }

            string duplicateKey = ItemLanguage.GetPrimaryLanguage(source) ?? source;
            if (!seenLanguages.Add(duplicateKey))
            {
                return false;
            }

            string mappingKey = NormalizeMappingKey(source);
            string locale = row.SelectedLocale?.Locale.Trim() ?? "";
            if (locale.Length > 0)
            {
                mappings.Add(mappingKey, locale);
            }
        }

        return true;
    }

    private Dictionary<string, string> BuildMappings()
    {
        return TryBuildMappings(out Dictionary<string, string> mappings)
            ? mappings
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private bool HasDuplicateLanguage()
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (CslLanguageLocaleMappingRowViewModel row in Rows)
        {
            string? source = row.SelectedLanguage?.Code.Trim();
            if (!string.IsNullOrEmpty(source) && !seen.Add(ItemLanguage.GetPrimaryLanguage(source) ?? source))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeMappingKey(string source)
    {
        string? normalized = ItemLanguage.Normalize(source);
        string? primary = ItemLanguage.GetPrimaryLanguage(normalized);
        CslLanguageOption? known = KnownLanguages.FirstOrDefault(option =>
            string.Equals(option.Code, primary, StringComparison.OrdinalIgnoreCase));
        return known is null || !string.Equals(normalized, primary, StringComparison.OrdinalIgnoreCase)
            ? source
            : primary!;
    }

    private static bool MappingsEqual(IReadOnlyDictionary<string, string> left,
        IReadOnlyDictionary<string, string> right)
    {
        return left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out string? value) &&
                                                             string.Equals(pair.Value, value,
                                                                 StringComparison.Ordinal));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Rows.CollectionChanged -= OnRowsCollectionChanged;
            foreach (CslLanguageLocaleMappingRowViewModel row in _observedRows)
            {
                row.PropertyChanged -= OnRowPropertyChanged;
            }

            _observedRows.Clear();
        }

        base.Dispose(disposing);
    }
}

public sealed record CslLanguageOption(string Code, string DisplayName);

public sealed record CslLocaleOption(string Locale, string DisplayName);

public sealed partial class CslLanguageLocaleMappingRowViewModel : ObservableObject
{
    public CslLanguageLocaleMappingRowViewModel(
        ObservableCollection<CslLanguageOption> languageOptions,
        ObservableCollection<CslLocaleOption> localeOptions,
        string language,
        string locale,
        Action<CslLanguageLocaleMappingRowViewModel> remove)
    {
        LanguageOptions = languageOptions;
        LocaleOptions = localeOptions;
        _selectedLanguage = languageOptions.FirstOrDefault(option =>
            string.Equals(option.Code, language, StringComparison.OrdinalIgnoreCase));
        _selectedLocale = localeOptions.FirstOrDefault(option =>
            string.Equals(option.Locale, locale, StringComparison.Ordinal));
        RemoveCommand = new RelayCommand(_ => remove(this));
    }

    private CslLanguageOption? _selectedLanguage;
    private CslLocaleOption? _selectedLocale;

    public CslLanguageOption? SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (value is not null)
            {
                SetProperty(ref _selectedLanguage, value);
            }
        }
    }

    public CslLocaleOption? SelectedLocale
    {
        get => _selectedLocale;
        set
        {
            if (value is not null)
            {
                SetProperty(ref _selectedLocale, value);
            }
        }
    }

    public ObservableCollection<CslLanguageOption> LanguageOptions { get; }
    public ObservableCollection<CslLocaleOption> LocaleOptions { get; }
    public RelayCommand RemoveCommand { get; }
}
