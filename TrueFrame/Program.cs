using System.Runtime.CompilerServices;
using TrueFrame.Services;

namespace TrueFrame;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // --restore-all wins over every other switch.
        if (DiffCli.IsRequested(args) && !args.Contains("--restore-all", StringComparer.OrdinalIgnoreCase))
            return DiffCli.Run(args);
        bool tray = args.Contains("--tray", StringComparer.OrdinalIgnoreCase)
            && !args.Contains("--restore-all", StringComparer.OrdinalIgnoreCase)
            && !CliRunner.IsRequested(args);
        return tray ? TrayProgram.Run(args) : RunWindow();
    }

    // Kept out of Main so that the tray process does not load the WPF assemblies.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWindow()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
