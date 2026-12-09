using System.Drawing;
using System.Windows.Forms;

namespace RemoteControlHost;

internal sealed class HostDashboardForm : Form
{
    private readonly Label connectionIndicator = new();
    private readonly Label connectionStatus = new();
    private readonly Label relayIdentifier = new();
    private readonly Button copyRelayIdentifier = new();

    internal HostDashboardForm(
        HostOptions options,
        Action openInvitations,
        Action openLogs,
        Action exitHost)
    {
        Text = "Remote Control Host";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(620, 420);
        ClientSize = new Size(720, 470);
        Font = new Font("Segoe UI", 10);
        BackColor = Color.White;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(28),
            ColumnCount = 1,
            RowCount = 6,
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(root);

        root.Controls.Add(new Label
        {
            Text = "Remote Control Host",
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = Color.FromArgb(25, 45, 70),
            Margin = new Padding(0, 0, 0, 4),
        }, 0, 0);
        root.Controls.Add(new Label
        {
            Text = "Manage this computer's remote access.",
            AutoSize = true,
            ForeColor = Color.DimGray,
            Margin = new Padding(0, 0, 0, 20),
        }, 0, 1);

        var statusPanel = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Top,
            WrapContents = false,
            Padding = new Padding(12, 10, 12, 10),
            BackColor = Color.FromArgb(242, 246, 250),
            Margin = new Padding(0, 0, 0, 18),
        };
        connectionIndicator.Text = "●";
        connectionIndicator.AutoSize = true;
        connectionIndicator.ForeColor = Color.DarkGoldenrod;
        connectionStatus.Text = "Starting host…";
        connectionStatus.AutoSize = true;
        connectionStatus.Margin = new Padding(6, 2, 0, 0);
        statusPanel.Controls.Add(connectionIndicator);
        statusPanel.Controls.Add(connectionStatus);
        root.Controls.Add(statusPanel, 0, 2);

        var details = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 4,
            Padding = new Padding(0, 0, 0, 20),
        };
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddDetail(details, "Host ID", options.Id, 0);
        AddDetail(details, "Relay", options.Relay.ToString(), 1);
        details.Controls.Add(new Label
        {
            Text = "Temporary PC ID",
            AutoSize = true,
            ForeColor = Color.DimGray,
            Margin = new Padding(0, 4, 12, 12),
        }, 0, 2);
        var relayCodePanel = new FlowLayoutPanel
        {
            AutoSize = true,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 8),
        };
        relayIdentifier.Text = "Not connected";
        relayIdentifier.AutoSize = true;
        relayIdentifier.Margin = new Padding(0, 4, 8, 0);
        copyRelayIdentifier.Text = "Copy";
        copyRelayIdentifier.AutoSize = true;
        copyRelayIdentifier.Enabled = false;
        copyRelayIdentifier.FlatStyle = FlatStyle.System;
        copyRelayIdentifier.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(relayIdentifier.Text);
                HostLog.Info("Temporary PC ID copied to clipboard.");
            }
            catch (Exception ex) { HostLog.Error("Could not copy the temporary PC ID.", ex); }
        };
        relayCodePanel.Controls.Add(relayIdentifier);
        relayCodePanel.Controls.Add(copyRelayIdentifier);
        details.Controls.Add(relayCodePanel, 1, 2);
        details.Controls.Add(new Label
        {
            Text = "Connection password",
            AutoSize = true,
            ForeColor = Color.DimGray,
            Margin = new Padding(0, 4, 12, 12),
        }, 0, 3);
        var passwordPanel = new FlowLayoutPanel
        {
            AutoSize = true,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 8),
        };
        var password = new TextBox
        {
            Text = options.Password,
            ReadOnly = true,
            Width = 330,
            UseSystemPasswordChar = false,
            Margin = new Padding(0, 0, 8, 0),
        };
        var copyPassword = new Button
        {
            Text = "Copy",
            AutoSize = true,
            FlatStyle = FlatStyle.System,
        };
        copyPassword.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(options.Password);
                HostLog.Info("Connection password copied to clipboard.");
            }
            catch (Exception ex) { HostLog.Error("Could not copy the host password.", ex); }
        };
        passwordPanel.Controls.Add(password);
        passwordPanel.Controls.Add(copyPassword);
        details.Controls.Add(passwordPanel, 1, 3);
        root.Controls.Add(details, 0, 3);

        var actions = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Top,
            WrapContents = true,
            Margin = new Padding(0),
        };
        var invitations = CreateButton("Manage invitations…", openInvitations, true);
        actions.Controls.Add(invitations);
        actions.Controls.Add(CreateButton("Open logs", openLogs, false));
        actions.Controls.Add(CreateButton("Exit host", exitHost, false));
        root.Controls.Add(actions, 0, 4);

        var footer = new Label
        {
            Text = "Share the connection password separately from the invitation. Closing this window hides the host in the system tray.",
            AutoSize = true,
            ForeColor = Color.DimGray,
            Dock = DockStyle.Bottom,
            Margin = new Padding(0, 16, 0, 0),
        };
        root.Controls.Add(footer, 0, 5);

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
        connectionIndicator.ForeColor = connected ? Color.ForestGreen : Color.DarkGoldenrod;
    }

    internal void SetRelayIdentifier(string? value)
    {
        relayIdentifier.Text = string.IsNullOrEmpty(value) ? "Not connected" : value;
        copyRelayIdentifier.Enabled = !string.IsNullOrEmpty(value);
    }

    private static void AddDetail(TableLayoutPanel panel, string title, string value, int row)
    {
        panel.Controls.Add(new Label
        {
            Text = title,
            AutoSize = true,
            ForeColor = Color.DimGray,
            Margin = new Padding(0, 4, 12, 12),
        }, 0, row);
        panel.Controls.Add(new Label
        {
            Text = value,
            AutoSize = true,
            Margin = new Padding(0, 4, 0, 12),
        }, 1, row);
    }

    private static Button CreateButton(string text, Action action, bool primary)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            Padding = new Padding(8, 4, 8, 4),
            Margin = new Padding(0, 0, 8, 8),
            FlatStyle = FlatStyle.System,
        };
        if (primary) button.Font = new Font(button.Font, FontStyle.Bold);
        button.Click += (_, _) => action();
        return button;
    }
}
