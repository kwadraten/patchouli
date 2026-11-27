using Patchouli.Core.Results;
using Patchouli.UseCases;

namespace Patchouli.Host.UseCases;

/// <summary>Worker boundary and admission/drain accounting, not a service proxy or remote transport.</summary>
internal sealed class LocalUseCaseExecution
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _stopped;
    private int _active;

    public Task<Result<T>> RunAsync<T>(Func<Task<Result<T>>> operation, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return Task.FromResult(Result<T>.Failure(SessionErrorCodes.Unavailable,
                    "The Library session is closing or closed."));
            }

            _active++;
        }

        // Even a synchronously completing SQLite call must start away from the Dispatcher.
        // Do not pass the token to Task.Run: the finally must run even for pre-cancelled work.
        return Task.Run(async () =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return await operation().ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _active--;
                    if (_stopped && _active == 0)
                    {
                        _drained.TrySetResult();
                    }
                }
            }
        });
    }

    public Task StopAdmissionAndDrainAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            if (_active == 0)
            {
                _drained.TrySetResult();
            }

            return _drained.Task;
        }
    }
}
