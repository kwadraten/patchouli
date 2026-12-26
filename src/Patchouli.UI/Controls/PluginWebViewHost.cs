using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Microsoft.Win32;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.Themes;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.Controls;

public sealed class PluginWebViewHost : ContentControl
{
    public static readonly StyledProperty<PluginViewSession?> SessionProperty =
        AvaloniaProperty.Register<PluginWebViewHost, PluginViewSession?>(nameof(Session));

    private readonly List<Visual> _observedAncestors = [];
    private NativeWebView? _webView;
    private PluginViewSession? _session;
    private string? _loadedHtml;
    private bool _themeSubscribed;
    private int _documentGeneration;

    public PluginViewSession? Session
    {
        get => GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    internal Func<NativeWebView>? WebViewFactory { get; set; }

    internal Func<Uri, Task>? ExternalLauncher { get; set; }

    internal Func<bool>? RuntimeAvailabilityProbe { get; set; }

    internal bool HasLiveWebView => _webView is not null;

    public void Release()
    {
        ReleaseWebView();
        UnsubscribeSession();
        UnsubscribeTheme();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SessionProperty)
        {
            UnsubscribeSession();
            _session = change.GetNewValue<PluginViewSession?>();
            SubscribeSession();
            _loadedHtml = null;
            if (_webView is not null && _session?.Html is not null)
            {
                Navigate(_session.Html);
            }
        }
        else if (change.Property == IsVisibleProperty)
        {
            UpdateWebViewVisibility();
        }
    }

    private void ObserveAncestors()
    {
        UnobserveAncestors();
        foreach (Visual ancestor in this.GetVisualAncestors())
        {
            ancestor.PropertyChanged += OnAncestorPropertyChanged;
            _observedAncestors.Add(ancestor);
        }
    }

