using Patchouli.Core.Results;
using Patchouli.Mcp;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    /// <summary>Available before a Library or HostServices instance exists; the existing parser remains authoritative.</summary>
    public static IDeviceVirtualAddressParser DeviceVirtualAddresses { get; } = new VirtualAddressParser();

    private sealed class VirtualAddressParser : IDeviceVirtualAddressParser
    {
        public Result<DeviceVirtualAddress> Parse(string uri)
        {
            Result<McpUriParseResult> result = McpResourceUris.Parse(uri);
            if (result.IsFailure)
            {
                return Result<DeviceVirtualAddress>.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts,
                    result.Details);
            }

            McpUriParseResult address = result.Value;
            return Result<DeviceVirtualAddress>.Success(new DeviceVirtualAddress((DeviceVirtualAddressKind)address.Kind,
                address.ItemId, address.DocumentId,
                address.PageIndex, address.TreeRevisionId, address.BoxId, address.PluginId, address.PluginPath));
        }
    }
}
