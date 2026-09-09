using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace RemoteControlHost;

internal sealed class HostTray : IDisposable
{
    private readonly Thread thread;
    private readonly ManualResetEventSlim ready = new();
    private Control? dispatcher;
    private ApplicationContext? context;
    private Exception? startupError;

    internal HostTray(HostConsole console, Action stop)
    {
        thread = new Thread(() => Run(console, stop)) { IsBackground = true, Name = "Remote Control tray" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        if (startupError is not null) throw new InvalidOperationException("Could not initialize the tray icon.", startupError);
    }

    private void Run(HostConsole console, Action stop)
    {
        try
        {
            using var control = new Control();
            _ = control.Handle;
            dispatcher = control;
            using var application = new ApplicationContext();
            context = application;
            using var menu = new ContextMenuStrip();
            var openConsole = menu.Items.Add("Open console", null, (_, _) => Safe(() => {
                console.Show();
                HostLog.Info($"Console opened. Logs: {HostLog.FilePath}");
            }));
            menu.Items.Add("Open logs folder", null, (_, _) => Safe(() =>
                Process.Start(new ProcessStartInfo(HostLog.DirectoryPath) { UseShellExecute = true })));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (_, _) => {
                menu.Enabled = false;
                HostLog.Info("Shutdown requested from the tray.");
                stop();
            });
            menu.Opening += (_, _) => openConsole.Enabled = !console.IsVisible;
            using var icon = new NotifyIcon {
                Icon = SystemIcons.Application, Text = "Remote Control Host", ContextMenuStrip = menu, Visible = true
            };
            icon.DoubleClick += (_, _) => Safe(console.Show);
            ready.Set();
            try { Application.Run(application); }
            finally { icon.Visible = false; }
        }
        catch (Exception ex)
        {
            startupError = ex;
            HostLog.Error("Tray error", ex);
            stop();
        }
        finally { ready.Set(); }
    }

    private static void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex) { HostLog.Error("Tray action failed", ex); }
    }

    public void Dispose()
    {
        try
        {
            if (dispatcher is { IsDisposed: false, IsHandleCreated: true })
                dispatcher.BeginInvoke((Action)(() => context?.ExitThread()));
        }
        catch (InvalidOperationException) { }
        thread.Join(TimeSpan.FromSeconds(3));
        // The thread owns the event until its finally block has completed.
        if (!thread.IsAlive) ready.Dispose();
    }
}
