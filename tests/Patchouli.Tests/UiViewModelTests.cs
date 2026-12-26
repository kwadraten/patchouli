using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO.Compression;
using System.Net.Sockets;
using System.Reflection;
using System.Reactive.Concurrency;
using System.Text;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Reactive.Testing;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Credentials;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Import;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Settings;
using Patchouli.Host.Watching;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Core.Update;
using Patchouli.Infrastructure.Ocr;
using Patchouli.Infrastructure.Ocr.MinerU;
using Patchouli.Infrastructure.Bibliography.Biblatex;
using Patchouli.Infrastructure.Search;
using Patchouli.Mcp;
using Patchouli.Ocr;
using Patchouli.Ocr.MinerU;
using Patchouli.UI;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Csl;
using Patchouli.UI.ViewModels.Core;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.UI.ViewModels.Editor;
using Patchouli.UI.ViewModels.Settings;
using Patchouli.UseCases.Ocr;
using Patchouli.Host.Composition;

namespace Patchouli.Tests;

// R13 shared session registration: every Dispatch case still creates and closes its own windows,
// view models, settings files and databases. Shared state touched by this class — the per-dispatch
// Application (fresh instance each dispatch), Dispatcher.UIThread helpers and workspace event
// subscriptions — is either scoped to one dispatch or cleaned up inside it; the session itself is
// owned by the collection fixture and is never disposed here.
//
// R14 shared-state audit (collection-boundary evidence; no case moved):
// - Synchronous (non-Dispatch) cases construct MainWindowViewModel on the xunit worker thread.
//   The VM ctor calls ThemePaletteApplier.Apply unconditionally (MainWindowViewModel.cs), which
//   writes the process-global CurrentPaletteId/CurrentThemeMode/_watchedApp statics and, whenever
//   Application.Current is non-null (e.g. left installed by this collection's dispatches),
//   attaches the variant watcher and mutates that app's Resources/RequestedThemeVariant from this
//   thread. CreateMainWindow also probes Application.Current + Dispatcher.UIThread.CheckAccess to
//   choose the UI scheduler.
// - Dispatch cases pump Dispatcher.UIThread (RunJobs) on the shared session's UI thread; the
//   session is owned by AvaloniaSharedSessionFixture and disposed asynchronously there.
// - Dispose() runs SqliteConnection.ClearAllPools, a process-global pool purge, before releasing
//   the per-test TemporaryAppSettingsFile; Dispatch cases additionally clear pools before deleting
//   their ad-hoc sqlite files.
// - MainWindowViewModel.DisposeAsync/ShutdownAsync does NOT detach ThemePaletteApplier's watcher;
//   a VM built inside a dispatch leaves _watchedApp referencing that dispatch's Application until
//   the next AttachWatcher. This is recorded as shared-state residue, not a defect to fix here.
// - Pure XAML/source-contract cases (e.g. Library_status_cell..., Ocr_menus...,
//   Toolbar_uri_parser...) never construct a VM; extracting them to a UiSourceContractTests-style
//   class is a separately approved step and is deliberately NOT done in this audit.
// Conclusion: the class stays in the DisableParallelization RetainedTabUI collection so its
// off-dispatch writes to the theme statics can never interleave with this collection's dispatches
// or with session-less VM constructions in the "Avalonia" collection.
[Collection("RetainedTabUI")]
public sealed class UiViewModelTests(AvaloniaSharedSessionFixture headless) : IDisposable
{
    private readonly TemporaryAppSettingsFile _settings = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Manual_update_status_and_dialog_follow_the_interface_language(bool hasRelease)
    {
        using IDisposable scope = UiCultureScope.Enter("en");
        CapturingDialogService dialogs = new();
        await using MainWindowViewModel main = new(settingsPath: _settings.Path, dialogs: dialogs);
        ReleaseInfo? release = hasRelease
            ? new ReleaseInfo("v0.1.0", UpdateVersion.Parse("0.1.0"), "release", "notes", false, false, null, [])
            : null;
        DeviceUpdateCheckOutcome outcome = new(DeviceUpdateCheckStatus.UpToDate, release, null,
            hasRelease ? "当前已是最新版本。" : "未找到正式版本发布信息。");

        await new UpdateFlowService(main).ShowManualCheckResultAsync(outcome);

        string expected = hasRelease
            ? $"You're up to date (version {Core.BuildInfo.Version})."
            : "No stable release was found.";
        main.Status.Should().Be(expected);
        dialogs.LastViewModel.Should().BeOfType<InfoDialogViewModel>().Which.Message.Should().Be(expected);
    }

