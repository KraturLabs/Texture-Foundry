using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FFXITextureLab.Core;

namespace FFXITextureLab;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\KraturLabs.FFXITextureLab";
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;
    private bool _handlingFatalUiError;

    protected override async void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(initiallyOwned: false, InstanceMutexName);
        try
        {
            _ownsInstanceMutex = _instanceMutex.WaitOne(TimeSpan.Zero, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            _ownsInstanceMutex = true;
        }
        if (!_ownsInstanceMutex)
        {
            FoundryMessageWindow.ShowMessage(
                null,
                "Texture Foundry is already running",
                "Texture Foundry is already open. Use the existing window before starting another copy.");
            Shutdown();
            return;
        }
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(Window_Loaded));
        EventManager.RegisterClassHandler(
            typeof(FrameworkElement),
            ToolTipService.ToolTipOpeningEvent,
            new ToolTipEventHandler(SuppressToolTip));
        base.OnStartup(e);
        try
        {
            var session = await ApplicationSessionState.CreateAsync();
            if (Dispatcher.HasShutdownStarted) return;
            var window = new LibraryWindow(session);
            MainWindow = window;
            window.Show();
        }
        catch (Exception error)
        {
            var logPath = WriteCrashLog(error);
            FoundryMessageWindow.ShowMessage(
                null,
                "Texture Foundry could not start",
                "Texture Foundry could not initialize its session.\n\n" +
                $"Check for diagnostic details here: {logPath}",
                FoundryMessageKind.Error);
            Shutdown(-1);
        }
    }

    private static void SuppressToolTip(object sender, ToolTipEventArgs e) => e.Handled = true;

    private static void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window)
        {
            NativeWindowTheme.Apply(window);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= App_DispatcherUnhandledException;
        if (_ownsInstanceMutex)
        {
            _instanceMutex?.ReleaseMutex();
        }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void App_DispatcherUnhandledException(
        object sender,
        DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (_handlingFatalUiError)
        {
            return;
        }
        _handlingFatalUiError = true;
        var logPath = WriteCrashLog(e.Exception);
        if (Dispatcher.HasShutdownStarted || (MainWindow is not null && !MainWindow.IsVisible))
        {
            return;
        }
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                FoundryMessageWindow.ShowMessage(
                    MainWindow,
                    "Texture Foundry needs to close",
                    "Texture Foundry encountered an unexpected problem and needs to close.\n\n" +
                    $"Check for diagnostic details here: {logPath}",
                    FoundryMessageKind.Error);
            }
            finally
            {
                Shutdown(-1);
            }
        }, DispatcherPriority.Send);
    }

    private static string WriteCrashLog(Exception error)
    {
        try
        {
            string logRoot;
            try
            {
                logRoot = Path.Combine(ProjectLocator.FindProjectRoot(), "work", "app-logs");
            }
            catch
            {
                logRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "FFXI Texture Foundry",
                    "logs");
            }
            Directory.CreateDirectory(logRoot);
            var path = Path.Combine(
                logRoot,
                $"crash-{DateTimeOffset.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.log");
            File.WriteAllText(path,
                $"Recorded: {DateTimeOffset.Now:O}{Environment.NewLine}" +
                $"Application: FFXI Texture Foundry{Environment.NewLine}{Environment.NewLine}{error}");
            return path;
        }
        catch
        {
            return "Windows Application log (local crash-log write also failed)";
        }
    }
}
