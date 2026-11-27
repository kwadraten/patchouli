using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Settings;
using Patchouli.Ocr;
using Patchouli.UI;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

public sealed class OcrSettingsDeviceContractTests
{
    [Fact]
    public async Task Page_constructs_without_MainWindow_and_preserves_unavailable_scope_while_saving_other_choices()
    {
        Store store = new();
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(store);
        Scope scope = new();
        string unavailable = Guid.NewGuid().ToString();
        scope.Stored = new DeviceOcrSelections(unavailable, null, null, false);
        OcrProviderSettingsViewModel page = new(owner, () => Task.FromResult<IDeviceOcrConfigurationScope>(scope));
        await page.LoadAsync();
        page.DocumentPresetPicker.SelectedOption.IsUnavailable.Should().BeTrue();
        page.PagePresetPicker.SelectedOption =
            page.PagePresetPicker.Options.Single(option => option.PresetId == scope.ValidId.ToString());
        page.EnableDifferentOcrPresetsParallel = true;
        scope.BeforeNotification = () =>
        {
            DeviceOcrSelections baseline =
                (DeviceOcrSelections)typeof(OcrProviderSettingsViewModel).GetField("_persistedSelections",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                    .GetValue(page)!;
            baseline.PagePresetId.Should().Be(scope.ValidId.ToString(),
                "the UI baseline updates after the successful file mutation and before queue wake");
        };
        await page.SaveAsync();
        scope.LastWrites.Should().NotContainKey(OcrScope.Document);
        scope.LastWrites[OcrScope.Page].Should().Be(scope.ValidId);
        scope.Stored.DocumentPresetId.Should().Be(unavailable);
        scope.Stored.EnableDifferentOcrPresetsParallel.Should().BeTrue();
        scope.Order.Should().Equal("save", "wake");
        page.IsDirty.Should().BeFalse();
        store.Updates.Should().Be(0, "OCR selections keep their existing dedicated store, not app-settings Current");
    }

    [Fact]
    public async Task Rejected_scope_write_preserves_draft_error_text_and_does_not_wake_scheduler()
    {
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(new Store());
        Scope scope = new() { Reject = true };
        OcrProviderSettingsViewModel page = new(owner, () => Task.FromResult<IDeviceOcrConfigurationScope>(scope));
        await page.LoadAsync();
        page.EnableDifferentOcrPresetsParallel = true;
        await page.SaveAsync();
        page.LastError.Should().Be("Preset belongs to another Library.");
        page.Status.Should().Be("预设选择保存失败");
        page.IsDirty.Should().BeTrue();
        scope.Order.Should().Equal("save");
        scope.Stored.EnableDifferentOcrPresetsParallel.Should().BeFalse();
    }

    [Fact]
    public async Task Generation_losing_scope_read_does_not_apply_stale_configuration()
    {
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(new Store());
        Scope scope = new() { PauseRead = true, Stored = new DeviceOcrSelections(null, null, null, true) };
        System.Runtime.CompilerServices.StrongBox<int> generation = new(1);
        OcrProviderSettingsViewModel page = new(owner, () => Task.FromResult<IDeviceOcrConfigurationScope>(scope),
            () => generation.Value);
        Task loading = page.LoadAsync();
        await scope.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        generation.Value++;
        scope.ReadRelease.TrySetResult();
        await loading;
        page.EnableDifferentOcrPresetsParallel.Should().BeFalse();
        scope.Order.Should().BeEmpty();
    }

    [Fact]
    public async Task User_parallel_edit_during_scope_read_survives_refresh_and_discard_restores_stored_baseline()
    {
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(new Store());
        Scope scope = new() { PauseRead = true };
        OcrProviderSettingsViewModel page = new(owner, () => Task.FromResult<IDeviceOcrConfigurationScope>(scope));
        Task loading = page.LoadAsync();
        await scope.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        page.EnableDifferentOcrPresetsParallel = true;
        scope.ReadRelease.TrySetResult();
        await loading;
        page.EnableDifferentOcrPresetsParallel.Should().BeTrue();
        page.IsDirty.Should().BeTrue();
        await page.DiscardAsync();
        page.EnableDifferentOcrPresetsParallel.Should().BeFalse();
    }

    [Fact]
    public async Task Production_scope_delegates_original_validation_and_keeps_json_shape_and_app_settings_untouched()
    {
        using TemporaryAppSettingsFile file = new();
        PatchouliAppSettings settings = PatchouliAppSettings.Load(file.Path);
        HostServices services =
            await HostServices.CreateAsync(settings.Runtime.RuntimeDatabasePath, settings, file.Path);
        try
        {
            (await services.Library.CreateLibraryAsync("OCR device scope")).IsSuccess.Should().BeTrue();
            OcrPreset preset = (await services.OcrPresets.CreatePresetAsync("Preset", null, OcrEngineIds.Mock,
                OcrModelIds.MockBasic, null, "{}", false)).Value;
            string originalSettings = await File.ReadAllTextAsync(file.Path);
            IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(new Store());
            IDeviceOcrConfigurationScope scope = services.DeviceOcrConfiguration;
            Dictionary<OcrScope, OcrPresetId?> invalid = new()
                { [OcrScope.Document] = preset.PresetId, [OcrScope.Page] = new OcrPresetId(Guid.NewGuid()) };
            Result expected = await services.OcrSelections.SaveSettingsAsync(invalid, true);
            Result actual = await owner.SaveOcrSelectionsAsync(scope, invalid, true);
            actual.ErrorCode.Should().Be(expected.ErrorCode);
            actual.ErrorMessage.Should().Be(expected.ErrorMessage);
            actual.IsFailure.Should().BeTrue();
            File.Exists(file.Path + ".ocr-presets.json").Should()
                .BeFalse("all ids must validate before any scope is mutated");
            invalid.Keys.Should().BeEquivalentTo([OcrScope.Document, OcrScope.Page]);
            invalid[OcrScope.Document].Should().Be(preset.PresetId);
            (await File.ReadAllTextAsync(file.Path)).Should().Be(originalSettings,
                "a refused batch writes neither device-selection keys nor app-settings keys");
            (await owner.SaveOcrSelectionsAsync(scope,
                    new Dictionary<OcrScope, OcrPresetId?> { [OcrScope.Document] = preset.PresetId }, true)).IsSuccess
                .Should().BeTrue();
            LibraryMetadata library = (await services.Library.GetCurrentLibraryAsync()).Value;
            using JsonDocument json =
                JsonDocument.Parse(await File.ReadAllTextAsync(file.Path + ".ocr-presets.json"));
            JsonElement saved = json.RootElement.GetProperty("Libraries").GetProperty(library.LibraryId.ToString());
            saved.GetProperty("DocumentPresetId").GetString().Should().Be(preset.PresetId.ToString());
            saved.GetProperty("EnableDifferentOcrPresetsParallel").GetBoolean().Should().BeTrue();
            (await owner.ReadOcrSelectionsAsync(scope)).Value.DocumentPresetId.Should().Be(preset.PresetId.ToString());
            (await File.ReadAllTextAsync(file.Path)).Should().Be(originalSettings);
            (await services.OcrPresets.ArchivePresetAsync(preset.PresetId)).IsSuccess.Should().BeTrue();
            Dictionary<OcrScope, OcrPresetId?> archived = new() { [OcrScope.Page] = preset.PresetId };
            string selectionFileBeforeRefusal = await File.ReadAllTextAsync(file.Path + ".ocr-presets.json");
            expected = await services.OcrSelections.SaveSettingsAsync(archived, null);
            actual = await owner.SaveOcrSelectionsAsync(scope, archived, null);
            actual.IsFailure.Should().BeTrue();
            actual.ErrorCode.Should().Be(expected.ErrorCode);
            actual.ErrorMessage.Should().Be(expected.ErrorMessage);
            (await File.ReadAllTextAsync(file.Path + ".ocr-presets.json")).Should().Be(selectionFileBeforeRefusal);
            (await File.ReadAllTextAsync(file.Path)).Should().Be(originalSettings);
        }
        finally
        {
            await services.ShutdownAsync();
        }
    }

    private sealed class Scope : IDeviceOcrConfigurationScope
    {
        public OcrPresetId ValidId { get; } = new(Guid.NewGuid());
        public DeviceOcrSelections Stored { get; set; } = new(null, null, null, false);
        public bool Reject { get; init; }
        public bool PauseRead { get; init; }
        public Action? BeforeNotification { get; set; }
        public TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Dictionary<OcrScope, OcrPresetId?> LastWrites { get; } = [];
        public List<string> Order { get; } = [];

        public DeviceOcrRegistryMetadata ReadRegistryMetadata()
        {
            return new DeviceOcrRegistryMetadata([new DeviceOcrComponentOption("fake-engine", "Fake engine")], []);
        }

        public Task EnsureDefaultsAsync(CancellationToken token = default)
        {
            return Task.CompletedTask;
        }

        public Task<Result<IReadOnlyList<DeviceOcrPresetOption>>> ReadPresetOptionsAsync(
            CancellationToken token = default)
        {
            return Task.FromResult(Result<IReadOnlyList<DeviceOcrPresetOption>>.Success([
                new DeviceOcrPresetOption(ValidId.ToString(), "Preset (fake-engine)", "fake-engine")
            ]));
        }

        public async Task<Result<DeviceOcrSelections>> ReadSelectionsAsync(CancellationToken token = default)
        {
            if (PauseRead)
            {
                ReadEntered.TrySetResult();
                await ReadRelease.Task.WaitAsync(token);
            }

            return Result<DeviceOcrSelections>.Success(Stored);
        }

        public Task<Result> SaveSelectionsAsync(IReadOnlyDictionary<OcrScope, OcrPresetId?> writes, bool? parallel,
            CancellationToken token = default)
        {
            Order.Add("save");
            if (Reject)
            {
                return Task.FromResult(Result.Failure("validation_failed", "Preset belongs to another Library."));
            }

            foreach ((OcrScope scope, OcrPresetId? id) in writes)
            {
                LastWrites[scope] = id;
                Stored = scope switch
                {
                    OcrScope.Document => Stored with { DocumentPresetId = id?.ToString() },
                    OcrScope.Page => Stored with { PagePresetId = id?.ToString() },
                    _ => Stored with { RegionPresetId = id?.ToString() }
                };
            }

            if (parallel is { } enabled)
            {
                Stored = Stored with { EnableDifferentOcrPresetsParallel = enabled };
            }

            return Task.FromResult(Result.Success());
        }

        public Task NotifySelectionsChangedAsync()
        {
            BeforeNotification?.Invoke();
            Order.Add("wake");
            return Task.CompletedTask;
        }
    }

    private sealed class Store : IAppSettingsStore
    {
        public int Updates { get; private set; }
        public PatchouliAppSettings Current { get; } = PatchouliAppSettings.Default();
        public bool IsDirty => false;

        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted
        {
            add { }
            remove { }
        }

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> update, string? category = null)
        {
            Updates++;
            throw new InvalidOperationException("OCR configuration must not update app-settings Current.");
        }

        public Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken token = default)
        {
            throw new NotSupportedException();
        }

        public Task<SettingsSaveResult> FlushAsync(CancellationToken token = default)
        {
            throw new NotSupportedException();
        }

        public Task<SettingsSaveResult> UpdateSyncBindingAsync(SyncAppSettings settings,
            DeviceRootBindingAppSettings binding, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }

        public Task<SettingsSaveResult> UpdateSyncBindingAndMetadataLookupAsync(SyncAppSettings settings,
            DeviceRootBindingAppSettings binding, MetadataLookupAppSettings lookup, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
