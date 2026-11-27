using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Patchouli.Core.Results;
using Patchouli.Host.Import;

namespace Patchouli.Tests;

public sealed class UploadStagingServiceTests : IDisposable
{
    private static readonly byte[] Pdf = "%PDF-1.7\nverified upload fixture\n%%EOF"u8.ToArray();

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "upload-staging-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Pdf_is_streamed_hashed_and_owned_until_lease_disposal()
    {
        UploadStagingService service = new(_directory);
        using ChunkedStream source = new(Pdf, 3);
        string hash = Convert.ToHexString(SHA256.HashData(Pdf));

        Result<StagedUpload> result = await service.StageAsync(source,
            new UploadDescription("研究.pdf", "application/pdf", Pdf.Length, hash));

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        StagedUpload lease = result.Value;
        lease.Sha256.Should().Be(hash.ToLowerInvariant());
        lease.Description.FileName.Should().Be("研究.pdf");
        Path.GetFileName(lease.LocalPath).Should().NotBe("研究.pdf");
        (await File.ReadAllBytesAsync(lease.LocalPath)).Should().Equal(Pdf);
        source.CanRead.Should().BeTrue("the upload port does not own its caller's stream");
        await lease.DisposeAsync();
        await lease.DisposeAsync();
        Directory.GetFiles(_directory).Should().BeEmpty();
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html><body>snapshot</body></html>")]
    [InlineData("\uFEFF \n<html lang=\"en\">snapshot</html>")]
    public async Task Html_is_staged_as_untrusted_bytes_not_executed(string text)
    {
        byte[] content = Encoding.UTF8.GetBytes(text);
        using MemoryStream source = new(content);
        Result<StagedUpload> result = await new UploadStagingService(_directory).StageAsync(source,
            new UploadDescription("snapshot.html", "text/html", content.Length));

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        await result.Value.DisposeAsync();
        Directory.GetFiles(_directory).Should().BeEmpty();
    }

    [Theory]
    [InlineData("../escape.pdf")]
    [InlineData("..\\escape.pdf")]
    [InlineData("C:escape.pdf")]
    [InlineData("/escape.pdf")]
    [InlineData("x.pdf:stream")]
    [InlineData("x\npdf")]
    [InlineData("..")]
    [InlineData("trailing.")]
    public async Task Unsafe_names_are_rejected_before_creating_any_file(string name)
    {
        using MemoryStream source = new(Pdf);
        Result<StagedUpload> result = await new UploadStagingService(_directory).StageAsync(source,
            new UploadDescription(name, "application/pdf", Pdf.Length));

        result.ErrorCode.Should().Be(UploadErrors.InvalidFileName);
        source.Position.Should().Be(0);
        Directory.Exists(_directory).Should().BeFalse();
    }

    [Theory]
    [InlineData("document.epub", "application/pdf")]
    [InlineData("document.pdf", "application/epub+zip")]
    [InlineData("document.pdf", "application/octet-stream")]
    public async Task Unsupported_formats_are_never_accepted_as_generic_attachments(string name, string mediaType)
    {
        using MemoryStream source = new(Pdf);
        Result<StagedUpload> result = await new UploadStagingService(_directory).StageAsync(source,
            new UploadDescription(name, mediaType, Pdf.Length));

        result.ErrorCode.Should().Be(UploadErrors.UnsupportedAttachment);
        Directory.Exists(_directory).Should().BeFalse();
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("text/html")]
    public async Task Zip_epub_bytes_with_forged_supported_mime_are_rejected_and_cleaned(string mediaType)
    {
        byte[] zip = [0x50, 0x4b, 0x03, 0x04, 0, 0, 0, 0];
        using MemoryStream source = new(zip);
        Result<StagedUpload> result = await new UploadStagingService(_directory).StageAsync(source,
            new UploadDescription("forged.pdf", mediaType, zip.Length));

        result.ErrorCode.Should().Be(UploadErrors.UnsupportedAttachment);
        Directory.GetFiles(_directory).Should().BeEmpty();
    }

    [Fact]
    public async Task Mime_mismatch_cleans_staging_and_releases_capacity()
    {
        UploadStagingService service = new(_directory, maxConcurrent: 1);
        using MemoryStream bad = new("not a PDF"u8.ToArray());
        Result<StagedUpload> failed = await service.StageAsync(bad,
            new UploadDescription("bad.pdf", "application/pdf", bad.Length));
        failed.ErrorCode.Should().Be(UploadErrors.MimeMismatch);
        Directory.GetFiles(_directory).Should().BeEmpty();

        using MemoryStream good = new(Pdf);
        Result<StagedUpload> retry = await service.StageAsync(good,
            new UploadDescription("good.pdf", "application/pdf", Pdf.Length));
        retry.IsSuccess.Should().BeTrue();
        await retry.Value.DisposeAsync();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task Both_early_eof_and_excess_bytes_fail_length_validation(int difference)
    {
        using ChunkedStream source = new(Pdf, 3);
        Result<StagedUpload> result = await new UploadStagingService(_directory).StageAsync(source,
            new UploadDescription("document.pdf", "application/pdf", Pdf.Length + difference));

        result.ErrorCode.Should().Be(UploadErrors.LengthMismatch);
        Directory.GetFiles(_directory).Should().BeEmpty();
    }

    [Fact]
    public async Task Declared_size_over_bound_is_rejected_without_reading_source()
    {
        using MemoryStream source = new(Pdf);
        Result<StagedUpload> result = await new UploadStagingService(_directory, 10).StageAsync(source,
            new UploadDescription("document.pdf", "application/pdf", Pdf.Length));

        result.ErrorCode.Should().Be(UploadErrors.TooLarge);
        source.Position.Should().Be(0);
        Directory.Exists(_directory).Should().BeFalse();
    }

    [Fact]
    public async Task Invalid_hash_is_rejected_before_read_and_mismatched_hash_cleans_file()
    {
        UploadStagingService service = new(_directory);
        using MemoryStream source = new(Pdf);
        UploadDescription description = new("document.pdf", "application/pdf", Pdf.Length, "invalid");
        Result<StagedUpload> invalid = await service.StageAsync(source, description);
        invalid.ErrorCode.Should().Be(UploadErrors.InvalidHash);
        source.Position.Should().Be(0);

        Result<StagedUpload> mismatch = await service.StageAsync(source,
            description with { Sha256 = new string('0', 64) });
        mismatch.ErrorCode.Should().Be(UploadErrors.HashMismatch);
        Directory.GetFiles(_directory).Should().BeEmpty();
    }

    [Fact]
    public async Task Capacity_is_held_until_consumer_releases_lease()
    {
        UploadStagingService service = new(_directory, maxConcurrent: 1);
        using MemoryStream first = new(Pdf);
        Result<StagedUpload> staged = await service.StageAsync(first,
            new UploadDescription("first.pdf", "application/pdf", Pdf.Length));
        staged.IsSuccess.Should().BeTrue();
        try
        {
            using MemoryStream second = new(Pdf);
            Result<StagedUpload> busy = await service.StageAsync(second,
                new UploadDescription("second.pdf", "application/pdf", Pdf.Length));
            busy.ErrorCode.Should().Be(UploadErrors.Busy);
            second.Position.Should().Be(0);
            Directory.GetFiles(_directory).Should().HaveCount(1);
        }
        finally
        {
            await staged.Value.DisposeAsync();
        }

        using MemoryStream retry = new(Pdf);
        Result<StagedUpload> released = await service.StageAsync(retry,
            new UploadDescription("retry.pdf", "application/pdf", Pdf.Length));
        released.IsSuccess.Should().BeTrue();
        await released.Value.DisposeAsync();
    }

    [Fact]
    public async Task Cancellation_while_reading_cleans_file_and_releases_capacity()
    {
        UploadStagingService service = new(_directory, maxConcurrent: 1);
        using PausedStream source = new();
        using CancellationTokenSource cancellation = new();
        Task<Result<StagedUpload>> pending = service.StageAsync(source,
            new UploadDescription("cancelled.pdf", "application/pdf", Pdf.Length), cancellation.Token);
        await source.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        Func<Task> wait = async () => await pending;
        await wait.Should().ThrowAsync<OperationCanceledException>();
        Directory.GetFiles(_directory).Should().BeEmpty();
        using MemoryStream retry = new(Pdf);
        Result<StagedUpload> result = await service.StageAsync(retry,
            new UploadDescription("retry.pdf", "application/pdf", Pdf.Length));
        result.IsSuccess.Should().BeTrue();
        await result.Value.DisposeAsync();
    }

    [Fact]
    public async Task Transport_read_failure_does_not_expose_host_path_or_leave_staging()
    {
        UploadStagingService service = new(_directory);
        using FailedStream source = new();
        Result<StagedUpload> result = await service.StageAsync(source,
            new UploadDescription("failed.pdf", "application/pdf", Pdf.Length));

        result.ErrorCode.Should().Be(UploadErrors.StorageUnavailable);
        result.ErrorMessage.Should().NotContain(_directory).And.NotContain("secret");
        Directory.GetFiles(_directory).Should().BeEmpty();
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    private sealed class ChunkedStream(byte[] bytes, int chunkSize) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], cancellationToken);
        }
    }

    private sealed class PausedStream : MemoryStream
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class FailedStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            throw new IOException("secret host path /private/failed");
        }
    }
}
