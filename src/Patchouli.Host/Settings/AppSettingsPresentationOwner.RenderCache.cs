using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Host.Settings;

public sealed partial class AppSettingsPresentationOwner
{
    public DeviceRenderCachePreferences NormalizeRenderCachePreferences(DeviceRenderCachePreferences settings)
    {
        RenderCacheAppSettings normalized =
            new RenderCacheAppSettings(settings.DiskLimitBytes, settings.PngQuality).Normalize();
        return new DeviceRenderCachePreferences(normalized.DiskLimitBytes, normalized.PngQuality);
    }

    public void QueueRenderCachePreferences(double limitMiB, double pngQuality)
    {
        if (double.IsNaN(limitMiB) || double.IsNaN(pngQuality))
        {
            return;
        }

        RenderCacheAppSettings requested = RenderCacheAppSettings.FromPreferenceValues(limitMiB, pngQuality);
        // Intentionally compare the legacy presented view, not authoritative dirty Current.
        if (requested == PresentedSnapshot.RenderCache.Normalize())
        {
            return;
        }

        UpdatePresented(current => current with { RenderCache = requested }, "RenderCache");
    }
}
