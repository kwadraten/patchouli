using Patchouli.Core.Results;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.Services;

internal static class DesktopUriActivation
{
    internal static bool IsValid(string? uri)
    {
        return TryParse(uri, MainWindowViewModel.GetDeviceVirtualAddressParser(), out _);
    }

    private static bool HasProtocolSyntax(string? uri)
    {
        return uri is not null &&
               uri.StartsWith("patchouli://", StringComparison.OrdinalIgnoreCase) && !uri.Any(char.IsControl);
    }

    internal static bool TryParse(string? uri, IDeviceVirtualAddressParser parser, out DeviceVirtualAddress? address)
    {
        address = null;
        if (!HasProtocolSyntax(uri))
        {
            return false;
        }

        Result<DeviceVirtualAddress> parsed = parser.Parse(uri!);
        if (parsed.IsFailure)
        {
            return false;
        }

        address = parsed.Value;
        return true;
    }

    internal static string? FromArguments(string[] args)
    {
        if (args.Contains("--open-uri", StringComparer.Ordinal))
        {
            if (args.Length != 2 || args[0] != "--open-uri" || !IsValid(args[1]))
            {
                throw new ArgumentException(UiText.Get("OpenUriRequiresAValidPatchouliReference"));
            }

            return args[1];
        }

        string[] links = args.Where(arg => arg.StartsWith("patchouli:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (links.Length == 0)
        {
            return null;
        }

        if (links.Length != 1 || !IsValid(links[0]))
        {
            throw new ArgumentException(UiText.Get("EnterAValidPatchouliReferenceLink"));
        }

        return links[0];
    }
}
