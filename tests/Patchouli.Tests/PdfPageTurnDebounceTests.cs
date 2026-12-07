using System.Collections.Concurrent;
using Avalonia.Headless;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Results;
using Patchouli.UI;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Settings;
using Patchouli.UseCases.Media;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
public sealed class PdfPageTurnDebounceTests(AvaloniaSharedSessionFixture headless) : IDisposable
{
    private readonly TemporaryAppSettingsFile _settings = new();

    public void Dispose()
    {
        _settings.Dispose();
    }

    [Fact]
    public async Task PageTurnDebounceMs_persists_clamps_and_round_trips_through_appearance_settings()
    {
        PatchouliAppSettings defaults = PatchouliAppSettings.Load(_settings.Path);
        defaults.Ui.PageTurnDebounceMs.Should().Be(UiPreferences.DefaultPageTurnDebounceMs);

        UiPreferences.NormalizePageTurnDebounceMs(-50).Should().Be(UiPreferences.MinPageTurnDebounceMs);
        UiPreferences.NormalizePageTurnDebounceMs(5000).Should().Be(UiPreferences.MaxPageTurnDebounceMs);

        await headless.Session.Dispatch(async () =>
        {
            MainWindowViewModel vm = new(settingsPath: _settings.Path)
            {
                RuntimeDatabasePath = _settings.CreateDatabasePath("debounce-settings")
            };
            try
            {
                AppearanceSettingsViewModel appearance = vm.Settings.AppearanceSettings;
                appearance.PageTurnDebounceMs.Should().Be(UiPreferences.DefaultPageTurnDebounceMs);

                appearance.PageTurnDebounceMs = 180;
                appearance.IsDirty.Should().BeTrue();
                await appearance.SaveAsync();
                appearance.IsDirty.Should().BeFalse();

                PatchouliAppSettings reloaded = PatchouliAppSettings.Load(_settings.Path);
                reloaded.Ui.PageTurnDebounceMs.Should().Be(180);

                appearance.PageTurnDebounceMs = 0;
                await appearance.SaveAsync();
                PatchouliAppSettings.Load(_settings.Path).Ui.PageTurnDebounceMs.Should().Be(0);
            }
            finally
            {
                await vm.ShutdownAsync();
            }

            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Rapid_page_turns_coalesce_to_final_page_when_debounce_is_enabled()
    {
        await headless.Session.Dispatch(async () =>
        {
            MainWindowViewModel vm = new(settingsPath: _settings.Path)
            {
                RuntimeDatabasePath = _settings.CreateDatabasePath("debounce-rapid")
            };
            try
            {
                await vm.SavePageTurnDebounceImmediatelyAsync(140);
                string pdf = Path.Combine(Path.GetDirectoryName(_settings.Path)!, $"debounce-{Guid.NewGuid():N}.pdf");
                File.Copy(TestFixtures.RealThreePagePdf, pdf);
                await vm.OpenDatabaseCommand.ExecuteAsync();
                await vm.Library.CreateCommand.ExecuteAsync();
                Host.Composition.HostServices services = await vm.ServicesAsync();
                PdfImportResult imported =
                    await services.PdfImport.ImportPdfAsync(new PdfImportRequest(pdf, "Debounce Book", null, 3));
                imported.Success.Should().BeTrue(imported.ErrorMessage);
                await vm.Shell.RefreshItemsAsync();

                LibraryItemViewModel item = vm.Shell.Items.Single();
                await vm.ShowReadingAsync(item);
                PdfWorkspaceViewModel workspace = (PdfWorkspaceViewModel)vm.ActiveTab!.Content!;

                ConcurrentQueue<PageId> renderedPages = new();
                workspace.PageImagePreviewHandler = (request, _) =>
                {
                    renderedPages.Enqueue(request.PageId);
                    return Task.FromResult(Result<DocumentPageImage>.Success(new DocumentPageImage(
                        request.DocumentId, request.PageId, request.Dpi, 8, 8, 32, 0, 0, 8, 8, 0, 0, "test",
                        new byte[8 * 8 * 4])));
                };

                await workspace.LoadAsync();
                workspace.PageCount.Should().Be(3);
                workspace.PageIndex.Should().Be(0);
                renderedPages.Clear();

                Task t1 = workspace.NextPageCommand.ExecuteAsync();
                Task t2 = workspace.NextPageCommand.ExecuteAsync();

                workspace.PageIndex.Should().Be(2,
                    "page index updates immediately while rapid clicks coalesce during debounce");

                await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(10));

                renderedPages.Should().ContainSingle(
                    "intermediate skipped pages must not be rendered during the debounce window");
                workspace.PageIndex.Should().Be(2);

                if (!string.IsNullOrWhiteSpace(item.DocumentInstanceId))
                {
                    await services.PageRenders.ReleaseDocumentSessionAsync(
                        DocumentInstanceId.Parse(item.DocumentInstanceId));
                }
            }
            finally
            {
                await vm.ShutdownAsync();
            }

            return true;
        }, CancellationToken.None);
    }
}
