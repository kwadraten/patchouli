using Patchouli.Core.Import;
using Patchouli.Core.Results;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.UseCases.Import;

namespace Patchouli.UI.Services;

public sealed record DroppedFileRejection(string FileName, string Reason);

public sealed record DroppedFileFailure(string FileName, string ErrorMessage);

public sealed record DragDropImportOutcome(
    int Added,
    int Duplicates,
    IReadOnlyList<DroppedFileFailure> Failures,
    IReadOnlyList<DroppedFileRejection> Rejected,
    bool Cancelled) : IOperationOutcome
{
    public bool IsSuccess => true;
    public bool IsCancelled => Cancelled;
    public string? ErrorMessage => null;
}

public sealed class PdfDragDropImporter
{
    private readonly ILibraryImportUseCases _imports;
    private readonly IModalOperationRunner _modalOperations;
    private readonly IDialogService _dialogs;

    public PdfDragDropImporter(
        ILibraryImportUseCases imports,
        IModalOperationRunner modalOperations,
        IDialogService dialogs)
    {
        _imports = imports;
        _modalOperations = modalOperations;
        _dialogs = dialogs;
    }

    public static bool LooksLikePdfDrop(IEnumerable<string> paths)
    {
        return paths.Any(path =>
            !string.IsNullOrWhiteSpace(path) && File.Exists(path) && IsPdfName(path));
    }

    public async Task ImportAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        List<string> pdfs = [];
        List<DroppedFileRejection> rejected = [];
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string fileName = Path.GetFileName(path);
            if (Directory.Exists(path))
            {
                rejected.Add(new DroppedFileRejection(fileName, UiText.Get("DropIndividualPDFFilesFolderImportsAre")));
            }
            else if (!File.Exists(path))
            {
                rejected.Add(new DroppedFileRejection(fileName, UiText.Get("FileMissingOrInaccessible")));
            }
            else if (!IsPdfName(path))
            {
                rejected.Add(new DroppedFileRejection(fileName, UiText.Get("OnlyPDFFilesAreSupported")));
            }
            else
            {
                pdfs.Add(path);
            }
        }

        if (pdfs.Count == 0)
        {
            await ShowSummaryAsync(new DragDropImportOutcome(0, 0, [], rejected, false));
            return;
        }

        DragDropImportOutcome outcome = await _modalOperations.RunAsync(
            new ModalOperationOptions(
                UiText.Get("ImportPDF"),
                UiText.Format("ImportingPDFFiles", pdfs.Count),
                true),
            context => RunImportsAsync(pdfs, rejected, context, cancellationToken));

        await ShowSummaryAsync(outcome);
    }

    private async Task<DragDropImportOutcome> RunImportsAsync(
        IReadOnlyList<string> pdfs,
        IReadOnlyList<DroppedFileRejection> rejected,
        ModalOperationContext context,
        CancellationToken cancellationToken)
    {
        int added = 0;
        int duplicates = 0;
        List<DroppedFileFailure> failures = [];
        try
        {
            for (int index = 0; index < pdfs.Count; index++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                cancellationToken.ThrowIfCancellationRequested();
                string path = pdfs[index];
                string fileName = Path.GetFileName(path);
                context.Report(index + 1, pdfs.Count, UiText.Format("Importing", index + 1, pdfs.Count, fileName),
                    fileName);
                Result<FileImportResult> imported = await _imports.AddFileAsync(
                    new LibraryAddRequest(path, Guid.CreateVersion7(), "pdf", LibraryImportOrigin.DragDrop,
                        LibraryImportKinds.Pdf), context.CancellationToken);
                if (imported.IsSuccess)
                {
                    if (imported.Value.Reused)
                    {
                        duplicates++;
                    }
                    else
                    {
                        added++;
                    }

                    foreach (FileImportIssue issue in imported.Value.Issues)
                    {
                        await context.AddLogAsync(UiText.Format("LabelAndValue", fileName, issue.Message));
                    }
                }
                else
                {
                    failures.Add(new DroppedFileFailure(fileName, imported.ErrorMessage ?? UiText.Get("ImportFailed")));
                    await context.AddLogAsync(UiText.Format("ImportFailedFormat", fileName, imported.ErrorMessage));
                }
            }
        }
        catch (OperationCanceledException)
        {
            return new DragDropImportOutcome(added, duplicates, failures, rejected, true);
        }

        return new DragDropImportOutcome(added, duplicates, failures, rejected, false);
    }

    private async Task ShowSummaryAsync(DragDropImportOutcome outcome)
    {
        List<string> lines = [];
        if (outcome.Cancelled)
        {
            lines.Add(UiText.Get("CanceledCompletedFilesWereKeptAndPending"));
        }

        lines.Add(UiText.Format("AddedDuplicatesFailed", outcome.Added, outcome.Duplicates, outcome.Failures.Count));
        foreach (DroppedFileFailure failure in outcome.Failures)
        {
            lines.Add(UiText.Format("Failed", failure.FileName, failure.ErrorMessage));
        }

        foreach (DroppedFileRejection rejection in outcome.Rejected)
        {
            lines.Add(UiText.Format("Skipped", rejection.FileName, rejection.Reason));
        }

        await _dialogs.ShowDialogAsync(
            new ConfirmDialogViewModel(UiText.Get("ImportPDF"), string.Join("\n", lines), UiText.Get("OK")));
    }

    private static bool IsPdfName(string path)
    {
        return path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
    }
}
