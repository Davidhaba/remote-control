using System.Drawing;
using System.Windows.Forms;

namespace RemoteControlHost;

internal sealed class HostDashboardForm : Form
{
    private static readonly Color Canvas = Color.FromArgb(13, 19, 24);
    private static readonly Color Surface = Color.FromArgb(24, 33, 40);
    private static readonly Color Foreground = Color.FromArgb(235, 242, 245);
    private static readonly Color Muted = Color.FromArgb(158, 174, 182);
    private static readonly Color Accent = Color.FromArgb(99, 211, 177);
    private static readonly Color AccentText = Color.FromArgb(12, 31, 29);
    private readonly Label connectionIndicator = new();
    private readonly Label connectionStatus = new();
    private readonly Label relayIdentifier = new();
    private readonly Button copyRelayIdentifier = new();
    private readonly Label fullControlIndicator = new();
    private readonly Label fullControlText = new();
    private readonly Button fullControlSetup = new();
    private readonly Button fullControlRemove = new();
    private FullControlStatus? fullControlStatus;
    private bool fullControlBusy;

    internal HostDashboardForm(
        HostOptions options,
        Action openInvitations,
        Action openLogs,
        Action exitHost,
        Action? setupFullControl = null,
        Action? removeFullControl = null)
    {
        Text = "Remote Control Host";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(720, 600);
        ClientSize = new Size(840, 700);
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Canvas;
        ForeColor = Foreground;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(28),
            ColumnCount = 1,
            RowCount = 6,
            BackColor = Canvas,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(root);

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Canvas,
            Margin = new Padding(0, 0, 0, 20),
        };
        header.Controls.Add(new Label
        {
            Text = "Remote Control",
            AutoSize = true,
            Font = new Font(Font.FontFamily, 22, FontStyle.Bold),
            ForeColor = Foreground,
            Margin = new Padding(0, 0, 0, 4),
        }, 0, 0);
        header.Controls.Add(new Label
        {
            Text = "Your computer is ready to receive a private invitation.",
            AutoSize = true,
            ForeColor = Muted,
            Margin = new Padding(0),
        }, 0, 1);
        root.Controls.Add(header, 0, 0);

