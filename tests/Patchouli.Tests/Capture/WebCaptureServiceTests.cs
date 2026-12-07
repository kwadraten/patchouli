using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Tests.Capture;

/// <summary>Core batch seam and the web capture use case over a real migrated Library (issue #59 M1).</summary>
public sealed class WebCaptureServiceTests
{
    private const string Article =
        """{"id":"k1","itemType":"journalArticle","title":"First","DOI":"10.1/ABC","creators":[{"firstName":"A","lastName":"B","creatorType":"author"}],"tags":["t1"],"rights":"CC","citationKey":"zk"}""";

    private const string Book = """{"id":"k2","itemType":"book","title":"Second","ISBN":"9780000000002"}""";

    [Fact]
    public async Task Batch_creates_every_item_with_provenance_in_one_revision()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        long revisionBefore = (await context.Library.GetCurrentLibraryAsync()).Value.LibraryRevision;

        Result<WebCaptureBatchResult> result =
            await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s1", Article, Book));

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Value.Items.Should().HaveCount(2);
        result.Value.Target.Level.Should().Be(0);
        result.Value.Target.Id.Should().StartWith("L:");
        ItemMetadata first = (await context.Items.GetItemAsync(result.Value.Items[0].ItemId)).Value;
        first.ItemType.Should().Be("article-journal");
        first.Title.Should().Be("First");
        first.CitationKey.Should().NotBe("zk", "a Zotero citationKey is never authoritative");
        first.Identifiers.Should().ContainSingle(i => i.Scheme == "doi" && i.Value == "10.1/ABC");
        first.Creators.Should().ContainSingle(c => c.Role == "author" && c.Family == "B");
        first.TagsJson.Should().Contain("t1");
        first.CustomFieldsJson.Should().Be("{}", "unmapped Zotero fields must not pollute CSL extra variables");
        string? provenance = await context.ProvenanceAsync(first.ItemId);
        provenance.Should().Contain("\"rights\":\"CC\"").And.Contain("\"citationKey\":\"zk\"");
        result.Value.Items[0].Warnings.Should().Contain(w => w.Field == "rights");
        (await context.Library.GetCurrentLibraryAsync()).Value.LibraryRevision.Should().Be(revisionBefore + 1,
            "the whole batch is one Library revision");
    }

    [Fact]
    public async Task Any_invalid_item_rejects_the_whole_batch_without_writes()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();

        Result<WebCaptureBatchResult> result = await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s1",
            Article, """{"id":"k3","itemType":"book","title":"With PDF","attachments":[{"url":"https://x/a.pdf"}]}"""));

        result.ErrorCode.Should().Be(WebCaptureErrorCodes.UnsupportedPayload);
        (result.Details as WebCaptureFailureDetails)!.ItemIndex.Should().Be(1);
        (await context.CountAsync("items")).Should().Be(0);
        (await context.CountAsync("item_capture_provenance")).Should().Be(0);

        // The failed session id is not burned: a corrected retry succeeds.
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s1", Article))).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Repeated_session_is_SESSION_EXISTS_and_writes_nothing()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s1", Article))).IsSuccess.Should().BeTrue();

        Result<WebCaptureBatchResult> retry =
            await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s1", Article));

        retry.ErrorCode.Should().Be(WebCaptureErrorCodes.SessionExists);
        (await context.CountAsync("items")).Should().Be(1);
        context.Capture.TryGetSessionItems("s1")!["k1"].Should().NotBe(default(ItemId));
    }

    [Fact]
    public async Task Sessions_expire_only_by_ttl_and_capacity_never_evicts_a_live_session()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync(TimeSpan.FromMinutes(10), 2);
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s1", Book))).IsSuccess.Should().BeTrue();
        context.Clock.UtcNow += TimeSpan.FromMinutes(11);
        context.Capture.TryGetSessionItems("s1").Should().BeNull("expiry frees its slot");

        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("a", Book))).IsSuccess.Should().BeTrue();
        context.Clock.UtcNow += TimeSpan.FromSeconds(1);
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("b", Book))).IsSuccess.Should().BeTrue();
        context.Clock.UtcNow += TimeSpan.FromSeconds(1);
        Result<WebCaptureBatchResult> full =
            await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("c", Book));
        full.ErrorCode.Should().Be(WebCaptureErrorCodes.SessionCapacity,
            "a still-live session must never be evicted to admit a new one");
        context.Capture.TryGetSessionItems("a").Should().NotBeNull();
        context.Capture.TryGetSessionItems("b").Should().NotBeNull();

        // The rejected id was not reserved; after real expiry the retry is admitted.
        context.Clock.UtcNow += TimeSpan.FromMinutes(11);
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("c", Book))).IsSuccess.Should().BeTrue();
        context.Capture.TryGetSessionItems("a").Should().BeNull("the expired session is pruned");
        context.Capture.TryGetSessionItems("c").Should().NotBeNull();
    }

    [Fact]
    public async Task Same_doi_in_a_new_session_creates_a_new_item_with_a_duplicate_candidate()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        Result<WebCaptureBatchResult> first =
            await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s1", Article));

        Result<WebCaptureBatchResult> second = await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s2",
            """{"itemType":"journalArticle","title":"Again","DOI":"10.1/abc"}"""));

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        second.Value.Items[0].ItemId.Should().NotBe(first.Value.Items[0].ItemId);
        second.Value.Items[0].DuplicateCandidates.Should().Equal(first.Value.Items[0].ItemId);
        (await context.CountAsync("items")).Should().Be(2, "duplicates are never merged automatically");
    }

    [Fact]
    public async Task Selected_collection_is_the_target_and_a_vanished_one_fails_without_writes()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        Collection collection = (await context.Collections.CreateCollectionAsync("Inbox")).Value;
        context.Targets.Selected = collection.CollectionId;

        WebCaptureTarget target = (await context.Capture.GetCurrentTargetAsync()).Value;
        target.Id.Should().Be("C:" + collection.CollectionId);
        target.Level.Should().Be(1);
        Result<WebCaptureBatchResult>
            saved = await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s1", Book));
        (await context.Collections.GetCollectionItemIdsAsync(collection.CollectionId)).Value
            .Should().Equal(saved.Value.Items[0].ItemId);

        (await context.Collections.DissolveCollectionAsync(collection.CollectionId)).IsSuccess.Should().BeTrue();
        Result<WebCaptureBatchResult> orphan =
            await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s2", Book));
        orphan.ErrorCode.Should()
            .Be(WebCaptureErrorCodes.TargetNotFound, "never silently fall back to the Library root");
        (await context.CountAsync("items")).Should().Be(1);
    }

    [Fact]
    public async Task Duplicate_item_keys_and_oversized_batches_are_rejected()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s1", Book, Book))).ErrorCode
            .Should().Be(WebCaptureErrorCodes.InvalidItem);
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("s2",
                Enumerable.Repeat("""{"itemType":"book","title":"x"}""", 201).ToArray())))
            .ErrorCode.Should().Be(WebCaptureErrorCodes.RequestTooLarge);
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch(" "))).ErrorCode
            .Should().Be(WebCaptureErrorCodes.SessionIdNotProvided);
        (await context.CountAsync("items")).Should().Be(0);
    }

    [Fact]
    public async Task CreateItemsAsync_rejects_unsupported_roles_instead_of_normalizing_to_author()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        Result<IReadOnlyList<ItemId>> result = await context.Items.CreateItemsAsync([
            new CreateItemRequest("book", "Fine", Creators: [new ItemCreatorInput("editor", "E")]),
            new CreateItemRequest("book", "Bad", Creators: [new ItemCreatorInput("narrator", "N")])
        ]);

        result.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        (result.Details as ItemBatchFailureDetails)!.RequestIndex.Should().Be(1);
        (await context.CountAsync("items")).Should().Be(0);
    }

    [Fact]
    public async Task CreateItemsAsync_rolls_back_every_item_when_a_late_write_fails()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        await using (SqliteConnection connection = context.Database.ConnectionFactory.CreateConnection())
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                """
                create trigger fail_second_item before insert on items
                when (select count(*) from items) >= 1
                begin select raise(abort, 'injected failure'); end;
                """);
        }

        long revisionBefore = (await context.Library.GetCurrentLibraryAsync()).Value.LibraryRevision;
        Result<IReadOnlyList<ItemId>> result = await context.Items.CreateItemsAsync([
            new CreateItemRequest("book", "One"), new CreateItemRequest("book", "Two")
        ]);

        result.IsFailure.Should().BeTrue();
        (await context.CountAsync("items")).Should().Be(0);
        (await context.Library.GetCurrentLibraryAsync()).Value.LibraryRevision.Should().Be(revisionBefore);
    }

    [Fact]
    public async Task Identifier_probe_uses_the_scheme_value_index()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        await using SqliteConnection connection = context.Database.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        string plan = string.Join("\n", (await connection.QueryAsync(
            """
            explain query plan
            select distinct i.scheme, i.value, i.item_id
            from json_each('[{"s":"doi","v":"x"}]') p
            cross join item_identifiers i
              on i.scheme = json_extract(p.value, '$.s')
             and i.value = json_extract(p.value, '$.v') collate nocase
            join items it on it.item_id = i.item_id
            where it.library_id = 'l' and it.deleted_at is null and it.merged_into_item_id is null;
            """)).Select(static row => (string)row.detail));
        plan.Should().Contain("idx_item_identifiers_scheme_value");
        plan.Should().NotContain("SCAN i ", "the identifier table must not be scanned");
    }
}
