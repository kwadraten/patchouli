using Patchouli.Core.Credentials;
using Patchouli.Core.Results;
using Patchouli.Extensions.Contracts;
using Patchouli.Host.Extensions;
using Patchouli.Host.Network;
using Patchouli.Host.Plugins;
using Patchouli.Infrastructure.Credentials;
using Patchouli.Llm;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    public IDevicePluginFiles? DevicePluginFiles => Plugins as IDevicePluginFiles;

    /// <summary>Creates plugin tooling over the local device registry and managed-file root.</summary>
    public static (IDevicePluginStore Store, IDevicePluginFiles? Files) CreateDevicePlugins(
        string? settingsPath = null, IAppPaths? appPaths = null, HostInfrastructureOptions? infrastructure = null,
        Func<IDevicePluginStore?>? openLibraryStore = null)
    {
        AppStorageLocations paths = (appPaths ?? new PlatformAppPaths()).Resolve();
        DevicePluginWorker worker = new(paths, settingsPath, infrastructure, openLibraryStore);
        IDevicePluginFiles? files = infrastructure?.PluginApi is { } api ? api as IDevicePluginFiles : worker;
        return (worker, files);
    }

    /// <summary>Provides the settings editor with device extension resources and the lifetime it owns.</summary>
    public static (TranslationExtensionCatalog Catalog, ExtensionManagedFileService Files, ICredentialStore Credentials,
        IAsyncDisposable? Lifetime) CreateDeviceExtensionSettings(HostServices? openLibrary, string? settingsPath,
            IAppPaths? appPaths)
    {
        if (openLibrary is not null)
        {
            return (openLibrary.TranslationExtensions, openLibrary.ExtensionFiles, openLibrary.Credentials, null);
        }

        AppStorageLocations paths = (appPaths ?? new PlatformAppPaths()).Resolve();
        CredentialStore credentials = new(PatchouliAppSettings.ResolvePath(settingsPath));
        HostHttpClientFactory clients = CreateDevicePluginClients(settingsPath, credentials, null);
        DeviceExtensionRuntime runtime = new(paths, settingsPath, credentials, clients);
        return (runtime.Catalog, runtime.Files, credentials, runtime);
    }

    private static HostHttpClientFactory CreateDevicePluginClients(string? settingsPath, ICredentialStore credentials,
        HostInfrastructureOptions? infrastructure)
    {
        IHttpTransportPolicy transport = infrastructure?.HttpTransportPolicy ?? new HttpTransportPolicy(
            PatchouliAppSettings.Load(settingsPath).Network.Normalize(), async cancellationToken =>
            {
                Result<string> secret = await credentials.GetActiveSecretForProviderAsync(ProviderIds.NetworkProxy,
                    cancellationToken).ConfigureAwait(false);
                return secret.IsSuccess ? secret.Value : null;
            });
        return new HostHttpClientFactory(infrastructure?.HttpHandlerFactory, transport);
    }

    private sealed class DeviceExtensionRuntime : IAsyncDisposable
    {
        private readonly HttpMessageInvoker _extensionHttp;
        private readonly HttpMessageInvoker _llmHttp;
        private readonly HttpMessageInvoker _managedFileHttp;

        public DeviceExtensionRuntime(AppStorageLocations paths, string? settingsPath,
            ICredentialStore credentials, HostHttpClientFactory clients)
        {
            _extensionHttp = clients.CreateExtensionInvoker();
            _llmHttp = clients.CreateTransportInvoker(HostHttpPurpose.Subscription);
            _managedFileHttp = clients.CreateTransportInvoker(HostHttpPurpose.Extension);
            OcrStorageLocations storage = OcrStorageLocations.FromResolved(paths);
            Files = new ExtensionManagedFileService(storage.ModelsRoot, storage.ModelDirectoryFor, _managedFileHttp);
            Func<LlmAppSettings> settings = () => PatchouliAppSettings.Load(settingsPath).Llm;
            HostExtensionResources resources = new(settings, credentials, _extensionHttp, _llmHttp);
            Catalog = new TranslationExtensionCatalog(DeviceExtensionRuntimeMigration.RuntimeRoot(paths.DataDirectory),
                settings, resources);
            resources.BindLayoutRecognition(new LayoutRecognitionService(Catalog, Files));
        }

        public TranslationExtensionCatalog Catalog { get; }
        public ExtensionManagedFileService Files { get; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Catalog.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await Files.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    _managedFileHttp.Dispose();
                    _llmHttp.Dispose();
                    _extensionHttp.Dispose();
                }
            }
        }
    }

    private sealed class DevicePluginWorker(
        AppStorageLocations paths,
        string? settingsPath,
        HostInfrastructureOptions? infrastructure,
        Func<IDevicePluginStore?>? openLibraryStore) : IDevicePluginStore, IDevicePluginFiles
    {
        private readonly SemaphoreSlim _storeGate = new(1, 1);
        private readonly string _registryPath = PluginRegistry.RegistryPath(paths.DataDirectory);
        private readonly string _filesRoot = Path.Combine(paths.DataDirectory, "models", "plugins");

        public Task<Result<DevicePluginStoreSnapshot>> RefreshAsync(bool force,
            CancellationToken cancellationToken = default)
        {
            return RunStoreAsync(store => store.RefreshAsync(force, cancellationToken),
                store => store.RefreshDeviceAsync(force, cancellationToken), cancellationToken);
        }

        public Task<Result> InstallAsync(string id, CancellationToken cancellationToken = default)
        {
            return RunStoreAsync(store => store.InstallAsync(id, cancellationToken),
                store => store.InstallDeviceAsync(id, cancellationToken), cancellationToken);
        }

        public Task<Result> ActivateAsync(string id, string version, CancellationToken cancellationToken = default)
        {
            return RunStoreAsync(store => store.ActivateAsync(id, version, cancellationToken),
                store => store.ActivateDeviceAsync(id, version, cancellationToken), cancellationToken);
        }

        public Task<Result> InstallExtensionAsync(string id, CancellationToken cancellationToken = default)
        {
            return RunStoreAsync(store => store.InstallExtensionAsync(id, cancellationToken),
                store => store.InstallExtensionAsync(id, cancellationToken), cancellationToken);
        }

        public Task<Result> SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken = default)
        {
            return RunStoreAsync(store => store.SetEnabledAsync(id, enabled, cancellationToken),
                store => store.SetEnabledAsync(id, enabled, cancellationToken), cancellationToken);
        }

        public Task<Result> UninstallAsync(string id, CancellationToken cancellationToken = default)
        {
            return RunStoreAsync(store => store.UninstallAsync(id, cancellationToken),
                store => store.UninstallAsync(id, cancellationToken), cancellationToken);
        }

        public bool IsMounted(string id)
        {
            if (openLibraryStore?.Invoke() is { } liveStore)
            {
                return liveStore.IsMounted(id);
            }

            if (infrastructure?.PluginApi is { } api)
            {
                return api.FindMount(id) is not null;
            }

            return ReadRegistry(api => api.FindMount(id) is not null);
        }

        public Result<DevicePluginFilesStatus> Status(string pluginId)
        {
            return ReadRegistry(api => ((IDevicePluginFiles)api).Status(pluginId));
        }

        public async Task<Result<DevicePluginFilesStatus>> EnsureAsync(string pluginId,
            CancellationToken cancellationToken = default)
        {
            await using PluginManagedFileService files = new(_filesRoot);
            await using HostPluginApi api = new(_registryPath, managedFiles: files);
            return await ((IDevicePluginFiles)api).EnsureAsync(pluginId, cancellationToken).ConfigureAwait(false);
        }

        private T ReadRegistry<T>(Func<HostPluginApi, T> read)
        {
            using PluginManagedFileService files = new(_filesRoot);
            HostPluginApi api = new(_registryPath, managedFiles: files);
            try
            {
                return read(api);
            }
            finally
            {
                // The registry and file-status reads never start a plugin process.
                api.DisposeAsync().GetAwaiter().GetResult();
            }
        }

        private async Task<T> RunStoreAsync<T>(Func<IDevicePluginStore, Task<T>> runLive,
            Func<IPluginStore, Task<T>> run, CancellationToken cancellationToken)
        {
            // Keep one UI store identity and serialize operations even when a Library opens or closes.
            await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (openLibraryStore?.Invoke() is { } liveStore)
                {
                    return await runLive(liveStore).ConfigureAwait(false);
                }

                if (infrastructure?.PluginStore is { } injected)
                {
                    return await run(injected).ConfigureAwait(false);
                }

                CredentialStore credentials = new(PatchouliAppSettings.ResolvePath(settingsPath));
                HostHttpClientFactory clients = CreateDevicePluginClients(settingsPath, credentials, infrastructure);
                using HttpClient catalog = clients.CreateClient(HostHttpPurpose.PluginCatalog);
                using HttpClient download = clients.CreateClient(HostHttpPurpose.PluginDownload);
                DeviceExtensionRuntime? runtime = null;

                TranslationExtensionCatalog GetCatalog()
                {
                    runtime ??= new DeviceExtensionRuntime(paths, settingsPath, credentials, clients);
                    return runtime.Catalog;
                }

                try
                {
                    using PluginStore store = new(catalog, download, new PluginStoreOptions
                        {
                            DataDirectory = paths.DataDirectory
                        }, registryChanged: _ => RefreshInjectedRegistryAsync(),
                        extensionActivator: (package, token) => GetCatalog().InstallAsync(package, token),
                        extensionInstalledVersions: token => ReadDeviceExtensionVersionsAsync(GetCatalog(), token));
                    return await run(store).ConfigureAwait(false);
                }
                finally
                {
                    if (runtime is not null)
                    {
                        await runtime.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _storeGate.Release();
            }
        }

        private Task RefreshInjectedRegistryAsync()
        {
            if (infrastructure?.PluginApi is HostPluginApi api)
            {
                api.RefreshRegistry();
            }
            else if (infrastructure?.PluginApi is { } injected)
            {
                _ = injected.Mounts;
            }

            return Task.CompletedTask;
        }
    }

    private static async Task<IReadOnlyDictionary<string, string>> ReadDeviceExtensionVersionsAsync(
        TranslationExtensionCatalog catalog, CancellationToken cancellationToken)
    {
        Dictionary<string, string> versions = new(StringComparer.Ordinal);
        foreach (string id in catalog.ListWorkingPackages())
        {
            try
            {
                ExtensionPackageSnapshot source = await catalog.Manager.ReadSourceAsync(id, cancellationToken)
                    .ConfigureAwait(false);
                versions[id] = ExtensionEntryMetadata.Parse(source).Version;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                  or ExtensionMetadataException)
            {
                // The working package can disappear or be incomplete during a source edit.
            }
        }

        return versions;
    }
}
