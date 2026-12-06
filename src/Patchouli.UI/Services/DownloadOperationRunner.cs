using Avalonia.Threading;
using Patchouli.Core.Results;
using Patchouli.Host.Downloads;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Dialogs;

namespace Patchouli.UI.Services
{
    public sealed class DownloadOperationRunner
    {
        private readonly IDialogService _dialogs;

        public DownloadOperationRunner(IDialogService dialogs)
        {
            _dialogs = dialogs;
        }

        public async Task<Result> RunAsync(string title, DownloadTaskService service,
            DownloadTaskHandle handle)
        {
            return await RunAsync(title, MainWindowViewModel.ObserveDeviceDownload(service, handle.TaskId),
                    handle.Completion)
                .ConfigureAwait(false);
        }

        internal async Task<Result> RunAsync(string title, IDeviceDownloadObservation source, Task<Result> completion)
        {
            (DownloadOperationDialogViewModel viewModel, DialogObservation observation, Task dialogTask) shown;
            try
            {
                shown = await OnUiAsync(() => ShowObserved(title, source));
            }
            catch
            {
                await completion.ConfigureAwait(false);
                throw;
            }

            Task dialogLifetime = ObserveDialogLifetimeAsync(shown.dialogTask, shown.observation);
            try
            {
                Result result = await completion.ConfigureAwait(false);
                await OnUiAsync<object?>(() =>
                {
                    if (!dialogLifetime.IsCompleted)
                    {
                        shown.observation.ApplyCurrent();
                        if (result.IsSuccess)
                        {
                            shown.viewModel.RequestClose?.Invoke(null);
                        }
                    }

                    return null;
                });
                await dialogLifetime.ConfigureAwait(false);
                return result;
            }
            finally
            {
                shown.observation.Dispose();
            }
        }

        public async Task ShowAsync(string title, DownloadTaskService service, Guid taskId)
        {
            IDeviceDownloadObservation source = MainWindowViewModel.ObserveDeviceDownload(service, taskId);
            (_, DialogObservation observation, Task dialogTask) = await OnUiAsync(() => ShowObserved(title, source));
            await ObserveDialogLifetimeAsync(dialogTask, observation).ConfigureAwait(false);
        }

        private static async Task ObserveDialogLifetimeAsync(Task dialogTask, IDisposable observation)
        {
            try
            {
                await dialogTask.ConfigureAwait(false);
            }
            finally
            {
                observation.Dispose();
            }
        }

        private (DownloadOperationDialogViewModel, DialogObservation, Task) ShowObserved(
            string title, IDeviceDownloadObservation source)
        {
            DownloadOperationDialogViewModel viewModel = DownloadOperationDialogViewModel.CreateObserved(source, title);
            DialogObservation observation = new(source, viewModel);
            try
            {
                observation.ApplyCurrent();
                return (viewModel, observation, _dialogs.ShowDialogAsync(viewModel));
            }
            catch
            {
                observation.Dispose();
                throw;
            }
        }

        private sealed class DialogObservation : IDisposable
        {
            private readonly object _gate = new();
            private readonly IDeviceDownloadObservation _source;
            private readonly DownloadOperationDialogViewModel _viewModel;
            private readonly IDisposable _subscription;
            private bool _posted;
            private bool _disposed;

            public DialogObservation(IDeviceDownloadObservation source, DownloadOperationDialogViewModel viewModel)
            {
                _source = source;
                _viewModel = viewModel;
                _subscription = source.Subscribe(OnChanged);
            }

            public void ApplyCurrent()
            {
                if (_source.GetStatus() is { } status)
                {
                    _viewModel.ApplyDeviceStatus(status);
                }
            }

            private void OnChanged()
            {
                lock (_gate)
                {
                    if (_posted || _disposed)
                    {
                        return;
                    }

                    _posted = true;
                }

                Dispatcher.UIThread.Post(ApplyPosted);
            }

            private void ApplyPosted()
            {
                lock (_gate)
                {
                    _posted = false;
                    if (_disposed)
                    {
                        return;
                    }
                }

                ApplyCurrent();
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                }

                _subscription.Dispose();
            }
        }

        private static Task<T> OnUiAsync<T>(Func<T> action)
        {
            return Dispatcher.UIThread.CheckAccess()
                ? Task.FromResult(action())
                : Dispatcher.UIThread.InvokeAsync(action).GetTask();
        }
    }
}

namespace Patchouli.UI.ViewModels.Dialogs
{
    // Adapt the observation to the existing dialog's status and cancel APIs.
    public sealed partial class DownloadOperationDialogViewModel
    {
        internal static DownloadOperationDialogViewModel CreateObserved(IDeviceDownloadObservation source, string title)
        {
            IDeviceDownloadObservation<DownloadTaskService> native =
                (IDeviceDownloadObservation<DownloadTaskService>)source;
            return new DownloadOperationDialogViewModel(native.Queue, source.TaskId) { Title = title };
        }

        internal void ApplyDeviceStatus(DeviceDownloadStatus status)
        {
            Apply(new DownloadTaskStatus(status.TaskId, status.DisplayName, status.State, status.Progress,
                status.CreatedAt, status.UpdatedAt, status.FinishedAt, status.ErrorCode, status.ErrorMessage)
            {
                Files = status.Files,
                IsIndeterminate = status.IsIndeterminate
            });
        }
    }
}
