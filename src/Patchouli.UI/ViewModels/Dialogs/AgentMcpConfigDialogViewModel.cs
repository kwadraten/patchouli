using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Dialogs;

public sealed class AgentMcpConfigDialogViewModel : ViewModelBase
{
    public AgentMcpConfigDialogViewModel(
        string agentName,
        string fileName,
        string preview,
        IReadOnlyList<string> permissionNotes,
        string environmentNote)
    {
        Title = UiText.Format("WritePatchouliMCPConfigurationFormat", agentName);
        FileName = fileName;
        Preview = preview;
        PermissionNotes = permissionNotes;
        EnvironmentNote = environmentNote;
        ConfirmCommand = new RelayCommand(_ => RequestClose?.Invoke(true));
        CancelCommand = new RelayCommand(_ => RequestClose?.Invoke(false));
    }

    public string Title { get; }
    public string FileName { get; }
    public string Preview { get; }
    public IReadOnlyList<string> PermissionNotes { get; }
    public string EnvironmentNote { get; }

    public RelayCommand ConfirmCommand { get; }
    public RelayCommand CancelCommand { get; }
    public Action<bool>? RequestClose { get; set; }
}
