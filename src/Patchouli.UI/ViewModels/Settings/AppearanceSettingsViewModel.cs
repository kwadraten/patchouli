using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.UI.Themes;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class AppearanceSettingsViewModel : SettingsSectionViewModelBase
{
    private static string SystemDefaultFontLabel => UiText.Get("SystemDefault");
    private static string CompareModeSideBySideLabel => UiText.Get("SideBySide");
    private static string CompareModeStackedLabel => UiText.Get("BelowEachParagraph");
    private const double MinReadingFontSize = 10;
    private const double MaxReadingFontSize = 28;

    private readonly MainWindowViewModel _main;
    internal event Action<string>? LanguageSaved;
    private string _persistedPaletteId;
    private string _persistedThemeMode;
    private string _persistedLanguage;
    private string _persistedFontFamily;
    private double _persistedFontSize;
    private string _persistedCompareMode;
    private int _persistedPageTurnDebounceMs;
    private IReadOnlyList<string>? _readingFontFamilies;
    private bool _isDirty;
    private bool _isConstructing;
    private bool _isSyncing;

    public static readonly IReadOnlyList<ThemeModeOption> ThemeModes =
    [
        new(UiPreferences.ThemeModeSystem, UiText.Get("UseSystemSetting")),
        new(UiPreferences.ThemeModeLight, UiText.Get("Light")),
        new(UiPreferences.ThemeModeDark, UiText.Get("Dark"))
    ];

    public AppearanceSettingsViewModel(MainWindowViewModel main)
    {
        _isConstructing = true;
        _main = main;
        Palettes = Array.AsReadOnly(UiColorPalettes.All.Select(static palette => new PaletteOption(palette))
            .ToArray());
        UiPreferences ui = main.DeviceSettingsOwner.PresentedUiPreferences;
        _persistedPaletteId = UiColorPalettes.ResolveId(ui.PaletteId);
        SelectedPalette = Palettes.First(option => option.PaletteId == _persistedPaletteId);
        _persistedThemeMode = UiPreferences.NormalizeThemeMode(ui.ThemeMode);
        _persistedLanguage = UiPreferences.NormalizeLanguage(ui.Language);
        SelectedLanguage = AvailableLanguages.First(option => option.Id == _persistedLanguage);
        SelectedThemeMode = ThemeModes.FirstOrDefault(option => option.Mode == _persistedThemeMode) ?? ThemeModes[0];
        _persistedFontFamily = NormalizeFontFamily(ui.ReadingFontFamily);
        SelectedReadingFontFamily = _persistedFontFamily;
        _persistedFontSize = ClampReadingFontSize(ui.ReadingFontSize);
        ReadingFontSize = _persistedFontSize;
        _persistedCompareMode = UiPreferences.NormalizeReadingCompareMode(ui.ReadingCompareMode);
        SelectedReadingCompareMode = CompareModeToLabel(_persistedCompareMode);
        _persistedPageTurnDebounceMs = UiPreferences.NormalizePageTurnDebounceMs(ui.PageTurnDebounceMs);
        PageTurnDebounceMs = _persistedPageTurnDebounceMs;
        _isConstructing = false;
    }

    public ReadOnlyCollection<PaletteOption> Palettes { get; }
    public IReadOnlyList<ThemeModeOption> AvailableThemeModes => ThemeModes;

    public IReadOnlyList<UiLanguageOption> AvailableLanguages { get; } =
    [
        new(UiPreferences.SystemLanguage, UiText.Get("UseSystemSetting")),
        new(UiPreferences.Chinese, "简体中文"),
        new(UiPreferences.English, "English")
    ];

    public UiLanguageOption SelectedLanguage
    {
        get;
        set
        {
            if (value is null || !SetProperty(ref field, value) || _isConstructing || _isSyncing)
            {
                return;
            }

            UpdateDirtyState();
            MarkDirty(UiText.Get("UnsavedChanges"));
        }
    } = null!;

    [ObservableProperty] public partial PaletteOption SelectedPalette { get; set; } = null!;

    [ObservableProperty] public partial ThemeModeOption SelectedThemeMode { get; set; } = null!;

    partial void OnSelectedPaletteChanged(PaletteOption value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        ThemePaletteApplier.Apply(value.PaletteId, SelectedThemeMode?.Mode);
        UpdateDirtyState();
        MarkDirty(UiText.Get("UnsavedChanges"));
    }

    partial void OnSelectedThemeModeChanged(ThemeModeOption value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        ThemePaletteApplier.Apply(SelectedPalette?.PaletteId, value.Mode);
        UpdateDirtyState();
        MarkDirty(UiText.Get("UnsavedChanges"));
    }

    [ExcludeFromDerivedGeneration]
    public IReadOnlyList<string> ReadingFontFamilies
    {
        get
        {
            if (_readingFontFamilies is null)
            {
                _readingFontFamilies = BuildReadingFontFamilies();
            }

            return string.IsNullOrEmpty(SelectedReadingFontFamily) ||
                   _readingFontFamilies.Contains(SelectedReadingFontFamily)
                ? _readingFontFamilies
                : Array.AsReadOnly(_readingFontFamilies.Append(SelectedReadingFontFamily).ToArray());
        }
    }

    [ExcludeFromDerivedGeneration]
    public string SelectedReadingFontOption
    {
        get => string.IsNullOrEmpty(SelectedReadingFontFamily) ? SystemDefaultFontLabel : SelectedReadingFontFamily;
        set
        {
            if (value is not null)
            {
                SelectedReadingFontFamily = value == SystemDefaultFontLabel ? "" : value;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadingFontFamilies))]
    [NotifyPropertyChangedFor(nameof(SelectedReadingFontOption))]
    public partial string SelectedReadingFontFamily { get; set; } = "";

    partial void OnSelectedReadingFontFamilyChanged(string value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        string normalized = NormalizeFontFamily(value);
        if (!string.Equals(value, normalized, StringComparison.Ordinal))
        {
            SelectedReadingFontFamily = normalized;
            return;
        }

        UpdateDirtyState();
        MarkDirty(UiText.Get("UnsavedChanges"));
    }

    [ObservableProperty] public partial double ReadingFontSize { get; set; }

    partial void OnReadingFontSizeChanged(double value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        double clamped = ClampReadingFontSize(value);
        if (value != clamped)
        {
            ReadingFontSize = clamped;
            return;
        }

        UpdateDirtyState();
        MarkDirty(UiText.Get("UnsavedChanges"));
    }

    [ExcludeFromDerivedGeneration]
    public IReadOnlyList<string> ReadingCompareModes { get; } =
        [CompareModeSideBySideLabel, CompareModeStackedLabel];

    [ObservableProperty] public partial string SelectedReadingCompareMode { get; set; } = CompareModeSideBySideLabel;

    partial void OnSelectedReadingCompareModeChanged(string value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        UpdateDirtyState();
        MarkDirty(UiText.Get("UnsavedChanges"));
    }

    [ObservableProperty] public partial int PageTurnDebounceMs { get; set; } = UiPreferences.DefaultPageTurnDebounceMs;

    partial void OnPageTurnDebounceMsChanged(int value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        int clamped = UiPreferences.NormalizePageTurnDebounceMs(value);
        if (value != clamped)
        {
            PageTurnDebounceMs = clamped;
            return;
        }

        UpdateDirtyState();
        MarkDirty(UiText.Get("UnsavedChanges"));
    }

    public override bool SupportsEditing => true;

    [ExcludeFromDerivedGeneration] public override bool IsDirty => _isDirty;

    [ExcludeFromDerivedGeneration] public override bool CanSave => _isDirty && !IsSaving;

    public override Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!IsDirty)
        {
            SyncFromPersisted();
        }

        return Task.CompletedTask;
    }

    public override async Task SaveAsync()
    {
        SaveState = SettingsSaveState.Saving;
        Status = UiText.Get("Saving");

        string paletteId = SelectedPalette.PaletteId;
        string themeMode = SelectedThemeMode.Mode;
        string language = SelectedLanguage.Id;
        string fontFamily = SelectedReadingFontFamily;
        double fontSize = ReadingFontSize;
        string compareMode = LabelToCompareMode(SelectedReadingCompareMode);
        int debounceMs = UiPreferences.NormalizePageTurnDebounceMs(PageTurnDebounceMs);

        bool paletteChanged = paletteId != _persistedPaletteId;
        bool modeChanged = themeMode != _persistedThemeMode;
        bool languageChanged = language != _persistedLanguage;
        if (paletteChanged || modeChanged || languageChanged)
        {
            bool themeSaved = await _main.SaveAppearanceThemeAsync(paletteId, themeMode, language);
            if (!themeSaved)
            {
                LastError = UiText.Get("CannotSaveDisplaySettings");
                SaveState = SettingsSaveState.Failed;
                Status = UiText.Get("SaveFailedLabel");
                Raise(nameof(IsDirty));
                Raise(nameof(CanSave));
                return;
            }

            _persistedPaletteId = paletteId;
            _persistedThemeMode = themeMode;
            _persistedLanguage = language;
        }

        bool fontChanged = !string.Equals(fontFamily, _persistedFontFamily, StringComparison.Ordinal)
                           || fontSize != _persistedFontSize;
        if (fontChanged)
        {
            bool fontSaved = await _main.SaveReadingFontImmediatelyAsync(fontFamily, fontSize);
            if (!fontSaved)
            {
                LastError = UiText.Get("CannotSaveDisplaySettings");
                SaveState = SettingsSaveState.Failed;
                Status = UiText.Get("SaveFailedLabel");
                Raise(nameof(IsDirty));
                Raise(nameof(CanSave));
                return;
            }

            _persistedFontFamily = fontFamily;
            _persistedFontSize = fontSize;
        }

        if (compareMode != _persistedCompareMode)
        {
            bool compareModeSaved = await _main.SaveReadingCompareModeImmediatelyAsync(compareMode);
            if (!compareModeSaved)
            {
                LastError = UiText.Get("CannotSaveDisplaySettings");
                SaveState = SettingsSaveState.Failed;
                Status = UiText.Get("SaveFailedLabel");
                Raise(nameof(IsDirty));
                Raise(nameof(CanSave));
                return;
            }

            _persistedCompareMode = compareMode;
        }

        if (debounceMs != _persistedPageTurnDebounceMs)
        {
            bool debounceSaved = await _main.SavePageTurnDebounceImmediatelyAsync(debounceMs);
            if (!debounceSaved)
            {
                LastError = UiText.Get("CannotSaveDisplaySettings");
                SaveState = SettingsSaveState.Failed;
                Status = UiText.Get("SaveFailedLabel");
                Raise(nameof(IsDirty));
                Raise(nameof(CanSave));
                return;
            }

            _persistedPageTurnDebounceMs = debounceMs;
        }

        UpdateDirtyState();
        LastError = null;
        SaveState = IsDirty ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
        ValidationState = SettingsValidationState.Valid;
        Status = IsDirty ? UiText.Get("SavedNewChangesPending") : UiText.Get("Saved");
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
        if (languageChanged && SelectedLanguage.Id == language)
        {
            LanguageSaved?.Invoke(language);
        }
    }

    public override Task DiscardAsync()
    {
        SyncFromPersisted();
        ThemePaletteApplier.Apply(_persistedPaletteId, _persistedThemeMode);
        SaveState = SettingsSaveState.Clean;
        Status = "";
        return Task.CompletedTask;
    }

    private void SyncFromPersisted()
    {
        _isSyncing = true;
        try
        {
            UiPreferences ui = _main.DeviceSettingsOwner.PresentedUiPreferences;
            _persistedPaletteId = UiColorPalettes.ResolveId(ui.PaletteId);
            SelectedPalette = Palettes.First(option => option.PaletteId == _persistedPaletteId);
            _persistedThemeMode = UiPreferences.NormalizeThemeMode(ui.ThemeMode);
            _persistedLanguage = UiPreferences.NormalizeLanguage(ui.Language);
            SelectedLanguage = AvailableLanguages.First(option => option.Id == _persistedLanguage);
            SelectedThemeMode = ThemeModes.FirstOrDefault(option => option.Mode == _persistedThemeMode) ??
                                ThemeModes[0];
            _persistedFontFamily = NormalizeFontFamily(ui.ReadingFontFamily);
            SelectedReadingFontFamily = _persistedFontFamily;
            _persistedFontSize = ClampReadingFontSize(ui.ReadingFontSize);
            ReadingFontSize = _persistedFontSize;
            _persistedCompareMode = UiPreferences.NormalizeReadingCompareMode(ui.ReadingCompareMode);
            SelectedReadingCompareMode = CompareModeToLabel(_persistedCompareMode);
            _persistedPageTurnDebounceMs = UiPreferences.NormalizePageTurnDebounceMs(ui.PageTurnDebounceMs);
            PageTurnDebounceMs = _persistedPageTurnDebounceMs;
            _isDirty = false;
            Raise(nameof(SelectedPalette));
            Raise(nameof(SelectedThemeMode));
            Raise(nameof(SelectedReadingFontFamily));
            Raise(nameof(ReadingFontSize));
            Raise(nameof(SelectedReadingCompareMode));
            Raise(nameof(PageTurnDebounceMs));
            Raise(nameof(IsDirty));
            Raise(nameof(CanSave));
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void UpdateDirtyState()
    {
        bool paletteDirty = SelectedPalette.PaletteId != _persistedPaletteId;
        bool modeDirty = SelectedThemeMode.Mode != _persistedThemeMode;
        bool fontDirty =
            !string.Equals(SelectedReadingFontFamily, _persistedFontFamily, StringComparison.Ordinal);
        bool sizeDirty = ReadingFontSize != _persistedFontSize;
        bool compareModeDirty = LabelToCompareMode(SelectedReadingCompareMode) != _persistedCompareMode;
        bool debounceDirty = PageTurnDebounceMs != _persistedPageTurnDebounceMs;
        _isDirty = paletteDirty || modeDirty || SelectedLanguage.Id != _persistedLanguage ||
                   fontDirty || sizeDirty || compareModeDirty || debounceDirty;
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    private static string CompareModeToLabel(string compareMode)
    {
        return compareMode == UiPreferences.ReadingCompareModeStacked
            ? CompareModeStackedLabel
            : CompareModeSideBySideLabel;
    }

    private static string LabelToCompareMode(string? label)
    {
        return label == CompareModeStackedLabel
            ? UiPreferences.ReadingCompareModeStacked
            : UiPreferences.ReadingCompareModeSideBySide;
    }

    private void MarkDirty(string message)
    {
        SaveState = SettingsSaveState.Dirty;
        Status = message;
    }

    private static IReadOnlyList<string> BuildReadingFontFamilies()
    {
        List<string> names = [SystemDefaultFontLabel];
        try
        {
            List<string> systemFonts = FontManager.Current.SystemFonts
                .Select(static font => font.Name)
                .Where(static name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static name => name, StringComparer.Ordinal)
                .ToList();
            names.AddRange(systemFonts);
        }
        catch (InvalidOperationException)
        {
        }

        return names.AsReadOnly();
    }

    private static double ClampReadingFontSize(double value)
    {
        return Math.Clamp(value, MinReadingFontSize, MaxReadingFontSize);
    }

    private static string NormalizeFontFamily(string? value)
    {
        return (value ?? string.Empty).Trim();
    }
}

public sealed class PaletteOption
{
    public PaletteOption(UiColorPalette palette)
    {
        PaletteId = palette.Id;
        DisplayName = palette.DisplayName;
        AccentBrush = BrushOf(palette, "PrimaryContainerColor");
        SurfaceBrush = BrushOf(palette, "SurfaceColor");
        TextBrush = BrushOf(palette, "OnSurfaceColor");
        TertiaryBrush = BrushOf(palette, "TertiaryColor");
    }

    public string PaletteId { get; }
    public string DisplayName { get; }
    public IBrush AccentBrush { get; }
    public IBrush SurfaceBrush { get; }
    public IBrush TextBrush { get; }
    public IBrush TertiaryBrush { get; }

    private static IBrush BrushOf(UiColorPalette palette, string colorKey)
    {
        return new SolidColorBrush(Color.Parse(palette.Colors[colorKey]));
    }
}

public sealed record ThemeModeOption(string Mode, string DisplayName);

public sealed record UiLanguageOption(string Id, string DisplayName);
