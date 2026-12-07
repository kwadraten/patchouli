namespace Patchouli.Host.CitationInterop;

internal sealed class CitationInteropRequestLease(
    CaywRequestHandler cayw,
    JsonRpcHandler rpc,
    ZoteroConnector.ZoteroConnectorRequestHandler? connector,
    Patchouli.UseCases.ILibraryRequestLease admission) : IDisposable
{
    internal CaywRequestHandler Cayw { get; } = cayw;
    internal JsonRpcHandler Rpc { get; } = rpc;
    internal ZoteroConnector.ZoteroConnectorRequestHandler? Connector { get; } = connector;
    internal CancellationToken Invalidation => admission.Invalidation;
    internal bool CitationsAvailable => admission.UseCases.Capabilities.CitationInterop;

    public void Dispose()
    {
        admission.Dispose();
    }
}
