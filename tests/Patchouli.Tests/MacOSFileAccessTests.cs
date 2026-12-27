using FluentAssertions;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Files;

namespace Patchouli.Tests;

public sealed class MacOSFileAccessTests
{
    [Theory]
    [InlineData("paper", "pdf", false)]
    [InlineData("paper.txt", "pdf", false)]
    [InlineData("paper", null, false)]
    [InlineData("paper.csl", "pdf", false)]
    [InlineData("paper.pdf", null, true)]
    public async Task Download_checks_permissions_before_content_sniffing(string path, string? kind, bool allowed)
    {
        Result result = await MacOSNativeFileAccessAdapter.AuthorizeDownloadAsync(path, kind,
            requested => Task.FromResult(requested == LocalImportKind.Pdf
                ? Result.Success()
                : Result.Failure("denied", "CSL denied")));
        result.IsSuccess.Should().Be(allowed);
    }

    [Fact]
    public async Task Extensionless_download_with_explicit_kind_requires_both_permissions()
    {
        List<LocalImportKind> checks = [];
        Result result = await MacOSNativeFileAccessAdapter.AuthorizeDownloadAsync("paper", "pdf", requested =>
        {
            checks.Add(requested);
            return Task.FromResult(Result.Success());
        });
        result.IsSuccess.Should().BeTrue();
        checks.Should().Equal(LocalImportKind.Pdf, LocalImportKind.Csl);
    }

    [Fact]
    public void FileSearchRootAuthorizationKinds_contains_tcc_picker()
    {
        FileSearchRootAuthorizationKinds.TccPicker.Should().Be("tcc_picker");
    }

    [Fact]
    public async Task FileSearchRootAccess_accepts_tcc_picker_for_reopen_and_resolve()
    {
        FileSearchRootAccess access = new();
        FileSearchRoot root = new(
            FileSearchRootId.New(),
            LibraryId.New(),
            "/Users/test/Documents/pdfs",
            true,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            FileSearchRootAuthorizationKinds.TccPicker,
            null,
            null,
            null);

        Result<ResolvedFileSearchRoot> reopened = await access.ReopenAsync(root);
        reopened.IsSuccess.Should().BeTrue();
        reopened.Value.AuthorizationKind.Should().Be(FileSearchRootAuthorizationKinds.TccPicker);

        SelectedFileSearchRoot selected = new(
            "/Users/test/Documents/pdfs",
            "avalonia_storage_provider",
            FileSearchRootAuthorizationKinds.TccPicker,
            null,
            null,
            DateTimeOffset.UtcNow);

        Result<ResolvedFileSearchRoot> resolved = await access.ResolveSelectedAsync(selected);
        resolved.IsSuccess.Should().BeTrue();
        resolved.Value.AuthorizationKind.Should().Be(FileSearchRootAuthorizationKinds.TccPicker);
    }

    [Fact]
    public void PortableNativeFileAccessAdapter_classifies_io_exceptions()
    {
        PortableNativeFileAccessAdapter.Classify(new UnauthorizedAccessException("denied"))
            .Should().Be("access_denied");
        PortableNativeFileAccessAdapter.Classify(new DirectoryNotFoundException("missing"))
            .Should().Be("offline");
        PortableNativeFileAccessAdapter.Classify(new FileNotFoundException("missing"))
            .Should().Be("offline");
        PortableNativeFileAccessAdapter.Classify(new IOException("other"))
            .Should().Be("io_error");
    }

    [Fact]
    public async Task MacOSNativeFileAccessAdapter_resolves_finder_alias_with_interop_on_any_host()
    {
        TestMacOSInterop interop = new()
        {
            ResolveResult = new MacOSNativeCallResult(0, "/Volumes/Library/real", "")
        };
        MacOSNativeFileAccessAdapter adapter = new(interop, TimeSpan.FromSeconds(1));

        NativeDirectoryResolution resolution = await adapter.ResolveDirectoryAsync("/Users/test/Finder Alias", default);

        resolution.ResolvedPath.Should().Be("/Volumes/Library/real");
    }

