using Patchouli.UI.Themes;

namespace Patchouli.UI;

public sealed record ProviderCredentialAppSettings(
    string CredentialId,
    string ProviderId,
    string DisplayName,
    string SecretValue,
    string Status,
    string CreatedAt,
    string UpdatedAt);

public sealed record CredentialsAppSettings(IReadOnlyList<ProviderCredentialAppSettings> Providers)
{
    public static CredentialsAppSettings Default()
    {
        return new CredentialsAppSettings([]);
    }
}

public sealed record UiPreferences(
    Dictionary<string, bool> LibraryGridVisibleColumns,
    Dictionary<string, double> LibraryGridColumnWidths,
    Dictionary<string, int> LibraryGridColumnOrder,
    bool ShowLibraryLeftSidebar = true,
    bool ShowLibraryRightSidebar = true,
    string PaletteId = UiColorPalettes.DefaultPaletteId,
    string ReadingFontFamily = "",
    double ReadingFontSize = 14,
    string LibraryGridSortColumn = "",
    bool LibraryGridSortDescending = false,
    string ReadingCompareMode = UiPreferences.ReadingCompareModeSideBySide,
    string ThemeMode = UiPreferences.ThemeModeSystem,
    Dictionary<string, string>? SearchPageModes = null,
    bool ParseVirtualLinksInSearchBar = true,
    bool ExpandFullTextSearchResults = true,
    bool ActivateWindowOnProtocolOpen = true,
    int PageTurnDebounceMs = UiPreferences.DefaultPageTurnDebounceMs,
    string Language = UiPreferences.SystemLanguage)
{
    public const string SystemLanguage = "system";
    public const string Chinese = "zh-CN";
    public const string English = "en";

    public static string NormalizeLanguage(string? language)
    {
        if (string.Equals(language, English, StringComparison.OrdinalIgnoreCase) ||
            language?.StartsWith("en-", StringComparison.OrdinalIgnoreCase) == true)
        {
            return English;
        }

        if (string.Equals(language, "zh", StringComparison.OrdinalIgnoreCase) ||
            language?.StartsWith("zh-", StringComparison.OrdinalIgnoreCase) == true)
        {
            return Chinese;
        }

        return SystemLanguage;
    }

    public const double DefaultReadingFontSize = 14;
    public const int DefaultPageTurnDebounceMs = 80;
    public const int MinPageTurnDebounceMs = 0;
    public const int MaxPageTurnDebounceMs = 1000;

    public const string ThemeModeSystem = "system";
    public const string ThemeModeLight = "light";
    public const string ThemeModeDark = "dark";

    public const string ReadingCompareModeSideBySide = "side_by_side";
    public const string ReadingCompareModeStacked = "stacked";

    public static string NormalizeReadingCompareMode(string? value)
    {
        return string.Equals(value, ReadingCompareModeStacked, StringComparison.Ordinal)
            ? ReadingCompareModeStacked
            : ReadingCompareModeSideBySide;
    }

    public static string NormalizeThemeMode(string? value)
    {
        if (string.Equals(value, ThemeModeLight, StringComparison.OrdinalIgnoreCase))
        {
            return ThemeModeLight;
        }

        if (string.Equals(value, ThemeModeDark, StringComparison.OrdinalIgnoreCase))
        {
            return ThemeModeDark;
        }

        return ThemeModeSystem;
    }

    public static int NormalizePageTurnDebounceMs(int value)
    {
        return Math.Clamp(value, MinPageTurnDebounceMs, MaxPageTurnDebounceMs);
    }

    public static UiPreferences Default()
    {
        return new UiPreferences(new Dictionary<string, bool>(), new Dictionary<string, double>(),
            new Dictionary<string, int>(),
            true, true);
    }
}

public sealed record MetadataSourcePreference(string SourceId, bool Enabled);

public sealed record MetadataLookupAppSettings(IReadOnlyList<MetadataSourcePreference> Sources)
{
    public static MetadataLookupAppSettings Default()
    {
        return new MetadataLookupAppSettings(
        [
            new MetadataSourcePreference("calis", true),
            new MetadataSourcePreference("nlc", true),
            new MetadataSourcePreference("ndl", true),
            new MetadataSourcePreference("cinii", true),
            new MetadataSourcePreference("library-of-congress", true),
            new MetadataSourcePreference("dnb", true),
            new MetadataSourcePreference("bnf", true),
            new MetadataSourcePreference("pmc-id-converter", true),
            new MetadataSourcePreference("pubmed", true),
            new MetadataSourcePreference("arxiv", true),
            new MetadataSourcePreference("open-library", true),
            new MetadataSourcePreference("datacite", true),
            new MetadataSourcePreference("crossref", true),
            new MetadataSourcePreference("openalex", true),
            new MetadataSourcePreference("semantic-scholar", true),
            new MetadataSourcePreference("google-books", false)
        ]);
    }

    public static MetadataLookupAppSettings MergeWithDefaults(IEnumerable<MetadataSourcePreference>? saved)
    {
        List<MetadataSourcePreference> merged = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (MetadataSourcePreference source in saved ?? [])
        {
            string? id = source.SourceId?.Trim();
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
            {
                merged.Add(new MetadataSourcePreference(id, source.Enabled));
            }
        }

        foreach (MetadataSourcePreference source in Default().Sources)
        {
            if (seen.Add(source.SourceId))
            {
                merged.Add(source);
            }
        }

        return new MetadataLookupAppSettings(merged);
    }
}

public sealed record FileScanningAppSettings(IReadOnlyList<string> ExclusionPatterns)
{
    public static FileScanningAppSettings Default()
    {
        return new FileScanningAppSettings(
        [
            @"(^|/)bin(/|$)", @"(^|/)obj(/|$)", @"(^|/)node_modules(/|$)", @"(^|/)\.git(/|$)",
            @"(^|/)\.svn(/|$)", @"(^|/)\.hg(/|$)", @"(^|/)\.vs(/|$)"
        ]);
    }
}

public sealed record CitationInteropAppSettings(bool Enabled, int Port)
{
    public const int DefaultPort = 23119;

    public static CitationInteropAppSettings Default()
    {
        return new CitationInteropAppSettings(false, DefaultPort);
    }

    public static int NormalizePort(int port)
    {
        return port is >= 1 and <= 65535 ? port : DefaultPort;
    }

    public string Endpoint => $"http://127.0.0.1:{NormalizePort(Port)}";

    public bool ZoteroConnectorEnabled { get; init; }

    public bool ListenerRequired => Enabled || ZoteroConnectorEnabled;
}

public sealed record SettingsSaveResult(
    bool IsSuccess,
    string? ErrorCode,
    string? ErrorMessage,
    string PathCategory,
    bool CanRetry)
{
    public static SettingsSaveResult Success { get; } = new(true, null, null, "user_settings", false);
}

public sealed record SettingsLoadFailure(
    string ErrorCode,
    string ErrorMessage,
    string PathCategory);

public sealed record SettingsDiagnostic(string Code, string Message, string PathCategory);

public sealed record SettingsLoadResult<T>(T Settings, IReadOnlyList<SettingsDiagnostic> Diagnostics)
{
    public bool IsSuccess => Diagnostics.Count == 0;
}
