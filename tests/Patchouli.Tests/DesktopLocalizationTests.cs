using System;
using System.Collections;
using System.Globalization;
using System.Resources;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using FluentAssertions;
using Patchouli.UI;
using Patchouli.UI.Controls;
using Patchouli.UI.Localization;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.UI.ViewModels.Settings;
using Patchouli.UI.Views;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
public sealed class DesktopLocalizationTests(AvaloniaSharedSessionFixture headless)
{
    [Theory]
    [InlineData(null, "system")]
    [InlineData("", "system")]
    [InlineData("system", "system")]
    [InlineData("de", "system")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh", "zh-CN")]
    [InlineData("en-GB", "en")]
    [InlineData("EN", "en")]
    public void Language_is_normalized_when_loading_settings(string? language, string expected)
    {
        using TemporaryAppSettingsFile settings = new();
        string ui = language is null ? "{}" : $$"""{"Language":"{{language}}"}""";
        File.WriteAllText(settings.Path, $$"""{"Ui":{{ui}}}""");
        PatchouliAppSettings.Load(settings.Path).Ui.Language.Should().Be(expected);
    }

    [Theory]
    [InlineData("system", "en-GB", "en")]
    [InlineData("system", "zh-TW", "zh-CN")]
    [InlineData("system", "fr-FR", "zh-CN")]
    [InlineData("zh-CN", "en-US", "zh-CN")]
    [InlineData("en", "zh-CN", "en")]
    public void Only_system_preference_tracks_the_system_ui_culture(
        string preference, string systemLanguage, string expected)
    {
        UiText.ResolveLanguage(preference, CultureInfo.GetCultureInfo(systemLanguage)).Should().Be(expected);
    }

    [Theory]
    [InlineData("system", "en-US", "zh_CN:en", "zh-CN")]
    [InlineData("system", "zh-CN", "fr_FR:en_GB.UTF-8:zh", "en")]
    [InlineData("system", "en-US", "zh-Hant:en_US", "zh-CN")]
    [InlineData("system", "en-GB", "de:fr", "en")]
    [InlineData("system", "zh-CN", "", "zh-CN")]
    [InlineData("en", "zh-CN", "zh_CN", "en")]
    [InlineData("zh-CN", "en-US", "en_US", "zh-CN")]
    public void Linux_language_list_takes_precedence_over_locale_only_for_system_preference(
        string preference, string locale, string languages, string expected)
    {
        UiText.ResolveLanguage(preference, CultureInfo.GetCultureInfo(locale), languages).Should().Be(expected);
    }

    [Fact]
    public async Task Display_language_supports_discard_save_and_restart()
    {
        using TemporaryAppSettingsFile settings = new();
        using IDisposable scope = UiCultureScope.Enter("zh-CN");
        await using MainWindowViewModel main = new(settingsPath: settings.Path);
        AppearanceSettingsViewModel display = main.Settings.AppearanceSettings;
        SettingsSearchIndex.Entries.Single(entry => entry.CardAnchorId == "appearance_language")
            .DisplayPath.Should().Be("显示 › 主题与阅读 › 界面语言");
        display.SelectedLanguage.Id.Should().Be("system");
        display.SelectedLanguage.DisplayName.Should().Be("跟随系统");
        UiLanguageOption english = display.AvailableLanguages.Single(option => option.Id == "en");
        display.SelectedLanguage = english;
        display.IsDirty.Should().BeTrue();
        await display.DiscardAsync();
        display.SelectedLanguage.Id.Should().Be("system");
        display.SelectedLanguage = english;
        await display.SaveAsync();
        display.IsDirty.Should().BeFalse();
        UiText.Get("InterfaceLanguage").Should().Be("界面语言");
        SettingsLoadResult<PatchouliAppSettings> startup = PatchouliAppSettings.LoadWithResult(settings.Path);
        startup.Settings.Ui.Language.Should().Be("en");
        await using MainWindowViewModel reopened = new(settingsPath: settings.Path, startupSettings: startup);
        AppearanceSettingsViewModel restored = reopened.Settings.AppearanceSettings;
        restored.SelectedLanguage.Id.Should().Be("en");
        restored.SelectedLanguage = restored.AvailableLanguages.Single(option => option.Id == "system");
        await restored.SaveAsync();
        string preference = PatchouliAppSettings.Load(settings.Path).Ui.Language;
        preference.Should().Be("system");
        UiText.ResolveLanguage(preference, CultureInfo.GetCultureInfo("zh-CN")).Should().Be("zh-CN");
        UiText.ResolveLanguage(preference, CultureInfo.GetCultureInfo("en-US")).Should().Be("en");
    }

    [Fact]
    public void Restart_launches_only_the_desktop_entry_point()
    {
        UI.Program.CreateRestartCommand("Patchouli.UI.exe").ArgumentList.Should().BeEmpty();
        UI.Program.CreateRestartCommand("Patchouli.UI").ArgumentList.Should().BeEmpty();
        UI.Program.CreateRestartCommand("dotnet").ArgumentList.Should().Equal(typeof(App).Assembly.Location);
        UI.Program.CreateRestartCommand("dotnet.exe").ArgumentList.Should().Equal(typeof(App).Assembly.Location);
    }

    [Theory]
    [InlineData("zh-CN", "en", "立即重启 / Restart now", "稍后重启 / Later", false)]
    [InlineData("en", "zh-CN", "Restart now / 立即重启", "Later / 稍后重启", true)]
    public async Task Auto_save_prompts_in_both_languages_and_only_restarts_on_confirmation(
        string current, string target, string restart, string later, bool confirm)
    {
        await headless.Session.Dispatch<bool>(async () =>
        {
            using TemporaryAppSettingsFile file = new();
            using IDisposable scope = UiCultureScope.Enter(current);
            RestartDialogs dialogs = new();
            dialogs.Register<ConfirmDialogViewModel, ConfirmDialog>();
            await using MainWindowViewModel main = new(settingsPath: file.Path, dialogs: dialogs);
            MainWindow window = new(main, true, () => Task.FromResult(true));
            dialogs.Owner = window;
            TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Show();
            try
            {
                AppearanceSettingsViewModel display = main.Settings.AppearanceSettings;
                display.SelectedLanguage = display.AvailableLanguages.Single(option => option.Id == current);
                await display.SaveAsync();
                window.OwnedWindows.OfType<ConfirmDialog>().Should().BeEmpty();
                main.Settings.EnableAutoSave();
                display.SelectedLanguage = display.AvailableLanguages.Single(option => option.Id == target);
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
                while (!window.OwnedWindows.OfType<ConfirmDialog>().Any())
                {
                    await Task.Delay(20, timeout.Token);
                }

                PatchouliAppSettings.Load(file.Path).Ui.Language.Should().Be(target);
                ConfirmDialog dialog = window.OwnedWindows.OfType<ConfirmDialog>().Single();
                ConfirmDialogViewModel model = dialog.DataContext.Should().BeOfType<ConfirmDialogViewModel>().Subject;
                dialog.Title.Should().Contain("界面语言已更改").And.Contain("Interface language changed");
                model.Message.Should().Contain("立即重启").And.Contain("Restart Patchouli now");
                dialog.GetLogicalDescendants().OfType<Button>().Where(button => button.IsVisible)
                    .Select(button => button.Content).Should().Equal(later, restart);
                CultureInfo.CurrentUICulture.Name.Should().Be(current);
                window.RestartRequested.Should().BeFalse();
                if (confirm)
                {
                    model.ConfirmCommand.Execute(null);
                    await closed.Task.WaitAsync(timeout.Token);
                    window.RestartRequested.Should().BeTrue();
                }
                else
                {
                    model.CancelCommand.Execute(null);
                    await display.SaveAsync();
                    window.OwnedWindows.OfType<ConfirmDialog>().Should().BeEmpty();
                    window.RestartRequested.Should().BeFalse();
                    window.IsVisible.Should().BeTrue();
                    PatchouliAppSettings.Load(file.Path).Ui.Language.Should().Be(target);
                }
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.RequestExit();
                }
            }

            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Language_notification_requires_a_successful_change_and_survives_a_failed_save()
    {
        using TemporaryAppSettingsFile file = new();
        await using MainWindowViewModel main = new(settingsPath: file.Path);
        AppearanceSettingsViewModel display = main.Settings.AppearanceSettings;
        List<string> changes = [];
        main.LanguageSaved += changes.Add;
        display.SelectedLanguage = display.AvailableLanguages.Single(option => option.Id == "en");
        await display.DiscardAsync();
        changes.Should().BeEmpty();
        display.SelectedLanguage = display.AvailableLanguages.Single(option => option.Id == "en");
        File.Move(file.Path, file.Path + ".bak");
        Directory.CreateDirectory(file.Path);
        await display.SaveAsync();
        display.SaveState.Should().Be(SettingsSaveState.Failed);
        changes.Should().BeEmpty();
        Directory.Delete(file.Path);
        File.Move(file.Path + ".bak", file.Path);
        await display.SaveAsync();
        await display.SaveAsync();
        changes.Should().Equal("en");
        display.SelectedLanguage = display.AvailableLanguages.Single(option => option.Id == "system");
        await display.SaveAsync();
        changes.Should().Equal("en", "system");
    }

    private sealed class RestartDialogs : DialogService
    {
        public Window? Owner { get; set; }

        protected override Window? GetMainWindow()
        {
            return Owner;
        }
    }

    [Fact]
    public async Task English_display_page_binds_the_language_selector()
    {
        await headless.Session.Dispatch<bool>(async () =>
        {
            using TemporaryAppSettingsFile settings = new();
            using IDisposable scope = UiCultureScope.Enter("en");
            await using MainWindowViewModel main = new(settingsPath: settings.Path);
            await main.OpenSettingsAsync("appearance");
            main.Settings.ActiveCategory.Title.Should().Be("Display");
            SettingsSearchIndex.Entries.Single(entry => entry.CardAnchorId == "appearance_language")
                .DisplayPath.Should().Be("Display › Theme and reading › Interface language");
            SettingsPage page = new() { DataContext = main.Settings };
            Window window = new() { Content = page, Width = 1200, Height = 800 };
            try
            {
                window.Show();
                window.UpdateLayout();
                SettingsCard card = page.GetVisualDescendants().OfType<SettingsCard>()
                    .Single(candidate => candidate.AnchorId == "appearance_language");
                card.Title.Should().Be("Interface language");
                card.Hint.Should().Contain("Restart");
                ComboBox selector = card.GetVisualDescendants().OfType<ComboBox>().Single();
                selector.SelectedIndex.Should().Be(0);
                main.Settings.AppearanceSettings.SelectedLanguage.DisplayName.Should().Be("Use system setting");
                selector.SelectedIndex = 2;
                main.Settings.AppearanceSettings.SelectedLanguage.Id.Should().Be("en");
                selector.SelectedIndex = 1;
                main.Settings.AppearanceSettings.SelectedLanguage.Id.Should().Be("zh-CN");
                selector.SelectedIndex = 0;
                main.Settings.AppearanceSettings.SelectedLanguage.Id.Should().Be("system");
            }
            finally
            {
                window.Close();
            }

            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("Patchouli.UI.Localization.UiText")]
    [InlineData("Patchouli.Reading.ReadingText")]
    public void English_satellite_matches_neutral_keys_and_format_arguments(string resource)
    {
        ResourceManager manager = new(resource, resource.StartsWith("Patchouli.Reading.", StringComparison.Ordinal)
            ? typeof(Reading.ReadingView).Assembly
            : typeof(UiText).Assembly);
        ResourceSet neutral = manager.GetResourceSet(CultureInfo.InvariantCulture, true, false)!;
        ResourceSet english = manager.GetResourceSet(CultureInfo.GetCultureInfo("en"), true, false)!;
        english.Cast<DictionaryEntry>().Select(entry => entry.Key).Should()
            .BeEquivalentTo(neutral.Cast<DictionaryEntry>().Select(entry => entry.Key));
        foreach (DictionaryEntry entry in neutral)
        {
            string key = (string)entry.Key;
            string translation = english.GetString(key)!;
            translation.Should().NotBeNullOrWhiteSpace(key);
            string source = (string)entry.Value!;
            string[] expected = Arguments(source);
            Arguments(translation).Should().BeEquivalentTo(expected, key);
            if (expected.Length > 0)
            {
                System.Text.CompositeFormat.Parse(translation).MinimumArgumentCount.Should()
                    .Be(System.Text.CompositeFormat.Parse(source).MinimumArgumentCount, key);
            }
        }

        static string[] Arguments(string value)
        {
            return Regex.Matches(value, @"\{\d+[^}]*\}").Select(match => match.Value).ToArray();
        }
    }

    [Theory]
    [InlineData("en-US", "Cancel", "Confirm", "Current version: 42")]
    [InlineData("zh-CN", "取消", "确认", "当前版本：42")]
    [InlineData("fr-FR", "取消", "确认", "当前版本：42")]
    public async Task Compiled_dialog_and_view_model_use_the_same_resources(
        string culture, string cancel, string confirm, string version)
    {
        await headless.Session.Dispatch(() =>
        {
            using IDisposable scope = UiCultureScope.Enter(culture);
            ConfirmDialogViewModel model = new("Patchouli", UiText.Format("CurrentVersion", 42));
            ConfirmDialog dialog = new() { DataContext = model };
            try
            {
                dialog.GetLogicalDescendants().OfType<Button>().Select(button => button.Content)
                    .Should().Contain(cancel);
                model.ConfirmText.Should().Be(confirm);
                model.Message.Should().Be(version);
            }
            finally
            {
                dialog.Close();
            }

            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public void Localized_computed_labels_keep_their_property_notifications()
    {
        BlockingOperationDialogViewModel model = new();
        List<string?> changed = [];
        model.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        model.IsDetailsVisible = true;
        changed.Should().Contain(nameof(model.DetailsToggleText));
        model.DetailsToggleText.Should().Be(UiText.Get("HideDetails"));
    }
}

internal static class UiCultureScope
{
    [ModuleInitializer]
    internal static void UseDefaultInterfaceLanguage()
    {
        UiText.ApplyLanguage(UiPreferences.Chinese);
    }

    public static IDisposable Enter(string language)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        return System.Reactive.Disposables.Disposable.Create(() => CultureInfo.CurrentUICulture = previous);
    }
}
