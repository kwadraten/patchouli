using System.Text.Json;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.Mcp;
using Patchouli.UseCases.ItemRead;

namespace Patchouli.Host.UseCases;

internal sealed class LocalItemReadUseCases(HostServices services) : ILibraryItemReadUseCases
{
    private readonly McpReadApi _reader = (McpReadApi)services.Mcp;
    private readonly LocalUseCaseExecution _execution = new();

    public Task<Result<LibraryItemReadResult>> ReadAsync(LibraryItemReadRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            try
            {
                return await _reader.ReadItemAsync(request, cancellationToken);
            }
            catch (SqliteException)
            {
                return Result<LibraryItemReadResult>.Failure(AppErrorCodes.DatabaseError, "Item read failed.");
            }
            catch (JsonException exception)
            {
                return Result<LibraryItemReadResult>.Failure(AppErrorCodes.ValidationFailed,
                    $"Invalid stored item metadata: {exception.Message}");
            }
            catch (FormatException exception)
            {
                return Result<LibraryItemReadResult>.Failure(AppErrorCodes.ValidationFailed,
                    $"Invalid stored item metadata: {exception.Message}");
            }
        }, cancellationToken);
    }

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }
}
