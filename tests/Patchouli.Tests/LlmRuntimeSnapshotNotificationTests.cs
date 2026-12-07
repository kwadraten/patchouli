using FluentAssertions;
using Patchouli.Host.Composition;
using Patchouli.Host.Settings;
using Patchouli.Llm;
using Patchouli.UI;

namespace Patchouli.Tests;

/// <summary>
/// Row-5 boundary evidence: a credential-only change reaches the Host composition through the typed
/// settings-store notification, exactly once per observation, with a fresh value-equal snapshot, and
/// stops when the observed store is replaced or the host shuts down.
/// </summary>
public sealed class LlmRuntimeSnapshotNotificationTests
{
    [Fact]
    public async Task Observed_store_refreshes_the_host_snapshot_once_and_detaches_on_swap_and_shutdown()
    {
        using TemporaryAppSettingsFile first = new();
        using TemporaryAppSettingsFile second = new();
        string root = Path.GetDirectoryName(first.Path)!;
        string database = first.CreateDatabasePath("runtime");
        PatchouliAppSettings loaded = PatchouliAppSettings.Load(first.Path);
        HostServices services = await HostServices.CreateAsync(database, loaded with
        {
            Runtime = loaded.Runtime with { RuntimeDatabasePath = database }
        }, first.Path, appPaths: new TestAppPaths(root));
        await using AppSettingsPresentationOwner firstOwner = NewOwner(first.Path, loaded);
        await using AppSettingsPresentationOwner secondOwner = NewOwner(second.Path);
        try
        {
            CountingStore firstStore = new(firstOwner);
            services.ObserveSettingsStore(firstStore);
            firstStore.RuntimeHandlers.Should().Be(1, "the host observes the store exactly once");

            LlmAppSettings before = services.LlmSettings;
            firstOwner.NotifyLlmCredentialsChanged();

            services.LlmSettings.Should().NotBeSameAs(before,
                "cached clients re-resolve credentials when the snapshot instance changes");
            services.LlmSettings.Should().Be(before, "a credential change rewrites no LLM configuration");
            firstOwner.IsDirty.Should().BeFalse("credentials live outside the settings file");

            services.ObserveSettingsStore(firstStore);
            firstStore.RuntimeHandlers.Should().Be(1, "re-observing the same store must not double-deliver");
            LlmAppSettings afterFirstChange = services.LlmSettings;
            firstOwner.NotifyLlmCredentialsChanged();
            services.LlmSettings.Should().NotBeSameAs(afterFirstChange);

            CountingStore secondStore = new(secondOwner);
            services.ObserveSettingsStore(secondStore);
            firstStore.RuntimeHandlers.Should().Be(0, "the replaced store is unsubscribed");
            secondStore.RuntimeHandlers.Should().Be(1);

            LlmAppSettings detached = services.LlmSettings;
            firstOwner.NotifyLlmCredentialsChanged();
            services.LlmSettings.Should().BeSameAs(detached, "a replaced store can no longer reach the host");
            secondOwner.NotifyLlmCredentialsChanged();
            services.LlmSettings.Should().NotBeSameAs(detached);
            services.LlmSettings.Should().BeEquivalentTo(detached,
                "the same settings values survive a different store's credential notification");

            await services.ShutdownAsync();
            secondStore.RuntimeHandlers.Should().Be(0, "shutdown releases the store subscription");
            LlmAppSettings stopped = services.LlmSettings;
            secondOwner.NotifyLlmCredentialsChanged();
            services.LlmSettings.Should().BeSameAs(stopped);
        }
        finally
        {
            await services.ShutdownAsync();
        }
    }

    private static AppSettingsPresentationOwner NewOwner(string settingsPath,
        PatchouliAppSettings? initialPresented = null)
    {
        PatchouliAppSettings loaded = PatchouliAppSettings.Load(settingsPath);
        return new AppSettingsPresentationOwner(
            new AppSettingsStore(settingsPath, loaded, TimeSpan.FromDays(1)),
            () => PatchouliAppSettings.Load(settingsPath), initialPresented: initialPresented);
    }

    /// <summary>Forwards the real owner while counting how many consumers are attached to the typed notification.</summary>
    private sealed class CountingStore(IAppSettingsStore inner) : IAppSettingsStore
    {
        private int _runtimeHandlers;

        public int RuntimeHandlers => Volatile.Read(ref _runtimeHandlers);

        public PatchouliAppSettings Current => inner.Current;
        public bool IsDirty => inner.IsDirty;

        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted
        {
            add => inner.SettingsCommitted += value;
            remove => inner.SettingsCommitted -= value;
        }

        public event EventHandler<LlmRuntimeSnapshotChangedEventArgs>? LlmRuntimeSnapshotChanged
        {
            add
            {
                Interlocked.Increment(ref _runtimeHandlers);
                inner.LlmRuntimeSnapshotChanged += value;
            }
            remove
            {
                Interlocked.Decrement(ref _runtimeHandlers);
                inner.LlmRuntimeSnapshotChanged -= value;
            }
        }

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> updater, string? fieldCategory = null)
        {
            inner.Update(updater, fieldCategory);
        }

        public Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken cancellationToken = default)
        {
            return inner.SaveImmediatelyAsync(cancellationToken);
        }

        public Task<SettingsSaveResult> SaveCategoriesImmediatelyAsync(IReadOnlySet<string>? categories,
            CancellationToken cancellationToken = default)
        {
            return inner.SaveCategoriesImmediatelyAsync(categories, cancellationToken);
        }

        public Task<SettingsSaveResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            return inner.FlushAsync(cancellationToken);
        }

        public Task<SettingsSaveResult> UpdateSyncBindingAsync(SyncAppSettings settings,
            DeviceRootBindingAppSettings binding, CancellationToken cancellationToken = default)
        {
            return inner.UpdateSyncBindingAsync(settings, binding, cancellationToken);
        }

        public Task<SettingsSaveResult> UpdateSyncBindingAndMetadataLookupAsync(SyncAppSettings settings,
            DeviceRootBindingAppSettings binding, MetadataLookupAppSettings materializedMetadataLookup,
            CancellationToken cancellationToken = default)
        {
            return inner.UpdateSyncBindingAndMetadataLookupAsync(settings, binding, materializedMetadataLookup,
                cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            return inner.DisposeAsync();
        }
    }
}
