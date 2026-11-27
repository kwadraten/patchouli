namespace Patchouli.Core.Library;

/// <summary>Explicit, device-local connection input. Never persisted or sent to the peer as a DTO.</summary>
public sealed class RemoteLibraryConnectionProfile(string endpoint, string credential)
{
    public string Endpoint { get; } = endpoint;

    [System.Text.Json.Serialization.JsonIgnore]
    public string Credential { get; } = credential;

    public override string ToString()
    {
        return "Remote Library connection (credential redacted)";
    }
}

public sealed class RemoteLibraryConnectionException(string errorCode)
    : InvalidOperationException("Remote Library connection failed: " + errorCode)
{
    public string ErrorCode { get; } = errorCode;
}
