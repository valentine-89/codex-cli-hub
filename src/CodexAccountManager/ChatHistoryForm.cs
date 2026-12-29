using CodexAccountManager.Core;

namespace CodexAccountManager;

public sealed class ChatHistoryForm : Form
{
    private readonly ChatHistoryService service;
    private readonly HistoryChat? parent;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TextBox search = new() { Dock = DockStyle.Fill, PlaceholderText = "Search chat title, project, folder or ID…" };
    private readonly ComboBox scope = Choice("Active chats", "Archived chats");
    private readonly ComboBox age = Choice("Any age", "Older than 7 days", "Older than 30 days", "Older than 90 days");
    private readonly ComboBox sort = Choice("Largest first", "Oldest first", "Newest first");
    private readonly ListView list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, MultiSelect = false,
        FullRowSelect = true, HideSelection = false, ShowItemToolTips = true, BorderStyle = BorderStyle.FixedSingle,
        HeaderStyle = ColumnHeaderStyle.Nonclickable, ForeColor = Theme.Ink, BackColor = Color.White
    };
    private readonly Label counts = Theme.Label("", true);
    private readonly Label detail = Theme.Label("");
    private readonly Label status = Theme.Label("");
    private readonly Button reload = Theme.Button("Refresh", width: 90);
    private readonly Button repair = Theme.Button("Repair paths…", width: 122);
    private readonly Button select = Theme.Button("Check visible", width: 144);
    private readonly Button attached = Theme.Button("Attached chats", width: 148);
    private readonly Button move = Theme.Button("Archive", true, 108);
    private readonly Button delete = Theme.Button("Delete forever…", width: 145);
    private readonly Button close = Theme.Button("Close", width: 86);
    private IReadOnlyList<HistoryChat> rows = [];
    private bool busy, mutating, filling, stale, archived, disposed;
    public bool Changed { get; private set; }
    public Task Ready { get; private set; } = Task.CompletedTask;

    public ChatHistoryForm(ChatHistoryService service, HistoryChat? parent = null)
    {
        this.service = service;
        this.parent = parent;
        Theme.SetupDialog(this, parent is null ? "Chat history · All accounts" : "Attached chats · " + parent.Session.Title,
            new Size(1040, 600));
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimumSize = Theme.Scale(new Size(870, 435));
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(Theme.Scale(16)), RowCount = 6, ColumnCount = 1 };
        foreach (var height in new[] { 40, 34, 0, 30, 32, 40 })
            layout.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, Theme.Scale(height)));
        var bar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, Margin = Padding.Empty };
        foreach (var width in new[] { 155, 0, 173, 142, 98 })
            bar.ColumnStyles.Add(width == 0 ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.Absolute, Theme.Scale(width)));
        bar.Controls.Add(scope, 0, 0); bar.Controls.Add(search, 1, 0); bar.Controls.Add(age, 2, 0);
        bar.Controls.Add(sort, 3, 0); bar.Controls.Add(reload, 4, 0);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, FlowDirection = FlowDirection.RightToLeft };
        delete.ForeColor = Color.Firebrick;
        delete.FlatAppearance.BorderColor = Color.MistyRose;
        actions.Controls.AddRange([close, delete, move, attached, select, repair]);
        repair.Visible = parent is null;
        layout.Controls.Add(bar, 0, 0); layout.Controls.Add(counts, 0, 1); layout.Controls.Add(list, 0, 2);
        layout.Controls.Add(detail, 0, 3); layout.Controls.Add(status, 0, 4); layout.Controls.Add(actions, 0, 5);
        Controls.Add(layout);
        list.Columns.Add("Chat", Theme.Scale(280));
        list.Columns.Add("Project", Theme.Scale(165));
        list.Columns.Add("Updated", Theme.Scale(148));
        list.Columns.Add("Size", Theme.Scale(102), HorizontalAlignment.Right);
        list.Columns.Add("Related chats", Theme.Scale(168));
        list.Columns.Add("Status", Theme.Scale(96));
        list.Resize += (_, _) => list.Columns[0].Width = Math.Max(Theme.Scale(175),
            list.ClientSize.Width - list.Columns.Cast<ColumnHeader>().Skip(1).Sum(c => c.Width) - SystemInformation.VerticalScrollBarWidth);
        list.ItemCheck += (_, e) =>
        {
            if (e.NewValue == CheckState.Checked && (busy || stale || Row(list.Items[e.Index]).Blocked is not null))
                e.NewValue = CheckState.Unchecked;
        };
        list.ItemChecked += (_, _) => UpdateActions();
        list.SelectedIndexChanged += (_, _) => UpdateActions();
        select.Click += (_, _) =>
        {
            var check = list.CheckedItems.Count == 0;
            filling = true;
            foreach (ListViewItem item in list.Items)
                item.Checked = check && Row(item).Allows(archived ? ChatAction.Delete : ChatAction.Archive);
            filling = false;
            UpdateActions();
        };
        scope.SelectedIndexChanged += (_, _) => { if (!busy) Ready = LoadRows(); };
        search.TextChanged += (_, _) => Filter();
        age.SelectedIndexChanged += (_, _) => Filter();
        sort.SelectedIndexChanged += (_, _) => Filter();
        reload.Click += (_, _) => Ready = LoadRows();
        repair.Click += (_, _) => Ready = RepairPaths();
        move.Click += (_, _) => Ready = Apply(archived ? ChatAction.Restore : ChatAction.Archive);
        delete.Click += (_, _) => Ready = Apply(ChatAction.Delete);
        attached.Click += (_, _) =>
        {
            if (FocusedChat is not { AttachedCount: > 0 } chat) return;
            using var child = new ChatHistoryForm(service, chat);
            child.ShowDialog(this);
            if (child.Changed) { Changed = true; Ready = LoadRows(focus: chat.Session.Id); }
        };
        close.Click += (_, _) => Close();
        CancelButton = close;
        FormClosing += (_, e) => { if (mutating) e.Cancel = true; else if (!disposed) lifetime.Cancel(); };
        Shown += (_, _) => Ready = LoadRows();
        UpdateActions();
    }

    private static ComboBox Choice(params string[] values)
    {
        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        combo.Items.AddRange(values); combo.SelectedIndex = 0;
        return combo;
    }

    private static HistoryChat Row(ListViewItem item) => (HistoryChat)item.Tag!;
    private HistoryChat? FocusedChat => list.SelectedItems.Count == 1 ? Row(list.SelectedItems[0]) : null;
    private HistoryChat[] Checked => list.CheckedItems.Cast<ListViewItem>().Select(Row).ToArray();
    private static string SizeText(long? bytes) => bytes switch
    {
        null => "Unknown", >= 1073741824 => $"{bytes / 1073741824d:N2} GiB", >= 1048576 => $"{bytes / 1048576d:N1} MiB",
        >= 1024 => $"{bytes / 1024d:N1} KiB", _ => $"{bytes} B"
    };

    private async Task LoadRows(string? outcome = null, string? focus = null)
    {
        if (disposed) return;
        var loadArchive = scope.SelectedIndex == 1;
        var token = lifetime.Token;
        SetBusy(true, "Reading local chat history…");
        try
        {
            var data = await Task.Run(() => service.ReadAsync(loadArchive, parent?.Session.Id, token), token);
            if (disposed) return;
            rows = data; archived = loadArchive; stale = false;
            Filter();
            if (focus is not null && list.Items.Cast<ListViewItem>().FirstOrDefault(i => Row(i).Session.Id == focus) is { } row)
            {
                row.Selected = row.Focused = true;
                row.EnsureVisible();
            }
            status.Text = outcome ?? (archived
                ? "Delete is permanent across all accounts. Review attached chats separately before deleting the parent."
                : "Archive keeps the files. To free space, review and delete chats in Archived chats.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (disposed) return;
            scope.SelectedIndex = archived ? 1 : 0;
            stale = true;
            status.Text = "Not updated. Changes disabled until Refresh succeeds. " + (ex is CodexRpcException ? ex.Message : "Check Codex and the shared store.");
        }
        finally { if (!disposed) SetBusy(false); }
    }

    private void Filter()
    {
        var days = new[] { 0, 7, 30, 90 }[age.SelectedIndex];
        DateTime? cutoff = days == 0 ? null : DateTime.UtcNow.AddDays(-days);
        var term = search.Text.Trim();
        var matches = rows.Where(c => c.Matches(term, cutoff));
        var visible = sort.SelectedIndex switch
        {
            1 => matches.OrderBy(c => c.Session.UpdatedUtc),
            2 => matches.OrderByDescending(c => c.Session.UpdatedUtc),
            _ => matches.OrderByDescending(c => c.Bytes).ThenBy(c => c.Session.UpdatedUtc)
        };
        filling = true; list.BeginUpdate();
        try
        {
            list.Items.Clear();
            foreach (var chat in visible)
            {
                var session = chat.Session;
                var related = new List<string>();
                if (chat.AgentCount > 0) related.Add(chat.AgentCount == 1 ? "1 agent" : $"{chat.AgentCount} agents");
                if (chat.AttachedCount > 0) related.Add($"{chat.AttachedCount} attached");
                var item = new ListViewItem(new[] { session.Title, chat.Project,
                    session.UpdatedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm"), SizeText(chat.Bytes),
                    string.Join(" · ", related), chat.Blocked ?? "" })
                {
                    Tag = chat, ToolTipText = $"{session.Title}\n{session.WorkingDirectory}\n{session.Id}",
                    ForeColor = chat.Blocked is null ? Theme.Ink : Theme.Muted
                };
                list.Items.Add(item);
            }
        }
        finally { list.EndUpdate(); filling = false; }
        UpdateActions();
    }

    private void SetBusy(bool value, string? text = null)
    {
        busy = value;
        scope.Enabled = search.Enabled = age.Enabled = sort.Enabled = list.Enabled = reload.Enabled = repair.Enabled = !busy;
        close.Enabled = !mutating;
        if (text is not null) status.Text = text;
        UpdateActions();
    }

    private void UpdateActions()
    {
        if (filling || disposed) return;
        var selection = Checked;
        var canAct = !busy && !stale;
        var current = FocusedChat;
        move.Text = archived ? "Restore" : "Archive";
        move.Enabled = canAct && selection.Length > 0 && selection.All(c => c.Allows(archived ? ChatAction.Restore : ChatAction.Archive));
        delete.Enabled = archived && canAct && selection.Length > 0 && selection.All(c => c.Allows(ChatAction.Delete));
        select.Text = selection.Length > 0 ? "Clear checks" : archived ? "Check deletable" : "Check visible";
        select.Enabled = canAct && list.Items.Count > 0;
        attached.Enabled = canAct && current?.AttachedCount > 0;
        counts.Text = $"{list.Items.Count} of {rows.Count} chats   ·   {SizeText(list.Items.Cast<ListViewItem>().Sum(i => Row(i).Bytes ?? 0))} shown"
            + $"      |      {selection.Length} checked   ·   {SizeText(selection.Sum(c => c.Bytes ?? 0))} in files";
        detail.Text = list.Items.Count == 0 && parent is null && search.Text.Trim().Length > 0
            ? "No matches. Check the archive and age filters, or use Repair paths to check missing chats."
            : archived && selection.Any(c => !c.Allows(ChatAction.Delete))
            ? "Deletion blocked. Select the row and open Attached chats, or check for active agents."
            : current is null ? "Sizes include indexed agent files. Changing the search, filters or order clears checks."
            : $"{current.Session.Id}   ·   {current.Session.WorkingDirectory}";
    }

    private async Task RepairPaths()
    {
        if (busy || parent is not null) return;
        SetBusy(true, "Checking shared chat files and IDs…");
        try
        {
            var preview = await Task.Run(service.AuditPaths);
            if (disposed) return;
            if (preview.Issues.Count != 0)
            {
                status.Text = "Some chat files need manual review. No paths changed.";
                return;
            }
            var targets = preview.Targets(true);
            if (targets.Length == 0)
            {
                status.Text = "No broken profile paths found.";
                return;
            }
            status.Text = $"{targets.Length} broken paths found. Close Desktop and all Codex CLI sessions before repair.";
            var ids = string.Join(Environment.NewLine, targets.Take(10).Select(t => t.ThreadId));
            if (targets.Length > 10) ids += $"\n… and {targets.Length - 10} more";
            var message = $"Reconnect {targets.Length} verified chat files in the shared store?\n\n{ids}\n\n"
                + "This checks all accounts, including chats missing from the list. Only broken profile paths will change. "
                + "Chat contents, archive state and working paths are preserved.\n\n"
                + "Close Codex Desktop and all Codex CLI sessions first. Leave Manager open.";
            if (MessageBox.Show(this, message, "Repair shared chat paths", MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            mutating = true;
            Changed = true;
            SetBusy(true, "Repairing paths and checking visibility in Codex…");
            var count = await Task.Run(() => service.RepairBrokenPathsAsync(preview));
            mutating = false;
            await LoadRows($"Reconnected {count} chat files. Review the chats before archiving.");
        }
        catch (Exception ex)
        {
            if (disposed) return;
            stale |= mutating;
            status.Text = "Repair incomplete. Refresh before retrying.";
            var reason = ex is IOException ? ex.Message : "Check the session store and Codex availability.";
            MessageBox.Show(this, reason, "Repair shared chat paths", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            mutating = false;
            if (!disposed) SetBusy(false);
        }
    }

    private async Task Apply(ChatAction action)
    {
        var selection = Checked;
        if (busy || stale || selection.Length == 0 || selection.Any(c => !c.Allows(action)) || !Confirm(action, selection)) return;
        mutating = true;
        SetBusy(true, $"Processing 0 of {selection.Length}…");
        var progress = new Progress<int>(n => { if (mutating && !disposed) status.Text = $"Processing {n} of {selection.Length}…"; });
        string result;
        try
        {
            Changed = true;
            var summary = await Task.Run(() => service.ApplyAsync(action, selection, progress));
            result = $"{action} confirmed for {summary.Confirmed} of {selection.Length} chats.";
            if (action == ChatAction.Delete) result += $" Removed {SizeText(summary.DeletedBytes)} in transcript files.";
            if (summary.Error is { } error)
                MessageBox.Show(this, result + "\n\n" + error, "Operation incomplete", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception)
        {
            result = "Operation incomplete. Check the refreshed list before retrying.";
            MessageBox.Show(this, result, "Chat history", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { mutating = false; }
        await LoadRows(result);
    }

    private bool Confirm(ChatAction action, HistoryChat[] selection)
    {
        var permanent = action == ChatAction.Delete;
        using var dialog = new Form();
        Theme.SetupDialog(dialog, permanent ? "Permanently delete chats?" : $"{action} chats?", new Size(680, 400));
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(Theme.Scale(16)) };
        foreach (var h in new[] { 36, 55, 0, 31, 36, 40 })
            layout.RowStyles.Add(h == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, Theme.Scale(h)));
        var listBox = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, IntegralHeight = false };
        foreach (var chat in selection)
            listBox.Items.Add($"{chat.Project}  ·  {chat.Session.Title}  ·  {SizeText(chat.Bytes)}  ·  {chat.Session.Id}");
        var label = Theme.Label($"Chats  {selection.Length}   ·   Agents  {selection.Sum(c => c.AgentCount)}   ·   {SizeText(selection.Sum(c => c.Bytes ?? 0))}", true);
        var warning = Theme.Label(permanent
            ? "This permanently deletes the listed chats and their agents from shared local history for all accounts. You cannot undo this. Project files are kept."
            : $"{action} affects shared history for all accounts. Codex may also move agent chats. Attached chats stay separate. Files are kept.");
        var phrase = $"DELETE {selection.Length}";
        var input = new TextBox { Dock = DockStyle.Fill, Visible = permanent };
        var ok = Theme.Button(permanent ? "Delete forever" : action.ToString(), !permanent, 142);
        ok.Enabled = !permanent; ok.DialogResult = DialogResult.OK;
        if (permanent) ok.ForeColor = Color.Firebrick;
        input.TextChanged += (_, _) => ok.Enabled = input.Text == phrase;
        var cancel = Theme.Button("Cancel"); cancel.DialogResult = DialogResult.Cancel;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.AddRange([cancel, ok]);
        layout.Controls.Add(label, 0, 0); layout.Controls.Add(warning, 0, 1); layout.Controls.Add(listBox, 0, 2);
        layout.Controls.Add(Theme.Label(permanent ? $"Type {phrase} to confirm permanent deletion." : "You can reverse this action from Chat history."), 0, 3);
        layout.Controls.Add(input, 0, 4); layout.Controls.Add(buttons, 0, 5);
        dialog.Controls.Add(layout); dialog.CancelButton = cancel;
        dialog.Shown += (_, _) => { if (permanent) input.Focus(); else cancel.Focus(); };
        return dialog.ShowDialog(this) == DialogResult.OK;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed) { disposed = true; lifetime.Cancel(); lifetime.Dispose(); }
        base.Dispose(disposing);
    }
}
