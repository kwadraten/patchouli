using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.Csl;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Host.CitationInterop;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Mcp;
using Patchouli.Tests.CitationInterop;
using Patchouli.UI;
using Patchouli.UseCases;
using Patchouli.UseCases.Citations;

namespace Patchouli.Tests;

public sealed class McpCitationUseCaseTests
{
    [Fact]
    public void Rich_render_contract_uses_existing_path_free_Core_types_only()
    {
        MethodInfo method = typeof(ICitationUseCases).GetMethod(nameof(ICitationUseCases.RenderBibliographyAsync))!;
        method.ReturnType.Should().Be(typeof(Task<Result<CslRenderResult>>));
        method.GetParameters().Select(parameter => parameter.ParameterType)
            .Should().Equal(typeof(CslRenderRequest), typeof(CancellationToken));
        typeof(ICitationUseCases).Assembly.GetReferencedAssemblies()
            .Where(reference => reference.Name!.StartsWith("Patchouli.", StringComparison.Ordinal))
            .Select(reference => reference.Name).Should().Equal("Patchouli.Core");
        typeof(CslRenderRequest).GetProperties().Select(property => property.Name)
            .Should().Equal("ItemIds", "StyleId", "Locale", "OutputFormat", "AllowGeneralAsMisc");
        typeof(CslRenderResult).GetProperties().Select(property => property.Name)
            .Should().Equal("StyleId", "StyleDisplayName", "Locale", "ItemIds", "RenderedText", "RenderedHtml",
                "Warnings", "Errors");
    }

