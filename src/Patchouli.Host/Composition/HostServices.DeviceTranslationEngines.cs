using Patchouli.Extensions.Contracts;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    public IDeviceTranslationEngineCatalog DeviceTranslationEngines =>
        new TranslationEngineDiscovery(TranslationExtensions);

    private sealed class TranslationEngineDiscovery(Extensions.TranslationExtensionCatalog extensions)
        : IDeviceTranslationEngineCatalog
    {
        public async Task<IReadOnlyList<DeviceTranslationEngine>> ListAsync(
            CancellationToken cancellationToken = default)
        {
            Dictionary<string, DeviceTranslationEngine> items = new(StringComparer.Ordinal);
            HashSet<string> brokenSources = new(StringComparer.Ordinal);
            HashSet<string> nonTranslationIds = new(StringComparer.Ordinal);

            void ApplyManifest(ExtensionPackageSnapshot package)
            {
                ExtensionEntryMetadata metadata;
                try
                {
                    metadata = ExtensionEntryMetadata.Parse(package);
                }
                catch (ExtensionMetadataException)
                {
                    items.Remove(package.Id);
                    if (!nonTranslationIds.Contains(package.Id))
                    {
                        brokenSources.Add(package.Id);
                    }

                    return;
                }

                if (metadata.Kind == ExtensionKind.Translation)
                {
                    items[package.Id] = new DeviceTranslationEngine(package.Id, metadata.Name, true);
                    brokenSources.Remove(package.Id);
                    nonTranslationIds.Remove(package.Id);
                }
                else
                {
                    items.Remove(package.Id);
                    brokenSources.Remove(package.Id);
                    nonTranslationIds.Add(package.Id);
                }
            }

            foreach (ExtensionPackageSnapshot package in extensions.BundledPackageSnapshots)
            {
                ApplyManifest(package);
            }

            foreach (string id in extensions.ListWorkingPackages())
            {
                cancellationToken.ThrowIfCancellationRequested();
                ExtensionPackageSnapshot package;
                try
                {
                    package = await extensions.Manager.ReadSourceAsync(id, cancellationToken);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (package.Sources.Count == 0 && package.BinaryFiles.Count == 0)
                {
                    continue;
                }

                ApplyManifest(package);
            }

            foreach (ExtensionGenerationInfo generation in extensions.Manager.List())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!generation.IsActive || items.ContainsKey(generation.Id))
                {
                    continue;
                }

                await using IExtensionLease? lease = await extensions.Manager.AcquireAsync(generation.Id,
                    cancellationToken);
                if (lease?.Descriptor is { } descriptor)
                {
                    if (descriptor.Kind == ExtensionKind.Translation)
                    {
                        items[generation.Id] = new DeviceTranslationEngine(descriptor.Id, descriptor.Name, true);
                        nonTranslationIds.Remove(generation.Id);
                    }
                    else
                    {
                        items.Remove(generation.Id);
                        nonTranslationIds.Add(generation.Id);
                    }
                }
            }

            foreach (string id in brokenSources)
            {
                if (!nonTranslationIds.Contains(id))
                {
                    items.TryAdd(id, new DeviceTranslationEngine(id, id, false));
                }
            }

            return items.Values.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        }
    }
}
