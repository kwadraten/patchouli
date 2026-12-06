using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Files;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Watching;
using Patchouli.Mcp;
using Patchouli.Tests.Architecture;
using Patchouli.UI;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

public sealed class DevicePluginViewsContractTests
{
    [Fact]
    public void Shared_contracts_depend_only_on_core_within_patchouli()
    {
        typeof(IDeviceLibrarySearchRoots).Assembly.Should().BeSameAs(typeof(IDevicePluginViews).Assembly);
        typeof(IDevicePluginViews).Assembly.GetReferencedAssemblies()
            .Where(assembly => assembly.Name!.StartsWith("Patchouli.", StringComparison.Ordinal))
            .Select(assembly => assembly.Name).Should().Equal("Patchouli.Core");
    }

    [Fact]
    public void Migrated_ui_types_keep_only_the_restricted_dependencies_required_by_legacy_signatures()
    {
        string session = typeof(PluginViewSession).FullName!;
        string tab = typeof(PluginViewViewModel).FullName!;
        string library = typeof(LibrarySettingsViewModel).FullName!;

        AssemblyDependencyScanner.Scan(typeof(PluginViewSession).Assembly.Location,
                UiBusinessBoundaryTests.RestrictedAssemblies)
            .Where(edge => edge.Owner == session || edge.Owner == tab || edge.Owner == library)
            .Should().BeEquivalentTo(new TypeDependency[]
            {
                new(session, "Patchouli.Mcp", typeof(IMcpPluginApi).FullName!),
                new(session, "Patchouli.Mcp", typeof(McpPluginViewInfo).FullName!),
                new(tab, "Patchouli.Mcp", typeof(McpPluginViewInfo).FullName!)
            });
    }

    [Fact]
    public async Task Plugin_view_adapter_forwards_grants_requests_and_cancellation()
    {
        RecordingPluginApi plugins = new();
        IDevicePluginViews views = HostServices.AdaptDevicePluginViews(plugins);
        using CancellationTokenSource cancellation = new();
        using JsonDocument args = JsonDocument.Parse("""{"count":3}""");

        views.AllowsVerb("demo", "view").Should().BeTrue();
        views.AllowsVerb("other", "view").Should().BeFalse();
        views.AllowsVerb("demo", "send").Should().BeTrue();
        views.AllowsVerb("demo", "find").Should().BeFalse();

        Result<DevicePluginViewContent> fetched = await views.FetchAsync("demo", "ui/test.html", cancellation.Token);
        fetched.Value.Should().Be(new DevicePluginViewContent("text/html", "<p>test</p>"));
        plugins.FetchCall.Should().Be(("demo", "ui/test.html", cancellation.Token));

        Result<DevicePluginViewSendOutcome> sent = await views.SendAsync("demo", "control", "run", args.RootElement,
            "request-1", cancellation.Token);
        sent.Value.Should().Be(new DevicePluginViewSendOutcome("completed", 3));
        plugins.SendCall.Should().Be(("demo", "control", "run", "request-1", cancellation.Token));
    }

    [Fact]
    public void Library_validation_and_rescan_projection_preserve_settings_behavior()
    {
        HostServices.TryValidateDeviceExclusionPatterns(["^cache$"], out string? validError).Should().BeTrue();
        validError.Should().BeNull();
        HostServices.TryValidateDeviceExclusionPatterns(["["], out string? invalidError).Should().BeFalse();
        invalidError.Should().NotBeNullOrWhiteSpace();

        Result<DeviceFileSearchRootRescanSummary> completed = HostServices.ProjectDeviceFileSearchRootRescan(
            Result<FileSearchRootRescanSummary>.Success(new FileSearchRootRescanSummary(9, 4, 3, 2, 1)));
        completed.Value.Should().Be(new DeviceFileSearchRootRescanSummary(4, 3, 2));

        MappingRequiredDetails details = new("file_search_root", "documents", "library", "device", "bind");
        Result<DeviceFileSearchRootRescanSummary> failed = HostServices.ProjectDeviceFileSearchRootRescan(
            Result<FileSearchRootRescanSummary>.Failure(AppErrorCodes.InvalidState, "Scan failed", details: details));
        failed.ErrorCode.Should().Be(AppErrorCodes.InvalidState);
        failed.ErrorMessage.Should().Be("Scan failed");
        failed.Details.Should().BeSameAs(details);
    }

