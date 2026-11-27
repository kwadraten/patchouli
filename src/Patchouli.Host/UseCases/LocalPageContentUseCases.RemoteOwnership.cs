using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Host.UseCases;

internal sealed partial class LocalPageContentUseCases
{
    internal async Task<Result> ForceDiscardRemoteOwnershipAsync(PageEditSessionId sessionId)
    {
        EditState? edit;
        lock (_state)
        {
            _edits.TryGetValue(sessionId, out edit);
        }

        if (edit is null)
        {
            return Result.Success();
        }

        await edit.Page.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (edit.RemoteDetached)
            {
                edit.Ended = false;
                edit.RemoteDetached = false;
            }

            if (edit.Ended)
            {
                return Result.Success();
            }

            return await DiscardCoreAsync(edit).ConfigureAwait(false);
        }
        finally
        {
            edit.Page.Gate.Release();
        }
    }

    // Ownership only: preservation NEVER rewrites/deletes durable rows. Discard is the existing transaction.
    internal async Task<Result> EndRemoteOwnershipAsync(PageEditSessionId sessionId, bool preserveAdopted)
    {
        EditState? edit;
        lock (_state)
        {
            _edits.TryGetValue(sessionId, out edit);
        }

        if (edit is null)
        {
            return Result.Success();
        }

        await edit.Page.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (edit.Ended)
            {
                return Result.Success();
            }

            if (preserveAdopted && edit.Adopted)
            {
                edit.RemoteDetached = true;
                edit.Ended = true;
                Invalidate(edit.Session.PageId);
                return Result.Success();
            }

            return await DiscardCoreAsync(edit).ConfigureAwait(false);
        }
        finally
        {
            edit.Page.Gate.Release();
        }
    }
}
