using FluentAssertions;
using Patchouli.Cli;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.Conflicts;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Import;
using Patchouli.Host.Lifecycle;
using Patchouli.Infrastructure.Mcp;
using Patchouli.UI;

namespace Patchouli.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CliMcpEnvironmentCollection
{
    public const string Name = "CliMcpEnvironment";
}

[Collection(CliMcpEnvironmentCollection.Name)]
public sealed class BiblatexTwoPhaseAndCliResolverTests
{
    [Fact]
    public async Task Biblatex_preview_and_apply_link_or_create_without_prompts_and_reject_stale_choices()
    {
        BiblatexHelperTestSupport.RequireStagedHelperPath();
        using TemporaryAppSettingsFile configuration = new();
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateMigratedAsync();
        LibrarySessionOpenRequest request = new(database.Path, LibrarySessionOwnership.None,
            PatchouliAppSettings.Load(configuration.Path), configuration.Path);
        await using LibraryDeviceRuntime runtime = new(request);
        LibrarySession session = (LibrarySession)await runtime.OpenAsync(request);
        HostServices services = session.Services;
        (await services.Library.CreateLibraryAsync("BibLaTeX two-phase import")).IsSuccess.Should().BeTrue();
        LibraryImportOrchestrator orchestrator = new(services);
        string filePath = Path.ChangeExtension(configuration.Path, ".bib");
        await File.WriteAllTextAsync(filePath, "@book{broken,");
        (await orchestrator.PreviewBiblatexImportAsync(filePath)).ErrorCode.Should()
            .Be(AppErrorCodes.BiblatexParseFailed);

        await File.WriteAllTextAsync(filePath, """
                                               @book{seed,title={Original title},author={Doe, Jane},year={2024},publisher={Press}}
                                               """);

        Result<BiblatexFileImportPlan> seedPreview = await orchestrator.PreviewBiblatexImportAsync(filePath);
        seedPreview.IsSuccess.Should().BeTrue(seedPreview.ErrorMessage);
        seedPreview.Value.Batch.HasCandidates.Should().BeFalse();
        Result<BiblatexImportApplyResult> seeded = await orchestrator.ApplyBiblatexImportPlanAsync(
            seedPreview.Value, new Dictionary<string, string>());
        seeded.IsSuccess.Should().BeTrue(seeded.ErrorMessage);
        ItemId target = ItemId.Parse(seeded.Value.CreatedItemIds.Single());

        await File.WriteAllTextAsync(filePath, """
                                               @book{link,title={Updated title},author={Doe, Jane},year={2024},publisher={Press}}
                                               @book{copy,title={Separate copy},author={Doe, Jane},year={2024},publisher={Press}}
                                               """);
        Result<BiblatexFileImportPlan> preview = await orchestrator.PreviewBiblatexImportAsync(filePath);
        preview.IsSuccess.Should().BeTrue(preview.ErrorMessage);
        BiblatexFileImportPlan plan = preview.Value;
        plan.SourceFileName.Should().Be(Path.GetFileName(filePath));
        (plan.Batch.LinkConflictDescriptor?.ConflictCode).Should().Be(ConflictCode.BiblatexBatchLinkCandidates);
        plan.Batch.Groups.Select(group => group.Source.SourceEntryKey).Should().BeEquivalentTo("link", "copy");
        BiblatexSourceMatchGroup linkedGroup = plan.Batch.Groups.Single(group => group.Source.SourceEntryKey == "link");
        linkedGroup.Source.Title.Should().Be("Updated title");
        linkedGroup.Candidates.Select(candidate => candidate.ItemId).Should().Equal(target.ToString());

        Result<BiblatexImportApplyResult> invalid = await orchestrator.ApplyBiblatexImportPlanAsync(plan,
            new Dictionary<string, string> { ["link"] = ItemId.New().ToString(), ["copy"] = "new" });
        invalid.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        (await services.Items.GetItemAsync(target)).Value.Title.Should().Be("Original title");
        (await services.Items.ListItemsAsync(new ListItemsRequest())).Value.Items.Should().ContainSingle();

        Dictionary<string, string> decisions = new() { ["link"] = target.ToString(), ["copy"] = "new" };
        File.Delete(filePath);
        Result<BiblatexImportApplyResult> applied = await orchestrator.ApplyBiblatexImportPlanAsync(plan, decisions);
        applied.IsSuccess.Should().BeTrue(applied.ErrorMessage);
        applied.Value.UpdatedItemIds.Should().Equal(target.ToString());
        (await services.Items.GetItemAsync(target)).Value.Title.Should().Be("Updated title");
        ItemId created = ItemId.Parse(applied.Value.CreatedItemIds.Single());
        (await services.Items.GetItemAsync(created)).Value.Title.Should().Be("Separate copy");

        (await services.Items.DeleteItemAsync(target)).IsSuccess.Should().BeTrue();
        Result<BiblatexImportApplyResult> stale = await orchestrator.ApplyBiblatexImportPlanAsync(plan, decisions);
        stale.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        (await services.Items.ListItemsAsync(new ListItemsRequest())).Value.Items.Should().ContainSingle();
    }

