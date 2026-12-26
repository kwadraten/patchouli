using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels;

public sealed class McpPreviewViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _main;
    public string Query { get; set; } = "";
    public string Output { get; set; } = "";
    public string Safety { get; set; } = "";
    public string SpecificPath { get; set; } = "";
    public string SpecificSecret { get; set; } = "";
    public AsyncCommand SearchCommand { get; }
    public AsyncCommand SafetyCommand { get; }

    public McpPreviewViewModel(MainWindowViewModel m)
    {
        _main = m;
        SearchCommand = new AsyncCommand(async () =>
        {
            string query = Query;
            (IDeviceMcpPreview preview, Func<bool> isCurrent) = await _main.OpenMcpPreviewAsync();
            Result<string> result = await Task.Run(() => preview.SearchLibraryJsonAsync(query));
            if (!isCurrent())
            {
                return;
            }

            Output = result.IsSuccess
                ? result.Value
                : $"ERROR {result.ErrorCode}: {result.ErrorMessage}";
            Raise(nameof(Output));
        });
        SafetyCommand = new AsyncCommand(() =>
        {
            List<string> tokens = new[]
                { "original_path", "resolved_path", "file://", "/Users/", "model_path", "cache" }.ToList();
            if (!string.IsNullOrWhiteSpace(SpecificPath))
            {
                tokens.Add(SpecificPath);
            }

            if (!string.IsNullOrWhiteSpace(SpecificSecret))
            {
                tokens.Add(SpecificSecret);
            }

            string? hit = tokens.FirstOrDefault(x => Output.Contains(x, StringComparison.Ordinal));
            Safety = hit is null
                ? "No obvious local path or secret exposure detected."
                : $"Warning: output contains sensitive token: {hit}";
            Raise(nameof(Safety));
            return Task.CompletedTask;
        });
    }
}

public sealed partial class MainWindowViewModel
{
    internal async Task<(IDeviceMcpPreview Preview, Func<bool> IsCurrent)> OpenMcpPreviewAsync()
    {
        HostServices services = await ServicesAsync();
        int generation = LibraryGeneration;
        return (services, () => IsCurrentLibraryContext(services, generation));
    }

    internal async Task<IDeviceTranslatorStore> OpenTranslatorStoreAsync()
    {
        HostServices services = await ServicesAsync();
        return services.OpenTranslatorStore(_citationInteropHost ??
                                            throw new InvalidOperationException(
                                                UiText.Get("TranslatorStoreUnavailable")));
    }

    internal async Task<(IDeviceCslStyles Styles, Func<bool> IsCurrent)> OpenCslStylesAsync(
        Func<string, IDeviceDownloadObservation, Task<Result>, Task> showProgress,
        Func<HttpClient>? httpClientFactory)
    {
        HostServices services = await ServicesAsync();
        int generation = LibraryGeneration;
        return (services.CreateDeviceCslStyles(showProgress, httpClientFactory),
            () => IsCurrentLibraryContext(services, generation));
    }
}
