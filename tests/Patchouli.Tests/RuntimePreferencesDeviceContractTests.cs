using System.Text.Json;
using FluentAssertions;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

/// <summary>
/// Row2 (issue #84) device runtime-preference contract: one presented read, one owner-materialized
/// default path, and two narrow field-level Runtime patches. Only the caller's field changes; a newer
/// Current remember choice and the sync/staging/log/search roots survive. The owner never acquires a
/// Library/session and adds no validation.
/// </summary>
public sealed class RuntimePreferencesDeviceContractTests
{
    [Fact]
    public async Task
        Runtime_path_save_patches_only_the_database_path_and_preserves_newer_Current_runtime_fields()
    {
        PatchouliAppSettings original = PatchouliAppSettings.Default() with
        {
            Runtime = PatchouliAppSettings.Default().Runtime with
            {
                RuntimeDatabasePath = @"C:\first-run\patchouli-runtime.sqlite",
                DefaultSyncRoot = @"C:\original-sync",
                LogDirectory = @"C:\original-logs",
                RememberLastDatabase = true
            }
        };
        Store store = new(original);
        List<string> order = store.Trace;
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => order.Add("refresh"));
        IDeviceAppSettingsOwner device = owner;
        // A newer Current runtime edit races the path save: remember flips, every root and the stored
        // path move, and another category changes as well.
        PatchouliAppSettings concurrent = original with
        {
            Runtime = original.Runtime with
            {
                RuntimeDatabasePath = @"C:\concurrent\patchouli-runtime.sqlite",
                DefaultSyncRoot = @"C:\concurrent-sync",
                DefaultStagingRoot = @"C:\concurrent-staging",
                LogDirectory = @"C:\concurrent-logs",
                FileSearchRoot = @"C:\concurrent-search",
                RememberLastDatabase = false
            },
            MinerU = original.MinerU with { BaseUrl = "https://new-device.example" }
        };
        store.Update(_ => concurrent, "Runtime");
        order.Clear();
        TaskCompletionSource<SettingsSaveResult> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        store.SaveHook = (_, _, token) => gate.Task.WaitAsync(token);
        owner.SettingsCommitted += (_, change) => order.Add("commit:" + change.Snapshot.Runtime.RuntimeDatabasePath);
        string picked = @"C:\picked\patchouli-runtime.sqlite";
        PatchouliAppSettings expected = concurrent with
        {
            Runtime = concurrent.Runtime with { RuntimeDatabasePath = picked }
        };
        Task<SettingsSaveResult> save = device.SaveRuntimeDatabasePathAsync(picked);
        // Gate correctness: the save is really held inside the store, after the update and save entry.
        save.IsCompleted.Should().BeFalse();
        order.Should().Equal("update:Runtime", "save:Runtime");
        JsonSerializer.Serialize(store.Current).Should().Be(JsonSerializer.Serialize(expected),
            "only the database path comes from the caller; the newer Current remember choice, all four roots and other categories survive");
        device.PresentedRuntimePreferences.Should().Be(ProjectRuntime(expected),
            "CaptureCurrent precedes persistence, without an early refresh notification");
        PatchouliAppSettings duringSave = store.Current with
        {
            MinerU = store.Current.MinerU with { BaseUrl = "https://edited-during-save.example" }
        };
        store.Update(_ => duringSave, "MinerU");
        gate.TrySetResult(SettingsSaveResult.Success);
        (await save).IsSuccess.Should().BeTrue();
        order.Should().Equal("update:Runtime", "save:Runtime", "update:MinerU", "commit:" + picked, "refresh");
        JsonSerializer.Serialize(store.Saved.Single()).Should().Be(JsonSerializer.Serialize(expected));
        owner.PresentedSnapshot.Should().BeSameAs(store.Current);
        owner.PresentedSnapshot.MinerU.BaseUrl.Should().Be(duringSave.MinerU.BaseUrl);
        owner.PresentedSnapshot.Runtime.Should().Be(expected.Runtime);
    }

    [Fact]
    public async Task
        Startup_remember_save_patches_remember_and_the_verified_path_over_newer_Current_runtime_fields()
    {
        PatchouliAppSettings original = PatchouliAppSettings.Default() with
        {
            Runtime = PatchouliAppSettings.Default().Runtime with
            {
                RuntimeDatabasePath = @"C:\stored\patchouli-runtime.sqlite",
                DefaultSyncRoot = @"C:\original-sync",
                LogDirectory = @"C:\original-logs",
                RememberLastDatabase = false
            }
        };
        Store store = new(original);
        List<string> order = store.Trace;
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => order.Add("refresh"));
        IDeviceAppSettingsOwner device = owner;
        PatchouliAppSettings concurrent = original with
        {
            Runtime = original.Runtime with
            {
                RuntimeDatabasePath = @"C:\concurrent\patchouli-runtime.sqlite",
                DefaultSyncRoot = @"C:\concurrent-sync",
                DefaultStagingRoot = @"C:\concurrent-staging",
                LogDirectory = @"C:\concurrent-logs",
                FileSearchRoot = @"C:\concurrent-search"
            }
        };
        store.Update(_ => concurrent, "Runtime");
        order.Clear();
        TaskCompletionSource<SettingsSaveResult> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        store.SaveHook = (_, _, token) => gate.Task.WaitAsync(token);
        owner.SettingsCommitted += (_, change) => order.Add("commit:" + change.Snapshot.Runtime.RememberLastDatabase);
        string picked = @"C:\picked\patchouli-runtime.sqlite";
        PatchouliAppSettings expected = concurrent with
        {
            Runtime = concurrent.Runtime with { RememberLastDatabase = true, RuntimeDatabasePath = picked }
        };
        Task<SettingsSaveResult> save = device.SaveStartupRuntimePreferencesAsync(true, picked);
        save.IsCompleted.Should().BeFalse();
        order.Should().Equal("update:Runtime", "save:Runtime");
        JsonSerializer.Serialize(store.Current).Should().Be(JsonSerializer.Serialize(expected),
            "the toggle changes only the remember choice and the verified path; newer Current roots survive");
        device.PresentedRuntimePreferences.Should().Be(ProjectRuntime(expected));
        gate.TrySetResult(SettingsSaveResult.Success);
        (await save).IsSuccess.Should().BeTrue();
        order.Should().Equal("update:Runtime", "save:Runtime", "commit:True", "refresh");
        JsonSerializer.Serialize(store.Saved.Single()).Should().Be(JsonSerializer.Serialize(expected));
        owner.PresentedSnapshot.Should().BeSameAs(store.Current);
    }

    [Fact]
    public async Task Startup_remember_only_save_keeps_the_stored_path_and_newer_Current_runtime_fields()
    {
        PatchouliAppSettings original = PatchouliAppSettings.Default() with
        {
            Runtime = PatchouliAppSettings.Default().Runtime with
            {
                RuntimeDatabasePath = @"C:\stored\patchouli-runtime.sqlite",
                DefaultSyncRoot = @"C:\original-sync",
                LogDirectory = @"C:\original-logs",
                RememberLastDatabase = true
            }
        };
        Store store = new(original);
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => store.Trace.Add("refresh"));
        IDeviceAppSettingsOwner device = owner;
        PatchouliAppSettings concurrent = original with
        {
            Runtime = original.Runtime with
            {
                RuntimeDatabasePath = @"C:\newer\patchouli-runtime.sqlite",
                DefaultSyncRoot = @"C:\concurrent-sync",
                LogDirectory = @"C:\concurrent-logs",
                RememberLastDatabase = true
            }
        };
        store.Update(_ => concurrent, "Runtime");

        (await device.SaveStartupRuntimePreferencesAsync(false)).IsSuccess.Should().BeTrue();

        // Disabling remember-last leaves the stored path and every other runtime field untouched.
        store.Current.Runtime.Should().Be(concurrent.Runtime with { RememberLastDatabase = false });
        store.Saved.Single().Runtime.Should().Be(concurrent.Runtime with { RememberLastDatabase = false });
    }

    [Fact]
    public async Task Runtime_path_save_returns_exact_failure_dirty_Current_and_no_commit_without_new_validation()
    {
        PatchouliAppSettings initial = PatchouliAppSettings.Default();
        Store store = new(initial);
        SettingsSaveResult failure = new(false, "injected", "original error", "user_settings", true);
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => store.Trace.Add("refresh"));
        IDeviceAppSettingsOwner device = owner;
        store.SaveHook = (_, _, _) => Task.FromResult(failure);
        int commits = 0;
        owner.SettingsCommitted += (_, _) => commits++;
        (await device.SaveRuntimeDatabasePathAsync(@"C:\unvalidated-device-choice.sqlite")).Should()
            .BeSameAs(failure);
        device.PresentedRuntimePreferences.Should().Be(ProjectRuntime(initial with
        {
            Runtime = initial.Runtime with { RuntimeDatabasePath = @"C:\unvalidated-device-choice.sqlite" }
        }));
        commits.Should().Be(0);
        store.Disk.Should().BeSameAs(initial);
        store.IsDirty.Should().BeTrue();
        store.Trace.Should().Equal("update:Runtime", "save:Runtime", "refresh");
    }

    [Fact]
    public async Task Startup_save_keeps_existing_cancellation_capture_and_no_finally_refresh()
    {
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        PatchouliAppSettings initial = PatchouliAppSettings.Default() with
        {
            Runtime = PatchouliAppSettings.Default().Runtime with
            {
                RuntimeDatabasePath = @"C:\stored\patchouli-runtime.sqlite", RememberLastDatabase = false
            }
        };
        Store store = new(initial);
        IDeviceAppSettingsOwner owner =
            new AppSettingsPresentationOwner(store, presentationChanged: () => store.Trace.Add("refresh"));
        CancellationToken token = cancellation.Token;
        Func<Task> save = async () => await owner.SaveStartupRuntimePreferencesAsync(true, null, token);
        await save.Should().ThrowAsync<OperationCanceledException>();
        store.SeenToken.Should().Be(token);
        store.Current.Runtime.Should().Be(initial.Runtime with { RememberLastDatabase = true },
            "the pre-save capture applies the remember patch before the cancelled persistence");
        store.Trace.Should().Equal("update:Runtime", "save:Runtime");
    }

    [Fact]
    public void Default_runtime_database_path_is_owner_materialized_and_honors_injected_paths()
    {
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(new Store(PatchouliAppSettings.Default()));
        owner.DefaultRuntimeDatabasePath().Should().Be(AppRuntimeOptions.Default().RuntimeDatabasePath);
        string root = Path.Combine(Path.GetTempPath(), $"runtime-default-{Guid.NewGuid():N}");
        owner.DefaultRuntimeDatabasePath(new TestAppPaths(root)).Should()
            .Be(Path.Combine(root, "data", "patchouli-runtime.sqlite"));
    }

    private static DeviceRuntimePreferences ProjectRuntime(PatchouliAppSettings settings)
    {
        return new DeviceRuntimePreferences(
            settings.Runtime.RuntimeDatabasePath,
            settings.Runtime.DefaultSyncRoot,
            settings.Runtime.DefaultStagingRoot,
            settings.Runtime.LogDirectory,
            settings.Runtime.FileSearchRoot,
            settings.Runtime.RememberLastDatabase);
    }

    private sealed class Store(PatchouliAppSettings initial) : IAppSettingsStore
    {
        public PatchouliAppSettings Current { get; private set; } = initial;
        public PatchouliAppSettings Disk { get; private set; } = initial;
        public bool IsDirty { get; private set; }
        public List<string> Trace = [];
        public List<PatchouliAppSettings> Saved = [];
        private string? _category;
        public Func<PatchouliAppSettings, string?, CancellationToken, Task<SettingsSaveResult>>? SaveHook;
        public CancellationToken SeenToken;
        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted;

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> updater, string? fieldCategory = null)
        {
            Current = updater(Current);
            IsDirty = true;
            _category = fieldCategory;
            Trace.Add("update:" + fieldCategory);
        }

        public async Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken token = default)
        {
            SeenToken = token;
            PatchouliAppSettings snapshot = Current;
            string? category = _category;
            Trace.Add("save:" + category);
            Saved.Add(snapshot);
            token.ThrowIfCancellationRequested();
            SettingsSaveResult result =
                SaveHook is null ? SettingsSaveResult.Success : await SaveHook(snapshot, category, token);
            if (result.IsSuccess)
            {
                Disk = snapshot;
                IsDirty = !ReferenceEquals(Current, snapshot);
                SettingsCommitted?.Invoke(this,
                    new AppSettingsCommittedEventArgs(snapshot, [category ?? "Runtime"],
                        new Dictionary<string, long> { [category ?? "Runtime"] = 1 }, 1));
            }

            return result;
        }

        public Task<SettingsSaveResult> FlushAsync(CancellationToken token = default)
        {
            return SaveImmediatelyAsync(token);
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
