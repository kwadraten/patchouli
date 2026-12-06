using System.Collections.Frozen;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.Conflicts;
using Patchouli.Core.Operations;
using Patchouli.Core.Credentials;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Extensions.Contracts;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.Bibliography.Biblatex;
using Patchouli.Infrastructure.Workflows;
using Patchouli.Ocr;

namespace Patchouli.Host.Import;

/// <summary>
/// Host-side orchestration for library import flows: the BibLaTeX single/batch import
/// pipeline (parse → map/preview → conflict resolution → apply), the first-run PDF
/// scan/import workflow, and batch OCR enqueue. UI concerns (file picking, dialogs,
/// status reporting) are injected as prompt callbacks or left to the caller.
/// </summary>
public sealed class LibraryImportOrchestrator
{
    public const string MinerUTokenRequiredErrorCode = "mineru_token_required";
    public const string ImportPromptUnavailableErrorCode = "import_prompt_unavailable";

    private const int MaxBiblatexFileBytes = 4 * 1024 * 1024;
    private const int MaxBiblatexEntries = 1000;
    private const int MaxBiblatexCandidateLinks = 10000;
    private const string CreateNewBiblatexItem = "new";

    private readonly HostServices _services;
    private readonly IImportConflictPrompt? _conflictPrompt;
    private readonly IBiblatexImportPrompt? _importPrompt;

    public LibraryImportOrchestrator(
        HostServices services,
        IImportConflictPrompt? conflictPrompt = null,
        IBiblatexImportPrompt? importPrompt = null)
    {
        _services = services;
        _conflictPrompt = conflictPrompt;
        _importPrompt = importPrompt;
    }

    /// <summary>Parses a batch file and previews its source entries and library link candidates.</summary>
    public async Task<Result<BiblatexFileImportPlan>> PreviewBiblatexImportAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string sourcePath;
        byte[] bytes;
        try
        {
            sourcePath = Path.GetFullPath(filePath);
            await using FileStream stream = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, true);
            long length = stream.Length;
            if (length > MaxBiblatexFileBytes)
            {
                return Result<BiblatexFileImportPlan>.Failure(AppErrorCodes.ValidationFailed,
                    $"BibLaTeX file exceeds the {MaxBiblatexFileBytes}-byte preview limit.");
            }

            bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            if (stream.ReadByte() != -1)
            {
                return Result<BiblatexFileImportPlan>.Failure(AppErrorCodes.ValidationFailed,
                    "BibLaTeX file changed while it was being read.");
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Result<BiblatexFileImportPlan>.Failure(AppErrorCodes.NotFound,
                $"BibLaTeX file was not found: {filePath}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                              ArgumentException or NotSupportedException)
        {
            return Result<BiblatexFileImportPlan>.Failure(AppErrorCodes.ValidationFailed, exception.Message);
        }

        Result utf8 = BiblatexImportPlanner.ReadUtf8Strict(bytes, out string text);
        if (utf8.IsFailure)
        {
            return Result<BiblatexFileImportPlan>.Failure(utf8.ErrorCode!, utf8.ErrorMessage!);
        }

        Result<IReadOnlyList<BiblatexEntryDto>> parsed = await _services.BiblatexImport.ParseTextAsync(
            text, cancellationToken);
        if (parsed.IsFailure)
        {
            return Result<BiblatexFileImportPlan>.Failure(parsed.ErrorCode!, parsed.ErrorMessage!);
        }

        if (parsed.Value.Count > MaxBiblatexEntries)
        {
            return Result<BiblatexFileImportPlan>.Failure(AppErrorCodes.ValidationFailed,
                $"BibLaTeX file exceeds the {MaxBiblatexEntries}-entry preview limit.");
        }

        string[] keys = parsed.Value.Where(static entry => !entry.IsXdata).Select(static entry => entry.Key).ToArray();
        if (keys.Length == 0)
        {
            return Result<BiblatexFileImportPlan>.Failure(AppErrorCodes.ValidationFailed,
                "BibLaTeX file contains no importable entries.");
        }

        if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Length)
        {
            return Result<BiblatexFileImportPlan>.Failure(AppErrorCodes.ValidationFailed,
                "BibLaTeX import requires unique source entry keys.");
        }

        Result<BiblatexBatchImportPreview> preview = await _services.BiblatexImport.PreviewBatchAsync(
            parsed.Value, cancellationToken);
        if (preview.IsFailure)
        {
            return Result<BiblatexFileImportPlan>.Failure(preview.ErrorCode!, preview.ErrorMessage!);
        }

        BiblatexBatchImportPlan batch = preview.Value.Plan;
        if (batch.Groups.Sum(static group => (long)group.Candidates.Count) > MaxBiblatexCandidateLinks)
        {
            return Result<BiblatexFileImportPlan>.Failure(AppErrorCodes.ValidationFailed,
                $"BibLaTeX preview exceeds the {MaxBiblatexCandidateLinks}-candidate link limit.");
        }

        return Result<BiblatexFileImportPlan>.Success(new BiblatexFileImportPlan(
            _services, sourcePath, parsed.Value, batch));
    }

