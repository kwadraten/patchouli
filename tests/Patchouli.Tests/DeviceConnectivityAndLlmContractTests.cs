using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Host.Composition;
using Patchouli.Host.Network;
using Patchouli.Mcp;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

public sealed class DeviceConnectivityAndLlmContractTests
{
    [Fact]
    public async Task Network_probe_uses_the_live_proxy_settings_and_returns_a_classified_result()
    {
        using TemporaryAppSettingsFile profile = new();
        HostServices host = await HostServices.CreateAsync(profile.CreateDatabasePath("device-proxy"),
            settingsPath: profile.Path);
        try
        {
            IDeviceNetworkProxy proxy = host;
            proxy.ApplySettings(new NetworkAppSettings(NetworkProxyModes.Manual, "ftp://proxy.example.invalid",
                "proxy-user", false, []));

            DeviceNetworkConnectionResult invalid = await proxy.TestConnectionAsync();
            invalid.Should().Be(new DeviceNetworkConnectionResult(DeviceNetworkConnectionKind.InvalidConfiguration,
                null));

            DeviceNetworkConnectionResult auth = HostServices.ProjectDeviceNetworkConnectionResult(
                new NetworkConnectionTestResult(false, NetworkConnectionTestKinds.Authentication, "proxy-user", 407));
            auth.Should().Be(new DeviceNetworkConnectionResult(DeviceNetworkConnectionKind.Authentication, 407));
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [Fact]
    public async Task Subscription_uses_the_supplied_store_and_returns_an_owned_subscription_transport()
    {
        using TemporaryAppSettingsFile profile = new();
        ConcurrentQueue<Task> subscriptionDisposals = new();
        HostServices host = await HostServices.CreateAsync(profile.CreateDatabasePath("device-subscription"),
            settingsPath: profile.Path,
            infrastructure: new HostInfrastructureOptions
            {
                HttpHandlerFactory = purpose =>
                {
                    TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (purpose == HostHttpPurpose.Subscription)
                    {
                        subscriptionDisposals.Enqueue(disposed.Task);
                    }

                    return new TrackingHandler(disposed);
                }
            });
        try
        {
            IDeviceLlmConnectivity connectivity = host;
            int previousHandlers = subscriptionDisposals.Count;
            (IDeviceLlmSubscription subscription, IDisposable transport) =
                connectivity.OpenSubscription(new EmptyCredentialStore());
            Task disposed;
            using (transport)
            {
                subscriptionDisposals.Should().HaveCount(previousHandlers + 1);
                disposed = subscriptionDisposals.Last();
                (await subscription.GetAccountAsync("openai-subscription")).Should().BeNull();
                disposed.IsCompleted.Should().BeFalse();
            }

            disposed.IsCompletedSuccessfully.Should().BeTrue();
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [Fact]
    public async Task Mcp_preview_preserves_settings_exposure_rendering_and_failure_details()
    {
        using TemporaryAppSettingsFile profile = new();
        HostServices host = await HostServices.CreateAsync(profile.CreateDatabasePath("device-mcp"),
            settingsPath: profile.Path);
        try
        {
            IDeviceMcpPreview preview = host;
            (await host.Library.CreateLibraryAsync("Device preview contract")).IsSuccess.Should().BeTrue();
            McpServerSettings current = (await preview.GetSettingsAsync()).Value;
            Result<McpServerSettings> saved = await host.McpSettings.SaveDraftSettingsAsync(
                current with { ExposeLibraryTags = false, ExposeLibraryCollections = true }, current.Revision);
            saved.IsSuccess.Should().BeTrue();
            McpServerSettings settings = (await preview.GetSettingsAsync()).Value;
            settings.Should().BeEquivalentTo(saved.Value);

            Result<McpLibraryProjection> projection = await host.Mcp.GetLibraryProjectionAsync(false, true);
            Result<string> yaml = await preview.GetLibraryYamlAsync(settings.ExposeLibraryTags,
                settings.ExposeLibraryCollections);
            yaml.IsSuccess.Should().BeTrue();
            yaml.Value.Should().Be(McpYamlCodec.Encode(projection.Value));

            const string query = "device-preview-contract";
            Result<McpSearchLibraryResponse> search =
                await host.Mcp.SearchLibraryAsync(new McpSearchLibraryRequest(query));
            Result<string> json = await preview.SearchLibraryJsonAsync(query);
            json.IsSuccess.Should().BeTrue();
            json.Value.Should()
                .Be(JsonSerializer.Serialize(search.Value, new JsonSerializerOptions { WriteIndented = true }));

            Result<string> invalid = await preview.SearchLibraryJsonAsync("");
            invalid.IsFailure.Should().BeTrue();
            invalid.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
            invalid.ErrorMessage.Should().Be("Search query is required.");
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    private sealed class TrackingHandler(TaskCompletionSource disposed) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                disposed.TrySetResult();
            }

            base.Dispose(disposing);
        }
    }
}
