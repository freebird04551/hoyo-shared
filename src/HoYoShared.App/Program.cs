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
                MessageBox.Show(error.Exception.Message, "Genshin Shared");
                error.Handled = true;
            };
            app.Run(new MainWindow(options.Root, options.Action, options.Game));
            return 0;
        }
        catch (Exception error)
        {
            return CommandLine.Error(error, options?.Output);
        }
    }
}