    [Fact]
    public async Task MacOSNativeFileAccessAdapter_classifies_tcc_denial_with_interop_on_any_host()
    {
        TestMacOSInterop interop = new()
        {
            ResolveResult = new MacOSNativeCallResult(-2, null, "TCC denied folder access.")
        };
        MacOSNativeFileAccessAdapter adapter = new(interop, TimeSpan.FromSeconds(1));

        NativeDirectoryResolution resolution = await adapter.ResolveDirectoryAsync("/Users/test/Documents", default);

        resolution.ResolvedPath.Should().BeNull();
        resolution.FailureCode.Should().Be("access_denied");
        resolution.FailureReason.Should().Contain("TCC denied");
    }

    [Fact]
    public async Task MacOSNativeFileAccessAdapter_times_out_when_native_resolve_blocks()
    {
        // Not disposed on purpose: the handler may still run on the abandoned timeout thread
        // after the test finishes, and disposing the gate would race with that access.
        ManualResetEventSlim release = new(false);
        TestMacOSInterop interop = new()
        {
            ResolveHandler = _ =>
            {
                release.Wait();
                return new MacOSNativeCallResult(0, "/late", "");
            }
        };
        MacOSNativeFileAccessAdapter adapter = new(interop, TimeSpan.FromMilliseconds(50));

        NativeDirectoryResolution resolution = await adapter.ResolveDirectoryAsync("/Users/test/wedged", default);
        release.Set();

        resolution.ResolvedPath.Should().BeNull();
        resolution.FailureCode.Should().Be("resolve_timeout");
        resolution.FailureReason.Should().Contain("/Users/test/wedged");
    }

    [Fact]
    public async Task Pending_download_polls_without_starting_again()
    {
        TestMacOSInterop interop = new(new MacOSNativeCallResult(1, null, ""), new MacOSNativeCallResult(2, null, ""));
        MacOSNativeFileAccessAdapter adapter = new(interop, TimeSpan.FromSeconds(1));

        NativeFileMaterialization materialization =
            await adapter.MaterializeFileAsync("/Users/test/iCloud.pdf", default);

        materialization.IsAvailable.Should().BeTrue();
        interop.MaterializeCallCount.Should().Be(1);
    }

    [Theory]
    [InlineData(-4, "icloud_not_downloaded")]
    [InlineData(-3, "not_found")]
    [InlineData(-2, "access_denied")]
    [InlineData(-1, "io_error")]
    public async Task Materialization_preserves_native_failure(int code, string expected)
    {
        TestMacOSInterop interop = new(new MacOSNativeCallResult(code, null, "failure"));
        NativeFileMaterialization result = await new MacOSNativeFileAccessAdapter(interop, TimeSpan.FromSeconds(1))
            .MaterializeFileAsync("paper.pdf", default);
        result.FailureCode.Should().Be(expected);
        result.FailureReason.Should().Be("failure");
    }

    [Fact]
    public async Task Pending_download_reports_failure_during_poll()
    {
        TestMacOSInterop interop = new(new MacOSNativeCallResult(1, null, ""),
            new MacOSNativeCallResult(-4, null, "Offline"));
        MacOSNativeFileAccessAdapter adapter = new(interop, TimeSpan.FromSeconds(1));
        NativeFileMaterialization result = await adapter.MaterializeFileAsync("paper.pdf", default);
        result.IsAvailable.Should().BeFalse();
        result.FailureReason.Should().Be("Offline");
        interop.MaterializeCallCount.Should().Be(1);
    }

    [Fact]
    public void Only_mac_legacy_pdf_markers_map_to_logical_paths()
    {
        FileLocalityClassifier.LogicalPdfPath(".Paper.PDF.icloud").Should()
            .Be(OperatingSystem.IsMacOS() ? "Paper.PDF" : null);
        FileLocalityClassifier.LogicalPdfPath("Paper.pdf.icloud").Should().BeNull();
        FileLocalityClassifier.LogicalPdfPath(".Paper.txt.icloud").Should().BeNull();
    }

