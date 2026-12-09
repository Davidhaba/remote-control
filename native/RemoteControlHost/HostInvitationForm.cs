using System.Text.Json;
using System.Windows.Forms;

namespace RemoteControlHost;

internal sealed class HostInvitationForm : Form
{
    private readonly OpaqueServerProcess opaque;
    private readonly HostOptions options;
    private readonly HostAccessIdentity identity;
    private readonly TextBox clientOrigin = new();
    private readonly Label clientOriginNotice = new();
    private readonly ComboBox accessMode = new();
    private readonly ListView invitations = new();
    private readonly TextBox code = new();
    private readonly TextBox link = new();
    private readonly Label status = new();
    private readonly Button createButton = new();
    private readonly Button copyCodeButton = new();
    private readonly Button copyLinkButton = new();
    private readonly Button revokeButton = new();
    private readonly System.Windows.Forms.Timer refreshTimer = new() { Interval = 1000 };
    private IReadOnlyList<HostInvitation> entries = [];

    internal HostInvitationForm(OpaqueServerProcess opaque, HostOptions options, HostAccessIdentity identity)
    {
        this.opaque = opaque;
        this.options = options;
        this.identity = identity;
        Text = "Manage remote access invitations";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new System.Drawing.Size(760, 560);
        Size = new System.Drawing.Size(900, 640);
        BuildControls();
        Load += LoadAsync;
        var refreshCount = 0;
        refreshTimer.Tick += async (_, _) =>
        {
            RenderInvitationRows();
            if (++refreshCount < 5) return;
            refreshCount = 0;
            try { await ReloadInvitationsAsync(); }
            catch (Exception ex) { ShowError("Could not refresh invitations.", ex); }
        };
        FormClosed += (_, _) => refreshTimer.Stop();
    }

