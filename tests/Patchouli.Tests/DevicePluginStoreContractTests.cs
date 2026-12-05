using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Plugins;
using Patchouli.UI;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class DevicePluginStoreContractTests(AvaloniaSharedSessionFixture headless)
{
    private const string PluginId = "example.device-contract";
    private const string DeclaredName = "models/model.bin";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Store_and_managed_files_use_the_local_device_registry_without_a_local_library(bool remote)
    {
        using TemporaryAppSettingsFile profile = new();
        TestAppPaths paths = new(Path.GetDirectoryName(profile.Path)!);
        string dataDirectory = paths.Resolve().DataDirectory;
        byte[] payload = "fixture"u8.ToArray();
        string digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        RegisterPlugin(dataDirectory, payload.Length, digest);
        string destination = Path.Combine(dataDirectory, "models", "plugins", PluginId, "models", "model.bin");
        string databasePath = profile.CreateDatabasePath("device-plugins");
        await using RemoteCatalogSessionTests.Peer? peer = remote
            ? await RemoteCatalogSessionTests.Peer.CreateAsync()
            : null;
        List<HostHttpPurpose> requests = [];
        HostInfrastructureOptions infrastructure = new()
        {
            HttpHandlerFactory = purpose => new OfflineHandler(() => requests.Add(purpose))
        };

        await headless.Session.Dispatch<bool>(async () =>
        {
            await using MainWindowViewModel main = new(settingsPath: profile.Path, appPaths: paths,
                infrastructure: infrastructure);
            main.RuntimeDatabasePath = databasePath;
            IDevicePluginStore store = await main.DevicePluginStoreAsync();
            int initialGeneration = main.LibraryGeneration;
            if (peer is not null)
            {
                await main.OpenRemoteLibraryAsync(
                    new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token));
                main.IsCurrentDevicePluginStore(store, initialGeneration).Should().BeFalse();
            }

            main.IsRemoteSession.Should().Be(remote);
            (await main.DevicePluginStoreAsync()).Should().BeSameAs(store);
            main.IsCurrentDevicePluginStore(store, main.LibraryGeneration).Should().BeTrue();
            store.IsMounted(PluginId).Should().BeTrue();

            IDevicePluginFiles files = await main.DevicePluginFilesAsync()
                                       ?? throw new InvalidOperationException("Device plugin files are unavailable.");
            Result<DevicePluginFilesStatus> before = files.Status(PluginId);
            before.IsSuccess.Should().BeTrue(before.ErrorMessage);
            before.Value.AllReady.Should().BeFalse();
            before.Value.Files.Should().ContainSingle().Which.Should().Be(new DevicePluginFileStatus(
                DeclaredName, false, false, payload.Length, digest, "1"));

            Result<DevicePluginFilesStatus> missing = await files.EnsureAsync(PluginId);
            missing.ErrorCode.Should().Be(AppErrorCodes.NotFound);
            File.Exists(destination).Should().BeFalse();
            requests.Should().BeEmpty();

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllBytesAsync(destination, payload);
            Result<DevicePluginFilesStatus> ready = await files.EnsureAsync(PluginId);
            ready.IsSuccess.Should().BeTrue(ready.ErrorMessage);
            ready.Value.AllReady.Should().BeTrue();
            ready.Value.Files.Should().ContainSingle().Which.Ready.Should().BeTrue();

            Result disabled = await store.SetEnabledAsync(PluginId, false);
            disabled.IsSuccess.Should().BeTrue(disabled.ErrorMessage);
            store.IsMounted(PluginId).Should().BeFalse();
            files.Status(PluginId).ErrorCode.Should().Be(AppErrorCodes.NotFound);
            Result enabled = await store.SetEnabledAsync(PluginId, true);
            enabled.IsSuccess.Should().BeTrue(enabled.ErrorMessage);
            files.Status(PluginId).Value.AllReady.Should().BeTrue();

            Result<DevicePluginStoreSnapshot> refresh = await store.RefreshAsync(true);
            refresh.IsFailure.Should().BeTrue();
            refresh.ErrorMessage.Should().Contain("No verified cached index is available");
            requests.Should().Equal(HostHttpPurpose.PluginCatalog);
            main.HasOpenRuntimeDatabase.Should().BeFalse();
            return true;
        }, CancellationToken.None);

        File.Exists(databasePath).Should().BeFalse();
    }

    [Fact]
    public async Task Extension_editor_reads_and_saves_device_configuration_without_opening_a_database()
    {
        using TemporaryAppSettingsFile profile = new();
        TestAppPaths paths = new(Path.GetDirectoryName(profile.Path)!);
        string databasePath = profile.CreateDatabasePath("device-extension-editor");
        await headless.Session.Dispatch<bool>(async () =>
        {
            await using MainWindowViewModel main = new(settingsPath: profile.Path, appPaths: paths);
            main.RuntimeDatabasePath = databasePath;
            using ExtensionSettingsViewModel editor = new(main);
            await editor.OpenAsync("translation.google-free");
            await editor.LoadAsync();
            editor.IsConfigurationSchemaAvailable.Should().BeTrue(editor.LastError);
            editor.SourceFiles.Should().Contain("main.fsx");
            editor.Fields.Single(field => field.Descriptor.Key == "endpoint").Value = "https://example.test";
            await editor.SaveAsync();
            editor.LastError.Should().BeNull();
            await editor.LoadAsync();
            editor.Fields.Single(field => field.Descriptor.Key == "endpoint").Value.Should()
                .Be("https://example.test");
            main.HasOpenRuntimeDatabase.Should().BeFalse();
            return true;
        }, CancellationToken.None);

        File.Exists(databasePath).Should().BeFalse();
    }

    private static void RegisterPlugin(string dataDirectory, int bytes, string digest)
    {
        string package = Path.Combine(dataDirectory, "plugins", PluginId, "1.0.0");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "README.md"), "Device plugin contract test.");
        string manifest = Path.Combine(package, PluginManifestLoader.ManifestFileName);
        File.WriteAllText(manifest, $"""
                                     id = "{PluginId}"
                                     version = "1.0.0"
                                     schema = "patchouli.plugin/1"
                                     host_api = "patchouli.plugins/1"
                                     name = "Device contract fixture"
                                     description = "Fixture for the local device plugin registry"
                                     readme = "README.md"

                                     [runtime]
                                     transport = "stdio"
                                     command = "dotnet"
                                     args = ["fixture.dll"]

                                     [[vfs.nodes]]
                                     path = ""
                                     kind = "directory"
                                     verbs = ["find","fetch"]

                                     [[files]]
                                     path = "{DeclaredName}"
                                     download_url = "https://example.test/model.bin"
                                     bytes = {bytes}
                                     sha256 = "{digest}"
                                     version = "1"
                                     """);
        PluginRegistry.Save(PluginRegistry.RegistryPath(dataDirectory),
            [new PluginRegistryEntry(manifest, true, ["find", "fetch"], "community")]);
    }

    private sealed class OfflineHandler(Action onRequest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            onRequest();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
