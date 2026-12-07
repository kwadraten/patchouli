using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.CitationInterop;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.UseCases;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Citations;

namespace Patchouli.Tests.CitationInterop;

public sealed class CitationUseCaseTests
{
    [Fact]
    public void Contract_references_only_Core_and_exposes_no_service_graph()
    {
        typeof(ILibraryUseCases).Assembly.GetReferencedAssemblies()
            .Where(reference => reference.Name!.StartsWith("Patchouli.", StringComparison.Ordinal))
            .Select(reference => reference.Name).Should().Equal("Patchouli.Core");
        typeof(ILibraryUseCases).GetProperties().Select(property => property.PropertyType)
            .Should().BeEquivalentTo([
                typeof(LibrarySessionKind), typeof(LibrarySessionCapabilities), typeof(ICitationUseCases),
                typeof(Patchouli.Core.Capture.IWebCaptureService),
                typeof(Patchouli.Core.Capture.ITranslationCaptureService),
                typeof(ILibraryCatalogUseCases), typeof(ILibraryTaxonomyUseCases),
                typeof(UseCases.Changes.ILibraryChangeUseCases),
                typeof(UseCases.Import.ILibraryImportUseCases), typeof(UseCases.Browse.ILibraryBrowseUseCases),
                typeof(UseCases.ItemRead.ILibraryItemReadUseCases),
                typeof(UseCases.Documents.IDocumentExportUseCases),
                typeof(UseCases.Documents.IPageContentUseCases),
                typeof(UseCases.Documents.IDocumentPageReadUseCases),
                typeof(UseCases.ItemWrite.ILibraryItemWriteUseCases),
                typeof(UseCases.Documents.IDocumentMapReadUseCases),
                typeof(UseCases.Documents.ITranslationReadUseCases),
                typeof(UseCases.Resources.IStyleReadUseCases),
                typeof(UseCases.Resources.ILibraryAggregateReadUseCases),
                typeof(UseCases.Resources.ILegacyBibReadUseCases),
                typeof(UseCases.Snapshots.ILibrarySnapshotUseCases),
                typeof(UseCases.Ocr.ILibraryOcrQueueUseCases),
                typeof(UseCases.Ocr.ILibraryOcrPresetUseCases),
                typeof(UseCases.Media.IDocumentMediaUseCases),
                typeof(UseCases.Search.ILibrarySearchUseCases)
            ]);
        typeof(ICitationUseCases).GetMethods().SelectMany(method => method.GetParameters())
            .Should().NotContain(parameter => parameter.ParameterType == typeof(object));
        typeof(ILibraryCatalogUseCases).GetMethods().SelectMany(method => method.GetParameters())
            .Should().NotContain(parameter => parameter.ParameterType == typeof(object));
    }

    [Fact]
    public void Catalog_contract_rows_carry_no_device_local_paths_or_file_identity()
    {
        // The catalog summary DTO is strictly path-free (issue #84): no source path, directory,
        // linked file name, FileAsset id or native handle may ever appear on it.
        string[] forbiddenNameFragments =
            ["path", "directory", "filename", "fileasset", "handle", "location"];
        foreach (Type contractType in new[] { typeof(LibraryCatalogItem), typeof(LibraryCatalogPage) })
        {
            contractType.GetProperties()
                .Select(property => property.Name)
                .Should().NotContain(name => forbiddenNameFragments.Any(fragment =>
                        name.Contains(fragment, StringComparison.OrdinalIgnoreCase)),
                    $"{contractType.Name} is the path-free catalog contract");
        }

        // The watermark is identity plus observation revision only, and the browse request's
        // filter slots stay the read model's own semantics.
        typeof(LibraryWatermark).GetProperties().Select(property => property.Name)
            .Should().Equal("LibraryId", "LibraryRevision");
        typeof(LibraryCatalogBrowseRequest).GetProperties().Select(property => property.Name)
            .Should().Equal("Limit", "After", "RequiredTags", "RequiredCollection", "UntaggedOnly", "Search");
    }

