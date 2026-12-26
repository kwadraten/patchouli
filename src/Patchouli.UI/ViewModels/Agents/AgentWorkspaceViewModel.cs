using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Agents;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Terminal;
using Patchouli.UI.Device;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels.Dialogs;

namespace Patchouli.UI.ViewModels.Agents;

public sealed class AgentItemReferenceViewModel
{
    public AgentItemReferenceViewModel(LibraryItemRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        ItemId = row.ItemId;
        ItemIdText = row.ItemId.ToString();
        string itemUri = $"patchouli://items/{ItemIdText}.yml";
        CanonicalUri = PatchouliUriNavigationParser.ParseInput(itemUri).Target?.CanonicalUri ?? itemUri;
        Title = string.IsNullOrWhiteSpace(row.Title) ? UiText.Get("UntitledItem") : row.Title.Trim();
        ItemType = row.ItemType;
        Authors = row.Authors;
    }

    public ItemId ItemId { get; }
    public string ItemIdText { get; }
    public string CanonicalUri { get; }
    public string Title { get; }
    public string ItemType { get; }
    public string Authors { get; }

    public string ReferenceText =>
        UiText.Format("CanonicalURI", Title.Replace('\r', ' ').Replace('\n', ' '), CanonicalUri);

    public string SearchText => $"{Title}\n{ItemIdText}\n{CanonicalUri}\n{ItemType}\n{Authors}";
}

public sealed record AgentPromptPreset(string Key, string Title, string Template);

public sealed partial class AgentWorkspaceViewModel : ViewModelBase
{
    private static readonly IReadOnlyList<AgentPromptPreset> PromptPresets =
    [
        new("organize",
            UiText.Get("OrganizeItems"),
            UiText.Get("OrganizeItemsPrompt")),
        new("investigate",
            UiText.Get("ResearchATopic"),
            UiText.Get("ResearchTopicPrompt")),
        new("outline",
            UiText.Get("ReviewLiterature"),
            UiText.Get("ReviewLiteraturePrompt")),
        new("socratic",
            UiText.Get("QuizMe"),
            UiText.Get("QuizPrompt"))
    ];

    private readonly MainWindowViewModel _main;
    private readonly TerminalSessionManager _sessions = new();
    private readonly List<AgentItemReferenceViewModel> _allItems = [];
    private string _mcpToken = CreatePlaceholderMcpToken();
    private bool _mcpTokenFromSettings;
    private HostServices? _services;
    private AgentLaunchSpec? _launchSpec;
    private EmbeddedTerminal? _terminal;
    private CancellationTokenSource? _itemLoadCancellation;
    private bool _agentReady;
    private bool _isRefreshing;
    private bool _isLoadingItems;
    private bool _isStopping;
    private bool _shutdown;
    private bool _isSwitching;
    private bool _isWritingMcpConfig;

    public AgentWorkspaceViewModel(MainWindowViewModel main)
    {
        ArgumentNullException.ThrowIfNull(main);
        _main = main;
        StartCommand = new AsyncCommand(StartAsync, activityTracker: _main.ActivityTracker);
        RefreshAgentCommand = new AsyncCommand(() => RefreshAsync(true), activityTracker: _main.ActivityTracker);
        OpenAgentSettingsCommand = new AsyncCommand(OpenAgentSettingsAsync, activityTracker: _main.ActivityTracker);
        WriteMcpConfigCommand = new AsyncCommand(WriteMcpConfigAsync, activityTracker: _main.ActivityTracker);
        OpenItemPickerCommand = new AsyncCommand(OpenItemPickerAsync, activityTracker: _main.ActivityTracker);
        RefreshItemsCommand = new AsyncCommand(RefreshItemsAsync, activityTracker: _main.ActivityTracker);
        CloseItemPickerCommand = new RelayCommand(_ => CloseItemPicker());
    }

    public IReadOnlyList<AgentPromptPreset> Presets => PromptPresets;

    public ObservableCollection<AgentItemReferenceViewModel> FilteredItems { get; } = new();

    [ObservableProperty] public partial string AgentDisplayName { get; private set; } = "Agent";

    [ObservableProperty] public partial string AgentVersionText { get; private set; } = UiText.Get("Unchecked");

    [ObservableProperty] public partial string ConnectionStatusText { get; private set; } = UiText.Get("NotStarted");

    [ObservableProperty] public partial string EmptyStateTitle { get; private set; } = UiText.Get("DetectingAgents");

    [ObservableProperty]
    public partial string EmptyStateMessage { get; private set; } =
        UiText.Get("ReadingAgentIntegrationSettingsAndExecutables");

    [ObservableProperty] public partial string McpStatusText { get; private set; } = "";

    public IReadOnlyList<AgentCatalogEntry> Agents { get; } = AgentCatalog.All
        .Where(entry => entry.Kind == AgentLaunchKind.NativeTui).ToArray();

    [ObservableProperty] public partial AgentCatalogEntry? SelectedAgent { get; private set; }