    private void BuildControls()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16),
            ColumnCount = 1,
            RowCount = 5,
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        Controls.Add(root);

        var originPanel = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, RowCount = 2, AutoSize = true };
        originPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        originPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        originPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        originPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        originPanel.Controls.Add(new Label
        {
            Text = "Trusted client page origin:",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 8, 10, 8),
        }, 0, 0);
        clientOrigin.Dock = DockStyle.Top;
        clientOrigin.PlaceholderText = "https://client.example.com or http://127.0.0.1:5000";
        clientOrigin.TextChanged += (_, _) =>
        {
            UpdateClientOriginNotice();
            ShowSelectedInvitation();
        };
        originPanel.Controls.Add(clientOrigin, 1, 0);
        clientOriginNotice.AutoSize = true;
        clientOriginNotice.ForeColor = System.Drawing.Color.DarkGoldenrod;
        clientOriginNotice.Margin = new Padding(3, 0, 3, 6);
        clientOriginNotice.Visible = false;
        originPanel.Controls.Add(clientOriginNotice, 1, 1);
        root.Controls.Add(originPanel, 0, 0);

        var createPanel = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        accessMode.DropDownStyle = ComboBoxStyle.DropDownList;
        accessMode.Items.AddRange(["One-time (5-minute reconnect window)", "Reusable until revoked"]);
        accessMode.SelectedIndex = 0;
        accessMode.Width = 255;
        createButton.Text = "Create invitation";
        createButton.AutoSize = true;
        createButton.Click += CreateInvitation;
        createPanel.Controls.Add(accessMode);
        createPanel.Controls.Add(createButton);
        root.Controls.Add(createPanel, 0, 1);

        invitations.Dock = DockStyle.Fill;
        invitations.View = View.Details;
        invitations.FullRowSelect = true;
        invitations.MultiSelect = false;
        invitations.HideSelection = false;
        invitations.Columns.Add("Created", 150);
        invitations.Columns.Add("Accept by (UTC)", 170);
        invitations.Columns.Add("Access", 110);
        invitations.Columns.Add("Status", 300);
        invitations.SelectedIndexChanged += (_, _) => ShowSelectedInvitation();
        root.Controls.Add(invitations, 0, 2);

        status.AutoSize = true;
        status.Dock = DockStyle.Fill;
        status.Padding = new Padding(3, 6, 3, 6);
        status.Text = "Invitations expire 24 hours after creation unless revoked sooner.";
        root.Controls.Add(status, 0, 3);

        var details = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 4,
            AutoSize = false,
        };
        details.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        details.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        details.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        details.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        AddDetailLabel(details, "Invitation code", 0);
        code.Multiline = true;
        code.ReadOnly = true;
        code.Dock = DockStyle.Fill;
        code.ScrollBars = ScrollBars.Vertical;
        details.Controls.Add(code, 1, 1);
        copyCodeButton.Text = "Copy code";
        copyCodeButton.AutoSize = true;
        copyCodeButton.Click += (_, _) => CopyValue(code.Text);
        details.Controls.Add(copyCodeButton, 2, 1);
        AddDetailLabel(details, "Invitation link", 2);
        link.Multiline = true;
        link.ReadOnly = true;
        link.Dock = DockStyle.Fill;
        link.ScrollBars = ScrollBars.Vertical;
        details.Controls.Add(link, 1, 3);
        copyLinkButton.Text = "Copy link";
        copyLinkButton.AutoSize = true;
        copyLinkButton.Click += (_, _) => CopyValue(link.Text);
        details.Controls.Add(copyLinkButton, 2, 3);
        revokeButton.Text = "Revoke selected invitation";
        revokeButton.AutoSize = true;
        revokeButton.Click += RevokeInvitation;
        details.Controls.Add(revokeButton, 0, 4);
        details.RowCount = 5;
        details.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(details, 0, 4);
    }

    private static void AddDetailLabel(TableLayoutPanel panel, string text, int row)
    {
        panel.Controls.Add(new Label
        {
            Text = text + ":",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 7, 10, 3),
        }, 0, row);
    }

    private async void LoadAsync(object? sender, EventArgs e)
    {
        try
        {
            clientOrigin.Text = await HostAccessStore.GetClientOriginAsync(opaque);
            await ReloadInvitationsAsync();
            refreshTimer.Start();
        }
        catch (Exception ex)
        {
            ShowError("Could not load invitations.", ex);
        }
    }

    private async void CreateInvitation(object? sender, EventArgs e)
    {
        if (!TryGetClientOrigin(out var origin))
        {
            status.Text = IsNonLoopbackHttpOrigin(clientOrigin.Text)
                ? "HTTP is allowed only for localhost. Use HTTPS for a LAN client, or http://127.0.0.1:5000 for local testing."
                : "Enter a valid HTTPS origin, or an HTTP localhost origin, for the trusted browser client.";
            clientOrigin.Focus();
            return;
        }
        createButton.Enabled = false;
        try
        {
            await HostAccessStore.SetClientOriginAsync(opaque, origin);
            var invitation = await HostAccessStore.CreateInvitationAsync(opaque, accessMode.SelectedIndex == 0);
            await ReloadInvitationsAsync(invitation.Id);
            status.Text = "Invitation created. Share the link or complete code only with the intended person.";
        }
        catch (Exception ex)
        {
            ShowError("Could not create an invitation.", ex);
        }
        finally { createButton.Enabled = true; }
    }

    private async void RevokeInvitation(object? sender, EventArgs e)
    {
        if (SelectedInvitation() is not { } invitation) return;
        if (MessageBox.Show(this, "Cancel this invitation and prevent future connections?",
                "Revoke invitation", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        revokeButton.Enabled = false;
        try
        {
            await HostAccessStore.RevokeInvitationAsync(opaque, invitation.Id);
            await ReloadInvitationsAsync();
            status.Text = "Invitation revoked.";
        }
        catch (Exception ex)
        {
            ShowError("Could not revoke the invitation.", ex);
        }
        finally { revokeButton.Enabled = true; }
    }

    private async Task ReloadInvitationsAsync(string? selectInvitationId = null)
    {
        entries = (await HostAccessStore.GetInvitationsAsync(opaque))
            .Where(invitation => !invitation.Revoked)
            .ToArray();
        invitations.BeginUpdate();
        invitations.Items.Clear();
        foreach (var invitation in entries)
        {
            var item = new ListViewItem(invitation.CreatedAtUtc.ToLocalTime().ToString("g")) { Tag = invitation };
            item.SubItems.Add(invitation.ExpiresAtUtc.ToString("yyyy-MM-dd HH:mm:ss"));
            item.SubItems.Add(invitation.OneTime ? "One-time" : "Reusable");
            item.SubItems.Add(StatusFor(invitation));
            invitations.Items.Add(item);
        }
        invitations.EndUpdate();
        if (selectInvitationId is not null)
        {
            foreach (ListViewItem item in invitations.Items)
            {
                if (item.Tag is not HostInvitation invitation || invitation.Id != selectInvitationId)
                    continue;
                item.Selected = true;
                item.Focused = true;
                item.EnsureVisible();
                break;
            }
        }
        ShowSelectedInvitation();
    }

    private void RenderInvitationRows()
    {
        foreach (ListViewItem item in invitations.Items)
            if (item.Tag is HostInvitation invitation)
                item.SubItems[3].Text = StatusFor(invitation);
    }

    private static string StatusFor(HostInvitation invitation)
    {
        var now = DateTimeOffset.UtcNow;
        if (invitation.Revoked) return "Revoked";
        if (invitation.AcceptedAtUtc is null)
        {
            var remaining = invitation.ExpiresAtUtc - now;
            return remaining <= TimeSpan.Zero ? "Expired"
                : $"Awaiting first use · {(int)remaining.TotalHours:00}:{remaining.Minutes:00}:{remaining.Seconds:00} left";
        }
        if (!invitation.OneTime) return "Reusable access active · accepted " + invitation.AcceptedAtUtc.Value.ToLocalTime().ToString("g");
        if (invitation.ReconnectUntilUtc is { } reconnectUntil && reconnectUntil > now)
        {
            var remaining = reconnectUntil - now;
            return $"Reconnect grace · {remaining.Minutes:00}:{remaining.Seconds:00} left";
        }
        return "Used · no further reconnects";
    }

    private HostInvitation? SelectedInvitation() =>
        invitations.SelectedItems.Count == 1 ? invitations.SelectedItems[0].Tag as HostInvitation : null;

    private void ShowSelectedInvitation()
    {
        var invitation = SelectedInvitation();
        var originValid = TryGetClientOrigin(out var origin);
        code.Text = invitation is null ? "" : BuildToken(options, identity, invitation);
        link.Text = invitation is null || !originValid ? "" : $"{origin}/#invite={code.Text}";
        copyCodeButton.Enabled = invitation is not null;
        copyLinkButton.Enabled = invitation is not null && originValid;
        revokeButton.Enabled = invitation is { Revoked: false };
    }

    private void UpdateClientOriginNotice()
    {
        if (Uri.TryCreate(clientOrigin.Text.Trim(), UriKind.Absolute, out var uri)
            && uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            clientOriginNotice.Text = uri.IsLoopback
                ? "HTTP loopback is local to this PC; it is suitable for local testing."
                : "HTTP for LAN addresses is unencrypted and not allowed. Use HTTPS for this client origin.";
            clientOriginNotice.Visible = true;
            return;
        }
        clientOriginNotice.Visible = false;
    }

    internal static string BuildToken(HostOptions options, HostAccessIdentity identity, HostInvitation invitation)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            relayOrigin = options.Relay.GetLeftPart(UriPartial.Authority),
            hostId = options.Id,
            hostName = Environment.MachineName,
            invitationId = invitation.Id,
            code = invitation.Code,
            serverPublicKey = identity.ServerStaticPublicKey,
            expiresAtUtc = invitation.ExpiresAtUtc,
            oneTime = invitation.OneTime,
        });
        return Convert.ToBase64String(payload).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private bool TryGetClientOrigin(out string origin)
    {
        origin = "";
        var value = clientOrigin.Text.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http")
            || (uri.Scheme == "http" && !uri.IsLoopback)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.AbsolutePath is not ("" or "/")
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        origin = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return true;
    }

    private static bool IsNonLoopbackHttpOrigin(string value) =>
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
        && uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
        && !uri.IsLoopback;

    private void CopyValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        try
        {
            Clipboard.SetText(value);
            status.Text = "Copied to clipboard. Treat invitations as passwords and share them privately.";
        }
        catch (Exception ex)
        {
            ShowError("Could not copy the invitation.", ex);
        }
    }

    private void ShowError(string message, Exception exception)
    {
        HostLog.Error(message, exception);
        status.Text = message + " See the host log for details.";
        MessageBox.Show(this, status.Text, "Remote Control Host", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
