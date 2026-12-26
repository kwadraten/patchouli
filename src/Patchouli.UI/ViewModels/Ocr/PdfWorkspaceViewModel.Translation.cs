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

public sealed partial class PdfWorkspaceViewModel
{
    private AsyncCommand? _startDocumentTranslationCommand;
    private AsyncCommand? _exportDocumentTranslationCommand;
    private DocumentExportMode _translationExportMode = DocumentExportMode.Bilingual;
    private DocumentExportMode _readingContentMode = DocumentExportMode.Source;

    private readonly Dictionary<string, DocumentExportMode> _contentModes = new()
    {
        [UiText.Get("Original")] = DocumentExportMode.Source,
        [UiText.Get("Translated")] = DocumentExportMode.Translation,
        [UiText.Get("Bilingual")] = DocumentExportMode.Bilingual
    };

    public IReadOnlyList<string> ReadingContentModes { get; }

    internal bool ShowsTranslationOnly()
    {
        return _readingContentMode == DocumentExportMode.Translation;
    }

    public string SelectedReadingContentMode
    {
        get => _contentModes.First(pair => pair.Value == _readingContentMode).Key;
        set
        {
            if (value is not null && _contentModes.TryGetValue(value, out DocumentExportMode mode) &&
                mode != _readingContentMode)
            {
                _readingContentMode = mode;
                IsTranslationCompareVisible = mode == DocumentExportMode.Bilingual;
                Raise();
            }
        }
    }

    public IReadOnlyList<string> TranslationExportModes { get; }

    public string SelectedTranslationExportMode
    {
        get => _contentModes.First(pair => pair.Value == _translationExportMode).Key;
        set
        {
            if (value is not null && _contentModes.TryGetValue(value, out DocumentExportMode mode) &&
                mode != _translationExportMode)
            {
                _translationExportMode = mode;
                Raise();
            }
        }
    }

    [ExcludeFromDerivedGeneration]
    public AsyncCommand ExportDocumentTranslationCommand => _exportDocumentTranslationCommand ??=
        new AsyncCommand(ExportDocumentTranslationAsync, activityTracker: _main.ActivityTracker);

    [ExcludeFromDerivedGeneration]
    public AsyncCommand StartDocumentTranslationCommand => _startDocumentTranslationCommand ??=
        new AsyncCommand(RunDocumentTranslationAsync, activityTracker: _main.ActivityTracker);

    private Task RunDocumentTranslationAsync()
    {
        return _main.StartFullTranslationAsync(Item.DocumentInstanceId);
    }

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
        string? path = await _main.FilePicker.SaveFileAsync(UiText.Get("ExportDocumentContent"), "document.md",
            "Markdown", ["*.md"]);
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

        Result<DocumentExportPayload> result = await exports.ExportMarkdownAsync(documentId, _translationExportMode);
        if (generation != _main.LibraryGeneration ||
            !Guid.TryParse(Item.DocumentInstanceId, out Guid currentDocument) || currentDocument != parsedId)
        {
            return;
        }

        if (result.IsFailure)
        {
            _main.ReportError(result.ErrorMessage ?? UiText.Get("ExportFailed"));
            return;
        }

        await File.WriteAllTextAsync(path, result.Value.Markdown);
        _main.Report(UiText.Get("DocumentExportedAsMarkdown"));
    }
}