    [ObservableProperty] public partial string ItemSearchText { get; set; } = "";

    [ObservableProperty] public partial AgentItemReferenceViewModel? SelectedItem { get; set; }

    [ObservableProperty] public partial bool IsItemPickerOpen { get; set; }

    [ObservableProperty]
    public partial string ItemPickerStatusText { get; private set; } = UiText.Get("ItemsNotLoadedYet");

    [ObservableProperty] public partial bool IsChecking { get; private set; }

    [ObservableProperty] public partial bool IsStarting { get; private set; }

    [ObservableProperty] public partial bool IsRunning { get; private set; }

    [ObservableProperty] public partial bool HasLaunched { get; private set; }

    [ObservableProperty] public partial bool IsIntegrationDisabled { get; private set; }

    [ObservableProperty] public partial bool IsAgentMissing { get; private set; }

    [ObservableProperty] public partial bool IsLoadingItems { get; private set; }

    [ExcludeFromDerivedGeneration] public EmbeddedTerminal? Terminal { get; private set; }

    [ExcludeFromDerivedGeneration] public bool IsAgentReady => _agentReady;

    [ExcludeFromDerivedGeneration]
    public bool IsBusy => IsChecking || IsStarting || _isStopping || _isSwitching || _isWritingMcpConfig;

    [ExcludeFromDerivedGeneration] public bool ShowEmptyState => !HasLaunched;
    [ExcludeFromDerivedGeneration] public bool ShowTerminal => HasLaunched;
    [ExcludeFromDerivedGeneration] public bool CanStart => IsAgentReady && !IsBusy && !IsRunning;
    [ExcludeFromDerivedGeneration] public bool CanWriteMcpConfig => HasLaunched && !IsBusy;

    [ExcludeFromDerivedGeneration]
    public bool ShowSettingsShortcut =>
        IsIntegrationDisabled || IsAgentMissing || (!IsAgentReady && !IsChecking && _services is not null);

    [ExcludeFromDerivedGeneration] public bool ShowRetryShortcut => !IsChecking && !IsStarting;
    [ExcludeFromDerivedGeneration] public bool ShowStartShortcut => CanStart && !HasLaunched;
    [ExcludeFromDerivedGeneration] public bool HasActiveSession => IsStarting || (IsRunning && _terminal is not null);

    internal bool CloseApproved { get; set; }

    public AsyncCommand StartCommand { get; }
    public AsyncCommand RefreshAgentCommand { get; }
    public AsyncCommand OpenAgentSettingsCommand { get; }
    public AsyncCommand WriteMcpConfigCommand { get; }
    public AsyncCommand OpenItemPickerCommand { get; }
    public AsyncCommand RefreshItemsCommand { get; }
    public RelayCommand CloseItemPickerCommand { get; }

    partial void OnSelectedItemChanged(AgentItemReferenceViewModel? value)
    {
        RaiseDerivedState();
    }

    partial void OnHasLaunchedChanged(bool value)
    {
        RaiseDerivedState();
    }

    partial void OnIsRunningChanged(bool value)
    {
        RaiseDerivedState();
    }

    partial void OnItemSearchTextChanged(string value)
    {
        FilterItems();
    }

    partial void OnIsCheckingChanged(bool value)
    {
        RaiseDerivedState();
    }

    partial void OnIsStartingChanged(bool value)
    {
        RaiseDerivedState();
    }

    partial void OnIsIntegrationDisabledChanged(bool value)
    {
        RaiseDerivedState();
    }

    partial void OnIsAgentMissingChanged(bool value)
    {
        RaiseDerivedState();
    }

    public void OnPageAttached()
    {
        if (!_shutdown)
        {
            EnsureTerminal();
        }

        RefreshConnectionFromTerminal();
    }

    public void OnPageActivated()
    {
        RefreshConnectionFromTerminal();
        if (!_shutdown)
        {
            RefreshAsync(false).Observe("agent-workspace", "refresh-on-activate");
        }
    }

    public void OnPageClosed()
    {
        CloseApproved = false;
        ResetTerminal();

        RaiseDerivedState();
    }

