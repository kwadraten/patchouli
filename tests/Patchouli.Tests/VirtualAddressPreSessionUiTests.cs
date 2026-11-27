using System.Reflection;
using Avalonia.Headless;
using FluentAssertions;
using Patchouli.Core.Results;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Host.Composition;
using Patchouli.Mcp;
using Patchouli.UI;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;

namespace Patchouli.Tests;

[Collection("Avalonia")]
public sealed class VirtualAddressPreSessionUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_virtual_address_is_rejected_before_any_Library_acquisition_startup_or_composition(
        bool protocolEntry)
    {
        using TemporaryAppSettingsFile settings = new();
        using HeadlessUnitTestSession session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTestApp));
        await session.Dispatch(async () =>
        {
            int composedTransports = 0;
            ParserSpy parser = new();
            MainWindowViewModel vm = new(settingsPath: settings.Path, virtualAddresses: parser,
                infrastructure: new HostInfrastructureOptions
                {
                    HttpHandlerFactory = _ =>
                    {
                        composedTransports++;
                        throw new InvalidOperationException("Library composed during invalid-address rejection");
                    }
                });
            try
            {
                string path = settings.CreateDatabasePath("cp21-must-not-open");
                vm.RuntimeDatabasePath = path;
                string uri = "patchouli://texts/not-a-guid/page-1.xml";
                int generation = vm.LibraryGeneration;
                AssertNoLibrary(vm);
                File.Exists(path).Should().BeFalse();
                if (protocolEntry)
                {
                    await vm.OpenProtocolUriAsync(uri).WaitAsync(TimeSpan.FromSeconds(10));
                }
                else
                {
                    await vm.NavigateToVfsUriAsync(uri).WaitAsync(TimeSpan.FromSeconds(10));
                }

                vm.StatusIsError.Should().BeTrue();
                vm.Status.Should().Be(protocolEntry ? "无法解析文献虚拟链接。" : McpResourceUris.Parse(uri).ErrorMessage);
                parser.Calls.Should().Be(1,
                    "both entry points resolve once through the same pre-session contract; the desktop generic error remains exact");
                AssertNoLibrary(vm);
                File.Exists(path).Should().BeFalse();
                composedTransports.Should().Be(0);
                vm.LibraryGeneration.Should().Be(generation);
            }
            finally
            {
                await vm.ShutdownAsync();
            }

            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("patchouli://images/", false)]
    [InlineData("patchouli://images/", true)]
    [InlineData("patchouli://plugin/demo/views", false)]
    [InlineData("patchouli://plugin/demo/views", true)]
    [InlineData("patchouli://plugin/demo/views/a/b", false)]
    [InlineData("patchouli://plugin/demo/views/a/b", true)]
    [InlineData("patchouli://runs/translation/11111111-1111-1111-1111-111111111111/status", false)]
    [InlineData("patchouli://runs/translation/11111111-1111-1111-1111-111111111111/status", true)]
    public async Task
        Supported_grammar_but_unsupported_page_policy_keeps_exact_MainWindow_error_without_starting_Library(string uri,
            bool protocolEntry)
    {
        using TemporaryAppSettingsFile settings = new();
        using HeadlessUnitTestSession session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTestApp));
        await session.Dispatch(async () =>
        {
            ParserSpy parser = new();
            MainWindowViewModel vm = new(settingsPath: settings.Path, virtualAddresses: parser);
            try
            {
                if (protocolEntry)
                {
                    await vm.OpenProtocolUriAsync(uri).WaitAsync(TimeSpan.FromSeconds(10));
                }
                else
                {
                    await vm.NavigateToVfsUriAsync(uri).WaitAsync(TimeSpan.FromSeconds(10));
                }

                vm.StatusIsError.Should().BeTrue();
                vm.Status.Should().Be("此 VFS 资源没有对应页面：" + uri);
                parser.Calls.Should().Be(1);
                AssertNoLibrary(vm);
            }
            finally
            {
                await vm.ShutdownAsync();
            }

            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Supported_protocol_parses_once_before_hydration_and_uses_SAME_DTO_after_startup_await()
    {
        using TemporaryAppSettingsFile settings = new();
        using HeadlessUnitTestSession session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTestApp));
        await session.Dispatch(async () =>
        {
            SingleUseParser parser = new();
            MainWindowViewModel vm = new(settingsPath: settings.Path, virtualAddresses: parser);
            TaskCompletionSource hydration = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? navigation = null;
            try
            {
                await vm.OpenDatabaseCommand.ExecuteAsync();
                await vm.Library.CreateCommand.ExecuteAsync();
                HostServices services = await vm.ServicesAsync();
                PdfImportResult imported = await services.PdfImport.ImportPdfAsync(
                    new PdfImportRequest(TestFixtures.RealThreePagePdf, "CP21 single parsed value", null, 3));
                imported.Success.Should().BeTrue(imported.ErrorMessage);
                await vm.Shell.RefreshItemsAsync();
                DocumentInstanceId documentId = DocumentInstanceId.Parse(imported.CreatedDocumentInstanceId!);
                parser.Value = new DeviceVirtualAddress(DeviceVirtualAddressKind.Page, null, documentId, 3, null, null,
                    null, null);
                DeviceVirtualAddress originalParsedValue = parser.Value;
                typeof(MainWindowViewModel).GetField("_startupTask", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(vm, hydration.Task);
                navigation = vm.OpenProtocolUriAsync($"patchouli://texts/{documentId}/page-1.xml");
                parser.Calls.Should().Be(1);
                navigation.IsCompleted.Should()
                    .BeFalse("supported navigation must await the current startup/hydration task");
                parser.Value = originalParsedValue with { PageIndex = 1 };
                hydration.TrySetResult();
                await navigation.WaitAsync(TimeSpan.FromSeconds(30));
                parser.Calls.Should().Be(1, "never reparse after the startup await");
                vm.ActiveTab!.Content.Should().BeOfType<PdfWorkspaceViewModel>().Which.PageNumberText.Should().Be("3",
                    "consume the ORIGINAL parsed DTO, not the raw URI or a later parser outcome");
            }
            finally
            {
                hydration.TrySetResult();
                try
                {
                    if (navigation is not null)
                    {
                        await navigation.WaitAsync(TimeSpan.FromSeconds(30));
                    }
                }
                finally
                {
                    await vm.ShutdownAsync();
                }
            }

            return true;
        }, CancellationToken.None);
    }

    private sealed class SingleUseParser : IDeviceVirtualAddressParser
    {
        public int Calls;
        public DeviceVirtualAddress Value = null!;

        public Result<DeviceVirtualAddress> Parse(string uri)
        {
            Calls++;
            if (Calls != 1)
            {
                throw new InvalidOperationException("Address reparsed after hydration");
            }

            return Result<DeviceVirtualAddress>.Success(Value);
        }
    }

    private static void AssertNoLibrary(MainWindowViewModel vm)
    {
        vm.HasOpenRuntimeDatabase.Should().BeFalse();
        foreach (string name in new[]
                 {
                     "_services", "_session", "_deviceRuntime", "_startupTask", "_mcpHost", "_citationInteropHost",
                     "_fileSearchRootWatcher", "_importOrchestrator"
                 })
        {
            typeof(MainWindowViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)
                .Should().BeNull(name + " must remain unacquired/uncomposed");
        }
    }

    private sealed class ParserSpy : IDeviceVirtualAddressParser
    {
        public int Calls;

        public Result<DeviceVirtualAddress> Parse(string uri)
        {
            Calls++;
            return HostServices.DeviceVirtualAddresses.Parse(uri);
        }
    }
}
