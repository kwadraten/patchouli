using System;
using System.Collections.Generic;
using System.Linq;

namespace Patchouli.UI.ViewModels.Settings;

public sealed record SettingsSearchEntry(
    string SectionId,
    string CardAnchorId,
    string Category,
    string Page,
    string Title,
    IReadOnlyList<string> Keywords)
{
    public string DisplayPath => $"{Category} › {Page} › {Title}";

    public string SearchText => string.Join(' ', new[] { Title, DisplayPath }.Concat(Keywords));
}

public static class SettingsSearchIndex
{
    public static IReadOnlyList<SettingsSearchEntry> Entries =>
    [
        new("appearance", "appearance_language", UiText.Get("Display"), UiText.Get("ThemeAndReading"),
            UiText.Get("InterfaceLanguage"),
            [
                UiText.Get("UseSystemSetting"), UiText.Get("Chinese"), UiText.Get("EnglishKeyword"), "language",
                "English", "i18n"
            ]),
        new("appearance", "appearance_theme", UiText.Get("Display"), UiText.Get("ThemeAndReading"),
            UiText.Get("ThemeAndColors"),
            [
                UiText.Get("Theme"), UiText.Get("Appearance"), UiText.Get("LightAndDark"), UiText.Get("Palette"),
                UiText.Get("Colors"), "theme", "palette"
            ]),
        new("appearance", "appearance_reading", UiText.Get("Display"), UiText.Get("ThemeAndReading"),
            UiText.Get("Reading"),
            [
                UiText.Get("Reading"), UiText.Get("Font"), UiText.Get("FontSize"), UiText.Get("ParallelTranslation"),
                UiText.Get("PageTurn"), UiText.Get("Debounce"), "debounce"
            ]),

        new("startup", "startup_database", UiText.Get("Behavior"), UiText.Get("Startup"), UiText.Get("Startup"),
        [
            UiText.Get("Startup"), UiText.Get("Remember"), UiText.Get("Last"), UiText.Get("Database"), "database",
            "remember"
        ]),
        new("system_integration", "system_protocol", UiText.Get("Behavior"), UiText.Get("LinksAndSystem"),
            UiText.Get("PatchouliProtocol"),
            [UiText.Get("Protocol"), UiText.Get("Register"), "patchouli", UiText.Get("Link"), "uri", "protocol"]),
        new("system_integration", "system_activation", UiText.Get("Behavior"), UiText.Get("LinksAndSystem"),
            UiText.Get("WindowActivation"),
            [
                UiText.Get("Foreground"), UiText.Get("Activate"), UiText.Get("Window"), UiText.Get("Minimize"),
                UiText.Get("Tray"), "activate", "window"
            ]),
        new("system_integration", "system_cli", UiText.Get("Behavior"), UiText.Get("LinksAndSystem"),
            UiText.Get("CommandLineTools"),
            [UiText.Get("CommandLine"), "cli", "path", "patchouli-cli"]),
        new("system_integration", "system_proxy", UiText.Get("Behavior"), UiText.Get("LinksAndSystem"),
            UiText.Get("NetworkProxy"),
            [UiText.Get("Proxy"), "proxy", UiText.Get("Port"), UiText.Get("Exclude"), "bypass", "socks5"]),
        new("update", "update_check", UiText.Get("Behavior"), UiText.Get("Update"), UiText.Get("AutomaticUpdates"),
            [UiText.Get("Update"), UiText.Get("Check"), UiText.Get("Version"), "update"]),

        new("library", "library_roots", UiText.Get("Library"), UiText.Get("FilesAndScanning"),
            UiText.Get("FileSearchDirectories"),
            [
                UiText.Get("File"), UiText.Get("SearchDirectory"), UiText.Get("Scan"), UiText.Get("SourceFile"),
                UiText.Get("PathLabel")
            ]),
        new("library", "library_exclusions", UiText.Get("Library"), UiText.Get("FilesAndScanning"),
            UiText.Get("Exclusions"),
            [UiText.Get("Exclude"), UiText.Get("Rules"), UiText.Get("Regex"), "exclude"]),
        new("library", "library_paths", UiText.Get("Library"), UiText.Get("FilesAndScanning"), UiText.Get("Paths"),
            [UiText.Get("PathLabel"), UiText.Get("Database"), UiText.Get("SyncRootKeyword")]),

        new("import", "import_threshold", UiText.Get("Data"), UiText.Get("Import"),
            UiText.Get("BookImportFailureThreshold"),
            [UiText.Get("Import"), UiText.Get("FailedPages"), UiText.Get("Threshold"), "import"]),
        new("import", "import_behavior", UiText.Get("Data"), UiText.Get("Import"), UiText.Get("FileHandling"),
            [UiText.Get("Import"), UiText.Get("File"), UiText.Get("DragAndDrop"), "mcp add", UiText.Get("Move")]),
        new("local_files", "local_renders", UiText.Get("Data"), UiText.Get("LocalStorage"),
            UiText.Get("PageRenderCache"),
            [
                UiText.Get("Thumbnails"), UiText.Get("Cache"), UiText.Get("Rendering"), "render", UiText.Get("CleanUp"),
                "png"
            ]),
        new("local_files", "local_managed", UiText.Get("Data"), UiText.Get("LocalStorage"),
            UiText.Get("ManagedLocations"),
            [
                UiText.Get("Model"), UiText.Get("ExtensionsLabel"), UiText.Get("Plugins"), UiText.Get("File"),
                UiText.Get("Download"), UiText.Get("Storage")
            ]),

        new("ocr_presets", "ocr_presets", UiText.Get("DocumentProcessing"), UiText.Get("OCRPresets"),
            UiText.Get("OCRPresets"),
            ["ocr", UiText.Get("Preset"), UiText.Get("Parallel"), UiText.Get("Engine")]),
        new("ocr_components", "ocr_components_layout", UiText.Get("DocumentProcessing"), UiText.Get("OCRComponents"),
            UiText.Get("OCRComponents"),
            [
                "ocr", UiText.Get("Layout"), UiText.Get("Recognition"), UiText.Get("Engine"), UiText.Get("TextLayer"),
                UiText.Get("Components")
            ]),
        new("translation", "translation_defaults", UiText.Get("DocumentProcessing"), UiText.Get("Translation"),
            UiText.Get("DocumentTranslation"),
            [UiText.Get("Translation"), UiText.Get("Language"), UiText.Get("Engine"), "translation"]),
        new("metadata", "metadata_sources", UiText.Get("DocumentProcessing"), UiText.Get("MetadataSources"),
            UiText.Get("SourcePriority"),
            [UiText.Get("Metadata"), UiText.Get("Source"), UiText.Get("Priority"), "metadata"]),

        new("llm", "llm_default", UiText.Get("AIIntegrationLabel"), UiText.Get("ModelConnections"),
            UiText.Get("DefaultModel"),
            [UiText.Get("Model"), UiText.Get("Provider"), "api key", "base url", "llm", "provider"]),
        new("agents", "agents_integration", UiText.Get("AIIntegrationLabel"), "Agent", UiText.Get("AgentIntegration"),
            ["agent", UiText.Get("Integration"), UiText.Get("PathLabel"), "skill", UiText.Get("Terminal")]),
        new("mcp", "mcp_service", UiText.Get("AIIntegrationLabel"), UiText.Get("MCPService"),
            UiText.Get("ServiceStatus"),
            [
                "mcp", UiText.Get("Port"), "token", "cors", UiText.Get("External"), UiText.Get("Access"),
                UiText.Get("Listen")
            ]),
        new("permissions", "permissions_matrix", UiText.Get("AIIntegrationLabel"), UiText.Get("AccessPermissions"),
            UiText.Get("ResourcePermissions"),
            [
                UiText.Get("Permissions"), UiText.Get("Access"), UiText.Get("Resources"), "vfs",
                UiText.Get("LibraryKeyword"), UiText.Get("Visible"), "permission"
            ]),

        new("search_rewrite", "search_rewrite", UiText.Get("Search"), UiText.Get("SearchRewriting"),
            UiText.Get("RewriteRules"),
            [UiText.Get("Search"), UiText.Get("Rewrite"), UiText.Get("Rules"), "opencc"]),
        new("search_awareness", "search_awareness", UiText.Get("Search"), UiText.Get("PageAwareness"),
            UiText.Get("PageAwareness"),
            [
                UiText.Get("PageLabel"), UiText.Get("Awareness"), UiText.Get("Default"), UiText.Get("Mode"),
                UiText.Get("SearchBox")
            ]),
        new("search_awareness", "search_awareness_results", UiText.Get("Search"), UiText.Get("PageAwareness"),
            UiText.Get("FullTextSearchResults"),
            [UiText.Get("FullTextResults"), UiText.Get("ExpandMatchesByDefault"), UiText.Get("CollapseAll")]),
        new("search_links", "search_links", UiText.Get("Search"), UiText.Get("LinkResolution"),
            UiText.Get("LinkResolution"),
            [UiText.Get("Link"), UiText.Get("Virtual"), "patchouli", UiText.Get("SearchBar"), UiText.Get("Parse")]),

        new("csl_localization", "csl_localization", UiText.Get("Citations"), UiText.Get("Localization"),
            UiText.Get("DefaultLocale"),
            [UiText.Get("Item"), UiText.Get("Localization"), UiText.Get("Language"), "csl"]),
        new("csl_installed", "csl_installed", UiText.Get("Citations"), UiText.Get("InstalledStyles"),
            UiText.Get("InstalledStyles"),
            ["csl", UiText.Get("StylesKeyword"), UiText.Get("Default"), UiText.Get("Citations")]),
        new("csl_online", "csl_online", UiText.Get("Citations"), UiText.Get("OnlineStyles"), UiText.Get("OnlineStyles"),
            [UiText.Get("Online"), UiText.Get("StylesKeyword"), UiText.Get("Download"), UiText.Get("Search"), "csl"]),
        new("csl_cayw", "csl_cayw", UiText.Get("Citations"), UiText.Get("ZoteroCompatibility"),
            UiText.Get("ServiceStatus"),
            [
                "csl", "cayw", "Cite As You Write", UiText.Get("Citations"), UiText.Get("Service"), UiText.Get("Port"),
                "zotero"
            ]),
        new("translators", "translators", UiText.Get("Citations"), UiText.Get("ThirdPartyTranslators"),
            "translators_CN", ["第三方转换器", "Zotero Connector", "CNKI", "Wanfang", "知网", "万方", "茉莉花"]),

        new("sync", "sync_binding", UiText.Get("Sync"), UiText.Get("Sync"), UiText.Get("DeviceSyncSettings"),
            [UiText.Get("Sync"), UiText.Get("Device"), UiText.Get("RootFolder"), "sync"]),
        new("sync", "sync_scope", UiText.Get("Sync"), UiText.Get("Sync"), UiText.Get("SyncScope"),
            [UiText.Get("Sync"), UiText.Get("ScopeLabel"), UiText.Get("Setting"), UiText.Get("Snapshot")])
    ];

