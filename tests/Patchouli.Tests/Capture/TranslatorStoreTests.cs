using System.IO.Compression;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Host.ZoteroConnector;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests.Capture;

public sealed class TranslatorStoreTests
{
    [Fact]
    public async Task Store_filters_installs_updates_and_prunes_dependencies_without_losing_official_entries()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        TranslatorRegistry registry = new(context.SearchRoot);
        using TranslatorFeed feed = new();
        TranslatorStore store = new(registry, feed.CreateClient);
        using TranslatorStoreSettingsViewModel page = new(() => Task.FromResult<IDeviceTranslatorStore>(store));
        await page.LoadAsync();
        page.Query = "知网";
        await page.Rows.Single().InstallCommand.ExecuteAsync();
        page.Status.Should().BeEmpty();
        page.Query = "";
        page.InstallFilters[2].SelectCommand.Execute(null);
        page.Rows.Should().BeEmpty();
        page.InstallFilters[1].SelectCommand.Execute(null);
        page.Rows.Should().HaveCount(2);
        page.Rows.Single(row => row.IsDependency).CanRemove.Should().BeFalse();
        string? hash = registry.Current.Hash;
        hash.Should().NotBeNullOrEmpty();
        TranslatorRegistry reloaded = new(context.SearchRoot);
        reloaded.Current.Hash.Should().Be(hash);
        reloaded.Current.State.Scripts.Should().HaveCount(2);

        feed.Version = "2026-01-02 00:00:00";
        await page.LoadAsync();
        page.Query = "cnki";
        page.Rows.Single().CanInstall.Should().BeTrue();
        feed.FailArchive = true;
        await page.Rows.Single().InstallCommand.ExecuteAsync();
        page.Status.Should().NotBeEmpty();
        registry.Current.Hash.Should().Be(hash);
        feed.FailArchive = false;
        await page.Rows.Single().InstallCommand.ExecuteAsync();
        registry.Current.Hash.Should().NotBe(hash);
        page.Rows.Single().CanInstall.Should().BeFalse();
        await page.Rows.Single().RemoveCommand.ExecuteAsync();
        page.Rows.Should().BeEmpty();
        registry.Current.State.Scripts.Should().BeEmpty();
        registry.Current.Metadata.Should().Contain("Official").And.NotContain("CNKI");
    }

    [Fact]
    public async Task Refresh_preserves_installs_and_removals_made_by_another_host()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        using TranslatorFeed feed = new();
        TranslatorStore desktop = new(new TranslatorRegistry(context.SearchRoot), feed.CreateClient);
        TranslatorStore headless = new(new TranslatorRegistry(context.SearchRoot), feed.CreateClient);
        IReadOnlyList<TranslatorListing> entries = await desktop.RefreshAsync(default);
        await desktop.InstallAsync(entries.Single(entry => entry.FileName == "Refer.js"), default);
        headless.Installed.Should().ContainSingle();
        await desktop.InstallAsync(entries.Single(entry => entry.FileName == "CNKI.js"), default);
        await headless.RefreshAsync(default);
        headless.Installed.Should().HaveCount(2);
        await desktop.RemoveAsync("CNKI.js", default);
        await headless.RefreshAsync(default);
        new TranslatorRegistry(context.SearchRoot).Current.State.Scripts.Should().ContainSingle()
            .Which.Listing.FileName.Should().Be("Refer.js");
    }

    [Fact]
    public async Task Explicitly_installed_dependency_survives_parent_removal()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        using TranslatorFeed feed = new();
        TranslatorStore store = new(new TranslatorRegistry(context.SearchRoot), feed.CreateClient);
        using TranslatorStoreSettingsViewModel page = new(() => Task.FromResult<IDeviceTranslatorStore>(store));
        await page.LoadAsync();
        page.Query = "CNKI";
        await page.Rows.Single().InstallCommand.ExecuteAsync();
        page.Query = "Refer";
        page.Rows.Single().CanInstall.Should().BeTrue();
        await page.Rows.Single().InstallCommand.ExecuteAsync();
        page.Rows.Single().CanRemove.Should().BeTrue();
        page.Query = "CNKI";
        await page.Rows.Single().RemoveCommand.ExecuteAsync();
        store.Installed.Single().IsDependency.Should().BeFalse();
    }
}

internal sealed class TranslatorFeed : HttpMessageHandler
{
    public const string WebId = "9b2409a0-34b1-480c-a9e0-1bda74eadcd7";
    private const string ImportId = "7b6b135a-ed39-4d90-8e38-65516671c5bc";
    public string Version { get; set; } = "2026-01-01 00:00:00";
    public bool FailOfficial { get; set; }
    public string OfficialLabel { get; set; } = "Official";
    public bool FailArchive { get; set; }

    public HttpClient CreateClient()
    {
        return new HttpClient(this, false);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        string catalog = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["CNKI.js"] = new { label = "中国知网", lastUpdated = Version },
            ["Refer.js"] = new { label = "Refer", lastUpdated = Version }
        });
        byte[] body = request.RequestUri!.Host switch
        {
            "repo.zotero.org" when FailOfficial => throw new HttpRequestException(),
            "repo.zotero.org" => System.Text.Encoding.UTF8.GetBytes(
                $$"""[{"translatorID":"legacy-id","translatorType":4,"label":"{{OfficialLabel}}","lastUpdated":"2020-01-01 00:00:00"},{"translatorID":"9b2409a0-34b1-480c-a9e0-1bda74eadcd7","translatorType":4,"label":"Original","lastUpdated":"2020-01-01 00:00:00"}]"""),
            "raw.githubusercontent.com" => System.Text.Encoding.UTF8.GetBytes(catalog),
            "codeload.github.com" => FailArchive ? [] : BuildArchive(catalog),
            _ => throw new InvalidOperationException()
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }

    private byte[] BuildArchive(string catalog)
    {
        using MemoryStream output = new();
        using (ZipArchive archive = new(output, ZipArchiveMode.Create, true))
        {
            void Write(string name, string text)
            {
                using StreamWriter writer = new(archive.CreateEntry("translators_CN-master/" + name).Open());
                writer.Write(text);
            }

            Write("data/translators.json", catalog);
            Write("CNKI.js", JsonSerializer.Serialize(new
                                 { translatorID = WebId, translatorType = 4, label = "CNKI", lastUpdated = Version }) +
                             $"\ntranslator.setTranslator('{ImportId}');");
            Write("Refer.js",
                JsonSerializer.Serialize(new
                    { translatorID = ImportId, translatorType = 1, label = "Refer", lastUpdated = Version }));
        }

        return output.ToArray();
    }
}
