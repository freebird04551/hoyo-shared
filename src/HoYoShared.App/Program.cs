using System.Windows;

namespace HoYoShared.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        AppOptions? options = null;
        try
        {
            options = AppOptions.Parse(args);
            if (options.IsConsole)
                return CommandLine.Run(options);

            // The event elects one UI per user/session and remembers a second launch during startup.
            using var activate = new EventWaitHandle(false, EventResetMode.AutoReset,
                "HoYoShared.MainWindow", new NamedWaitHandleOptions(), out bool first);
            if (!first)
                return activate.Set() ? 0 : 1;

            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.DispatcherUnhandledException += (_, error) =>
            {
                MessageBox.Show(UserMessages.Error(error.Exception), "HoYo Shared");
                error.Handled = true;
            };
            var window = new MainWindow(options.Root, options.Game);
            var listener = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => window.Dispatcher.InvokeAsync(() =>
            {
                if (!window.IsVisible) return;
                if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window);
                window.Activate();
            }), null, Timeout.Infinite, false);
            try { return app.Run(window); }
            finally { listener.Unregister(null); }
        }
        catch (Exception error)
        {
            if (options?.IsConsole == false || args.Length == 0)
            {
                MessageBox.Show(UserMessages.Error(error), "HoYo Shared", MessageBoxButton.OK, MessageBoxImage.Information);
                return 1;
            }
            return CommandLine.Error(error);
        }
    }
}
