namespace Patchouli.UI.Device;

public sealed record TranslatorListing(string FileName, string Label, string LastUpdated);

public sealed record InstalledTranslator(TranslatorListing Listing, bool IsDependency);

public interface IDeviceTranslatorStore
{
    IReadOnlyList<InstalledTranslator> Installed { get; }
    Task<IReadOnlyList<TranslatorListing>> RefreshAsync(CancellationToken token);
    Task InstallAsync(TranslatorListing listing, CancellationToken token);
    Task RemoveAsync(string fileName, CancellationToken token);
}
