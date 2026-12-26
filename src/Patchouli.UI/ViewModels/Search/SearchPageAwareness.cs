using System;
using System.Collections.Generic;
using System.Linq;

namespace Patchouli.UI.ViewModels;

public static class SearchPageAwareness
{
    public const string BibliographicValue = "bibliographic";
    public const string FullTextValue = "full_text";
    public const string DocumentFullTextValue = "document_full_text";
    public const string SettingsValue = "settings";

    public static IReadOnlyList<WorkspaceTabKind> Kinds { get; } =
        Enum.GetValues<WorkspaceTabKind>();

    public static IReadOnlyList<SearchModeOption> ModeOptions { get; } =
    [
        new(SearchMode.Bibliographic, UiText.Get("MetadataSearch"), UiText.Get("SearchLibraryItemMetadata")),
        new(SearchMode.FullText, UiText.Get("LibraryWideFullTextSearch"), UiText.Get("SearchTheEntireLibrarySOCRFull")),
        new(SearchMode.DocumentFullText, UiText.Get("BookFullTextSearch"),
            UiText.Get("SearchOCRTextInTheCurrentDocument")),
        new(SearchMode.Settings, UiText.Get("Settings"), UiText.Get("FindSettings"))
    ];

    public static IReadOnlyList<SearchModeOption> UnscopedModeOptions { get; } = ModeOptions.Take(2).ToArray();

    public static IReadOnlyList<SearchModeOption> ModeOptionsFor(WorkspaceTabKind kind)
    {
        return kind switch
        {
            WorkspaceTabKind.PdfWorkspace or WorkspaceTabKind.ItemEditor => ModeOptions.Take(3).ToArray(),
            WorkspaceTabKind.Settings => [ModeOptions[0], ModeOptions[1], ModeOptions[3]],
            _ => UnscopedModeOptions
        };
    }

    public static SearchMode DefaultMode(WorkspaceTabKind kind)
    {
        return kind switch
        {
            WorkspaceTabKind.Library => SearchMode.Bibliographic,
            WorkspaceTabKind.PdfWorkspace or WorkspaceTabKind.ItemEditor => SearchMode.DocumentFullText,
            WorkspaceTabKind.Settings => SearchMode.Settings,
            _ => SearchMode.FullText
        };
    }

    public static SearchMode GetMode(UiPreferences preferences, WorkspaceTabKind kind)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        if (preferences.SearchPageModes is { } modes &&
            modes.TryGetValue(kind.ToString(), out string? persisted) &&
            TryParseMode(persisted, out SearchMode mode))
        {
            if (mode == SearchMode.DocumentFullText &&
                kind is not (WorkspaceTabKind.PdfWorkspace or WorkspaceTabKind.ItemEditor))
            {
                return DefaultMode(kind);
            }

            if (mode == SearchMode.Settings && kind != WorkspaceTabKind.Settings)
            {
                return DefaultMode(kind);
            }

            return mode;
        }

        return DefaultMode(kind);
    }

    public static SearchModeOption GetModeOption(UiPreferences preferences, WorkspaceTabKind kind)
    {
        SearchMode mode = GetMode(preferences, kind);
        return ModeOptions.First(option => option.Mode == mode);
    }

    public static string ToPersistedValue(SearchMode mode)
    {
        return mode switch
        {
            SearchMode.Bibliographic => BibliographicValue,
            SearchMode.FullText => FullTextValue,
            SearchMode.DocumentFullText => DocumentFullTextValue,
            SearchMode.Settings => SettingsValue,
            _ => FullTextValue
        };
    }

    public static bool TryParseMode(string? persisted, out SearchMode mode)
    {
        switch (persisted)
        {
            case BibliographicValue:
                mode = SearchMode.Bibliographic;
                return true;
            case FullTextValue:
                mode = SearchMode.FullText;
                return true;
            case DocumentFullTextValue:
                mode = SearchMode.DocumentFullText;
                return true;
            case SettingsValue:
                mode = SearchMode.Settings;
                return true;
            default:
                mode = SearchMode.FullText;
                return false;
        }
    }

    public static string GetKindLabel(WorkspaceTabKind kind)
    {
        return kind switch
        {
            WorkspaceTabKind.Library => UiText.Get("Library"),
            WorkspaceTabKind.PdfWorkspace => UiText.Get("PDFWorkspace"),
            WorkspaceTabKind.Settings => UiText.Get("Settings"),
            WorkspaceTabKind.SyncCenter => UiText.Get("SyncCenter"),
            WorkspaceTabKind.SearchResults => UiText.Get("FullTextResults"),
            WorkspaceTabKind.OcrQueue => UiText.Get("TaskQueue"),
            WorkspaceTabKind.ItemEditor => UiText.Get("ItemEditorTitle"),
            WorkspaceTabKind.About => UiText.Get("About"),
            WorkspaceTabKind.Changelog => UiText.Get("Changelog"),
            WorkspaceTabKind.Agent => UiText.Get("AgentIntegration"),
            WorkspaceTabKind.PluginView => UiText.Get("PluginView"),
            WorkspaceTabKind.ExtensionManager => UiText.Get("ManagePluginsAndExtensions"),
            _ => kind.ToString()
        };
    }
}
