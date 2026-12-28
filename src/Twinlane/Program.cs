using System;
using Twinlane.Util;

namespace Twinlane;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Gardien : ne charge pas l'interface, il ne fait qu'attendre.
        if (args.Length == 2 && args[0] == CrashGuard.Argument) return CrashGuard.Watch(args[1]);

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
