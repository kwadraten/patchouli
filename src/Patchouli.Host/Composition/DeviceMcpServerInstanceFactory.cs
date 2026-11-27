using Patchouli.Core.Mcp;
using Patchouli.Host.Mcp;
using Patchouli.McpServer;

namespace Patchouli.Host.Composition;

/// <summary>Captures the admitted use cases per request; unmigrated operations remain leased to the same session.</summary>
internal sealed class DeviceMcpServerInstanceFactory(LibraryDeviceRuntime runtime) : IMcpServerInstanceFactory
{
    public IMcpServerInstance Create(McpServerSettings settings, Action<Exception, string> reportException)
    {
        return new McpHttpServerInstance(new McpHttpServer(settings, () =>
        {
            LibraryDeviceRuntime.RequestLease? lease = runtime.Acquire();
            if (lease is null)
            {
                return null;
            }

            try
            {
                McpProtocolHandler handler = lease.LocalSession is { } local
                    ? HostServicesMcpServerInstanceFactory.CreateHandler(local.Services, settings,
                        reportException, lease.UseCases.Citations, lease.UseCases.Import, lease.UseCases.Catalog,
                        lease.UseCases.Browse, lease.UseCases.ItemRead, lease.UseCases.DocumentPageRead,
                        lease.UseCases.ItemWrite, lease.UseCases.DocumentMapRead, lease.UseCases.TranslationRead,
                        lease.UseCases.StyleRead, lease.UseCases.LibraryAggregateRead, lease.UseCases.PageContent,
                        lease.UseCases.LegacyBibRead)
                    : new McpProtocolHandler(lease.UseCases, settings, reportException);
                return new McpHttpRequestLease(handler, lease);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }, reportException));
    }
}
