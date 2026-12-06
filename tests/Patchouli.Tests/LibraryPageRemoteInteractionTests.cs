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
    public void Library_page_xaml_has_one_sidebar_on_each_side_and_no_search_box()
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
        Assert.Empty(document.Descendants(avalonia + "TextBox"));

        XElement layout = document.Root!.Element(avalonia + "Grid")!;
        XElement left = Assert.Single(layout.Elements(), element => (string?)element.Attribute("Grid.Column") == "0");
        Assert.Equal("{Binding IsLibraryLeftSidebarVisible}", (string?)left.Attribute("IsVisible"));
        Assert.Null(left.Element(avalonia + "Border.IsVisible"));

        XElement right = Assert.Single(layout.Elements(), element => (string?)element.Attribute("Grid.Column") == "2");
        XNamespace views = "using:Patchouli.UI.Views";
        XElement inspector = Assert.Single(document.Descendants(views + "ItemInspectorView"));
        Assert.Contains(right, inspector.Ancestors());
        Assert.Equal("{Binding Inspector}", (string?)inspector.Attribute("DataContext"));
        Assert.DoesNotContain(inspector.AncestorsAndSelf(), element =>
            ((string?)element.Attribute("IsVisible"))?.Contains("CanUseLocalLibrary", StringComparison.Ordinal) ==
            true);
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

                menu.Close();

                DoubleClick(window, RowCenter(window, grid, gamma));
                await WaitUntilAsync(() => main.ActiveTab?.Content is ItemEditorViewModel editor &&
                                           editor.ItemIdText == gamma.ItemId, timeout.Token);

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