    /// <summary>
    /// Applies the previewed source entries after refreshing their candidates. Decisions map source entry keys
    /// to a previewed item ID or <c>new</c>. An entry without candidates defaults to creating a new item.
    /// </summary>
    public async Task<Result<BiblatexImportApplyResult>> ApplyBiblatexImportPlanAsync(
        BiblatexFileImportPlan plan,
        IReadOnlyDictionary<string, string> decisions,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(plan.Host, _services))
        {
            return Result<BiblatexImportApplyResult>.Failure(AppErrorCodes.LibraryMismatch,
                "The BibLaTeX plan belongs to a different library host.");
        }

        Dictionary<string, string> choices = new(decisions, StringComparer.Ordinal);
        if (choices.Keys.Any(key => !plan.PreviewedCandidateIds.ContainsKey(key)))
        {
            return Result<BiblatexImportApplyResult>.Failure(AppErrorCodes.ValidationFailed,
                "BibLaTeX link decisions contain an unknown source entry key.");
        }

        Result<BiblatexBatchImportPreview> refreshed = await _services.BiblatexImport.PreviewBatchAsync(
            plan.Entries, cancellationToken);
        if (refreshed.IsFailure)
        {
            return Result<BiblatexImportApplyResult>.Failure(refreshed.ErrorCode!, refreshed.ErrorMessage!);
        }

        BiblatexBatchImportPlan batch = refreshed.Value.Plan;
        foreach (BiblatexSourceMatchGroup group in batch.Groups)
        {
            string key = group.Source.SourceEntryKey;
            FrozenSet<string> previewedCandidates = plan.PreviewedCandidateIds[key];
            if (!choices.TryGetValue(key, out string? choice) &&
                previewedCandidates.Count == 0 && group.Candidates.Count == 0)
            {
                choices.Add(key, CreateNewBiblatexItem);
                continue;
            }

            if (choice != CreateNewBiblatexItem &&
                (choice is null || !previewedCandidates.Contains(choice) ||
                 !group.Candidates.Any(candidate => candidate.ItemId == choice)))
            {
                return Result<BiblatexImportApplyResult>.Failure(AppErrorCodes.ValidationFailed,
                    $"A current BibLaTeX link decision is required for source entry '{key}'.");
            }
        }