    [Fact]
    public async Task Local_worker_boundary_returns_original_result_and_drains_before_closing()
    {
        LocalUseCaseExecution execution = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Result<string> original = Result<string>.Success("direct result");
        SynchronizationContext previous = SynchronizationContext.Current!;
        SynchronizationContext caller = new();
        Task<Result<string>> operation;
        try
        {
            SynchronizationContext.SetSynchronizationContext(caller);
            operation = execution.RunAsync(async () =>
            {
                SynchronizationContext.Current.Should().NotBeSameAs(caller);
                entered.TrySetResult();
                await release.Task;
                return original;
            }, CancellationToken.None);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Task drain = execution.StopAdmissionAndDrainAsync();
            drain.IsCompleted.Should().BeFalse("real admitted work has not finished");
            Result<string> denied = await execution.RunAsync(() => Task.FromResult(original), CancellationToken.None);
            denied.ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
            release.TrySetResult();
            (await operation).Should().BeSameAs(original, "local execution adds no serialization or result copy");
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
            await execution.StopAdmissionAndDrainAsync();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Cancellation_and_exception_release_admission_accounting()
    {
        LocalUseCaseExecution execution = new();
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        // The lambda captures the token value, not the disposable source, so no disposed
        // closure is created by the delegate.
        CancellationToken cancelledToken = cancellation.Token;
        Func<Task> cancelled = () => execution.RunAsync(() => Task.FromResult(Result<string>.Success("never")),
            cancelledToken);
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        Func<Task> failed = () => execution.RunAsync<string>(() => throw new InvalidOperationException("probe"),
            CancellationToken.None);
        await failed.Should().ThrowAsync<InvalidOperationException>();
        await execution.StopAdmissionAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Composite_output_and_public_formatter_re_resolve_untrusted_keys()
    {
        await using InteropTestContext context = await InteropTestContext.CreateAsync();
        ItemMetadata item = await context.CreateItemAsync(new CreateItemRequest("book", "Contract Book"));
        ICitationUseCases citations = context.Interop;
        Result<CitationOutput> produced = await citations.ProduceCitationAsync(new CitationOutputRequest(
            [new CitationBridgePickEntry(item.ItemId, " 12 ")], "latex", new CitationFormatOptions()));
        produced.IsSuccess.Should().BeTrue(produced.ErrorMessage);
        produced.Value.Pick.Entries.Single().CitationKey.Should().Be(item.CitationKey);
        produced.Value.Pick.Entries.Single().Locator.Should().Be("12");
        produced.Value.Formatted.Body.Should().Contain(item.CitationKey);

        CitationPick forged = new([new CitationPickEntry(item.ItemId, "forged-key")]);
        Result<CitationFormattedOutput> formatted = await citations.FormatPickAsync(forged, "latex",
            new CitationFormatOptions());
        formatted.IsSuccess.Should().BeTrue(formatted.ErrorMessage);
        formatted.Value.Body.Should().Contain(item.CitationKey).And.NotContain("forged-key");
        await context.Items.DeleteItemAsync(item.ItemId);
        Result<CitationFormattedOutput> stale =
            await citations.FormatPickAsync(forged, "latex", new CitationFormatOptions());
        stale.ErrorCode.Should().Be(AppErrorCodes.NotFound);
    }

    [Fact]
    public async Task Picker_bounds_and_filter_are_enforced_by_owner()
    {
        await using InteropTestContext context = await InteropTestContext.CreateAsync();
        ItemMetadata book = await context.CreateItemAsync(new CreateItemRequest("book", "Citable"));
        await context.CreateItemAsync(new CreateItemRequest("general", "Not Citable"));
        Result<IReadOnlyList<CitationPickerItem>> found = await context.Interop.QueryPickerAsync("", 1);
        found.IsSuccess.Should().BeTrue(found.ErrorMessage);
        found.Value.Should().ContainSingle(row => row.ItemId == book.ItemId);
        (await context.Interop.QueryPickerAsync("", CitationLimits.MaxPickerResults + 1)).ErrorCode
            .Should().Be(AppErrorCodes.ValidationFailed);
        (await context.Interop.SearchAsync(new string('x', CaywCompatibility.MaxSearchQueryLength + 1))).ErrorCode
            .Should().Be(AppErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task Bibliography_import_creates_metadata_and_rejects_implicit_file_access()
    {
        await using InteropTestContext context = await InteropTestContext.CreateAsync();
        BiblatexEntryDto entry = Entry("Imported Contract Book");
        Result<BiblatexImportApplyResult> imported = await context.Interop.ImportEntryAsync(entry);
        imported.IsSuccess.Should().BeTrue(imported.ErrorMessage);
        imported.Value.CreatedItemIds.Should().ContainSingle();
        imported.Value.UpdatedItemIds.Should().BeEmpty();
        Result<IReadOnlyList<CitationItemProjection>> found =
            await context.Interop.SearchAsync("Imported Contract Book");
        found.IsSuccess.Should().BeTrue(found.ErrorMessage);
        found.Value.Should().ContainSingle();

        Result<BiblatexImportApplyResult> rejected =
            await context.Interop.ImportEntryAsync(entry with { File = "peer-secret.pdf" });
        rejected.ErrorCode.Should().Be("bibliography_attachment_unavailable");
        // Preview refuses the same implicit file access, at the owner, before mapping.
        context.Helper.ParsedEntries = [entry with { File = "peer-secret.pdf" }];
        (await context.Interop.PreviewImportAsync("@book{with-file}")).ErrorCode
            .Should().Be("bibliography_attachment_unavailable");
        context.Helper.ParsedEntries = null;
        (await context.Interop.PreviewImportAsync(new string('x', CitationLimits.MaxImportTextLength + 1)))
            .ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        // The fixture helper intentionally cannot parse; the owner must propagate that failure, not empty-success.
        (await context.Interop.PreviewImportAsync("not biblatex")).ErrorCode.Should()
            .Be(AppErrorCodes.BiblatexParseFailed);
    }

    [Fact]
    public async Task Bibliography_preview_import_success_path_projects_metadata_and_creates_the_item()
    {
        await using InteropTestContext context = await InteropTestContext.CreateAsync();
        // Only the helper parse step is scripted (the native binary has its own
        // skip-if-absent coverage); planning, preview, validation and the apply
        // write all run in the real owner services over the real database.
        BiblatexEntryDto entry = Entry("Previewed Contract Book") with
        {
            Persons = new Dictionary<string, IReadOnlyList<BiblatexPersonDto>>
            {
                ["author"] = [new BiblatexPersonDto("Austen", "Jane")]
            }
        };
        context.Helper.ParsedEntries = [entry];

        Result<IReadOnlyList<BibliographyImportCandidate>> preview =
            await context.Interop.PreviewImportAsync("@book{previewed-contract}");
        preview.IsSuccess.Should().BeTrue(preview.ErrorMessage);
        preview.Value.Should().ContainSingle();
        BibliographyImportCandidate candidate = preview.Value.Single();
        candidate.Entry.Should().Be(entry);
        candidate.Preview.SourceEntryKey.Should().Be(entry.Key);
        candidate.Preview.SourceEntryType.Should().Be(entry.EntryType);
        candidate.Preview.ItemType.Should().Be("book");
        candidate.Preview.Title.Should().Be("Previewed Contract Book");
        candidate.Preview.Authors.Should().Equal("Jane Austen");
        candidate.Preview.PublicationTitle.Should().BeNull();
        candidate.Preview.Publisher.Should().BeNull();
        candidate.Preview.Warnings.Should().BeEmpty();

        Result<BiblatexImportApplyResult> imported = await context.Interop.ImportEntryAsync(candidate.Entry);
        imported.IsSuccess.Should().BeTrue(imported.ErrorMessage);
        imported.Value.CreatedItemIds.Should().ContainSingle();
        Result<IReadOnlyList<CitationItemProjection>> found =
            await context.Interop.SearchAsync("Previewed Contract Book");
        found.IsSuccess.Should().BeTrue(found.ErrorMessage);
        found.Value.Should().ContainSingle();
    }

    private static BiblatexEntryDto Entry(string title)
    {
        return new BiblatexEntryDto("imported", "book", false,
            new Dictionary<string, string> { ["title"] = title },
            new Dictionary<string, IReadOnlyList<BiblatexPersonDto>>(), new Dictionary<string, BiblatexDateDto>(),
            [], null, true, new BiblatexVerifyDto([], [], []));
    }
}
