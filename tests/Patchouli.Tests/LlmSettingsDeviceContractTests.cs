using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Credentials;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Settings;
using Patchouli.Llm;
using Patchouli.UI;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

public sealed class LlmSettingsDeviceContractTests
{
    [Fact]
    public async Task Page_constructs_without_MainWindow_reads_presented_and_saves_through_authoritative_owner()
    {
        FakeStore store = new();
        PatchouliAppSettings shown = store.Current with { Llm = store.Current.Llm with { ChatModel = "shown-model" } };
        store.Update(current => current with { Ui = current.Ui with { PaletteId = "device-palette" } }, "Ui");
        AppSettingsPresentationOwner owner = new(store, initialPresented: shown);
        Credentials credentials = new();
        credentials.Values["openai"] = "existing-secret";
        LlmSettingsViewModel page = new(owner, new Catalog(),
            () => Task.FromResult<ICredentialStore>(credentials));
        page.ChatModel.Should().Be("shown-model");
        await page.LoadAsync();
        page.ChatModel = "saved-model";
        await page.SaveAsync();
        store.Saves.Should().Be(1);
        store.Current.Llm.ChatModel.Should().Be("saved-model");
        store.Current.Ui.PaletteId.Should().Be("device-palette");
        ((IDeviceAppSettingsOwner)owner).PresentedSettings.Llm.ChatModel.Should().Be("saved-model");
        page.IsDirty.Should().BeFalse();
        await page.LoadAsync();
        page.ChatModel.Should().Be("saved-model");
        JsonSerializer.Serialize(((IDeviceAppSettingsOwner)owner).DeviceSettings).Should()
            .NotContain("existing-secret");
    }

    [Fact]
    public async Task Generation_losing_credential_save_does_not_notify_or_save_configuration()
    {
        FakeStore store = new();
        int notifications = 0;
        AppSettingsPresentationOwner owner = new(store);
        owner.LlmRuntimeSnapshotChanged += (_, _) => notifications++;
        Credentials credentials = new();
        credentials.Values["openai"] = "old-secret";
        System.Runtime.CompilerServices.StrongBox<int> generation = new(5);
        LlmSettingsViewModel page = new(owner, new Catalog(),
            () => Task.FromResult<ICredentialStore>(credentials), () => generation.Value);
        await page.LoadAsync();
        credentials.PauseSave = true;
        page.Providers.Single().ApiKeyInput = "new-secret";
        page.ChatModel = "must-not-save";
        Task saving = page.SaveAsync();
        await credentials.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        generation.Value++;
        credentials.SaveRelease.TrySetResult();
        await saving;
        store.Saves.Should().Be(0);
        store.Current.Llm.ChatModel.Should().NotBe("must-not-save");
        notifications.Should().Be(0);
        credentials.Values["openai"].Should().Be("new-secret",
            "the completed id-based credential write is not rolled back by the UI generation guard");
        page.Providers.Single().HasPendingApiKey.Should().BeTrue();
    }

    [Fact]
    public async Task Generation_losing_readiness_refresh_does_not_apply_credentials_or_stale_readiness()
    {
        FakeStore store = new();
        AppSettingsPresentationOwner owner = new(store);
        Credentials credentials = new() { PauseList = true };
        credentials.Values["openai"] = "stored-secret";
        System.Runtime.CompilerServices.StrongBox<int> generation = new(8);
        LlmSettingsViewModel page = new(owner, new Catalog(),
            () => Task.FromResult<ICredentialStore>(credentials), () => generation.Value);
        Task loading = page.LoadAsync();
        await credentials.ListEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        generation.Value++;
        credentials.ListRelease.TrySetResult();
        await loading;
        page.Providers.Single().HasCredential.Should().BeFalse();
        page.Providers.Single().ApiKeyInput.Should().BeEmpty();
        store.Saves.Should().Be(0);
    }