    public async Task RefreshAsync(bool forceDetection)
    {
        if (_shutdown || _isRefreshing || IsStarting || _isWritingMcpConfig)
        {
            return;
        }

        _isRefreshing = true;
        IsChecking = true;
        RaiseDerivedState();
        try
        {
            if (!_main.HasOpenRuntimeDatabase)
            {
                ApplyUnavailableState();
                return;
            }

            HostServices services = await _main.ServicesAsync();
            if (_services is not null && !ReferenceEquals(_services, services))
            {
                if (IsRunning)
                {
                    await StopSessionAsync(UiText.Get("LibraryChangedPreviousAgentSessionStopped"));
                }

                _allItems.Clear();
                FilteredItems.Clear();
                ItemPickerStatusText = UiText.Get("LibraryChangedReloadItems");
                _launchSpec = null;
                HasLaunched = false;
                McpStatusText = "";
            }

            _services = services;
            IDeviceAgentRuntime runtime = services.CreateDeviceAgentRuntime();
            AgentIntegrationAppSettings settings = runtime.Settings.Normalize();
            AgentCatalogEntry? entry = AgentCatalog.Find(settings.SelectedAgentId) ?? AgentCatalog.Default;
            if (entry is null)
            {
                ApplyFailure(UiText.Get("NoAgentsAvailable"), UiText.Get("TheAgentCatalogIsEmptyNoAgent"));
                return;
            }

            SelectedAgent = entry;
            AgentDisplayName = entry.DisplayName;
            if (!settings.Enabled)
            {
                ApplyDisabledState();
                return;
            }

            AgentDetectionResult detection = await runtime.DetectAsync(entry, settings, forceDetection);
            ApplyDetection(entry, detection);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ApplyFailure(UiText.Get("CannotDetectAgents"), exception.Message);
        }
        finally
        {
            _isRefreshing = false;
            IsChecking = false;
            RaiseDerivedState();
        }
    }

    private async Task StartAsync()
    {
        if (_shutdown || IsRunning || IsStarting || _isSwitching || _isRefreshing || _isStopping || _isWritingMcpConfig)
        {
            return;
        }

        if (!_main.HasOpenRuntimeDatabase)
        {
            ApplyUnavailableState();
            return;
        }

        IsStarting = true;
        ConnectionStatusText = UiText.Get("Starting");
        EmptyStateTitle = UiText.Format("StartingFormat", AgentDisplayName);
        EmptyStateMessage = UiText.Get("PreparingAgentEnvironment");
        RaiseDerivedState();
        try
        {
            HostServices services = await _main.ServicesAsync();
            _services = services;
            IDeviceAgentRuntime runtime = services.CreateDeviceAgentRuntime();
            AgentIntegrationAppSettings settings = runtime.Settings.Normalize();
            if (!settings.Enabled)
            {
                ApplyDisabledState();
                return;
            }

            AgentCatalogEntry? entry = AgentCatalog.Find(settings.SelectedAgentId) ?? AgentCatalog.Default;
            if (entry is null)
            {
                ApplyFailure(UiText.Get("NoAgentsAvailable"), UiText.Get("TheAgentCatalogIsEmptyNoAgent"));
                return;
            }

            SelectedAgent = entry;
            AgentDisplayName = entry.DisplayName;
            AgentLaunchContext context = await CreateLaunchContextAsync(services);
            Result<AgentLaunchSpec> prepared = await runtime.PrepareLaunchAsync(
                entry.Id, settings, context);
            if (prepared.IsFailure)
            {
                if (string.Equals(prepared.ErrorCode, AgentIntegrationErrorCodes.NotInstalled,
                        StringComparison.Ordinal))
                {
                    ApplyMissingState(entry, null);
                }
                else if (string.Equals(prepared.ErrorCode, AgentIntegrationErrorCodes.Disabled,
                             StringComparison.Ordinal))
                {
                    ApplyDisabledState();
                }
                else
                {
                    ApplyFailure(UiText.Format("CannotStart", entry.DisplayName),
                        prepared.ErrorMessage ?? UiText.Get("StartupPreparationFailed"));
                }

                _main.ReportError(prepared.ErrorMessage ?? UiText.Get("CannotStartAgent"));
                return;
            }

            AgentLaunchSpec spec = prepared.Value;
            _launchSpec = spec;
            AgentVersionText = string.IsNullOrWhiteSpace(spec.Version) ? UiText.Get("UnknownVersion") : spec.Version;
            TerminalSessionOptions options = CreateTerminalOptions(spec);
            EmbeddedTerminal terminal = EnsureTerminal();
            await _sessions.StartAsync(terminal, options);
            HasLaunched = true;
            IsRunning = terminal.IsRunning;
            ConnectionStatusText = IsRunning ? UiText.Get("Connected") : UiText.Get("ExitedImmediatelyAfterStartup");
            McpStatusText = "";
            EmptyStateTitle = UiText.Format("Started", spec.DisplayName);
            EmptyStateMessage = UiText.Get("AgentRunningInThisTerminal");
            _main.Report(UiText.Format("StartedTerminalProcess", spec.DisplayName, terminal.Pid));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ApplyFailure(UiText.Format("CannotStart", AgentDisplayName), exception.Message);
            _main.ReportError(UiText.Format("CannotStartAgentFormat", exception.Message));
        }
        finally
        {
            IsStarting = false;
            RaiseDerivedState();
        }
    }

