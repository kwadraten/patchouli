using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Capture;
using Patchouli.Core.Results;

namespace Patchouli.Tests.Capture;

public sealed class WebCaptureAdmissionTests
{
    private const string Article = """{"id":"K","itemType":"journalArticle","title":"Admission","DOI":"10.1/a"}""";

    [Fact]
    public async Task Capacity_never_evicts_or_exceeds_inflight_reservations_and_busy_is_not_a_duplicate()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Lookup lookup = new(async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Result<IReadOnlyList<ItemIdentifierMatch>>.Success([]);
        });
        await using CaptureTestContext context =
            await CaptureTestContext.CreateAsync(maxSessions: 1, identifiers: lookup);
        Task<Result<WebCaptureBatchResult>> first =
            context.Capture.SaveBatchAsync(CaptureTestContext.Batch("first", Article));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("first", Article))).ErrorCode
                .Should().Be(WebCaptureErrorCodes.SessionExists);
            for (int i = 0; i < 5; i++)
            {
                (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("busy-" + i, Article))).ErrorCode
                    .Should().Be(WebCaptureErrorCodes.SessionCapacity);
            }

            lookup.Counts.Should().Equal(1);
            (await context.CountAsync("items")).Should().Be(0);
        }
        finally
        {
            release.TrySetResult();
            await first;
        }

        (await first).IsSuccess.Should().BeTrue();
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("after", Article))).ErrorCode
            .Should().Be(WebCaptureErrorCodes.SessionCapacity,
                "the committed first session still owns the only slot; it is never evicted");
        context.Clock.UtcNow += TimeSpan.FromMinutes(11);
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("after", Article))).IsSuccess.Should().BeTrue();
        (await context.CountAsync("items")).Should().Be(2);
    }

    [Fact]
    public async Task Committed_session_ttl_starts_at_commit_not_at_request_start()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Lookup lookup = new(async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Result<IReadOnlyList<ItemIdentifierMatch>>.Success([]);
        });
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync(identifiers: lookup);
        Task<Result<WebCaptureBatchResult>> first =
            context.Capture.SaveBatchAsync(CaptureTestContext.Batch("slow", Article));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        context.Clock.UtcNow += TimeSpan.FromMinutes(9);
        release.TrySetResult();
        (await first).IsSuccess.Should().BeTrue();

        // Eleven minutes after the request started, but only two after the commit: the idempotent
        // retry must still observe SESSION_EXISTS instead of writing a second batch.
        context.Clock.UtcNow += TimeSpan.FromMinutes(2);
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("slow", Article))).ErrorCode
            .Should().Be(WebCaptureErrorCodes.SessionExists);
        (await context.CountAsync("items")).Should().Be(1);
    }

    [Fact]
    public async Task Duplicate_probe_failure_is_explicit_atomic_and_releases_the_reservation_for_retry()
    {
        // The lambda reads the flag through a holder instead of capturing a local that is
        // modified later, so the retry really flips the probe's behavior without a modified
        // closure.
        bool[] fail = [true];
        Lookup lookup = new((_, _) => Task.FromResult(fail[0]
            ? Result<IReadOnlyList<ItemIdentifierMatch>>.Failure("injected", "private host path must not leak")
            : Result<IReadOnlyList<ItemIdentifierMatch>>.Success([])));
        await using CaptureTestContext context =
            await CaptureTestContext.CreateAsync(maxSessions: 1, identifiers: lookup);
        Result<WebCaptureBatchResult> failed =
            await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("same", Article));
        failed.ErrorCode.Should().Be(WebCaptureErrorCodes.DuplicateCheckFailed);
        failed.ErrorMessage.Should().NotContain("private host path");
        (await context.CountAsync("items")).Should().Be(0);
        fail[0] = false;
        (await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("same", Article))).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task More_than_1000_identifiers_are_probed_in_bounded_chunks_not_silently_skipped()
    {
        Lookup lookup = new((_, _) => Task.FromResult(Result<IReadOnlyList<ItemIdentifierMatch>>.Success([])));
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync(identifiers: lookup);
        string book = JsonSerializer.Serialize(new
        {
            id = "B", itemType = "book", title = "Many identifiers",
            ISBN = string.Join(' ', Enumerable.Range(0, 1201).Select(i => $"978{i:0000000000}"))
        });
        Result<WebCaptureBatchResult> result =
            await context.Capture.SaveBatchAsync(CaptureTestContext.Batch("many", book));
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        lookup.Counts.Should().Equal(1000, 201);
        (await context.Items.GetItemAsync(result.Value.Items[0].ItemId)).Value.Identifiers.Should().HaveCount(1201);
    }

    private sealed class Lookup(
        Func<IReadOnlyList<ItemIdentifierInput>, CancellationToken,
            Task<Result<IReadOnlyList<ItemIdentifierMatch>>>> handler) : IItemIdentifierLookup
    {
        public List<int> Counts { get; } = [];

        public Task<Result<IReadOnlyList<ItemIdentifierMatch>>> FindActiveItemsAsync(
            IReadOnlyList<ItemIdentifierInput> identifiers,
            CancellationToken cancellationToken = default)
        {
            Counts.Add(identifiers.Count);
            return handler(identifiers, cancellationToken);
        }
    }
}
