using Patchouli.Core.Csl;
using Patchouli.Core.Files;
using Patchouli.Core.Import;
using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

public interface IDeviceCslStyles
{
    ICslStyleStore Store { get; }
    ICslStyleCatalog Catalog { get; }

    Task<Result> InstallCatalogStyleAsync(CslCatalogStyle style, CancellationToken cancellationToken = default);
}

public sealed record DeviceMigrationProgress(string Id, string Name, int Ordinal, int Total);

public sealed record DeviceFirstRunImportResult(
    FirstRunWorkflowState State,
    PdfScanResult ScanResult,
    int ImportedCount,
    int FailedCount) : IOperationOutcome
{
    public bool IsSuccess => State.IsSuccess;
    public bool IsCancelled => ScanResult.ScanStatus == FileSearchRootScanStatuses.Cancelled;
    public string? ErrorMessage => State.LastError;
}

public interface IDeviceFirstRunWorkflow
{
    Task<FirstRunWorkflowState> CreateLibraryAsync(string name, CancellationToken cancellationToken = default);

    Task<DeviceFirstRunImportResult> ScanAndImportAsync(SelectedFileSearchRoot root, string? libraryId,
        CancellationToken cancellationToken = default, Action<int?, int?, string, string?>? progress = null);

    Task<FirstRunWorkflowState> ImportPdfAsync(PdfImportRequest request, CancellationToken cancellationToken = default);
}
