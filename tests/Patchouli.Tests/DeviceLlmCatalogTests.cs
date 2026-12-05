using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Host.Composition;
using Patchouli.Llm;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

public sealed class DeviceLlmCatalogTests
{
    [Fact]
    public void Device_catalog_preserves_every_provider_field_order_fallback_and_model_list()
    {
        IDeviceLlmCatalog catalog = HostServices.DeviceLlmCatalog;
        catalog.SettingsSectionName.Should().Be(LlmProviderCatalog.SectionName);
        catalog.Providers.Select(provider => provider.ProviderId).Should()
            .Equal(LlmProviderCatalog.All.Select(provider => provider.ProviderId));
        foreach (LlmProviderCatalogEntry original in LlmProviderCatalog.All.Concat(LlmProviderCatalog.FallbackAll))
        {
            DeviceLlmProvider actual = catalog.Find(original.ProviderId)!;
            actual.Should().BeEquivalentTo(new DeviceLlmProvider(original.ProviderId, original.DisplayName,
                original.Protocol,
                original.DefaultBaseUrl, original.RequiresSubscription, original.RequiresDeployment, original.IsAzure,
                original.RequiresBaseUrl, original.IsSupportedProtocol));
            catalog.CatalogOrder(original.ProviderId).Should().Be(LlmProviderCatalog.CatalogOrder(original.ProviderId));
            catalog.GetModelIds(original.ProviderId).Should()
                .Equal(LlmModelCatalog.Shared.GetModelIds(original.ProviderId));
        }

        catalog.Find("not-in-the-catalog").Should().BeNull();
        DeviceLlmProvider unknown = catalog.Describe("unknown", "Custom label");
        unknown.DisplayName.Should().Be("Custom label");
        unknown.Protocol.Should().BeEmpty();
        unknown.RequiresBaseUrl.Should().BeTrue();
        unknown.IsSupportedProtocol.Should().BeFalse();
    }

    [Fact]
    public async Task Catalog_port_is_injectable_without_opening_a_Library_or_reading_credentials()
    {
        using TemporaryAppSettingsFile settings = new();
        await using MainWindowViewModel main = new(settingsPath: settings.Path);
        FakeCatalog catalog = new();
        LlmSettingsViewModel section = new(main,
            () => throw new InvalidOperationException("Catalog construction must not read credentials"), catalog);
        section.ChatModelOptions.Should().Contain("contract-model");
        section.OcrModelOptions.Should().Contain("contract-model");
        section.AvailableProviderOptions.Should().Contain(option => option.ProviderId == "openai");
        catalog.ModelReads.Should().BeGreaterThan(0);
        typeof(MainWindowViewModel).GetField("_services", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(main).Should().BeNull();
    }

    [Fact]
    public void Provider_row_constructs_from_contract_data_only_and_contract_has_no_secret_path_or_write_surface()
    {
        FakeCatalog catalog = new();
        LlmProviderSettingsRowViewModel row = new(catalog.Find("openai")!, _ => { }, _ => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask);
        row.ProviderId.Should().Be("openai");
        row.DisplayName.Should().Be("Contract provider");
        row.DefaultBaseUrl.Should().Be("https://example.test");
        typeof(IDeviceLlmCatalog).GetMethods().Select(method => method.Name).Should().NotContain(name =>
            name.StartsWith("Save") || name.StartsWith("Set") || name.StartsWith("Write"));
        typeof(DeviceLlmProvider).GetProperties().Select(property => property.Name).Should().NotContain(name =>
            name.Contains("Secret") || name.Contains("ApiKey") || name.Contains("Path") || name.Contains("Handle"));
        JsonSerializer.Serialize(catalog.Providers).Should().NotContain("credential").And.NotContain("apiKey");
        typeof(IDeviceLlmCatalog).Assembly.GetReferencedAssemblies()
            .Where(assembly => assembly.Name!.StartsWith("Patchouli.")).Select(assembly => assembly.Name).Should()
            .Equal("Patchouli.Core");
    }

    private sealed class FakeCatalog : IDeviceLlmCatalog
    {
        public int ModelReads { get; private set; }
        public string SettingsSectionName => "Llm";

        public IReadOnlyList<DeviceLlmProvider> Providers { get; } =
        [
            new("openai", "Contract provider", "openai-chat", "https://example.test", false, false, false, false, true)
        ];

        public DeviceLlmProvider? Find(string? id)
        {
            return Providers.FirstOrDefault(provider =>
                string.Equals(provider.ProviderId, id, StringComparison.OrdinalIgnoreCase));
        }

        public DeviceLlmProvider Describe(string id, string name)
        {
            return Find(id) ?? new DeviceLlmProvider(id, name, "", "", false, false, false, true, false);
        }

        public int CatalogOrder(string? id)
        {
            return id == "openai" ? 0 : int.MaxValue;
        }

        public IReadOnlyList<string> GetModelIds(string id)
        {
            ModelReads++;
            return ["contract-model"];
        }

        public Task RefreshModelsInBackgroundAsync(string cacheDirectory)
        {
            throw new InvalidOperationException("Settings construction must not refresh the model cache.");
        }
    }
}
