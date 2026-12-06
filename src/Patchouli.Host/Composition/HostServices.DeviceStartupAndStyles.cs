using Patchouli.Core.Csl;
using Patchouli.Core.Downloads;
using Patchouli.Core.Files;
using Patchouli.Core.Import;
using Patchouli.Core.Results;
using Patchouli.Host.Downloads;
using Patchouli.Host.Import;
using Patchouli.Infrastructure.Agents;
using Patchouli.Infrastructure.Bibliography.Biblatex;
using Patchouli.Infrastructure.Migrations;
using Patchouli.Infrastructure.Workflows;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    public IDeviceCslStyles CreateDeviceCslStyles(
        Func<string, IDeviceDownloadObservation, Task<Result>, Task> showProgress,
        Func<HttpClient>? httpClientFactory = null)
    {
        return new DeviceCslStyles(this, showProgress, httpClientFactory);
    }

    public static Task<ExistingDatabaseSetup> InspectDeviceFirstRunDatabaseAsync(string databasePath,
        CancellationToken cancellationToken = default)
    {
        return ExistingDatabaseSetupInspector.InspectAsync(databasePath, cancellationToken);
    }

    public static IProgress<object> AdaptDeviceMigrationProgress(IProgress<DeviceMigrationProgress> progress)
    {
        return new DeviceMigrationProgressAdapter(progress);
    }

    public static Result<string> DecodeDeviceBiblatexText(byte[] bytes)
    {
        Result result = BiblatexImportPlanner.ReadUtf8Strict(bytes, out string text);
        return result.IsSuccess
            ? Result<string>.Success(text)
            : Result<string>.Failure(result.ErrorCode!, result.ErrorMessage!);
    }

    public static IDeviceFirstRunWorkflow? AdaptDeviceFirstRunWorkflow(LibraryImportOrchestrator? orchestrator)
    {
        return orchestrator is null
            ? null
            : new DeviceFirstRunWorkflow(orchestrator.CreateFirstRunLibraryAsync,
                orchestrator.ScanDirectoryAndImportAsync, orchestrator.ImportFirstRunPdfAsync);
    }

    public static IDeviceFirstRunWorkflow AdaptLegacyDeviceFirstRunWorkflow(object workflow)
    {
        if (workflow is not FirstRunWorkflow standalone)
        {
            throw new ArgumentException("Expected a standalone first-run workflow.", nameof(workflow));
        }

        return new DeviceFirstRunWorkflow(standalone.CreateLibraryAsync, standalone.ScanAndImportAsync,
            standalone.ImportPdfAsync);
    }

    public static IDeviceAgentInstaller AdaptLegacyDeviceAgentInstaller(object installer)
    {
        if (installer is not AgentInstaller legacy)
        {
            throw new ArgumentException("Expected a legacy Agent installer.", nameof(installer));
        }

        return AdaptDeviceAgentInstaller(legacy);
    }

    private sealed class DeviceMigrationProgressAdapter(IProgress<DeviceMigrationProgress> progress) : IProgress<object>
    {
        public void Report(object value)
        {
            if (value is MigrationProgress migration)
            {
                progress.Report(new DeviceMigrationProgress(migration.Id, migration.Name, migration.Ordinal,
                    migration.Total));
            }
        }
    }

    private sealed class DeviceFirstRunWorkflow(
        Func<string, CancellationToken, Task<FirstRunWorkflowState>> createLibrary,
        Func<SelectedFileSearchRoot, string?, CancellationToken, Action<int?, int?, string, string?>?,
            Task<FirstRunImportResult>> scanAndImport,
        Func<PdfImportRequest, CancellationToken, Task<FirstRunWorkflowState>> importPdf) : IDeviceFirstRunWorkflow
    {
        public Task<FirstRunWorkflowState> CreateLibraryAsync(string name, CancellationToken cancellationToken)
        {
            return createLibrary(name, cancellationToken);
        }

        public async Task<DeviceFirstRunImportResult> ScanAndImportAsync(SelectedFileSearchRoot root,
            string? libraryId, CancellationToken cancellationToken, Action<int?, int?, string, string?>? progress)
        {
            FirstRunImportResult result = await scanAndImport(root, libraryId, cancellationToken, progress)
                .ConfigureAwait(false);
            return new DeviceFirstRunImportResult(result.State, result.ScanResult, result.ImportedCount,
                result.FailedCount);
        }

        public Task<FirstRunWorkflowState> ImportPdfAsync(PdfImportRequest request, CancellationToken cancellationToken)
        {
            return importPdf(request, cancellationToken);
        }
    }

    private sealed class DeviceCslStyles(
        HostServices host,
        Func<string, IDeviceDownloadObservation, Task<Result>, Task> showProgress,
        Func<HttpClient>? httpClientFactory) : IDeviceCslStyles
    {
        public ICslStyleStore Store => host.CslStore;
        public ICslStyleCatalog Catalog => host.CslCatalog;

        public async Task<Result> InstallCatalogStyleAsync(CslCatalogStyle style, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(style.SourceUrl))
            {
                return Result.Failure(AppErrorCodes.ValidationFailed, "安装失败：样式源没有提供下载地址。");
            }

            string title = $"安装样式 {style.DisplayName}";
            string fileName = Uri.TryCreate(style.SourceUrl, UriKind.Absolute, out Uri? uri)
                ? Path.GetFileName(uri.AbsolutePath)
                : "";
            string relativePath = fileName.Length == 0 ? "style.csl" : fileName;
            string? transportError = null;
            DownloadTaskHandle handle = host.DownloadTasks.Start(title, DownloadAndInstallAsync, cancellationToken,
                [new DownloadFileProgress(relativePath, DownloadTaskService.QueuedState, 0, null)], false);
            Result result;
            try
            {
                await showProgress(title, ObserveDeviceDownload(host.DownloadTasks, handle.TaskId), handle.Completion)
                    .ConfigureAwait(false);
            }
            finally
            {
                result = await handle.Completion.ConfigureAwait(false);
            }

            return transportError is not null && result.IsFailure
                ? Result.Failure(result.ErrorCode!, transportError)
                : result;

            async Task<Result> DownloadAndInstallAsync(IProgress<double>? progress, CancellationToken token)
            {
                IDownloadProgress? fileProgress = progress as IDownloadProgress;
                DownloadFileProgress current = new(relativePath, DownloadTaskService.RunningState, 0, null);
                fileProgress?.ReportFile(current);
                try
                {
                    using HttpClient client = httpClientFactory?.Invoke() ??
                                              host.CreateHttpClient(HostHttpPurpose.CslCatalog);
                    client.DefaultRequestHeaders.UserAgent.ParseAdd(
                        $"{Core.BuildInfo.AppName}/{Core.BuildInfo.Version}");
                    using HttpResponseMessage response = await client.GetAsync(
                            style.SourceUrl, HttpCompletionOption.ResponseHeadersRead, token)
                        .ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    long? total = response.Content.Headers.ContentLength is > 0
                        ? response.Content.Headers.ContentLength
                        : null;
                    ReportFile(DownloadTaskService.RunningState, 0, total);
                    using MemoryStream buffered = new();
                    await using (Stream source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                    {
                        byte[] chunk = new byte[81920];
                        int read;
                        while ((read = await source.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
                        {
                            await buffered.WriteAsync(chunk.AsMemory(0, read), token).ConfigureAwait(false);
                            ReportFile(DownloadTaskService.RunningState, buffered.Length, total);
                        }
                    }

                    if (total is { } declared && buffered.Length != declared)
                    {
                        return Fail(DownloadTaskService.FailedErrorCode,
                            $"样式下载不完整：{buffered.Length}/{declared} 字节。");
                    }

                    using ByteArrayContent decoded = new(buffered.ToArray());
                    decoded.Headers.ContentType = response.Content.Headers.ContentType;
                    string xml = await decoded.ReadAsStringAsync(token).ConfigureAwait(false);
                    ReportFile("verifying", buffered.Length, total);
                    Result<CslLocalStyleInfo> parsed = CslStyleXmlParser.Parse(xml);
                    if (parsed.IsFailure)
                    {
                        return Fail(parsed.ErrorCode!, parsed.ErrorMessage!);
                    }

                    Result<CslStyle> installed = await Store.InstallStyleAsync(style, xml, token).ConfigureAwait(false);
                    if (installed.IsFailure)
                    {
                        return Fail(installed.ErrorCode!, installed.ErrorMessage!);
                    }

                    fileProgress?.ReportFile(current with { State = DownloadTaskService.SucceededState });
                    return Result.Success();
                }
                catch (OperationCanceledException)
                {
                    fileProgress?.ReportFile(current with { State = DownloadTaskService.CancelledState });
                    throw;
                }
                catch (Exception exception) when (exception is HttpRequestException or InvalidDataException)
                {
                    transportError = exception.Message;
                    fileProgress?.ReportFile(current with
                    {
                        State = DownloadTaskService.FailedState, ErrorMessage = exception.Message
                    });
                    return Result.Failure(DownloadTaskService.FailedErrorCode, $"样式下载失败：{exception.Message}");
                }

                void ReportFile(string state, long bytes, long? total)
                {
                    current = new DownloadFileProgress(relativePath, state, bytes, total);
                    fileProgress?.ReportFile(current);
                }

                Result Fail(string code, string message)
                {
                    fileProgress?.ReportFile(current with
                    {
                        State = DownloadTaskService.FailedState, ErrorMessage = message
                    });
                    return Result.Failure(code, message);
                }
            }
        }
    }
}
