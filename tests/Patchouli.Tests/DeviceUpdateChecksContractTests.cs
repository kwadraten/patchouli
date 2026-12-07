using System.Net;
using FluentAssertions;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Core.Update;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.Update;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class DeviceUpdateChecksContractTests(AvaloniaSharedSessionFixture headless)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_checks_and_settings_work_without_local_services(bool remote)
    {
        using TemporaryAppSettingsFile profile = new();
        await using RemoteCatalogSessionTests.Peer? peer = remote
            ? await RemoteCatalogSessionTests.Peer.CreateAsync()
            : null;
        string localPath = profile.CreateDatabasePath("device-update-checks");
        FixedClock clock = new(new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero));
        int releaseRequests = 0;
        HostInfrastructureOptions infrastructure = new()
        {
            Clock = clock,
            HttpHandlerFactory = purpose => new ReleaseApiHandler(purpose, _ =>
            {
                Interlocked.Increment(ref releaseRequests);
                return Task.FromResult(EmptyReleaseList());
            })
        };
        (_, IUpdateCheckSettingsService settings) = HostServices.CreateDeviceUpdateChecks(profile.Path, infrastructure);
        (await settings.SaveAutoCheckAsync(false)).IsSuccess.Should().BeTrue();

        await headless.Session.Dispatch<bool>(async () =>
        {
            RecordingDialogs dialogs = new();
            await using MainWindowViewModel main = new(settingsPath: profile.Path, dialogs: dialogs,
                infrastructure: infrastructure);
            main.RuntimeDatabasePath = localPath;
            if (peer is not null)
            {
                await main.OpenRemoteLibraryAsync(
                    new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token));
            }

            main.IsRemoteSession.Should().Be(remote);
            using UpdateSettingsViewModel section = new(main);
            await section.LoadAsync();
            section.AutoCheckEnabled.Should().BeFalse();
            section.LastCheckText.Should().Be("尚未检查");
            section.Status.Should().BeEmpty();

            IDeviceUpdateChecks checks = await main.DeviceUpdateChecksAsync();
            (await main.DeviceUpdateChecksAsync()).Should().BeSameAs(checks);
            (await checks.CheckForUpdatesAsync(false)).Status.Should().Be(DeviceUpdateCheckStatus.AutoCheckDisabled);
            Volatile.Read(ref releaseRequests).Should().Be(0);

            await section.CheckForUpdatesCommand.ExecuteAsync();
            dialogs.Shown.OfType<InfoDialogViewModel>().Should().ContainSingle().Which.Message
                .Should().Be("未找到正式版本发布信息。");
            (await settings.GetSettingsAsync()).Value.LastCheckUtc.Should().Be(clock.UtcNow);

            await section.LoadAsync();
            section.LastCheckText.Should().Be($"上次检查：{clock.UtcNow.ToLocalTime():yyyy-MM-dd HH:mm}");
            TaskCompletionSource<SettingsSaveState> saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
            section.PropertyChanged += (sender, change) =>
            {
                if (sender is UpdateSettingsViewModel vm && change.PropertyName == nameof(UpdateSettingsViewModel.SaveState)
                    && vm.SaveState != SettingsSaveState.Saving)
                {
                    saved.TrySetResult(vm.SaveState);
                }
            };
            section.AutoCheckEnabled = true;
            (await saved.Task.WaitAsync(Deadline)).Should().Be(SettingsSaveState.Saved, section.Status);
            (await settings.GetSettingsAsync()).Value.Should().Be(new UpdateCheckSettings(true, clock.UtcNow));
            (await checks.CheckForUpdatesAsync(false)).Status.Should().Be(DeviceUpdateCheckStatus.SkippedRecently);
            Volatile.Read(ref releaseRequests).Should().Be(1);
            main.HasOpenRuntimeDatabase.Should().BeFalse();
            return true;
        }, CancellationToken.None);

        File.Exists(localPath).Should().BeFalse();
    }

    [Fact]
    public async Task Device_check_and_download_share_the_same_single_flight_gate()
    {
        using TemporaryAppSettingsFile profile = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (IDeviceUpdateChecks checks, _) = HostServices.CreateDeviceUpdateChecks(profile.Path,
            new HostInfrastructureOptions
            {
                HttpHandlerFactory = purpose => new ReleaseApiHandler(purpose, async token =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                    return EmptyReleaseList();
                })
            });

        using CancellationTokenSource deadline = new(Deadline);
        Task<DeviceUpdateCheckOutcome> first = checks.CheckForUpdatesAsync(true, deadline.Token);
        DeviceUpdateCheckOutcome completed;
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            (await checks.CheckForUpdatesAsync(true, deadline.Token)).Status.Should()
                .Be(DeviceUpdateCheckStatus.AlreadyRunning);

            ReleaseAssetInfo asset = new("Patchouli-setup.exe", "https://example.test/update.exe", 42);
            Result<VerifiedDownload> download = await HostServices.DownloadDeviceUpdateAsync(checks, asset,
                new Progress<UpdateDownloadProgress>(), deadline.Token);
            download.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        }
        finally
        {
            release.TrySetResult();
            completed = await first;
        }

        completed.Status.Should().Be(DeviceUpdateCheckStatus.UpToDate);
    }

    private static HttpResponseMessage EmptyReleaseList()
    {
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
    }

    private sealed class ReleaseApiHandler(
        HostHttpPurpose purpose,
        Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            purpose.Should().Be(HostHttpPurpose.UpdateApi);
            request.RequestUri.Should().Be(new Uri($"{GitHubReleaseSource.ReleasesApiUrl}?per_page=100"));
            return respond(token);
        }
    }

    private sealed class RecordingDialogs : IDialogService
    {
        public List<object> Shown { get; } = [];

        public Task ShowDialogAsync(object viewModel)
        {
            Shown.Add(viewModel);
            return Task.CompletedTask;
        }

        public Task<TResult?> ShowDialogAsync<TResult>(object viewModel)
        {
            Shown.Add(viewModel);
            return Task.FromResult(default(TResult?));
        }
    }
}
