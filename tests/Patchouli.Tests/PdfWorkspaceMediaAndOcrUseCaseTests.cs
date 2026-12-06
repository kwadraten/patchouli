using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FluentAssertions;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UI.Reading;
using Patchouli.UI.ViewModels;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.Documents;
using Patchouli.UseCases.Media;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class PdfWorkspaceMediaAndOcrUseCaseTests(AvaloniaSharedSessionFixture headless) : IDisposable
{
    private readonly TemporaryAppSettingsFile _settings = new();

    public void Dispose()
    {
        _settings.Dispose();
    }

    [Fact]
    public async Task Preview_and_book_reading_render_authorized_pixels_without_a_local_host()
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            DocumentInstanceId documentId = DocumentInstanceId.New();
            PageId pageId = PageId.New();
            FakeMedia media = new(documentId, pageId);
            SessionCases cases = new()
            {
                DocumentMedia = media,
                DocumentPageRead = new SinglePageNavigation(documentId, pageId)
            };
            await using MainWindowViewModel main = new(settingsPath: _settings.Path);
            using PdfWorkspaceViewModel workspace = new(main, CreateItem(documentId),
                () => Task.FromResult<ILibraryUseCases>(cases));

            await workspace.LoadAsync();

            workspace.PageCount.Should().Be(1);
            workspace.ViewportRotationAngle.Should().Be(90, "stored geometry supplies the viewport rotation");
            AssertBitmap(workspace.Image, media.Pixels);

            await workspace.EnterBookReadingCommand.ExecuteAsync();
            using Bitmap? readingImage = await workspace.RenderBookReadingPageAsync(0, CancellationToken.None);
            AssertBitmap(readingImage, media.Pixels);

            media.CountRequests.Should().Equal(documentId, documentId);
            media.GeometryRequests.Should().Equal((documentId, pageId));
            DocumentPageImageRequest request = new(documentId, pageId);
            media.ImageRequests.Should().Equal(request, request);
            main.HasOpenRuntimeDatabase.Should().BeFalse();
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Book_stream_resolves_physical_page_geometry_and_keeps_the_media_buffer()
    {
        DocumentInstanceId documentId = DocumentInstanceId.New();
        PageId pageId = PageId.New();
        FakeMedia media = new(documentId, pageId);
        BookReadingStream stream = new(new SessionCases
        {
            DocumentMedia = media,
            DocumentPageRead = new SinglePageNavigation(documentId, pageId)
        });

        (await stream.ListPageIndicesAsync(documentId)).Should().Equal(0);
        (await stream.GetPageGeometryAsync(documentId, 0)).Should().BeSameAs(media.Geometry);
        (await stream.RenderPageAsync(documentId, 0, CancellationToken.None)).Should().BeSameAs(media.Raster);
        (await stream.RenderPageAsync(documentId, 1, CancellationToken.None)).Should().BeNull();
        media.CountRequests.Should().Equal(documentId);
        media.ImageRequests.Should().Equal(new DocumentPageImageRequest(documentId, pageId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Document_ocr_passes_the_requested_scope_to_the_session_queue(bool useRange)
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            DocumentInstanceId documentId = DocumentInstanceId.New();
            FakeQueue queue = new();
            SessionCases cases = new() { OcrQueue = queue };
            await using MainWindowViewModel main = new(settingsPath: _settings.Path);
            LibraryItemViewModel item = CreateItem(documentId);
            using PdfWorkspaceViewModel workspace = new(main, item, () => Task.FromResult<ILibraryUseCases>(cases));

            DocumentOcrPageRange? range = useRange ? new DocumentOcrPageRange(1, 2) : null;
            if (range is null)
            {
                await workspace.RunDocumentOcrCommand.ExecuteAsync();
            }
            else
            {
                await workspace.RunDocumentOcrAsync(range);
            }

            queue.Requests.Should().Equal(new DocumentOcrEnqueueRequest(documentId, PageRange: range));
            workspace.Status.Should().Contain(queue.TaskId.ToString());
            item.OcrStatus.Should().Be(workspace.Status);
            main.HasOpenRuntimeDatabase.Should().BeFalse();
            return 0;
        }, CancellationToken.None);
    }

    private static LibraryItemViewModel CreateItem(DocumentInstanceId documentId)
    {
        return new LibraryItemViewModel(ItemId.New().ToString(), "PDF 用例测试", "book", "", "", "", null,
            documentId.ToString(), null, "source.pdf", "", 0, 0, "",
            _ => Task.CompletedTask, _ => Task.CompletedTask);
    }

    private static void AssertBitmap(Bitmap? bitmap, byte[] expected)
    {
        WriteableBitmap image = bitmap.Should().BeOfType<WriteableBitmap>().Which;
        image.PixelSize.Should().Be(new PixelSize(2, 1));
        using ILockedFramebuffer framebuffer = image.Lock();
        byte[] bytes = new byte[expected.Length];
        Marshal.Copy(framebuffer.Address, bytes, 0, bytes.Length);
        bytes.Should().Equal(expected);
    }

    private sealed class SessionCases : ILibraryUseCases
    {
        public LibrarySessionKind Kind => LibrarySessionKind.Remote;

        public LibrarySessionCapabilities Capabilities => new(false, false, DocumentPageRead: true,
            OcrQueue: true, DocumentMedia: true);

        public IDocumentMediaUseCases DocumentMedia { get; init; } = UnavailableDocumentMediaUseCases.Instance;
        public IDocumentPageReadUseCases DocumentPageRead { get; init; } = UnavailableDocumentPageRead.Instance;
        public ILibraryOcrQueueUseCases OcrQueue { get; init; } = UnavailableOcrQueue.Instance;
        public ILibraryOcrPresetUseCases OcrPresets => throw new InvalidOperationException("The queue owns presets.");
        public ICitationUseCases Citations => throw new NotSupportedException();
        public IWebCaptureService Capture => throw new NotSupportedException();
        public ILibraryCatalogUseCases Catalog => throw new NotSupportedException();
    }

    private sealed class SinglePageNavigation(DocumentInstanceId documentId, PageId pageId) : IDocumentPageReadUseCases
    {
        public Task<Result<DocumentPageNavigation>> GetPagesAsync(DocumentInstanceId requestedDocument,
            CancellationToken cancellationToken = default)
        {
            requestedDocument.Should().Be(documentId);
            return Task.FromResult(Result<DocumentPageNavigation>.Success(
                new DocumentPageNavigation(documentId, null, null,
                    [new DocumentPageNavigationEntry(pageId, "1", 0, "")], null)));
        }

        public Task<Result<CommittedPageText>> ReadTextAsync(CommittedPageTextRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class FakeMedia : IDocumentMediaUseCases
    {
        public FakeMedia(DocumentInstanceId documentId, PageId pageId)
        {
            Geometry = new DocumentPageGeometry(documentId, pageId, 0, 120, 60, 0, 90, "test-basis", 120, 60);
            Raster = new DocumentPageImage(documentId, pageId, 120, 2, 1, 8, 0, 0, 2, 1, 0, 0, "test-basis", Pixels);
        }

        public byte[] Pixels { get; } = [19, 27, 92, 255, 73, 48, 35, 255];
        public DocumentPageGeometry Geometry { get; }
        public DocumentPageImage Raster { get; }
        public List<DocumentInstanceId> CountRequests { get; } = [];
        public List<(DocumentInstanceId, PageId)> GeometryRequests { get; } = [];
        public List<DocumentPageImageRequest> ImageRequests { get; } = [];

        public Task<Result<int>> GetPageCountAsync(DocumentInstanceId documentId,
            CancellationToken cancellationToken = default)
        {
            CountRequests.Add(documentId);
            return Task.FromResult(Result<int>.Success(1));
        }

        public Task<Result<DocumentPageGeometry>> GetPageGeometryAsync(DocumentInstanceId documentId, PageId pageId,
            CancellationToken cancellationToken = default)
        {
            GeometryRequests.Add((documentId, pageId));
            return Task.FromResult(Result<DocumentPageGeometry>.Success(Geometry));
        }

        public Task<Result<DocumentPageImage>> RenderPageAsync(DocumentPageImageRequest request,
            CancellationToken cancellationToken = default)
        {
            ImageRequests.Add(request);
            return Task.FromResult(Result<DocumentPageImage>.Success(Raster));
        }
    }

    private sealed class FakeQueue : ILibraryOcrQueueUseCases
    {
        public OcrQueueTaskId TaskId { get; } = OcrQueueTaskId.New();
        public List<DocumentOcrEnqueueRequest> Requests { get; } = [];

        public event EventHandler<QueueChangedData>? Changed
        {
            add { }
            remove { }
        }

        public Task<Result<DocumentOcrEnqueueResult>> EnqueueDocumentOcrAsync(DocumentOcrEnqueueRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(Result<DocumentOcrEnqueueResult>.Success(
                new DocumentOcrEnqueueResult(TaskId, request.DocumentId, OcrPresetId.New(), 2)));
        }

        public Task<Result<QueueReadData>> ReadAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<IReadOnlyList<QueueTaskData>>> ListTasksAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<QueueTaskData>> EnqueueTestPagesAsync(DocumentInstanceId documentId, OcrPresetId presetId,
            IReadOnlyList<PageId> pageIds, string priority, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> StartAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> StopAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> PauseAsync(string scope, string? target = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> ResumeAsync(string scope, string? target = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> CancelTaskAsync(OcrQueueTaskId taskId, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<QueueTaskData>> RetryTaskAsync(OcrQueueTaskId taskId,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> ClearFinishedAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }
}