    [Fact]
    public async Task Biblatex_preview_rejects_missing_oversized_and_invalid_utf8_files()
    {
        using TemporaryAppSettingsFile configuration = new();
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateMigratedAsync();
        LibrarySessionOpenRequest request = new(database.Path, LibrarySessionOwnership.None,
            PatchouliAppSettings.Load(configuration.Path), configuration.Path);
        await using LibraryDeviceRuntime runtime = new(request);
        LibrarySession session = (LibrarySession)await runtime.OpenAsync(request);
        LibraryImportOrchestrator orchestrator = new(session.Services);
        string filePath = Path.ChangeExtension(configuration.Path, ".bib");

        (await orchestrator.PreviewBiblatexImportAsync(filePath)).ErrorCode.Should().Be(AppErrorCodes.NotFound);

        await File.WriteAllBytesAsync(filePath, new byte[] { 0xFF, 0xFE, 0xFD });
        (await orchestrator.PreviewBiblatexImportAsync(filePath)).ErrorCode.Should().Be(
            AppErrorCodes.BiblatexEncodingError);

        using (FileStream file = File.OpenWrite(filePath))
        {
            file.SetLength(4L * 1024 * 1024 + 1);
        }

        (await orchestrator.PreviewBiblatexImportAsync(filePath)).ErrorCode.Should().Be(
            AppErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task Cli_resolves_and_connects_to_the_remote_library_mcp_host_without_a_local_database()
    {
        const string endpointVariable = "PATCHOULI_MCP_ENDPOINT";
        const string urlVariable = "PATCHOULI_MCP_URL";
        const string tokenVariable = "PATCHOULI_MCP_TOKEN";
        const string mcpToken = "cli-mcp-test-token";
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        using TemporaryAppSettingsFile configuration = new();
        string missingDatabase = configuration.CreateDatabasePath("cli-unused");
        LibrarySessionOpenRequest request = new(missingDatabase, LibrarySessionOwnership.None,
            PatchouliAppSettings.Load(configuration.Path), configuration.Path);
        await using LibraryDeviceRuntime runtime = new(request, peer.Transport);
        await runtime.OpenRemoteAsync(new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token));
        await runtime.Mcp.StartAsync(McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow) with
        {
            Port = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort(),
            AuthRequired = true,
            Token = mcpToken,
            DomainPermissions = [new McpDomainPermission("items", "find", true)],
            ToolOverrides = [new McpToolOverride("patchouli.find", true)]
        });
        runtime.Mcp.IsRunning.Should().BeTrue();

        string? originalEndpoint = Environment.GetEnvironmentVariable(endpointVariable);
        string? originalUrl = Environment.GetEnvironmentVariable(urlVariable);
        string? originalToken = Environment.GetEnvironmentVariable(tokenVariable);
        try
        {
            Environment.SetEnvironmentVariable(endpointVariable, runtime.Mcp.Endpoint);
            Environment.SetEnvironmentVariable(urlVariable, "http://localhost:1/mcp");
            Environment.SetEnvironmentVariable(tokenVariable, mcpToken);

            (string endpoint, string? token) = await RuntimeHostResolver.DiscoverOrLaunchAsync(missingDatabase, null);
            endpoint.Should().Be(runtime.Mcp.Endpoint);
            token.Should().Be(mcpToken);
            (await RuntimeHostResolver.DiscoverOrLaunchAsync(missingDatabase, "argument-token"))
                .Token.Should().Be("argument-token");

            Environment.SetEnvironmentVariable(endpointVariable, null);
            Environment.SetEnvironmentVariable(urlVariable, runtime.Mcp.Endpoint);
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
            using McpHttpClient client = await RuntimeHostResolver.ConnectAsync(missingDatabase, null, deadline.Token);
            CliToolResponse response = await client.CallToolAsync("patchouli.find",
                new Dictionary<string, object?> { ["in"] = "items/", ["format"] = "json" }, deadline.Token);
            response.IsError.Should().BeFalse(response.Text);
            response.Text.Should().Contain("Alpha");
            File.Exists(missingDatabase).Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable(endpointVariable, originalEndpoint);
            Environment.SetEnvironmentVariable(urlVariable, originalUrl);
            Environment.SetEnvironmentVariable(tokenVariable, originalToken);
        }
    }
}
