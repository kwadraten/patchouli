using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Changes;

namespace Patchouli.Remote;

internal sealed class RemoteLibraryChanges(
    HttpClient client,
    Func<LibraryId> libraryId,
    Func<string?> currentError,
    TimeSpan timeout) : ILibraryChangeUseCases
{
    private readonly object _gate = new();
    private readonly HashSet<Connection> _connections = [];
    private readonly CancellationTokenSource _shutdown = new();

    public async Task<Result<ILibraryChangeSubscription>> SubscribeAsync(LibraryCatalogBrowseRequest snapshotRequest,
        CancellationToken cancellationToken = default)
    {
        if (currentError() is { } error)
        {
            return Failure(error);
        }

        if (!CatalogPeerProtocol.ValidBrowse(snapshotRequest) || snapshotRequest.After is not null)
        {
            return Failure(CatalogPeerProtocol.InvalidRequest);
        }

        if (_shutdown.IsCancellationRequested)
        {
            return Failure(SessionErrorCodes.Unavailable);
        }

        HttpResponseMessage? response = null;
        try
        {
            using CancellationTokenSource handshake =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
            handshake.CancelAfter(timeout);
            using HttpRequestMessage request = new(HttpMethod.Post, CatalogPeerProtocol.ChangesPath)
            {
                Content = JsonContent.Create(new CatalogPeerBrowse(libraryId(), snapshotRequest),
                    options: CatalogPeerProtocol.Json)
            };
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, handshake.Token)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return Failure(SessionErrorCodes.AuthenticationFailed);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return Failure(SessionErrorCodes.RateLimited);
            }

            if (!response.IsSuccessStatusCode)
            {
                return Failure(SessionErrorCodes.Unavailable);
            }

            if (response.Content.Headers.ContentType?.MediaType != "application/x-ndjson")
            {
                return Failure(SessionErrorCodes.InvalidResponse);
            }

            Stream stream = await response.Content.ReadAsStreamAsync(handshake.Token).ConfigureAwait(false);
            CatalogPeerFrameReader reader = new(stream);
            CatalogPeerChangeFrame? first = await reader.ReadAsync(handshake.Token).ConfigureAwait(false);
            if (first is not { Snapshot: not null, Notice: null, Heartbeat: false })
            {
                return Failure(SessionErrorCodes.InvalidResponse);
            }

            LibraryCatalogPage snapshot = first.Snapshot.ToDomain();
            if (!RemoteLibrarySession.ValidPage(snapshot, snapshotRequest, libraryId()))
            {
                return Failure(SessionErrorCodes.InvalidResponse);
            }

            Connection connection = new(this, response, reader, snapshot, cancellationToken);
            lock (_gate)
            {
                if (_shutdown.IsCancellationRequested)
                {
                    return Failure(SessionErrorCodes.Unavailable);
                }

                _connections.Add(connection);
                connection.Start();
            }

            response = null; // Connection now owns the response/stream.
            return Result<ILibraryChangeSubscription>.Success(connection.Buffer);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(
                _shutdown.IsCancellationRequested ? SessionErrorCodes.Unavailable : SessionErrorCodes.Timeout);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or NotSupportedException)
        {
            return Failure(SessionErrorCodes.InvalidResponse);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or ObjectDisposedException)
        {
            return Failure(SessionErrorCodes.Disconnected);
        }
        finally
        {
            response?.Dispose();
        }
    }

    private static Result<ILibraryChangeSubscription> Failure(string code)
    {
        return Result<ILibraryChangeSubscription>.Failure(code, "Library changes are unavailable: " + code);
    }

    internal async Task StopAsync()
    {
        _shutdown.Cancel();
        Connection[] outgoing;
        lock (_gate)
        {
            outgoing = _connections.ToArray();
        }

        foreach (Connection connection in outgoing)
        {
            await connection.Buffer.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class Connection
    {
        private readonly RemoteLibraryChanges _owner;
        private readonly HttpResponseMessage _response;
        private readonly CatalogPeerFrameReader _reader;
        private readonly CancellationTokenSource _stop;
        private Task _pump = Task.CompletedTask;
        public LibraryChangeBuffer Buffer { get; }

        internal Connection(RemoteLibraryChanges owner, HttpResponseMessage response, CatalogPeerFrameReader reader,
            LibraryCatalogPage snapshot, CancellationToken cancellationToken)
        {
            _owner = owner;
            _response = response;
            _reader = reader;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, owner._shutdown.Token);
            Buffer = new LibraryChangeBuffer(DisposeAsync);
            Buffer.Initialize(snapshot);
        }

        internal void Start()
        {
            _pump = PumpAsync();
        }

        private async Task PumpAsync()
        {
            try
            {
                while (Buffer.State == LibraryChangeSubscriptionState.Subscribed)
                {
                    using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    idle.CancelAfter(TimeSpan.FromSeconds(20));
                    CatalogPeerChangeFrame? frame = await _reader.ReadAsync(idle.Token).ConfigureAwait(false);
                    if (frame is null)
                    {
                        Buffer.Terminate(LibraryChangeKind.ResyncRequired, SessionErrorCodes.Disconnected);
                        break;
                    }

                    if (frame.Heartbeat && frame.Notice is null && frame.Snapshot is null)
                    {
                        continue;
                    }

                    if (frame.Snapshot is not null || frame.Heartbeat ||
                        frame.Notice is not { Watermark: not null } notice)
                    {
                        throw new InvalidDataException();
                    }

                    if (notice.ErrorCode is not null && notice.ErrorCode is not (SessionErrorCodes.AuthenticationFailed
                            or
                            SessionErrorCodes.Disconnected or SessionErrorCodes.Unavailable
                            or SessionErrorCodes.ResyncRequired))
                    {
                        throw new InvalidDataException();
                    }

                    Buffer.Publish(notice);
                }
            }
            catch (OperationCanceledException)
            {
                Buffer.Terminate(
                    _stop.IsCancellationRequested ? LibraryChangeKind.Disconnected : LibraryChangeKind.ResyncRequired,
                    _stop.IsCancellationRequested ? SessionErrorCodes.Unavailable : SessionErrorCodes.Timeout);
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or JsonException
                                                  or InvalidDataException or ObjectDisposedException)
            {
                Buffer.Terminate(LibraryChangeKind.ResyncRequired, SessionErrorCodes.InvalidResponse);
            }
            finally
            {
                _response.Dispose();
                lock (_owner._gate)
                {
                    _owner._connections.Remove(this);
                }
            }
        }

        private async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _response.Dispose();
            await _pump.ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