        return await _services.BiblatexImport.ApplyBatchAsync(
            batch, choices, Path.GetDirectoryName(plan.SourcePath), cancellationToken);
    }

    /// <summary>
    /// Runs the batch BibLaTeX import pipeline for a .bib file chosen by the caller:
    /// parse file → batch preview → link-conflict resolution (or silent-create
    /// confirmation) → apply batch. A null <see cref="BiblatexImportApplyResult"/> value
    /// means the user cancelled at a prompt.
    /// </summary>
    public async Task<Result<BiblatexImportApplyResult?>> ImportBiblatexFileAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        Result<IReadOnlyList<BiblatexEntryDto>> parsed =
            await _services.BiblatexImport.ParseFileAsync(path, cancellationToken);
        if (parsed.IsFailure)
        {
            return Result<BiblatexImportApplyResult?>.Failure(parsed.ErrorCode!, parsed.ErrorMessage!);
        }

        Result<BiblatexBatchImportPreview> preview =
            await _services.BiblatexImport.PreviewBatchAsync(parsed.Value, cancellationToken);
        if (preview.IsFailure)
        {
            return Result<BiblatexImportApplyResult?>.Failure(preview.ErrorCode!, preview.ErrorMessage!);
        }

        IReadOnlyDictionary<string, string>? linkChoices = null;
        if (preview.Value.Plan.LinkConflictDescriptor is { } linkConflict)
        {
            linkChoices = await ResolveConflictChoicesAsync(linkConflict, cancellationToken);
            if (linkChoices is null)
            {
                return Result<BiblatexImportApplyResult?>.Success(null);
            }
        }
        else
        {
            if (_importPrompt is null)
            {
                return PromptUnavailable();
            }

            BiblatexBatchConfirmRequest confirm = new(
                preview.Value.Plan.Groups.Select(static group => group.Source).ToArray(),
                $"将静默新建 {preview.Value.Plan.Groups.Count} 条题录（无关联候选）。");
            bool confirmed = await _importPrompt.ConfirmSilentBatchCreateAsync(confirm, cancellationToken);
            if (!confirmed)
            {
                return Result<BiblatexImportApplyResult?>.Success(null);
            }
        }

        string? directory = Path.GetDirectoryName(path);
        Result<BiblatexImportApplyResult> applied = await _services.BiblatexImport.ApplyBatchAsync(
            preview.Value.Plan,
            linkChoices,
            directory,
            cancellationToken);
        return applied.IsFailure
            ? Result<BiblatexImportApplyResult?>.Failure(applied.ErrorCode!, applied.ErrorMessage!)
            : Result<BiblatexImportApplyResult?>.Success(applied.Value);
    }

    /// <summary>
    /// Runs the single-entry BibLaTeX import pipeline for parsed text (e.g. dropped into
    /// the item editor): parse text → map visible entries → entry pick (when multiple) →
    /// single preview → field-conflict resolution → apply single. A null
    /// <see cref="BiblatexImportApplyResult"/> value means the user cancelled at a prompt.
    /// </summary>
    public async Task<Result<BiblatexImportApplyResult?>> ImportBiblatexTextAsync(
        string text,
        string? bibFileDirectory,
        ItemId? targetItemId,
        CancellationToken cancellationToken = default)
    {
        Result<IReadOnlyList<BiblatexEntryDto>> parsed =
            await _services.BiblatexImport.ParseTextAsync(text, cancellationToken);
        if (parsed.IsFailure)
        {
            return Result<BiblatexImportApplyResult?>.Failure(parsed.ErrorCode!, parsed.ErrorMessage!);
        }

        Result<IReadOnlyList<BiblatexMappedItem>> mapped = BiblatexImportPlanner.MapVisibleEntries(parsed.Value);
        if (mapped.IsFailure)
        {
            return Result<BiblatexImportApplyResult?>.Failure(mapped.ErrorCode!, mapped.ErrorMessage!);
        }

        if (mapped.Value.Count == 0)
        {
            return Result<BiblatexImportApplyResult?>.Failure(
                AppErrorCodes.NotFound,
                "没有可导入的 BibLaTeX 条目（@xdata 不会创建题录）。");
        }

        BiblatexMappedItem source = mapped.Value[0];
        if (mapped.Value.Count > 1)
        {
            if (_importPrompt is null)
            {
                return PromptUnavailable();
            }

            BiblatexEntryPickRequest pick = new(
                mapped.Value,
                "源文件包含多条可见条目。请选择一条导入当前题录；批量导入请使用菜单「从 BibLaTeX 批量导入」。");
            string? selectedEntryKey = await _importPrompt.SelectEntryKeyAsync(pick, cancellationToken);
            if (string.IsNullOrWhiteSpace(selectedEntryKey))
            {
                return Result<BiblatexImportApplyResult?>.Success(null);
            }

            source = mapped.Value.Single(item =>
                string.Equals(item.SourceEntryKey, selectedEntryKey, StringComparison.Ordinal));
        }

        BiblatexEntryDto entry = parsed.Value.First(candidate =>
            string.Equals(candidate.Key, source.SourceEntryKey, StringComparison.Ordinal) && !candidate.IsXdata);
        Result<BiblatexSingleImportPreview> plan =
            await _services.BiblatexImport.PreviewSingleAsync(entry, targetItemId, cancellationToken);
        if (plan.IsFailure)
        {
            return Result<BiblatexImportApplyResult?>.Failure(plan.ErrorCode!, plan.ErrorMessage!);
        }

        IReadOnlyDictionary<string, string>? fieldChoices = null;
        if (plan.Value.FieldConflictDescriptor is { } fieldConflict)
        {
            fieldChoices = await ResolveConflictChoicesAsync(fieldConflict, cancellationToken);
            if (fieldChoices is null)
            {
                return Result<BiblatexImportApplyResult?>.Success(null);
            }
        }

        Result<BiblatexImportApplyResult> applied = await _services.BiblatexImport.ApplySingleAsync(
            plan.Value.Source,
            targetItemId,
            fieldChoices,
            bibFileDirectory,
            cancellationToken);
        return applied.IsFailure
            ? Result<BiblatexImportApplyResult?>.Failure(applied.ErrorCode!, applied.ErrorMessage!)
            : Result<BiblatexImportApplyResult?>.Success(applied.Value);
    }

    private async Task<IReadOnlyDictionary<string, string>?> ResolveConflictChoicesAsync(
        ConflictDescriptor conflict,
        CancellationToken cancellationToken)
    {
        if (_conflictPrompt is null)
        {
            return null;
        }

        ConflictPromptChoice? choice = await _conflictPrompt.ResolveAsync(conflict, cancellationToken);
        if (choice is null ||
            string.Equals(choice.ActionId, "leave_unresolved", StringComparison.Ordinal) ||
            choice.Choices is null)
        {
            return null;
        }

        Result<ConflictExecutionResult> executed = await _services.ConflictActions.ExecuteAsync(
            conflict,
            new ConflictActionSelection(choice.ActionId, choice.OptionId, choice.Choices),
            cancellationToken);
        return executed.IsSuccess ? choice.Choices : null;
    }

    private Result<BiblatexImportApplyResult?> PromptUnavailable()
    {
        return Result<BiblatexImportApplyResult?>.Failure(
            ImportPromptUnavailableErrorCode,
            "导入流程需要 UI 提示回调，但当前未注入。");
    }

    public Task<FirstRunWorkflowState> CreateFirstRunLibraryAsync(
        string displayName,
        CancellationToken cancellationToken = default)
    {
        return _services.FirstRunWorkflow.CreateLibraryAsync(displayName, cancellationToken);
    }

    /// <summary>Wraps <see cref="FirstRunWorkflow.ScanAndImportAsync"/> so callers do not
    /// need to reach into the workflow/discovery service pair directly.</summary>
    public async Task<FirstRunImportResult> ScanDirectoryAndImportAsync(
        SelectedFileSearchRoot selectedRoot,
        string? libraryId,
        CancellationToken cancellationToken = default,
        Action<int?, int?, string, string?>? progress = null)
    {
        FirstRunImportResult result = await _services.FirstRunWorkflow.ScanAndImportAsync(
            selectedRoot,
            libraryId,
            cancellationToken,
            progress);
        if (result.IsSuccess && result.State.CurrentStep == FirstRunStep.MinerUConfig)
        {
            Result<FileSearchRoot> root =
                await _services.FileResolution.AddSearchRootAsync(selectedRoot, cancellationToken);
            if (root.IsFailure && root.ErrorCode != AppErrorCodes.InvalidState)
            {
                return result with
                {
                    State = result.State with
                    {
                        CurrentStep = FirstRunStep.Scan,
                        LastError = root.ErrorMessage ?? "无法登记文件搜索根。"
                    }
                };
            }
        }

        return result;
    }

    /// <summary>Wraps <see cref="FirstRunWorkflow.ImportPdfAsync"/> for a single PDF chosen by the caller.</summary>
    public Task<FirstRunWorkflowState> ImportFirstRunPdfAsync(
        PdfImportRequest request,
        CancellationToken cancellationToken = default)
    {
        return _services.FirstRunWorkflow.ImportPdfAsync(request, cancellationToken);
    }

    /// <summary>True when the engine requires a MinerU API token before OCR can run.</summary>
    public static bool RequiresMinerUToken(string engineId, OcrEngineCapability capability)
    {
        return engineId == OcrEngineIds.MinerU && capability.RequiresCredential;
    }

    /// <summary>
    /// Ensures the default OCR preset exists for the engine, creating it on first use.
    /// Replaces the ViewModel helper that threw on failure; errors surface as Result failures.
    /// </summary>
    public async Task<Result<OcrPresetId>> EnsurePresetForEngineAsync(
        string engineId,
        CancellationToken cancellationToken = default)
    {
        return await _services.OcrDefaults.EnsurePresetAsync(engineId, cancellationToken);
    }

    /// <summary>
    /// Enqueues document OCR for the given items using the resolved engine: adapter lookup,
    /// MinerU token gating, default preset ensure, then one queue task per item. Items without
    /// a usable document source are counted as skipped; per-item failures are collected in the
    /// summary instead of being reported through dialogs.
    /// </summary>
    public Task<Result<OcrEnqueueSummary>> EnqueueOcrForItemsAsync(
        IReadOnlyList<OcrEnqueueItem> items,
        string engineId,
        string priority,
        string? minerUTokenOverride = null,
        CancellationToken cancellationToken = default)
    {
        return EnqueueOcrForItemsCoreAsync(items, priority,
            async ct => await EnsurePresetForEngineAsync(engineId, ct), minerUTokenOverride,
            cancellationToken);
    }

    /// <summary>
    /// Enqueues document OCR under an explicitly chosen preset. The preset id is validated
    /// library-safely by the caller's selection; here the frozen version supplies the engine,
    /// so no same-engine preset can be substituted behind the user's back.
    /// </summary>
    public Task<Result<OcrEnqueueSummary>> EnqueueOcrForItemsAsync(
        IReadOnlyList<OcrEnqueueItem> items,
        OcrPresetId presetId,
        string priority,
        string? minerUTokenOverride = null,
        CancellationToken cancellationToken = default)
    {
        return EnqueueOcrForItemsCoreAsync(items, priority,
            ct => Task.FromResult(Result<OcrPresetId>.Success(presetId)), minerUTokenOverride,
            cancellationToken);
    }

    private async Task<Result<OcrEnqueueSummary>> EnqueueOcrForItemsCoreAsync(
        IReadOnlyList<OcrEnqueueItem> items,
        string priority,
        Func<CancellationToken, Task<Result<OcrPresetId>>> resolvePreset,
        string? minerUTokenOverride,
        CancellationToken cancellationToken)
    {
        if (items.Count == 0)
        {
            return Result<OcrEnqueueSummary>.Failure(AppErrorCodes.ValidationFailed, "请先选择题录。");
        }

        Result<OcrPresetId> preset = await resolvePreset(cancellationToken);
        if (preset.IsFailure)
        {
            return Result<OcrEnqueueSummary>.Failure(
                preset.ErrorCode ?? AppErrorCodes.InvalidState,
                $"OCR preset 不可用：{preset.ErrorMessage}");
        }

        Result<OcrPresetVersion> presetVersion =
            await _services.OcrPresets.GetCurrentVersionAsync(preset.Value, cancellationToken);
        if (presetVersion.IsFailure)
        {
            return Result<OcrEnqueueSummary>.Failure(
                presetVersion.ErrorCode ?? AppErrorCodes.InvalidState,
                $"OCR preset 不可用：{presetVersion.ErrorMessage}");
        }

        string engineId = presetVersion.Value.EngineId;
        // Capability from registry metadata — extension/native engines resolve here without a
        // registered adapter, and credential gating follows the declared definition rather than
        // an unconditional MinerU preflight for every selected preset.
        Result<OcrEngineDefinition> definition =
            await _services.OcrDefaults.GetEngineDefinitionAsync(engineId, cancellationToken);
        if (definition.IsFailure)
        {
            return Result<OcrEnqueueSummary>.Failure(
                AppErrorCodes.NotFound,
                $"未注册 OCR 引擎：{engineId}");
        }

        if (definition.Value.RequiresCredential)
        {
            string token = !string.IsNullOrWhiteSpace(minerUTokenOverride)
                ? minerUTokenOverride.Trim()
                : await ResolvePersistedMinerUTokenAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(token))
            {
                return Result<OcrEnqueueSummary>.Failure(
                    MinerUTokenRequiredErrorCode,
                    $"运行 OCR 前需要 {engineId} 的 API token。请先在设置中完成配置。");
            }
        }

        int succeeded = 0;
        int failed = 0;
        int skipped = 0;
        List<OcrEnqueueFailure> failures = [];
        IOcrQueueScheduler? observedQueue = null;
        foreach (OcrEnqueueItem item in items)
        {
            if (string.IsNullOrWhiteSpace(item.DocumentInstanceId) || string.IsNullOrWhiteSpace(item.SourcePath))
            {
                skipped++;
                continue;
            }

            DocumentInstanceId documentInstanceId;
            try
            {
                documentInstanceId = DocumentInstanceId.Parse(item.DocumentInstanceId);
            }
            catch (FormatException)
            {
                failed++;
                failures.Add(new OcrEnqueueFailure(item.Title, "文档标识无效。", item.ItemId));
                continue;
            }

            Result<OcrQueueTask> queued = await QueueOcrForItemAsync(
                documentInstanceId,
                preset.Value,
                priority,
                cancellationToken);
            if (queued.IsSuccess)
            {
                succeeded++;
            }
            else
            {
                failed++;
                failures.Add(new OcrEnqueueFailure(
                    item.Title,
                    queued.ErrorMessage ?? "未知错误", item.ItemId));
            }
        }

        Result<IOcrQueueScheduler> queue = await _services.GetOcrQueueAsync(cancellationToken);
        if (queue.IsSuccess)
        {
            observedQueue = queue.Value;
        }

        return Result<OcrEnqueueSummary>.Success(
            new OcrEnqueueSummary(succeeded, failed, skipped, failures, observedQueue));
    }

    private async Task<string> ResolvePersistedMinerUTokenAsync(CancellationToken cancellationToken)
    {
        Result<string> secret =
            await _services.Credentials.GetActiveSecretForProviderAsync(ProviderIds.MinerU, cancellationToken);
        return secret.IsSuccess ? secret.Value : "";
    }

    private async Task<Result<OcrQueueTask>> QueueOcrForItemAsync(
        DocumentInstanceId documentInstanceId,
        OcrPresetId presetId,
        string priority,
        CancellationToken cancellationToken)
    {
        Result<IReadOnlyList<Page>> pages =
            await _services.Pages.ListPagesAsync(documentInstanceId, cancellationToken);
        if (pages.IsFailure)
        {
            return Result<OcrQueueTask>.Failure(pages.ErrorCode!, pages.ErrorMessage!);
        }

        PageId[] pageIds = pages.Value.Select(static page => page.PageId).ToArray();
        if (pageIds.Length == 0)
        {
            return Result<OcrQueueTask>.Failure(
                AppErrorCodes.ValidationFailed,
                "Document instance has no pages to OCR.");
        }

        Result<OcrPresetVersion> version =
            await _services.OcrPresets.GetCurrentVersionAsync(presetId, cancellationToken);
        if (version.IsFailure)
        {
            return Result<OcrQueueTask>.Failure(version.ErrorCode!, version.ErrorMessage!);
        }

        Result<IOcrQueueScheduler> queue = await _services.GetOcrQueueAsync(cancellationToken);
        if (queue.IsFailure)
        {
            return Result<OcrQueueTask>.Failure(queue.ErrorCode!, queue.ErrorMessage!);
        }

        (string adapterKind, string? providerId) = _services.OcrDefaults.QueueRoutingFor(version.Value.EngineId);
        return await _services.Ocr.QueueDocumentOcrAsync(
            documentInstanceId,
            presetId,
            pageIds,
            version.Value.EngineId,
            adapterKind,
            providerId,
            priority,
            cancellationToken);
    }
}

/// <summary>A file import preview with the source snapshot retained for application by its library host.</summary>
public sealed class BiblatexFileImportPlan
{
    internal BiblatexFileImportPlan(HostServices host, string sourcePath, IReadOnlyList<BiblatexEntryDto> entries,
        BiblatexBatchImportPlan batch)
    {
        Host = host;
        SourcePath = sourcePath;
        Entries = entries;
        Batch = batch;
        PreviewedCandidateIds = batch.Groups.ToFrozenDictionary(
            static group => group.Source.SourceEntryKey,
            static group => group.Candidates.Select(static candidate => candidate.ItemId)
                .ToFrozenSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
    }

    public string SourceFileName => Path.GetFileName(SourcePath);
    public BiblatexBatchImportPlan Batch { get; }

    internal HostServices Host { get; }
    internal string SourcePath { get; }
    internal IReadOnlyList<BiblatexEntryDto> Entries { get; }
    internal FrozenDictionary<string, FrozenSet<string>> PreviewedCandidateIds { get; }
}
