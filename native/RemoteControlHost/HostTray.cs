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
    private ToolStripMenuItem? relayIdentifierMenuItem;
    private ToolStripMenuItem? copyRelayIdentifierMenuItem;
    private Exception? startupError;
    private readonly OpaqueServerProcess opaque;
    private readonly HostOptions options;
    private readonly HostAccessIdentity identity;

    internal HostTray(Action stop, OpaqueServerProcess opaque, HostOptions options, HostAccessIdentity identity)
    {
        this.opaque = opaque;
        this.options = options;
        this.identity = identity;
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
            var relayIdMenuItem = new ToolStripMenuItem("Temporary PC ID: Not connected") { Enabled = false };
            var copyRelayIdMenuItem = new ToolStripMenuItem("Copy temporary PC ID") { Enabled = false };
            relayIdentifierMenuItem = relayIdMenuItem;
            copyRelayIdentifierMenuItem = copyRelayIdMenuItem;
            copyRelayIdMenuItem.Click += (_, _) =>
            {
                if (!copyRelayIdMenuItem.Enabled) return;
                try
                {
                    const string prefix = "Temporary PC ID: ";
                    var text = relayIdMenuItem.Text;
                    if (string.IsNullOrEmpty(text) || !text.StartsWith(prefix, StringComparison.Ordinal)) return;
                    Clipboard.SetText(text[prefix.Length..]);
                    HostLog.Info("Temporary PC ID copied to clipboard.");
                }
                catch (Exception ex) { HostLog.Error("Could not copy the temporary PC ID.", ex); }
            };
            menu.Items.Add(relayIdMenuItem);
            menu.Items.Add(copyRelayIdMenuItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open window", null, (_, _) => Safe(ShowDashboard));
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
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (_, _) => Safe(ExitHost));
            using var icon = new NotifyIcon {
                Icon = SystemIcons.Application, Text = "Remote Control Host", ContextMenuStrip = menu, Visible = true
            };
            dashboard = new HostDashboardForm(
                options,
                () => Safe(OpenInvitations),
                () => Safe(OpenLogs),
                () => Safe(ExitHost));
            icon.DoubleClick += (_, _) => Safe(ShowDashboard);
            if (!options.NoWindow)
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

    internal void SetRelayIdentifier(string? value)
    {
        try
        {
            if (dispatcher is { IsDisposed: false, IsHandleCreated: true })
                dispatcher.BeginInvoke((Action)(() =>
                {
                    dashboard?.SetRelayIdentifier(value);
                    if (relayIdentifierMenuItem is not null)
                        relayIdentifierMenuItem.Text = string.IsNullOrEmpty(value)
                            ? "Temporary PC ID: Not connected"
                            : $"Temporary PC ID: {value}";
                    if (copyRelayIdentifierMenuItem is not null)
                        copyRelayIdentifierMenuItem.Enabled = !string.IsNullOrEmpty(value);
                }));
        }
        catch (InvalidOperationException) { }
    }

    internal Task<ConnectionApprovalResult> ConfirmConnectionAsync(string browserName, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<ConnectionApprovalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (dispatcher is not { IsDisposed: false, IsHandleCreated: true })
            return Task.FromResult(new ConnectionApprovalResult(false, false));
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
                        ClientSize = new Size(460, 185),
                        TopMost = true,
                    };
                    var message = new Label
                    {
                        Text = $"Allow {browserName} to connect to and control this computer?",
                        AutoSize = false,
                        Location = new Point(16, 16),
                        Size = new Size(428, 44),
                    };
                    var alwaysAllow = new CheckBox
                    {
                        Text = "Always allow this invitation (don't ask again)",
                        AutoSize = true,
                        Location = new Point(16, 66),
                    };
                    var allow = new Button
                    {
                        Text = "Allow",
                        DialogResult = DialogResult.Yes,
                        Location = new Point(264, 132),
                        Size = new Size(88, 30),
                    };
                    var deny = new Button
                    {
                        Text = "Deny",
                        DialogResult = DialogResult.No,
                        Location = new Point(360, 132),
                        Size = new Size(88, 30),
                    };
                    dialog.Controls.AddRange([message, alwaysAllow, allow, deny]);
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
                    completion.TrySetResult(new ConnectionApprovalResult(approved, approved && alwaysAllow.Checked));
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }));
        }
        catch (InvalidOperationException)
        {
            return Task.FromResult(new ConnectionApprovalResult(false, false));
        }

        return completion.Task.WaitAsync(cancellationToken);
    }

    internal sealed record ConnectionApprovalResult(bool Approved, bool AlwaysAllow);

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