        var statusPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 62,
            BackColor = Surface,
            Padding = new Padding(14, 8, 14, 8),
            Margin = new Padding(0, 0, 0, 16),
        };
        var statusContent = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Surface,
        };
        statusContent.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 26));
        statusContent.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        connectionIndicator.Text = "●";
        connectionIndicator.AutoSize = true;
        connectionIndicator.ForeColor = Color.FromArgb(232, 183, 91);
        connectionIndicator.Font = new Font(Font.FontFamily, 13, FontStyle.Bold);
        connectionIndicator.Anchor = AnchorStyles.Left;
        connectionStatus.Text = "Starting host…";
        connectionStatus.AutoSize = true;
        connectionStatus.ForeColor = Foreground;
        connectionStatus.Font = new Font(Font.FontFamily, 10, FontStyle.Bold);
        connectionStatus.Anchor = AnchorStyles.Left;
        statusContent.Controls.Add(connectionIndicator, 0, 0);
        statusContent.Controls.Add(connectionStatus, 1, 0);
        statusPanel.Controls.Add(statusContent);
        root.Controls.Add(statusPanel, 0, 1);

        var details = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Canvas,
            Margin = new Padding(0, 0, 0, 16),
        };
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        details.Controls.Add(CreateHostCard(options), 0, 0);
        details.Controls.Add(CreateConnectionCard(options.Password), 1, 0);
        root.Controls.Add(details, 0, 2);

        root.Controls.Add(CreateFullControlPanel(setupFullControl, removeFullControl), 0, 3);

        var actions = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Top,
            WrapContents = true,
            BackColor = Canvas,
            Margin = new Padding(0, 0, 0, 12),
        };
        actions.Controls.Add(CreateButton("Manage invitations", openInvitations, primary: true));
        actions.Controls.Add(CreateButton("Open logs", openLogs, primary: false));
        actions.Controls.Add(CreateButton("Exit host", exitHost, primary: false));
        root.Controls.Add(actions, 0, 4);

        root.Controls.Add(new Label
        {
            Text = "Keep the host running. Share the invitation and connection password separately.",
            AutoSize = true,
            ForeColor = Muted,
            Margin = new Padding(0),
        }, 0, 5);

        FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Hide();
        };
    }

    internal void SetConnectionStatus(string message, bool connected)
    {
        connectionStatus.Text = message;
        connectionIndicator.ForeColor = connected
            ? Accent
            : message.Contains("lost", StringComparison.OrdinalIgnoreCase)
                || message.Contains("stopped", StringComparison.OrdinalIgnoreCase)
                ? Color.FromArgb(242, 123, 123)
                : Color.FromArgb(232, 183, 91);
    }

    internal void SetRelayIdentifier(string? value)
    {
        relayIdentifier.Text = string.IsNullOrEmpty(value) ? "Waiting for relay…" : value;
        copyRelayIdentifier.Enabled = !string.IsNullOrEmpty(value);
    }

    internal void SetFullControlStatus(FullControlStatus status)
    {
        fullControlStatus = status;
        fullControlText.Text = status.State switch
        {
            FullControlState.NotInstalled =>
                "Full Control is not installed. Protected screens and elevated apps are unavailable.",
            _ => status.Message,
        };
        fullControlIndicator.ForeColor = status.State switch
        {
            FullControlState.Active => Accent,
            FullControlState.Connecting => Color.FromArgb(232, 183, 91),
            FullControlState.NotInstalled or FullControlState.Disabled => Color.FromArgb(232, 183, 91),
            _ => Color.FromArgb(242, 123, 123),
        };
        var installed = status.State is FullControlState.Active or FullControlState.ServiceStopped
            or FullControlState.NotAuthorized or FullControlState.UpdateRequired or FullControlState.Error;
        fullControlSetup.Text = status.State switch
        {
            FullControlState.NotInstalled => "Install Full Control",
            FullControlState.UpdateRequired => "Update Full Control",
            _ => "Repair Full Control",
        };
        fullControlSetup.Visible = status.State is not (FullControlState.Active or FullControlState.Disabled or FullControlState.Connecting);
        fullControlRemove.Visible = installed;
        UpdateFullControlButtons();
    }

    internal void SetFullControlBusy(bool busy)
    {
        fullControlBusy = busy;
        if (busy) fullControlText.Text = "Waiting for administrator approval and setup…";
        else if (fullControlStatus is not null) SetFullControlStatus(fullControlStatus);
        UpdateFullControlButtons();
    }

    private void UpdateFullControlButtons()
    {
        fullControlSetup.Enabled = !fullControlBusy;
        fullControlRemove.Enabled = !fullControlBusy;
    }

    /// <summary>Status line plus actions to install, repair or remove the full-control service.</summary>
    private Control CreateFullControlPanel(Action? setup, Action? remove)
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 4,
            RowCount = 1,
            BackColor = Surface,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 16),
            Visible = setup is not null || remove is not null,
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 26));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fullControlIndicator.Text = "●";
        fullControlIndicator.AutoSize = true;
        fullControlIndicator.ForeColor = Color.FromArgb(232, 183, 91);
        fullControlIndicator.Font = new Font(Font.FontFamily, 13, FontStyle.Bold);
        fullControlIndicator.Anchor = AnchorStyles.Left;
        fullControlText.Text = "Looking for the full-control service…";
        fullControlText.AutoSize = true;
        fullControlText.ForeColor = Foreground;
        fullControlText.Anchor = AnchorStyles.Left;
        fullControlText.MaximumSize = new Size(480, 0);
        panel.SizeChanged += (_, _) => fullControlText.MaximumSize = new Size(Math.Max(220, panel.Width - 440), 0);
        fullControlSetup.Text = "Install Full Control";
        StyleButton(fullControlSetup, primary: true);
        fullControlSetup.Anchor = AnchorStyles.Right;
        fullControlSetup.Visible = false;
        fullControlSetup.Click += (_, _) => setup?.Invoke();
        fullControlRemove.Text = "Remove";
        StyleButton(fullControlRemove, primary: false);
        fullControlRemove.Anchor = AnchorStyles.Right;
        fullControlRemove.Visible = false;
        fullControlRemove.Click += (_, _) => remove?.Invoke();
        panel.Controls.Add(fullControlIndicator, 0, 0);
        panel.Controls.Add(fullControlText, 1, 0);
        panel.Controls.Add(fullControlSetup, 2, 0);
        panel.Controls.Add(fullControlRemove, 3, 0);
        return panel;
    }

    private Control CreateHostCard(HostOptions options)
    {
        var card = CreateCard("THIS COMPUTER");
        var values = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Surface,
        };
        for (var index = 0; index < values.RowCount; index++)
            values.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        values.Controls.Add(CreateCaption("HOST ID"), 0, 0);
        values.Controls.Add(CreateValue(options.Id), 0, 1);
        values.Controls.Add(CreateCaption("RELAY SERVER"), 0, 2);
        values.Controls.Add(CreateValue(options.Relay.GetLeftPart(UriPartial.Authority)), 0, 3);
        card.Controls.Add(values);
        return card;
    }

    private Control CreateConnectionCard(string hostPassword)
    {
        var card = CreateCard("SECURE ACCESS");
        var values = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Surface,
        };
        for (var index = 0; index < values.RowCount; index++)
            values.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        values.Controls.Add(CreateCaption("TEMPORARY PC ID"), 0, 0);
        var idRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Surface,
            Margin = new Padding(0, 0, 0, 10),
        };
        idRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        idRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        idRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        relayIdentifier.Text = "Waiting for relay…";
        relayIdentifier.AutoSize = true;
        relayIdentifier.Font = new Font("Consolas", 10, FontStyle.Bold);
        relayIdentifier.ForeColor = Foreground;
        relayIdentifier.Anchor = AnchorStyles.Left;
        copyRelayIdentifier.Text = "Copy ID";
        StyleButton(copyRelayIdentifier, primary: false);
        copyRelayIdentifier.Enabled = false;
        copyRelayIdentifier.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(relayIdentifier.Text);
                HostLog.Info("Temporary PC ID copied to clipboard.");
            }
            catch (Exception ex) { HostLog.Error("Could not copy the temporary PC ID.", ex); }
        };
        idRow.Controls.Add(relayIdentifier, 0, 0);
        idRow.Controls.Add(copyRelayIdentifier, 1, 0);
        values.Controls.Add(idRow, 0, 1);

        values.Controls.Add(CreateCaption("CONNECTION PASSWORD"), 0, 2);
        var passwordPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Surface,
            Margin = new Padding(0),
        };
        passwordPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        passwordPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        passwordPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        passwordPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var password = new TextBox
        {
            Text = hostPassword,
            ReadOnly = true,
            UseSystemPasswordChar = true,
            Dock = DockStyle.Fill,
            BackColor = Canvas,
            ForeColor = Foreground,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(0, 0, 6, 0),
        };
        var togglePassword = new Button { Text = "Show" };
        StyleButton(togglePassword, primary: false);
        togglePassword.Click += (_, _) =>
        {
            password.UseSystemPasswordChar = !password.UseSystemPasswordChar;
            togglePassword.Text = password.UseSystemPasswordChar ? "Show" : "Hide";
        };
        var copyPassword = new Button { Text = "Copy" };
        StyleButton(copyPassword, primary: false);
        copyPassword.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(hostPassword);
                HostLog.Info("Host connection password copied to clipboard.");
            }
            catch (Exception ex) { HostLog.Error("Could not copy the host password.", ex); }
        };
        passwordPanel.Controls.Add(password, 0, 0);
        passwordPanel.Controls.Add(togglePassword, 1, 0);
        passwordPanel.Controls.Add(copyPassword, 2, 0);
        values.Controls.Add(passwordPanel, 0, 3);
        card.Controls.Add(values);
        return card;
    }

    private static TableLayoutPanel CreateCard(string title)
    {
        var card = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(16),
            BackColor = Surface,
            Margin = new Padding(0, 0, 10, 0),
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.Controls.Add(new Label
        {
            Text = title,
            AutoSize = true,
            ForeColor = Accent,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 14),
        }, 0, 0);
        return card;
    }

    private static Label CreateCaption(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = Muted,
        Font = new Font("Segoe UI", 8, FontStyle.Bold),
        Margin = new Padding(0, 0, 0, 4),
    };

    private static Label CreateValue(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = Foreground,
        Font = new Font("Segoe UI", 10, FontStyle.Bold),
        Margin = new Padding(0, 0, 0, 12),
    };

    private static Button CreateButton(string text, Action action, bool primary)
    {
        var button = new Button { Text = text };
        StyleButton(button, primary);
        button.Click += (_, _) => action();
        return button;
    }

    private static void StyleButton(Button button, bool primary)
    {
        button.AutoSize = true;
        button.MinimumSize = new Size(72, 34);
        button.Padding = new Padding(10, 4, 10, 4);
        button.Margin = new Padding(0, 0, 8, 0);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Color.FromArgb(58, 75, 82);
        button.BackColor = primary ? Accent : Color.FromArgb(31, 43, 50);
        button.ForeColor = primary ? AccentText : Foreground;
        if (primary) button.Font = new Font(button.Font, FontStyle.Bold);
    }
}