    [Fact]
    public void Library_status_cell_uses_the_shared_fsm_label_and_detail_tooltip()
    {
        string libraryXaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views",
            "LibraryPage.axaml"));

        libraryXaml.Should().Contain("DataGridTemplateColumn Header=\"{loc:Text OCRIndexStatus}\"");
        libraryXaml.Should().Contain("Text=\"{Binding OcrIndexStateLabel}\"");
        libraryXaml.Should().Contain("ToolTip.Tip=\"{Binding OcrIndexStateDetail}\"");
    }

    [Fact]
    public void Ocr_menus_expose_quick_fill_only_in_the_main_menu()
    {
        string mainWindowXaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI",
            "MainWindow.axaml"));
        string libraryXaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views",
            "LibraryPage.axaml"));

        mainWindowXaml.Should()
            .Contain("Header=\"{loc:Text CompleteMissingOCR}\" Command=\"{Binding Shell.QuickFillOcrCommand}\"");
        libraryXaml.Should().NotContain("对所选题录运行 OCR");
        libraryXaml.Should().NotContain("对当前列表运行 OCR");
    }

    [Fact]
    public void Quick_fill_selects_only_ocr_eligible_items_without_existing_text()
    {
        LibraryItemViewModel missing = CreateQuickFillItem(false,
            PrimaryDocumentOcrIndexState.Resolve(true, null, null, false, false));
        LibraryItemViewModel failedWithoutText = CreateQuickFillItem(false,
            PrimaryDocumentOcrIndexState.Resolve(true, "failed", null, false, false));
        LibraryItemViewModel failedWithExistingText = CreateQuickFillItem(true,
            PrimaryDocumentOcrIndexState.Resolve(true, "failed", null, true, true));
        LibraryItemViewModel running = CreateQuickFillItem(false,
            PrimaryDocumentOcrIndexState.Resolve(true, "running", null, false, false));
        LibraryItemViewModel withoutDocument = CreateQuickFillItem(false,
            PrimaryDocumentOcrIndexState.Resolve(false, null, null, false, false), false);

        IReadOnlyList<LibraryItemViewModel> selected = LibraryShellViewModel.SelectQuickFillOcrCandidates(
            [missing, failedWithoutText, failedWithExistingText, running, withoutDocument]);

        selected.Should().Equal(missing, failedWithoutText);
    }

    private static LibraryItemViewModel CreateQuickFillItem(bool hasOcrText,
        PrimaryDocumentOcrIndexState state, bool hasDocument = true)
    {
        return new LibraryItemViewModel(
            ItemId.New().ToString(),
            "Quick fill",
            "book",
            "",
            "",
            "",
            null,
            hasDocument ? DocumentInstanceId.New().ToString() : null,
            null,
            hasDocument ? "document.pdf" : "",
            hasDocument ? "C:/documents/document.pdf" : "",
            hasDocument ? 1 : 0,
            0,
            "not_indexed",
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            primaryDocumentOcrIndexState: state,
            hasOcrText: hasOcrText);
    }

    [Fact]
    public void Queue_running_state_updates_the_library_row_through_the_shared_fsm()
    {
        MainWindowViewModel vm = CreateMainWindow();
        DocumentInstanceId documentId = DocumentInstanceId.New();
        LibraryItemViewModel item = new(
            ItemId.New().ToString(), "OCR item", "book", "", "", "", null, documentId.ToString(), null, "", "",
            0, 0, "not_indexed", _ => Task.CompletedTask, _ => Task.CompletedTask);
        vm.Shell.Items.Add(item);
        QueueTaskData task = new(
            OcrQueueTaskId.New(), LibraryId.New(), documentId, OcrPresetId.New(), [], OcrQueueTaskKind.Document,
            OcrEngineIds.MinerU, OcrAdapterKind.CloudApi, ProviderIds.MinerU, OcrQueuePriority.UserStartedDocument,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, OcrQueueTaskState.Running, 0, 0, null, null, null, null,
            null, 0, 0, null, true,
            null, OcrQueueSource.Unknown, null);

        vm.Shell.ApplyOcrQueueRunningState(task);

        item.OcrIndexState.Should().Be("ocr_running");
        item.OcrIndexStateLabel.Should().Be("OCR 进行中");
        item.OcrStatus.Should().Be(item.OcrIndexStateDetail);
    }

    public void Dispose()
    {
        // Runtime connections are pooled. Release the per-test database file before its cleanup.
        SqliteConnection.ClearAllPools();
        _settings.Dispose();
    }

    private MainWindowViewModel CreateMainWindow(IClipboardService? clipboard = null, IAppLogger? logger = null,
        bool autoStartMcpServer = false, int mcpPort = 4536)
    {
        // Pure VM assertions are synchronous. Preserve the dispatcher only for real window tests;
        // xUnit's synchronization context is not an application UI scheduler.
        IScheduler uiScheduler = Application.Current is not null && Dispatcher.UIThread.CheckAccess() &&
                                 SynchronizationContext.Current is { } context
            ? new SynchronizationContextScheduler(context)
            : ImmediateScheduler.Instance;
        return new MainWindowViewModel(clipboard, logger, autoStartMcpServer: autoStartMcpServer, mcpPort: mcpPort,
            settingsPath: _settings.Path, uiScheduler: uiScheduler);
    }

    private MainWindow CreateMainWindowShell(IClipboardService? clipboard = null, bool autoStartMcpServer = false,
        int mcpPort = 4536)
    {
        return new MainWindow(CreateMainWindow(clipboard, autoStartMcpServer: autoStartMcpServer, mcpPort: mcpPort));
    }

    private static MainWindowViewModel WithRuntimeDatabasePath(MainWindowViewModel viewModel, string path)
    {
        viewModel.RuntimeDatabasePath = path;
        return viewModel;
    }

    [Fact]
    public void Toolbar_uri_parser_recognizes_protocol_case_and_markdown_links()
    {
        string itemId = ItemId.New().ToString();
        PatchouliNavigationParseResult parsed =
            PatchouliUriNavigationParser.ParseInput($"引用：[题录](PATCHOULI://ITEMS/{itemId}.bib)");

        parsed.HasProtocolPrefix.Should().BeTrue();
        parsed.IsSuccess.Should().BeTrue(parsed.ErrorMessage);
        parsed.Target!.Kind.Should().Be(PatchouliNavigationKind.Item);
        parsed.Target.ResourceId.Should().Be(itemId);

        PatchouliUriNavigationParser.ParseInput("patchouli knowledge")
            .HasProtocolPrefix.Should().BeFalse();
        PatchouliUriNavigationParser.ParseInput(
                $"patchouli://texts/{DocumentInstanceId.New()}/page-0.md?evref=one&evref=two")
            .IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void Toolbar_uri_parser_reads_rev_and_box_query_parameters()
    {
        DocumentInstanceId documentId = DocumentInstanceId.New();
        DocumentTreeRevisionId revisionId = DocumentTreeRevisionId.New();
        DocumentBoxId boxId = DocumentBoxId.New();

        PatchouliNavigationParseResult parsed = PatchouliUriNavigationParser.ParseInput(
            $"patchouli://texts/{documentId}/page-2.xml?rev={revisionId}&box={boxId}");

        parsed.IsSuccess.Should().BeTrue(parsed.ErrorMessage);
        parsed.Target!.Kind.Should().Be(PatchouliNavigationKind.TextPage);
        parsed.Target.ResourceId.Should().Be(documentId.ToString());
        parsed.Target.PageIndex.Should().Be(1);
        parsed.Target.RevisionId.Should().Be(revisionId);
        parsed.Target.BoxId.Should().Be(boxId);
    }

    [Fact]
    public void Biblatex_conflict_dialog_is_localized_and_formats_structured_values()
    {
        const string creators =
            """[{"role":"author","family":"司门","given":"西门","literal":null,"suffix":null,"particles":null}]""";
        const string dates =
            """[{"role":"issued","date_parts_json":"[[2019]]","circa":false,"season":null,"literal":null}]""";
        ConflictResolutionDialogViewModel vm = new(
            Infrastructure.Conflicts.ConflictDescriptorMapper.BiblatexItemFieldConflict(
                ItemId.New().ToString(),
                "source",
                [
                    ("item_type", "题录类型", "general", "book"),
                    ("creators", "责任者", null, creators),
                    ("dates", "日期", null, dates)
                ]));

        vm.Title.Should().Be("处理题录字段冲突");
        vm.Title.Should().NotContain("CF-");
        vm.ConflictDescription.Should().Be("导入的 BibLaTeX 字段与目标题录不同，请逐项选择处理方式。");
        vm.Severity.Should().Be("必须处理");
        vm.Actions.Select(static action => action.Label).Should().Equal("应用字段选择", "暂不处理");
        vm.FieldChoices.Single(choice => choice.FieldKey == "item_type").LocalValue.Should().Be("通用");
        vm.FieldChoices.Single(choice => choice.FieldKey == "item_type").IncomingValue.Should().Be("图书");
        vm.FieldChoices.Single(choice => choice.FieldKey == "creators").IncomingValue.Should().Be("作者：西门 司门");
        vm.FieldChoices.Single(choice => choice.FieldKey == "dates").IncomingValue.Should().Be("出版日期：2019");
        vm.FieldChoices.SelectMany(static choice => new[] { choice.LocalValue, choice.IncomingValue })
            .Should().NotContain(value => value.Contains("\"role\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Biblatex_conflict_dialog_uses_non_overlapping_choice_cards()
    {
        string xaml = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "ConflictResolutionDialog.axaml"));

        xaml.Should().Contain("Content=\"{loc:Text KeepLocalValue}\"");
        xaml.Should().Contain("Content=\"{loc:Text UseImportedValue}\"");
        xaml.Should().Contain("<Grid Grid.Row=\"1\" ColumnDefinitions=\"*,*\"");
        xaml.Should().Contain("<RadioButton Grid.Row=\"0\" Content=\"{loc:Text KeepLocalValue}\"");
        xaml.Should().Contain("<TextBlock Grid.Row=\"1\" Text=\"{Binding LocalValue}\"");
        xaml.Should().NotContain("Background=\"{DynamicResource PrimaryContainerBrush}\"");
        xaml.Should().NotContain("Foreground=\"{DynamicResource OnPrimaryBrush}\"");
        xaml.Should().NotContain("Content=\"Choose fields\"");
    }

    [Fact]
    public async Task Single_biblatex_entry_skips_selection_and_opens_conflict_handling()
    {
        BiblatexHelperTestSupport.RequireStagedHelperPath();

        string path = Path.Combine(Path.GetTempPath(), $"ui-biblatex-single-{Guid.NewGuid():N}.sqlite");
        CapturingDialogService dialogs = new();
        try
        {
            MainWindowViewModel vm = new(new FakeClipboard(), dialogs: dialogs, settingsPath: _settings.Path)
                { RuntimeDatabasePath = path };
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            Result<ItemMetadata> created =
                await (await vm.ServicesAsync()).Items.CreateItemAsync("book", "本地标题");
            created.IsSuccess.Should().BeTrue(created.ErrorMessage);

            await vm.ImportBiblatexTextIntoEditorAsync(
                """
                @book{only-entry,
                  author = {Doe, Jane},
                  title = {导入标题},
                  publisher = {Test Press},
                  date = {2020}
                }
                """,
                null,
                created.Value.ItemId);

            dialogs.ViewModels.Should().ContainSingle("当前状态：{0}", vm.Status);
            dialogs.ViewModels.Single().Should().BeOfType<ConflictResolutionDialogViewModel>();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Invalid_biblatex_paste_keeps_the_import_error_instead_of_reloading_the_editor()
    {
        BiblatexHelperTestSupport.RequireStagedHelperPath();

        string path = Path.Combine(Path.GetTempPath(), $"ui-biblatex-invalid-{Guid.NewGuid():N}.sqlite");
        FakeClipboard clipboard = new();
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(clipboard), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            Result<ItemMetadata> created =
                await (await vm.ServicesAsync()).Items.CreateItemAsync("book", "已有题录");
            created.IsSuccess.Should().BeTrue(created.ErrorMessage);

            await vm.EditItemByIdAsync(created.Value.ItemId.ToString());
            await clipboard.SetTextAsync("@article{key title={T}}");

            await vm.ItemEditor.ImportBiblatexFromClipboardCommand.ExecuteAsync();

            // LoadAsync would overwrite the status with "正在编辑：…"; the failed paste must keep the error.
            vm.Status.Should().Contain("BibLaTeX 导入失败");
            vm.StatusIsError.Should().BeTrue();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Toolbar_patchouli_uri_opens_item_and_one_based_text_page()
    {
        HeadlessUnitTestSession session = headless.Session;
        await session.Dispatch(async () =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"ui-uri-{Guid.NewGuid():N}.sqlite");
            string pdf = Path.Combine(Path.GetTempPath(), $"ui-uri-{Guid.NewGuid():N}.pdf");
            try
            {
                File.Copy(TestFixtures.RealThreePagePdf, pdf);
                MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
                await vm.OpenDatabaseCommand.ExecuteAsync();
                await vm.Library.CreateCommand.ExecuteAsync();
                HostServices services = await vm.ServicesAsync();
                PdfImportResult imported =
                    await services.PdfImport.ImportPdfAsync(new PdfImportRequest(pdf, "URI navigation", null, 3));
                imported.Success.Should().BeTrue(imported.ErrorMessage);
                await vm.Shell.RefreshItemsAsync();

                vm.ToolbarSearchQuery =
                    $"PATCHOULI://TEXTS/{imported.CreatedDocumentInstanceId}/page-2.xml";
                await vm.RunToolbarSearchCommand.ExecuteAsync();

                vm.ActiveTab!.Kind.Should().Be(WorkspaceTabKind.PdfWorkspace);
                ((PdfWorkspaceViewModel)vm.ActiveTab.Content).PageNumberText.Should().Be("2");

                vm.ToolbarSearchQuery =
                    $"[URI navigation](patchouli://items/{imported.CreatedItemId}.yml)";
                await vm.RunToolbarSearchCommand.ExecuteAsync();

                vm.ActiveTab.Kind.Should().Be(WorkspaceTabKind.ItemEditor);
                vm.ActiveTab.TabId.Should().Be($"ItemEditor_{imported.CreatedItemId}");
                LinkNavigator vfsLinks = new(vm.NavigateToVfsUriAsync,
                    _ => throw new InvalidOperationException("VFS links must not ask for confirmation."),
                    _ => throw new InvalidOperationException("VFS links must not open a browser."),
                    _ => throw new InvalidOperationException("VFS links must not report failures."),
                    _ => throw new InvalidOperationException("VFS links must not be rejected."));
                await vfsLinks.NavigateAsync(McpResourceUris.PageUri(
                    DocumentInstanceId.Parse(imported.CreatedDocumentInstanceId!), 2));
                vm.ActiveTab.Kind.Should().Be(WorkspaceTabKind.PdfWorkspace);
                ((PdfWorkspaceViewModel)vm.ActiveTab.Content).PageNumberText.Should().Be("2");
                await vfsLinks.NavigateAsync(McpResourceUris.TranslationPageUri(
                    DocumentInstanceId.Parse(imported.CreatedDocumentInstanceId!), 3));
                ((PdfWorkspaceViewModel)vm.ActiveTab.Content).PageNumberText.Should().Be("3");
                ((PdfWorkspaceViewModel)vm.ActiveTab.Content).ActiveSidebarTab.ToString().Should().Be("Translation");
                await vfsLinks.NavigateAsync(McpResourceUris.ItemUri(ItemId.Parse(imported.CreatedItemId!)));
                vm.ActiveTab.Kind.Should().Be(WorkspaceTabKind.ItemEditor);
                vm.ActiveTab.TabId.Should().Be($"ItemEditor_{imported.CreatedItemId}");
                await services.PageRenders.ReleaseDocumentSessionAsync(
                    DocumentInstanceId.Parse(imported.CreatedDocumentInstanceId!));
            }
            finally
            {
                if (File.Exists(pdf))
                {
                    File.Delete(pdf);
                }

                if (File.Exists(path))
                {
                    SqliteConnection.ClearAllPools();
                    File.Delete(path);
                }
            }
        }, CancellationToken.None);
    }

    [Fact]
    public void Settings_page_groups_csl_styles_with_localization_and_keeps_about_outside()
    {
        MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());
        vm.Settings.Categories.Select(category => category.Title).Should().Equal(
            "显示", "行为", "书库", "数据", "文献加工", "AI 集成", "搜索", "引用", "同步");
        vm.Settings.Categories.Select(category => category.Content)
            .Concat(vm.Settings.SectionEntries.Select(entry => entry.Content))
            .Where(content => content is AboutViewModel)
            .Should()
            .BeEmpty("About remains a workspace tab");
        vm.Settings.SectionEntries.Single(entry => entry.Id == "csl_installed").Content
            .Should().BeSameAs(vm.Settings.CslStyleManager);
        vm.OpenCslStyleManagerCommand.Should().NotBeNull();
        vm.ShowAboutCommand.Should().NotBeNull();
        vm.Settings.SectionEntries
            .Select(entry => entry.Content is ISettingsSection or TranslationDefaultsViewModel
                or OcrComponentsSettingsViewModel or McpPermissionsSettingsViewModel
                or SystemIntegrationSettingsViewModel or SearchLinkSettingsViewModel)
            .Should()
            .OnlyContain(value => value);
        vm.Settings.SectionEntries.Single(entry => entry.Id == "local_files").Content
            .Should().BeSameAs(vm.Settings.LocalFileManagement);
        ((ISettingsSection)vm.Settings.SectionEntries.Single(entry => entry.Id == "local_files").Content)
            .SupportsEditing.Should().BeFalse("本机存储 owns its commands instead of the settings draft pipeline");
    }

    [Fact]
    public void Sync_settings_expose_a_persisted_device_identity_and_name()
    {
        MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());

        vm.Settings.Categories.Single(category => category.Title == "同步").Content
            .Should().BeOfType<SyncSettingsViewModel>();
        SyncSettingsViewModel sync = (SyncSettingsViewModel)vm.Settings.Categories
            .Single(category => category.Title == "同步").Content!;

        sync.DeviceId.Should().NotBeNullOrWhiteSpace();
        sync.DeviceName.Should().NotBeNullOrWhiteSpace();
        sync.DeviceId.Should().Be(vm.AppOptions.Sync.DeviceId);
    }

    [Fact]
    public async Task Sync_menu_command_opens_the_sync_center_without_development_path_inputs()
    {
        string root = Path.Combine(Path.GetTempPath(), $"patchouli-sync-ui-{Guid.NewGuid():N}");
        string settingsPath = Path.Combine(root, "settings.json");
        try
        {
            AppRuntimeOptions runtime = PatchouliAppSettings.Default().Runtime with
            {
                RuntimeDatabasePath = Path.Combine(root, "runtime.sqlite"),
                DefaultSyncRoot = Path.Combine(root, "sync"),
                DefaultStagingRoot = Path.Combine(root, "staging"),
                LogDirectory = Path.Combine(root, "logs")
            };
            PatchouliAppSettings settings = PatchouliAppSettings.Default() with
            {
                Runtime = runtime,
                Sync = new SyncAppSettings(
                    "device-a",
                    "Test device",
                    runtime.DefaultSyncRoot,
                    false,
                    "sync-root-a")
            };
            settings.Save(settingsPath).IsSuccess.Should().BeTrue();
            MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: settingsPath);

            await vm.CheckSyncStateCommand.ExecuteAsync();

            vm.ActiveTab!.Kind.Should().Be(WorkspaceTabKind.SyncCenter);
            vm.ActiveTab.Content.Should().BeSameAs(vm.Snapshot);
            typeof(SnapshotViewModel).GetProperty("SyncRoot").Should().BeNull();
            typeof(SnapshotViewModel).GetProperty("StagingRoot").Should().BeNull();
            typeof(SnapshotViewModel).GetProperty("DeviceId").Should().BeNull();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void Sync_center_page_shows_library_device_branch_details_and_path_pickers()
    {
        string xaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "SyncCenterPage.axaml"));

        xaml.Should().Contain("Text=\"{Binding LibrarySummary}\"");
        xaml.Should().Contain("Text=\"{Binding DeviceSummary}\"");
        xaml.Should().Contain("Text=\"{Binding BranchDetailSummary}\"");
        xaml.Should().Contain("Text=\"{Binding LastErrorText}\"");
        xaml.Split("<controls:PathPickerTextBox").Length.Should().Be(4);
        xaml.Should().NotContain("<TextBox Text=\"{Binding ExportDestinationDirectory}\"");
        xaml.Should().NotContain("<TextBox Text=\"{Binding PackageManifestPath}\"");
        xaml.Should().NotContain("<TextBox Text=\"{Binding IncomingCopyDestinationPath}\"");
    }

    [Fact]
    public void Sync_settings_page_offers_export_snapshot_package_button()
    {
        string xaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "SettingsPage.axaml"));

        xaml.Should().Contain("Command=\"{Binding ExportSnapshotPackageCommand}\"");
    }

    [Fact]
    public async Task Sync_center_presents_device_and_branch_details_and_enabled_descriptors()
    {
        string root = Path.Combine(Path.GetTempPath(), $"patchouli-sync-ui-{Guid.NewGuid():N}");
        string settingsPath = Path.Combine(root, "settings.json");
        try
        {
            AppRuntimeOptions runtime = PatchouliAppSettings.Default().Runtime with
            {
                RuntimeDatabasePath = Path.Combine(root, "runtime.sqlite"),
                DefaultSyncRoot = Path.Combine(root, "sync"),
                DefaultStagingRoot = Path.Combine(root, "staging"),
                LogDirectory = Path.Combine(root, "logs")
            };
            PatchouliAppSettings settings = PatchouliAppSettings.Default() with
            {
                Runtime = runtime,
                Sync = new SyncAppSettings(
                    "device-a",
                    "Test device",
                    runtime.DefaultSyncRoot,
                    false,
                    "sync-root-a")
            };
            settings.Save(settingsPath).IsSuccess.Should().BeTrue();
            MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: settingsPath);

            await vm.OpenSyncCenterAsync();

            vm.Snapshot.DeviceSummary.Should().Contain("Test device");
            vm.Snapshot.DeviceSummary.Should().Contain("device-a");
            vm.Snapshot.LibrarySummary.Should().NotBeNullOrWhiteSpace();
            vm.Snapshot.BranchDetailSummary.Should().NotBeNullOrWhiteSpace();
            vm.Snapshot.HasLastError.Should().BeFalse();
            vm.PublishSnapshotDescriptor.Enabled.Should().BeTrue();
            vm.PublishSnapshotDescriptor.DisabledReason.Should().BeEmpty();
            vm.ReceiveSnapshotDescriptor.Enabled.Should().BeTrue();
            vm.ExportSnapshotPackageDescriptor.Enabled.Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task Publish_snapshot_menu_descriptor_opens_sync_center_first()
    {
        string root = Path.Combine(Path.GetTempPath(), $"patchouli-sync-ui-{Guid.NewGuid():N}");
        string settingsPath = Path.Combine(root, "settings.json");
        try
        {
            AppRuntimeOptions runtime = PatchouliAppSettings.Default().Runtime with
            {
                RuntimeDatabasePath = Path.Combine(root, "runtime.sqlite"),
                DefaultSyncRoot = Path.Combine(root, "sync"),
                DefaultStagingRoot = Path.Combine(root, "staging"),
                LogDirectory = Path.Combine(root, "logs")
            };
            PatchouliAppSettings settings = PatchouliAppSettings.Default() with
            {
                Runtime = runtime,
                Sync = new SyncAppSettings(
                    "device-a",
                    "Test device",
                    runtime.DefaultSyncRoot,
                    false,
                    "sync-root-a")
            };
            settings.Save(settingsPath).IsSuccess.Should().BeTrue();
            MainWindowViewModel vm = new(new FakeClipboard(), dialogs: new FakeDialogService(),
                settingsPath: settingsPath);

            await vm.PublishSnapshotDescriptor.ExecuteAsync();

            vm.ActiveTab!.Kind.Should().Be(WorkspaceTabKind.SyncCenter);
            vm.ActiveTab.Content.Should().BeSameAs(vm.Snapshot);
            vm.Snapshot.OperationMessage.Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task LibraryViewModel_CreateLibrary_updates_current_library()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-{Guid.NewGuid():N}.sqlite");
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
            vm.SettingsFilePath.Should().Be(_settings.Path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            vm.Library.DisplayName = "UI Library";
            await vm.Library.CreateCommand.ExecuteAsync();
            vm.Library.Details.Should().Contain("UI Library");
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task OpenDatabaseCommand_reports_unsupported_schema_in_status_bar()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-legacy-{Guid.NewGuid():N}.sqlite");
        try
        {
            await using (SqliteConnection connection = new($"Data Source={path}"))
            {
                await connection.OpenAsync();
                await connection.ExecuteAsync(
                    """
                    create table library_metadata (
                        library_id text primary key,
                        display_name text not null,
                        schema_version integer not null,
                        created_at text not null,
                        updated_at text not null
                    );
                    insert into library_metadata values ('legacy', 'Legacy', 1, 'now', 'now');
                    create table layout_nodes (node_id text primary key);
                    """);
            }

            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);

            await vm.OpenDatabaseCommand.ExecuteAsync();

            vm.StatusIsError.Should().BeTrue();
            vm.Status.Should().Contain("书库版本过旧");
            vm.Status.Should().Contain("请新建资料库并重新导入源文档");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Theory]
    [InlineData(false, 2, "99.0.0", "请升级应用")]
    [InlineData(false, 2, "bad", "结构无法识别或已损坏")]
    [InlineData(true, 1, "0.4.1", "书库版本过旧")]
    [InlineData(true, 2, "99.0.0", "请升级应用")]
    [InlineData(true, 2, "bad", "结构无法识别或已损坏")]
    public async Task Library_compatibility_errors_use_same_status_for_startup_and_switch(
        bool startup, int epoch, string minimum, string expected)
    {
        await using TemporarySqliteDatabase database = TemporarySqliteDatabase.Create();
        await using (SqliteConnection connection = database.ConnectionFactory.CreateConnection())
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "create table library_metadata(schema_version integer, min_host_version text);" +
                "insert into library_metadata values(@epoch, @minimum);", new { epoch, minimum });
        }

        MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), database.Path);
        try
        {
            if (startup)
            {
                await vm.RunStartupAsync(false);
            }
            else
            {
                await vm.OpenDatabaseCommand.ExecuteAsync();
            }

            vm.StatusIsError.Should().BeTrue();
            vm.Status.Should().Contain(expected);
            vm.IsStartupLoadingVisible.Should().BeFalse();
        }
        finally
        {
            await vm.ShutdownAsync();
        }
    }

    [Fact]
    public async Task BibliographyViewModel_CreateItem_returns_item()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-{Guid.NewGuid():N}.sqlite");
        MainWindowViewModel? vm = null;
        try
        {
            vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            vm.Bibliography.Title = "UI Item";
            await vm.Bibliography.CreateItemCommand.ExecuteAsync();
            vm.Bibliography.Output.Should().Contain("UI Item");
        }
        finally
        {
            if (vm is not null)
            {
                await vm.ShutdownAsync();
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task FileDocumentViewModel_RegisterMissingFile_creates_missing_asset()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-{Guid.NewGuid():N}.sqlite");
        MainWindowViewModel? vm = null;
        try
        {
            vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            vm.FileDocument.FilePath = Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}.pdf");
            await vm.FileDocument.RegisterCommand.ExecuteAsync();
            vm.FileDocument.Output.Should().Contain("missing");
        }
        finally
        {
            if (vm is not null)
            {
                await vm.ShutdownAsync();
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task CopyEvidenceMarkdown_writes_pinned_markdown_to_clipboard()
    {
        FakeClipboard clipboard = new();
        MainWindowViewModel vm = CreateMainWindow(clipboard);
        vm.SearchEvidence.Markdown = "Pinned source text";
        await vm.SearchEvidence.CopyMarkdownCommand.ExecuteAsync();
        clipboard.Text.Should().Be("Pinned source text");
        vm.SearchEvidence.Output.Should().Be("Copied Evidence Markdown");
    }

    [Fact]
    public async Task CopyEvidenceMarkdown_without_markdown_returns_validation_error()
    {
        MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());
        await vm.SearchEvidence.CopyMarkdownCommand.ExecuteAsync();
        vm.SearchEvidence.Output.Should().Contain("validation_failed");
    }

    [Fact]
    public async Task CopyEvidenceUri_writes_versioned_uri_to_clipboard()
    {
        FakeClipboard clipboard = new();
        MainWindowViewModel vm = CreateMainWindow(clipboard);
        string versionedUri =
            $"patchouli://texts/{DocumentInstanceId.New()}/page-1.md?rev={DocumentTreeRevisionId.New()}&box={DocumentBoxId.New()}";

        await vm.SearchEvidence.CopyVersionedUriAsync(versionedUri);

        clipboard.Text.Should().Be(versionedUri);
        vm.SearchEvidence.VersionedUri.Should().Be(versionedUri);
        vm.SearchEvidence.Output.Should().Be("Copied Evidence URI");
    }

    [Fact]
    public async Task CopySearchResultEvidenceUri_writes_versioned_uri_and_quoted_text_without_db_side_effect()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-evidence-copy-{Guid.NewGuid():N}.sqlite");
        FakeClipboard clipboard = new();
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(clipboard), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            HostServices services = await vm.ServicesAsync();
            Result<ItemMetadata> item = await services.Items.CreateItemAsync("book", "UI Evidence Item");
            Result<DocumentInstance> document =
                await services.Documents.AttachDocumentInstanceAsync(item.Value.ItemId, null,
                    DocumentInstanceType.PrimaryScan);
            Result<Page> page = await services.Pages.CreatePageAsync(document.Value.DocumentInstanceId, 0, "1", null,
                null, 0, CoordinateBasis.NormalizedPage, null, null, "renderer-v1", null);
            DocumentTreeRevision committed = await BoxTreeTestData.CommitTextAsync(services.ConnectionFactory,
                services.Clock, document.Value.DocumentInstanceId, page.Value.PageId, "Pinned clipboard text");
            await services.SearchUnits.RebuildForDocumentInstanceAsync(document.Value.DocumentInstanceId);

            await using SqliteConnection connection = services.ConnectionFactory.CreateConnection();
            await connection.OpenAsync();
            string? unitId =
                await connection.ExecuteScalarAsync<string>(
                    "select unit_id from search_units where resolved_text = 'Pinned clipboard text';");
            IReadOnlyList<DocumentBox> boxes = (await services.DocumentTrees.ListBoxesAsync(committed.TreeRevisionId))
                .Value;
            DocumentBoxId boxId = boxes.Should().ContainSingle().Which.BoxId;
            SearchMatchedUnitViewModel unit = new(
                unitId!,
                "Pinned clipboard text",
                DocumentBoxType.Text,
                1,
                true,
                document.Value.DocumentInstanceId,
                page.Value.PageIndex,
                boxId,
                committed.TreeRevisionId);

            await vm.SearchEvidence.CopyVersionedUriForSearchUnitAsync(unit);

            string expectedUri = PatchouliUriNavigationParser.BuildTextPageUri(
                document.Value.DocumentInstanceId, page.Value.PageIndex, committed.TreeRevisionId, boxId);
            clipboard.Text.Should().Be($"{expectedUri}\n\n> Pinned clipboard text");
            vm.SearchEvidence.VersionedUri.Should().Be(clipboard.Text);
            vm.SearchEvidence.Output.Should().Be("Copied Evidence URI");

            int evidenceTables = await connection.ExecuteScalarAsync<int>(
                "select count(1) from sqlite_master where type = 'table' and name in ('evidence_ref_records', 'evidence_successors');");
            evidenceTables.Should().Be(0, "evidence tables must not exist after the evref:v2 removal");
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task McpPreviewViewModel_SafetyCheck_flags_specific_local_path()
    {
        MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());
        vm.McpPreview.Output = "{\"bad\":\"/tmp/private.sqlite\"}";
        vm.McpPreview.SpecificPath = "/tmp/private.sqlite";
        await vm.McpPreview.SafetyCommand.ExecuteAsync();
        vm.McpPreview.Safety.Should().Contain("Warning");
    }

    [Fact]
    public async Task McpPreviewViewModel_SafetyCheck_passes_clean_output()
    {
        MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());
        vm.McpPreview.Output = "{\"title\":\"A historical source\"}";
        await vm.McpPreview.SafetyCommand.ExecuteAsync();
        vm.McpPreview.Safety.Should().Be("No obvious local path or secret exposure detected.");
    }

    [Fact]
    public void MainWindow_xaml_does_not_use_invalid_none_brush()
    {
        string xaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml"));
        xaml.Should().NotContain("Fill=\"None\"");
        xaml.Should().NotContain("Stroke=\"None\"");
        xaml.Should().NotContain("Background=\"None\"");
        xaml.Should().NotContain("BorderBrush=\"None\"");
        xaml.Should().NotContain("Foreground=\"None\"");
    }

    [Fact]
    public async Task LucideIcon_renders_svg_resource_without_external_package()
    {
        HeadlessUnitTestSession session = headless.Session;
        await session.Dispatch(() =>
        {
            Lucide.Avalonia.Lucide icon = new()
            {
                Icon = "Search",
                Width = 24,
                Height = 24,
                StrokeBrush = Brushes.Black
            };

            icon.Measure(new Size(24, 24));
            icon.Arrange(new Rect(0, 0, 24, 24));

            RenderTargetBitmap bitmap = new(new PixelSize(24, 24), new Vector(96, 96));
            bitmap.Render(icon);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MainWindow_constructs_with_local_lucide_icons()
    {
        HeadlessUnitTestSession session = headless.Session;
        await session.Dispatch(() =>
        {
            MainWindow window = CreateMainWindowShell();
            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MainWindow_new_item_editor_renders_without_recursive_templates()
    {
        HeadlessUnitTestSession session = headless.Session;
        await session.Dispatch(async () =>
        {
            MainWindow window = CreateMainWindowShell();
            window.Width = 1280;
            window.Height = 820;
            window.Show();
            try
            {
                MainWindowViewModel vm = (MainWindowViewModel)window.DataContext!;

                await vm.CreateItemMenuCommand.ExecuteAsync();

                window.Measure(new Size(1280, 820));
                window.Arrange(new Rect(0, 0, 1280, 820));

                RenderTargetBitmap bitmap = new(new PixelSize(1280, 820), new Vector(96, 96));
                bitmap.Render(window);

                vm.IsItemEditorVisible.Should().BeTrue();
                await vm.StopMcpServerAsync();
            }
            finally
            {
                window.Close();
            }

            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MainWindow_returns_to_rendered_library_after_switching_tabs()
    {
        HeadlessUnitTestSession session = headless.Session;
        await session.Dispatch(async () =>
        {
            MainWindow window = CreateMainWindowShell();
            window.Width = 1280;
            window.Height = 820;
            window.Show();
            try
            {
                MainWindowViewModel vm = (MainWindowViewModel)window.DataContext!;
                vm.Shell.IsReadingMode = true;
                await vm.OpenAboutAsync();

                await vm.ShowLibraryCommand.ExecuteAsync();
                window.Measure(new Size(1280, 820));
                window.Arrange(new Rect(0, 0, 1280, 820));
                using RenderTargetBitmap bitmap = new(new PixelSize(1280, 820), new Vector(96, 96));
                bitmap.Render(window);

                vm.ActiveTab!.Kind.Should().Be(WorkspaceTabKind.Library);
                vm.Shell.IsReadingMode.Should().BeFalse();
                window.GetVisualDescendants().OfType<UI.Views.LibraryPage>().Should().ContainSingle();
                await vm.StopMcpServerAsync();
            }
            finally
            {
                window.Close();
            }

            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LibraryGrid_ctrl_and_shift_selection_survive_drag_handlers()
    {
        HeadlessUnitTestSession session = headless.Session;
        string databasePath = Path.Combine(Path.GetTempPath(), $"ui-grid-selection-{Guid.NewGuid():N}.sqlite");
        await session.Dispatch<bool>(async () =>
        {
            MainWindow window = CreateMainWindowShell();
            window.Width = 1280;
            window.Height = 820;
            MainWindowViewModel vm = (MainWindowViewModel)window.DataContext!;
            try
            {
                // Selecting a row feeds the inspector-load pipeline, which resolves host services
                // through ServicesAsync. With no database open that lazy path runs the full
                // RunStartupAsync: the startup overlay (StartupLoadingPage, ZIndex 20) re-covers
                // the window after the first click and swallows every later synthetic click.
                // Opening a real library up front keeps ServicesAsync on the fast path.
                vm.RuntimeDatabasePath = databasePath;
                await vm.OpenDatabaseCommand.ExecuteAsync();
                await vm.Library.CreateCommand.ExecuteAsync();
                vm.IsStartupLoadingVisible = false;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                // Settle past the revision buffer window and sidebar throttles so no queued
                // pipeline work can still swap the Items collection after the rows below are added.
                await Task.Delay(150);
                Dispatcher.UIThread.RunJobs();
                await vm.Shell.CurrentRefreshCompletion.WaitAsync(TimeSpan.FromSeconds(10));
                LibraryItemViewModel[] items = Enumerable.Range(0, 6)
                    .Select(index => new LibraryItemViewModel(
                        ItemId.New().ToString(), $"Item {index}", "book", "Author", "2026", "", null, null, null, "",
                        "",
                        0, 0, "not_indexed", _ => Task.CompletedTask, _ => Task.CompletedTask))
                    .ToArray();
                foreach (LibraryItemViewModel item in items)
                {
                    vm.Shell.Items.Add(item);
                }

                window.Measure(new Size(1280, 820));
                window.Arrange(new Rect(0, 0, 1280, 820));
                PumpInput();

                UI.Views.LibraryPage page = window.GetVisualDescendants().OfType<UI.Views.LibraryPage>().Single();
                Avalonia.Controls.DataGrid grid = page.LibraryGrid;
                Avalonia.Controls.DataGridRow[] rows = grid.GetVisualDescendants()
                    .OfType<Avalonia.Controls.DataGridRow>()
                    .OrderBy(row => row.Bounds.Y)
                    .ToArray();
                rows.Should().HaveCountGreaterThanOrEqualTo(4);

                Point Center(Avalonia.Controls.DataGridRow row)
                {
                    return row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window) ??
                           default;
                }

                void PumpInput()
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }

                window.MouseDown(Center(rows[0]), MouseButton.Left, RawInputModifiers.None);
                window.MouseUp(Center(rows[0]), MouseButton.Left, RawInputModifiers.None);
                PumpInput();
                vm.Shell.SelectedItems.Should().ContainSingle().Which.Should().BeSameAs(items[0]);

                window.MouseDown(Center(rows[2]), MouseButton.Left, RawInputModifiers.Control);
                window.MouseUp(Center(rows[2]), MouseButton.Left, RawInputModifiers.Control);
                PumpInput();
                vm.Shell.SelectedItems.Should().HaveCount(2);
                vm.Shell.SelectedItems.Should().Contain(items[0]).And.Contain(items[2]);

                window.MouseDown(Center(rows[1]), MouseButton.Left, RawInputModifiers.None);
                window.MouseUp(Center(rows[1]), MouseButton.Left, RawInputModifiers.None);
                PumpInput();
                vm.Shell.SelectedItems.Should().ContainSingle().Which.Should().BeSameAs(items[1]);

                window.MouseDown(Center(rows[3]), MouseButton.Left, RawInputModifiers.Shift);
                window.MouseUp(Center(rows[3]), MouseButton.Left, RawInputModifiers.Shift);
                PumpInput();
                vm.Shell.SelectedItems.Select(item => item.ItemId)
                    .Should().BeEquivalentTo(items.Skip(1).Take(3).Select(item => item.ItemId));

                return true;
            }
            finally
            {
                window.Close();
                await vm.ShutdownAsync();
                SqliteConnection.ClearAllPools();
                if (File.Exists(databasePath))
                {
                    File.Delete(databasePath);
                }
            }
        }, CancellationToken.None);
    }

    [Fact]
    public void LibraryShell_can_merge_only_when_exactly_two_items_are_selected()
    {
        MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());
        LibraryItemViewModel[] items = Enumerable.Range(0, 3)
            .Select(index => new LibraryItemViewModel(
                ItemId.New().ToString(), $"Item {index}", "book", "", "", "", null, null, null, "", "",
                0, 0, "not_indexed", _ => Task.CompletedTask, _ => Task.CompletedTask))
            .ToArray();

        vm.Shell.SetSelectedItems([items[0]]);
        vm.Shell.CanMergeSelectedItems.Should().BeFalse();

        vm.Shell.SetSelectedItems([items[0], items[1]]);
        vm.Shell.CanMergeSelectedItems.Should().BeTrue();

        vm.Shell.SetSelectedItems([items[0], items[1], items[2]]);
        vm.Shell.CanMergeSelectedItems.Should().BeFalse();
    }

    [Fact]
    public void ItemEditorPage_does_not_template_field_descriptor_with_self_content()
    {
        string editorXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "ItemEditorPage.axaml"));

        editorXaml.Should().NotContain("ContentControl Content=\"{Binding}\"");
    }

    [Fact]
    public void Metadata_lookup_ui_wires_identifier_rows_batch_selection_and_progress()
    {
        string editorXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "ItemEditorPage.axaml"));
        string mainXaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml"));
        string libraryXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "LibraryPage.axaml"));
        string libraryCode =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "LibraryPage.axaml.cs"));

        editorXaml.Should().Contain("editor:IdentifierItemViewModel").And.Contain("LookupCommand").And
            .Contain("IsBusy");
        editorXaml.Should().Contain("RemoveCommand").And.Contain("Content=\"{loc:Text Remove}\"");
        libraryXaml.Should().Contain("SelectionMode=\"Extended\"").And.Contain("OnDataGridSelectionChanged");
        libraryXaml.Should().NotContain("<Button Content=\"获取所选元数据\"");
        mainXaml.Should().Contain("{loc:Text FetchMetadataForSelectedItems}").And
            .Contain("Command=\"{Binding LookupMetadataBatchCommand}\"").And
            .Contain("Command=\"{Binding CancelMetadataBatchCommand}\"");
        libraryXaml.Should().Contain("{loc:Text FetchMetadataForSelectedItems}").And
            .Contain("LookupMetadataBatchCommand").And
            .Contain("CancelMetadataBatchCommand");
        libraryCode.Should().Contain("grid.SelectedItems").And.Contain("SetSelectedItems").And
            .Contain("SyncSelectionFromViewModel");
    }

    [Fact]
    public void MainWindow_xaml_avoids_recursive_theme_and_local_self_styles()
    {
        string shellXaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml"));

        shellXaml.Should().NotContain("Theme=\"{StaticResource {x:Type TabControl}}\"");
        shellXaml.Should().NotContain("<TextBlock.Styles>");
    }

    [Fact]
    public void MainWindow_xaml_uses_local_lucide_svg_control()
    {
        string project = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Patchouli.UI.csproj"));
        string packages = File.ReadAllText(TestPaths.FromRepositoryRoot("Directory.Packages.props"));
        string mainXaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml"));
        string libraryXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "LibraryPage.axaml"));
        string pdfXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml"));

        project.Should().NotContain("LucideAvalonia").And.NotContain("Lucide.Avalonia");
        packages.Should().NotContain("LucideAvalonia").And.NotContain("Lucide.Avalonia");
        project.Should().Contain("Assets\\Lucide\\*.svg");
        mainXaml.Should().Contain("using:Patchouli.Lucide.Avalonia").And.NotContain("assembly=LucideAvalonia");
        libraryXaml.Should().Contain("using:Patchouli.Lucide.Avalonia").And.NotContain("assembly=LucideAvalonia");
        pdfXaml.Should().Contain("using:Patchouli.Lucide.Avalonia").And.NotContain("assembly=LucideAvalonia");
    }

    [Fact]
    public void All_bound_lucide_icon_names_have_svg_assets()
    {
        string assetsPath = TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Assets", "Lucide");
        HashSet<string> assets = Directory.EnumerateFiles(assetsPath, "*.svg")
            .Select(path => Path.GetFileNameWithoutExtension(path).ToLowerInvariant())
            .ToHashSet();

        HashSet<string> iconNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(TestPaths.FromRepositoryRoot("src", "Patchouli.UI"), "*.axaml",
                     SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(file);
            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(text,
                         "lucide:Lucide[^>]*\\bIcon=\"([^\"]+)\""))
            {
                string icon = match.Groups[1].Value;
                if (!icon.StartsWith("{Binding", StringComparison.Ordinal))
                {
                    iconNames.Add(icon);
                }
            }
        }

        string settingsText = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "ViewModels",
            "Settings", "SettingsViewModel.cs"));
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
                     settingsText, "new\\(\"[^\"]+\",\\s*\"([^\"]+)\""))
        {
            iconNames.Add(match.Groups[1].Value);
        }

        iconNames.Select(ToKebab).Should().OnlyContain(icon => assets.Contains(icon));

        static string ToKebab(string value)
        {
            StringBuilder builder = new(value.Length + 4);
            for (int i = 0; i < value.Length; i++)
            {
                char current = value[i];
                if (current is '_' or '-' or ' ')
                {
                    AppendDash(builder);
                    continue;
                }

                if (i > 0 && (char.IsUpper(current) || char.IsDigit(current)) && builder.Length > 0 &&
                    builder[^1] != '-')
                {
                    AppendDash(builder);
                }

                builder.Append(char.ToLowerInvariant(current));
            }

            return builder.ToString();
        }

        static void AppendDash(StringBuilder builder)
        {
            if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }
    }

    [Fact]
    public void MainWindow_xaml_uses_menu_shell_without_legacy_developer_tools_or_token_prompt()
    {
        string xaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml"));
        xaml.Should().Contain("<Menu");
        xaml.Should().NotContain("Developer Tools");
        xaml.Should().NotContain("ShowMinerUTokenPrompt");
    }

    [Fact]
    public void MainWindow_xaml_sidebar_uses_real_path_bindings()
    {
        string xaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "LibraryPage.axaml"));
        xaml.Should().Contain("DefaultSyncRootPath");
        xaml.Should().Contain("FileSearchRoots");
        xaml.Should().Contain("Sidebar.NavigationItems");
        xaml.Should().Contain("Sidebar.SelectedNavigationItem");
        xaml.Should().NotContain("/Documents/Papers");
        xaml.Should().NotContain("/Downloads/Scan");
        xaml.Should().NotContain("WPS Drive");
        xaml.Should().NotContain("最近更改");
    }

    [Fact]
    public void Library_shell_exposes_sidebar_menu_and_single_empty_inspector_state()
    {
        string mainXaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml"));
        string libraryXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "LibraryPage.axaml"));
        string settingsXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "SettingsPage.axaml"));
        mainXaml.Should().Contain("Header=\"{loc:Text Sidebars}\"");
        mainXaml.Should().Contain("Header=\"{loc:Text LeftSidebar}\"");
        mainXaml.Should().Contain("Header=\"{loc:Text RightSidebar}\"");
        mainXaml.Should().Contain("ShowLibraryLeftSidebarPreference");
        mainXaml.Should().Contain("ShowLibraryRightSidebarPreference");
        mainXaml.Should().NotContain("切换详情面板");
        mainXaml.Should().NotContain("显示左侧边栏");
        libraryXaml.Split("{loc:Text SelectAnItem}").Length.Should().Be(2);
        libraryXaml.Should().NotContain("未选择题录");
        libraryXaml.Should().Contain("RescanFileSearchRootsCommand");
        libraryXaml.Should().Contain("{loc:Text Rescan}");
        libraryXaml.Should().NotContain("重新搜索");
        settingsXaml.Should().Contain("{loc:Text RescanNow}");
        settingsXaml.Should().Contain("DeleteCommand");
        settingsXaml.Should().Contain("settings:FileSearchRootSettingsRowViewModel");
        settingsXaml.Should().NotContain("重新搜索");
    }

    [Fact]
    public async Task MainWindowViewModel_keeps_sidebar_menu_preferences_when_settings_tab_is_active()
    {
        string settingsPath = Path.Combine(Path.GetTempPath(), $"patchouli-sidebar-settings-{Guid.NewGuid():N}.json");
        try
        {
            PatchouliAppSettings.Default().Save(settingsPath);
            MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: settingsPath);
            await vm.OpenSettingsCommand.ExecuteAsync();

            vm.ShowLibraryLeftSidebarPreference.Should().BeTrue();
            vm.ShowLibraryRightSidebarPreference.Should().BeTrue();

            vm.ShowLibraryLeftSidebarPreference = false;
            vm.ShowLibraryRightSidebarPreference = false;

            vm.ShowLibraryLeftSidebarPreference.Should().BeFalse();
            vm.ShowLibraryRightSidebarPreference.Should().BeFalse();
        }
        finally
        {
            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }
        }
    }

    [Fact]
    public void Library_grid_hides_optional_columns_by_default_and_honors_explicit_preferences()
    {
        using MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());
        vm.Shell.ShowTitleColumn.Should().BeTrue();
        vm.Shell.ShowStatusColumn.Should().BeFalse();
        vm.Shell.ShowPagesColumn.Should().BeFalse();
        vm.Shell.ShowFileColumn.Should().BeFalse();

        vm.Shell.ShowStatusColumn = true;
        vm.Shell.ShowPagesColumn = true;
        vm.Shell.ShowFileColumn = true;

        vm.Shell.ShowStatusColumn.Should().BeTrue();
        vm.Shell.ShowPagesColumn.Should().BeTrue();
        vm.Shell.ShowFileColumn.Should().BeTrue();
        vm.AppOptions.Ui.LibraryGridVisibleColumns.Should().Contain("Status", true)
            .And.Contain("Pages", true).And.Contain("File", true);
    }

    [Fact]
    public void Library_sidebar_visibility_updates_when_first_run_finishes_without_switching_tabs()
    {
        using MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());
        vm.IsFirstRunVisible = true;
        WorkspaceTabViewModel? activeTab = vm.ActiveTab;
        bool displayedLibrary = vm.Shell.IsLibraryVisible;
        vm.Shell.PropertyChanged += (sender, args) =>
        {
            if (args.PropertyName == nameof(LibraryShellViewModel.IsLibraryVisible))
            {
                displayedLibrary = ((LibraryShellViewModel)sender!).IsLibraryVisible;
            }
        };

        displayedLibrary.Should().BeFalse();
        vm.IsFirstRunVisible = false;

        displayedLibrary.Should().BeTrue();
        vm.ActiveTab.Should().BeSameAs(activeTab);

        vm.IsFirstRunVisible = true;
        displayedLibrary.Should().BeFalse();
    }

    [Fact]
    public async Task Library_sidebars_reopen_after_switching_tabs()
    {
        MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());
        List<string?> shellChanges = new();
        vm.Shell.PropertyChanged += (_, args) => shellChanges.Add(args.PropertyName);

        vm.Shell.IsLibraryLeftSidebarVisible.Should().BeTrue();
        vm.Shell.IsLibraryRightSidebarVisible.Should().BeTrue();

        await vm.OpenAboutAsync();
        for (int i = 0; i < 50 && vm.Shell.IsLibraryRightSidebarVisible; i++)
        {
            await Task.Delay(10);
        }

        vm.Shell.IsLibraryLeftSidebarVisible.Should().BeFalse();
        vm.Shell.IsLibraryRightSidebarVisible.Should().BeFalse();

        vm.Workspace.ActivateKind(WorkspaceTabKind.Library).Should().BeTrue();
        for (int i = 0; i < 50 && !vm.Shell.IsLibraryRightSidebarVisible; i++)
        {
            await Task.Delay(10);
        }

        vm.Shell.IsLibraryLeftSidebarVisible.Should().BeTrue();
        vm.Shell.IsLibraryRightSidebarVisible.Should().BeTrue();
        shellChanges.Should().Contain(nameof(LibraryShellViewModel.IsLibraryLeftSidebarVisible));
        shellChanges.Should().Contain(nameof(LibraryShellViewModel.IsLibraryRightSidebarVisible));

        shellChanges.Clear();
        vm.ShowLibraryLeftSidebarPreference = false;
        vm.ShowLibraryRightSidebarPreference = false;
        vm.Shell.IsLibraryLeftSidebarVisible.Should().BeFalse();
        vm.Shell.IsLibraryRightSidebarVisible.Should().BeFalse();

        vm.ShowLibraryLeftSidebarPreference = true;
        vm.ShowLibraryRightSidebarPreference = true;
        vm.Shell.IsLibraryLeftSidebarVisible.Should().BeTrue();
        vm.Shell.IsLibraryRightSidebarVisible.Should().BeTrue();
        shellChanges.Should().Contain(nameof(LibraryShellViewModel.IsLibraryLeftSidebarVisible));
        shellChanges.Should().Contain(nameof(LibraryShellViewModel.IsLibraryRightSidebarVisible));
    }

    [Fact]
    public async Task BlockingOperationDialog_only_closes_after_operation_reaches_terminal_state()
    {
        string xaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views",
                "BlockingOperationDialog.axaml"));
        BlockingOperationDialogViewModel vm = new();
        object? closeResult = new();
        vm.RequestClose = result => closeResult = result;

        await vm.ConfirmCommand.ExecuteAsync();
        closeResult.Should().NotBeNull();

        vm.MarkCompleted();
        await vm.ConfirmCommand.ExecuteAsync();

        xaml.Should().Contain("Content=\"{loc:Text Close}\"");
        xaml.Should().Contain("CancelCommand");
        xaml.Should().Contain("Content=\"{loc:Text Cancel}\"");
        xaml.Should().Contain("IsVisible=\"{Binding CanCancel}\"");
        xaml.Should().Contain("ConfirmCommand");
        xaml.Should().Contain("ToggleDetailsCommand");
        xaml.Should().Contain("Height=\"150\"");
        xaml.Should().Contain("Text=\"{Binding DetailedResult}\"");
        xaml.Should().NotContain("RecoveryGuidance");
        vm.DetailsToggleText.Should().Be("显示详细信息");
        await vm.ToggleDetailsCommand.ExecuteAsync();
        vm.IsDetailsVisible.Should().BeTrue();
        vm.DetailsToggleText.Should().Be("隐藏详细信息");
        vm.OperationState.Should().Be("已成功");
        vm.StatusMessage.Should().Be("操作已成功完成。");
        closeResult.Should().BeNull();
    }

    [Fact]
    public async Task BlockingOperationDialog_cancel_invokes_action_when_enabled()
    {
        int cancelCalls = 0;
        BlockingOperationDialogViewModel vm = new(() => cancelCalls++)
        {
            CanCancel = true
        };

        await vm.CancelCommand.ExecuteAsync();

        cancelCalls.Should().Be(1);
        vm.CanCancel.Should().BeFalse();
        vm.StatusMessage.Should().Be("正在取消操作...");
        vm.IsRunning.Should().BeTrue();

        vm.MarkCancelled();
        vm.IsRunning.Should().BeFalse();
        vm.OperationState.Should().Be("已取消");
        vm.IsTerminal.Should().BeTrue();
    }

    [Fact]
    public async Task ModalOperationRunner_cancel_marks_dialog_cancelled_and_rethrows()
    {
        CapturingDialogService dialogs = new();
        ModalOperationRunner runner = new(dialogs);

        Func<Task> action = () => runner.RunAsync(
            new ModalOperationOptions("t", "s", true),
            async context =>
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                BlockingOperationDialogViewModel dialog =
                    dialogs.LastViewModel.Should().BeOfType<BlockingOperationDialogViewModel>().Subject;
                await dialog.CancelCommand.ExecuteAsync();
                context.CancellationToken.ThrowIfCancellationRequested();
                return true;
            });

        await action.Should().ThrowAsync<OperationCanceledException>();
        BlockingOperationDialogViewModel closed =
            dialogs.LastViewModel.Should().BeOfType<BlockingOperationDialogViewModel>().Subject;
        closed.OperationState.Should().Be("已取消");
        closed.IsTerminal.Should().BeTrue();
    }

    [Fact]
    public async Task ModalOperationRunner_cancelled_outcome_marks_dialog_cancelled()
    {
        CapturingDialogService dialogs = new();
        ModalOperationRunner runner = new(dialogs);

        IOperationOutcome result = await runner.RunAsync(
            new ModalOperationOptions("t", "s", true),
            _ => Task.FromResult<IOperationOutcome>(new CancelledOutcome()));

        result.IsCancelled.Should().BeTrue();
        BlockingOperationDialogViewModel closed =
            dialogs.LastViewModel.Should().BeOfType<BlockingOperationDialogViewModel>().Subject;
        closed.OperationState.Should().Be("已取消");
        closed.IsTerminal.Should().BeTrue();
    }

    [Fact]
    public void File_search_root_visibility_updates_after_queued_state_changes_without_switching_tabs()
    {
        TestScheduler scheduler = new();
        using MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: _settings.Path,
            uiScheduler: scheduler);
        scheduler.AdvanceBy(1);
        WorkspaceTabViewModel? activeTab = vm.ActiveTab;
        bool displayedRoots = vm.Shell.HasFileSearchRoots;
        bool displayedEmptyState = vm.Shell.NoFileSearchRoots;
        vm.Shell.PropertyChanged += (sender, args) =>
        {
            if (args.PropertyName == nameof(LibraryShellViewModel.HasFileSearchRoots))
            {
                displayedRoots = ((LibraryShellViewModel)sender!).HasFileSearchRoots;
            }

            if (args.PropertyName == nameof(LibraryShellViewModel.NoFileSearchRoots))
            {
                displayedEmptyState = ((LibraryShellViewModel)sender!).NoFileSearchRoots;
            }
        };

        vm.FileSearchRoots.Add(new SidebarFileSearchRootViewModel(
            TestPaths.FromRepositoryRoot("tests"), true, DateTimeOffset.UtcNow, 0));
        // RefreshSidebarPathsAsync publishes page state before the queued Rx setters run.
        vm.Shell.RaisePageStateChanged();
        displayedRoots.Should().BeFalse();
        displayedEmptyState.Should().BeTrue();

        scheduler.AdvanceBy(10);

        displayedRoots.Should().BeTrue();
        displayedEmptyState.Should().BeFalse();
        vm.ActiveTab.Should().BeSameAs(activeTab);

        vm.FileSearchRoots.Clear();
        scheduler.AdvanceBy(10);
        displayedRoots.Should().BeFalse();
        displayedEmptyState.Should().BeTrue();
    }

    [Fact]
    public async Task MainWindowViewModel_refreshes_sidebar_file_search_roots()
    {
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ui-search-root-{Guid.NewGuid():N}"))
            .FullName;
        string database = Path.Combine(root, "ui.sqlite");
        string pdf = Path.Combine(root, "source.pdf");
        MainWindowViewModel? vm = null;
        try
        {
            File.Copy(TestFixtures.RealThreePagePdf, pdf);
            vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), database);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            HostServices services = await vm.ServicesAsync();
            await services.FileResolution.AddSearchRootAsync(SelectedRoot(root));
            await services.Files.RegisterFileAsync(pdf);
            List<string?> shellPropertyChanges = [];
            vm.Shell.PropertyChanged += (_, args) => shellPropertyChanges.Add(args.PropertyName);

            await vm.RefreshSidebarPathsAsync();

            vm.FileSearchRoots.Should().ContainSingle();
            vm.FileSearchRoots.Single().RootPath.Should().Be(Path.GetFullPath(root));
            vm.FileSearchRoots.Single().FileCount.Should().Be(1);
            vm.FileSearchRoots.Single().AvailabilityText.Should().Be("可用");
            vm.HasFileSearchRoots.Should().BeTrue();
            vm.NoFileSearchRoots.Should().BeFalse();
            shellPropertyChanges.Should().Contain(nameof(LibraryShellViewModel.HasFileSearchRoots))
                .And.Contain(nameof(LibraryShellViewModel.NoFileSearchRoots));
        }
        finally
        {
            // The view model owns the host services and their SQLite connections; shut it down
            // before touching the database file so cleanup is ordered and failures stay visible.
            if (vm is not null)
            {
                await vm.DisposeAsync();
            }

            TestTempFileCleanup.DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public async Task MainWindowViewModel_rescans_file_search_roots_and_imports_new_pdfs_once()
    {
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ui-rescan-root-{Guid.NewGuid():N}"))
            .FullName;
        string database = Path.Combine(root, "ui.sqlite");
        string pdf = Path.Combine(root, "new-source.pdf");
        MainWindowViewModel? vm = null;
        try
        {
            File.Copy(TestFixtures.RealThreePagePdf, pdf);
            vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), database);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            HostServices services = await vm.ServicesAsync();
            await services.FileResolution.AddSearchRootAsync(SelectedRoot(root));

            Task<Result<FileSearchRootRescanSummary>> firstScan = vm.RescanFileSearchRootsAsync();
            Task<Result<FileSearchRootRescanSummary>> secondScan = vm.RescanFileSearchRootsAsync();
            Result<FileSearchRootRescanSummary>[] scans = await Task.WhenAll(firstScan, secondScan);

            scans.Should().OnlyContain(scan => scan.IsSuccess);
            scans.Sum(scan => scan.Value.ImportedPdfCount).Should().Be(1);
            scans.Sum(scan => scan.Value.SkippedKnownPdfCount).Should().BeGreaterThanOrEqualTo(1);
            // Issue #84: the catalog page is path-free, so the imported row is identified by its
            // primary document; the local file name is resolved separately by the device-local
            // lookup when a File column, selection or an explicit action needs it.
            vm.Shell.Items.Should().ContainSingle(item => !string.IsNullOrEmpty(item.DocumentInstanceId));
        }
        finally
        {
            if (vm is not null)
            {
                await vm.ShutdownAsync();
            }

            if (Directory.Exists(root))
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task MainWindowViewModel_logs_file_scan_and_file_watcher_events()
    {
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ui-scan-log-{Guid.NewGuid():N}"))
            .FullName;
        string database = Path.Combine(root, "ui.sqlite");
        string pdf = Path.Combine(root, "logged-source.pdf");
        MainWindowViewModel? vm = null;
        try
        {
            File.Copy(TestFixtures.RealThreePagePdf, pdf);
            CapturingLogger logger = new();
            vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard(), logger), database);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            HostServices services = await vm.ServicesAsync();
            await services.FileResolution.AddSearchRootAsync(SelectedRoot(root));

            Result<FileSearchRootRescanSummary> result = await vm.RescanFileSearchRootsAsync();

            result.IsSuccess.Should().BeTrue();
            logger.Messages.Should().Contain(message =>
                message.Operation == "file-scan" && message.Message.Contains("Rescan started") &&
                message.Message.Contains("trigger=manual"));
            logger.Messages.Should().Contain(message =>
                message.Operation == "file-scan" && message.Message.Contains("Root scan finished") &&
                message.Message.Contains(Path.GetFullPath(root)));
            logger.Messages.Should().Contain(message =>
                message.Operation == "file-scan" && message.Message.Contains("Rescan finished") &&
                message.Message.Contains("imported=1"));

            File.Copy(TestFixtures.RealThreePagePdf, Path.Combine(root, "watched.pdf"));
            bool sawWatcherLog = false;
            // Parallel test load can delay filesystem watcher delivery well past a couple of
            // seconds, so allow a generous window before declaring the watcher silent.
            for (int attempt = 0; attempt < 120 && !sawWatcherLog; attempt++)
            {
                await Task.Delay(250);
                sawWatcherLog = logger.Messages.Any(message => message.Operation == "file-watcher");
            }

            sawWatcherLog.Should().BeTrue("the file watcher should log changes under the search root");
        }
        finally
        {
            if (vm is not null)
            {
                await vm.ShutdownAsync();
            }

            if (Directory.Exists(root))
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void MainWindow_xaml_wires_toolbar_search_and_results_workspace()
    {
        string shellXaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml"));
        string searchXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "SearchResultsPage.axaml"));
        shellXaml.Should().Contain("RunToolbarSearchCommand");
        shellXaml.Should().Contain("ToolbarSearchQuery");
        shellXaml.Should().Contain("ToolbarSearchFilterPopup");
        searchXaml.Should().Contain("FullTextGrid");
        searchXaml.Should().NotContain("FilterRows");
    }

    [Fact]
    public void MainWindow_xaml_wires_ocr_queue_workspace()
    {
        string shellXaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml"));
        string queueXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "OcrQueuePage.axaml"));
        shellXaml.Should().Contain("OpenOcrQueueCommand");
        shellXaml.Should().Contain("OcrQueuePage");
        queueXaml.Should().Contain("StartCommand");
        queueXaml.Should().Contain("PauseGlobalCommand");
        queueXaml.Should().Contain("CancelCommand");
        queueXaml.Should().Contain("ClearFinishedCommand");
        queueXaml.Should().Contain("RetryFailedCommand");
        queueXaml.Should().Contain("IsEnabled=\"{Binding HasRetryableTasks}\"");
        queueXaml.Should().Contain("ActiveTaskRows");
        queueXaml.Should().Contain("FinishedTaskRows");
        queueXaml.Should().NotContain("StatusSummary");
        queueXaml.Should().NotContain("OCR 队列页面将在后续任务中接入");
    }

    [Fact]
    public void SearchResults_xaml_wires_search_unit_evidence_actions_only()
    {
        string shellXaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml"));
        string libraryXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "LibraryPage.axaml"));
        string searchXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "SearchResultsPage.axaml"));
        string codeBehind =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml.cs"));
        string searchCodeBehind =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views",
                "SearchResultsPage.axaml.cs"));
        shellXaml.Should().NotContain("复制证据 Markdown");
        shellXaml.Should().NotContain("导出证据 Markdown");
        libraryXaml.Should().NotContain("复制证据 Markdown");
        searchXaml.Should().Contain("OnCopySearchUnitEvidenceUriClick");
        searchXaml.Should().Contain("OnCopySearchUnitEvidenceMarkdownClick");
        searchXaml.Should().Contain("OnExportSearchUnitEvidenceMarkdownClick");
        searchXaml.Should().Contain("<ContextMenu>");
        codeBehind.Should().NotContain("SaveFilePickerAsync");
        codeBehind.Should().NotContain("OnExportEvidenceMarkdownClick");
        searchCodeBehind.Should().Contain("CopyVersionedUriForSearchUnitAsync");
        searchCodeBehind.Should().Contain("CopyEvidenceMarkdownForSearchUnitAsync");
        searchCodeBehind.Should().Contain("SaveFilePickerAsync");
        searchCodeBehind.Should().Contain("ExportEvidenceMarkdownToFileAsync");
    }

    [Fact]
    public void MainWindow_xaml_wires_item_editor_and_settings_sections()
    {
        string shellXaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml"));
        string editorXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "ItemEditorPage.axaml"));
        string settingsXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "SettingsPage.axaml"));
        shellXaml.Should().Contain("EditSelectedItemCommand");
        shellXaml.Should().Contain("DataType=\"{x:Type editor:ItemEditorViewModel}\"");
        shellXaml.Should().Contain("ItemEditorPage");
        editorXaml.Should().Contain("AddIdentifierCommand");
        editorXaml.Should().Contain("RegisterFileCommand");
        settingsXaml.Should().Contain("FileSearchRoot");
        settingsXaml.Should().Contain("{loc:Text NewOCRPreset}");
        settingsXaml.Should().Contain("{loc:Text PageAwareSearch}");
        settingsXaml.Should().Contain("MCP");
        settingsXaml.Should().Contain("Streamable HTTP");
        settingsXaml.Should().Contain("{loc:Text CommandLinePatchouliCli}");
        settingsXaml.Should().Contain("AddCliToPathCommand");
        settingsXaml.Should().Contain("RemoveCliFromPathCommand");
        settingsXaml.Should().NotContain("Shell 沙箱");
        settingsXaml.Should().NotContain("ForceRestartShellSandboxCommand");
        settingsXaml.Should().NotContain("ShellSandboxStatusText");
        settingsXaml.Should().NotContain("SSE（默认）");
        settingsXaml.Should().NotContain("普通 JSON-RPC");
    }

    [Fact]
    public async Task ExportEvidenceMarkdownToFile_without_versioned_uri_reports_validation_error()
    {
        MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());

        await vm.ExportEvidenceMarkdownToFileAsync("",
            Path.Combine(Path.GetTempPath(), $"evidence-{Guid.NewGuid():N}.md"));

        vm.SearchEvidence.Output.Should().Contain("validation_failed");
        vm.Status.Should().Contain("版本化证据 URI");
    }

    [Fact]
    public async Task MainWindowViewModel_auto_starts_mcp_http_server_and_reports_status()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-mcp-{Guid.NewGuid():N}.sqlite");
        int port = GetFreeTcpPort();
        MainWindowViewModel vm = WithRuntimeDatabasePath(
            CreateMainWindow(new FakeClipboard(), autoStartMcpServer: true, mcpPort: port), path);
        try
        {
            HostServices services = await vm.ServicesAsync();
            Result<McpServerSettings> settings = await services.McpSettings.GetSettingsAsync();
            settings.IsSuccess.Should().BeTrue();
            await vm.StopMcpServerAsync();
            await services.McpSettings.SaveSettingsAsync(settings.Value with { Port = port });
            await vm.StartMcpServerAsync();

            vm.McpEndpoint.Should().Be($"http://localhost:{port}/mcp");
            vm.McpStatusText.Should().Be("MCP: 运行中");
            vm.McpStatusDetail.Should().Be("连接数: 0 / 0");
            using HttpClient http = new();
            string health = await http.GetStringAsync($"http://localhost:{port}/health");
            health.Should().Contain("ok");
        }
        finally
        {
            await vm.StopMcpServerAsync();
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task MainWindowViewModel_can_prepare_services_without_starting_mcp()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-mcp-deferred-{Guid.NewGuid():N}.sqlite");
        MainWindowViewModel vm = WithRuntimeDatabasePath(
            CreateMainWindow(new FakeClipboard(), autoStartMcpServer: true), path);
        try
        {
            await vm.ServicesAsync(false);

            vm.McpServerRunning.Should().BeFalse();
        }
        finally
        {
            await vm.StopMcpServerAsync();
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task QueueViewModel_enqueue_mock_adds_active_task_row_and_reports_status()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-queue-{Guid.NewGuid():N}.sqlite");
        MainWindowViewModel? vm = null;
        HeadlessUnitTestSession session = headless.Session;
        try
        {
            await session.Dispatch(async () =>
            {
                try
                {
                    vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
                    await vm.OpenDatabaseCommand.ExecuteAsync();
                    await vm.Library.CreateCommand.ExecuteAsync();
                    IOcrQueueScheduler queue =
                        (await (await vm.ServicesAsync()).GetOcrQueueAsync()).Value;
                    await queue.PauseAsync(OcrPauseScope.Global);
                    vm.OcrQueue.StartObserving();
                    await vm.OcrQueue.EnqueueTestCommand.ExecuteAsync();
                    await vm.OcrQueue.RefreshAsync();

                    vm.Status.Should().Contain("已加入模拟 OCR 任务");
                    vm.OcrQueue.ActiveTaskRows.Should().ContainSingle();
                    vm.OcrQueue.FinishedTaskRows.Should().BeEmpty();
                    vm.Status.ToLowerInvariant().Should().NotContain("secret");
                    return true;
                }
                finally
                {
                    if (vm is not null)
                    {
                        await vm.ShutdownAsync();
                    }
                }
            }, CancellationToken.None);
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task QueueViewModel_refresh_splits_active_and_finished_rows()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-queue-{Guid.NewGuid():N}.sqlite");
        MainWindowViewModel? vm = null;
        HeadlessUnitTestSession session = headless.Session;
        try
        {
            await session.Dispatch(async () =>
            {
                try
                {
                    vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
                    await vm.OpenDatabaseCommand.ExecuteAsync();
                    await vm.Library.CreateCommand.ExecuteAsync();
                    IOcrQueueScheduler queue =
                        (await (await vm.ServicesAsync()).GetOcrQueueAsync()).Value;
                    await queue.PauseAsync(OcrPauseScope.Global);
                    vm.OcrQueue.StartObserving();
                    await vm.OcrQueue.EnqueueTestCommand.ExecuteAsync();
                    await vm.OcrQueue.EnqueueTestCommand.ExecuteAsync();
                    await vm.OcrQueue.RefreshAsync();

                    vm.OcrQueue.ActiveTaskRows.Should().HaveCount(2);
                    vm.OcrQueue.HasActiveTasks.Should().BeTrue();
                    vm.OcrQueue.NoActiveTasks.Should().BeFalse();
                    vm.OcrQueue.HasRetryableTasks.Should().BeFalse();
                    vm.OcrQueue.ActiveTabHeader.Should().Be("进行中 (2)");
                    vm.OcrQueue.ActiveTaskRows.Should()
                        .OnlyContain(row => row.State == OcrQueueTaskState.Queued);

                    await vm.OcrQueue.ActiveTaskRows.First().CancelCommand.ExecuteAsync();
                    await vm.OcrQueue.RefreshAsync();

                    vm.OcrQueue.ActiveTaskRows.Should().ContainSingle();
                    vm.OcrQueue.FinishedTaskRows.Should()
                        .ContainSingle(row => row.State == OcrQueueTaskState.Cancelled);
                    vm.OcrQueue.FinishedTabHeader.Should().Be("已完成 (1)");
                    vm.OcrQueue.HasRetryableTasks.Should().BeFalse();
                    vm.Status.Should().Contain("已请求取消任务");
                    return true;
                }
                finally
                {
                    if (vm is not null)
                    {
                        await vm.ShutdownAsync();
                    }
                }
            }, CancellationToken.None);
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task QueueViewModel_start_pause_resume_stop_update_summary_and_toggles()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-queue-{Guid.NewGuid():N}.sqlite");
        MainWindowViewModel? vm = null;
        HeadlessUnitTestSession session = headless.Session;
        try
        {
            await session.Dispatch(async () =>
            {
                try
                {
                    vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
                    await vm.OpenDatabaseCommand.ExecuteAsync();
                    await vm.Library.CreateCommand.ExecuteAsync();
                    vm.OcrQueue.StartObserving();
                    await vm.OcrQueue.StartCommand.ExecuteAsync();
                    await vm.OcrQueue.RefreshAsync();
                    vm.OcrQueue.StatusSummary.Should().Contain("运行中");
                    vm.OcrQueue.IsQueueRunning.Should().BeTrue();
                    await vm.OcrQueue.PauseGlobalCommand.ExecuteAsync();
                    await vm.OcrQueue.RefreshAsync();
                    vm.OcrQueue.StatusSummary.Should().Contain("已暂停");
                    vm.OcrQueue.IsGloballyPaused.Should().BeTrue();
                    await vm.OcrQueue.ResumeGlobalCommand.ExecuteAsync();
                    await vm.OcrQueue.RefreshAsync();
                    vm.OcrQueue.IsGloballyPaused.Should().BeFalse();
                    await vm.OcrQueue.StopCommand.ExecuteAsync();
                    await vm.OcrQueue.RefreshAsync();
                    vm.OcrQueue.StatusSummary.Should().Contain("已停止");
                    vm.OcrQueue.IsQueueRunning.Should().BeFalse();
                    return true;
                }
                finally
                {
                    if (vm is not null)
                    {
                        await vm.ShutdownAsync();
                    }
                }
            }, CancellationToken.None);
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task QueueViewModel_mock_task_execution_records_progress_snapshot_and_finished_time()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-queue-{Guid.NewGuid():N}.sqlite");
        MainWindowViewModel? vm = null;
        HeadlessUnitTestSession session = headless.Session;
        try
        {
            await session.Dispatch(async () =>
            {
                try
                {
                    vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
                    await vm.OpenDatabaseCommand.ExecuteAsync();
                    await vm.Library.CreateCommand.ExecuteAsync();
                    IOcrQueueScheduler queue = (await (await vm.ServicesAsync()).GetOcrQueueAsync()).Value;

                    // The mock preset/document ids do not resolve, so the task fails fast —
                    // but the executor still emits its simulated stage reports first.
                    OcrQueueTask task = (await queue.EnqueueTestPagesAsync(DocumentInstanceId.New(),
                        OcrPresetId.New(),
                        [PageId.New()], OcrQueuePriority.UserStartedDocument)).Value;
                    await queue.StartAsync();
                    await queue.WaitForIdleAsync();
                    vm.OcrQueue.StartObserving();
                    await vm.OcrQueue.RefreshAsync();

                    OcrTaskProgressReport? snapshot = queue.GetTaskProgress(task.TaskId);
                    snapshot.Should().NotBeNull();
                    snapshot!.Stage.Should().Be(OcrTaskStage.Preparing);
                    queue.GetTaskFinishedAt(task.TaskId).Should().NotBeNull();
                    vm.OcrQueue.ActiveTaskRows.Should().BeEmpty();
                    vm.OcrQueue.FinishedTaskRows.Should().ContainSingle();
                    vm.OcrQueue.HasRetryableTasks.Should().BeTrue();

                    await queue.StopAsync();
                    return true;
                }
                finally
                {
                    if (vm is not null)
                    {
                        await vm.ShutdownAsync();
                    }
                }
            }, CancellationToken.None);
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Queue_task_view_model_formats_page_recognition_progress()
    {
        OcrQueueTaskId taskId = OcrQueueTaskId.New();
        QueueTaskData task = new(
            taskId,
            LibraryId.New(),
            DocumentInstanceId.New(),
            OcrPresetId.New(),
            [PageId.New(), PageId.New()],
            OcrQueueTaskKind.Document,
            OcrEngineIds.NdlKoten,
            OcrAdapterKind.LocalLibrary,
            null,
            OcrQueuePriority.BatchCollection,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            OcrQueueTaskState.Running,
            0,
            3,
            null,
            null,
            null,
            null,
            null,
            0,
            0,
            null,
            true,
            null,
            OcrQueueSource.Unknown,
            null);
        QueueStageData stage = new(taskId, OcrTaskStage.Recognizing, 0.5, "pages:1/2", null);
        OcrQueueTaskViewModel row = new(
            task,
            "NDL progress",
            new OcrQueueViewModel(CreateMainWindow()),
            null,
            stage,
            null,
            DateTimeOffset.UtcNow);

        row.ProgressValue.Should().Be(42.5,
            "page recognition owns the 0-85% band before import, adoption, and indexing");
        row.StageText.Should().Be("逐页识别 · 1/2 页");
    }

    [Fact]
    public async Task QueueViewModel_clear_finished_empties_history()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-queue-{Guid.NewGuid():N}.sqlite");
        MainWindowViewModel? vm = null;
        HeadlessUnitTestSession session = headless.Session;
        try
        {
            await session.Dispatch(async () =>
            {
                try
                {
                    vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
                    await vm.OpenDatabaseCommand.ExecuteAsync();
                    await vm.Library.CreateCommand.ExecuteAsync();
                    IOcrQueueScheduler queue = (await (await vm.ServicesAsync()).GetOcrQueueAsync()).Value;

                    OcrQueueTask task = (await queue.EnqueueTestPagesAsync(DocumentInstanceId.New(),
                        OcrPresetId.New(),
                        [PageId.New()], OcrQueuePriority.UserStartedDocument)).Value;
                    await queue.StartAsync();
                    await queue.WaitForIdleAsync();
                    vm.OcrQueue.StartObserving();
                    await vm.OcrQueue.RefreshAsync();
                    vm.OcrQueue.HasFinishedTasks.Should().BeTrue();

                    await vm.OcrQueue.ClearFinishedCommand.ExecuteAsync();

                    vm.OcrQueue.FinishedTaskRows.Should().BeEmpty();
                    vm.OcrQueue.HasFinishedTasks.Should().BeFalse();
                    (await queue.GetTaskAsync(task.TaskId)).IsFailure.Should().BeTrue();
                    queue.GetTaskProgress(task.TaskId).Should().BeNull();
                    queue.GetTaskFinishedAt(task.TaskId).Should().BeNull();

                    await queue.StopAsync();
                    return true;
                }
                finally
                {
                    if (vm is not null)
                    {
                        await vm.ShutdownAsync();
                    }
                }
            }, CancellationToken.None);
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Logical_page_ocr_service_runs_region_ocr_through_the_queue()
    {
        DocumentInstanceId documentInstanceId = DocumentInstanceId.New();
        PageId pageId = PageId.New();
        StubLogicalPageTrees trees = new(documentInstanceId, pageId);
        RecordingRegionEngine engine = new(documentInstanceId, pageId, trees.RegionRevisionId);
        OcrQueueTaskExecutor executor = new(engine);
        OcrQueueScheduler scheduler = new(LibraryId.New(), new FixedClock(DateTimeOffset.UtcNow), executor,
            loopInterval: TimeSpan.FromMilliseconds(10));
        QueuedOcrRunCoordinator facade = new(scheduler, engine);
        LogicalPageOcrService service = new(facade, trees);
        LogicalPageOcrTarget target = new(trees.LogicalPageBoxId, new NormalizedBBox(.1, .2, .3, .4));

        Result<LogicalPageOcrResult> result = await service.RunAsync(
            documentInstanceId, engine.Run.PresetId, pageId, [target]);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Value.RegionRunIds.Should().Equal(engine.Run.OcrRunId);
        engine.Calls.Should().Equal("region");
        OcrQueueTask task = (await scheduler.ListTasksAsync(new OcrQueueTaskFilter())).Value.Single();
        task.TaskKind.Should().Be(OcrQueueTaskKind.Region);
        task.State.Should().Be(OcrQueueTaskState.Succeeded);
        task.RunId.Should().Be(engine.Run.OcrRunId);
        task.RegionBBox.Should().Be(target.BBox);
    }

    [Fact]
    public async Task Library_quick_fill_ocr_enqueues_missing_text_as_batch_task_visible_on_queue_board()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-queue-real-{Guid.NewGuid():N}.sqlite");
        string pdf = Path.Combine(Path.GetTempPath(), $"ui-queue-real-{Guid.NewGuid():N}.pdf");
        MainWindowViewModel? vm = null;
        HeadlessUnitTestSession session = headless.Session;
        try
        {
            await session.Dispatch(async () =>
            {
                try
                {
                    File.Copy(TestFixtures.RealThreePagePdf, pdf);
                    vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
                    await vm.OpenDatabaseCommand.ExecuteAsync();
                    await vm.Library.CreateCommand.ExecuteAsync();
                    HostServices services = await vm.ServicesAsync();
                    PdfImportResult import =
                        await services.PdfImport.ImportPdfAsync(
                            new PdfImportRequest(pdf, "Queued OCR Item", null, 1));
                    import.Success.Should().BeTrue(import.ErrorMessage);
                    await vm.Shell.RefreshItemsAsync();
                    vm.Shell.MinerUToken = "token";
                    await vm.OcrQueue.PauseGlobalCommand.ExecuteAsync();

                    // Exercise real document enqueue without local model/schema dependencies.
                    // MinerU's built-in routing is deterministic here; the paused queue never calls HTTP.
                    OcrPreset preset = (await Task.Run(() => services.OcrPresets.CreatePresetAsync(
                            "Quick-fill test", null, OcrEngineIds.MinerU, OcrModelIds.MinerUDefault, null, "{}", true)))
                        .Value;
                    Result selectionSaved = await Task.Run(() => services.OcrSelections.SaveSelectionsAsync(
                        new Dictionary<OcrScope, OcrPresetId?> { [OcrScope.Document] = preset.PresetId }));
                    selectionSaved.IsSuccess.Should().BeTrue(selectionSaved.ErrorMessage);

                    await vm.Shell.QuickFillOcrCommand.ExecuteAsync();
                    vm.OcrQueue.StartObserving();
                    await vm.OcrQueue.RefreshAsync();

                    vm.Status.Should().Contain("快速补全 OCR：成功入队 1，失败 0，无可用文档源 0。");
                    vm.OcrQueue.StatusSummary.Should().Contain("运行中");
                    vm.OcrQueue.ActiveTaskRows.Should().ContainSingle();
                    OcrQueueTaskViewModel row = vm.OcrQueue.ActiveTaskRows.Single();
                    row.DocumentTitle.Should().Be("Queued OCR Item");
                    row.Kind.Should().Be(OcrQueueTaskKind.Document);
                    row.Priority.Should().Be(OcrQueuePriority.BatchCollection);
                    row.PageCount.Should().Be(1);

                    await vm.OcrQueue.StopCommand.ExecuteAsync();
                    return true;
                }
                finally
                {
                    // Each Dispatch rebuilds the headless application/dispatcher. Drain this
                    // VM before leaving its own dispatch, not in a second, reset application.
                    if (vm is not null)
                    {
                        await vm.ShutdownAsync();
                    }
                }
            }, CancellationToken.None);
        }
        finally
        {
            if (File.Exists(pdf))
            {
                File.Delete(pdf);
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Queue_terminal_failure_updates_status_bar_and_library_item_immediately()
    {
        string root = Directory
            .CreateDirectory(Path.Combine(Path.GetTempPath(), $"ui-queue-failure-{Guid.NewGuid():N}"))
            .FullName;
        string path = Path.Combine(root, "failure.sqlite");
        string pdf = Path.Combine(root, "failure.pdf");
        MainWindowViewModel? vm = null;
        HeadlessUnitTestSession session = headless.Session;
        try
        {
            await session.Dispatch(async () =>
            {
                try
                {
                    File.Copy(TestFixtures.RealThreePagePdf, pdf);
                    vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
                    await vm.OpenDatabaseCommand.ExecuteAsync();
                    await vm.Library.CreateCommand.ExecuteAsync();
                    HostServices services = await vm.ServicesAsync();
                    PdfImportResult import =
                        await services.PdfImport.ImportPdfAsync(new PdfImportRequest(pdf, "Failed queue item", null,
                            1));
                    await vm.Shell.RefreshItemsAsync();
                    LibraryItemViewModel item = vm.Shell.Items.Single();
                    LibraryMetadata library = (await services.Library.GetCurrentLibraryAsync()).Value;
                    OcrQueueTask task = new(
                        OcrQueueTaskId.New(), library.LibraryId, DocumentInstanceId.Parse(item.DocumentInstanceId!),
                        OcrPresetId.New(), [PageId.New()], OcrQueueTaskKind.Document, OcrEngineIds.MinerU,
                        OcrAdapterKind.CloudApi, ProviderIds.MinerU, OcrQueuePriority.UserStartedDocument,
                        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, OcrQueueTaskState.Failed, 1, 1, null,
                        "upload_url_failed", "MinerU rejected model_version", null);

                    vm.OcrQueue.ObserveQueue((await vm.UseCasesAsync()).OcrQueue);
                    IOcrQueueScheduler nativeQueue = (await services.GetOcrQueueAsync()).Value;
                    // Emit from the native producer: the real host adapter must translate once before the typed UI handler.
                    typeof(OcrQueueScheduler).GetMethod("OnChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(nativeQueue, [task, OcrQueueChangeKind.Updated]);

                    vm.StatusIsError.Should().BeTrue();
                    vm.Status.Should().Contain("MinerU rejected model_version");
                    await vm.Shell.ApplyDocumentChangeSetAsync([task.DocumentInstanceId]);
                    item.OcrIndexState.Should().Be("no_ocr");
                    item.OcrStatus.Should().Be(item.OcrIndexStateDetail);
                    return true;
                }
                finally
                {
                    // Each Dispatch rebuilds the headless application/dispatcher. Drain this
                    // VM before leaving its own dispatch, not in a second, reset application.
                    if (vm is not null)
                    {
                        await vm.ShutdownAsync();
                    }
                }
            }, CancellationToken.None);
        }
        finally
        {
            // The session is owned by the collection fixture: per-case cleanup ends after the
            // view model's shutdown dispatch and the temp directory removal.
            TestTempFileCleanup.DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public void OcrQueueViewModel_has_no_fixed_period_polling_loop()
    {
        Type queueType = typeof(OcrQueueViewModel);
        queueType.GetField("_autoRefresh", BindingFlags.Instance | BindingFlags.NonPublic).Should().BeNull(
            "OCR queue refresh must be subscription-driven, not a fixed-period polling loop");
        queueType.GetMethod("RunAutoRefreshLoopAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            .Should().BeNull("OCR queue refresh must be subscription-driven, not a fixed-period polling loop");
        queueType.GetMethod("EnsureAutoRefreshLoop", BindingFlags.Instance | BindingFlags.NonPublic)
            .Should().BeNull("OCR queue refresh must be subscription-driven, not a fixed-period polling loop");
        queueType.GetField("_scheduledRefresh", BindingFlags.Instance | BindingFlags.NonPublic).Should().NotBeNull(
            "the event-driven coalesced refresh tick must remain so bursts of queue events collapse into one refresh");
    }

    [Fact]
    public async Task Queue_terminal_success_refreshes_only_the_affected_row_in_place()
    {
        string path = _settings.CreateDatabasePath("ui-queue-success");
        string pdf = Path.Combine(Path.GetTempPath(), $"ui-queue-success-{Guid.NewGuid():N}.pdf");
        HeadlessUnitTestSession session = headless.Session;
        try
        {
            await session.Dispatch(async () =>
            {
                File.Copy(TestFixtures.RealThreePagePdf, pdf);
                MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
                await vm.OpenDatabaseCommand.ExecuteAsync();
                await vm.Library.CreateCommand.ExecuteAsync();
                HostServices services = await vm.ServicesAsync();
                PdfImportResult import =
                    await services.PdfImport.ImportPdfAsync(new PdfImportRequest(pdf, "Affected Item", null, 1));
                import.Success.Should().BeTrue(import.ErrorMessage);
                await vm.Shell.RefreshItemsAsync();
                LibraryItemViewModel item = vm.Shell.Items.Single();
                LibraryItemViewModel originalInstance = item;

                // Simulate the DB-side effects a terminal OCR run publishes (new title, search
                // units) without going through the UI; the shell must reconcile them incrementally.
                using (SqliteConnection connection = services.ConnectionFactory.CreateConnection())
                {
                    connection.Open();
                    connection.Execute(
                        "update items set title = @Title where item_id = @ItemId;",
                        new { Title = "OCR Updated Affected Item", ItemId = item.ItemId });
                }

                OcrQueueTask task = new(
                    OcrQueueTaskId.New(), (await services.Library.GetCurrentLibraryAsync()).Value.LibraryId,
                    DocumentInstanceId.Parse(item.DocumentInstanceId!), OcrPresetId.New(), [PageId.New()],
                    OcrQueueTaskKind.Document, OcrEngineIds.MinerU, OcrAdapterKind.CloudApi, ProviderIds.MinerU,
                    OcrQueuePriority.UserStartedDocument, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                    OcrQueueTaskState.Succeeded, 1, 1, null, null, null, null, OcrRunId.New());

                vm.OcrQueue.ObserveQueue((await vm.UseCasesAsync()).OcrQueue);
                IOcrQueueScheduler nativeQueue = (await services.GetOcrQueueAsync()).Value;
                // Reflection belongs at the native producer boundary, NEVER at the typed consumer.
                typeof(OcrQueueScheduler).GetMethod("OnChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(nativeQueue, [task, OcrQueueChangeKind.Updated]);

                item.Title.Should().Be("OCR Updated Affected Item",
                    "terminal OCR must apply the affected library row from the database");
                vm.Shell.Items.Should().ContainSingle();
                vm.Shell.Items.Single().Should().BeSameAs(originalInstance,
                    "terminal OCR must update the affected row in place, never clear and rebuild the whole Library");
            }, CancellationToken.None);
        }
        finally
        {
            if (File.Exists(pdf))
            {
                File.Delete(pdf);
            }
        }
    }

    [Fact]
    public void Search_menu_exposes_rewrite_toggle_and_settings_deep_link()
    {
        string xaml = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "MainWindow.axaml"));

        xaml.Should().Contain("Header=\"{loc:Text EnableQueryRewriting}\"");
        xaml.Should().Contain("IsChecked=\"{Binding QueryRewriteEnabled, Mode=TwoWay}\"");
        xaml.Should().Contain("Command=\"{Binding OpenSearchRewriteSettingsCommand}\"");
        xaml.Should().Contain("Header=\"{loc:Text RebuildFullTextIndex}\"");
    }

    [Fact]
    public async Task Query_rewrite_menu_toggle_loads_and_persists_through_the_service()
    {
        string path = _settings.CreateDatabasePath("ui-rewrite-toggle");
        MainWindowViewModel? first = null;
        MainWindowViewModel? reloaded = null;
        try
        {
            first = WithRuntimeDatabasePath(CreateMainWindow(), path);
            await first.OpenDatabaseCommand.ExecuteAsync();
            await first.Library.CreateCommand.ExecuteAsync();
            Result rewriteOff = await (await first.ServicesAsync()).SearchProfiles.SetRewriteEnabledAsync(false);
            rewriteOff.IsSuccess.Should().BeTrue(rewriteOff.ErrorMessage);

            // Both view models stay alive against the same database file: the persisted value
            // must be visible to a second owner while the first still exists.
            reloaded = WithRuntimeDatabasePath(CreateMainWindow(), path);
            await reloaded.OpenDatabaseCommand.ExecuteAsync();
            reloaded.QueryRewriteEnabled.Should().BeFalse();

            await reloaded.SetQueryRewriteEnabledAsync(true);
            reloaded.QueryRewriteEnabled.Should().BeTrue();
            (await (await reloaded.ServicesAsync()).SearchProfiles.GetSearchSettingsAsync()).Value.RewriteEnabled
                .Should().BeTrue();

            await reloaded.SetQueryRewriteEnabledAsync(false);
            reloaded.QueryRewriteEnabled.Should().BeFalse();
            (await (await reloaded.ServicesAsync()).SearchProfiles.GetSearchSettingsAsync()).Value.RewriteEnabled
                .Should().BeFalse();
        }
        finally
        {
            // Both owners hold services and pooled connections on this database; shut them down
            // in reverse order before deleting the file.
            if (reloaded is not null)
            {
                await reloaded.DisposeAsync();
            }

            if (first is not null)
            {
                await first.DisposeAsync();
            }

            TestTempFileCleanup.DeleteFileWithRetry(path);
        }
    }

    [Fact]
    public async Task Query_rewrite_toggle_reverts_and_reports_when_persist_fails()
    {
        string path = _settings.CreateDatabasePath("ui-rewrite-revert");
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            vm.QueryRewriteEnabled.Should().BeFalse();

            await vm.SetQueryRewriteEnabledAsync(true);

            vm.QueryRewriteEnabled.Should().BeFalse();
            vm.StatusIsError.Should().BeTrue();
            vm.Status.Should().Contain("查询重写设置保存失败");
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Search_rewrite_settings_is_registered_and_deep_linkable()
    {
        string path = _settings.CreateDatabasePath("ui-rewrite-registration");
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();

            NavCategoryViewModel category = vm.Settings.Categories
                .Single(c => c.Content is SettingsSectionGroupViewModel group &&
                             group.Entries.Any(entry =>
                                 ReferenceEquals(entry.Content, vm.Settings.SearchRewriteSettings)));
            category.Title.Should().Be("搜索");
            category.IconName.Should().Be("Search");

            await vm.OpenSearchRewriteSettingsCommand.ExecuteAsync();

            vm.Settings.ActiveCategory.Should().BeSameAs(category);
            vm.ShowSettingsTab.Should().BeTrue();
            vm.Settings.SearchRewriteSettings.Status.Should().Be("已加载");
            vm.Settings.ActiveTabbedGroup!.ActiveEntry.Id.Should().Be("search_rewrite");
            await vm.Settings.SelectSectionAsync("search_awareness");
            vm.Settings.ActiveCategory.Should().BeSameAs(category);
            vm.Settings.ActiveTabbedGroup.ActiveEntry.Content.Should()
                .BeSameAs(vm.Settings.SearchAwarenessSettings);
            await vm.OpenSearchRewriteSettingsCommand.ExecuteAsync();
            vm.Settings.ActiveTabbedGroup.ActiveEntry.Id.Should().Be("search_rewrite");
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Search_rewrite_settings_tracks_dirty_save_and_discard()
    {
        string path = _settings.CreateDatabasePath("ui-rewrite-dirty");
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            SearchRewriteSettingsViewModel section = vm.Settings.SearchRewriteSettings;
            await section.LoadAsync();
            section.Rules.Should().BeEmpty();
            section.IsDirty.Should().BeFalse();

            section.AddRuleCommand.Execute(null);
            section.Rules.Should().ContainSingle();
            section.IsDirty.Should().BeTrue();
            section.SaveState.Should().Be(SettingsSaveState.Dirty);

            SearchRewriteRuleRowViewModel row = section.Rules[0];
            row.SelectedScope.Label.Should().Be("全局");
            row.SelectedRuleType.Value.Should().Be(SearchRuleType.Literal);
            row.Enabled.Should().BeTrue();
            row.SelectedRuleType = section.RuleTypeOptions.Single(o => o.Value == SearchRuleType.Synonym);
            row.Pattern = "臺灣";
            row.Replacement = "台湾";
            row.Note = "ui";

            await section.SaveAsync();

            section.IsDirty.Should().BeFalse();
            section.SaveState.Should().Be(SettingsSaveState.Saved);
            section.Rules.Should().ContainSingle();
            section.Rules[0].Pattern.Should().Be("臺灣");
            section.Rules[0].Replacement.Should().Be("台湾");
            section.Rules[0].SelectedRuleType.Value.Should().Be(SearchRuleType.Synonym);
            section.Rules[0].Enabled.Should().BeTrue();

            HostServices services = await vm.ServicesAsync();
            Result<IReadOnlyList<SearchRewriteRule>> stored =
                await services.SearchProfiles.ListRulesAsync(null, true);
            stored.Value.Should().ContainSingle(rule =>
                rule.Pattern == "臺灣" && rule.Replacement == "台湾" && rule.RuleType == SearchRuleType.Synonym);

            // The enabled checkbox is dirty-tracked, so toggling it alone keeps the section dirty until save.
            section.Rules[0].Enabled = false;
            section.IsDirty.Should().BeTrue();
            await section.SaveAsync();
            (await services.SearchProfiles.ListRulesAsync(null, true)).Value.Should().ContainSingle()
                .Which.Enabled.Should().BeFalse();

            // Discard restores the last persisted state.
            section.Rules[0].Replacement = "臺灣";
            section.IsDirty.Should().BeTrue();
            await section.DiscardAsync();
            section.IsDirty.Should().BeFalse();
            section.Rules[0].Replacement.Should().Be("台湾");

            // Deleting a row commits on save and removes the rule from the library.
            section.Rules[0].DeleteCommand.Execute(null);
            section.Rules.Should().BeEmpty();
            section.IsDirty.Should().BeTrue();
            await section.SaveAsync();

            section.IsDirty.Should().BeFalse();
            (await services.SearchProfiles.ListRulesAsync(null, true)).Value.Should().BeEmpty();
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Search_rewrite_settings_row_handles_null_values_without_nre()
    {
        MainWindowViewModel vm = CreateMainWindow();
        SearchRewriteSettingsViewModel section = vm.Settings.SearchRewriteSettings;
        section.AddRuleCommand.Execute(null);
        SearchRewriteRuleRowViewModel row = section.Rules[0];

        row.Pattern = null!;
        row.Replacement = null!;
        row.Note = null!;

        row.Pattern.Should().Be("");
        row.Replacement.Should().Be("");
        row.Note.Should().Be("");

        HostServices services = await vm.ServicesAsync();
        Result committed = await row.CommitAsync(services);
        committed.IsFailure.Should().BeTrue();
        committed.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task Search_rewrite_settings_commits_opencc_rule_and_previews_plan()
    {
        string path = _settings.CreateDatabasePath("ui-rewrite-opencc");
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            SearchRewriteSettingsViewModel section = vm.Settings.SearchRewriteSettings;
            await section.LoadAsync();

            section.AddRuleCommand.Execute(null);
            SearchRewriteRuleRowViewModel row = section.Rules[0];
            row.SelectedRuleType = section.RuleTypeOptions.Single(o => o.Value == SearchRuleType.SimplifiedTraditional);
            row.IsOpenccRule.Should().BeTrue();
            row.Pattern.Should().Be(OpenccConfigs.S2T);
            row.Priority = 10;

            await section.SaveAsync();

            section.SaveState.Should().Be(SettingsSaveState.Saved);
            section.Rules.Should().ContainSingle();
            section.Rules[0].IsOpenccRule.Should().BeTrue();
            section.Rules[0].Pattern.Should().Be(OpenccConfigs.S2T);

            HostServices services = await vm.ServicesAsync();
            Result<IReadOnlyList<SearchRewriteRule>> stored =
                await services.SearchProfiles.ListRulesAsync(null, true);
            stored.Value.Should().ContainSingle(rule =>
                rule.RuleType == SearchRuleType.SimplifiedTraditional && rule.Pattern == OpenccConfigs.S2T);

            section.PreviewQuery = "台湾史";
            await section.PreviewCommand.ExecuteAsync();
            section.PreviewIsError.Should().BeFalse(section.PreviewSummary);
            section.PreviewExpandedQueries.Should().Contain("臺灣史");
            section.PreviewSummary.Should().Contain("原查询：台湾史");
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Shell_refresh_lists_imported_items()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-shell-{Guid.NewGuid():N}.sqlite");
        string pdf = Path.Combine(Path.GetTempPath(), $"ui-shell-{Guid.NewGuid():N}.pdf");
        MainWindowViewModel? vm = null;
        try
        {
            File.Copy(TestFixtures.RealThreePagePdf, pdf);
            vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            HostServices services = await vm.ServicesAsync();
            PdfImportResult import =
                await services.PdfImport.ImportPdfAsync(new PdfImportRequest(pdf, "Shell Item", null, 1));
            import.Success.Should().BeTrue(import.ErrorMessage);

            await vm.Shell.RefreshItemsAsync();

            vm.Shell.Items.Should().ContainSingle(item => item.Title == "Shell Item");
            vm.Shell.Items.Single().RunOcrCommand.Should().NotBeNull();
        }
        finally
        {
            if (vm is not null)
            {
                await vm.ShutdownAsync();
            }

            TestTempFileCleanup.DeleteFileWithRetry(pdf);
            TestTempFileCleanup.DeleteFileWithRetry(path);
        }
    }

    [Fact]
    public async Task Shell_run_ocr_without_token_reports_recoverable_error()
    {
        string settingsPath = WriteSettingsFile("");
        try
        {
            MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: settingsPath);
            vm.UpdateAppOptions(vm.AppOptions with
            {
                OcrEngines = new OcrEnginesAppSettings(OcrEngineIds.MinerU, OcrEngineIds.MinerU, OcrEngineIds.MinerU)
            });
            // Preset selection is library-scoped; the credential gate runs only after a
            // resolvable preset, so the shell needs a real library first.
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            LibraryItemViewModel item = new(
                "item-1",
                "Needs OCR",
                "book",
                "",
                "",
                "",
                null,
                "doc-1",
                null,
                "needs-ocr.pdf",
                "D:/tmp/needs-ocr.pdf",
                0,
                0,
                "not_indexed",
                _ => Task.CompletedTask,
                _ => Task.CompletedTask);

            await vm.Shell.RunOcrForItemAsync(item);

            vm.Shell.SelectedItem.Should().Be(item);
            vm.Shell.SelectedItem!.OcrIndexState.Should().Be("no_ocr");
            vm.Shell.SelectedItem.OcrStatus.Should().Be(vm.Shell.SelectedItem.OcrIndexStateDetail);
            vm.IsSettingsVisible.Should().BeTrue();
            vm.ShowSettingsTab.Should().BeTrue();
            await vm.Settings.OcrEngineCatalog.LoadAsync();
            vm.Settings.OcrEngineCatalog.Components.Should()
                .ContainSingle(row => row.IsBuiltIn).Subject.StatusText.Should().Contain("未配置");
            vm.Status.Should().Contain("MinerU API token");
        }
        finally
        {
            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }
        }
    }

    [Fact]
    public async Task OpenDatabase_prefers_provider_credential_over_appsettings_token()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-shell-{Guid.NewGuid():N}.sqlite");
        string settingsPath = WriteSettingsFile("fallback-token");
        try
        {
            await using MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: settingsPath)
                { RuntimeDatabasePath = path };
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            HostServices services = await vm.ServicesAsync();
            Result<ProviderCredentialMetadata> saved =
                await services.Credentials.SaveAsync(ProviderIds.MinerU, "MinerU API token",
                    "provider-token");
            saved.IsSuccess.Should().BeTrue(saved.ErrorMessage);
            await vm.ShutdownAsync();

            await using MainWindowViewModel reloaded = new(new FakeClipboard(), settingsPath: settingsPath)
                { RuntimeDatabasePath = path };
            await reloaded.OpenDatabaseCommand.ExecuteAsync();

            reloaded.Shell.MinerUToken.Should().Be("provider-token");
        }
        finally
        {
            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Invalid_settings_are_reported_in_the_status_bar()
    {
        string settingsPath = Path.Combine(Path.GetTempPath(), $"ui-invalid-settings-{Guid.NewGuid():N}.json");
        File.WriteAllText(settingsPath, "{ invalid json");
        try
        {
            MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: settingsPath);

            vm.StatusIsError.Should().BeTrue();
            vm.Status.Should().Contain("设置文件格式无效");
            vm.RuntimeDatabasePath.Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }

    [Fact]
    public async Task Settings_save_mineru_token_updates_provider_credential_and_appsettings()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-shell-{Guid.NewGuid():N}.sqlite");
        string settingsPath = WriteSettingsFile("");
        try
        {
            MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: settingsPath)
                { RuntimeDatabasePath = path };
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            await vm.OpenSettingsAsync("ocr_components");
            // MinerU is a component now: its credential/model live on the engine-catalog gear
            // dialog, not on the OCR presets section.
            MinerUConfigurationDialogViewModel dialog = new(vm);
            await dialog.LoadAsync();
            dialog.MinerUModelVersionOptions.Should().Equal("vlm", "pipeline");
            dialog.MinerUModelVersion = "pipeline";
            dialog.MinerUTokenInput = "saved-token";

            await dialog.SaveCommand.ExecuteAsync();

            dialog.LastError.Should().BeNull();
            HostServices services = await vm.ServicesAsync();
            (await services.Credentials.GetActiveSecretForProviderAsync(ProviderIds.MinerU)).Value.Should()
                .Be("saved-token");
            PatchouliAppSettings.Load(settingsPath).Credentials.Providers.Should()
                .ContainSingle(value => value.ProviderId == ProviderIds.MinerU && value.SecretValue == "saved-token");
            PatchouliAppSettings.Load(settingsPath).MinerU.ModelVersion.Should().Be("pipeline");
            vm.Shell.MinerUToken.Should().Be("saved-token");
            vm.Status.Should().Contain("已保存");
            string xaml =
                File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views",
                    "Settings", "MinerUConfigurationDialog.axaml"));
            xaml.Should().Contain("ItemsSource=\"{Binding MinerUModelVersionOptions}\"");
            xaml.Should().Contain("SelectedItem=\"{Binding MinerUModelVersion}\"");
            xaml.Should().Contain("Text=\"{Binding MinerUTokenInput}\"");
        }
        finally
        {
            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task OpenDatabase_remembers_custom_runtime_database_when_enabled()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-remember-db-{Guid.NewGuid():N}.sqlite");
        string settingsPath = WriteSettingsFile("", true);
        try
        {
            MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: settingsPath)
                { RuntimeDatabasePath = path };

            await vm.OpenDatabaseCommand.ExecuteAsync();

            PatchouliAppSettings saved = PatchouliAppSettings.Load(settingsPath);
            Path.GetFullPath(saved.Runtime.RuntimeDatabasePath).Should().Be(Path.GetFullPath(path));

            MainWindowViewModel reloaded = new(new FakeClipboard(), settingsPath: settingsPath);
            Path.GetFullPath(reloaded.RuntimeDatabasePath).Should().Be(Path.GetFullPath(path));
        }
        finally
        {
            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task OpenDatabase_does_not_remember_custom_runtime_database_when_disabled()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-do-not-remember-db-{Guid.NewGuid():N}.sqlite");
        string settingsPath = WriteSettingsFile("", false);
        PatchouliAppSettings originalSettings = PatchouliAppSettings.Load(settingsPath);
        try
        {
            MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: settingsPath)
                { RuntimeDatabasePath = path };

            await vm.OpenDatabaseCommand.ExecuteAsync();

            PatchouliAppSettings saved = PatchouliAppSettings.Load(settingsPath);
            Path.GetFullPath(saved.Runtime.RuntimeDatabasePath).Should()
                .Be(Path.GetFullPath(originalSettings.Runtime.RuntimeDatabasePath));

            MainWindowViewModel reloaded = new(new FakeClipboard(), settingsPath: settingsPath);
            Path.GetFullPath(reloaded.RuntimeDatabasePath).Should()
                .Be(Path.GetFullPath(AppRuntimeOptions.Default().RuntimeDatabasePath));
        }
        finally
        {
            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task FirstRun_scan_imports_all_pdfs_as_items_without_manual_metadata()
    {
        await headless.Session.Dispatch<bool>(async () =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"ui-first-run-{Guid.NewGuid():N}.sqlite");
            string scanRoot = Directory
                .CreateDirectory(Path.Combine(Path.GetTempPath(), $"ui-first-run-scan-{Guid.NewGuid():N}")).FullName;
            MainWindowViewModel? vm = null;
            try
            {
                TestFixtures.CopyRealThreePagePdfTo(scanRoot, "alpha.pdf");
                string betaPath = TestFixtures.CopyRealThreePagePdfTo(scanRoot, "beta.pdf");
                await File.AppendAllTextAsync(betaPath, "\n% Distinct beta PDF content.\n");
                vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
                await vm.ShowInlineFirstRunAsync();
                await vm.FirstRun.OpenDatabaseCommand.ExecuteAsync();
                await vm.FirstRun.CreateLibraryCommand.ExecuteAsync();
                vm.FirstRun.ScanRoot = scanRoot;
                vm.FirstRun.SelectedScanRoot = new SelectedFileSearchRoot(scanRoot, "test",
                    FileSearchRootAuthorizationKinds.None, null, null, DateTimeOffset.UtcNow);

                await vm.FirstRun.ScanCommand.ExecuteAsync();

                vm.FirstRun.CurrentStep.Should().Be("mineru_config");
                vm.FirstRun.ImportedPdfCount.Should().Be(2);
                await vm.Shell.RefreshItemsAsync();
                vm.Shell.Items.Should().HaveCount(2);
                vm.Shell.Items.Select(item => item.Title).Should().BeEquivalentTo("alpha", "beta");
            }
            finally
            {
                if (vm is not null)
                {
                    await vm.DisposeAsync();
                }

                if (Directory.Exists(scanRoot))
                {
                    Directory.Delete(scanRoot, true);
                }

                if (File.Exists(path))
                {
                    SqliteConnection.ClearAllPools();
                    File.Delete(path);
                }
            }

            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FirstRun_import_then_selected_item_ocr_makes_text_readable_through_mcp()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-loop-{Guid.NewGuid():N}.sqlite");
        string settingsPath = Path.Combine(Path.GetTempPath(), $"ui-loop-{Guid.NewGuid():N}.json");
        string scanRoot = Directory
            .CreateDirectory(Path.Combine(Path.GetTempPath(), $"ui-loop-scan-{Guid.NewGuid():N}")).FullName;
        string zipPath = CreateMinerUZip("""
                                         [
                                           { "type": "text", "page_idx": 0, "text": "ui selected item mineru searchable text", "bbox": [0, 0, 1000, 100] },
                                           { "type": "text", "page_idx": 1, "text": "second physical page", "bbox": [0, 0, 1000, 100] },
                                           { "type": "text", "page_idx": 2, "text": "third physical page", "bbox": [0, 0, 1000, 100] }
                                         ]
                                         """);

        try
        {
            TestFixtures.CopyRealThreePagePdfTo(scanRoot, "selected.pdf");
            await using MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: settingsPath)
                { RuntimeDatabasePath = path };
            vm.UpdateAppOptions(vm.AppOptions with
            {
                OcrEngines = new OcrEnginesAppSettings(OcrEngineIds.MinerU, OcrEngineIds.MinerU, OcrEngineIds.MinerU)
            });
            await vm.ShowInlineFirstRunAsync();
            await vm.FirstRun.OpenDatabaseCommand.ExecuteAsync();
            await vm.FirstRun.CreateLibraryCommand.ExecuteAsync();
            vm.FirstRun.ScanRoot = scanRoot;
            vm.FirstRun.SelectedScanRoot = new SelectedFileSearchRoot(scanRoot, "test",
                FileSearchRootAuthorizationKinds.None, null, null, DateTimeOffset.UtcNow);

            await vm.FirstRun.ScanCommand.ExecuteAsync();
            vm.FirstRun.MinerUToken = "token";
            await vm.CompleteFirstRunCommand.ExecuteAsync();

            vm.IsLibraryVisible.Should().BeTrue();
            vm.Shell.Items.Should().ContainSingle();
            HostServices services = await vm.ServicesAsync();
            (await vm.SettingsStore.SaveImmediatelyAsync()).IsSuccess.Should().BeTrue();
            (await ReadFileWithRetryAsync(settingsPath)).Should().Contain("token");
            (await vm.GetPersistedMinerUTokenAsync()).Should().Be("token");

            byte[] zipBytes = await File.ReadAllBytesAsync(zipPath);
            string? tokenUsed = null;
            string? modelVersionUsed = "not-called";
            services.MinerUClientFactoryOverride = config =>
            {
                tokenUsed = config.Token;
                modelVersionUsed = config.ModelVersion;
                return CreateProtocolMinerUClient(config, zipBytes);
            };
            await vm.Shell.Items.Single().RunOcrCommand.ExecuteAsync();

            IOcrQueueScheduler queue = (await services.GetOcrQueueAsync()).Value;
            await queue.WaitForIdleAsync();
            await vm.Shell.RefreshItemsAsync();

            (await vm.SettingsStore.SaveImmediatelyAsync()).IsSuccess.Should().BeTrue();
            (await ReadFileWithRetryAsync(settingsPath)).Should().Contain("token");
            (await vm.GetPersistedMinerUTokenAsync()).Should().Be("token");
            modelVersionUsed.Should().BeNull("the app settings own the MinerU API model version fallback");
            tokenUsed.Should().Be("token");
            OcrQueueTask ocrTask = (await queue.ListTasksAsync(new OcrQueueTaskFilter())).Value.Single();
            ocrTask.State.Should().Be(OcrQueueTaskState.Succeeded);
            vm.Shell.Items.Single().OcrIndexStateLabel.Should().Be("已索引");
            Result<McpSearchLibraryResponse> search =
                await services.Mcp.SearchLibraryAsync(new McpSearchLibraryRequest("searchable"));
            search.IsSuccess.Should().BeTrue(search.ErrorMessage);
            search.Value.Results.SelectMany(r => r.MatchedUnits).Should()
                .Contain(u => u.Text.Contains("ui selected item mineru searchable text"));
        }
        finally
        {
            if (Directory.Exists(scanRoot))
            {
                Directory.Delete(scanRoot, true);
            }

            if (File.Exists(zipPath))
            {
                File.Delete(zipPath);
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }

            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }
        }
    }

    /// <summary>The settings store debounces background saves; a read racing one of
    /// them can hit a transient share violation on the shared temp directory.</summary>
    private static async Task<string> ReadFileWithRetryAsync(string path, int attempts = 10)
    {
        for (int attempt = 0;; attempt++)
        {
            try
            {
                return await File.ReadAllTextAsync(path);
            }
            catch (IOException) when (attempt < attempts)
            {
                await Task.Delay(100);
            }
        }
    }

    [Fact]
    public async Task Document_mineru_ocr_uses_page_and_size_aware_pdf_splitting()
    {
        string root = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"ui-mineru-split-{Guid.NewGuid():N}")).FullName;
        string databasePath = Path.Combine(root, "library.sqlite");
        string settingsPath = Path.Combine(root, "appsettings.json");
        string pdfPath = Path.Combine(root, "three-pages.pdf");
        File.Copy(TestFixtures.RealThreePagePdf, pdfPath);

        try
        {
            MainWindowViewModel vm = new(new FakeClipboard(), settingsPath: settingsPath)
                { RuntimeDatabasePath = databasePath };
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            HostServices services = await vm.ServicesAsync();
            PdfImportResult imported =
                await services.PdfImport.ImportPdfAsync(new PdfImportRequest(pdfPath, "Split PDF", null, 3));
            imported.Success.Should().BeTrue(imported.ErrorMessage);
            Result<OcrPreset> preset = await services.OcrPresets.CreatePresetAsync(
                "MinerU", null, OcrEngineIds.MinerU, OcrModelIds.MinerUDefault, null, "{}", true);
            preset.IsSuccess.Should().BeTrue(preset.ErrorMessage);
            await services.Credentials.SaveAsync(ProviderIds.MinerU, "MinerU API token", "token");
            PageLimitedMinerUClient client = new(1);
            OcrRunEngine engine = new(
                services.ConnectionFactory,
                services.Clock,
                services.Credentials.GetActiveSecretForProviderAsync,
                new MockOcrEngine(),
                new SearchUnitBuilder(services.ConnectionFactory, services.Clock, services.Markdown),
                new OcrDocumentTreeImporter(services.DocumentTrees),
                services.OcrAdapters,
                services.PageRenders,
                services.PageCoordinates,
                services.MinerUImporter,
                _ => client,
                minerUUploadLimits: new MinerUUploadLimits(1, MinerUUploadLimits.OfficialMaxBytesPerFile),
                fileResolution: services.FileResolution);
            LibraryId libraryId = (await services.Library.GetCurrentLibraryAsync()).Value.LibraryId;
            OcrQueueTaskExecutor executor = new(engine, services.SearchUnits, services.SearchIndex);
            OcrQueueScheduler scheduler = new(libraryId, services.Clock, executor,
                loopInterval: TimeSpan.FromMilliseconds(10));
            IOcrRunCoordinator coordinator = new QueuedOcrRunCoordinator(scheduler, engine);

            Result<OcrRun> result = await coordinator.RunPresetOnDocumentAsync(
                DocumentInstanceId.Parse(imported.CreatedDocumentInstanceId!), preset.Value.PresetId);

            result.IsSuccess.Should().BeTrue(result.ErrorMessage);
            client.AcceptedRequests.Should().HaveCount(3);
            client.AcceptedRequests.Should().OnlyContain(request => request.LocalPath != pdfPath);
            // Page counts are recorded while the ephemeral split chunks still exist: a
            // successful run deletes its ocr-work artifacts (issue #57), so the chunk
            // files are gone by the time the coordinator returns.
            client.AcceptedPdfPageCounts.Should().Equal(1, 1, 1);
            foreach (MinerUUploadRequest request in client.AcceptedRequests)
            {
                request.FileSize.Should().BeLessThanOrEqualTo(MinerUUploadLimits.OfficialMaxBytesPerFile);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task Shell_edit_metadata_context_action_opens_item_editor_tab()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-shell-{Guid.NewGuid():N}.sqlite");
        string pdf = Path.Combine(Path.GetTempPath(), $"ui-shell-{Guid.NewGuid():N}.pdf");
        try
        {
            File.Copy(TestFixtures.RealThreePagePdf, pdf);
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            HostServices services = await vm.ServicesAsync();
            PdfImportResult import =
                await services.PdfImport.ImportPdfAsync(new PdfImportRequest(pdf, "Editable Item", null, 1));
            import.Success.Should().BeTrue(import.ErrorMessage);
            await vm.Shell.RefreshItemsAsync();

            await vm.Shell.Items.Single().EditMetadataCommand.ExecuteAsync();
            vm.ShowItemEditorTab.Should().BeTrue();
            vm.IsItemEditorVisible.Should().BeTrue();
            vm.ItemEditor.Title.Should().Be("Editable Item");
            vm.ItemEditor.HasItem.Should().BeTrue();

            vm.ItemEditor.Title = "Edited Title";
            CreatorItemViewModel creator = vm.ItemEditor.Creators.Single();
            creator.Literal = "Chen, Li";
            vm.ItemEditor.IssuedDate = "2026";
            vm.ItemEditor.PublicationTitle = "Journal of Patchouli";
            await vm.ItemEditor.SaveCommand.ExecuteAsync();

            vm.Shell.Items.Single().Title.Should().Be("Edited Title");
            vm.Shell.Items.Single().Authors.Should().Be("Chen, Li");
            vm.Shell.Items.Single().Year.Should().Be("2026");
            vm.Shell.Items.Single().PublicationTitle.Should().Be("Journal of Patchouli");
            vm.ActiveTab!.Title.Should().Be("编辑题录：Edited Title");
        }
        finally
        {
            if (File.Exists(pdf))
            {
                File.Delete(pdf);
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Item_editor_removes_loaded_creator_after_field_rebuild_and_save()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-creator-remove-{Guid.NewGuid():N}.sqlite");
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            HostServices services = await vm.ServicesAsync();
            Result<ItemMetadata> created = await services.Items.CreateItemAsync(new CreateItemRequest(
                "book",
                "Creator removal",
                Creators: [new ItemCreatorInput(ItemCreatorRoles.Author, Literal: "Fetched Author")]));
            created.IsSuccess.Should().BeTrue(created.ErrorMessage);

            await vm.Shell.RefreshItemsAsync();
            await vm.Shell.Items.Single(item => item.ItemId == created.Value.ItemId.ToString()).EditMetadataCommand
                .ExecuteAsync();
            ObservableCollection<CreatorItemViewModel> originalCreators = vm.ItemEditor.Creators;
            vm.ItemEditor.ItemType = "report";
            for (int attempt = 0; attempt < 100 && ReferenceEquals(originalCreators, vm.ItemEditor.Creators); attempt++)
            {
                await Task.Delay(20);
            }

            vm.ItemEditor.Creators.Should().ContainSingle(creator => creator.Name == "Fetched Author");
            await vm.ItemEditor.Creators.Single().RemoveCommand.ExecuteAsync();
            vm.ItemEditor.Creators.Should().BeEmpty();

            await vm.ItemEditor.SaveCommand.ExecuteAsync();
            Result<ItemMetadata> saved = await services.Items.GetItemAsync(created.Value.ItemId);
            saved.IsSuccess.Should().BeTrue(saved.ErrorMessage);
            saved.Value.Creators.Should().BeEmpty();

            await vm.ItemEditor.LoadAsync(created.Value.ItemId.ToString());
            vm.ItemEditor.Creators.Should().ContainSingle(creator =>
                string.IsNullOrWhiteSpace(creator.Name) &&
                string.IsNullOrWhiteSpace(creator.Literal));
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task General_item_metadata_editor_renders_from_context_action()
    {
        string root = Directory
            .CreateDirectory(Path.Combine(Path.GetTempPath(), $"ui-general-editor-{Guid.NewGuid():N}")).FullName;
        string path = Path.Combine(root, "runtime.sqlite");
        string pdf = Path.Combine(root, "general.pdf");
        string userSettingsPath = new PlatformAppPaths().Resolve().UserSettingsPath;
        string? userSettingsBefore = File.Exists(userSettingsPath) ? File.ReadAllText(userSettingsPath) : null;
        HeadlessUnitTestSession session = headless.Session;
        try
        {
            await session.Dispatch(async () =>
            {
                File.Copy(TestFixtures.RealThreePagePdf, pdf);
                MainWindow window = CreateMainWindowShell();
                window.Width = 1280;
                window.Height = 820;
                window.Show();
                try
                {
                    MainWindowViewModel vm = (MainWindowViewModel)window.DataContext!;
                    vm.SettingsFilePath.Should().Be(_settings.Path);
                    vm.RuntimeDatabasePath = path;
                    await vm.OpenDatabaseCommand.ExecuteAsync();
                    await vm.Library.CreateCommand.ExecuteAsync();
                    HostServices services = await vm.ServicesAsync();
                    PdfImportResult import =
                        await services.PdfImport.ImportPdfAsync(new PdfImportRequest(pdf, "General Item", null, 1));
                    import.Success.Should().BeTrue(import.ErrorMessage);
                    await vm.Shell.RefreshItemsAsync();
                    vm.Shell.Items.Single().ItemType.Should().Be("general");

                    await vm.Shell.Items.Single().EditMetadataCommand.ExecuteAsync();

                    window.Measure(new Size(1280, 820));
                    window.Arrange(new Rect(0, 0, 1280, 820));
                    RenderTargetBitmap bitmap = new(new PixelSize(1280, 820), new Vector(96, 96));
                    bitmap.Render(window);

                    vm.ItemEditor.ItemType.Should().Be("general");
                    vm.ItemEditor.IsGeneralTypeWarningVisible.Should().BeTrue();
                    vm.ItemEditor.Fields.Should().Contain(field => field.Key == "Publisher");
                    vm.ItemEditor.Fields.Should().Contain(field => field.Key == "Pages");
                    await vm.StopMcpServerAsync();
                }
                finally
                {
                    window.Close();
                }

                return true;
            }, CancellationToken.None);
        }
        finally
        {
            string? userSettingsAfter = File.Exists(userSettingsPath) ? File.ReadAllText(userSettingsPath) : null;
            userSettingsAfter.Should().Be(userSettingsBefore);
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task Headless_MainWindow_open_database_does_not_mutate_user_settings()
    {
        string userSettingsPath = new PlatformAppPaths().Resolve().UserSettingsPath;
        string? userSettingsBefore = File.Exists(userSettingsPath) ? File.ReadAllText(userSettingsPath) : null;
        string path = _settings.CreateDatabasePath("ui-isolation");
        HeadlessUnitTestSession session = headless.Session;
        try
        {
            await session.Dispatch(async () =>
            {
                MainWindow window = CreateMainWindowShell();
                try
                {
                    MainWindowViewModel vm = (MainWindowViewModel)window.DataContext!;
                    vm.SettingsFilePath.Should().Be(_settings.Path);
                    vm.RuntimeDatabasePath = path;
                    await vm.OpenDatabaseCommand.ExecuteAsync();
                    Path.GetFullPath(PatchouliAppSettings.Load(_settings.Path).Runtime.RuntimeDatabasePath)
                        .Should().Be(Path.GetFullPath(path));
                    await vm.StopMcpServerAsync();
                }
                finally
                {
                    window.Close();
                }

                return true;
            }, CancellationToken.None);
        }
        finally
        {
            string? userSettingsAfter = File.Exists(userSettingsPath) ? File.ReadAllText(userSettingsPath) : null;
            userSettingsAfter.Should().Be(userSettingsBefore);
            SqliteConnection.ClearAllPools();
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task FirstRun_tab_stays_open_and_search_disabled_until_setup_completes()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-first-run-{Guid.NewGuid():N}.sqlite");
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
            await vm.ShowInlineFirstRunAsync();

            vm.IsFirstRunVisible.Should().BeTrue();
            vm.IsSearchEnabled.Should().BeFalse();

            await vm.CompleteFirstRunCommand.ExecuteAsync();

            vm.IsFirstRunVisible.Should().BeTrue();
            vm.IsSearchEnabled.Should().BeFalse();
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Reader_mode_hides_library_sidebars()
    {
        MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());

        vm.Shell.IsReadingMode = true;

        vm.Shell.ShowLibraryList.Should().BeFalse();
        vm.ShowSidebar.Should().BeFalse();
        vm.IsInspectorVisible.Should().BeFalse();
    }

    [Fact]
    public async Task Workspace_singleton_tabs_reuse_existing_instances()
    {
        MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());

        await vm.OpenSettingsAsync("ocr_components");
        await vm.OpenSettingsAsync("ocr_components");
        await vm.OpenAboutAsync();
        await vm.OpenAboutAsync();

        vm.Layout.Tabs.Count(tab => tab.Kind == WorkspaceTabKind.Settings).Should().Be(1);
        vm.Layout.Tabs.Count(tab => tab.Kind == WorkspaceTabKind.About).Should().Be(1);
        vm.ShowSettingsTab.Should().BeTrue();
        vm.ActiveTab?.Kind.Should().Be(WorkspaceTabKind.About);
    }

    [Fact]
    public async Task Workspace_closing_active_tab_falls_back_to_library_and_keeps_library_open()
    {
        MainWindowViewModel vm = CreateMainWindow(new FakeClipboard());

        await vm.OpenAboutAsync();
        vm.IsLibraryTabActive.Should().BeFalse();

        await vm.CloseAboutTabCommand.ExecuteAsync();
        vm.IsLibraryTabActive.Should().BeTrue();
        vm.Layout.Tabs.Count(tab => tab.Kind == WorkspaceTabKind.Library).Should().Be(1);

        vm.Workspace.Close("Library").Should().BeFalse();
        vm.Layout.Tabs.Count(tab => tab.Kind == WorkspaceTabKind.Library).Should().Be(1);
        vm.IsLibraryTabActive.Should().BeTrue();
    }

    [Fact]
    public async Task Item_workspace_tabs_use_page_name_item_title_and_truncate_long_titles()
    {
        HeadlessUnitTestSession session = headless.Session;
        bool completed = await session.Dispatch<bool>(async () =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"ui-tab-title-{Guid.NewGuid():N}.sqlite");
            string firstPdf = Path.Combine(Path.GetTempPath(), $"ui-tab-title-{Guid.NewGuid():N}-first.pdf");
            string secondPdf = Path.Combine(Path.GetTempPath(), $"ui-tab-title-{Guid.NewGuid():N}-second.pdf");
            string longTitle = "非常长的题录标题用于验证标签页会在合理长度之后被截断而不是撑爆标签栏";
            MainWindowViewModel? vm = null;
            try
            {
                File.Copy(TestFixtures.RealThreePagePdf, firstPdf);
                File.Copy(TestFixtures.RealThreePagePdf, secondPdf);
                File.AppendAllText(secondPdf, "\n% distinct PDF fixture for the second item\n");
                vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
                await vm.OpenDatabaseCommand.ExecuteAsync();
                await vm.Library.CreateCommand.ExecuteAsync();
                HostServices services = await vm.ServicesAsync();
                PdfImportResult firstImport =
                    await services.PdfImport.ImportPdfAsync(new PdfImportRequest(firstPdf, "短标题", null, 1));
                firstImport.Success.Should().BeTrue();
                PdfImportResult secondImport =
                    await services.PdfImport.ImportPdfAsync(new PdfImportRequest(secondPdf, longTitle, null, 1));
                secondImport.Success.Should().BeTrue();
                await vm.Shell.RefreshItemsAsync();

                vm.Shell.SelectedItem = vm.Shell.Items.Single(item => item.Title == "短标题");
                await vm.ShowReadingCommand.ExecuteAsync();
                WorkspaceTabViewModel firstTab = vm.ActiveTab!;

                vm.Shell.SelectedItem = vm.Shell.Items.Single(item => item.Title == longTitle);
                await vm.ShowReadingCommand.ExecuteAsync();
                WorkspaceTabViewModel secondTab = vm.ActiveTab!;

                firstTab.Title.Should().Be("PDF 工作台：短标题");
                secondTab.Title.Should().StartWith("PDF 工作台：");
                secondTab.Title.Should().EndWith("...");
                secondTab.Title.Length.Should().BeLessThanOrEqualTo(32);

                await vm.EditSelectedItemCommand.ExecuteAsync();
                vm.ActiveTab!.Title.Should().StartWith("编辑题录：");
                vm.ActiveTab.Title.Should().EndWith("...");
                vm.ActiveTab.Title.Length.Should().BeLessThanOrEqualTo(32);
                await services.PageRenders.ReleaseDocumentSessionAsync(
                    DocumentInstanceId.Parse(firstImport.CreatedDocumentInstanceId!));
                await services.PageRenders.ReleaseDocumentSessionAsync(
                    DocumentInstanceId.Parse(secondImport.CreatedDocumentInstanceId!));
            }
            finally
            {
                if (vm is not null)
                {
                    vm.Workspace.CloseKind(WorkspaceTabKind.PdfWorkspace);
                    await vm.ShutdownAsync();
                }

                if (File.Exists(firstPdf))
                {
                    File.Delete(firstPdf);
                }

                if (File.Exists(secondPdf))
                {
                    File.Delete(secondPdf);
                }

                if (File.Exists(path))
                {
                    SqliteConnection.ClearAllPools();
                    File.Delete(path);
                }
            }

            return true;
        }, CancellationToken.None);
        completed.Should().BeTrue();
    }

    [Fact]
    public async Task MainWindow_close_pdf_tab_keeps_library_selection()
    {
        HeadlessUnitTestSession session = headless.Session;
        bool completed = await session.Dispatch<bool>(async () =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"ui-shell-{Guid.NewGuid():N}.sqlite");
            string pdf = Path.Combine(Path.GetTempPath(), $"ui-shell-{Guid.NewGuid():N}.pdf");

            try
            {
                File.Copy(TestFixtures.RealThreePagePdf, pdf);
                MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
                try
                {
                    await vm.OpenDatabaseCommand.ExecuteAsync();
                    await vm.Library.CreateCommand.ExecuteAsync();
                    HostServices services = await vm.ServicesAsync();
                    PdfImportResult import =
                        await services.PdfImport.ImportPdfAsync(new PdfImportRequest(pdf, "Closable Tab", null, 1));
                    import.Success.Should().BeTrue(import.ErrorMessage);
                    await vm.Shell.RefreshItemsAsync();
                    await vm.ShowReadingCommand.ExecuteAsync();
                    Dispatcher.UIThread.RunJobs();
                    vm.ShowSelectedDocumentTab.Should().BeTrue();
                    await vm.ClosePdfWorkspaceTabCommand.ExecuteAsync();
                    vm.Layout.Tabs.Should().NotContain(tab => tab.Kind == WorkspaceTabKind.PdfWorkspace);
                    Dispatcher.UIThread.RunJobs();

                    vm.Shell.SelectedItem.Should().NotBeNull();
                    vm.ShowSelectedDocumentTab.Should().BeFalse();
                    vm.IsLibraryTabActive.Should().BeTrue();
                    await services.PageRenders.ReleaseDocumentSessionAsync(
                        DocumentInstanceId.Parse(import.CreatedDocumentInstanceId!));
                }
                finally
                {
                    await vm.DisposeAsync();
                }
            }
            finally
            {
                if (File.Exists(pdf))
                {
                    File.Delete(pdf);
                }

                if (File.Exists(path))
                {
                    SqliteConnection.ClearAllPools();
                    File.Delete(path);
                }
            }

            return true;
        }, CancellationToken.None);
        completed.Should().BeTrue();
    }

    [Fact]
    public async Task MainWindow_tabs_persist_across_switches_until_closed()
    {
        HeadlessUnitTestSession session = headless.Session;
        bool completed = await session.Dispatch<bool>(async () =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"ui-shell-{Guid.NewGuid():N}.sqlite");
            string pdf = Path.Combine(Path.GetTempPath(), $"ui-shell-{Guid.NewGuid():N}.pdf");
            MainWindowViewModel? vm = null;
            HostServices? services = null;
            PdfImportResult? import = null;
            try
            {
                File.Copy(TestFixtures.RealThreePagePdf, pdf);
                vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
                await vm.OpenDatabaseCommand.ExecuteAsync();
                await vm.Library.CreateCommand.ExecuteAsync();
                services = await vm.ServicesAsync();
                import = await services.PdfImport.ImportPdfAsync(new PdfImportRequest(pdf, "Persistent Tab", null, 1));
                import.Success.Should().BeTrue(import.ErrorMessage);
                await vm.Shell.RefreshItemsAsync();

                vm.IsLibraryTabActive.Should().BeTrue();
                vm.ShowSelectedDocumentTab.Should().BeFalse();
                vm.ShowSettingsTab.Should().BeFalse();

                await vm.ShowReadingCommand.ExecuteAsync();
                Dispatcher.UIThread.RunJobs();
                vm.ShowSelectedDocumentTab.Should().BeTrue();
                vm.IsReaderTabActive.Should().BeTrue();

                await vm.OpenSettingsAsync("ocr_components");
                Dispatcher.UIThread.RunJobs();
                vm.ShowSelectedDocumentTab.Should().BeTrue();
                vm.ShowSettingsTab.Should().BeTrue();
                vm.IsSettingsVisible.Should().BeTrue();

                await vm.ShowReadingCommand.ExecuteAsync();
                Dispatcher.UIThread.RunJobs();
                vm.IsReaderTabActive.Should().BeTrue();
                vm.ShowSettingsTab.Should().BeTrue();

                await vm.CloseSettingsTabCommand.ExecuteAsync();
                Dispatcher.UIThread.RunJobs();
                vm.ShowSettingsTab.Should().BeFalse();
                vm.ShowSelectedDocumentTab.Should().BeTrue();
                vm.IsReaderTabActive.Should().BeTrue();
                await services.PageRenders.ReleaseDocumentSessionAsync(
                    DocumentInstanceId.Parse(import.CreatedDocumentInstanceId!));
            }
            finally
            {
                if (vm is not null)
                {
                    await vm.ShutdownAsync();
                }

                if (services is not null && import?.CreatedDocumentInstanceId is not null)
                {
                    await services.PageRenders.ReleaseDocumentSessionAsync(
                        DocumentInstanceId.Parse(import.CreatedDocumentInstanceId));
                }

                TestTempFileCleanup.DeleteFileWithRetry(pdf);
                TestTempFileCleanup.DeleteFileWithRetry(path);
            }

            return true;
        }, CancellationToken.None);
        completed.Should().BeTrue();
    }

    [Fact]
    public async Task Shell_reading_mode_renders_pdf_preview_in_memory()
    {
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ui-preview-{Guid.NewGuid():N}"))
            .FullName;
        string path = Path.Combine(root, "preview.sqlite");
        string pdf = Path.Combine(root, "preview.pdf");
        MainWindowViewModel? vm = null;
        HostServices? services = null;
        PdfImportResult? import = null;
        HeadlessUnitTestSession session = headless.Session;
        try
        {
            await session.Dispatch(async () =>
            {
                try
                {
                    File.Copy(TestFixtures.RealThreePagePdf, pdf);
                    vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
                    await vm.OpenDatabaseCommand.ExecuteAsync();
                    await vm.Library.CreateCommand.ExecuteAsync();
                    services = await vm.ServicesAsync();
                    import =
                        await services.PdfImport.ImportPdfAsync(new PdfImportRequest(pdf, "Previewable", null, 1));
                    import.Success.Should().BeTrue(import.ErrorMessage);
                    await vm.Shell.RefreshItemsAsync();

                    await vm.Shell.SwitchToReadingModeCommand.ExecuteAsync();

                    vm.Shell.ShowPdfWorkspace.Should().BeTrue();
                    vm.ShowSidebar.Should().BeFalse();
                    vm.IsInspectorVisible.Should().BeFalse();
                    vm.PdfWorkspace.Image.Should().NotBeNull(vm.PdfWorkspace.Status);
                    vm.PdfWorkspace.Status.Should().Contain("Previewable").And.Contain("第 1/1 页");
                    Directory.EnumerateFiles(root, "*.png").Should().BeEmpty();
                    await services.PageRenders.ReleaseDocumentSessionAsync(
                        DocumentInstanceId.Parse(import.CreatedDocumentInstanceId!));
                    return true;
                }
                finally
                {
                    if (vm is not null)
                    {
                        await vm.ShutdownAsync();
                    }
                }
            }, CancellationToken.None);
        }
        finally
        {
            // The session is owned by the collection fixture: per-case cleanup ends after the
            // view model's shutdown dispatch and the temp directory removal.
            TestTempFileCleanup.DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public async Task Dirty_settings_keep_drafts_when_switching_sections_and_still_block_tab_close()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-settings-lifecycle-{Guid.NewGuid():N}.sqlite");
        try
        {
            await using MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            await vm.OpenSettingsAsync("startup");
            bool originalRemember = vm.Settings.StartupSettings.RememberLastDatabase;
            NavCategoryViewModel behaviorCategory = vm.Settings.ActiveCategory;
            NavCategoryViewModel syncCategory =
                vm.Settings.Categories.Single(category => category.IconName == "Cloud");
            vm.Settings.StartupSettings.RememberLastDatabase = !originalRemember;

            // Switching sections is allowed now; the draft stays in memory.
            vm.Settings.ActiveCategory = syncCategory;
            vm.Settings.ActiveCategory.Should().BeSameAs(syncCategory);
            vm.Settings.HasDirtySections.Should().BeTrue();
            vm.Settings.StartupSettings.RememberLastDatabase.Should().Be(!originalRemember);

            // Closing the settings tab is still blocked while any section is dirty.
            await vm.CloseSettingsTabCommand.ExecuteAsync();
            vm.ShowSettingsTab.Should().BeTrue();

            // The header discard reverts every dirty section at once.
            await vm.Settings.DiscardCommand.ExecuteAsync();
            vm.Settings.HasDirtySections.Should().BeFalse();
            vm.Settings.StartupSettings.RememberLastDatabase.Should().Be(originalRemember);

            await vm.CloseSettingsTabCommand.ExecuteAsync();
            vm.ShowSettingsTab.Should().BeFalse();
            behaviorCategory.Should()
                .BeSameAs(vm.Settings.Categories.Single(category => category.IconName == "MousePointer2"));
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Settings_page_header_omits_duplicate_status_and_sync_scope_is_shown_in_sync_section()
    {
        string xaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "SettingsPage.axaml"));

        xaml.Should().NotContain("Text=\"{Binding ActiveSaveStateText}\"");
        xaml.Should().NotContain("Text=\"{Binding ActiveScopeText}\"");
        xaml.Should().NotContain("ActiveEffectiveSourceText");
        xaml.Should().NotContain("ActiveRequiresReload");
        xaml.Should().NotContain("ActiveHasLastError");
        xaml.Should().Contain("SettingScopeRows");
        xaml.Should().Contain("AllowedSyncText");
        xaml.Should().Contain("OwnerText");
        xaml.Should().Contain("SchemaText");
        xaml.Should().Contain("{loc:Text MCPSettingsCredentialsAndRuntimeStateStay}");
        xaml.Should().Contain("Command=\"{Binding SaveAndRestartCommand}\"");
        xaml.Should().Contain("IsVisible=\"{Binding NeedsSaveAndRestart}\"");
        xaml.Should().NotContain("IsVisible=\"{Binding RequiresReload}\"");
        xaml.Should().Contain("Text=\"{Binding SaveAndRestartBannerText}\"");
        xaml.Should().Contain("Command=\"{Binding DiscardChangesCommand}\"");
        xaml.Should().Contain("{loc:Text AddAndScan}");
        xaml.Should().Contain("{loc:Text RescanNow}");

        // MinerU credential management lives in the dedicated configuration dialog.
        string minerUDialog =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "Settings",
                "MinerUConfigurationDialog.axaml"));
        minerUDialog.Should().Contain("Command=\"{Binding RemoveCredentialCommand}\"");
    }

    [Fact]
    public async Task Mcp_settings_save_marks_saved_state_without_reload_when_server_stopped()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-mcp-state-{Guid.NewGuid():N}.sqlite");
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            McpSettingsViewModel mcp = vm.Settings.McpSettings;
            await mcp.LoadAsync();
            mcp.Port = 4567;
            mcp.PermissionRows.Should()
                .HaveCount(McpPermissionPolicy.Domains.Count - McpPermissionPolicy.RunSendDomains.Count);
            mcp.PermissionRows.Should().OnlyContain(row => row.Cells.Count == McpPermissionPolicy.Verbs.Count);
            mcp.PermissionRows.Single(row => row.Domain == "texts").Cells[1].Enabled = false;
            mcp.IsDirty.Should().BeTrue();
            mcp.SaveState.Should().Be(SettingsSaveState.Dirty);

            await mcp.SaveAsync();

            mcp.SaveState.Should().Be(SettingsSaveState.Saved);
            mcp.SaveStateText.Should().Be("已保存");
            mcp.IsDirty.Should().BeFalse();
            mcp.RequiresReload.Should().BeFalse();
            mcp.LastError.Should().BeNull();
            await mcp.LoadAsync();
            mcp.PermissionRows.Single(row => row.Domain == "texts").Cells[1].Enabled.Should().BeFalse();
            mcp.PermissionRows.Single(row => row.Domain == "items").Cells[1].Enabled.Should().BeTrue();
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Mcp_add_and_images_fetch_domain_grants_survive_save_and_reload()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-mcp-domain-permissions-{Guid.NewGuid():N}.sqlite");
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            McpSettingsViewModel mcp = vm.Settings.McpSettings;
            await mcp.LoadAsync();

            int addIndex = McpPermissionPolicy.Verbs.ToList().IndexOf("add");
            int fetchIndex = McpPermissionPolicy.Verbs.ToList().IndexOf("fetch");
            // Fresh migrated settings deny images fetch by default: view was never
            // explicitly allowed, so migration must not expand access.
            mcp.PermissionRows.Single(row => row.Domain == "images").Cells[fetchIndex].Enabled.Should().BeFalse();
            mcp.PermissionRows.Single(row => row.Domain == "items").Cells[addIndex].Enabled = true;
            mcp.PermissionRows.Single(row => row.Domain == "images").Cells[fetchIndex].Enabled = true;

            await mcp.SaveAsync();

            Result<McpServerSettings> loaded = await (await vm.ServicesAsync()).McpSettings.GetSettingsAsync();
            loaded.IsSuccess.Should().BeTrue(loaded.ErrorMessage);
            foreach (string domain in McpPermissionPolicy.Domains.Where(domain =>
                         McpPermissionPolicy.Supports(domain, "add")))
            {
                string uri = domain == "/" ? "patchouli://" : $"patchouli://{domain}/";
                McpPermissionPolicy.Allows(loaded.Value, "add", uri).Should().Be(domain == "items");
            }

            McpPermissionPolicy.Allows(loaded.Value, "fetch", "patchouli://images/").Should().BeTrue();

            await mcp.LoadAsync();
            mcp.PermissionRows.Single(row => row.Domain == "items").Cells[addIndex].Enabled.Should().BeTrue();
            mcp.PermissionRows.Single(row => row.Domain == "images").Cells[fetchIndex].Enabled.Should().BeTrue();
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Mcp_global_add_opt_in_survives_save_and_reload()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-mcp-global-permission-{Guid.NewGuid():N}.sqlite");
        try
        {
            PatchouliAppSettings initial = PatchouliAppSettings.Load(_settings.Path);
            (initial with
            {
                Mcp = initial.Mcp with
                {
                    ToolOverrides = [new McpToolOverride("patchouli.add", false, "legacy deny")]
                }
            }).Save(_settings.Path).IsSuccess.Should().BeTrue();

            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            McpSettingsViewModel mcp = vm.Settings.McpSettings;
            await mcp.LoadAsync();
            mcp.ToolOverrides.Single(item => item.ToolName == "patchouli.add").Enabled = true;

            await mcp.SaveAsync();

            Result<McpServerSettings> loaded = await (await vm.ServicesAsync()).McpSettings.GetSettingsAsync();
            loaded.IsSuccess.Should().BeTrue(loaded.ErrorMessage);
            loaded.Value.ToolOverrides.Should().Contain(item => item.ToolName == "patchouli.add" && item.Enabled);
            McpPermissionPolicy.Allows(loaded.Value, "add", "patchouli://items/").Should().BeTrue();
            McpPermissionPolicy.Allows(loaded.Value, "add", "patchouli://texts/").Should().BeTrue();
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Mcp_settings_discard_during_save_cancels_persistence_and_reverts_state()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-mcp-discard-save-{Guid.NewGuid():N}.sqlite");
        SemaphoreSlim fileGate = SettingsFileWriteCoordinator.ForPath(_settings.Path);
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            McpSettingsViewModel mcp = vm.Settings.McpSettings;
            await mcp.LoadAsync();
            int initialPort = mcp.Port;

            // Hold file write gate to simulate slow/in-flight persistence write window
            await fileGate.WaitAsync();

            TaskCompletionSource savingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            PropertyChangedEventHandler onPropertyChanged = (_, e) =>
            {
                if (e.PropertyName == nameof(ISettingsSection.SaveState) && mcp.SaveState == SettingsSaveState.Saving)
                {
                    savingStarted.TrySetResult();
                }
            };
            mcp.PropertyChanged += onPropertyChanged;

            mcp.Port = initialPort + 100;
            mcp.IsDirty.Should().BeTrue();

            Task saveTask = mcp.SaveAsync();

            // Wait until save has started and reached the file persistence window
            await savingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            mcp.PropertyChanged -= onPropertyChanged;

            // Discard while save is in flight
            Task discardTask = mcp.DiscardAsync();

            await discardTask;
            await saveTask;

            fileGate.Release();

            // Assert: UI state reverted to clean and reflects discard
            mcp.Port.Should().Be(initialPort);
            mcp.IsDirty.Should().BeFalse();
            mcp.SaveState.Should().Be(SettingsSaveState.Clean);
            mcp.SaveStateText.Should().Be("已放弃更改");
            mcp.LastError.Should().BeNull();

            // Assert: Persistence did not occur (settings file still has the initial values)
            Result<McpServerSettings> persisted = await (await vm.ServicesAsync()).McpSettings.GetSettingsAsync();
            persisted.IsSuccess.Should().BeTrue();
            persisted.Value.Port.Should().Be(initialPort);
        }
        finally
        {
            if (fileGate.CurrentCount == 0)
            {
                fileGate.Release();
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Mcp_settings_exposes_cli_installation_status_and_path_commands()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-mcp-cli-{Guid.NewGuid():N}.sqlite");
        try
        {
            MainWindowViewModel vm = WithRuntimeDatabasePath(CreateMainWindow(new FakeClipboard()), path);
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            McpSettingsViewModel mcp = vm.Settings.McpSettings;
            await mcp.LoadAsync();

            mcp.CliStatusText.Should().Contain("patchouli-cli");
            mcp.AddCliToPathCommand.Should().NotBeNull();
            mcp.RemoveCliFromPathCommand.Should().NotBeNull();
        }
        finally
        {
            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Remove_mineru_credential_with_confirmation_clears_persisted_token()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-cred-{Guid.NewGuid():N}.sqlite");
        string settingsPath = WriteSettingsFile("");
        FakeDialogService dialogs = new() { Result = ConfirmDialogResult.Confirm };
        try
        {
            MainWindowViewModel vm = new(new FakeClipboard(), dialogs: dialogs, settingsPath: settingsPath)
                { RuntimeDatabasePath = path };
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            (await vm.SaveMinerUSettingsAsync("token-to-remove", "vlm", 300)).Should().BeTrue();
            MinerUConfigurationDialogViewModel beforeRemove = new(vm);
            await beforeRemove.LoadAsync();
            beforeRemove.HasPersistedCredential.Should().BeTrue();

            (await vm.RemoveMinerUCredentialAsync()).Should().BeTrue();

            HostServices services = await vm.ServicesAsync();
            (await services.Credentials.GetActiveSecretForProviderAsync(ProviderIds.MinerU)).IsFailure.Should()
                .BeTrue();
            vm.Shell.MinerUToken.Should().Be("");
            MinerUConfigurationDialogViewModel afterRemove = new(vm);
            await afterRemove.LoadAsync();
            afterRemove.HasPersistedCredential.Should().BeFalse();
            afterRemove.MinerUTokenInput.Should().Be("");
        }
        finally
        {
            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Remove_mineru_credential_cancel_keeps_persisted_token()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ui-cred-{Guid.NewGuid():N}.sqlite");
        string settingsPath = WriteSettingsFile("");
        FakeDialogService dialogs = new() { Result = ConfirmDialogResult.Cancel };
        try
        {
            MainWindowViewModel vm = new(new FakeClipboard(), dialogs: dialogs, settingsPath: settingsPath)
                { RuntimeDatabasePath = path };
            await vm.OpenDatabaseCommand.ExecuteAsync();
            await vm.Library.CreateCommand.ExecuteAsync();
            (await vm.SaveMinerUSettingsAsync("token-to-keep", "vlm", 300)).Should().BeTrue();

            (await vm.RemoveMinerUCredentialAsync()).Should().BeTrue();

            HostServices services = await vm.ServicesAsync();
            (await services.Credentials.GetActiveSecretForProviderAsync(ProviderIds.MinerU)).Value.Should()
                .Be("token-to-keep");
            vm.Shell.MinerUToken.Should().Be("token-to-keep");
            MinerUConfigurationDialogViewModel dialog = new(vm);
            await dialog.LoadAsync();
            dialog.HasPersistedCredential.Should().BeTrue();
        }
        finally
        {
            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }

            if (File.Exists(path))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    private sealed class FakeDialogService : IDialogService
    {
        public object? Result { get; init; }

        public Task ShowDialogAsync(object viewModel)
        {
            return Task.CompletedTask;
        }

        public Task<TResult?> ShowDialogAsync<TResult>(object viewModel)
        {
            return Task.FromResult((TResult?)Result);
        }
    }

    private sealed class CapturingDialogService : IDialogService
    {
        public object? LastViewModel { get; private set; }
        public List<object> ViewModels { get; } = [];

        public Task ShowDialogAsync(object viewModel)
        {
            LastViewModel = viewModel;
            ViewModels.Add(viewModel);
            return Task.CompletedTask;
        }

        public Task<TResult?> ShowDialogAsync<TResult>(object viewModel)
        {
            LastViewModel = viewModel;
            ViewModels.Add(viewModel);
            return Task.FromResult(default(TResult?));
        }
    }

    private sealed record CancelledOutcome : IOperationOutcome
    {
        public bool IsSuccess => false;
        public bool IsCancelled => true;
        public string ErrorMessage => "cancelled";
    }

    private sealed class FakeClipboard : IClipboardService
    {
        public string? Text { get; private set; }

        public Task SetTextAsync(string text)
        {
            Text = text;
            return Task.CompletedTask;
        }

        public Task<string?> GetTextAsync()
        {
            return Task.FromResult(Text);
        }
    }

    private sealed class CapturingLogger : IAppLogger
    {
        public ConcurrentQueue<(string Operation, string Message)> Messages { get; } = new();

        public Task LogAsync(string operation, string message)
        {
            Messages.Enqueue((operation, message));
            return Task.CompletedTask;
        }
    }

    private static SelectedFileSearchRoot SelectedRoot(string path)
    {
        return new SelectedFileSearchRoot(
            path,
            "test",
            FileSearchRootAuthorizationKinds.None,
            null,
            null,
            DateTimeOffset.UtcNow);
    }

    private static int GetFreeTcpPort()
    {
        TcpListener listener = new(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static string CreateMinerUZip(string contentListJson)
    {
        string zipPath = Path.Combine(Path.GetTempPath(), $"ui-mineru-{Guid.NewGuid():N}.zip");
        using ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry("sample_content_list.json");
        using StreamWriter writer = new(entry.Open());
        writer.Write(contentListJson);
        return zipPath;
    }

    private static string WriteSettingsFile(string token, bool rememberLastDatabase = true)
    {
        string path = Path.Combine(Path.GetTempPath(), $"patchouli-appsettings-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, $$"""
                                  {
                                    "Patchouli": {
                                      "RuntimeDatabasePath": "{{Path.Combine(Path.GetTempPath(), $"runtime-{Guid.NewGuid():N}.sqlite").Replace("\\", "/")}}",
                                      "DefaultSyncRoot": "{{Path.Combine(Path.GetTempPath(), $"sync-{Guid.NewGuid():N}").Replace("\\", "/")}}",
                                      "DefaultStagingRoot": "{{Path.Combine(Path.GetTempPath(), $"staging-{Guid.NewGuid():N}").Replace("\\", "/")}}",
                                      "LogDirectory": "{{Path.Combine(Path.GetTempPath(), $"logs-{Guid.NewGuid():N}").Replace("\\", "/")}}",
                                      "RememberLastDatabase": {{rememberLastDatabase.ToString().ToLowerInvariant()}}
                                    },
                                    "MinerU": {
                                      "BaseUrl": "https://mineru.example.test",
                                      "ModelVersion": "vlm",
                                      "IsOcr": true,
                                      "EnableTable": true,
                                      "EnableFormula": true,
                                      "Token": "{{token}}"
                                    }
                                  }
                                  """);
        return path;
    }

    private static IMinerUClient CreateProtocolMinerUClient(MinerUConfiguration config, byte[] zipBytes)
    {
        return new MinerUClient(
            new HttpClient(new MinerUProtocolHandler(request =>
            {
                if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/v4/file-urls/batch")
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"code":0,"data":{"batch_id":"batch-ui","file_urls":["https://upload.example.test/file"]},"msg":"ok"}""")
                    };
                }

                if (request.Method == HttpMethod.Put && request.RequestUri!.Host == "upload.example.test")
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
                }

                if (request.Method == HttpMethod.Get &&
                    request.RequestUri!.AbsolutePath == "/api/v4/extract-results/batch/batch-ui")
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent("""
                                                    {"code":0,"data":{"batch_id":"batch-ui","extract_result":[{"file_name":"selected.pdf","state":"done","err_msg":"","full_zip_url":"https://cdn.example.test/result.zip"}]},"msg":"ok"}
                                                    """)
                    };
                }

                if (request.Method == HttpMethod.Get && request.RequestUri!.Host == "cdn.example.test")
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                        { Content = new ByteArrayContent(zipBytes) };
                }

                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            })),
            new MinerUOptions
            {
                Token = config.Token,
                BaseUrl = "https://mineru.example.test",
                ModelVersion = config.ModelVersion ?? "vlm",
                IsOcr = config.IsOcr,
                EnableTable = config.EnableTable,
                EnableFormula = config.EnableFormula,
                PollingIntervalMs = 1,
                PollingTimeoutSeconds = 5
            });
    }

    private sealed class MinerUProtocolHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public MinerUProtocolHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class PageLimitedMinerUClient : IMinerUClient
    {
        private readonly int _maxPages;

        public PageLimitedMinerUClient(int maxPages)
        {
            _maxPages = maxPages;
        }

        public bool IsConfigured => true;
        public List<MinerUUploadRequest> AcceptedRequests { get; } = new();

        /// <summary>
        /// Page counts observed at upload-acceptance time. Successful MinerU runs delete
        /// their ephemeral work artifacts (issue #57), so the recorded value is what the
        /// test asserts on instead of reopening the upload path after the run.
        /// </summary>
        public List<int> AcceptedPdfPageCounts { get; } = new();

        public async Task<Result<MinerUUploadBatch>> RequestUploadUrlsAsync(
            IReadOnlyList<MinerUUploadRequest> files,
            CancellationToken cancellationToken = default)
        {
            MinerUUploadRequest request = files.Single();
            int pageCount = await new PdfiumDocumentEngine().GetPageCountAsync(request.LocalPath, cancellationToken);
            if (pageCount > _maxPages)
            {
                return Result<MinerUUploadBatch>.Failure(MinerUProviderStatus.UploadUrlFailed,
                    $"number of pages exceeds limit ({_maxPages} pages), please split the file and try again");
            }

            AcceptedRequests.Add(request);
            AcceptedPdfPageCounts.Add(pageCount);
            string batchId = $"batch-{AcceptedRequests.Count}";
            return Result<MinerUUploadBatch>.Success(new MinerUUploadBatch(batchId,
            [
                new MinerUFileUploadUrl(request.FileName, "https://upload.example.test/file", request.DataId)
            ]));
        }

        public Task<Result> UploadFileAsync(string uploadUrl, string localPath,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result.Success());
        }

        public Task<Result<MinerUPollResult>> PollExtractResultAsync(string batchId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<MinerUPollResult>.Success(
                new MinerUPollResult(batchId, MinerUProviderStatus.Done, null, null)));
        }

        public Task<Result<MinerUDownloadedResult>> WaitForCompletionAndDownloadAsync(
            string batchId,
            string downloadDirectory,
            CancellationToken cancellationToken = default,
            IProgress<OcrTaskStageProgress>? progress = null)
        {
            Directory.CreateDirectory(downloadDirectory);
            string zipPath = Path.Combine(downloadDirectory, $"{batchId}.zip");
            using ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            ZipArchiveEntry entry = archive.CreateEntry("sample_content_list_v2.json");
            using StreamWriter writer = new(entry.Open());
            writer.Write($$"""
                           [[{"type":"paragraph","content":{"paragraph_content":[{"type":"text","content":"{{batchId}}"}]},"bbox":[0,0,100,100]}]]
                           """);
            return Task.FromResult(Result<MinerUDownloadedResult>.Success(
                new MinerUDownloadedResult(batchId, zipPath, MinerUProviderStatus.Done)));
        }
    }

    private sealed class RecordingRegionEngine : IOcrRunEngine
    {
        public event EventHandler<OcrCommitCompletedEventArgs>? CommitCompleted
        {
            add { }
            remove { }
        }

        private readonly PageId _pageId;
        private readonly DocumentTreeRevisionId _regionRevisionId;

        public RecordingRegionEngine(DocumentInstanceId documentInstanceId, PageId pageId,
            DocumentTreeRevisionId regionRevisionId)
        {
            _pageId = pageId;
            _regionRevisionId = regionRevisionId;
            OcrPresetVersion version = new(OcrPresetVersionId.New(), OcrPresetId.New(), OcrEngineIds.Mock, "model",
                null, "{}", false, DateTimeOffset.UtcNow);
            Version = version;
            Run = new OcrRun(OcrRunId.New(), documentInstanceId, version.PresetId, version.PresetVersionId,
                version.EngineId, version.ModelId, "{}", null, null, null, OcrRunState.Completed,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        }

        public List<string> Calls { get; } = [];
        public OcrPresetVersion Version { get; }
        public OcrRun Run { get; }

        public Task<Result<OcrRun>> ExecuteAsync(OcrRunExecutionRequest request,
            OcrRunExecutionContext? execution = null, CancellationToken cancellationToken = default,
            IProgress<OcrTaskStageProgress>? progress = null)
        {
            request.Scope.Should().Be(OcrRunExecutionScope.Region);
            request.DocumentInstanceId.Should().Be(Run.DocumentInstanceId);
            request.PresetId.Should().Be(Version.PresetId);
            request.PresetVersionId.Should().Be(Version.PresetVersionId);
            request.PageIds.Should().Equal(_pageId);
            request.RegionBBox.Should().NotBeNull();
            if (execution is not null)
            {
                Result binding = execution.ReportRunCreated(Run.OcrRunId);
                binding.IsSuccess.Should().BeTrue(binding.ErrorMessage);
            }

            return RunPresetOnRegionAsync(request.DocumentInstanceId, request.PresetId,
                request.PageIds[0], request.RegionBBox!.Value, cancellationToken);
        }

        public Task<Result<OcrPresetVersion>> ResolvePresetVersionAsync(OcrPresetId presetId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<OcrPresetVersion>.Success(Version));
        }

        public Task<Result<OcrRun>> RunPresetOnRegionAsync(DocumentInstanceId documentInstanceId,
            OcrPresetId presetId, PageId pageId, NormalizedBBox regionBBox,
            CancellationToken cancellationToken = default, int? rotationDegrees = null)
        {
            Calls.Add("region");
            return Task.FromResult(Result<OcrRun>.Success(Run));
        }

        public Task<Result<IReadOnlyList<OcrPageResult>>> ListPageResultsAsync(OcrRunId runId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<IReadOnlyList<OcrPageResult>>.Success([
                new OcrPageResult(OcrPageResultId.New(), runId, _pageId, OcrPageResultState.Succeeded,
                    _regionRevisionId, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
            ]));
        }

        public Task<Result<OcrRun>> GetRunAsync(OcrRunId runId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<OcrRun>.Success(Run));
        }

        public Task<Result<IReadOnlyList<PageId>>> ListPageIdsAsync(DocumentInstanceId documentInstanceId,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> ReconcileInterruptedRunsAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<OcrQueueTask>> QueueDocumentOcrAsync(DocumentInstanceId documentInstanceId,
            OcrPresetId presetId, IReadOnlyList<PageId> pageIds, string engineId, string adapterKind,
            string? providerId, string priority, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<OcrRun>> RunPresetOnDocumentAsync(DocumentInstanceId documentInstanceId,
            OcrPresetId presetId, CancellationToken cancellationToken = default,
            IProgress<OcrTaskStageProgress>? progress = null)
        {
            throw new NotSupportedException();
        }

        public Task<Result<OcrRun>> RunPresetOnPagesAsync(DocumentInstanceId documentInstanceId, OcrPresetId presetId,
            IReadOnlyList<PageId> pageIds, CancellationToken cancellationToken = default,
            IProgress<OcrTaskStageProgress>? progress = null, int? rotationDegrees = null)
        {
            throw new NotSupportedException();
        }

        public Task<Result<OcrRegionCandidate>> RecognizeRegionCandidateAsync(DocumentInstanceId documentInstanceId,
            OcrPresetId presetId, PageId pageId, NormalizedBBox regionBBox,
            CancellationToken cancellationToken = default, int? rotationDegrees = null)
        {
            throw new NotSupportedException();
        }

        public Task<Result> CancelRunAsync(OcrRunId runId, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> UnsetCurrentOcrAsync(DocumentInstanceId documentInstanceId,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> HideOcrRunAsync(OcrRunId runId, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<OcrCandidateCommit>> CommitCandidateRunAsync(OcrRunId runId,
            IReadOnlyList<PageId>? selectedPages = null, CancellationToken cancellationToken = default,
            IProgress<OcrTaskStageProgress>? progress = null)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class StubLogicalPageTrees : IDocumentTreeService
    {
        private readonly DocumentInstanceId _documentInstanceId;
        private readonly PageId _pageId;
        private readonly DocumentTreeRevision _currentRevision;

        public StubLogicalPageTrees(DocumentInstanceId documentInstanceId, PageId pageId)
        {
            _documentInstanceId = documentInstanceId;
            _pageId = pageId;
            _currentRevision = new DocumentTreeRevision(DocumentTreeRevisionId.New(), documentInstanceId, pageId, null,
                DocumentTreeRevisionSource.Import, DocumentTreeRevisionStatus.Committed, true, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
        }

        public DocumentBoxId LogicalPageBoxId { get; } = DocumentBoxId.New();
        public DocumentTreeRevisionId RegionRevisionId { get; } = DocumentTreeRevisionId.New();

        public Task<Result<DocumentTreeRevision>> GetCurrentRevisionAsync(DocumentInstanceId documentInstanceId,
            PageId pageId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<DocumentTreeRevision>.Success(_currentRevision));
        }

        public Task<Result<IReadOnlyList<DocumentBox>>> ListBoxesAsync(DocumentTreeRevisionId treeRevisionId,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<DocumentBox> boxes;
            if (treeRevisionId == _currentRevision.TreeRevisionId)
            {
                boxes =
                [
                    new DocumentBox(_currentRevision.TreeRevisionId, LogicalPageBoxId, _documentInstanceId, _pageId,
                        null, null, DocumentBoxType.LogicalPage, null, new NormalizedBBox(0, 0, 1, 1), null,
                        null, null, null, false)
                ];
            }
            else if (treeRevisionId == RegionRevisionId)
            {
                boxes =
                [
                    new DocumentBox(RegionRevisionId, DocumentBoxId.New(), _documentInstanceId, _pageId,
                        LogicalPageBoxId, null, DocumentBoxType.Text, null, new NormalizedBBox(.1, .2, .3, .4),
                        new TextBoxPayload("queued region text"), null, null, null, false)
                ];
            }
            else
            {
                boxes = [];
            }

            return Task.FromResult(Result<IReadOnlyList<DocumentBox>>.Success(boxes));
        }

        public Task<Result> ValidateStoredTreesAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<DocumentTreeRevision>> BeginWorkingRevisionAsync(DocumentInstanceId documentInstanceId,
            PageId pageId, IReadOnlyList<DocumentBoxSeed> boxes, string source,
            DocumentTreeRevisionId? parentTreeRevisionId = null, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<DocumentTreeRevision>.Success(new DocumentTreeRevision(
                DocumentTreeRevisionId.New(), documentInstanceId, pageId, parentTreeRevisionId, source,
                DocumentTreeRevisionStatus.Working, false, DateTimeOffset.UtcNow, null)));
        }

        public Task<Result<DocumentTreeRevision>> CommitWorkingRevisionAsync(DocumentTreeRevisionId workingRevisionId,
            DocumentCommitId? commitId = null, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<DocumentTreeRevision>.Success(new DocumentTreeRevision(
                workingRevisionId, _documentInstanceId, _pageId, _currentRevision.TreeRevisionId,
                DocumentTreeRevisionSource.Import, DocumentTreeRevisionStatus.Committed, true, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow)));
        }

        public Task<Result<DocumentCommit>> CreateDocumentCommitAsync(DocumentInstanceId documentInstanceId,
            string source, string? message = null, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<DocumentCommit>.Success(new DocumentCommit(
                DocumentCommitId.New(), documentInstanceId, null, source, message, DateTimeOffset.UtcNow)));
        }

        public Task<Result<PageEditSession>> BeginPageEditAsync(DocumentInstanceId documentInstanceId, PageId pageId,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<IReadOnlyList<DocumentTreeRevision>>> ListRevisionsAsync(
            DocumentInstanceId documentInstanceId, PageId pageId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<IReadOnlyList<DocumentTreeRevision>>.Success([_currentRevision]));
        }

        public Task<Result<IReadOnlyList<DocumentCommitDetail>>> ListDocumentCommitsAsync(
            DocumentInstanceId documentInstanceId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<IReadOnlyList<DocumentCommitDetail>>.Success(
                Array.Empty<DocumentCommitDetail>()));
        }

        public Task<Result<DocumentTreeRevision>> RevertToRevisionAsync(DocumentInstanceId documentInstanceId,
            PageId pageId, DocumentTreeRevisionId targetRevisionId,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<DocumentTreeRevision>> CommitPageEditAsync(PageEditSessionId sessionId,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> DiscardPageEditAsync(PageEditSessionId sessionId,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }
}
