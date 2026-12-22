using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;

namespace RemoteControlHost;

internal sealed class HostInvitationForm : Form
{
    private static readonly System.Drawing.Color Canvas = System.Drawing.Color.FromArgb(13, 19, 24);
    private static readonly System.Drawing.Color Surface = System.Drawing.Color.FromArgb(24, 33, 40);
    private static readonly System.Drawing.Color Foreground = System.Drawing.Color.FromArgb(235, 242, 245);
    private static readonly System.Drawing.Color Muted = System.Drawing.Color.FromArgb(158, 174, 182);
    private static readonly System.Drawing.Color Accent = System.Drawing.Color.FromArgb(99, 211, 177);
    private static readonly System.Drawing.Color AccentText = System.Drawing.Color.FromArgb(12, 31, 29);
    private readonly OpaqueServerProcess opaque;
    private readonly HostOptions options;
    private readonly HostAccessIdentity identity;
    private readonly ListView invitations = new();
    private readonly Label status = new();
    private readonly Label selectedSummary = new();
    private readonly Button createButton = new();
    private readonly Button viewButton = new();
    private readonly Button editButton = new();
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
        Size = new System.Drawing.Size(940, 650);
        Font = new System.Drawing.Font("Segoe UI", 9.5f);
        BackColor = Canvas;
        ForeColor = Foreground;
        BuildControls();
        Load += LoadAsync;
        var refreshCount = 0;
        refreshTimer.Tick += async (_, _) =>
        {
            RenderInvitationRows();
            if (++refreshCount < 5) return;
            refreshCount = 0;
            try { await RefreshInvitationRowsAsync(); }
            catch (Exception ex) { ShowError("Could not refresh invitations.", ex); }
        };
        FormClosed += (_, _) => refreshTimer.Stop();
    }

    private void BuildControls()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(22),
            ColumnCount = 1,
            RowCount = 5,
            BackColor = Canvas,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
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
            Margin = new Padding(0, 0, 0, 16),
        };
        header.Controls.Add(new Label
        {
            Text = "Invitations",
            AutoSize = true,
            Font = new Font(Font.FontFamily, 21, FontStyle.Bold),
            ForeColor = Foreground,
            Margin = new Padding(0, 0, 0, 3),
        }, 0, 0);
        header.Controls.Add(new Label
        {
            Text = "Create private access, copy a relay link, and manage active invitations.",
            AutoSize = true,
            ForeColor = Muted,
            Margin = new Padding(0),
        }, 0, 1);
        root.Controls.Add(header, 0, 0);

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            BackColor = Canvas,
            Margin = new Padding(0, 0, 0, 10),
        };
        createButton.Text = "Create invitation";
        StyleButton(createButton, primary: true);
        createButton.Click += CreateInvitation;
        actions.Controls.Add(createButton);
        actions.Controls.Add(new Label
        {
            Text = "Select an invitation to view its link or change its approval setting.",
            AutoSize = true,
            ForeColor = Muted,
            Margin = new Padding(8, 10, 0, 0),
        });
        root.Controls.Add(actions, 0, 1);

        invitations.Dock = DockStyle.Fill;
        invitations.View = View.Details;
        invitations.FullRowSelect = true;
        invitations.MultiSelect = false;
        invitations.HideSelection = false;
        invitations.BorderStyle = BorderStyle.None;
        invitations.BackColor = Surface;
        invitations.ForeColor = Foreground;
        invitations.Font = Font;
        invitations.Columns.Add("Name", 170);
        invitations.Columns.Add("Created", 130);
        invitations.Columns.Add("Expires", 130);
        invitations.Columns.Add("Access", 100);
        invitations.Columns.Add("Approval", 105);
        invitations.Columns.Add("Status", 300);
        invitations.SelectedIndexChanged += (_, _) => ShowSelectedInvitation();
        invitations.DoubleClick += (_, _) => ShowInvitationDetails();
        invitations.Resize += (_, _) => ResizeInvitationColumns();
        root.Controls.Add(invitations, 0, 2);

        var selectedActions = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 4,
            RowCount = 1,
            Padding = new Padding(12),
            BackColor = Surface,
            Margin = new Padding(0, 12, 0, 0),
        };
        selectedActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        selectedActions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        selectedActions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        selectedActions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        selectedActions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        selectedSummary.Text = "Select an invitation to view or edit it.";
        selectedSummary.AutoSize = false;
        selectedSummary.Dock = DockStyle.Fill;
        selectedSummary.AutoEllipsis = true;
        selectedSummary.ForeColor = Muted;
        selectedSummary.Margin = new Padding(0, 0, 10, 0);
        selectedActions.Controls.Add(selectedSummary, 0, 0);

        viewButton.Text = "View code & link";
        StyleButton(viewButton, primary: false);
        viewButton.Enabled = false;
        viewButton.Click += (_, _) => ShowInvitationDetails();
        editButton.Text = "Edit settings";
        StyleButton(editButton, primary: false);
        editButton.Enabled = false;
        editButton.Click += EditSelectedInvitation;
        revokeButton.Text = "Revoke";
        StyleButton(revokeButton, primary: false);
        revokeButton.Enabled = false;
        revokeButton.BackColor = Color.FromArgb(78, 36, 39);
        revokeButton.ForeColor = Color.FromArgb(255, 220, 220);
        revokeButton.Click += RevokeInvitation;
        selectedActions.Controls.Add(viewButton, 1, 0);
        selectedActions.Controls.Add(editButton, 2, 0);
        selectedActions.Controls.Add(revokeButton, 3, 0);
        root.Controls.Add(selectedActions, 0, 3);

        status.AutoSize = true;
        status.Dock = DockStyle.Fill;
        status.Padding = new Padding(10, 7, 10, 7);
        status.BackColor = Surface;
        status.ForeColor = Muted;
        status.Margin = new Padding(0, 8, 0, 0);
        status.Text = "Create an invitation to get a relay link and shareable code.";
        root.Controls.Add(status, 0, 4);
    }

    private static void AddDetailLabel(TableLayoutPanel panel, string text, int row)
    {
        panel.Controls.Add(new Label
        {
            Text = text + ":",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            ForeColor = Muted,
            Font = new Font("Segoe UI", 9, FontStyle.Bold),
            Margin = new Padding(0, 7, 10, 3),
        }, 0, row);
    }

    private static void StyleInput(Control input)
    {
        input.BackColor = Canvas;
        input.ForeColor = Foreground;
        input.Font = new Font("Segoe UI", 9.5f);
        if (input is TextBox textBox)
            textBox.BorderStyle = BorderStyle.FixedSingle;
    }

    private static void StyleButton(Button button, bool primary)
    {
        button.AutoSize = true;
        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        button.MinimumSize = new Size(108, 36);
        button.Padding = new Padding(10, 4, 10, 4);
        button.Margin = new Padding(0, 0, 8, 0);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Color.FromArgb(63, 81, 89);
        button.BackColor = primary ? Accent : Color.FromArgb(34, 46, 54);
        button.ForeColor = primary ? AccentText : Foreground;
        button.Font = new Font("Segoe UI", 9, FontStyle.Bold);
        button.Cursor = Cursors.Hand;
    }

    private void ResizeInvitationColumns()
    {
        if (invitations.Columns.Count < 6) return;
        var fixedWidth = 0;
        for (var index = 0; index < 5; index++)
            fixedWidth += invitations.Columns[index].Width;
        invitations.Columns[5].Width = Math.Max(180, invitations.ClientSize.Width - fixedWidth - 4);
    }

    private async void LoadAsync(object? sender, EventArgs e)
    {
        try
        {
            await ReloadInvitationsAsync();
            ResizeInvitationColumns();
            refreshTimer.Start();
        }
        catch (Exception ex)
        {
            ShowError("Could not load invitations.", ex);
        }
    }

    private async void CreateInvitation(object? sender, EventArgs e)
    {
        using var dialog = new InvitationCreateDialog();
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        createButton.Enabled = false;
        try
        {
            var invitation = await HostAccessStore.CreateInvitationAsync(
                opaque, dialog.InvitationName, dialog.OneTime, dialog.RequireOwnerApproval, options.Password);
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
        finally { ShowSelectedInvitation(); }
    }

    private async void EditSelectedInvitation(object? sender, EventArgs e)
    {
        if (SelectedInvitation() is not { Revoked: false } invitation) return;
        using var dialog = new InvitationEditDialog(invitation);
        if (dialog.ShowDialog(this) != DialogResult.OK
            || (dialog.RequireOwnerApproval == invitation.RequireOwnerApproval
                && string.Equals(dialog.InvitationName, invitation.Name, StringComparison.Ordinal)))
            return;

        editButton.Enabled = false;
        try
        {
            await HostAccessStore.UpdateInvitationSettingsAsync(
                opaque, invitation.Id, dialog.InvitationName, dialog.RequireOwnerApproval);
            await ReloadInvitationsAsync(invitation.Id);
            status.Text = "Invitation settings updated.";
        }
        catch (Exception ex)
        {
            ShowError("Could not update invitation settings.", ex);
            await ReloadInvitationsAsync(invitation.Id);
        }
        finally { ShowSelectedInvitation(); }
    }

    private async Task ReloadInvitationsAsync(string? selectInvitationId = null)
    {
        entries = (await HostAccessStore.GetInvitationsAsync(opaque))
            .Where(invitation => !invitation.Revoked)
            .ToArray();
        invitations.BeginUpdate();
        invitations.Items.Clear();
        foreach (var invitation in entries)
            invitations.Items.Add(CreateInvitationRow(invitation));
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

    private async Task RefreshInvitationRowsAsync()
    {
        var refreshedEntries = (await HostAccessStore.GetInvitationsAsync(opaque))
            .Where(invitation => !invitation.Revoked)
            .OrderByDescending(invitation => invitation.CreatedAtUtc)
            .ToArray();
        if (IsDisposed) return;

        var selectedInvitationId = SelectedInvitation()?.Id;
        var refreshedById = refreshedEntries.ToDictionary(invitation => invitation.Id, StringComparer.Ordinal);
        invitations.BeginUpdate();
        for (var index = invitations.Items.Count - 1; index >= 0; index--)
        {
            var item = invitations.Items[index];
            if (item.Tag is not HostInvitation current
                || !refreshedById.TryGetValue(current.Id, out var refreshed))
            {
                invitations.Items.RemoveAt(index);
                continue;
            }
            item.Tag = refreshed;
            UpdateInvitationRow(item, refreshed);
        }

        var existingIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (ListViewItem item in invitations.Items)
            if (item.Tag is HostInvitation invitation)
                existingIds.Add(invitation.Id);

        foreach (var invitation in refreshedEntries)
        {
            if (!existingIds.Add(invitation.Id)) continue;
            var index = 0;
            while (index < invitations.Items.Count
                && invitations.Items[index].Tag is HostInvitation existing
                && existing.CreatedAtUtc >= invitation.CreatedAtUtc)
                index++;
            invitations.Items.Insert(index, CreateInvitationRow(invitation));
        }

        entries = refreshedEntries;
        invitations.EndUpdate();
        if (selectedInvitationId is not null)
        {
            foreach (ListViewItem item in invitations.Items)
            {
                if (item.Tag is not HostInvitation invitation || invitation.Id != selectedInvitationId)
                    continue;
                item.Selected = true;
                item.Focused = true;
                break;
            }
        }
        ShowSelectedInvitation();
    }

    private void RenderInvitationRows()
    {
        foreach (ListViewItem item in invitations.Items)
            if (item.Tag is HostInvitation invitation)
                UpdateInvitationRow(item, invitation);
    }

    private static ListViewItem CreateInvitationRow(HostInvitation invitation)
    {
        var item = new ListViewItem(invitation.Name) { Tag = invitation };
        item.SubItems.Add(invitation.CreatedAtUtc.ToLocalTime().ToString("g"));
        item.SubItems.Add(ExpiryFor(invitation));
        item.SubItems.Add(invitation.OneTime ? "One-time" : "Reusable");
        item.SubItems.Add("");
        item.SubItems.Add("");
        UpdateInvitationRow(item, invitation);
        return item;
    }

    private static void UpdateInvitationRow(ListViewItem item, HostInvitation invitation)
    {
        item.Text = invitation.Name;
        item.SubItems[2].Text = ExpiryFor(invitation);
        item.SubItems[4].Text = invitation.RequireOwnerApproval ? "Required" : "Disabled";
        item.SubItems[5].Text = StatusFor(invitation);
    }

    private static string ExpiryFor(HostInvitation invitation)
    {
        if (invitation.AcceptedAtUtc is null)
            return invitation.ExpiresAtUtc.ToLocalTime().ToString("g");
        if (!invitation.OneTime)
            return "No expiration";
        return invitation.ReconnectUntilUtc is { } reconnectUntil && reconnectUntil > DateTimeOffset.UtcNow
            ? reconnectUntil.ToLocalTime().ToString("g")
            : "Used";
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
        if (invitation is null)
        {
            selectedSummary.Text = "Select an invitation to view or edit it.";
            viewButton.Enabled = false;
            editButton.Enabled = false;
            revokeButton.Enabled = false;
            return;
        }

        var access = invitation.OneTime ? "One-time" : "Reusable";
        var approval = invitation.RequireOwnerApproval ? "Approval required" : "Approval disabled";
        selectedSummary.Text = $"{invitation.Name} · {access} · {approval} · {StatusFor(invitation)}";
        viewButton.Enabled = true;
        editButton.Enabled = !invitation.Revoked;
        revokeButton.Enabled = !invitation.Revoked;
    }

    private void ShowInvitationDetails()
    {
        if (SelectedInvitation() is not { } invitation) return;
        var invitationCode = BuildToken(options, identity, invitation);
        var relayOrigin = options.Relay.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        var invitationLink = $"{relayOrigin}/#invite={invitationCode}";
        using var dialog = new InvitationDetailsDialog(invitationCode, invitationLink);
        dialog.ShowDialog(this);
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
            expiresAtUtc = invitation.AcceptedAtUtc is null
                ? invitation.ExpiresAtUtc
                : invitation.OneTime ? invitation.ReconnectUntilUtc : null,
            oneTime = invitation.OneTime,
            requireOwnerApproval = invitation.RequireOwnerApproval,
        });
        return Convert.ToBase64String(payload).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private void ShowError(string message, Exception exception)
    {
        HostLog.Error(message, exception);
        status.Text = message + " See the host log for details.";
        MessageBox.Show(this, status.Text, "Remote Control Host", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private static bool ValidateInvitationName(TextBox input, Form dialog)
    {
        if (!string.IsNullOrWhiteSpace(input.Text)) return true;
        MessageBox.Show(dialog, "Enter a name for this invitation.", "Invitation name",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
        input.Focus();
        return false;
    }

    private static void ConfigureDialog(Form dialog, string title, Size clientSize)
    {
        dialog.Text = title;
        dialog.StartPosition = FormStartPosition.CenterParent;
        dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
        dialog.MaximizeBox = false;
        dialog.MinimizeBox = false;
        dialog.ShowInTaskbar = false;
        dialog.ClientSize = clientSize;
        dialog.Font = new Font("Segoe UI", 9.5f);
        dialog.BackColor = Canvas;
        dialog.ForeColor = Foreground;
    }

    private static TableLayoutPanel CreateDialogRoot(int rows)
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(22),
            ColumnCount = 1,
            RowCount = rows,
            BackColor = Canvas,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var index = 0; index < rows; index++)
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        return root;
    }

    private static TableLayoutPanel CreateDialogTitle(string title, string description)
    {
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Canvas,
            Margin = new Padding(0, 0, 0, 14),
        };
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.Controls.Add(new Label
        {
            Text = title,
            AutoSize = true,
            Font = new Font("Segoe UI", 17, FontStyle.Bold),
            ForeColor = Foreground,
            Margin = new Padding(0, 0, 0, 3),
        }, 0, 0);
        header.Controls.Add(new Label
        {
            Text = description,
            AutoSize = true,
            MaximumSize = new Size(700, 0),
            ForeColor = Muted,
            Margin = new Padding(0),
        }, 0, 1);
        return header;
    }

    private sealed class InvitationCreateDialog : Form
    {
        private readonly TextBox invitationName = new();
        private readonly ComboBox accessMode = new();
        private readonly CheckBox requireApproval = new();

        internal string InvitationName => invitationName.Text.Trim();
        internal bool OneTime => accessMode.SelectedIndex == 0;
        internal bool RequireOwnerApproval => requireApproval.Checked;

        internal InvitationCreateDialog()
        {
            ConfigureDialog(this, "Create invitation", new Size(500, 410));
            var root = CreateDialogRoot(8);
            root.Controls.Add(CreateDialogTitle(
                "New invitation",
                "Name this invitation and choose its access and approval settings."), 0, 0);

            root.Controls.Add(new Label
            {
                Text = "Invitation name",
                AutoSize = true,
                ForeColor = Muted,
                Font = new Font("Segoe UI", 9, FontStyle.Bold),
                Margin = new Padding(0, 0, 0, 5),
            }, 0, 1);
            invitationName.MaxLength = 80;
            invitationName.PlaceholderText = "For example, Family PC";
            invitationName.Dock = DockStyle.Top;
            StyleInput(invitationName);
            invitationName.Margin = new Padding(0, 0, 0, 12);
            root.Controls.Add(invitationName, 0, 2);

            var modeLabel = new Label
            {
                Text = "Access type",
                AutoSize = true,
                ForeColor = Muted,
                Font = new Font("Segoe UI", 9, FontStyle.Bold),
                Margin = new Padding(0, 0, 0, 5),
            };
            root.Controls.Add(modeLabel, 0, 3);

            accessMode.DropDownStyle = ComboBoxStyle.DropDownList;
            accessMode.Items.AddRange(["One-time · 5-minute reconnect", "Reusable until revoked"]);
            accessMode.SelectedIndex = 0;
            accessMode.Dock = DockStyle.Top;
            StyleInput(accessMode);
            accessMode.Margin = new Padding(0, 0, 0, 12);
            root.Controls.Add(accessMode, 0, 4);

            requireApproval.Text = "Ask before each connection";
            requireApproval.Checked = true;
            requireApproval.AutoSize = true;
            requireApproval.ForeColor = Foreground;
            requireApproval.BackColor = Canvas;
            requireApproval.Margin = new Padding(0, 0, 0, 10);
            root.Controls.Add(requireApproval, 0, 5);

            root.Controls.Add(new Label
            {
                Text = "Unused invitations expire after 24 hours. The host password is always required.",
                AutoSize = true,
                MaximumSize = new Size(430, 0),
                ForeColor = Muted,
                Margin = new Padding(0, 0, 0, 12),
            }, 0, 6);

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = Canvas,
                Margin = new Padding(0),
            };
            var create = new Button { Text = "Create invitation" };
            StyleButton(create, primary: true);
            create.Click += (_, _) =>
            {
                if (!ValidateInvitationName(invitationName, this)) return;
                DialogResult = DialogResult.OK;
                Close();
            };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
            StyleButton(cancel, primary: false);
            buttons.Controls.Add(create);
            buttons.Controls.Add(cancel);
            root.Controls.Add(buttons, 0, 7);
            Controls.Add(root);
            AcceptButton = create;
            CancelButton = cancel;
        }
    }

    private sealed class InvitationEditDialog : Form
    {
        private readonly TextBox invitationName = new();
        private readonly CheckBox requireApproval = new();

        internal string InvitationName => invitationName.Text.Trim();
        internal bool RequireOwnerApproval => requireApproval.Checked;

        internal InvitationEditDialog(HostInvitation invitation)
        {
            ConfigureDialog(this, "Edit invitation settings", new Size(500, 400));
            var root = CreateDialogRoot(8);
            root.Controls.Add(CreateDialogTitle(
                "Invitation settings",
                "Update the invitation name and approval policy."), 0, 0);

            root.Controls.Add(new Label
            {
                Text = "Invitation name",
                AutoSize = true,
                ForeColor = Muted,
                Font = new Font("Segoe UI", 9, FontStyle.Bold),
                Margin = new Padding(0, 0, 0, 5),
            }, 0, 1);
            invitationName.Text = invitation.Name;
            invitationName.MaxLength = 80;
            invitationName.Dock = DockStyle.Top;
            StyleInput(invitationName);
            invitationName.Margin = new Padding(0, 0, 0, 12);
            root.Controls.Add(invitationName, 0, 2);

            root.Controls.Add(new Label
            {
                Text = "Access type",
                AutoSize = true,
                ForeColor = Muted,
                Font = new Font("Segoe UI", 9, FontStyle.Bold),
                Margin = new Padding(0, 0, 0, 5),
            }, 0, 3);
            root.Controls.Add(new Label
            {
                Text = invitation.OneTime ? "One-time · 5-minute reconnect" : "Reusable until revoked",
                AutoSize = true,
                ForeColor = Foreground,
                BackColor = Surface,
                Padding = new Padding(10, 8, 10, 8),
                Margin = new Padding(0, 0, 0, 5),
            }, 0, 4);
            root.Controls.Add(new Label
            {
                Text = "Access type is fixed after creation. You can change the name and approval policy below.",
                AutoSize = true,
                MaximumSize = new Size(430, 0),
                ForeColor = Muted,
                Margin = new Padding(0, 0, 0, 12),
            }, 0, 5);

            requireApproval.Text = "Ask before each connection";
            requireApproval.Checked = invitation.RequireOwnerApproval;
            requireApproval.AutoSize = true;
            requireApproval.ForeColor = Foreground;
            requireApproval.BackColor = Canvas;
            requireApproval.Margin = new Padding(0, 0, 0, 12);
            root.Controls.Add(requireApproval, 0, 6);

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = Canvas,
                Margin = new Padding(0),
            };
            var save = new Button { Text = "Save settings" };
            StyleButton(save, primary: true);
            save.Click += (_, _) =>
            {
                if (!ValidateInvitationName(invitationName, this)) return;
                DialogResult = DialogResult.OK;
                Close();
            };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
            StyleButton(cancel, primary: false);
            buttons.Controls.Add(save);
            buttons.Controls.Add(cancel);
            root.Controls.Add(buttons, 0, 7);
            Controls.Add(root);
            AcceptButton = save;
            CancelButton = cancel;
        }
    }

    private sealed class InvitationDetailsDialog : Form
    {
        private readonly Label copyStatus = new();

        internal InvitationDetailsDialog(string code, string link)
        {
            ConfigureDialog(this, "Invitation details", new Size(760, 490));
            var root = CreateDialogRoot(7);
            root.RowStyles[2] = new RowStyle(SizeType.Absolute, 72);
            root.RowStyles[4] = new RowStyle(SizeType.Absolute, 92);
            root.Controls.Add(CreateDialogTitle(
                "Share invitation",
                "The code and link are private credentials. Share them only with the intended person."), 0, 0);
            AddDetailLabel(root, "Invitation code", 1);

            var codeBox = new TextBox
            {
                Text = code,
                Multiline = true,
                ReadOnly = true,
                WordWrap = true,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 10),
            };
            StyleInput(codeBox);
            root.Controls.Add(codeBox, 0, 2);
            AddDetailLabel(root, "Relay link", 3);

            var linkBox = new TextBox
            {
                Text = link,
                Multiline = true,
                ReadOnly = true,
                WordWrap = true,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 10),
            };
            StyleInput(linkBox);
            root.Controls.Add(linkBox, 0, 4);

            copyStatus.Text = "Treat invitations as passwords and share them privately.";
            copyStatus.AutoSize = true;
            copyStatus.ForeColor = Muted;
            copyStatus.Margin = new Padding(0, 0, 0, 8);
            root.Controls.Add(copyStatus, 0, 5);

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = Canvas,
                Margin = new Padding(0),
            };
            var close = new Button { Text = "Close", DialogResult = DialogResult.Cancel };
            StyleButton(close, primary: false);
            var copyLink = new Button { Text = "Copy relay link" };
            StyleButton(copyLink, primary: true);
            copyLink.Click += (_, _) => CopyValue(link);
            var copyCode = new Button { Text = "Copy code" };
            StyleButton(copyCode, primary: false);
            copyCode.Click += (_, _) => CopyValue(code);
            buttons.Controls.Add(close);
            buttons.Controls.Add(copyLink);
            buttons.Controls.Add(copyCode);
            root.Controls.Add(buttons, 0, 6);
            Controls.Add(root);
            CancelButton = close;
        }

        private void CopyValue(string value)
        {
            try
            {
                Clipboard.SetText(value);
                copyStatus.Text = "Copied to clipboard. Share this invitation privately.";
            }
            catch (Exception ex)
            {
                HostLog.Error("Could not copy the invitation.", ex);
                copyStatus.Text = "Could not copy. See the host log for details.";
                MessageBox.Show(this, copyStatus.Text, "Remote Control Host",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
