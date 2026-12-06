using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Ocr;
using Patchouli.Tests.Architecture;
using Patchouli.UI;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;
using Patchouli.UseCases.Media;

namespace Patchouli.Tests;

public sealed class DevicePdfWorkspaceOcrContractTests
{
    [Fact]
    public void Shared_workspace_contract_depends_only_on_core_within_patchouli()
    {
        typeof(IDevicePdfWorkspace).Assembly.GetReferencedAssemblies()
            .Where(assembly => assembly.Name!.StartsWith("Patchouli.", StringComparison.Ordinal))
            .Select(assembly => assembly.Name).Should().Equal("Patchouli.Core");
    }

    [Fact]
    public void Workspace_ocr_dependencies_are_limited_to_legacy_signatures()
    {
        string workspace = typeof(PdfWorkspaceViewModel).FullName!;
        AssemblyDependencyScanner.Scan(typeof(PdfWorkspaceViewModel).Assembly.Location,
                UiBusinessBoundaryTests.RestrictedAssemblies)
            .Where(edge => edge.Owner == workspace && edge.TargetAssembly == "Patchouli.Ocr")
            .Select(edge => edge.TargetType)
            .Should().BeEquivalentTo(new[]
            {
                typeof(OcrRegionCandidate).FullName!,
                typeof(PageRenderRequest).FullName!,
                typeof(PdfPagePixelBufferLease).FullName!
            });
    }

    [Fact]
    public async Task Preview_bridge_preserves_request_and_normalizes_legacy_pixels()
    {
        DocumentPageImageRequest request = new(DocumentInstanceId.New(), PageId.New(), 144);
        using CancellationTokenSource cancellation = new();
        CancellationToken token = cancellation.Token;

        Result<DocumentPageImage> result = await HostServices.AdaptPdfWorkspacePreviewAsync(
            (render, receivedToken) =>
            {
                render.Should().Be(new PageRenderRequest(request.DocumentId, request.PageId, Dpi: request.Dpi,
                    Purpose: PageRenderPurpose.Preview));
                receivedToken.Should().Be(token);
                return Task.FromResult(Result<PdfPagePixelBufferLease>.Success(
                    new PdfPagePixelBufferLease([1, 2, 3, 4], 2, 1, 8, 0, "test", 2, 1, "v1")));
            }, request, token);

        DocumentPageImage image = result.Value;
        image.DocumentId.Should().Be(request.DocumentId);
        image.PageId.Should().Be(request.PageId);
        image.Dpi.Should().Be(request.Dpi);
        image.Stride.Should().Be(8);
        image.BgraBytes.ToArray().Should().Equal(1, 2, 3, 4, 0, 0, 0, 0);
    }

    [Fact]
    public async Task Page_edit_and_rotation_use_the_bound_host()
    {
        using TemporaryAppSettingsFile profile = new();
        string database = profile.CreateDatabasePath("pdf-workspace-device");
        HostServices host = await HostServices.CreateAsync(database, PatchouliAppSettings.Load(profile.Path),
            profile.Path, appPaths: new TestAppPaths(Path.GetDirectoryName(database)!));
        try
        {
            (await host.Library.CreateLibraryAsync("PDF workspace device contract")).IsSuccess.Should().BeTrue();
            IDevicePdfWorkspace device = host.DevicePdfWorkspace;
            PageEditSessionId missingSession = PageEditSessionId.New();
            OcrPresetId preset = OcrPresetId.New();

            Result<PhysicalPageOcrResult> source = await host.LogicalPageOcr.RunPageEditAsync(
                preset, missingSession, rotationDegrees: 90);
            Result<DevicePdfPageEditOcrResult> projected = await device.RunPageEditOcrAsync(
                preset, missingSession, 90, CancellationToken.None);
            source.IsFailure.Should().BeTrue();
            projected.IsFailure.Should().BeTrue();
            projected.ErrorCode.Should().Be(source.ErrorCode);
            projected.ErrorMessage.Should().Be(source.ErrorMessage);

            ItemMetadata item = (await host.Items.CreateItemAsync("book", "PDF workspace")).Value;
            DocumentInstance document = (await host.Documents.AttachDocumentInstanceAsync(
                item.ItemId, null, DocumentInstanceType.PrimaryScan)).Value;
            Page page = (await host.Pages.CreatePageAsync(document.DocumentInstanceId, 0, "1", null, null,
                0, CoordinateBasis.NormalizedPage, null, null, "test", null)).Value;
            Result<int> rotated = await device.UpdateUserRotationAsync(page.PageId, 90, CancellationToken.None);
            rotated.Value.Should().Be(90);
            (await host.Pages.GetPageAsync(page.PageId)).Value.UserRotation.Should().Be(90);
        }
        finally
        {
            await host.ShutdownAsync();
            SqliteTestCleanup.ReleasePools(database);
        }
    }
}
