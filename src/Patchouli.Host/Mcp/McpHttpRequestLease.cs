namespace Patchouli.McpServer;

internal sealed class McpHttpRequestLease(McpProtocolHandler handler, IDisposable admission) : IDisposable
{
    internal McpProtocolHandler Handler { get; } = handler;

    public void Dispose()
    {
        admission.Dispose();
    }
}
