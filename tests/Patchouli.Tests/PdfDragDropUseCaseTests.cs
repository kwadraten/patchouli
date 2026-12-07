using FluentAssertions;
using Patchouli.Core.Import;
using Patchouli.Core.Results;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.UseCases.Import;

namespace Patchouli.Tests;

public sealed class PdfDragDropUseCaseTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("pdf-drag-drop-");
    private readonly RecordingDialogs _dialogs = new();

    [Fact]
    public async Task Local_add_reports_duplicates_and_failures_and_keeps_importing()
    {
        string added = CreateFile("added.pdf");
        string duplicate = CreateFile("duplicate.pdf");
        string failed = CreateFile("failed.pdf");
        string next = CreateFile("next.pdf");
        string other = CreateFile("note.txt");
        RecordingImports imports = new((request, _) => Task.FromResult(Path.GetFileName(request.LocalPath) switch
        {
            "added.pdf" => Imported(moved: true, issues: [new FileImportIssue("moved", "文件已移至书库。")]),
            "duplicate.pdf" => Imported(true),
            "failed.pdf" => Result<FileImportResult>.Failure(FileImportErrorCodes.ImportFailed, "无法读取 PDF。"),
            _ => Imported()
        }));

        await CreateImporter(imports).ImportAsync([added, duplicate, other, failed, next]);

        imports.Requests.Select(request => request.LocalPath).Should().Equal(added, duplicate, failed, next);
        imports.Requests.Select(request => request.OperationId).Should().OnlyHaveUniqueItems();
        _dialogs.Shown.Should().HaveCount(2);
        BlockingOperationDialogViewModel progress = Assert.IsType<BlockingOperationDialogViewModel>(_dialogs.Shown[0]);
        Assert.Equal(100d, progress.ProgressValue);
        Assert.Contains("added.pdf：文件已移至书库。", progress.DetailedResult);
        Assert.Contains("failed.pdf：导入失败：无法读取 PDF。", progress.DetailedResult);
        ConfirmDialogViewModel summary = Assert.IsType<ConfirmDialogViewModel>(_dialogs.Shown[1]);
        Assert.Contains("新增 2 个，重复 1 个，失败 1 个。", summary.Message);
        Assert.Contains("失败：failed.pdf：无法读取 PDF。", summary.Message);
        Assert.Contains("跳过：note.txt：仅支持 PDF 文件。", summary.Message);
    }

    [Fact]
    public async Task Remote_add_receives_the_client_path_and_a_pdf_only_upload_request()
    {
        string pdf = CreateFile("remote.PDF");
        RecordingImports imports = new((_, _) => Task.FromResult(Imported()));

        await CreateImporter(imports).ImportAsync([pdf]);

        LibraryAddRequest request = Assert.Single(imports.Requests);
        Assert.Equal(pdf, request.LocalPath);
        Assert.Equal(7, request.OperationId.Version);
        Assert.Equal("pdf", request.Kind);
        Assert.Equal(LibraryImportOrigin.DragDrop, request.Origin);
        Assert.Equal(LibraryImportKinds.Pdf, request.AllowedKinds);
        ConfirmDialogViewModel summary = Assert.IsType<ConfirmDialogViewModel>(_dialogs.Shown[^1]);
        Assert.Contains("新增 1 个，重复 0 个，失败 0 个。", summary.Message);
    }

    [Fact]
    public async Task Drop_with_no_valid_pdfs_only_shows_the_rejection_summary()
    {
        string folder = _directory.CreateSubdirectory("folder.pdf").FullName;
        string missing = Path.Combine(_directory.FullName, "missing.pdf");
        string other = CreateFile("note.txt");
        RecordingImports imports = new((_, _) => Task.FromResult(Imported()));

        await CreateImporter(imports).ImportAsync([folder, missing, other]);

        Assert.Empty(imports.Requests);
        ConfirmDialogViewModel summary = Assert.IsType<ConfirmDialogViewModel>(Assert.Single(_dialogs.Shown));
        Assert.Contains("跳过：folder.pdf：不支持导入目录，请拖入单个 PDF 文件。", summary.Message);
        Assert.Contains("跳过：missing.pdf：文件不存在或无法访问。", summary.Message);
        Assert.Contains("跳过：note.txt：仅支持 PDF 文件。", summary.Message);
    }

    [Fact]
    public async Task Modal_cancellation_reaches_the_current_import_and_skips_the_remaining_files()
    {
        string completed = CreateFile("completed.pdf");
        string current = CreateFile("current.pdf");
        string skipped = CreateFile("skipped.pdf");
        RecordingImports imports = new(async (request, token) =>
        {
            if (request.LocalPath == current)
            {
                BlockingOperationDialogViewModel dialog =
                    Assert.IsType<BlockingOperationDialogViewModel>(Assert.Single(_dialogs.Shown));
                Assert.True(dialog.CanCancel);
                await dialog.CancelCommand.ExecuteAsync();
                Assert.True(token.IsCancellationRequested);
                token.ThrowIfCancellationRequested();
            }

            return Imported();
        });

        await CreateImporter(imports).ImportAsync([completed, current, skipped]);

        imports.Requests.Select(request => request.LocalPath).Should().Equal(completed, current);
        _dialogs.Shown.Should().HaveCount(2);
        BlockingOperationDialogViewModel progress = Assert.IsType<BlockingOperationDialogViewModel>(_dialogs.Shown[0]);
        Assert.Equal("已取消", progress.OperationState);
        Assert.Equal(200d / 3, progress.ProgressValue);
        Assert.Contains("current.pdf", progress.DetailedResult);
        ConfirmDialogViewModel summary = Assert.IsType<ConfirmDialogViewModel>(_dialogs.Shown[1]);
        Assert.Contains("已取消。已完成的文件保留，未开始的文件已跳过。", summary.Message);
        Assert.Contains("新增 1 个，重复 0 个，失败 0 个。", summary.Message);
    }

    private PdfDragDropImporter CreateImporter(ILibraryImportUseCases imports)
    {
        return new PdfDragDropImporter(imports, new ModalOperationRunner(_dialogs), _dialogs);
    }

    private string CreateFile(string name)
    {
        string path = Path.Combine(_directory.FullName, name);
        File.WriteAllText(path, "Test drop contents");
        return path;
    }

    private static Result<FileImportResult> Imported(bool reused = false, bool moved = false,
        IReadOnlyList<FileImportIssue>? issues = null)
    {
        return Result<FileImportResult>.Success(new FileImportResult(true, LocalImportKind.Pdf, reused, moved,
            null, null, null, 1, reused ? "already_imported" : "imported", "ingested", issues ?? [], null));
    }

    public void Dispose()
    {
        _directory.Delete(true);
    }

    private sealed class RecordingImports(
        Func<LibraryAddRequest, CancellationToken, Task<Result<FileImportResult>>> add)
        : ILibraryImportUseCases
    {
        public List<LibraryAddRequest> Requests { get; } = [];

        public Task<Result<FileImportResult>> AddFileAsync(LibraryAddRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return add(request, cancellationToken);
        }

        public Task<Result<LibraryFileImportOutcome>> ImportFileAsync(LibraryFileImportRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class RecordingDialogs : IDialogService
    {
        public List<object> Shown { get; } = [];

        public Task ShowDialogAsync(object viewModel)
        {
            Shown.Add(viewModel);
            return Task.CompletedTask;
        }

        public Task<TResult?> ShowDialogAsync<TResult>(object viewModel)
        {
            throw new NotSupportedException();
        }
    }
}
