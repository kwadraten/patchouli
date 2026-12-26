using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;
using Patchouli.Core.Diagnostics;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.Services;

namespace Patchouli.UI;

internal static class Program
{
    internal const int RestartExitCode = 75;

    [STAThread]
    public static int Main(string[] args)
    {
        bool restartViaLauncher = OperatingSystem.IsLinux() && args is ["--restart-via-launcher", ..];
        if (restartViaLauncher)
        {
            args = args[1..];
        }

        if (!args.Contains("--open-uri", StringComparer.Ordinal) &&
            args.Contains("--headless", StringComparer.Ordinal))
        {
            try
            {
                return RunHeadless(args);
            }
            catch (ArgumentException exception)
            {
                Console.Error.WriteLine($"Patchouli headless host: {exception.Message}");
                return 2;
            }
        }

        UnexpectedExceptions.Configure(new PlatformAppPaths());
        UnexpectedExceptionReporter.Configure((exception, boundary, operation) =>
            UnexpectedExceptions.Sink.Report(exception, boundary, operation));
        IUnexpectedExceptionSink sink = UnexpectedExceptions.Sink;
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
        {
            if (eventArgs.ExceptionObject is Exception exception)
            {
                sink.Report(exception, "app-domain", "unhandled-exception");
            }
        };
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            sink.Report(eventArgs.Exception, "task-scheduler", "unobserved-task");
            eventArgs.SetObserved();
        };
        Dispatcher.UIThread.UnhandledException += (_, eventArgs) =>
        {
            sink.Report(eventArgs.Exception, "avalonia-dispatcher", "unhandled-callback");
            eventArgs.Handled = false;
        };

        string? startupUri;
        try
        {
            startupUri = DesktopUriActivation.FromArguments(args);
        }
        catch (ArgumentException exception)
        {
            sink.Report(exception, "protocol-activation", "parse-startup-uri");
            return 2;
        }

        DesktopInstanceCoordinator coordinator;
        try
        {
            coordinator = new DesktopInstanceCoordinator();
        }
        catch (Exception exception)
        {
            sink.Report(exception, "instance-election", "mutex-initialization");
            return 1;
        }

        if (!coordinator.IsPrimary)
        {
            try
            {
                bool notified = (startupUri is null
                    ? coordinator.NotifyPrimaryAsync()
                    : coordinator.NotifyPrimaryUriAsync(startupUri)).GetAwaiter().GetResult();
                if (notified)
                {
                    return 0;
                }

                sink.Report(
                    new InvalidOperationException("Failed to activate primary UI instance within retry timeout."),
                    "instance-election",
                    "notify-primary");
                return 1;
            }
            catch (Exception exception)
            {
                sink.Report(exception, "instance-election", "notify-primary");
                return 1;
            }
            finally
            {
                coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }

        try
        {
            coordinator.StartListener();
        }
        catch (Exception exception)
        {
            sink.Report(exception, "instance-election", "start-listener");
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return 1;
        }

        int exitCode;
        try
        {
            exitCode = BuildAvaloniaApp(coordinator, startupUri).StartWithClassicDesktopLifetime(args);
        }
        catch (Exception exception)
        {
            sink.Report(exception, "process-main", "desktop-lifetime");
            return 1;
        }
        finally
        {
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        if (exitCode != RestartExitCode || restartViaLauncher)
        {
            return exitCode;
        }

        try
        {
            string executable = Environment.ProcessPath ??
                                throw new InvalidOperationException("Missing executable path.");
            using Process process = Process.Start(CreateRestartCommand(executable))
                                    ?? throw new InvalidOperationException("Could not restart Patchouli.");
            return 0;
        }
        catch (Exception exception)
        {
            sink.Report(exception, "process-main", "restart");
            return 1;
        }
    }

    internal static ProcessStartInfo CreateRestartCommand(string executable)
    {
        ProcessStartInfo command = new(executable) { UseShellExecute = false };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            command.ArgumentList.Add(typeof(Program).Assembly.Location);
        }

        return command;
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        return BuildAvaloniaApp(null);
    }

    internal static AppBuilder BuildAvaloniaApp(IDesktopInstanceCoordinator? coordinator, string? startupUri = null)
    {
        return AppBuilder.Configure(() => new App { Coordinator = coordinator, StartupUri = startupUri })
            .UsePlatformDetect()
            .LogToTrace();
    }

    private static int RunHeadless(string[] args)
    {
        string? databasePath = null;
        int? mcpPort = null;
        bool peer = false;
        int? peerPort = null;
        string? peerToken = null;
        int? ttlMinutes = null;
        bool? readOnly = null;
        bool printReady = false;
        for (int index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--db":
                    databasePath = ReadOptionValue(args, ref index);
                    break;
                case "--port":
                    mcpPort = ReadIntegerOption(args, ref index, 1, 65535);
                    break;
                case "--peer":
                    peer = true;
                    break;
                case "--peer-port":
                    peerPort = ReadIntegerOption(args, ref index, 0, 65535);
                    break;
                case "--peer-token":
                    peerToken = ReadOptionValue(args, ref index);
                    break;
                case "--peer-ttl-minutes":
                    ttlMinutes = ReadIntegerOption(args, ref index, 1, 365 * 24 * 60);
                    break;
                case "--peer-scope":
                    readOnly = ReadOptionValue(args, ref index) switch
                    {
                        "full" => false,
                        "read" => true,
                        _ => throw new ArgumentException("--peer-scope requires full or read.")
                    };
                    break;
                case "--peer-print-ready":
                    printReady = true;
                    break;
            }
        }

        return HeadlessRuntimeHost.RunAsync(databasePath, mcpPort, peer, peerPort, peerToken, ttlMinutes, readOnly,
            printReady).GetAwaiter().GetResult();
    }

    private static string ReadOptionValue(string[] args, ref int index)
    {
        if (index == args.Length - 1)
        {
            throw new ArgumentException($"{args[index]} requires a value.");
        }

        return args[++index];
    }

    private static int ReadIntegerOption(string[] args, ref int index, int minimum, int maximum)
    {
        string name = args[index];
        if (!int.TryParse(ReadOptionValue(args, ref index), out int value) || value < minimum || value > maximum)
        {
            throw new ArgumentException($"{name} requires an integer from {minimum} through {maximum}.");
        }

        return value;
    }
}
