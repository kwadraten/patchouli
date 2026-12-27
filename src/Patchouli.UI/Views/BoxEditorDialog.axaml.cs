using Avalonia.Controls;
using AvaloniaRichEditor.Controls;
using Patchouli.Core.Documents;
using Patchouli.Core.Results;
using Patchouli.UI.Controls;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.Views;

public sealed partial class BoxEditorDialog : Window
{
    private bool _tableEditorReady;
    private TableBoxPayload? _tableEditorBaseline;
    private string? _initialEditorHtml;
    private string? _openedBoxType;

    public BoxEditorDialog()
    {
        InitializeComponent();
        Opened += OnOpened;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        Opened -= OnOpened;
        if (DataContext is not PdfBBoxViewModel viewModel)
        {
            return;
        }

        _openedBoxType = viewModel.BoxType;
        if (!viewModel.IsTable)
        {
            return;
        }

        Result<string> html = viewModel.GetTableEditorHtml();
        if (html.IsFailure)
        {
            TableEditorError.Text = html.ErrorMessage;
            TableEditorError.IsVisible = true;
            TableEditorView.IsEnabled = false;
            SaveButton.IsEnabled = false;
            return;
        }

        RichEditor editor = TableEditorView.Editor;
        editor.AllowImages = false;
        editor.AllowRemoteImagesOnPaste = false;
        editor.ShowFormattingMenu = false;
        TableEditorView.Toolbar.IsVisible = false;
        editor.LoadHtml(html.Value);
        Result<TableBoxPayload> baseline = TableContentAdapter.CreateHtml(html.Value);
        if (baseline.IsFailure || !TableContentAdapter.IsLosslessEditorRoundtrip(baseline.Value, editor.ToHtml()))
        {
            TableEditorError.Text = UiText.Get("EditingBlockedBecauseTheVisualEditorCannot");
            TableEditorError.IsVisible = true;
            TableEditorView.IsEnabled = false;
            SaveButton.IsEnabled = false;
            return;
        }

        _tableEditorBaseline = baseline.Value;
        _initialEditorHtml = editor.ToHtml();
        _tableEditorReady = true;

        bool mergeSupported = RichEditorTableStructureCommands.IsSupported;
        MergeCellsButton.IsEnabled = mergeSupported;
        UnmergeCellsButton.IsEnabled = mergeSupported;
    }

    private void OnCloseClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Close();
    }

    private void OnTableUndoClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (TableEditorView.Editor.CanUndo)
        {
            TableEditorView.Editor.Undo();
        }
    }

    private void OnTableRedoClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (TableEditorView.Editor.CanRedo)
        {
            TableEditorView.Editor.Redo();
        }
    }

    private void OnInsertRowAboveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        TableEditorView.Editor.InsertRowAbove();
    }

    private void OnInsertRowBelowClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        TableEditorView.Editor.InsertRowBelow();
    }

    private void OnDeleteRowClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        TableEditorView.Editor.DeleteRow();
    }

    private void OnInsertColumnLeftClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        TableEditorView.Editor.InsertColumnLeft();
    }

    private void OnInsertColumnRightClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        TableEditorView.Editor.InsertColumnRight();
    }

    private void OnDeleteColumnClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        TableEditorView.Editor.DeleteColumn();
    }

    private void OnMergeCellsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!RichEditorTableStructureCommands.MergeSelectedCells(TableEditorView.Editor))
        {
            TableEditorError.Text = UiText.Get("TableCellSelectionHint");
            TableEditorError.IsVisible = true;
        }
        else
        {
            TableEditorError.IsVisible = false;
        }
    }

    private void OnUnmergeCellsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!RichEditorTableStructureCommands.UnmergeCaretCell(TableEditorView.Editor))
        {
            TableEditorError.Text = UiText.Get("SelectAMergedCellToSplit");
            TableEditorError.IsVisible = true;
        }
        else
        {
            TableEditorError.IsVisible = false;
        }
    }

    private void OnBoxTypeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_openedBoxType is not { } openedType ||
            DataContext is not PdfBBoxViewModel viewModel ||
            sender is not ComboBox { SelectedItem: string selectedType } ||
            string.Equals(openedType, DocumentBoxType.Table, StringComparison.Ordinal) ==
            string.Equals(selectedType, DocumentBoxType.Table, StringComparison.Ordinal))
        {
            return;
        }

        viewModel.BoxType = openedType;
        TableEditorError.Text = UiText.Get("KeepTheOriginalTypeToPreserveTable");
        TableEditorError.IsVisible = true;
    }

    private void OnSaveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        SaveAndCloseAsync().Observe("ui.box-editor.save");
    }

    private async Task SaveAndCloseAsync()
    {
        if (DataContext is not PdfBBoxViewModel viewModel)
        {
            return;
        }

        if ((_openedBoxType == DocumentBoxType.Table && !viewModel.IsTable) ||
            (_openedBoxType != DocumentBoxType.Table && viewModel.IsTable))
        {
            TableEditorError.Text = UiText.Get("KeepTheOriginalTypeToPreserveTable");
            TableEditorError.IsVisible = true;
            return;
        }

        if (viewModel.IsTable && !_tableEditorReady)
        {
            return;
        }

        SaveButton.IsEnabled = false;
        try
        {
            if (viewModel.IsTable)
            {
                string editedHtml = TableEditorView.Editor.ToHtml();
                if (string.Equals(editedHtml, _initialEditorHtml, StringComparison.Ordinal))
                {
                    Close();
                    return;
                }

                Result<string> normalized = _tableEditorBaseline is null
                    ? Result<string>.Failure(AppErrorCodes.ValidationFailed,
                        UiText.Get("TableEditorNotReadyChangesUnsaved"))
                    : TableContentAdapter.TryCreateEditorSaveHtml(_tableEditorBaseline, editedHtml);
                if (normalized.IsFailure)
                {
                    TableEditorError.Text = normalized.ErrorMessage!;
                    TableEditorError.IsVisible = true;
                    return;
                }

                Result result = await viewModel.SaveTableHtmlAsync(normalized.Value);
                if (result.IsFailure)
                {
                    TableEditorError.Text = result.ErrorMessage;
                    TableEditorError.IsVisible = true;
                    return;
                }
            }
            else
            {
                await viewModel.SaveTextCommand.ExecuteAsync();
                if (viewModel.SaveError is { } error)
                {
                    TableEditorError.Text = error;
                    TableEditorError.IsVisible = true;
                    return;
                }
            }

            Close();
        }
        finally
        {
            if (IsVisible)
            {
                SaveButton.IsEnabled = true;
            }
        }
    }

    private void OnAcceptClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is PdfBBoxViewModel viewModel)
        {
            AcceptAndCloseAsync(viewModel).Observe("ui.box-editor.accept-ocr");
        }
    }

    private async Task AcceptAndCloseAsync(PdfBBoxViewModel viewModel)
    {
        await viewModel.Workspace.AcceptLocalOcrCommand.ExecuteAsync();
        if (!viewModel.Workspace.HasCandidate)
        {
            Close();
        }
    }
}
