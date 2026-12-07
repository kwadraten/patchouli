namespace Patchouli.UI.Device;

/// <summary>
/// Device-local update installer file retention: the pre-session stale-download sweep
/// and the deletion of a dismissed download. Paths describe THIS device's temp
/// directory only; implementations need no Library, session or peer and never acquire
/// one. Both members are best-effort and never throw.
/// </summary>
public interface IDeviceUpdateFiles
{
    /// <summary>
    /// Deletes installer downloads older than the existing retention window from the
    /// temp directory; called once at startup, before any Library composition.
    /// </summary>
    void CleanupStaleDownloads();

    /// <summary>Deletes a downloaded installer dismissed without an install choice.</summary>
    void DeleteDownload(string? path);
}
