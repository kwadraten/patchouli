using System.Threading.Tasks;
using System.Collections.Generic;
using System.IO;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Reading;
using Patchouli.UI.Device;
using Patchouli.UseCases.Documents;
using System;

namespace Patchouli.UI.ViewModels;

/// <summary>The reading toolbar's full-document translation entry (issue #20).</summary>
public sealed partial class PdfWorkspaceViewModel
{
    private AsyncCommand? _startDocumentTranslationCommand;
    private AsyncCommand? _exportDocumentTranslationCommand;
    private string _translationExportMode = "双语";
    private string _readingContentMode = "原文";

    public IReadOnlyList<string> ReadingContentModes { get; } = ["原文", "译文", "双语"];

    public string SelectedReadingContentMode
    {
        get => _readingContentMode;
        set
        {
            if (ReadingContentModes.Contains(value) && value != _readingContentMode)
            {
                _readingContentMode = value;
                IsTranslationCompareVisible = value == "双语";
                Raise();
            }
        }
    }

    public IReadOnlyList<string> TranslationExportModes { get; } = ["原文", "译文", "双语"];

    public string SelectedTranslationExportMode
    {
        get => _translationExportMode;
        set
        {
            if (TranslationExportModes.Contains(value) && value != _translationExportMode)
            {
                _translationExportMode = value;
                Raise();
            }
        }
    }

    [ExcludeFromDerivedGeneration]
    public AsyncCommand ExportDocumentTranslationCommand => _exportDocumentTranslationCommand ??=
        new AsyncCommand(ExportDocumentTranslationAsync, activityTracker: _main.ActivityTracker);

    /// <summary>Starts a translation over every page of the document this workspace is reading.</summary>
    [ExcludeFromDerivedGeneration]
    public AsyncCommand StartDocumentTranslationCommand => _startDocumentTranslationCommand ??=
        new AsyncCommand(RunDocumentTranslationAsync, activityTracker: _main.ActivityTracker);

    private Task RunDocumentTranslationAsync()
    {
        return _main.StartFullTranslationAsync(Item.DocumentInstanceId);
    }

    // Build the scene with the translated source map so its blocks keep their click-to-select links.
    private async Task LoadTranslationAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        int generation = ++_translationLoadGeneration;
        TranslationScene = null;
        _translationMarkdown = null;
        if (IsEditMode || _currentPageId is not { } pageId || string.IsNullOrWhiteSpace(Item.DocumentInstanceId) ||
            _documentServices?.DevicePdfWorkspace is not { } device)
        {
            return;
        }

        DocumentInstanceId documentId = DocumentInstanceId.Parse(Item.DocumentInstanceId);
        IReadOnlyList<DocumentBox> boxes = _loadedBoxes;
        (string? markdown, ReadingScene? scene) = await Task.Run(async () =>
        {
            DevicePdfPageTranslation? translation = await device.ReadPageTranslationAsync(documentId, pageId)
                .ConfigureAwait(false);
            return translation is null
                ? (null, (ReadingScene?)null)
                : (translation.Markdown, ReadingSceneBuilder.Build(translation.Document, translation.SourceMap,
                    boxes, ReadingPageImageKey, markdownSource: translation.Markdown));
        });
        if (generation != _translationLoadGeneration || markdown is null || _currentPageId != pageId)
        {
            return;
        }

        _translationMarkdown = markdown;
        TranslationScene = scene;
    }

    // Contract-only export seam: no service graph, edit session or render snapshot is supplied.
    internal Func<Task<IDocumentExportUseCases>>? DocumentExportUseCasesHandler { get; set; }

    private async Task ExportDocumentTranslationAsync()
    {
        if (!Guid.TryParse(Item.DocumentInstanceId, out Guid parsedId) || parsedId == Guid.Empty)
        {
            _main.ReportError("No document was selected for export.");
            return;
        }

        DocumentInstanceId documentId = new(parsedId);
        int generation = _main.LibraryGeneration;
        string? path = await _main.FilePicker.SaveFileAsync("导出文献内容", "document.md", "Markdown", ["*.md"]);
        if (path is null || generation != _main.LibraryGeneration)
        {
            return;
        }

        IDocumentExportUseCases exports = DocumentExportUseCasesHandler is { } handler
            ? await handler()
            : (await _main.UseCasesAsync()).DocumentExport;
        if (generation != _main.LibraryGeneration)
        {
            return;
        }

        DocumentExportMode mode = SelectedTranslationExportMode switch
        {
            "原文" => DocumentExportMode.Source,
            "译文" => DocumentExportMode.Translation,
            _ => DocumentExportMode.Bilingual
        };
        Result<DocumentExportPayload> result = await exports.ExportMarkdownAsync(documentId, mode);
        // The destination is device-only. Never write a response from a stale Library/document.
        if (generation != _main.LibraryGeneration ||
            !Guid.TryParse(Item.DocumentInstanceId, out Guid currentDocument) || currentDocument != parsedId)
        {
            return;
        }

        if (result.IsFailure)
        {
            _main.ReportError(result.ErrorMessage ?? "导出失败。");
            return;
        }

        await File.WriteAllTextAsync(path, result.Value.Markdown);
        _main.Report("文献 Markdown 已导出。");
    }
}
