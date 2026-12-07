using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Capture;
using Patchouli.Core.Results;
using Patchouli.Host.TranslationServer;

namespace Patchouli.Tests.Capture;

/// <summary>
/// Independently authored protocol fixtures, pinned to translation-server @00032f679fb3a91b682fd54c9926d920caaf6aef
/// (webEndpoint/webSession/searchEndpoint/textSearch) and utilities @4051881d59c6c12d34417d4c226f37218051be90.
/// No upstream implementation code is copied; fake responses exercise the real loopback HTTP client.
/// </summary>
public sealed class TranslationServerTests
{
    private const string Book =
        """[{"key":"BOOKKEY1","version":0,"itemType":"book","title":"Translated Book","ISBN":"9780000000002","creators":[{"creatorType":"author","name":"Committee"}],"tags":[{"tag":" capture ","type":1}]}]""";

    private const string WebChoices =
        """{"url":"https://example.org/canonical","session":"upstream-session","items":{"a":"Alpha","b":"Beta"}}""";

    private const string SearchChoices =
        """{"10.1/alpha":{"itemType":"journalArticle","title":"Alpha","description":"Author – 2024"},"9780000000002":{"itemType":"book","title":"Beta","description":""}}""";

    [Theory]
    [InlineData("10.1000/doi-fixture", "journalArticle", "DOI", "10.1000/doi-fixture", "doi")]
    [InlineData("9780000000002", "book", "ISBN", "9780000000002", "isbn")]
    [InlineData("pmid:12345678", "journalArticle", "PMID", "12345678", "pmid")]
    [InlineData("arXiv:2401.12345", "preprint", "url", "https://arxiv.org/abs/2401.12345", "url")]
    public async Task Search_200_array_imports_identifier_fixtures_through_real_http(string query, string type,
        string field, string value, string scheme)
    {
        string payload = JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, object>
            {
                ["key"] = "APIKEY01", ["version"] = 0, ["itemType"] = type, ["title"] = "Fixture " + query,
                [field] = value
            }
        });
        await using FakeTranslationServer server =
            await FakeTranslationServer.StartAsync(new TranslationReply(200, payload));
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl), context.Clock);
        ITranslationCaptureService capture = new TranslationCaptureService(client, context.Capture);

        Result<TranslationCaptureResult> result = await capture.SearchAsync(query);
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Value.Status.Should().Be("imported");
        result.Value.Selection.Should().BeNull();
        ItemMetadata item = (await context.Items.GetItemAsync(result.Value.Imported!.Items.Single().ItemId)).Value;
        item.Identifiers.Should().Contain(i => i.Scheme == scheme && i.Value == value);
        item.ItemId.ToString().Should().NotBe("APIKEY01");
        TranslationRequest request = server.Requests.Single();
        (request.Method, request.Path, request.Body).Should().Be(("POST", "/search", query));
        request.ContentType.Should().StartWith("text/plain");
        (await context.CountAsync("document_instances")).Should().Be(0, "M2 only imports metadata");
    }

    [Fact]
    public async Task Web_200_shares_collection_duplicate_tag_and_provenance_rules_with_connector()
    {
        await using FakeTranslationServer server =
            await FakeTranslationServer.StartAsync(new TranslationReply(200, Book));
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        Collection inbox = (await context.Collections.CreateCollectionAsync("Inbox")).Value;
        context.Targets.Selected = inbox.CollectionId;
        WebCaptureBatchResult first = (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("connector",
            """{"id":"LOCAL","itemType":"book","title":"Existing","ISBN":"9780000000002"}"""))).Value;
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl), context.Clock);
        ITranslationCaptureService capture = new TranslationCaptureService(client, context.Capture);

        Result<TranslationCaptureResult> result = await capture.CaptureWebAsync("https://example.org/book");
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        WebCaptureItemOutcome outcome = result.Value.Imported!.Items.Single();
        outcome.SourceKey.Should().Be("BOOKKEY1");
        outcome.DuplicateCandidates.Should().Equal(first.Items[0].ItemId);
        outcome.ItemId.Should().NotBe(first.Items[0].ItemId);
        ItemMetadata item = (await context.Items.GetItemAsync(outcome.ItemId)).Value;
        item.Creators.Should().ContainSingle(c => c.Literal == "Committee");
        item.TagsJson.Should().Be("[\"capture\"]");
        (await context.Collections.GetCollectionItemIdsAsync(inbox.CollectionId)).Value.Should()
            .Contain(outcome.ItemId);
        using JsonDocument provenance = JsonDocument.Parse((await context.ProvenanceAsync(outcome.ItemId))!);
        provenance.RootElement.GetProperty("apiIdentity").GetProperty("key").GetString().Should().Be("BOOKKEY1");
        provenance.RootElement.GetProperty("apiIdentity").GetProperty("version").GetInt32().Should().Be(0);
        server.Requests.Single().Body.Should().Be("https://example.org/book");
        server.Requests.Single().Path.Should().Be("/web");
        (await context.CountAsync("items")).Should().Be(2);
        (await context.CountAsync("document_instances")).Should().Be(0);
    }

    [Fact]
    public async Task Parent_plus_child_note_is_explicitly_rejected_atomically_not_silently_dropped()
    {
        const string payload =
            """[{"key":"PARENT01","version":0,"itemType":"book","title":"Parent"},{"key":"NOTEKEY1","version":0,"itemType":"note","parentItem":"PARENT01","note":"<p>Child</p>"}]""";
        await using FakeTranslationServer server =
            await FakeTranslationServer.StartAsync(new TranslationReply(200, payload));
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl), context.Clock);
        ITranslationCaptureService capture = new TranslationCaptureService(client, context.Capture);
        Result<TranslationCaptureResult> result = await capture.CaptureWebAsync("https://example.org/parent");
        result.ErrorCode.Should().Be(WebCaptureErrorCodes.UnsupportedPayload);
        result.ErrorMessage.Should().Contain("note");
        (result.Details as WebCaptureFailureDetails)!.ItemIndex.Should().Be(1);
        (await context.CountAsync("items")).Should().Be(0);
        (await context.CountAsync("item_capture_provenance")).Should().Be(0);
    }

    [Fact]
    public async Task Web_300_requires_selection_and_posts_exact_url_session_and_selected_key_title_map()
    {
        await using FakeTranslationServer server =
            await FakeTranslationServer.StartAsync(new TranslationReply(300, WebChoices),
                new TranslationReply(200, Book));
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl), context.Clock);
        ITranslationCaptureService capture = new TranslationCaptureService(client, context.Capture);
        TranslationCaptureResult offered = (await capture.CaptureWebAsync("https://example.org/list")).Value;
        offered.Status.Should().Be("selection_required", "headless must not auto-select the first choice");
        offered.Imported.Should().BeNull();
        TranslationSelection selection = offered.Selection!;
        selection.Kind.Should().Be(TranslationSelectionKind.Web);
        selection.Id.Should().NotBe("upstream-session");
        selection.ExpiresAt.Should().Be(context.Clock.UtcNow + TimeSpan.FromSeconds(60));
        selection.Choices.Select(c => c.Key).Should().Equal("a", "b");
        (await context.CountAsync("items")).Should().Be(0);
        server.Requests.Should().HaveCount(1);

        (await capture.SelectWebAsync(selection.Id, ["unknown"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.InvalidSelection);
        (await capture.SelectWebAsync(selection.Id, ["b", "b"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.InvalidSelection);
        server.Requests.Should().HaveCount(1);
        context.Clock.UtcNow += TimeSpan.FromSeconds(59);
        Result<TranslationCaptureResult> saved = await capture.SelectWebAsync(selection.Id, ["b"]);
        saved.IsSuccess.Should().BeTrue(saved.ErrorMessage);
        TranslationRequest receipt = server.Requests.Last();
        receipt.Path.Should().Be("/web");
        receipt.ContentType.Should().StartWith("application/json");
        using JsonDocument body = JsonDocument.Parse(receipt.Body);
        body.RootElement.GetProperty("url").GetString().Should().Be("https://example.org/canonical");
        body.RootElement.GetProperty("session").GetString().Should().Be("upstream-session");
        body.RootElement.GetProperty("items").EnumerateObject().Should().ContainSingle();
        body.RootElement.GetProperty("items").GetProperty("b").GetString().Should().Be("Beta");
        (await capture.SelectWebAsync(selection.Id, ["b"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.SelectionExpired);
        server.Requests.Should().HaveCount(2);
        (await context.CountAsync("items")).Should().Be(1);
    }

    [Fact]
    public async Task Web_selection_expires_at_60_seconds_without_sending_a_receipt_or_writing()
    {
        await using FakeTranslationServer server =
            await FakeTranslationServer.StartAsync(new TranslationReply(300, WebChoices));
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl), context.Clock);
        ITranslationCaptureService capture = new TranslationCaptureService(client, context.Capture);
        TranslationSelection selection = (await capture.CaptureWebAsync("https://example.org/list")).Value.Selection!;
        context.Clock.UtcNow += TimeSpan.FromSeconds(60);
        (await capture.SelectWebAsync(selection.Id, ["a"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.SelectionExpired);
        server.Requests.Should().HaveCount(1);
        (await context.CountAsync("items")).Should().Be(0);
    }

    [Fact]
    public async Task Receipt_response_after_deadline_fails_instead_of_importing_or_refreshing_the_session()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        int requests = 0;
        await using FakeTranslationServer server = await FakeTranslationServer.StartAsync(async http =>
        {
            http.Response.ContentType = "application/json";
            if (Interlocked.Increment(ref requests) == 1)
            {
                http.Response.StatusCode = 300;
                await http.Response.WriteAsync(WebChoices);
            }
            else
            {
                context.Clock.UtcNow += TimeSpan.FromSeconds(60);
                await http.Response.WriteAsync(Book);
            }
        });
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl), context.Clock);
        ITranslationCaptureService capture = new TranslationCaptureService(client, context.Capture);
        TranslationSelection selection = (await capture.CaptureWebAsync("https://example.org/list")).Value.Selection!;
        (await capture.SelectWebAsync(selection.Id, ["a"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.SelectionExpired);
        (await context.CountAsync("items")).Should().Be(0);
    }

    [Fact]
    public async Task Search_300_uses_identifier_keyed_objects_and_selection_is_a_new_plain_text_search()
    {
        await using FakeTranslationServer server =
            await FakeTranslationServer.StartAsync(new TranslationReply(300, SearchChoices),
                new TranslationReply(200, Book));
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl), context.Clock);
        ITranslationCaptureService capture = new TranslationCaptureService(client, context.Capture);
        TranslationCaptureResult offered = (await capture.SearchAsync("find a book")).Value;
        offered.Status.Should().Be("selection_required");
        TranslationSelection selection = offered.Selection!;
        selection.Kind.Should().Be(TranslationSelectionKind.Search);
        selection.Choices[0].Should()
            .Be(new TranslationChoice("10.1/alpha", "Alpha", "journalArticle", "Author – 2024"));
        (await capture.SelectWebAsync(selection.Id, ["10.1/alpha"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.InvalidSelection);
        (await capture.SelectSearchAsync(selection.Id, "unoffered")).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.InvalidSelection);
        (await capture.SelectSearchAsync(selection.Id, "9780000000002")).IsSuccess.Should().BeTrue();
        TranslationRequest receipt = server.Requests.Last();
        receipt.Path.Should().Be("/search");
        receipt.ContentType.Should().StartWith("text/plain");
        receipt.Body.Should().Be("9780000000002");
        server.Requests.Should().HaveCount(2);
        (await context.CountAsync("items")).Should().Be(1);
    }

    [Theory]
    [InlineData(true, SearchChoices)]
    [InlineData(false, WebChoices)]
    [InlineData(true, "{\"url\":\"https://example.org\",\"session\":\"s\",\"items\":[\"not a map\"]}")]
    [InlineData(false, "{\"10.1/x\":\"not an item description\"}")]
    [InlineData(true, "{}")]
    public async Task Web_and_search_300_shapes_are_not_interchangeable(bool web, string payload)
    {
        await using FakeTranslationServer server =
            await FakeTranslationServer.StartAsync(new TranslationReply(300, payload));
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl),
            new FixedClock(DateTimeOffset.UtcNow));
        Result<TranslationServerResponse> response =
            web ? await client.WebAsync("https://example.org/list") : await client.SearchAsync("query");
        response.ErrorCode.Should().Be(TranslationCaptureErrorCodes.InvalidResponse);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(415)]
    [InlineData(500)]
    [InlineData(501)]
    public async Task Explicit_http_failures_preserve_status_and_never_fallback_or_write(int status)
    {
        await using FakeTranslationServer server = await FakeTranslationServer.StartAsync(
            new TranslationReply(status, "secret path and credentials"), new TranslationReply(status, "secret"));
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl), context.Clock);
        ITranslationCaptureService capture = new TranslationCaptureService(client, context.Capture);
        foreach (Result<TranslationCaptureResult> result in new[]
                 {
                     await capture.CaptureWebAsync("https://example.org/fail"), await capture.SearchAsync("10.1/fail")
                 })
        {
            result.ErrorCode.Should().Be(TranslationCaptureErrorCodes.HttpFailure);
            (result.Details as TranslationServerFailureDetails)!.HttpStatus.Should().Be(status);
            result.ErrorMessage.Should().Contain(status.ToString()).And.NotContain("secret");
        }

        server.Requests.Select(r => r.Path).Should().Equal("/web", "/search");
        (await context.CountAsync("items")).Should().Be(0);
    }

    [Theory]
    [InlineData("[]", TranslationCaptureErrorCodes.NoResults)]
    [InlineData("{}", TranslationCaptureErrorCodes.InvalidResponse)]
    [InlineData("not json", TranslationCaptureErrorCodes.InvalidResponse)]
    public async Task Empty_and_malformed_200_payloads_are_not_empty_successes(string payload, string code)
    {
        await using FakeTranslationServer server =
            await FakeTranslationServer.StartAsync(new TranslationReply(200, payload));
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl), context.Clock);
        Result<TranslationCaptureResult> result =
            await new TranslationCaptureService(client, context.Capture).SearchAsync("query");
        result.ErrorCode.Should().Be(code);
        (await context.CountAsync("items")).Should().Be(0);
    }

    [Fact]
    public async Task Redirect_is_a_failure_and_never_forwards_metadata_to_its_target()
    {
        await using FakeTranslationServer target =
            await FakeTranslationServer.StartAsync(new TranslationReply(200, Book));
        await using FakeTranslationServer server =
            await FakeTranslationServer.StartAsync(new TranslationReply(307, "", Location: target.BaseUrl + "/web"));
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl),
            new FixedClock(DateTimeOffset.UtcNow));
        Result<TranslationServerResponse> result = await client.WebAsync("https://example.org/private");
        result.ErrorCode.Should().Be(TranslationCaptureErrorCodes.HttpFailure);
        target.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Responses_are_bounded_with_or_without_content_length(bool declaredLength)
    {
        await using FakeTranslationServer server = await FakeTranslationServer.StartAsync(async http =>
        {
            http.Response.ContentType = "application/json";
            if (declaredLength)
            {
                http.Response.ContentLength = TranslationServerClient.MaxResponseBytes + 1;
            }

            await http.Response.StartAsync();
            byte[] chunk = new byte[16384];
            try
            {
                for (int n = 0; n <= TranslationServerClient.MaxResponseBytes / chunk.Length; n++)
                {
                    await http.Response.Body.WriteAsync(chunk, http.RequestAborted);
                }
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                // Expected when the bounded client disconnects before the oversized body finishes.
            }
        });
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl),
            new FixedClock(DateTimeOffset.UtcNow));
        (await client.SearchAsync("query")).ErrorCode.Should().Be(TranslationCaptureErrorCodes.ResponseTooLarge);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_without_writes_or_fallback()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using FakeTranslationServer server = await FakeTranslationServer.StartAsync(async http =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, http.RequestAborted);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                /* Expected client cancellation. */
            }
        });
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl), context.Clock);
        using CancellationTokenSource cancellation = new();
        Task<Result<TranslationCaptureResult>> pending = new TranslationCaptureService(client, context.Capture)
            .SearchAsync("query", cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();
        Func<Task> act = async () => await pending;
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await context.CountAsync("items")).Should().Be(0);
        server.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task Unavailable_server_reports_failure_without_starting_processes_or_using_another_source()
    {
        FakeTranslationServer server = await FakeTranslationServer.StartAsync();
        string url = server.BaseUrl;
        await server.DisposeAsync();
        using TranslationServerClient client = new(new TranslationServerOptions(url),
            new FixedClock(DateTimeOffset.UtcNow));
        (await client.SearchAsync("10.1/unavailable")).ErrorCode.Should().Be(TranslationCaptureErrorCodes.Unavailable);
    }

    [Theory]
    [InlineData("http://example.org:1969", false, false)]
    [InlineData("http://example.org:1969", true, false)]
    [InlineData("https://example.org:1969", false, false)]
    [InlineData("https://example.org:1969", true, true)]
    [InlineData("http://localhost:1969", false, true)]
    [InlineData("http://[::1]:1969", false, true)]
    [InlineData("http://user:password@127.0.0.1:1969", false, false)]
    [InlineData("file:///tmp/server", true, false)]
    [InlineData("http://127.0.0.1:1969?secret=x", false, false)]
    public void Configuration_requires_explicit_remote_opt_in_and_https(string url, bool optIn, bool accepted)
    {
        new TranslationServerOptions(url, optIn).Validate().IsSuccess.Should().Be(accepted);
    }

    [Fact]
    public async Task Request_timeout_is_explicit_and_cancels_the_real_http_request()
    {
        await using FakeTranslationServer server = await FakeTranslationServer.StartAsync(async http =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, http.RequestAborted);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                /* Expected timeout. */
            }
        });
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl),
            new FixedClock(DateTimeOffset.UtcNow), TimeSpan.FromMilliseconds(100));
        (await client.SearchAsync("query")).ErrorCode.Should().Be(TranslationCaptureErrorCodes.Timeout);
    }

    [Fact]
    public async Task Input_limits_are_checked_before_any_network_request()
    {
        await using FakeTranslationServer server = await FakeTranslationServer.StartAsync();
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl),
            new FixedClock(DateTimeOffset.UtcNow));
        (await client.SearchAsync(new string('x', TranslationServerClient.MaxInputLength + 1))).ErrorCode
            .Should().Be(TranslationCaptureErrorCodes.InvalidInput);
        (await client.WebAsync("https://example.org/" + new string('x', TranslationServerClient.MaxInputLength)))
            .ErrorCode
            .Should().Be(TranslationCaptureErrorCodes.InvalidInput);
        (await client.WebAsync("file:///private")).ErrorCode.Should().Be(TranslationCaptureErrorCodes.InvalidInput);
        (await client.WebAsync("https://user:password@example.org/")).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.InvalidInput);
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Selection_choice_and_pending_receipt_counts_are_bounded()
    {
        string oversized = JsonSerializer.Serialize(new
        {
            url = "https://example.org/", session = "s",
            items = Enumerable.Range(0, 201).ToDictionary(i => i.ToString(), i => "Title " + i)
        });
        await using FakeTranslationServer server = await FakeTranslationServer.StartAsync(
            new[] { new TranslationReply(300, oversized) }
                .Concat(Enumerable.Repeat(new TranslationReply(300, WebChoices),
                    TranslationServerClient.MaxSelections + 2)).ToArray());
        FixedClock clock = new(DateTimeOffset.UtcNow);
        using TranslationServerClient client = new(new TranslationServerOptions(server.BaseUrl), clock);
        (await client.WebAsync("https://example.org/")).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.InvalidResponse);
        for (int n = 0; n < TranslationServerClient.MaxSelections; n++)
        {
            (await client.WebAsync("https://example.org/")).Value.Selection.Should().NotBeNull();
        }

        (await client.WebAsync("https://example.org/")).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.SelectionCapacity);
        clock.UtcNow += TimeSpan.FromSeconds(60);
        (await client.WebAsync("https://example.org/")).IsSuccess.Should().BeTrue("expired receipts release capacity");
    }

    [Fact]
    public void Default_configuration_is_loopback_1969_without_remote_opt_in()
    {
        TranslationServerOptions defaults = new();
        defaults.BaseUrl.Should().Be("http://127.0.0.1:1969");
        defaults.AllowNonLoopback.Should().BeFalse();
        defaults.Validate().Value.IsLoopback.Should().BeTrue();
    }
}