    public static IReadOnlyList<SettingsSearchEntry> Search(
        SettingsViewModel settings,
        string query,
        int limit = 8)
    {
        string normalized = Normalize(query);
        if (normalized.Length == 0)
        {
            return [];
        }

        return Entries
            .Concat(DynamicEntries(settings))
            .Select(entry => (Entry: entry, Score: Score(entry, normalized)))
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Entry.DisplayPath, StringComparer.CurrentCulture)
            .Take(limit)
            .Select(candidate => candidate.Entry)
            .ToArray();
    }

    private static IEnumerable<SettingsSearchEntry> DynamicEntries(SettingsViewModel settings)
    {
        foreach (OcrComponentRowViewModel component in settings.LayoutModelCatalog.Components)
        {
            yield return ExtensionEntry("ocr_components", "ocr_components_layout", UiText.Get("DocumentProcessing"),
                UiText.Get("OCRComponents"),
                component.Name, component.Summary);
        }

        foreach (OcrComponentRowViewModel component in settings.OcrEngineCatalog.Components)
        {
            yield return ExtensionEntry("ocr_components", "ocr_components_engines", UiText.Get("DocumentProcessing"),
                UiText.Get("OCRComponents"),
                component.Name, component.Summary);
        }

        foreach (OcrComponentRowViewModel component in settings.OcrTextLayerCatalog.Components)
        {
            yield return ExtensionEntry("ocr_components", "ocr_components_textlayer", UiText.Get("DocumentProcessing"),
                UiText.Get("OCRComponents"),
                component.Name, component.Summary);
        }

        foreach (ExtensionListItem extension in settings.LlmSettings.TranslationEngineOptions)
        {
            yield return ExtensionEntry("translation", "translation_defaults", UiText.Get("DocumentProcessing"),
                UiText.Get("Translation"),
                extension.Name, extension.Summary);
        }

        foreach (MetadataSourceSettingsRowViewModel source in settings.MetadataLookupSettings.Sources)
        {
            yield return ExtensionEntry("metadata", "metadata_sources", UiText.Get("DocumentProcessing"),
                UiText.Get("MetadataSources"),
                source.Name, source.Description);
        }
    }

    private static SettingsSearchEntry ExtensionEntry(
        string sectionId,
        string anchorId,
        string category,
        string page,
        string name,
        string description)
    {
        string[] keywords = description
            .Split([' ', '\r', '\n', '，', '。', ',', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Take(6)
            .ToArray();
        return new SettingsSearchEntry(sectionId, anchorId, category, page, name, keywords);
    }

    private static int Score(SettingsSearchEntry entry, string normalizedQuery)
    {
        string title = Normalize(entry.Title);
        if (title.Equals(normalizedQuery, StringComparison.Ordinal))
        {
            return 100;
        }

        if (title.StartsWith(normalizedQuery, StringComparison.Ordinal))
        {
            return 80;
        }

        if (title.Contains(normalizedQuery, StringComparison.Ordinal))
        {
            return 60;
        }

        int best = 0;
        foreach (string keyword in entry.Keywords)
        {
            string normalizedKeyword = Normalize(keyword);
            if (normalizedKeyword.Equals(normalizedQuery, StringComparison.Ordinal))
            {
                best = Math.Max(best, 50);
            }
            else if (normalizedKeyword.Contains(normalizedQuery, StringComparison.Ordinal))
            {
                best = Math.Max(best, 30);
            }
        }

        if (best == 0 && Normalize(entry.DisplayPath).Contains(normalizedQuery, StringComparison.Ordinal))
        {
            best = 20;
        }

        return best;
    }

    private static string Normalize(string value)
    {
        return value.Trim().ToLowerInvariant();
    }
}
