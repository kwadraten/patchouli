using Patchouli.Core.Results;
using Patchouli.UI.Device;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels.Core;

namespace Patchouli.UI.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal async Task OpenProtocolUriAsync(string uri)
    {
        if (!DesktopUriActivation.TryParse(uri, _virtualAddresses, out DeviceVirtualAddress? target))
        {
            ReportError("无法解析文献虚拟链接。");
            return;
        }

        // Same parsed value crosses hydration. Unsupported page kinds reject in the switch without starting a Library.
        await NavigateToParsedVfsUriAsync(uri, target!, true);
    }

    /// <summary>Opens canonical VFS links, whose physical page numbers are one-based.</summary>
    public async Task NavigateToVfsUriAsync(string uri)
    {
        Result<DeviceVirtualAddress> parsed = _virtualAddresses.Parse(uri);
        if (parsed.IsFailure)
        {
            ReportError(parsed.ErrorMessage ?? "无法解析 Patchouli VFS URI。");
            return;
        }

        await NavigateToParsedVfsUriAsync(uri, parsed.Value);
    }

    private async Task NavigateToParsedVfsUriAsync(string uri, DeviceVirtualAddress target, bool requireStartup = false)
    {
        async Task EnsureNavigationReadyAsync()
        {
            if (!requireStartup)
            {
                return;
            }

            // Services publish before Library hydration finishes; supported protocol navigation waits for the whole startup.
            await RunStartupAsync(false);
            await ServicesAsync(false);
        }

        switch (target.Kind)
        {
            case DeviceVirtualAddressKind.Item:
                await EnsureNavigationReadyAsync();
                await NavigateToItemUriAsync(new PatchouliNavigationTarget(
                    PatchouliNavigationKind.Item, uri, target.ItemId!.Value.ToString()));
                return;
            case DeviceVirtualAddressKind.Document:
            case DeviceVirtualAddressKind.Page:
            case DeviceVirtualAddressKind.Evidence:
            case DeviceVirtualAddressKind.TranslationDocument:
            case DeviceVirtualAddressKind.TranslationPage:
                await EnsureNavigationReadyAsync();
                await NavigateToTextUriAsync(new PatchouliNavigationTarget(
                    target.PageIndex is null ? PatchouliNavigationKind.TextDocument : PatchouliNavigationKind.TextPage,
                    uri, target.DocumentId!.Value.ToString(),
                    target.PageIndex is { } page ? page - 1 : null,
                    target.TreeRevisionId, target.BoxId));
                if (target.Kind is DeviceVirtualAddressKind.TranslationDocument
                        or DeviceVirtualAddressKind.TranslationPage &&
                    ActiveTab?.Content is PdfWorkspaceViewModel pdf)
                {
                    await pdf.ShowTranslationTabCommand.ExecuteAsync();
                }

                return;
            case DeviceVirtualAddressKind.Style:
            case DeviceVirtualAddressKind.StylesScope:
                await EnsureNavigationReadyAsync();
                await OpenCslStyleManagerAsync();
                return;
            case DeviceVirtualAddressKind.RunsScope:
            case DeviceVirtualAddressKind.RunsOcrScope:
            case DeviceVirtualAddressKind.RunOcrStatus:
                await EnsureNavigationReadyAsync();
                await OpenOcrQueueAsync();
                return;
            case DeviceVirtualAddressKind.PluginResource when IsPluginViewPath(target.PluginPath, out string? viewId):
                await EnsureNavigationReadyAsync();
                await OpenPluginViewAsync(target.PluginId!, viewId!);
                return;
            case DeviceVirtualAddressKind.Root:
            case DeviceVirtualAddressKind.Library:
            case DeviceVirtualAddressKind.ItemsScope:
            case DeviceVirtualAddressKind.TextsScope:
            case DeviceVirtualAddressKind.TranslationsScope:
                await EnsureNavigationReadyAsync();
                await ActivateTabAsync(WorkspaceTabKind.Library, "Library", LibraryTabTitle, "Database", false,
                    () => Shell);
                await Shell.RefreshItemsAsync();
                return;
            default:
                ReportError($"此 VFS 资源没有对应页面：{uri}");
                return;
        }
    }

    /// <summary>Whether a plugin-relative path addresses exactly one declared view resource —
    /// "views/{view-id}" at one level deep (bare "views" and deeper paths are unsupported).</summary>
    private static bool IsPluginViewPath(string? path, out string? viewId)
    {
        viewId = null;
        if (path is null || !path.StartsWith("views/", StringComparison.Ordinal))
        {
            return false;
        }

        string id = path["views/".Length..];
        if (id.Length == 0 || id.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        viewId = id;
        return true;
    }
}