    [Fact]
    public async Task Local_rich_render_preserves_original_request_and_result_and_drains_real_work()
    {
        (ICslRenderer Proxy, Probe<ICslRenderer> Impl) renderer = Probe<ICslRenderer>.Create();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CslRenderRequest request = new([ItemId.New()], "style", "fr-FR", AllowGeneralAsMisc: true);
        Result<CslRenderResult> original = Result<CslRenderResult>.Success(
            new CslRenderResult("resolved", "Resolved", "fr-FR", request.ItemIds, "text", "<i>html</i>", ["warning"],
                ["diagnostic"]));
        SynchronizationContext caller = new();
        renderer.Impl.Handle(nameof(ICslRenderer.RenderAsync), args => RenderAsync((CslRenderRequest)args[0]!));

        async Task<Result<CslRenderResult>> RenderAsync(CslRenderRequest actual)
        {
            actual.Should().BeSameAs(request);
            SynchronizationContext.Current.Should().NotBeSameAs(caller);
            entered.TrySetResult();
            await release.Task;
            return original;
        }

        CitationInteropService service = new(Unused<ILibraryItemQueryService>(), Unused<IItemService>(),
            Unused<ICslItemMapper>(), renderer.Proxy, Unused<IBiblatexImportService>());
        SynchronizationContext? previous = SynchronizationContext.Current;
        Task<Result<CslRenderResult>> pending;
        try
        {
            SynchronizationContext.SetSynchronizationContext(caller);
            pending = service.RenderBibliographyAsync(request);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Task drain = service.StopAdmissionAndDrainAsync();
            drain.IsCompleted.Should().BeFalse();
            (await service.RenderBibliographyAsync(request)).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
            release.TrySetResult();
            (await pending).Should().BeSameAs(original);
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Not_supplied_keeps_legacy_render_and_supplied_working_preserves_the_same_envelope()
    {
        ItemId item = ItemId.New();
        (IMcpReadApi Proxy, Probe<IMcpReadApi> Impl) read = ReadProbe();
        int legacyCalls = 0;
        CslRenderResult rich = new("resolved-style", "Style", "fr-FR", [item], "exact text", "<i>exact HTML</i>",
            ["general_as_misc:" + item], ["retained diagnostic"]);
        McpRenderBibliographyResponse legacy = new(rich.StyleId, rich.StyleDisplayName, rich.Locale,
            rich.ItemIds, rich.RenderedText, rich.RenderedHtml, rich.Warnings, rich.Errors);
        read.Impl.Handle(nameof(IMcpReadApi.RenderItemBibliographyAsync), _ =>
        {
            legacyCalls++;
            return Task.FromResult(Result<McpRenderBibliographyResponse>.Success(legacy));
        });
        read.Impl.Handle(nameof(IMcpReadApi.RenderItemsBibliographyAsync), _ =>
        {
            legacyCalls++;
            return Task.FromResult(Result<McpRenderBibliographyResponse>.Success(legacy));
        });
        McpCiteRequest request = new([McpResourceUris.ItemUri(item)], McpResourceUris.StyleUri("requested-style"),
            "fr-FR", true, true);
        McpCommandResult<McpCiteMeta, McpCitationResult> before = await Commands(read.Proxy).CiteAsync(request);
        legacyCalls.Should().Be(2, "omitting citations must preserve the embedding's old render path");
        (ICitationUseCases Proxy, Probe<ICitationUseCases> Impl) citations = Probe<ICitationUseCases>.Create();
        List<CslRenderRequest> calls = [];
        citations.Impl.Handle(nameof(ICitationUseCases.RenderBibliographyAsync), args =>
        {
            calls.Add((CslRenderRequest)args[0]!);
            return Task.FromResult(Result<CslRenderResult>.Success(rich));
        });
        McpCommandResult<McpCiteMeta, McpCitationResult> after =
            await Commands(read.Proxy, citations.Proxy).CiteAsync(request);
        JsonSerializer.Serialize(after).Should().Be(JsonSerializer.Serialize(before));
        legacyCalls.Should().Be(2, "a supplied session must never fall back to legacy rendering");
        calls.Should().HaveCount(2);
        calls.Should().OnlyContain(call => call.StyleId == "requested-style" && call.Locale == "fr-FR" &&
                                           call.AllowGeneralAsMisc && call.OutputFormat == CslRenderFormats.Text);
        after.Envelope!.Entries.Single().Citation.Should().Be("exact text");
        after.Envelope.Meta.RenderFormat.Should()
            .Be("html", "existing MCP HTML/plain envelope semantics are preserved");
    }

    [Theory]
    [InlineData(SessionErrorCodes.Unavailable)]
    [InlineData(SessionErrorCodes.Disconnected)]
    [InlineData(SessionErrorCodes.CapabilityUnavailable)]
    [InlineData(AppErrorCodes.UnsupportedOperation)]
    public async Task Supplied_failing_session_returns_unavailable_without_legacy_render(string code)
    {
        (IMcpReadApi Proxy, Probe<IMcpReadApi> Impl) read = ReadProbe();
        (ICitationUseCases Proxy, Probe<ICitationUseCases> Impl) citations = Probe<ICitationUseCases>.Create();
        citations.Impl.Handle(nameof(ICitationUseCases.RenderBibliographyAsync), _ =>
            Task.FromResult(Result<CslRenderResult>.Failure(code, "session render unavailable")));
        McpCommandResult<McpCiteMeta, McpCitationResult> result = await Commands(read.Proxy, citations.Proxy)
            .CiteAsync(new McpCiteRequest([McpResourceUris.ItemUri(ItemId.New())], null, null, true, false));
        result.Error!.Code.Should().Be((int)McpErrorCode.Unavailable);
        result.Envelope!.Entries.Single().Error.Should().Contain("UNAVAILABLE");
        result.Envelope.Entries.Single().Citation.Should().BeNull();
        // ReadProbe configures only state: any legacy render would throw and fail this test.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_renderer_equivalence_pins_general_override_multi_reference_warnings_and_errors(bool html)
    {
        await using InteropTestContext context = await InteropTestContext.CreateAsync();
        ItemMetadata general = await context.CreateItemAsync(new CreateItemRequest("general", "General evidence"));
        ItemMetadata first = await context.CreateItemAsync(new CreateItemRequest("book", "First book"));
        ItemMetadata second = await context.CreateItemAsync(new CreateItemRequest("book", "Second book"));
        McpReadApi read = new(context.Database.ConnectionFactory, Unused<ISearchService>(),
            cslStyleStore: context.Store, cslRenderer: context.Renderer);
        McpCommandService legacy = Commands(read);
        McpCommandService migrated = Commands(read, context.Interop);
        McpCiteRequest[] requests =
        [
            new([McpResourceUris.ItemUri(general.ItemId)], null, null, true, html),
            new([McpResourceUris.ItemUri(first.ItemId)], McpResourceUris.StyleUri("probe"), "fr-FR", false, html),
            new([
                McpResourceUris.ItemUri(second.ItemId), McpResourceUris.ItemUri(first.ItemId),
                McpResourceUris.ItemUri(second.ItemId)
            ], McpResourceUris.StyleUri("probe"), "en-US", true, html),
            new([McpResourceUris.ItemUri(first.ItemId), McpResourceUris.ItemUri(ItemId.New())],
                McpResourceUris.StyleUri("probe"), "en-US", true, html),
            new([McpResourceUris.ItemUri(first.ItemId)], McpResourceUris.StyleUri("citation-only"), null, true, html)
        ];
        foreach (McpCiteRequest request in requests)
        {
            McpCommandResult<McpCiteMeta, McpCitationResult> before = await legacy.CiteAsync(request);
            McpCommandResult<McpCiteMeta, McpCitationResult> after = await migrated.CiteAsync(request);
            JsonSerializer.Serialize(after).Should().Be(JsonSerializer.Serialize(before));
            after.Envelope!.Entries.Should()
                .BeEquivalentTo(before.Envelope!.Entries, options => options.WithStrictOrdering());
        }

        (await migrated.CiteAsync(requests[0])).Envelope!.Message!.Warnings.Should()
            .Contain(warning => warning.Contains("general_as_misc"));
        (await migrated.CiteAsync(requests[1])).Envelope!.Meta.EffectiveLocale.Should().Be("fr-FR");
        (await migrated.CiteAsync(requests[2])).Envelope!.Meta.Bibliography.Should().NotBeNullOrWhiteSpace();
        (await migrated.CiteAsync(requests[3])).Error!.Code.Should().Be((int)McpErrorCode.NotFound);
    }

    [Fact]
    public async Task Permission_denial_precedes_the_supplied_render_use_case()
    {
        (IMcpReadApi Proxy, Probe<IMcpReadApi> Impl) read = ReadProbe();
        McpServerSettings settings = McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow) with
        {
            DomainPermissions = [new McpDomainPermission("items", "cite", false)]
        };
        McpCommandService commands = Commands(read.Proxy, Unused<ICitationUseCases>(), settings);
        McpCommandResult<McpCiteMeta, McpCitationResult> result = await commands.CiteAsync(
            new McpCiteRequest([McpResourceUris.ItemUri(ItemId.New())], null, null, false, false));
        result.Error!.Code.Should().Be((int)McpErrorCode.PermissionDenied);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Device_and_standalone_listener_always_supply_the_session_citations(bool device)
    {
        using TemporaryAppSettingsFile settings = new();
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateMigratedAsync();
        LibrarySessionOpenRequest request = new(database.Path, LibrarySessionOwnership.None,
            PatchouliAppSettings.Load(settings.Path), settings.Path);
        await using LibraryDeviceRuntime? runtime = device ? new LibraryDeviceRuntime(request) : null;
        await using LibrarySession session = runtime is null
            ? await LibrarySession.OpenAsync(request)
            : (LibrarySession)await runtime.OpenAsync(request);
        (await session.Services.Library.CreateLibraryAsync("MCP citations")).IsSuccess.Should().BeTrue();
        (await session.Services.CslStore.InstallStyleAsync(
            new CslCatalogStyle("probe", "Probe", "https://example.test/probe.csl", "test"),
            InteropTestContext.ProbeStyleXml())).IsSuccess.Should().BeTrue();
        Result<ItemMetadata> item =
            await session.Services.Items.CreateItemAsync(new CreateItemRequest("book", "Leased citation"));
        item.IsSuccess.Should().BeTrue();
        await session.Mcp.StartAsync(session.Services.StartupSettings.Mcp with
        {
            Port = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort()
        });
        session.Mcp.IsRunning.Should().BeTrue();
        using HttpClient client = new(new SocketsHttpHandler { UseProxy = false });
        string body = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new
            {
                name = "patchouli.cite",
                arguments = new
                {
                    refs = new[] { McpResourceUris.ItemUri(item.Value.ItemId) },
                    style = McpResourceUris.StyleUri("probe"), format = "json"
                }
            }
        });

        static async Task<string> CiteAsync(HttpClient requestClient, string? endpoint, string requestBody)
        {
            using StringContent content = new(requestBody, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await requestClient.PostAsync(endpoint, content);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            return await response.Content.ReadAsStringAsync();
        }

        (await CiteAsync(client, session.Mcp.Endpoint, body)).Should().Contain("Leased citation");
        await ((CitationInteropService)session.UseCases.Citations).StopAdmissionAndDrainAsync();
        // Infrastructure is deliberately still alive: only a supplied session use case can reject this.
        (await session.Services.Mcp.RenderItemBibliographyAsync(item.Value.ItemId, "probe")).IsSuccess.Should()
            .BeTrue();
        (await CiteAsync(client, session.Mcp.Endpoint, body)).Should().Contain("UNAVAILABLE").And
            .NotContain("Leased citation");
    }

    private static McpCommandService Commands(IMcpReadApi read, ICitationUseCases? citations = null,
        McpServerSettings? settings = null)
    {
        return new McpCommandService(read, Unused<IMcpWriteApi>(), Unused<IBiblatexImportService>(),
            Unused<IItemService>(),
            Unused<IVersionedEvidenceReader>(),
            permissionSettings: settings is null ? null : _ => Task.FromResult(settings), citations: citations);
    }

    private static (IMcpReadApi Proxy, Probe<IMcpReadApi> Impl) ReadProbe()
    {
        (IMcpReadApi Proxy, Probe<IMcpReadApi> Impl) read = Probe<IMcpReadApi>.Create();
        read.Impl.Handle(nameof(IMcpReadApi.GetCurrentLibraryStateAsync), _ => Task.FromResult(
            Result<McpLibraryStateResponse>.Success(new McpLibraryStateResponse("library", "lib:7"))));
        return read;
    }

    private static T Unused<T>() where T : class
    {
        return Probe<T>.Create().Proxy;
    }

    private class Probe<T> : DispatchProxy where T : class
    {
        private readonly Dictionary<string, Func<object?[], object?>> _handlers = new();

        internal void Handle(string name, Func<object?[], object?> handler)
        {
            _handlers[name] = handler;
        }

        internal static (T Proxy, Probe<T> Impl) Create()
        {
            T proxy = Create<T, Probe<T>>();
            return (proxy, (Probe<T>)(object)proxy);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is not null &&
                _handlers.TryGetValue(targetMethod.Name, out Func<object?[], object?>? handler))
            {
                return handler(args ?? []);
            }

            throw new NotSupportedException($"Unexpected legacy/service call: {targetMethod?.Name}");
        }
    }
}
