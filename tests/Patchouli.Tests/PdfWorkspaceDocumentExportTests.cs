using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Ocr;
using Patchouli.UI;
using Patchouli.UI.ViewModels;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
public sealed class PdfWorkspaceDocumentExportTests(AvaloniaSharedSessionFixture headless)
{
    [Theory]
    [InlineData("原文", DocumentExportMode.Source)]
    [InlineData("译文", DocumentExportMode.Translation)]
    [InlineData("双语", DocumentExportMode.Bilingual)]
    [InlineData("Original", DocumentExportMode.Source, "en")]
    [InlineData("Translated", DocumentExportMode.Translation, "en")]
    [InlineData("Bilingual", DocumentExportMode.Bilingual, "en")]
    public async Task Construct_and_export_use_only_text_contract_no_edit_session_snapshot_or_local_Library(
        string label, DocumentExportMode mode, string language = "zh-CN")
    {
        await headless.Session.Dispatch<bool>(async () =>
        {
            using TemporaryAppSettingsFile settings = new();
            string destination = Path.Combine(Path.GetDirectoryName(settings.Path)!, "export.md");
            Picker picker = new(destination);
            MainWindowViewModel main = new(new Clipboard(), settingsPath: settings.Path, filePicker: picker);
            DocumentInstanceId document = DocumentInstanceId.New();
            using IDisposable scope = UiCultureScope.Enter(language);
            using PdfWorkspaceViewModel page = new(main, Item(document.ToString()));
            page.SelectedReadingContentMode = label;
            page.ShowsTranslationOnly().Should().Be(mode == DocumentExportMode.Translation);
            page.IsTranslationCompareVisible.Should().Be(mode == DocumentExportMode.Bilingual);
            int previews = 0;
            page.PageRenderPreviewHandler = (_, _) =>
            {
                previews++;
                throw new InvalidOperationException("No snapshot permitted");
            };
            Export exports = new((id, selectedMode) =>
            {
                id.Should().Be(document);
                selectedMode.Should().Be(mode);
                return Result<DocumentExportPayload>.Success(new DocumentExportPayload("rendered committed content"));
            });
            page.DocumentExportUseCasesHandler = () => Task.FromResult<IDocumentExportUseCases>(exports);
            page.EditSessionId.Should().BeNull();
            main.HasOpenRuntimeDatabase.Should().BeFalse();
            page.SelectedTranslationExportMode = label;
            await page.ExportDocumentTranslationCommand.ExecuteAsync();
            exports.Calls.Should().Be(1);
            picker.Calls.Should().Be(1);
            (await File.ReadAllTextAsync(destination)).Should().Be("rendered committed content");
            previews.Should().Be(0);
            page.EditSessionId.Should().BeNull();
            main.HasOpenRuntimeDatabase.Should()
                .BeFalse("export must not obtain a HostServices fallback or page snapshot");
            await main.ShutdownAsync();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Generation_switch_or_export_failure_never_writes_the_device_destination()
    {
        await headless.Session.Dispatch(async () =>
        {
            using TemporaryAppSettingsFile settings = new();
            string destination = Path.Combine(Path.GetDirectoryName(settings.Path)!, "unchanged.md");
            await File.WriteAllTextAsync(destination, "keep existing file");
            MainWindowViewModel main = new(new Clipboard(), settingsPath: settings.Path,
                filePicker: new Picker(destination));
            using PdfWorkspaceViewModel page = new(main, Item(DocumentInstanceId.New().ToString()));
            page.DocumentExportUseCasesHandler = () => Task.FromResult<IDocumentExportUseCases>(new Export((_, _) =>
                Result<DocumentExportPayload>.Failure(DocumentExportErrors.ExportFailed, "formatter failed")));
            await page.ExportDocumentTranslationCommand.ExecuteAsync();
            main.Status.Should().Be("formatter failed");
            (await File.ReadAllTextAsync(destination)).Should().Be("keep existing file");
            page.DocumentExportUseCasesHandler = () => Task.FromResult<IDocumentExportUseCases>(new Export((_, _) =>
            {
                typeof(MainWindowViewModel).GetField("_libraryGeneration",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                    .SetValue(main, main.LibraryGeneration + 1);
                return Result<DocumentExportPayload>.Success(
                    new DocumentExportPayload("stale export must not be written"));
            }));
            await page.ExportDocumentTranslationCommand.ExecuteAsync();
            (await File.ReadAllTextAsync(destination)).Should().Be("keep existing file");
            page.EditSessionId.Should().BeNull();
            main.HasOpenRuntimeDatabase.Should().BeFalse();
            await main.ShutdownAsync();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Missing_document_is_explicit_and_does_not_open_picker_or_export_or_snapshot()
    {
        await headless.Session.Dispatch(async () =>
        {
            using TemporaryAppSettingsFile settings = new();
            Picker picker = new(null);
            MainWindowViewModel main = new(new Clipboard(), settingsPath: settings.Path, filePicker: picker);
            using PdfWorkspaceViewModel page = new(main, Item(null));
            page.DocumentExportUseCasesHandler = () =>
                throw new InvalidOperationException("No document must not request export");
            await page.ExportDocumentTranslationCommand.ExecuteAsync();
            main.Status.Should().Be("No document was selected for export.");
            main.StatusIsError.Should().BeTrue();
            picker.Calls.Should().Be(0);
            page.EditSessionId.Should().BeNull();
            main.HasOpenRuntimeDatabase.Should().BeFalse();
            await main.ShutdownAsync();
            return true;
        }, CancellationToken.None);
    }

    private static LibraryItemViewModel Item(string? document)
    {
        return new LibraryItemViewModel(ItemId.New().ToString(), "export", "book", "", "", "", null,
            document, FileAssetId.New().ToString(), "source.pdf", "", 1, 0, "", _ => Task.CompletedTask,
            _ => Task.CompletedTask);
    }

    private sealed class Export(Func<DocumentInstanceId, DocumentExportMode, Result<DocumentExportPayload>> read)
        : IDocumentExportUseCases
    {
        public int Calls { get; private set; }

        public Task<Result<DocumentExportPayload>> ExportMarkdownAsync(DocumentInstanceId documentId,
            DocumentExportMode mode, CancellationToken token = default)
        {
            Calls++;
            return Task.FromResult(read(documentId, mode));
        }
    }

    private sealed class Picker(string? path) : IFilePickerService
    {
        public int Calls { get; private set; }

        public Task<string?> OpenFileAsync(string title, string filterName, IReadOnlyList<string> patterns)
        {
            throw new NotSupportedException();
        }

        public Task<string?> SaveFileAsync(string title, string suggestedFileName, string filterName,
            IReadOnlyList<string> patterns)
        {
            Calls++;
            return Task.FromResult(path);
        }
    }

    private sealed class Clipboard : IClipboardService
    {
        public Task SetTextAsync(string text)
        {
            return Task.CompletedTask;
        }

        public Task<string?> GetTextAsync()
        {
            return Task.FromResult<string?>(null);
        }
    }
}
