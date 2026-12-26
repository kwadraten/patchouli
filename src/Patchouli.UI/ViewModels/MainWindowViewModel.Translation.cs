using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Translation;
using Patchouli.Host.Composition;

namespace Patchouli.UI.ViewModels;

public sealed partial class MainWindowViewModel
{
    private AsyncCommand? _startFullTranslationCommand;

    [ExcludeFromDerivedGeneration]
    public AsyncCommand StartFullTranslationCommand => _startFullTranslationCommand ??=
        new AsyncCommand(RunFullTranslationFromLibrarySelectionAsync, activityTracker: ActivityTracker);

    private async Task RunFullTranslationFromLibrarySelectionAsync()
    {
        if (!Shell.CanModifyLibraryItems)
        {
            Report(UiText.Get("CannotTranslateItemsInTheTrash"));
            return;
        }

        IReadOnlyList<LibraryItemViewModel> items = Shell.SelectedItems.Count > 0
            ? Shell.SelectedItems.ToArray()
            : Shell.SelectedItem is not null
                ? [Shell.SelectedItem]
                : [];
        if (items.Count == 0)
        {
            Report(UiText.Get("SelectOneItemFirst"));
            return;
        }

        if (!HasOpenRuntimeDatabase)
        {
            Report(UiText.Get("OpenALibraryFirst"));
            return;
        }

        HostServices services = await ServicesAsync();
        int libraryGeneration = LibraryGeneration;
        int startedDocuments = 0;
        int totalPages = 0;
        int skippedNoDocument = 0;
        List<Result<TranslationRunStatus>> failures = [];
        TranslationRunStatus? firstRun = null;
        try
        {
            foreach (LibraryItemViewModel item in items)
            {
                if (string.IsNullOrWhiteSpace(item.DocumentInstanceId) ||
                    !Guid.TryParse(item.DocumentInstanceId, out Guid documentId))
                {
                    skippedNoDocument++;
                    continue;
                }

                Result<TranslationRunStatus> started = await services.TranslationRuns.StartAsync(
                    new TranslationRunStartRequest(new DocumentInstanceId(documentId), []));
                if (!IsCurrentLibraryContext(services, libraryGeneration))
                {
                    return;
                }

                if (started.IsSuccess)
                {
                    firstRun ??= started.Value;
                    startedDocuments++;
                    totalPages += started.Value.TotalPages;
                }
                else
                {
                    failures.Add(started);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportError(UiText.Format("CannotStartFullTextTranslation", exception.Message));
            return;
        }

        if (firstRun is { } focused)
        {
            await FocusTranslationRunInQueueAsync(focused);
        }

        if (startedDocuments == 0)
        {
            if (failures.Count > 0)
            {
                ReportError(DescribeTranslationStartFailure(failures[0]));
            }
            else
            {
                Report(UiText.Get("NoTranslatableDocumentSelectedLinkOrImport"));
            }

            return;
        }

        if (failures.Count == 0 && skippedNoDocument == 0)
        {
            Report(startedDocuments == 1
                ? UiText.Format("FullTextTranslationStartedPages", totalPages)
                : UiText.Format("FullTextTranslationStartedDocumentsPages", startedDocuments, totalPages));
            return;
        }

        string summary = UiText.Format("FullTextTranslationStartedForDocumentsPages", startedDocuments, totalPages);
        if (failures.Count > 0)
        {
            summary += UiText.Format("FailedFormat", failures.Count);
        }

        if (skippedNoDocument > 0)
        {
            summary += UiText.Format("NoTranslatableDocument", skippedNoDocument);
        }

        if (failures.Count > 0)
        {
            string detail = failures[0].ErrorMessage ?? failures[0].ErrorCode ?? UiText.Get("UnknownError");
            ReportError(UiText.Format("LabelAndValue", summary, detail));
        }
        else
        {
            Report(summary + UiText.Get("MessageEnd"));
        }
    }

    private async Task FocusTranslationRunInQueueAsync(TranslationRunStatus status)
    {
        OcrQueue.FocusedTaskId = status.RunId.ToString();
        OcrQueue.SelectedTaskTabIndex = status.State == TranslationRunLifecycle.Running ? 0 : 1;
        OcrQueue.SelectedTaskType = UiText.Get("AllTasks");
        await OpenOcrQueueAsync();
    }

    public async Task StartFullTranslationAsync(string? documentInstanceId)
    {
        if (!HasOpenRuntimeDatabase)
        {
            Report(UiText.Get("OpenALibraryFirst"));
            return;
        }

        if (string.IsNullOrWhiteSpace(documentInstanceId) || !Guid.TryParse(documentInstanceId, out Guid documentId))
        {
            Report(UiText.Get("NoTranslatableDocumentSelectedLinkOrImport"));
            return;
        }

        try
        {
            HostServices services = await ServicesAsync();
            int libraryGeneration = LibraryGeneration;
            Result<TranslationRunStatus> started = await services.TranslationRuns.StartAsync(
                new TranslationRunStartRequest(new DocumentInstanceId(documentId), []));
            if (started.IsFailure)
            {
                ReportError(DescribeTranslationStartFailure(started));
                return;
            }

            TranslationRunStatus status = started.Value;
            if (!IsCurrentLibraryContext(services, libraryGeneration))
            {
                return;
            }

            await FocusTranslationRunInQueueAsync(status);
            Report(UiText.Format("FullTextTranslationStartedPages", status.TotalPages));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportError(UiText.Format("CannotStartFullTextTranslation", exception.Message));
        }
    }

    private static string DescribeTranslationStartFailure(Result<TranslationRunStatus> failure)
    {
        string detail = string.IsNullOrWhiteSpace(failure.ErrorMessage)
            ? failure.ErrorCode ?? UiText.Get("UnknownError")
            : failure.ErrorMessage!;
        if (detail.Contains("model", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("provider", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("api", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("key", StringComparison.OrdinalIgnoreCase))
        {
            return UiText.Format("FullTextTranslationStartFailed", detail);
        }

        return UiText.Format("CannotStartFullTextTranslationFormat", detail);
    }
}