    public async Task SwitchAgentAsync(string agentId)
    {
        if (_shutdown || IsBusy || string.Equals(SelectedAgent?.Id, agentId, StringComparison.Ordinal))
        {
            return;
        }

        AgentCatalogEntry? entry = AgentCatalog.Find(agentId);
        if (entry is null || !_main.HasOpenRuntimeDatabase)
        {
            return;
        }

        _isSwitching = true;
        RaiseDerivedState();
        try
        {
            if (HasActiveSession && !await ConfirmTerminationAsync(UiText.Get("SwitchAgent"),
                    UiText.Get("AgentSwitchConfirmation"), UiText.Get("TerminateAndSwitch")))
            {
                return;
            }

            if (!await StopSessionAsync(null))
            {
                return;
            }

            ResetTerminal();
            SettingsSaveResult saved = await _main.DeviceSettingsOwner.SaveSelectedAgentAsync(entry.Id);
            if (!saved.IsSuccess)
            {
                _main.ReportError(saved.ErrorMessage ?? UiText.Get("CannotSaveAgentSelection"));
                return;
            }

            HostServices services = await _main.ServicesAsync();
            services.CreateDeviceAgentRuntime().UpdateSettings(_main.DeviceSettingsOwner.PresentedSettings.Agents);
            await RefreshAsync(false);
            _isSwitching = false;
            if (CanStart)
            {
                await StartAsync();
            }
        }
        finally
        {
            _isSwitching = false;
            RaiseDerivedState();
        }
    }

    private void ResetTerminal()
    {
        if (_terminal is not null)
        {
            _terminal.Exited -= OnTerminalExited;
            _terminal.LinkActivated -= OnTerminalLinkActivated;
            _terminal.Dispose();
            _terminal = null;
        }

        Terminal = null;
        Raise(nameof(Terminal));
        IsRunning = false;
        HasLaunched = false;
        _launchSpec = null;
        McpStatusText = "";
    }

    private async Task<bool> StopSessionAsync(string? statusMessage)
    {
        if (_terminal is null)
        {
            IsRunning = false;
            RaiseDerivedState();
            return true;
        }

        _isStopping = true;
        RaiseDerivedState();
        try
        {
            bool stopped = await _sessions.StopAsync(_terminal);
            IsRunning = !stopped && _terminal.IsRunning;
            ConnectionStatusText = stopped ? UiText.Get("Stopped") : UiText.Get("StopFailedProcessStillRunning");
            if (!string.IsNullOrWhiteSpace(statusMessage))
            {
                _main.Report(statusMessage);
            }

            return stopped;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ConnectionStatusText = UiText.Get("StopFailed");
            _main.ReportError(UiText.Format("CannotStopAgent", exception.Message));
            return false;
        }
        finally
        {
            _isStopping = false;
            RaiseDerivedState();
        }
    }

    private EmbeddedTerminal EnsureTerminal()
    {
        if (_terminal is not null)
        {
            return _terminal;
        }

        EmbeddedTerminal terminal = _sessions.CreateTerminal();
        terminal.Exited += OnTerminalExited;
        terminal.LinkActivated += OnTerminalLinkActivated;
        terminal.TerminalControl.FontSize = 13;
        terminal.TerminalControl.Background = new SolidColorBrush(Color.Parse("#101014"));
        terminal.TerminalControl.Foreground = new SolidColorBrush(Color.Parse("#E8E8EC"));
        _terminal = terminal;
        Terminal = terminal;
        Raise(nameof(Terminal));
        return terminal;
    }

    private void OnTerminalExited(object? sender, TerminalExitedEventArgs args)
    {
        if (_shutdown)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyExited(args);
            return;
        }

