using System;
using System.Linq;

namespace XingDu.App;

using XingDu.Service;

/// <summary>
/// Custom unified entry point for <c>XingDu.exe</c> supporting:
/// <list type="bullet">
///   <item><description><c>--service</c>: Session 0 Windows Service supervisor (<c>XingDuService</c>, <c>LocalSystem</c>).</description></item>
///   <item><description><c>--service-host</c>: Session 1 headless <c>SYSTEM</c> Host worker with <c>Winlogon</c>/UAC desktop access.</description></item>
///   <item><description><c>--install-service</c> / <c>--uninstall-service</c> / <c>--start-service</c> / <c>--stop-service</c>: SCM management CLI.</description></item>
///   <item><description>Default (no service flags): Standard interactive WPF GUI application.</description></item>
/// </list>
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (HasFlag(args, "--service"))
            return XingDuWindowsService.RunServiceDispatcher();

        if (HasFlag(args, "--service-host"))
            return ServiceHostWorker.Run(args);

        if (HasFlag(args, "--install-service"))
            return WindowsServiceManager.RunCliInstall(args);

        if (HasFlag(args, "--uninstall-service"))
            return WindowsServiceManager.RunCliUninstall();

        if (HasFlag(args, "--stop-service"))
            return WindowsServiceManager.RunCliStop();

        if (HasFlag(args, "--start-service"))
            return WindowsServiceManager.RunCliStart();

        var app = new XingDuApplication();
        app.InitializeComponent();
        return app.Run();
    }

    private static bool HasFlag(string[] args, string flag)
        => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
}
