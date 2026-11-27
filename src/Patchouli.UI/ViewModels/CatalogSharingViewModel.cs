using CommunityToolkit.Mvvm.ComponentModel;
using System.Text.Json.Serialization;
using Patchouli.Core.Library;
using Patchouli.UI.ViewModels.Core;

namespace Patchouli.UI.ViewModels;

/// <summary>This device's sharing controls only. Retains a revocation handle, never a recoverable secret.</summary>
public sealed partial class CatalogSharingViewModel : ViewModelBase
{
    private readonly Func<ICatalogPeerControl?> _control;
    private readonly Func<bool> _canShare;
    private readonly Func<string, Task> _copy;
    private string? _handle;
    [ObservableProperty] private int _port = 4537;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] [JsonIgnore] public partial string IssuedSecret { get; private set; } = "";
    [ObservableProperty] private string _expiresLabel = "";
    [ObservableProperty] private string _statusText = "共享已停止。活动请求 0（不跟踪空闲连接）。";
    [ExcludeFromDerivedGeneration] public bool HasSecret => IssuedSecret.Length != 0;
    public AsyncCommand ToggleCommand { get; }
    public AsyncCommand IssueCommand { get; }
    public AsyncCommand RevokeCommand { get; }
    public AsyncCommand CopyCommand { get; }
    public AsyncCommand RefreshCommand { get; }

    public CatalogSharingViewModel(Func<ICatalogPeerControl?> control, Func<bool> canShare, Func<string, Task> copy)
    {
        _control = control;
        _canShare = canShare;
        _copy = copy;
        ToggleCommand = new AsyncCommand(ToggleAsync, () => !Busy && (Enabled || _canShare()));
        IssueCommand = new AsyncCommand(IssueAsync, () => !Busy && Enabled && _canShare() && _handle is null);
        RevokeCommand = new AsyncCommand(RevokeAsync, () => !Busy && _handle is not null);
        CopyCommand = new AsyncCommand(CopyAsync, () => !Busy && HasSecret);
        RefreshCommand = new AsyncCommand(() =>
        {
            RefreshStatus();
            return Task.CompletedTask;
        }, () => !Busy);
        RefreshStatus();
    }

    partial void OnBusyChanged(bool value)
    {
        NotifyCommands();
    }

    partial void OnIssuedSecretChanged(string value)
    {
        Raise(nameof(HasSecret));
        CopyCommand?.NotifyCanExecuteChanged();
    }

    private void NotifyCommands()
    {
        ToggleCommand?.NotifyCanExecuteChanged();
        IssueCommand?.NotifyCanExecuteChanged();
        RevokeCommand?.NotifyCanExecuteChanged();
        CopyCommand?.NotifyCanExecuteChanged();
        RefreshCommand?.NotifyCanExecuteChanged();
    }

    public void ClearSecret()
    {
        IssuedSecret = "";
    }

    public void RefreshStatus()
    {
        ClearSecret();
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        CatalogPeerStatus snapshot = _control()?.Status ?? new CatalogPeerStatus(CatalogPeerState.Stopped, null, 0);
        Enabled = snapshot.State == CatalogPeerState.Listening;
        Raise(nameof(Enabled)); // Reconcile a one-way toggle after a failed start as well.
        if (snapshot.Endpoint is not null)
        {
            Port = new Uri(snapshot.Endpoint).Port;
        }

        StatusText = snapshot.State switch
        {
            CatalogPeerState.Listening => $"{snapshot.Endpoint} · 活动请求 {snapshot.ActiveRequests}（不跟踪空闲连接）",
            CatalogPeerState.Error => $"共享失败：{snapshot.ErrorCode}",
            _ => "共享已停止。活动请求 0（不跟踪空闲连接）。"
        };
        NotifyCommands();
    }

    private async Task ToggleAsync()
    {
        Busy = true;
        ClearSecret();
        try
        {
            ICatalogPeerControl control = _control() ?? throw new InvalidOperationException();
            if (Enabled)
            {
                await control.StopAsync();
                _handle = null;
                ExpiresLabel = "";
            }
            else
            {
                await control.StartAsync(Port);
            }

            UpdateStatus();
        }
        catch (Exception)
        {
            UpdateStatus();
            StatusText = "共享操作失败；请检查本机书库与端口。";
        }
        finally
        {
            Busy = false;
        }
    }

    private async Task IssueAsync()
    {
        Busy = true;
        ClearSecret();
        try
        {
            ICatalogPeerControl control = _control() ?? throw new InvalidOperationException();
            CatalogPeerCredentialGrant grant = await control.IssueCredentialAsync(TimeSpan.FromMinutes(15));
            _handle = grant.Handle;
            ExpiresLabel = $"有效至 {grant.ExpiresAt.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}";
            UpdateStatus();
            IssuedSecret = grant.TakeSecret() ?? "";
        }
        catch (Exception)
        {
            StatusText = "无法签发凭据；请确认已打开本机书库。";
        }
        finally
        {
            Busy = false;
        }
    }

    private Task RevokeAsync()
    {
        if (_handle is not null)
        {
            _control()?.RevokeCredential(_handle);
        }

        _handle = null;
        ExpiresLabel = "";
        RefreshStatus();
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ClearSecret();
        }

        base.Dispose(disposing);
    }

    private async Task CopyAsync()
    {
        if (!HasSecret)
        {
            return;
        }

        try
        {
            await _copy(IssuedSecret);
        }
        catch (Exception)
        {
            StatusText = "无法复制凭据。";
        }
    }
}
