using FluentAssertions;
using Patchouli.Core.Results;
using Patchouli.UI.Device;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;

namespace Patchouli.Tests;

public sealed class DeviceToolingContractTests
{
    [Fact]
    public void Library_contract_assembly_does_not_reach_device_tooling()
    {
        typeof(UseCases.ILibraryUseCases).Assembly.GetReferencedAssemblies()
            .Should().NotContain(reference => reference.Name == "Patchouli.UI.Shared");
        typeof(IDevicePluginStore).IsAssignableFrom(typeof(UseCases.ILibraryUseCases)).Should().BeFalse();
    }

    [Fact]
    public async Task Plugin_store_constructs_and_loads_against_only_a_device_contract_and_dialogs()
    {
        Store contract = new();
        PluginStoreViewModel view = new(contract, new Dialogs());
        using CancellationTokenSource cancellation = new();
        await view.LoadAsync(cancellation.Token);
        contract.Token.Should().Be(cancellation.Token);
        contract.Force.Should().BeFalse();
        view.Plugins.Should().ContainSingle();
        view.Plugins[0].Name.Should().Be("Plugin");
        view.Plugins[0].MetaText.Should().Be("来源：https://example.test/plugin · 宿主调用：find、fetch · 书库权限：无");
        view.Plugins[0].InstallText.Should().Be("更新");
        view.Plugins[0].StatusText.Should().Be("1.0.0 · 已启用 · 有可用更新");
        view.Extensions.Should().ContainSingle();
        view.Extensions[0].Name.Should().Be("Extension");
        view.CatalogStatus.Should().Contain("已验证缓存");
        view.Status.Should().Be("warning verbatim");
        typeof(PluginStoreViewModel).GetConstructors().Should().Contain(ctor =>
            ctor.GetParameters().Select(parameter => parameter.ParameterType)
                .SequenceEqual(new[] { typeof(IDevicePluginStore), typeof(IDialogService) }));
    }

    [Fact]
    public async Task Plugin_store_contract_failure_keeps_exact_error_text()
    {
        Store contract = new() { Failure = "原样错误：cannot open device catalog" };
        PluginStoreViewModel view = new(contract, new Dialogs());
        await view.LoadAsync();
        view.LastError.Should().Be(contract.Failure);
        view.Status.Should().Be("插件目录不可用：" + contract.Failure);
    }

    private sealed class Dialogs : IDialogService
    {
        public Task ShowDialogAsync(object viewModel)
        {
            return Task.CompletedTask;
        }

        public Task<TResult?> ShowDialogAsync<TResult>(object viewModel)
        {
            return Task.FromResult(default(TResult?));
        }
    }

    private sealed class Store : IDevicePluginStore
    {
        public string? Failure { get; init; }
        public CancellationToken Token { get; private set; }
        public bool Force { get; private set; }

        public Task<Result<DevicePluginStoreSnapshot>> RefreshAsync(bool force,
            CancellationToken cancellationToken = default)
        {
            Force = force;
            Token = cancellationToken;
            return Task.FromResult(Failure is not null
                ? Result<DevicePluginStoreSnapshot>.Failure("unavailable", Failure)
                : Result<DevicePluginStoreSnapshot>.Success(new DevicePluginStoreSnapshot(
                    [
                        new DevicePluginStoreItem(
                            new DevicePluginCard("demo", "Plugin", "Description", "2.0.0", "MIT",
                                "https://example.test/plugin", "revision", ["find", "fetch"]),
                            "1.0.0", true, true, ["1.0.0"], null, true)
                    ],
                    [
                        new DeviceExtensionStoreItem(
                            new DeviceExtensionCard("extension", "Extension", "Description", "1.0.0", "Metadata", "1",
                                "https://example.test/extension", "revision"), null, false)
                    ],
                    DateTimeOffset.UnixEpoch, true, "warning verbatim")));
        }

        public Task<Result> InstallAsync(string id, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> ActivateAsync(string id, string version, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> InstallExtensionAsync(string id, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> SetEnabledAsync(string id, bool enabled, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> UninstallAsync(string id, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }

        public bool IsMounted(string id)
        {
            throw new NotSupportedException();
        }
    }
}