        Dispatcher.UIThread.Post(() => ApplyExited(args));
    }

    private void OnTerminalLinkActivated(object? sender, TerminalLinkActivatedEventArgs args)
    {
        if (_shutdown || !ReferenceEquals(sender, _terminal))
        {
            return;
        }

        _main.Links.NavigateAsync(args.Url).Observe("agent-workspace", "terminal-link");
    }

    private void ApplyExited(TerminalExitedEventArgs args)
    {
        if (_shutdown || _terminal?.IsRunning == true)
        {
            return;
        }

        IsRunning = false;
        if (!_isStopping)
        {
            ConnectionStatusText = args.ExitCodeKnown
                ? UiText.Format("ExitedCode", args.ExitCode)
                : UiText.Get("Exited");
        }

        RaiseDerivedState();
    }

    private void RefreshConnectionFromTerminal()
    {
        if (_terminal is null)
        {
            return;
        }

        IsRunning = _terminal.IsRunning;
        if (IsRunning)
        {
            HasLaunched = true;
            ConnectionStatusText = UiText.Get("Connected");
        }

        RaiseDerivedState();
    }

    private async Task<AgentLaunchContext> CreateLaunchContextAsync(HostServices services)
    {
        string? libraryId = null;
        Result<LibraryMetadata> library = await Task.Run(() => services.Library.GetCurrentLibraryAsync());
        if (library.IsSuccess)
        {
            libraryId = library.Value.LibraryId.ToString();
        }

        await ResolveMcpTokenAsync(services);
        Uri? endpoint = Uri.TryCreate(_main.McpEndpoint, UriKind.Absolute, out Uri? parsed) ? parsed : null;
        return new AgentLaunchContext(libraryId, endpoint, _mcpToken);
    }

    private async Task ResolveMcpTokenAsync(HostServices services)
    {
        Result<McpServerSettings> configured = await Task.Run(() => services.McpSettings.GetSettingsAsync());
        if (configured.IsSuccess &&
            (configured.Value.AuthRequired || !IsLoopbackBind(configured.Value.BindAddress)) &&
            !string.IsNullOrWhiteSpace(configured.Value.Token))
        {
            _mcpToken = configured.Value.Token.Trim();
            _mcpTokenFromSettings = true;
            return;
        }

        if (_mcpTokenFromSettings)
        {
            _mcpToken = CreatePlaceholderMcpToken();
            _mcpTokenFromSettings = false;
        }
    }

    private static bool IsLoopbackBind(string bindAddress)
    {
        string bind = bindAddress.Trim();
        return string.Equals(bind, "127.0.0.1", StringComparison.Ordinal) ||
               string.Equals(bind, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static string CreatePlaceholderMcpToken()
    {
        return Guid.NewGuid().ToString("N");
    }

    private static TerminalSessionOptions CreateTerminalOptions(AgentLaunchSpec spec)
    {
        if (!spec.RequiresShell)
        {
            return new TerminalSessionOptions
            {
                Executable = spec.ExecutablePath,
                Arguments = spec.Arguments,
                WorkingDirectory = spec.WorkingDirectory,
                EnvironmentVariables = spec.Environment
            };
        }

        ShellCommand shell = DefaultShellResolver.Resolve();
        List<string> arguments = [.. shell.Arguments];
        bool verbatim = false;
        if (IsPowerShell(shell.Executable))
        {
            arguments.Add("-Command");
            arguments.Add(BuildPowerShellCommand(spec));
        }
        else if (IsCommandProcessor(shell.Executable))
        {
            arguments.Add("/d");
            arguments.Add("/s");
            arguments.Add("/c");
            arguments.Add(BuildCommandProcessorCommand(spec));
            verbatim = true;
        }
        else
        {
            arguments.Add("-lc");
            arguments.Add(BuildPosixCommand(spec));
        }

        return new TerminalSessionOptions
        {
            Executable = shell.Executable,
            Arguments = arguments,
            WorkingDirectory = spec.WorkingDirectory,
            EnvironmentVariables = spec.Environment,
            VerbatimCommandLine = verbatim
        };
    }

    private static bool IsPowerShell(string executable)
    {
        string name = Path.GetFileNameWithoutExtension(executable);
        return name.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("powershell", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCommandProcessor(string executable)
    {
        return Path.GetFileNameWithoutExtension(executable).Equals("cmd", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildPowerShellCommand(AgentLaunchSpec spec)
    {
        StringBuilder builder = new("& ");
        builder.Append(QuotePowerShell(spec.ExecutablePath));
        foreach (string argument in spec.Arguments)
        {
            builder.Append(' ').Append(QuotePowerShell(argument));
        }

        return builder.ToString();
    }

    private static string BuildPosixCommand(AgentLaunchSpec spec)
    {
        StringBuilder builder = new(QuotePosix(spec.ExecutablePath));
        foreach (string argument in spec.Arguments)
        {
            builder.Append(' ').Append(QuotePosix(argument));
        }

        return builder.ToString();
    }

    private static string BuildCommandProcessorCommand(AgentLaunchSpec spec)
    {
        StringBuilder builder = new("call ");
        builder.Append(QuoteCommandProcessor(spec.ExecutablePath));
        foreach (string argument in spec.Arguments)
        {
            builder.Append(' ').Append(QuoteCommandProcessor(argument));
        }

        return builder.ToString();
    }

    private static string QuotePowerShell(string value)
    {
        return "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    private static string QuotePosix(string value)
    {
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private static string QuoteCommandProcessor(string value)
    {
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private async Task OpenItemPickerAsync()
    {
        IsItemPickerOpen = true;
        ItemSearchText = "";
        if (_allItems.Count == 0)
        {
            await LoadItemsAsync();
        }
        else
        {
            FilterItems();
        }
    }

    private async Task RefreshItemsAsync()
    {
        await LoadItemsAsync();
    }

    public void CloseItemPicker()
    {
        IsItemPickerOpen = false;
    }

    public void MoveItemSelection(int delta)
    {
        if (FilteredItems.Count == 0)
        {
            return;
        }

        int index = SelectedItem is null ? -1 : FilteredItems.IndexOf(SelectedItem);
        index = index < 0
            ? delta >= 0 ? 0 : FilteredItems.Count - 1
            : Math.Clamp(index + delta, 0, FilteredItems.Count - 1);
        SelectedItem = FilteredItems[index];
    }

    public async Task CommitSelectedItemAsync()
    {
        AgentItemReferenceViewModel? item = SelectedItem;
        if (item is null || !await PasteIntoTerminalAsync(item.ReferenceText))
        {
            return;
        }

        CloseItemPicker();
        _main.Report(UiText.Format("PastedItemReferenceWithoutSending", item.Title));
    }

    private async Task LoadItemsAsync()
    {
        if (_isLoadingItems)
        {
            return;
        }

        if (!_main.HasOpenRuntimeDatabase)
        {
            ItemPickerStatusText = UiText.Get("OpenALibraryFirst");
            return;
        }

        _isLoadingItems = true;
        IsLoadingItems = true;
        ItemPickerStatusText = UiText.Get("LoadingItems");
        _itemLoadCancellation?.Cancel();
        _itemLoadCancellation?.Dispose();
        CancellationTokenSource cancellation = new();
        _itemLoadCancellation = cancellation;
        try
        {
            HostServices services = await _main.ServicesAsync();
            int generation = _main.LibraryGeneration;
            CancellationToken token = cancellation.Token;
            Result<IReadOnlyList<LibraryItemRow>> rows = await Task.Run(() => services.LibraryItems.ListRowsAsync(
                cancellationToken: token), token);
            if (!_main.IsCurrentLibraryContext(services, generation))
            {
                return;
            }

            if (cancellation.IsCancellationRequested || _shutdown)
            {
                return;
            }

            if (rows.IsFailure)
            {
                ItemPickerStatusText = UiText.Format("CannotReadItems", rows.ErrorMessage);
                return;
            }

            _allItems.Clear();
            _allItems.AddRange(rows.Value.Select(row => new AgentItemReferenceViewModel(row)));
            FilterItems();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ItemPickerStatusText = UiText.Format("CannotReadItems", exception.Message);
        }
        finally
        {
            _isLoadingItems = false;
            IsLoadingItems = false;
        }
    }

    private void FilterItems()
    {
        string query = ItemSearchText.Trim();
        FilteredItems.Clear();
        foreach (AgentItemReferenceViewModel item in _allItems)
        {
            if (query.Length == 0 ||
                item.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredItems.Add(item);
            }
        }

        SelectedItem = FilteredItems.FirstOrDefault();
        ItemPickerStatusText = _allItems.Count == 0
            ? IsLoadingItems ? UiText.Get("LoadingItems") : UiText.Get("LibraryHasNoItemsYet")
            : query.Length == 0
                ? UiText.Format("TotalItems", _allItems.Count)
                : UiText.Format("Matches", FilteredItems.Count, _allItems.Count);
        RaiseDerivedState();
    }

    public async Task ApplyPresetAsync(string? key)
    {
        AgentPromptPreset? preset = PromptPresets.FirstOrDefault(candidate =>
            string.Equals(candidate.Key, key, StringComparison.Ordinal));
        if (preset is not null && await PasteIntoTerminalAsync(preset.Template))
        {
            _main.Report(UiText.Format("PastedPromptWithoutSending", preset.Title));
        }
    }

    private async Task<bool> PasteIntoTerminalAsync(string text)
    {
        if (_terminal is null || !_terminal.IsRunning)
        {
            _main.ReportError(UiText.Get("StartAgentBeforePasting"));
            return false;
        }

        try
        {
            await _terminal.PasteTextAsync(text);
            Dispatcher.UIThread.Post(() => _terminal?.TerminalControl.Focus(), DispatcherPriority.Input);
            return true;
        }
        catch (Exception exception)
        {
            _main.ReportError(UiText.Format("PasteIntoTerminalFailed", exception.Message));
            return false;
        }
    }

    private async Task WriteMcpConfigAsync()
    {
        if (_shutdown || IsBusy)
        {
            return;
        }

        if (_services is null || _launchSpec is null || _terminal is null)
        {
            _main.ReportError(UiText.Get("StartAnAgentBeforeWritingTheMCP"));
            return;
        }

        HostServices services = _services;
        AgentLaunchSpec spec = _launchSpec;
        EmbeddedTerminal terminal = _terminal;
        int generation = _main.LibraryGeneration;

        bool IsCurrentSession()
        {
            return !_shutdown && _main.IsCurrentLibraryContext(services, generation)
                              && ReferenceEquals(_launchSpec, spec) && ReferenceEquals(_terminal, terminal);
        }

        AgentCatalogEntry? entry = AgentCatalog.Find(spec.AgentId);
        if (entry is null)
        {
            _main.ReportError(UiText.Get("CurrentAgentMissingFromCatalogCannotGenerate"));
            return;
        }

        if (!Uri.TryCreate(_main.McpEndpoint, UriKind.Absolute, out Uri? endpoint))
        {
            _main.ReportError(UiText.Get("InvalidMCPServiceAddressCannotGenerateConfiguration"));
            return;
        }

        bool written = false;
        _isWritingMcpConfig = true;
        RaiseDerivedState();
        try
        {
            IDeviceAgentRuntime runtime = services.CreateDeviceAgentRuntime();
            DeviceAgentMcpConfiguration configuration = runtime.PrepareMcpConfiguration(
                entry, new AgentMcpConnection(endpoint, _mcpToken));
            AgentMcpConfigDocument document = configuration.Document;
            string workspace = Path.GetFullPath(configuration.WorkspaceDirectory);
            string target = ResolveMcpConfigTarget(document, workspace, spec.McpConfigPath);
            string preview = document.ContentWithComments ?? document.Content;
            List<string> notes = [.. document.PermissionNotes];
            if (!_main.McpServerRunning)
            {
                notes.Add(UiText.Get("StartTheMCPServiceFromTheAI"));
            }

            notes.Add(UiText.Get("AgentConfigRestartHint"));
            string environmentNote = _mcpTokenFromSettings
                ? UiText.Format("McpConfiguredTokenHint", MaskToken(_mcpToken)) +
                  UiText.Get("ItIsAvailableOnlyInThisAgent")
                : UiText.Format("McpPlaceholderTokenHint", MaskToken(_mcpToken)) +
                  UiText.Get("AuthenticationDisabledHint");
            AgentMcpConfigDialogViewModel dialog = new(
                entry.DisplayName, document.RelativePath, preview, notes, environmentNote);
            bool confirmed = await _main.Dialogs.ShowDialogAsync<bool>(dialog);
            if (!confirmed || !IsCurrentSession())
            {
                return;
            }

            string? directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(target, document.Content, new UTF8Encoding(false));
            written = true;
            if (!IsCurrentSession())
            {
                return;
            }

            McpStatusText = UiText.Format("MCPConfigurationWrittenToRestartingAgent", document.FileName);
            if (!await StopSessionAsync(null))
            {
                McpStatusText = UiText.Get("McpAgentRestartFailed");
                _main.ReportError(McpStatusText);
                return;
            }

            if (!IsCurrentSession())
            {
                return;
            }

            IsStarting = true;
            ConnectionStatusText = UiText.Get("Restarting");
            await _sessions.StartAsync(terminal, CreateTerminalOptions(spec));
            if (!IsCurrentSession())
            {
                return;
            }

            IsRunning = terminal.IsRunning;
            HasLaunched = true;
            ConnectionStatusText = IsRunning ? UiText.Get("Connected") : UiText.Get("ExitedImmediatelyAfterRestart");
            McpStatusText = IsRunning
                ? UiText.Format("MCPConfigurationWrittenToAgentRestarted", document.FileName)
                : UiText.Get("MCPConfigurationSavedAgentExitedImmediatelyAfter");
            if (IsRunning)
            {
                _main.Report(McpStatusText);
            }
            else
            {
                _main.ReportError(McpStatusText);
            }
        }
        catch (Exception exception)
        {
            McpStatusText = written
                ? UiText.Format("MCPConfigurationSavedAutomaticAgentRestartFailed", exception.Message)
                : UiText.Format("FailedToWriteMCPConfiguration", exception.Message);
            _main.ReportError(McpStatusText);
        }
        finally
        {
            IsStarting = false;
            _isWritingMcpConfig = false;
            RaiseDerivedState();
        }
    }

    private static string ResolveMcpConfigTarget(
        AgentMcpConfigDocument document,
        string workspace,
        string? launchSpecPath)
    {
        string workspacePrefix = workspace.TrimEnd(Path.DirectorySeparatorChar) +
                                 Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.IsNullOrWhiteSpace(launchSpecPath))
        {
            string preferred = Path.GetFullPath(launchSpecPath);
            if (preferred.StartsWith(workspacePrefix, comparison))
            {
                return preferred;
            }
        }

        string candidate = Path.GetFullPath(Path.Combine(workspace, document.RelativePath));
        return candidate.StartsWith(workspacePrefix, comparison)
            ? candidate
            : Path.Combine(workspace, document.FileName);
    }

    private static string MaskToken(string token)
    {
        return token.Length <= 8 ? "********" : $"{token[..4]}…{token[^4..]}";
    }

    private async Task OpenAgentSettingsAsync()
    {
        foreach (string id in new[] { "agent", "agents", "agent_integration" })
        {
            try
            {
                await _main.OpenSettingsAsync(id);
                return;
            }
            catch (ArgumentException)
            {
            }
        }

        await _main.OpenSettingsAsync("llm");
    }

    private void ApplyDisabledState()
    {
        _agentReady = false;
        IsIntegrationDisabled = true;
        IsAgentMissing = false;
        AgentVersionText = UiText.Get("NotEnabled");
        ConnectionStatusText = UiText.Get("Disabled");
        EmptyStateTitle = UiText.Get("AgentIntegrationDisabled");
        EmptyStateMessage = UiText.Get("AgentIntegrationSetupHint");
        RaiseDerivedState();
    }

    private void ApplyUnavailableState()
    {
        _agentReady = false;
        IsIntegrationDisabled = false;
        IsAgentMissing = false;
        AgentVersionText = UiText.Get("Unchecked");
        ConnectionStatusText = UiText.Get("WaitingForLibrary");
        EmptyStateTitle = UiText.Get("NoLibraryOpen");
        EmptyStateMessage = UiText.Get("OpenALibraryToSetUpThe");
        RaiseDerivedState();
    }

    private void ApplyDetection(AgentCatalogEntry entry, AgentDetectionResult detection)
    {
        AgentDisplayName = entry.DisplayName;
        if (detection.IsFound)
        {
            _agentReady = true;
            IsIntegrationDisabled = false;
            IsAgentMissing = false;
            AgentVersionText = string.IsNullOrWhiteSpace(detection.Version)
                ? UiText.Get("UnknownVersion")
                : detection.Version!;
            EmptyStateTitle = UiText.Format("IsReady", entry.DisplayName);
            EmptyStateMessage = "";
            if (IsRunning)
            {
                ConnectionStatusText = UiText.Get("Connected");
            }
            else if (!HasLaunched)
            {
                ConnectionStatusText = UiText.Get("Ready");
            }

            return;
        }

        ApplyMissingState(entry, detection);
    }

    private void ApplyMissingState(AgentCatalogEntry entry, AgentDetectionResult? detection)
    {
        _agentReady = false;
        IsIntegrationDisabled = false;
        IsAgentMissing = true;
        bool notInstalled = detection is null ||
                            detection.Status is AgentDetectionStatus.NotInstalled or
                                AgentDetectionStatus.InvalidCustomPath;
        string state = notInstalled ? UiText.Get("NotInstalled") : UiText.Get("Unavailable");
        AgentVersionText = state;
        ConnectionStatusText = state;
        EmptyStateTitle = $"{entry.DisplayName} {state}";
        string? detail = detection?.ErrorMessage;
        if (string.IsNullOrWhiteSpace(detail))
        {
            detail = UiText.Get("NoUsableExecutableDetected");
        }

        string installHint = detection?.IsInstallable == true
            ? UiText.Get("InstallationOptionsAreAvailableUnderAgentIntegration")
            : UiText.Get("CheckTheExecutablePathUnderAgentIntegration");
        EmptyStateMessage = $"{detail} {installHint}";
        RaiseDerivedState();
    }

    private void ApplyFailure(string title, string message)
    {
        _agentReady = false;
        IsIntegrationDisabled = false;
        IsAgentMissing = false;
        ConnectionStatusText = UiText.Get("Unavailable");
        EmptyStateTitle = title;
        EmptyStateMessage = message;
        RaiseDerivedState();
    }

    private void RaiseDerivedState()
    {
        Raise(nameof(IsAgentReady));
        Raise(nameof(IsBusy));
        Raise(nameof(ShowEmptyState));
        Raise(nameof(ShowTerminal));
        Raise(nameof(CanStart));
        Raise(nameof(CanWriteMcpConfig));
        Raise(nameof(ShowSettingsShortcut));
        Raise(nameof(ShowRetryShortcut));
        Raise(nameof(ShowStartShortcut));
        Raise(nameof(HasActiveSession));
    }

    private async Task<bool> ConfirmTerminationAsync(string title, string consequence, string confirmText)
    {
        ConfirmDialogResult? choice = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(title,
                UiText.Format("AnyUnfinishedTasksInMakeSureYou", AgentDisplayName, consequence),
                confirmText, confirmDanger: true));
        return choice == ConfirmDialogResult.Confirm;
    }

    internal async Task<bool> ConfirmCloseAsync()
    {
        if (IsStarting || _isSwitching || _isWritingMcpConfig)
        {
            _main.Report(UiText.Get("AgentStartupSwitchingOrConfigurationInProgress"));
            return false;
        }

        if (HasActiveSession && !await ConfirmTerminationAsync(
                UiText.Get("CloseAgentTab"), UiText.Get("ClosingThisTabWillTerminateTerminalProcesses"),
                UiText.Get("TerminateAndClose")))
        {
            return false;
        }

        CloseApproved = await StopSessionAsync(null);
        return CloseApproved;
    }

    public async Task ShutdownAsync()
    {
        if (_shutdown)
        {
            return;
        }

        _shutdown = true;
        _itemLoadCancellation?.Cancel();
        _itemLoadCancellation?.Dispose();
        _itemLoadCancellation = null;
        if (_terminal is not null)
        {
            _terminal.Exited -= OnTerminalExited;
            _terminal.LinkActivated -= OnTerminalLinkActivated;
        }

        try
        {
            await _sessions.DisposeAsync();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            _ = exception;
        }

        _terminal?.Dispose();
        _terminal = null;
        Terminal = null;
        Raise(nameof(Terminal));
        IsRunning = false;
        HasLaunched = false;
        Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _terminal is not null)
        {
            _terminal.Exited -= OnTerminalExited;
            _terminal.LinkActivated -= OnTerminalLinkActivated;
        }

        base.Dispose(disposing);
    }
}
