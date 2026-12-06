using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Host.Composition;
using Patchouli.Host.ManagedFiles;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

public sealed class DeviceLocalFilesAndSyncContractTests
{
    [Fact]
    public void Device_local_files_and_sync_contracts_only_reference_core_within_patchouli()
    {
        typeof(IDeviceLocalFilesScope).Assembly.Should().BeSameAs(typeof(IDeviceSyncSettings).Assembly);
        typeof(IDeviceLocalFilesScope).Assembly.GetReferencedAssemblies()
            .Where(assembly => assembly.Name!.StartsWith("Patchouli.", StringComparison.Ordinal))
            .Select(assembly => assembly.Name).Should().Equal("Patchouli.Core");
    }

    [Fact]
    public void Managed_inventory_projection_contains_only_declared_paths()
    {
        ManagedFileDownload file = new("model.onnx", "https://example.test/model?token=test", "models/model.onnx");
        DeviceManagedFileGroup group = HostServices.ProjectDeviceManagedFileGroup(
            new ManagedInventoryGroup("Models", "model-kind", "models", [file], [file]));

        group.Name.Should().Be("Models");
        group.DirectoryKind.Should().Be("model-kind");
        group.Directory.Should().Be("models");
        group.Files.Should().Equal(new DeviceDeclaredFile("model.onnx", "models/model.onnx"));
        group.Missing.Should().Equal(group.Files);
        JsonSerializer.Serialize(group).Should().NotContain("example.test");
    }

    [Fact]
    public async Task Local_file_scope_reads_cache_usage_and_rejects_an_undeclared_download()
    {
        using TemporaryAppSettingsFile profile = new();
        string database = profile.CreateDatabasePath("local-files-contract");
        string root = Path.GetDirectoryName(database)!;
        HostServices host = await HostServices.CreateAsync(database, settingsPath: profile.Path,
            appPaths: new TestAppPaths(root));
        try
        {
            IDeviceLocalFilesScope files = host.CreateDeviceLocalFilesScope(static () => true,
                static (_, _, _) => throw new InvalidOperationException("No download should reach confirmation."));
            files.IsCurrent.Should().BeTrue();
            files.LifetimeToken.Should().Be(host.LifetimeToken);
            files.WorkDirectories.RapidOcr.Should().Be(host.OcrStorage.RapidOcrWorkDirectory);

            DevicePageRenderCache initial = (await files.DescribePageRenderCacheAsync()).Value;
            Directory.CreateDirectory(initial.Directory);
            string render = Path.Combine(initial.Directory, "device-contract.png");
            await File.WriteAllBytesAsync(render, new byte[128]);

            DevicePageRenderCache populated = (await files.DescribePageRenderCacheAsync()).Value;
            populated.FileCount.Should().Be(initial.FileCount + 1);
            populated.TotalBytes.Should().Be(initial.TotalBytes + 128);
            (await files.ClearPageRenderCacheAsync()).IsSuccess.Should().BeTrue();
            File.Exists(render).Should().BeFalse();

            Result<IDeviceManagedFileDownload> missing = await files.PrepareDownloadAsync(
                Path.Combine(root, "undeclared"));
            missing.ErrorCode.Should().Be(AppErrorCodes.NotFound);
        }
        finally
        {
            await host.ShutdownAsync();
            SqliteTestCleanup.ReleasePools(database);
        }
    }

    [Fact]
    public async Task Sync_draft_preserves_legacy_state_and_uses_the_correct_save_callback()
    {
        using TemporaryAppSettingsFile profile = new();
        string root = Path.GetDirectoryName(profile.Path)!;
        string previousRoot = Path.Combine(root, "previous");
        string nextRoot = Directory.CreateDirectory(Path.Combine(root, "next")).FullName;
        LibraryId library = LibraryId.New();
        SnapshotSyncLocalState previousState = SnapshotSyncLocalState.NotConfigured with
        {
            LastPublishedSnapshotId = "snapshot-test",
            OperationState = SnapshotSyncOperationState.Published
        };
        DeviceRootBindingAppSettings previousBinding = new(library.ToString(), LogicalRootKinds.SyncRoot,
            "previous-root", "test-device", previousRoot, "settings_ui", false, SnapshotState: previousState);
        SyncAppSettings previous = new("test-device", "Original device", previousRoot, false,
            "previous-root", previousState, DeviceBindings: [previousBinding]);
        SyncWrites writes = new();
        IDeviceSyncSettings settings = HostServices.CreateDeviceSyncSettings(() => previous, writes.SaveBindingAsync,
            writes.SaveMetadataLookupAsync);
        SnapshotCurrentPointer pointer = new("snapshot-test", "manifest.json", library.ToString(), 1,
            DateTimeOffset.UnixEpoch, " next-root ");
        await File.WriteAllTextAsync(Path.Combine(nextRoot, "current.json"), JsonSerializer.Serialize(pointer));

        IDeviceSyncDraft persisted = settings.Read(library);
        IDeviceSyncDraft draft = settings.RestoreDraft(persisted.WithDeviceName("Edited device").Serialize());
        draft.Preferences.DeviceName.Should().Be("Edited device");
        persisted.Preferences.DeviceName.Should().Be("Original device");
        (await settings.SaveAsync(library, persisted, draft, static () => true)).Result.IsSuccess.Should().BeTrue();
        DeviceRootBindingAppSettings binding = writes.Binding!;
        binding.LogicalRootId.Should().Be(previousBinding.LogicalRootId);
        binding.LocalPath.Should().Be(previousBinding.LocalPath);
        binding.SnapshotState.Should().Be(previousState);

        IDeviceSyncDraft changed = draft.WithSyncRoot(nextRoot).WithMetadataLookupSync(true);
        (await settings.SaveAsync(library, persisted, changed, static () => false)).Result.ErrorCode
            .Should().Be(AppErrorCodes.InvalidState);
        writes.MetadataSettings.Should().BeNull();

        (SettingsSaveResult result, IDeviceSyncDraft? saved) = await settings.SaveAsync(library, persisted, changed,
            static () => true);
        result.IsSuccess.Should().BeTrue();
        saved!.Preferences.EnabledSettingKeys.Should().Equal(LibrarySettingKeys.MetadataLookup);
        SyncAppSettings metadataSettings = writes.MetadataSettings!;
        metadataSettings.SyncRootId.Should().Be("next-root");
        metadataSettings.SnapshotState.Should().Be(SnapshotSyncLocalState.NotConfigured);
        metadataSettings.Bindings.Should().Contain(candidate => candidate.LogicalRootId == "previous-root");
    }

    private sealed class SyncWrites
    {
        public DeviceRootBindingAppSettings? Binding { get; private set; }
        public SyncAppSettings? MetadataSettings { get; private set; }

        public Task<SettingsSaveResult> SaveBindingAsync(SyncAppSettings settings, DeviceRootBindingAppSettings binding,
            CancellationToken cancellationToken)
        {
            Binding = binding;
            return Task.FromResult(SettingsSaveResult.Success);
        }

        public Task<SettingsSaveResult> SaveMetadataLookupAsync(bool enabled, SyncAppSettings settings)
        {
            enabled.Should().BeTrue();
            MetadataSettings = settings;
            return Task.FromResult(SettingsSaveResult.Success);
        }
    }
}
