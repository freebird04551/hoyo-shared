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

            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.DispatcherUnhandledException += (_, error) =>
            {
                MessageBox.Show(UserMessages.Error(error.Exception), "HoYo Shared");
                error.Handled = true;
            };
            app.Run(new MainWindow(options.Root, options.Game));
            return 0;
        }
        catch (Exception error)
        {
            if (options?.IsConsole == false || args.Length == 0)
            {
                MessageBox.Show(UserMessages.Error(error), "HoYo Shared", MessageBoxButton.OK, MessageBoxImage.Information);
                return 1;
            }
            return CommandLine.Error(error, options?.Output);
        }
    }
}