    [Fact]
    public async Task Search_root_scope_adds_lists_reorders_and_deletes_roots()
    {
        using TemporaryAppSettingsFile profile = new();
        string database = profile.CreateDatabasePath("search-roots-contract");
        string root = Path.GetDirectoryName(database)!;
        PatchouliAppSettings settings = PatchouliAppSettings.Load(profile.Path);
        settings = settings with { Sync = settings.Sync with { DeviceId = "search-roots-contract-device" } };
        settings.Save(profile.Path).IsSuccess.Should().BeTrue();
        HostServices host = await HostServices.CreateAsync(database, settings, profile.Path,
            appPaths: new TestAppPaths(root));
        try
        {
            (await host.Library.CreateLibraryAsync("Search roots contract")).IsSuccess.Should().BeTrue();
            IDeviceLibrarySearchRoots searchRoots = host.CreateDeviceLibrarySearchRoots(static () => true);
            searchRoots.IsCurrent.Should().BeTrue();
            host.CreateDeviceLibrarySearchRoots(static () => false).IsCurrent.Should().BeFalse();

            FileSearchRoot first = (await searchRoots.AddAsync(CreateSelectedRoot(root, "first"))).Value;
            FileSearchRoot second = (await searchRoots.AddAsync(CreateSelectedRoot(root, "second"))).Value;
            (await searchRoots.SetOrderAsync([second.RootId, first.RootId])).IsSuccess.Should().BeTrue();
            (await searchRoots.ListAsync()).Value.Select(item => item.RootId).Should()
                .Equal(second.RootId, first.RootId);

            (await searchRoots.DeleteAsync(second.RootId)).IsSuccess.Should().BeTrue();
            (await searchRoots.ListAsync()).Value.Should().ContainSingle().Which.RootId.Should().Be(first.RootId);
        }
        finally
        {
            await host.ShutdownAsync();
            SqliteTestCleanup.ReleasePools(database);
        }
    }

    private static SelectedFileSearchRoot CreateSelectedRoot(string parent, string name)
    {
        string path = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
        return new SelectedFileSearchRoot(path, "test", FileSearchRootAuthorizationKinds.None, null, null,
            DateTimeOffset.UtcNow);
    }

    private sealed class RecordingPluginApi : IMcpPluginApi
    {
        public (string PluginId, string Path, CancellationToken Token) FetchCall { get; private set; }

        public (string PluginId, string Path, string Action, string? RequestId, CancellationToken Token) SendCall
        {
            get;
            private set;
        }

        public IReadOnlyList<McpPluginMountInfo> Mounts => [];

        public McpPluginMountInfo? FindMount(string pluginId)
        {
            return null;
        }

        public bool AllowsVerb(string pluginId, string verb)
        {
            return pluginId == "demo" && verb is "view" or "send";
        }

        public bool IsEndpoint(string pluginId, string relativePath)
        {
            return false;
        }

        public IReadOnlyList<McpPluginViewInfo> Views(string pluginId)
        {
            return [];
        }

        public McpPluginViewInfo? FindView(string pluginId, string viewId)
        {
            return null;
        }

        public Result<McpPluginFetchContent?> TryFetchStatic(string pluginId, string relativePath)
        {
            return Result<McpPluginFetchContent?>.Success(null);
        }

        public Task<Result<McpPluginFindPage>> FindAsync(string pluginId, string relativeScope, string? query,
            int limit, string? cursor, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<McpPluginFetchContent>> FetchAsync(string pluginId, string relativePath,
            CancellationToken cancellationToken = default)
        {
            FetchCall = (pluginId, relativePath, cancellationToken);
            return Task.FromResult(Result<McpPluginFetchContent>.Success(
                new McpPluginFetchContent("text/html", "<p>test</p>")));
        }

        public Task<Result<McpPluginSendOutcome>> SendAsync(string pluginId, string endpointPath, string action,
            JsonElement args, string? requestId, CancellationToken cancellationToken = default)
        {
            SendCall = (pluginId, endpointPath, action, requestId, cancellationToken);
            return Task.FromResult(Result<McpPluginSendOutcome>.Success(
                new McpPluginSendOutcome("completed", args.GetProperty("count").GetInt32())));
        }
    }
}
