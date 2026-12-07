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

/// <summary>「外观与显示」section: selects the UI color palette, the reading-mode font family
/// and size, and the reading-mode compare layout (side-by-side or translation below the source
/// paragraph). Once the settings page is open, edits persist automatically through the debounced
/// auto-save pipeline, like the other editable sections.</summary>
public sealed partial class AppearanceSettingsViewModel : SettingsSectionViewModelBase
{
    private const string SystemDefaultFontLabel = "系统默认";
    private const string CompareModeSideBySideLabel = "并排对照";
    private const string CompareModeStackedLabel = "段落下方";
    private const double MinReadingFontSize = 10;
    private const double MaxReadingFontSize = 28;

    private readonly MainWindowViewModel _main;
    private string _persistedPaletteId;
    private string _persistedThemeMode;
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
        new(UiPreferences.ThemeModeSystem, "跟随系统"),
        new(UiPreferences.ThemeModeLight, "浅色"),
        new(UiPreferences.ThemeModeDark, "深色")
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
        MarkDirty("有未保存的更改");
    }

    partial void OnSelectedThemeModeChanged(ThemeModeOption value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        ThemePaletteApplier.Apply(SelectedPalette?.PaletteId, value.Mode);
        UpdateDirtyState();
        MarkDirty("有未保存的更改");
    }

    /// <summary>Selectable display labels for the reading font family. The first entry is the
    /// localized 「系统默认」 placeholder whose persisted value is the empty string; the rest are
    /// the host's system font family names, de-duplicated and sorted. The list is built lazily on
    /// first access so that constructing the section never touches the Avalonia font manager.</summary>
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

    /// <summary>The persisted font family name for reading mode. An empty string means the system
    /// default font; any other value is a concrete family name.</summary>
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
        MarkDirty("有未保存的更改");
    }

    /// <summary>The reading-mode font size, clamped to the supported [10, 28] range.</summary>
    [ObservableProperty]
    public partial double ReadingFontSize { get; set; }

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
        MarkDirty("有未保存的更改");
    }

    /// <summary>Display labels for the reading compare layout picker, paired by
    /// <see cref="LabelToCompareMode"/> with the persisted ids.</summary>
    [ExcludeFromDerivedGeneration]
    public IReadOnlyList<string> ReadingCompareModes { get; } =
        [CompareModeSideBySideLabel, CompareModeStackedLabel];

    /// <summary>Selected compare layout label for whole-book reading: 并排对照 keeps source and
    /// translation side by side; 段落下方 draws the translation beneath its source paragraph
    /// (immersive-translate style).</summary>
    [ObservableProperty]
    public partial string SelectedReadingCompareMode { get; set; } = CompareModeSideBySideLabel;

    partial void OnSelectedReadingCompareModeChanged(string value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        UpdateDirtyState();
        MarkDirty("有未保存的更改");
    }

    /// <summary>PDF page-turn debounce threshold in milliseconds (0 disables debouncing).</summary>
    [ObservableProperty]
    public partial int PageTurnDebounceMs { get; set; } = UiPreferences.DefaultPageTurnDebounceMs;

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
        MarkDirty("有未保存的更改");
    }

    public override bool SupportsEditing => true;

    [ExcludeFromDerivedGeneration] public override bool IsDirty => _isDirty;

    [ExcludeFromDerivedGeneration] public override bool CanSave => _isDirty && !IsSaving;

    public override Task LoadAsync(CancellationToken cancellationToken = default)
    {
        // Unsaved drafts stay in memory when switching sections; only clean sections re-sync.
        if (!IsDirty)
        {
            SyncFromPersisted();
        }

        return Task.CompletedTask;
    }

    public override async Task SaveAsync()
    {
        SaveState = SettingsSaveState.Saving;
        Status = "正在保存...";

        string paletteId = SelectedPalette.PaletteId;
        string themeMode = SelectedThemeMode.Mode;
        string fontFamily = SelectedReadingFontFamily;
        double fontSize = ReadingFontSize;
        string compareMode = LabelToCompareMode(SelectedReadingCompareMode);
        int debounceMs = UiPreferences.NormalizePageTurnDebounceMs(PageTurnDebounceMs);

        bool paletteChanged = paletteId != _persistedPaletteId;
        bool modeChanged = themeMode != _persistedThemeMode;
        if (paletteChanged || modeChanged)
        {
            bool themeSaved = await _main.SaveAppearanceThemeAsync(paletteId, themeMode);
            if (!themeSaved)
            {
                LastError = "无法保存外观设置。";
                SaveState = SettingsSaveState.Failed;
                Status = "保存失败";
                Raise(nameof(IsDirty));
                Raise(nameof(CanSave));
                return;
            }

            _persistedPaletteId = paletteId;
            _persistedThemeMode = themeMode;
        }

        bool fontChanged = !string.Equals(fontFamily, _persistedFontFamily, StringComparison.Ordinal)
                           || fontSize != _persistedFontSize;
        if (fontChanged)
        {
            bool fontSaved = await _main.SaveReadingFontImmediatelyAsync(fontFamily, fontSize);
            if (!fontSaved)
            {
                LastError = "无法保存外观设置。";
                SaveState = SettingsSaveState.Failed;
                Status = "保存失败";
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
                LastError = "无法保存外观设置。";
                SaveState = SettingsSaveState.Failed;
                Status = "保存失败";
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
                LastError = "无法保存外观设置。";
                SaveState = SettingsSaveState.Failed;
                Status = "保存失败";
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
        Status = IsDirty ? "已保存，仍有新的更改" : "已保存";
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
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
        _isDirty = paletteDirty || modeDirty || fontDirty || sizeDirty || compareModeDirty || debounceDirty;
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
            // Headless or uninitialized platforms expose no font manager; the system-default
            // entry stays as the only choice until the UI host initializes Avalonia.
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

/// <summary>A selectable palette with swatch brushes for the picker and its preview.</summary>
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

/// <summary>Selectable option for the application appearance theme mode (system, light, dark).</summary>
public sealed record ThemeModeOption(string Mode, string DisplayName);
