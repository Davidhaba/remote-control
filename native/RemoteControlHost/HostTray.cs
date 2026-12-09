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
    private HostDashboardForm? dashboard;
    private Exception? startupError;
    private readonly OpaqueServerProcess opaque;
    private readonly HostOptions options;
    private readonly HostAccessIdentity identity;
    private readonly bool requireOwnerApproval;

    internal HostTray(Action stop, OpaqueServerProcess opaque,
        HostOptions options, HostAccessIdentity identity, bool requireOwnerApproval)
    {
        this.opaque = opaque;
        this.options = options;
        this.identity = identity;
        this.requireOwnerApproval = requireOwnerApproval;
        thread = new Thread(() => Run(stop)) { IsBackground = true, Name = "Remote Control tray" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        if (startupError is not null) throw new InvalidOperationException("Could not initialize the tray icon.", startupError);
    }

    private void Run(Action stop)
    {
        try
        {
            using var control = new Control();
            _ = control.Handle;
            dispatcher = control;
            using var application = new ApplicationContext();
            context = application;
            using var menu = new ContextMenuStrip();
            menu.Items.Add("Open host window", null, (_, _) => Safe(ShowDashboard));
            HostInvitationForm? invitationForm = null;
            void OpenInvitations()
            {
                if (invitationForm is { IsDisposed: false })
                {
                    invitationForm.Activate();
                    return;
                }
                invitationForm = new HostInvitationForm(opaque, options, identity);
                invitationForm.FormClosed += (_, _) => invitationForm = null;
                invitationForm.Show();
            }
            void OpenLogs() =>
                Process.Start(new ProcessStartInfo(HostLog.DirectoryPath) { UseShellExecute = true });
            void ExitHost()
            {
                menu.Enabled = false;
                HostLog.Info("Shutdown requested from the host window or tray.");
                stop();
            }
            menu.Items.Add("Manage invitations...", null, (_, _) => Safe(OpenInvitations));
            menu.Items.Add("Open logs folder", null, (_, _) => Safe(OpenLogs));
            var requireApproval = new ToolStripMenuItem("Require approval for every connection")
            {
                Checked = requireOwnerApproval,
                CheckOnClick = true,
            };
            var revertingApproval = false;
            requireApproval.CheckedChanged += async (_, _) =>
            {
                if (revertingApproval) return;
                try
                {
                    await HostAccessStore.SetRequireOwnerApprovalAsync(opaque, requireApproval.Checked);
                    dashboard?.SetApprovalRequired(requireApproval.Checked);
                }
                catch (Exception ex)
                {
                    revertingApproval = true;
                    requireApproval.Checked = !requireApproval.Checked;
                    revertingApproval = false;
                    dashboard?.SetApprovalRequired(requireApproval.Checked);
                    HostLog.Error("Could not save the connection approval setting.", ex);
                }
            };
            menu.Items.Add(requireApproval);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (_, _) => Safe(ExitHost));
            using var icon = new NotifyIcon {
                Icon = SystemIcons.Application, Text = "Remote Control Host", ContextMenuStrip = menu, Visible = true
            };
            dashboard = new HostDashboardForm(
                options, requireOwnerApproval,
                () => Safe(OpenInvitations),
                () => Safe(OpenLogs),
                () => Safe(ExitHost));
            icon.DoubleClick += (_, _) => Safe(ShowDashboard);
            dashboard.Show();
            ready.Set();
            try { Application.Run(application); }
            finally
            {
                icon.Visible = false;
                dashboard?.Dispose();
                dashboard = null;
            }
        }
        catch (Exception ex)
        {
            startupError = ex;
            HostLog.Error("Tray error", ex);
            stop();
        }
        finally { ready.Set(); }
    }

    private void ShowDashboard()
    {
        if (dashboard is not { IsDisposed: false }) return;
        if (!dashboard.Visible) dashboard.Show();
        if (dashboard.WindowState == FormWindowState.Minimized)
            dashboard.WindowState = FormWindowState.Normal;
        dashboard.Activate();
    }

    internal void SetConnectionStatus(string message, bool connected)
    {
        try
        {
            if (dispatcher is { IsDisposed: false, IsHandleCreated: true })
                dispatcher.BeginInvoke((Action)(() => dashboard?.SetConnectionStatus(message, connected)));
        }
        catch (InvalidOperationException) { }
    }

    internal Task<bool> ConfirmConnectionAsync(string browserName, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (dispatcher is not { IsDisposed: false, IsHandleCreated: true })
            return Task.FromResult(false);
        try
        {
            dispatcher.BeginInvoke((Action)(() =>
            {
                try
                {
                    using var dialog = new Form
                    {
                        Text = "Remote Control connection request",
                        StartPosition = FormStartPosition.CenterScreen,
                        FormBorderStyle = FormBorderStyle.FixedDialog,
                        MinimizeBox = false,
                        MaximizeBox = false,
                        ShowInTaskbar = true,
                        ClientSize = new Size(440, 145),
                        TopMost = true,
                    };
                    var message = new Label
                    {
                        Text = $"Allow {browserName} to connect to and control this computer?",
                        AutoSize = false,
                        Location = new Point(16, 16),
                        Size = new Size(408, 48),
                    };
                    var allow = new Button
                    {
                        Text = "Allow",
                        DialogResult = DialogResult.Yes,
                        Location = new Point(240, 92),
                        Size = new Size(88, 30),
                    };
                    var deny = new Button
                    {
                        Text = "Deny",
                        DialogResult = DialogResult.No,
                        Location = new Point(336, 92),
                        Size = new Size(88, 30),
                    };
                    dialog.Controls.AddRange([message, allow, deny]);
                    dialog.AcceptButton = allow;
                    dialog.CancelButton = deny;
                    using var timeout = new System.Windows.Forms.Timer { Interval = 30_000 };
                    timeout.Tick += (_, _) =>
                    {
                        timeout.Stop();
                        dialog.DialogResult = DialogResult.No;
                        dialog.Close();
                    };
                    timeout.Start();
                    var approved = dialog.ShowDialog() == DialogResult.Yes;
                    dashboard?.SetConnectionStatus("Connected to relay; waiting for an invitation.", connected: true);
                    completion.TrySetResult(approved);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }));
        }
        catch (InvalidOperationException)
        {
            return Task.FromResult(false);
        }
        return completion.Task.WaitAsync(cancellationToken);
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