    [Fact]
    public async Task MacOSNativeFileAccessAdapter_times_out_when_native_materialize_blocks()
    {
        // Not disposed on purpose: the handler may still run on the abandoned timeout thread
        // after the test finishes, and disposing the gate would race with that access.
        ManualResetEventSlim release = new(false);
        TestMacOSInterop interop = new()
        {
            MaterializeHandler = _ =>
            {
                release.Wait();
                return new MacOSNativeCallResult(0, "/late", "");
            }
        };
        MacOSNativeFileAccessAdapter adapter = new(interop, TimeSpan.FromMilliseconds(50));

        NativeFileMaterialization materialization =
            await adapter.MaterializeFileAsync("/Users/test/stuck.pdf", default);
        release.Set();

        materialization.IsAvailable.Should().BeFalse();
        materialization.FailureCode.Should().Be("icloud_not_downloaded");
    }

    [Fact]
    public async Task FileSearchRootAccess_skips_directory_when_native_resolution_times_out()
    {
        string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"macos-scan-{Guid.NewGuid():N}"))
            .FullName;
        string wedged = Directory.CreateDirectory(Path.Combine(dir, "wedged")).FullName;
        try
        {
            TestFixtures.CopyRealThreePagePdfTo(dir, "available.pdf");
            TestFixtures.CopyRealThreePagePdfTo(wedged, "hidden.pdf");
            // Not disposed on purpose: the handler may still run on the abandoned timeout thread
            // after the test finishes, and disposing the gate would race with that access.
            ManualResetEventSlim release = new(false);
            TestMacOSInterop interop = new()
            {
                ResolveHandler = path =>
                {
                    if (path.StartsWith(wedged, StringComparison.OrdinalIgnoreCase))
                    {
                        release.Wait();
                    }

                    return new MacOSNativeCallResult(0, path, "");
                }
            };
            FileSearchRootAccess access =
                new(new MacOSNativeFileAccessAdapter(interop, TimeSpan.FromMilliseconds(50)));
            ResolvedFileSearchRoot root = new(dir, dir, "test", FileSearchRootAuthorizationKinds.None);

            FileSearchRootScanResult scan = await access.ScanPdfAsync(root);
            release.Set();

            scan.Candidates.Should().ContainSingle(candidate => candidate.FileName == "available.pdf");
            scan.SkippedDirectories.Should().ContainSingle(issue => issue.Code == "resolve_timeout");
            scan.ScanStatus.Should().Be(FileSearchRootScanStatuses.Partial);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class TestMacOSInterop(params MacOSNativeCallResult[] materializeResults) : IMacOSFileSystemInterop
    {
        private readonly Queue<MacOSNativeCallResult> _materializeResults = new(materializeResults);

        public MacOSNativeCallResult ResolveResult { get; init; } = new(0, "/resolved", "");
        public Func<string, MacOSNativeCallResult>? ResolveHandler { get; init; }
        public Func<string, MacOSNativeCallResult>? MaterializeHandler { get; init; }
        public int MaterializeCallCount { get; private set; }

        public MacOSNativeCallResult ResolvePath(string path)
        {
            return ResolveHandler?.Invoke(path) ?? ResolveResult;
        }

        public MacOSNativeCallResult MaterializeFile(string path)
        {
            MaterializeCallCount++;
            return FileStatus(path);
        }

        public MacOSNativeCallResult FileStatus(string path)
        {
            if (MaterializeHandler is not null)
            {
                return MaterializeHandler(path);
            }

            return _materializeResults.Count == 0
                ? new MacOSNativeCallResult(0, path, "")
                : _materializeResults.Count > 1
                    ? _materializeResults.Dequeue()
                    : _materializeResults.Peek();
        }
    }
}