    private void UnobserveAncestors()
    {
        foreach (Visual ancestor in _observedAncestors)
        {
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        }

        _observedAncestors.Clear();
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty)
        {
            UpdateWebViewVisibility();
        }
    }

    private void UpdateWebViewVisibility()
    {
        if (IsEffectivelyVisible)
        {
            EnsureWebView();
        }
        else
        {
            ReleaseWebView();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SubscribeTheme();
        ObserveAncestors();
        EnsureWebView();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleaseWebView();
        UnsubscribeTheme();
        UnobserveAncestors();
        base.OnDetachedFromVisualTree(e);
    }

    private void SubscribeSession()
    {
        if (_session is not null)
        {
            _session.PropertyChanged += OnSessionPropertyChanged;
        }
    }

    private void UnsubscribeSession()
    {
        if (_session is not null)
        {
            _session.PropertyChanged -= OnSessionPropertyChanged;
            _session = null;
        }
    }

    private void SubscribeTheme()
    {
        if (!_themeSubscribed)
        {
            ThemePaletteApplier.Applied += OnThemeApplied;
            _themeSubscribed = true;
        }
    }

    private void UnsubscribeTheme()
    {
        if (_themeSubscribed)
        {
            ThemePaletteApplier.Applied -= OnThemeApplied;
            _themeSubscribed = false;
        }
    }

    private void OnThemeApplied()
    {
        PushContext();
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PluginViewSession.Html):
                if (!string.Equals(_loadedHtml, _session?.Html, StringComparison.Ordinal))
                {
                    Navigate(_session?.Html);
                }

                break;
            case nameof(PluginViewSession.PageUri):
                PushContext();
                break;
        }
    }

    private void EnsureWebView()
    {
        if (_webView is not null || _session is null || !IsEffectivelyVisible || VisualRoot is null)
        {
            return;
        }

        if (!(RuntimeAvailabilityProbe ?? DetectWebViewRuntimeAvailability)())
        {
            _session.ReportError(UiText.Get("WebView2RuntimeMissingCannotLoadPluginView"));
            return;
        }

        NativeWebView webView;
        try
        {
            webView = WebViewFactory?.Invoke() ?? new NativeWebView();
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, nameof(PluginWebViewHost), "create-webview");
            _session.ReportError(UiText.Get("PluginViewInitializationFailed"));
            return;
        }

        _webView = webView;
        webView.EnvironmentRequested += OnEnvironmentRequested;
        webView.NavigationStarted += OnNavigationStarted;
        webView.NavigationCompleted += OnNavigationCompleted;
        webView.NewWindowRequested += OnNewWindowRequested;
        webView.WebMessageReceived += OnWebMessageReceived;
        Content = webView;
        Navigate(_session.Html);
    }

    private void ReleaseWebView()
    {
        if (_webView is not { } webView)
        {
            return;
        }

        _documentGeneration++;
        _webView = null;
        _loadedHtml = null;
        webView.EnvironmentRequested -= OnEnvironmentRequested;
        webView.NavigationStarted -= OnNavigationStarted;
        webView.NavigationCompleted -= OnNavigationCompleted;
        webView.NewWindowRequested -= OnNewWindowRequested;
        webView.WebMessageReceived -= OnWebMessageReceived;
        webView.Stop();
        Content = null;
    }

    private void Navigate(string? html)
    {
        if (_webView is null)
        {
            return;
        }

        _documentGeneration++;
        _loadedHtml = html;
        if (html is null)
        {
            _webView.Navigate(PluginViewContextScript.DocumentBaseUri);
            return;
        }

        PluginViewContext context = PluginViewContextBuilder.Build(_session?.PageUri);
        _webView.NavigateToString(
            PluginViewContextScript.PrepareHtml(html, context),
            PluginViewContextScript.DocumentBaseUri);
    }

    private void PushContext()
    {
        if (_webView is null)
        {
            return;
        }

        PluginViewContext context = PluginViewContextBuilder.Build(_session?.PageUri);
        _webView.InvokeScript(PluginViewContextScript.BuildPushScript(context))
            .Observe(nameof(PluginWebViewHost), "push-context");
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        e.EnableDevTools = false;
        if (e is WindowsWebView2EnvironmentRequestedEventArgs webView2)
        {
            webView2.UserDataFolder = ResolveWebViewUserDataFolder();
        }
    }

    private static string ResolveWebViewUserDataFolder()
    {
        try
        {
            return Path.Combine(new PlatformAppPaths().Resolve().DataDirectory, "webview2");
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, nameof(PluginWebViewHost), "webview-udf");
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Patchouli", "webview2");
        }
    }

    private static bool DetectWebViewRuntimeAvailability()
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        const string client = @"Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        return HasClientVersion(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\" + client)
               || HasClientVersion(Registry.LocalMachine, @"SOFTWARE\" + client)
               || HasClientVersion(Registry.CurrentUser, @"SOFTWARE\" + client);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool HasClientVersion(RegistryKey hive, string subKey)
    {
        try
        {
            using RegistryKey? key = hive.OpenSubKey(subKey);
            return key?.GetValue("pv") is string version && version.Length > 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or System.Security.SecurityException)
        {
            return false;
        }
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        Uri? request = e.Request;
        if (request is null)
        {
            e.Cancel = true;
            return;
        }

        if (request.Scheme is "about" or "data")
        {
            return;
        }

        e.Cancel = true;
        if (request.Scheme is "http" or "https")
        {
            OpenExternal(request);
        }
    }

    private void OnNewWindowRequested(object? sender, WebViewNewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.Request is { Scheme: "http" or "https" } target)
        {
            OpenExternal(target);
        }
    }

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (e.IsSuccess)
        {
            PushContext();
        }
    }

    private void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        if (PluginViewContextScript.IsContextRequestMessage(e.Body))
        {
            PushContext();
            return;
        }

        if (_webView is { } webView && _session is { } session && e.Body is { } body)
        {
            DispatchPluginRequestAsync(body, webView, session, _documentGeneration)
                .Observe(nameof(PluginWebViewHost), "plugin-request");
        }
    }

    private async Task DispatchPluginRequestAsync(
        string body,
        NativeWebView webView,
        PluginViewSession session,
        int generation)
    {
        string? reply = await session.HandleRequestAsync(body).ConfigureAwait(true);
        if (reply is null ||
            !ReferenceEquals(webView, _webView) ||
            !ReferenceEquals(session, _session) ||
            generation != _documentGeneration)
        {
            return;
        }

        await webView.InvokeScript(PluginViewContextScript.BuildResponseDispatchScript(reply))
            .ConfigureAwait(true);
    }

    private void OpenExternal(Uri uri)
    {
        try
        {
            if (ExternalLauncher is { } launcher)
            {
                launcher(uri).Observe(nameof(PluginWebViewHost), "external-launch");
                return;
            }

            ILauncher? platformLauncher = TopLevel.GetTopLevel(this)?.Launcher;
            if (platformLauncher is not null)
            {
                platformLauncher.LaunchUriAsync(uri).Observe(nameof(PluginWebViewHost), "external-launch");
            }
            else
            {
                using Process? browser =
                    Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, nameof(PluginWebViewHost), "external-launch");
        }
    }
}
