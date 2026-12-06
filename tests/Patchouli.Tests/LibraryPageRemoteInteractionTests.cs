using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Mcp;
using Patchouli.Remote;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Editor;
using Patchouli.UI.Views;
using Patchouli.UseCases.Import;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class LibraryPageRemoteInteractionTests(AvaloniaSharedSessionFixture headless)
{
    [Fact]
    public void Library_page_xaml_uses_the_current_placeholder_and_grid_interaction_bindings()
    {
        XDocument document = XDocument.Load(
            TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "LibraryPage.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement grid = document.Descendants(avalonia + "DataGrid")
            .Single(element => (string?)element.Attribute(xaml + "Name") == "LibraryGrid");
        XElement menu = grid.Elements(avalonia + "DataGrid.ContextMenu").Single()
            .Elements(avalonia + "ContextMenu").Single();

        Assert.Equal("OnDataGridDoubleTapped", (string?)grid.Attribute("DoubleTapped"));
        Assert.Null(grid.Attribute("ContextRequested"));
        Assert.Null(menu.Attribute("IsEnabled"));
        foreach (string filter in new[] { "RemoteSearchText", "RemoteTagFilter" })
        {
            XElement textBox = document.Descendants(avalonia + "TextBox")
                .Single(element => (string?)element.Attribute("Text") == $"{{Binding {filter}}}");
            Assert.False(string.IsNullOrWhiteSpace((string?)textBox.Attribute("PlaceholderText")));
            Assert.Contains(textBox.Descendants(avalonia + "KeyBinding"), binding =>
                (string?)binding.Attribute("Gesture") == "Enter" &&
                (string?)binding.Attribute("Command") == "{Binding SearchRemoteCatalogCommand}");
        }

        Assert.DoesNotContain(document.Descendants().Attributes(),
            attribute => attribute.Name.LocalName == "Watermark");
    }

    [Fact]
    public async Task Remote_rows_target_the_clicked_item_and_expose_only_supported_actions()
    {
        await using RemotePdfImportTests.Fixture fixture = await RemotePdfImportTests.Fixture.CreateAsync();
        await using RemoteLibrarySession importer = await fixture.ConnectAsync();
        Result<LibraryFileImportOutcome> imported = await importer.Import.ImportFileAsync(
            new LibraryFileImportRequest(fixture.Source, Guid.CreateVersion7()));
        Assert.True(imported.IsSuccess, imported.ErrorMessage);
        string pdfItemId = imported.Value.ItemId.ToString();

        using TemporaryAppSettingsFile settings = new();
        await headless.Session.Dispatch<bool>(async () =>
        {
            await using MainWindowViewModel main = new(settingsPath: settings.Path, autoStartMcpServer: false)
            {
                RuntimeDatabasePath = settings.CreateDatabasePath("library-page-remote-interaction")
            };
            await main.OpenRemoteLibraryAsync(
                new RemoteLibraryConnectionProfile(fixture.Server.Endpoint!, fixture.Token));
            Assert.True(main.IsRemoteSession);
            LibraryShellViewModel shell = main.Shell;
            LibraryPage page = new() { DataContext = shell };
            Window window = new() { Width = 1024, Height = 768, Content = page };
            window.Show();
            try
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
                await WaitUntilAsync(() => shell.LoadedItemCount == 5 && !shell.IsRefreshingItems, timeout.Token);
                DataGrid grid = page.FindControl<DataGrid>("LibraryGrid")!;
                ContextMenu menu = Assert.IsType<ContextMenu>(grid.ContextMenu);
                LibraryItemViewModel pdf = shell.Items.Single(item => item.ItemId == pdfItemId);
                LibraryItemViewModel gamma = shell.Items.Single(item => item.Title == "Gamma");
                grid.SelectedItem = pdf;

                Click(window, RowCenter(window, grid, gamma), MouseButton.Right);
                Dispatcher.UIThread.RunJobs();
                Assert.True(menu.IsOpen);
                Assert.Same(gamma, shell.SelectedItem);
                Assert.Same(gamma, Assert.Single(shell.SelectedItems));
                MenuItem edit = MenuEntry(menu, "编辑元数据");
                MenuItem open = MenuEntry(menu, "打开文档");
                Assert.Same(shell.EditSelectedItemCommand, edit.Command);
                Assert.Same(shell.ShowReadingCommand, open.Command);
                Assert.True(edit.IsEffectivelyEnabled);
                Assert.False(open.IsEffectivelyEnabled);
                Assert.False(MenuEntry(menu, "删除").IsEffectivelyEnabled);
                Assert.False(MenuEntry(menu, "永久删除（含本地文件）").IsEffectivelyEnabled);
                Assert.False(MenuEntry(menu, "添加到集合").IsEffectivelyEnabled);
                Assert.False(MenuEntry(menu, shell.CopyCslBibliographyDescriptor.Label).IsEffectivelyEnabled);

                MenuItem copy = MenuEntry(menu, "复制题录链接");
                Assert.True(copy.IsEffectivelyEnabled);
                copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(McpResourceUris.ItemUri(ItemId.Parse(gamma.ItemId)),
                    await window.Clipboard!.TryGetTextAsync());

                MenuItem search = MenuEntry(menu, "按所选标题搜索题录");
                Assert.True(search.IsEffectivelyEnabled);
                search.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Assert.IsAssignableFrom<Task>(shell.SearchRemoteCatalogCommand.ExecutionTask);
                Assert.Equal("Gamma", shell.RemoteSearchText);
                gamma = Assert.Single(shell.Items);
                menu.Close();

                DoubleClick(window, RowCenter(window, grid, gamma));
                await WaitUntilAsync(() => main.ActiveTab?.Content is ItemEditorViewModel editor &&
                                           editor.ItemIdText == gamma.ItemId, timeout.Token);

                shell.RemoteSearchText = "";
                await shell.SearchRemoteCatalogCommand.ExecuteAsync();
                pdf = shell.Items.Single(item => item.ItemId == pdfItemId);
                Click(window, RowCenter(window, grid, pdf), MouseButton.Right);
                Dispatcher.UIThread.RunJobs();
                Assert.True(menu.IsOpen);
                Assert.True(open.IsEffectivelyEnabled);
                menu.Close();

                DoubleClick(window, RowCenter(window, grid, pdf));
                await WaitUntilAsync(() =>
                        main.ActiveTab?.Content is PdfWorkspaceViewModel { HasImage: true } reading &&
                        reading.Item.DocumentInstanceId == imported.Value.DocumentInstanceId.ToString(),
                    timeout.Token);
                Assert.False(File.Exists(main.RuntimeDatabasePath));
            }
            finally
            {
                window.Close();
            }

            return true;
        }, CancellationToken.None);
    }

    private static MenuItem MenuEntry(ContextMenu menu, string header)
    {
        return menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header));
    }

    private static Point RowCenter(Window window, DataGrid grid, LibraryItemViewModel item)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        DataGridRow row = grid.GetVisualDescendants().OfType<DataGridRow>()
            .Single(candidate => ReferenceEquals(candidate.DataContext, item));
        return row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
    }

    private static void Click(Window window, Point point, MouseButton button)
    {
        window.MouseDown(point, button);
        window.MouseUp(point, button);
    }

    private static void DoubleClick(Window window, Point point)
    {
        Click(window, point, MouseButton.Left);
        Click(window, point, MouseButton.Left);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(10, cancellationToken);
        }
    }
}
