using Patchouli.Core.Capture;
using Patchouli.Core.Results;

namespace Patchouli.Host.TranslationServer;

/// <summary>Configuration belongs to the Library's Host, not to a local client of a remote Library.</summary>
public sealed record TranslationServerOptions(
    string BaseUrl = "http://127.0.0.1:1969",
    bool AllowNonLoopback = false)
{
    public Result<Uri> Validate()
    {
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return Invalid("Translation Server requires an HTTP(S) base URL without credentials, query or fragment.");
        }

        if (!uri.IsLoopback && (!AllowNonLoopback || uri.Scheme != "https"))
        {
            return Invalid(
                "Non-loopback Translation Server sends metadata off this device; explicit opt-in and HTTPS are required.");
        }

        return Result<Uri>.Success(new Uri(uri.AbsoluteUri.TrimEnd('/') + "/"));
    }

    private static Result<Uri> Invalid(string message)
    {
        return Result<Uri>.Failure(TranslationCaptureErrorCodes.InvalidConfiguration, message);
    }
}
