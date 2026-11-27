using FluentAssertions;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Host.Translation;
using Patchouli.Host.UseCases;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class ContinuationBookReadingExportTests
{
    [Theory]
    [InlineData(DocumentExportMode.Source, false)]
    [InlineData(DocumentExportMode.Translation, false)]
    [InlineData(DocumentExportMode.Bilingual, false)]
    [InlineData(DocumentExportMode.Source, true)]
    [InlineData(DocumentExportMode.Translation, true)]
    [InlineData(DocumentExportMode.Bilingual, true)]
    public async Task Document_export_capability_matches_existing_formatter_for_each_mode_without_edit_or_snapshot(
        DocumentExportMode mode, bool crossPage)
    {
        (DocumentInstanceId document, TranslationDocumentExporter exporter, _, _) = CreateExporter(crossPage);
        int lookups = 0;
        IDocumentInstanceService documents = Stub<IDocumentInstanceService>((method, args) =>
        {
            method.Name.Should().Be(nameof(IDocumentInstanceService.GetDocumentInstanceAsync));
            lookups++;
            return Task.FromResult(Result<DocumentInstance>.Success(Document(document)));
        });
        LocalDocumentExportUseCases export = new(documents, exporter);
        lookups.Should().Be(0, "construction must never open a document/page/edit session");
        Result<DocumentExportPayload> actual = await export.ExportMarkdownAsync(document, mode);
        actual.IsSuccess.Should().BeTrue(actual.ErrorMessage);
        TranslationExportMode oldMode = mode switch
        {
            DocumentExportMode.Source => TranslationExportMode.Source,
            DocumentExportMode.Translation => TranslationExportMode.Translation, _ => TranslationExportMode.Bilingual
        };
        actual.Value.Markdown.Should().Be((await exporter.ExportMarkdownAsync(document, oldMode)).Value);
        lookups.Should().Be(1);
        // CreateExporter's proxies permit ONLY page-list/current-revision/box/compiled-text/translation reads.
        // Any BeginPageEdit/working revision or native snapshot request would throw and fail parity.
        await export.StopAsync();
        (await export.ExportMarkdownAsync(document, mode)).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
    }

    [Fact]
    public async Task Missing_unknown_and_exporter_failure_are_distinct_errors_not_empty_success()
    {
        (DocumentInstanceId document, TranslationDocumentExporter exporter, _, _) = CreateExporter(false);
        IDocumentInstanceService unknown = Stub<IDocumentInstanceService>((method, args) =>
            Task.FromResult(Result<DocumentInstance>.Failure(AppErrorCodes.NotFound, "missing document")));
        LocalDocumentExportUseCases export = new(unknown, exporter);
        (await export.ExportMarkdownAsync(default, DocumentExportMode.Source)).ErrorCode.Should()
            .Be(DocumentExportErrors.NoDocument);
        (await export.ExportMarkdownAsync(document, DocumentExportMode.Source)).ErrorCode.Should()
            .Be(DocumentExportErrors.UnknownDocument);
        IPageService failedPages = Stub<IPageService>((method, args) =>
            Task.FromResult(Result<IReadOnlyList<Page>>.Failure("formatter_failure", "original formatter failure")));
        IDocumentTreeService noTrees = Stub<IDocumentTreeService>((method, args) =>
            throw new InvalidOperationException("No edit or snapshot allowed"));
        IDocumentMarkdownCompiler noCompiler = Stub<IDocumentMarkdownCompiler>((method, args) =>
            throw new InvalidOperationException("No formatter expected"));
        IPageTranslationService noTranslation = Stub<IPageTranslationService>((method, args) =>
            throw new InvalidOperationException("No translation expected"));
        IDocumentInstanceService exists = Stub<IDocumentInstanceService>((method, args) =>
            Task.FromResult(Result<DocumentInstance>.Success(Document(document))));
        LocalDocumentExportUseCases failed = new(exists,
            new TranslationDocumentExporter(failedPages, noTrees, noCompiler, noTranslation));
        Result<DocumentExportPayload> result = await failed.ExportMarkdownAsync(document, DocumentExportMode.Source);
        result.ErrorCode.Should().Be(DocumentExportErrors.ExportFailed);
        result.ErrorMessage.Should().Be("original formatter failure");
    }

    [Fact]
    public async Task Zero_page_document_is_explicit_no_content_and_never_an_empty_export_file()
    {
        DocumentInstanceId document = DocumentInstanceId.New();
        IDocumentInstanceService exists = Stub<IDocumentInstanceService>((method, args) =>
            Task.FromResult(Result<DocumentInstance>.Success(Document(document))));
        IPageService empty =
            Stub<IPageService>((method, args) => Task.FromResult(Result<IReadOnlyList<Page>>.Success([])));
        IDocumentTreeService noTrees = Stub<IDocumentTreeService>((method, args) =>
            throw new InvalidOperationException("No edit or snapshot allowed"));
        IDocumentMarkdownCompiler noCompiler =
            Stub<IDocumentMarkdownCompiler>((method, args) => throw new NotSupportedException());
        IPageTranslationService noTranslation =
            Stub<IPageTranslationService>((method, args) => throw new NotSupportedException());
        Result<DocumentExportPayload> result =
            await new LocalDocumentExportUseCases(exists,
                    new TranslationDocumentExporter(empty, noTrees, noCompiler, noTranslation))
                .ExportMarkdownAsync(document, DocumentExportMode.Source);
        result.ErrorCode.Should().Be(DocumentExportErrors.NoContent);
    }

    private static DocumentInstance Document(DocumentInstanceId id)
    {
        return new DocumentInstance(id, ItemId.New(), null, "export", "primary_scan", true, "active",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
    }
}
