using Microsoft.Data.Sqlite;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.UseCases.Browse;

namespace Patchouli.Host.UseCases;

internal sealed class LocalBrowseUseCases(HostServices services) : ILibraryBrowseUseCases
{
    private readonly LibraryItemBrowser _reader = new(services.ConnectionFactory);
    private readonly LocalUseCaseExecution _execution = new();

    public Task<Result<LibraryBrowsePage>> BrowseAsync(LibraryBrowseRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            try
            {
                return await _reader.BrowseAsync(request, cancellationToken);
            }
            catch (SqliteException)
            {
                return Result<LibraryBrowsePage>.Failure(AppErrorCodes.DatabaseError, "Item browse failed.");
            }
        }, cancellationToken);
    }

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }
}
