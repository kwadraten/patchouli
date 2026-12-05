namespace Patchouli.UI.Device;

/// <summary>Device extension discovery result; a broken draft remains visible but not selectable.</summary>
public sealed record DeviceTranslationEngine(string Id, string Name, bool Selectable);

public interface IDeviceTranslationEngineCatalog
{
    Task<IReadOnlyList<DeviceTranslationEngine>> ListAsync(CancellationToken cancellationToken = default);
}
