using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Patchouli.Core.Results;
using Patchouli.Core.Update;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.Update;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

/// <summary>
/// Row7 (issue #84) device update-files contract: the pre-session stale sweep and the
/// dismissal delete forward to the SAME existing UpdateDownloader workers through the
/// static HostServices composition. No HostServices instance, Library session,
/// ServicesAsync or database exists in these tests; only the downloader's own
/// patchouli-update-* temp pattern is ever touched.
/// </summary>
public sealed class UpdateFilesDeviceContractTests : IDisposable
{
    private const string AssetUrl = "https://example.test/Patchouli.NET-0.3.13-linux-x64.AppImage";

    private readonly byte[] _payload = Encoding.UTF8.GetBytes(new string('x', 4096));
    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (string path in _files)
        {
            TryDelete(path);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best effort; the next startup sweep will pick it up.
        }
    }

    private string CreateDownloadFile(DateTimeOffset? lastWriteUtc = null)
    {
        string path = Path.Combine(Path.GetTempPath(),
            $"patchouli-update-row7contract-{Guid.NewGuid():N}.bin");
        File.WriteAllText(path, "device-update-fixture");
        if (lastWriteUtc.HasValue)
        {
            File.SetLastWriteTimeUtc(path, lastWriteUtc.Value.UtcDateTime);
        }

        _files.Add(path);
        return path;
    }

    [Fact]
    public void Pre_session_cleanup_deletes_only_stale_downloads_without_a_HostServices_instance()
    {
        typeof(HostServices).GetProperty(nameof(HostServices.DeviceUpdateFiles),
            BindingFlags.Public | BindingFlags.Static).Should().NotBeNull(
            "startup cleanup runs before Library composition and must not acquire a session");
        IDeviceUpdateFiles device = HostServices.DeviceUpdateFiles;
        string stale = CreateDownloadFile(DateTimeOffset.UtcNow - TimeSpan.FromDays(8));
        string fresh = CreateDownloadFile();
        string unrelated = Path.Combine(Path.GetTempPath(),
            $"patchouli-other-row7contract-{Guid.NewGuid():N}.bin");
        File.WriteAllText(unrelated, "not-a-download");
        File.SetLastWriteTimeUtc(unrelated,
            (DateTimeOffset.UtcNow - TimeSpan.FromDays(30)).UtcDateTime);
        _files.Add(unrelated);

        device.CleanupStaleDownloads();

        File.Exists(stale).Should().BeFalse();
        File.Exists(fresh).Should().BeTrue("a download inside the retention window is kept");
        File.Exists(unrelated).Should().BeTrue("files outside the downloader pattern are kept");
        _files.Remove(stale);
    }

    [Fact]
    public async Task Producer_delivered_download_survives_while_fresh_and_is_swept_once_stale()
    {
        IDeviceUpdateFiles device = HostServices.DeviceUpdateFiles;
        Result<VerifiedDownload> delivered = await Producer().DownloadAsync(Asset());
        delivered.IsSuccess.Should().BeTrue();
        _files.Add(delivered.Value.FilePath);

        device.CleanupStaleDownloads();
        File.Exists(delivered.Value.FilePath).Should().BeTrue(
            "a fresh verified download stays available for a later manual install");

        File.SetLastWriteTimeUtc(delivered.Value.FilePath,
            (DateTimeOffset.UtcNow - TimeSpan.FromDays(8)).UtcDateTime);
        device.CleanupStaleDownloads();
        File.Exists(delivered.Value.FilePath).Should().BeFalse(
            "the backdated producer path is removed by the pre-session sweep");
    }

    [Fact]
    public async Task Delete_download_removes_exactly_the_producer_delivered_path()
    {
        Result<VerifiedDownload> delivered = await Producer().DownloadAsync(Asset());
        delivered.IsSuccess.Should().BeTrue();
        string deliveredPath = delivered.Value.FilePath;
        string untouched = CreateDownloadFile();

        HostServices.DeviceUpdateFiles.DeleteDownload(deliveredPath);

        File.Exists(deliveredPath).Should().BeFalse();
        File.Exists(untouched).Should().BeTrue("the dismissal delete touches no other download");
    }

    [Fact]
    public void Delete_download_is_best_effort_for_null_blank_and_missing_paths()
    {
        IDeviceUpdateFiles device = HostServices.DeviceUpdateFiles;
        string existing = CreateDownloadFile();

        Action dismiss = () =>
        {
            device.DeleteDownload(null);
            device.DeleteDownload(string.Empty);
            device.DeleteDownload("   ");
            device.DeleteDownload(Path.Combine(Path.GetTempPath(),
                $"patchouli-update-row7contract-missing-{Guid.NewGuid():N}.bin"));
        };
        dismiss.Should().NotThrow("dismissal cleanup is best-effort and never throws");
        File.Exists(existing).Should().BeTrue();
    }

    private ReleaseAssetInfo Asset()
    {
        return new ReleaseAssetInfo("Patchouli.NET-0.3.13-linux-x64.AppImage", AssetUrl, _payload.Length,
            ChecksumSidecarStatus.Present);
    }

    /// <summary>The existing producer: the real downloader writes a verified temp installer.</summary>
    private UpdateDownloader Producer()
    {
        string sidecar = Convert.ToHexString(SHA256.HashData(_payload));
        return new UpdateDownloader(new HttpClient(new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri.EndsWith(".sha256", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{sidecar}  Patchouli.NET-0.3.13-linux-x64.AppImage")
                };
            }

            ByteArrayContent content = new(_payload);
            content.Headers.ContentLength = _payload.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        })));
    }

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }
}
