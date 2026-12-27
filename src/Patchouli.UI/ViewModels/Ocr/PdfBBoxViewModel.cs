using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Markdig;
using Patchouli.Host.Composition;

namespace Patchouli.UI.ViewModels;

public sealed partial class PdfBBoxViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _main;
    private readonly string? _tableHtml;
    private readonly bool _isConstructing;

    public double ImageWidth { get; }
    public double ImageHeight { get; }

    public PdfBBoxViewModel(
        MainWindowViewModel main,
        PdfWorkspaceViewModel workspace,
        DocumentBox box,
        double imageWidth,
        double imageHeight,
        bool isDraft,
        int readingOrder = 0,
        int depth = 0)
    {
        _isConstructing = true;
        _main = main;
        Workspace = workspace;
        BoxId = box.BoxId;
        ParentBoxId = box.ParentBoxId;
        NextSiblingBoxId = box.NextSiblingBoxId;
        ContinuesFromBoxId = box.ContinuesFromBoxId;
        ContinuationState = box.ContinuationState;
        BoxType = box.BoxType;
        Payload = box.Payload;
        HeadingLevel = box.HeadingLevel;
        CodeLanguage = box.CodeLanguage;
        Text = PayloadText(box.Payload);
        AssetId = (box.Payload as MediaBoxPayload)?.AssetId;
        _tableHtml = (box.Payload as TableBoxPayload)?.Html;
        IsSuppressed = box.Suppressed;
        ImageWidth = imageWidth;
        ImageHeight = imageHeight;
        NormalizedX = box.BBox.X;
        NormalizedY = box.BBox.Y;
        NormalizedWidth = box.BBox.Width;
        NormalizedHeight = box.BBox.Height;
        ReadingOrder = readingOrder;
        Depth = depth;
        IsDraft = isDraft;
        SaveTextCommand = new AsyncCommand(SaveTextAsync, () => Workspace.IsEditMode && !IsLogicalPage);
        DeleteCommand = new AsyncCommand(DeleteAsync, () => Workspace.IsEditMode);
        SaveBBoxCommand = new AsyncCommand(SaveBBoxAsync, () => Workspace.IsEditMode);
        JumpToContinuationSourceCommand = new AsyncCommand(JumpToContinuationSourceAsync, () => IsContinuation);
        BeginSetContinuationCommand = new AsyncCommand(BeginSetContinuationAsync, () => Workspace.IsEditMode);
        ClearContinuationCommand = new AsyncCommand(ClearContinuationAsync,
            () => Workspace.IsEditMode && IsContinuation);

        _isConstructing = false;
    }

    public PdfWorkspaceViewModel Workspace { get; }
    public DocumentBoxId BoxId { get; }
    public DocumentBoxPayload? Payload { get; }
    public bool IsPim => Payload is PimPayload;
    public string? SaveError { get; private set; }
    public DocumentBoxId? ParentBoxId { get; }
    public DocumentBoxId? NextSiblingBoxId { get; }
    public DocumentBoxId? ContinuesFromBoxId { get; }

    public string? ContinuationState { get; }

    public bool IsLegacyContinuation => ContinuationState == DocumentContinuationState.LegacyUnrecovered;

    public bool IsContinuation => ContinuesFromBoxId is not null;

    [ObservableProperty] public partial string? ContinuationSourceLabel { get; internal set; }

    partial void OnContinuationSourceLabelChanged(string? value)
    {
        Raise(nameof(HasContinuationHint));
    }

    [ExcludeFromDerivedGeneration]
    public bool HasContinuationHint => !string.IsNullOrWhiteSpace(ContinuationSourceLabel);

    public double Left => NormalizedX * ImageWidth;

    public double Top => NormalizedY * ImageHeight;

    public double Width => NormalizedWidth * ImageWidth;

    public double Height => NormalizedHeight * ImageHeight;

    [ObservableProperty] public partial string BoxType { get; set; } = string.Empty;

    partial void OnBoxTypeChanged(string value)
    {
        if (!_isConstructing && value == DocumentBoxType.Title && HeadingLevel is null)
        {
            HeadingLevel = 1;
        }

        SaveTextCommand?.NotifyCanExecuteChanged();
    }

    [ObservableProperty] public partial int? HeadingLevel { get; set; }

    [ObservableProperty] public partial string? CodeLanguage { get; set; }

    public IBrush BoxColor => BoxType switch
    {
        DocumentBoxType.Title => Brushes.Blue,
        DocumentBoxType.Text => Brushes.Green,
        DocumentBoxType.Table => Brushes.Orange,
        DocumentBoxType.Image => Brushes.Red,
        DocumentBoxType.Equation => Brushes.Purple,
        DocumentBoxType.LogicalPage => Brushes.Teal,
        _ => Brushes.Gray
    };

    public IBrush VisualBoxColor => IsSuppressed ? Brushes.Gray : BoxColor;

    public bool IsDraft { get; }

    [ObservableProperty] public partial string? AssetId { get; set; }

    public bool IsSuppressed { get; }
    public int ReadingOrder { get; }
    public int Depth { get; }
    public Thickness TreeMargin => new(Depth * 20, 0, 0, 4);

    [ExcludeFromDerivedGeneration]
    public string Summary => IsContinuation
        ? "↳ " + (string.IsNullOrWhiteSpace(Text)
            ? UiText.Get("NoText")
            : Text.ReplaceLineEndings(" ").Trim())
        : string.IsNullOrWhiteSpace(Text)
            ? UiText.Get("NoText")
            : Text.ReplaceLineEndings(" ").Trim();

    public bool IsLogicalPage => BoxType == DocumentBoxType.LogicalPage;
    public bool IsTable => BoxType == DocumentBoxType.Table;
    public bool IsMedia => BoxType is DocumentBoxType.Image or DocumentBoxType.Chart;
    public bool IsTitle => BoxType == DocumentBoxType.Title;
    public bool IsCode => BoxType is DocumentBoxType.Code or DocumentBoxType.Algorithm;

    [ObservableProperty] public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        Raise(nameof(ShowHandles));
        Raise(nameof(HandleOwner));
    }

    public int ZIndex => ReadingOrder;

    [ExcludeFromDerivedGeneration] public bool ShowHandles => IsSelected && Workspace.IsEditMode;

    [ExcludeFromDerivedGeneration] public PdfBBoxViewModel? HandleOwner => ShowHandles ? this : null;

    [ObservableProperty] public partial bool HasOverlapWarning { get; internal set; }

    [ObservableProperty] public partial bool HasChildren { get; internal set; }

    [ObservableProperty] public partial bool IsTreeExpanded { get; internal set; } = true;

    public double TreeChevronAngle => IsTreeExpanded ? 90 : 0;

    [ObservableProperty] public partial string? Text { get; set; }

    partial void OnTextChanged(string? value)
    {
        Raise(nameof(Summary));
    }

    public AsyncCommand SaveTextCommand { get; }
    public AsyncCommand DeleteCommand { get; }
    public AsyncCommand SaveBBoxCommand { get; }
    public AsyncCommand JumpToContinuationSourceCommand { get; }

    public AsyncCommand BeginSetContinuationCommand { get; }

    public AsyncCommand ClearContinuationCommand { get; }

    [ObservableProperty] public partial double NormalizedX { get; set; }
    [ObservableProperty] public partial double NormalizedY { get; set; }
    [ObservableProperty] public partial double NormalizedWidth { get; set; }
    [ObservableProperty] public partial double NormalizedHeight { get; set; }

    private async Task SaveTextAsync()
    {
        SaveError = null;
        using IDisposable? operation = Workspace.EnterOperation();
        if (operation is null)
        {
            return;
        }

        PageEditSessionId? sessionId = Workspace.EditSessionId;
        if (sessionId is null)
        {
            return;
        }

        if (IsLogicalPage)
        {
            return;
        }

        DocumentBoxPayload payload;
        if (Payload is PimPayload pim)
        {
            Result<PimPayload> decoded = PimCodec.Decode(Text ?? string.Empty, pim);
            if (decoded.IsFailure)
            {
                SaveError = Workspace.Status = UiText.Format("FailedToUpdateText", decoded.ErrorMessage);
                return;
            }

            payload = decoded.Value;
        }
        else
        {
            payload = PayloadForText(Text);
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        UpdateLeafCommand command = new(BoxId, BoxType, payload, HeadingLevel, CodeLanguage,
            Payload is AlgorithmBoxPayload ? DocumentBoxType.Algorithm : null);
        Result result = await Task.Run(() => services.DocumentTreeEditor.UpdateLeafAsync(sessionId.Value, command));
        if (!_main.IsCurrentLibraryContext(services, generation) || Workspace.EditSessionId != sessionId)
        {
            return;
        }

        if (result.IsFailure)
        {
            SaveError = Workspace.Status = UiText.Format("FailedToUpdateText", result.ErrorMessage);
        }
        else
        {
            Workspace.Status = UiText.Get("TextSavedToPageDraft");
            await Workspace.RefreshPreviewAsync();
        }
    }

    private DocumentBoxPayload PayloadForText(string? text)
    {
        return BoxType switch
        {
            DocumentBoxType.Code when Payload is AlgorithmBoxPayload => new AlgorithmBoxPayload(text ?? string.Empty),
            DocumentBoxType.Code => new CodeBoxPayload(text ?? string.Empty),
            DocumentBoxType.Equation => new EquationBoxPayload(text ?? string.Empty,
                Payload is EquationBoxPayload { HasImage: true }),
            DocumentBoxType.List or DocumentBoxType.Index => new ListBoxPayload(text ?? string.Empty),
            DocumentBoxType.Table => new TableBoxPayload(
                text ?? string.Empty,
                string.Equals(text?.Trim(), "[Table]", StringComparison.Ordinal) ? _tableHtml : null),
            DocumentBoxType.Image or DocumentBoxType.Chart =>
                new MediaBoxPayload(AssetId, string.IsNullOrWhiteSpace(text) ? null : text),
            _ => new TextBoxPayload(text ?? string.Empty)
        };
    }

    public Result<string> GetTableEditorHtml()
    {
        if (Payload is not TableBoxPayload table)
        {
            return Result<string>.Failure(AppErrorCodes.ValidationFailed, UiText.Get("SelectedBoxContainsNoTable"));
        }

        if (TableContentAdapter.TryGetHtml(table, out string storedHtml))
        {
            return Result<string>.Success(storedHtml);
        }

        if (TableContentAdapter.IsHtml(table))
        {
            return Result<string>.Failure(AppErrorCodes.ValidationFailed,
                UiText.Get("UnsupportedHTMLStructureEditingAndSavingBlocked"));
        }

        if (string.Equals(table.Markdown.Trim(), "[Table]", StringComparison.Ordinal))
        {
            return Result<string>.Failure(AppErrorCodes.ValidationFailed,
                UiText.Get("NoRecoverableHTMLInLegacyTableCannot"));
        }

        string converted = Markdown.ToHtml(table.Markdown,
            new MarkdownPipelineBuilder().UsePipeTables().Build());
        Result<TableBoxPayload> normalized = TableContentAdapter.CreateHtml(converted);
        return normalized.IsSuccess
            ? Result<string>.Success(normalized.Value.Html!)
            : Result<string>.Failure(normalized.ErrorCode!, normalized.ErrorMessage!);
    }

    public async Task<Result> SaveTableHtmlAsync(string html)
    {
        using IDisposable? operation = Workspace.EnterOperation();
        if (operation is null)
        {
            return Result.Failure(AppErrorCodes.InvalidState, UiText.Get("WorkspaceClosed"));
        }

        PageEditSessionId? sessionId = Workspace.EditSessionId;
        if (sessionId is null || !Workspace.IsEditMode)
        {
            return Result.Failure(AppErrorCodes.InvalidState, UiText.Get("PageEditingSessionRequired"));
        }

        Result<TableBoxPayload> payload = TableContentAdapter.CreateHtml(html);
        if (payload.IsFailure)
        {
            Workspace.Status = UiText.Format("UnsupportedTableStructureSaveBlocked", payload.ErrorMessage);
            return Result.Failure(payload.ErrorCode!, payload.ErrorMessage!);
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        UpdateLeafCommand command = new(BoxId, DocumentBoxType.Table, payload.Value);
        Result result = await Task.Run(() => services.DocumentTreeEditor.UpdateLeafAsync(sessionId.Value, command));
        if (!_main.IsCurrentLibraryContext(services, generation) || Workspace.EditSessionId != sessionId)
        {
            return result;
        }

        if (result.IsFailure)
        {
            Workspace.Status = UiText.Format("FailedToWriteTableToPageDraft", result.ErrorMessage);
            return result;
        }

        Workspace.Status = UiText.Get("TableSavedInDraft");
        await Workspace.RefreshBoxesAsync();
        await Workspace.RefreshPreviewAsync();
        return Result.Success();
    }

    private async Task DeleteAsync()
    {
        using IDisposable? operation = Workspace.EnterOperation();
        if (operation is null)
        {
            return;
        }

        PageEditSessionId? sessionId = Workspace.EditSessionId;
        if (sessionId is null)
        {
            return;
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        DocumentBoxId boxId = BoxId;
        Result result = await Task.Run(() => services.DocumentTreeEditor.DeleteBoxAsync(sessionId.Value, boxId));
        if (!_main.IsCurrentLibraryContext(services, generation) || Workspace.EditSessionId != sessionId)
        {
            return;
        }

        if (result.IsFailure)
        {
            Workspace.Status = UiText.Format("FailedToDeleteBox", result.ErrorMessage);
            return;
        }

        await Workspace.RefreshBoxesAsync();
        Workspace.Status = UiText.Get("BoxDeletedFromDraft");
    }

    internal async Task ToggleSuppressedAsync()
    {
        using IDisposable? operation = Workspace.EnterOperation();
        if (operation is null)
        {
            return;
        }

        PageEditSessionId? sessionId = Workspace.EditSessionId;
        if (sessionId is null || IsLogicalPage)
        {
            return;
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        DocumentBoxId boxId = BoxId;
        bool suppressed = !IsSuppressed;
        Result result = await Task.Run(() => services.DocumentTreeEditor.SetSuppressedAsync(
            sessionId.Value, boxId, suppressed));
        if (!_main.IsCurrentLibraryContext(services, generation) || Workspace.EditSessionId != sessionId)
        {
            return;
        }

        if (result.IsFailure)
        {
            Workspace.Status = UiText.Format("FailedToChangeDocumentFlow", result.ErrorMessage);
            return;
        }

        await Workspace.RefreshBoxesAsync();
        Workspace.Status = IsSuppressed
            ? UiText.Get("BoxIncludedInDocumentFlow")
            : UiText.Get("BoxExcludedFromDocumentFlow");
    }

    internal async Task SaveBBoxAsync()
    {
        using IDisposable? operation = Workspace.EnterOperation();
        if (operation is null)
        {
            return;
        }

        PageEditSessionId? sessionId = Workspace.EditSessionId;
        if (sessionId is null)
        {
            return;
        }

        NormalizedBBox bbox = new(NormalizedX, NormalizedY, NormalizedWidth, NormalizedHeight);
        Result valid = bbox.Validate();
        if (valid.IsFailure)
        {
            Workspace.Status = UiText.Format("InvalidRegion", valid.ErrorMessage);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        DocumentBoxId boxId = BoxId;
        Result result = await Task.Run(() => services.DocumentTreeEditor.UpdateBBoxAsync(
            sessionId.Value, boxId, bbox));
        if (!_main.IsCurrentLibraryContext(services, generation) || Workspace.EditSessionId != sessionId)
        {
            return;
        }

        if (result.IsFailure)
        {
            Workspace.Status = UiText.Format("FailedToUpdateRegion", result.ErrorMessage);
            return;
        }

        await Workspace.RefreshBoxesAsync();
        Workspace.Status = UiText.Get("RegionSavedToPageDraft");
    }

    private async Task JumpToContinuationSourceAsync()
    {
        await Workspace.JumpToContinuationSourceAsync(this);
    }

    private async Task BeginSetContinuationAsync()
    {
        await Workspace.BeginContinuationPickAsync(this);
    }

    private async Task ClearContinuationAsync()
    {
        await Workspace.ClearContinuationAsync(this);
    }

    internal void NotifyEditModeChanged()
    {
        Raise(nameof(ShowHandles));
        Raise(nameof(HandleOwner));
        SaveTextCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        SaveBBoxCommand.NotifyCanExecuteChanged();
        BeginSetContinuationCommand.NotifyCanExecuteChanged();
        ClearContinuationCommand.NotifyCanExecuteChanged();
    }

    internal void SetCanvasBBox(double left, double top, double width, double height)
    {
        NormalizedX = Math.Clamp(left / ImageWidth, 0, 1);
        NormalizedY = Math.Clamp(top / ImageHeight, 0, 1);
        NormalizedWidth = Math.Clamp(width / ImageWidth, 0.0001, 1 - NormalizedX);
        NormalizedHeight = Math.Clamp(height / ImageHeight, 0.0001, 1 - NormalizedY);
    }

    internal static string? PayloadText(DocumentBoxPayload? payload)
    {
        return payload switch
        {
            PimPayload pim => PimCodec.Encode(pim).ToString(System.Xml.Linq.SaveOptions.DisableFormatting),
            TextBoxPayload value => value.Markdown,
            ListBoxPayload value => value.Markdown,
            TableBoxPayload value => TableContentAdapter.GetPlainText(value),
            AlgorithmBoxPayload algorithm => algorithm.Markdown,
            EquationBoxPayload value => value.Latex,
            CodeBoxPayload value => value.Code,
            MediaBoxPayload value => value.Description,
            _ => null
        };
    }
}