    [Fact]
    public void Owner_configuration_policies_are_exact_projections_of_existing_Llm_policies()
    {
        FakeStore store = new();
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(store);
        DeviceLlmSettings draft = owner.DeviceSettings.Llm with
        {
            ChatProviderId = " OPENAI ", ChatModel = " trimmed ", OcrConcurrency = 999
        };
        LlmAppSettings raw = JsonSerializer.SerializeToElement(draft).Deserialize<LlmAppSettings>()!;
        JsonSerializer.Serialize(owner.NormalizeLlm(draft)).Should().Be(
            JsonSerializer.Serialize(
                JsonSerializer.SerializeToElement(raw.Normalize()).Deserialize<DeviceLlmSettings>()));
        foreach (DeviceLlmProvider provider in HostServices.DeviceLlmCatalog.Providers)
        {
            DeviceLlmProviderSettings actual = owner.DefaultLlmProvider(provider);
            LlmProviderAppSettings expected =
                LlmProviderAppSettings.FromCatalog(LlmProviderCatalog.Find(provider.ProviderId)!);
            JsonSerializer.Serialize(actual).Should().Be(JsonSerializer.Serialize(JsonSerializer
                .SerializeToElement(expected).Deserialize<DeviceLlmProviderSettings>()));
            owner.IsLlmProviderImplicitlyEmpty(actual).Should().Be(expected.IsImplicitlyEmpty());
            DeviceLlmProviderReadiness readiness = owner.EvaluateLlmProvider(provider, actual, false);
            readiness.Diagnostic.Should().Be(LlmProviderReadiness
                .Evaluate(LlmProviderCatalog.Find(provider.ProviderId)!, expected, false).Diagnostic);
        }

        owner.LlmValidationBounds.Should().Be(new DeviceLlmValidationBounds(
            TranslationAppSettings.MinRequestIntervalSeconds,
            TranslationAppSettings.MaxRequestIntervalSeconds, TranslationAppSettings.MinRequestTimeoutSeconds,
            TranslationAppSettings.MaxRequestTimeoutSeconds));
    }

    private sealed class Catalog : IDeviceLlmCatalog
    {
        public string SettingsSectionName => "Llm";

        public IReadOnlyList<DeviceLlmProvider> Providers { get; } =
        [
            new("openai", "OpenAI", "openai-chat", "https://api.openai.com", false, false, false, false, true)
        ];

        public DeviceLlmProvider? Find(string? id)
        {
            return Providers.FirstOrDefault(provider =>
                string.Equals(provider.ProviderId, id?.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        public DeviceLlmProvider Describe(string id, string name)
        {
            return Find(id) ?? new DeviceLlmProvider(id, name, "", "", false, false, false, true, false);
        }

        public int CatalogOrder(string? id)
        {
            return Find(id) is null ? int.MaxValue : 0;
        }

        public IReadOnlyList<string> GetModelIds(string id)
        {
            return ["gpt-4o-mini"];
        }

        public Task RefreshModelsInBackgroundAsync(string cacheDirectory)
        {
            throw new InvalidOperationException("Settings tests must not refresh the model cache.");
        }
    }

    private sealed class FakeStore : IAppSettingsStore
    {
        public PatchouliAppSettings Current { get; private set; } = PatchouliAppSettings.Default() with
        {
            Llm = LlmAppSettings.Default() with
            {
                Providers =
                [
                    new LlmProviderAppSettings("openai", "OpenAI", Model: "gpt-4o-mini") { IsAdded = true }
                ]
            }
        };

        public int Saves { get; private set; }
        public bool IsDirty { get; private set; }

        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted
        {
            add { }
            remove { }
        }

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> update, string? category = null)
        {
            Current = update(Current);
            IsDirty = true;
        }

        public Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken token = default)
        {
            Saves++;
            IsDirty = false;
            return Task.FromResult(SettingsSaveResult.Success);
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

    private sealed class Credentials : ICredentialStore
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool PauseSave { get; set; }
        public bool PauseList { get; init; }
        public TaskCompletionSource SaveEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SaveRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ListEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ListRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static ProviderCredentialMetadata Metadata(string id)
        {
            return new ProviderCredentialMetadata(CredentialId.New(), id, id, "active", DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
        }

        public async Task<Result<ProviderCredentialMetadata>> SaveAsync(string id, string name, string secret,
            CancellationToken token = default)
        {
            if (PauseSave)
            {
                SaveEntered.TrySetResult();
                await SaveRelease.Task.WaitAsync(token);
            }

            Values[id] = secret;
            return Result<ProviderCredentialMetadata>.Success(Metadata(id));
        }

        public Task<Result<string>> GetActiveSecretForProviderAsync(string id, CancellationToken token = default)
        {
            return Task.FromResult(Values.TryGetValue(id, out string? value)
                ? Result<string>.Success(value)
                : Result<string>.Failure("not_found", "No credential."));
        }

        public Task<Result> RemoveAsync(string id, CancellationToken token = default)
        {
            Values.Remove(id);
            return Task.FromResult(Result.Success());
        }

        public async Task<Result<IReadOnlyList<ProviderCredentialMetadata>>> ListAsync(
            CancellationToken token = default)
        {
            if (PauseList)
            {
                ListEntered.TrySetResult();
                await ListRelease.Task.WaitAsync(token);
            }

            return Result<IReadOnlyList<ProviderCredentialMetadata>>.Success(Values.Keys.Select(Metadata).ToArray());
        }
    }
}
