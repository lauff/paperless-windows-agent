using System.Globalization;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Host.Presentation;
using K = PaperlessAgent.Host.Presentation.Strings.Keys;

namespace PaperlessAgent.Tray;

/// <summary>
/// Manage shared folders and where uploads are allowed (#10, #28). Adding or removing a folder
/// only changes what Paperless may read; nothing on disk is changed. In folders that allow
/// uploads, Paperless may create new files; its rules decide which allowed folder is used.
/// </summary>
internal sealed class FoldersDialog : Form
{
    private readonly IAgentStatus _status;
    private readonly IAgentControl _control;
    private readonly IFileIdentityProvider _identity = FileIdentityProviders.ForCurrentOs();
    private readonly ListView _list = new()
    {
        View = View.Details,
        FullRowSelect = true,
        MultiSelect = false,
        LabelEdit = true,
        Dock = DockStyle.Fill,
        HideSelection = false,
    };

    private readonly Button _add = new() { AutoSize = true };
    private readonly Button _remove = new() { AutoSize = true, Enabled = false };
    private readonly Button _rename = new() { AutoSize = true, Enabled = false };
    private readonly Button _uploads = new() { AutoSize = true, Enabled = false };
    private readonly Button _close = new() { AutoSize = true, DialogResult = DialogResult.Cancel };

    public FoldersDialog(IAgentStatus status, IAgentControl control)
    {
        _status = status;
        _control = control;
        Text = Strings.Get(K.FoldersTitle);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(720, 420);
        Size = new Size(820, 480);
        Padding = new Padding(12);
        ShowInTaskbar = true;

        _list.Columns.Add(Strings.Get(K.FoldersColumnName), 160);
        _list.Columns.Add(Strings.Get(K.FoldersColumnPath), 300);
        _list.Columns.Add(Strings.Get(K.FoldersColumnState), 200);
        _list.Columns.Add(Strings.Get(K.FoldersColumnUploads), 80);
        _list.Columns.Add(Strings.Get(K.FoldersColumnFiles), 80, HorizontalAlignment.Right);
        _list.ClientSizeChanged += (_, _) => FitColumns();
        Load += (_, _) => FitColumns();
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();
        _list.AfterLabelEdit += async (_, e) => await RenameAsync(e);

        _add.Text = Strings.Get(K.FoldersAdd);
        _remove.Text = Strings.Get(K.FoldersRemove);
        _rename.Text = Strings.Get(K.FoldersRename);
        _uploads.Text = Strings.Get(K.FoldersAllowUploads);
        _close.Text = Strings.Get(K.Close);
        _add.Click += async (_, _) => await AddAsync();
        _remove.Click += async (_, _) => await RemoveAsync();
        _rename.Click += (_, _) => _list.SelectedItems.Cast<ListViewItem>().FirstOrDefault()?.BeginEdit();
        _uploads.Click += async (_, _) => await ToggleUploadsAsync();
        _close.Click += (_, _) => Close();
        CancelButton = _close;

        var intro = new Label { Text = Strings.Get(K.FoldersIntro), AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(0, 0, 0, 8) };
        // Wrap the intro to the dialog width instead of cutting it off.
        void WrapIntro() => intro.MaximumSize = new Size(Math.Max(1, ClientSize.Width - Padding.Horizontal), 0);
        ClientSizeChanged += (_, _) => WrapIntro();
        WrapIntro();
        var listButtons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Right, AutoSize = true };
        listButtons.Controls.AddRange([_add, _remove, _rename, _uploads]);

        var bottom = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, AutoSize = true };
        bottom.Controls.Add(_close);

        Controls.Add(_list);
        Controls.Add(listButtons);
        Controls.Add(intro);
        Controls.Add(bottom);
        Refresh(_status.GetStatus());
    }

    public void Refresh(AgentStatusSnapshot snapshot)
    {
        if (IsDisposed || _list.IsDisposed)
        {
            return;
        }

        var selected = _list.SelectedItems.Cast<ListViewItem>().FirstOrDefault()?.Name;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var share in snapshot.Shares)
        {
            var item = new ListViewItem(share.Name) { Name = share.ShareId, Tag = share };
            item.SubItems.Add(share.Path);
            item.SubItems.Add(TrayPresenter.ShareStateText(share, snapshot.Connection.State));
            item.SubItems.Add(Strings.Get(share.UploadsAllowed ? K.FoldersUploadsAllowed : K.FoldersUploadsNotAllowed));
            item.SubItems.Add(share.Files.ToString("N0", CultureInfo.CurrentCulture));
            item.Selected = share.ShareId == selected;
            _list.Items.Add(item);
        }

        _list.EndUpdate();
        UpdateButtons();
    }

    /// <summary>Selects a row (screenshots only).</summary>
    internal void SelectForScreenshot(string shareId)
    {
        if (_list.Items[shareId] is { } item)
        {
            item.Selected = true;
        }
    }

    private ShareStatus? Selected => _list.SelectedItems.Count == 1 ? _list.SelectedItems[0].Tag as ShareStatus : null;

    private void UpdateButtons()
    {
        var selected = Selected;
        _remove.Enabled = _rename.Enabled = _uploads.Enabled = selected is not null;
        _uploads.Text = Strings.Get(selected?.UploadsAllowed == true ? K.FoldersDenyUploads : K.FoldersAllowUploads);
    }

    private List<ShareSettings> CurrentShares() =>
        _status.GetStatus().Shares.Select(s => new ShareSettings { ShareId = s.ShareId, Name = s.Name, Path = s.Path, UploadsAllowed = s.UploadsAllowed }).ToList();

    private async Task AddAsync()
    {
        using var picker = new FolderBrowserDialog { Description = Strings.Get(K.FoldersPickDescription), UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (picker.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var shares = CurrentShares();
        var warnings = FolderWarnings.Analyze(picker.SelectedPath, shares.Select(s => s.Path), _identity);
        if (warnings.Any(w => w.Kind is FolderWarningKind.Overlap or FolderWarningKind.NotFound))
        {
            MessageBox.Show(this, string.Join(Environment.NewLine, warnings.Select(w => w.Text)), Strings.Get(K.Error), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (warnings.Count > 0
            && MessageBox.Show(this, string.Join(Environment.NewLine + Environment.NewLine, warnings.Select(w => w.Text)), Strings.Get(K.FoldersTitle), MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
        {
            return;
        }

        var name = new DirectoryInfo(picker.SelectedPath).Name;
        shares.Add(new ShareSettings { ShareId = ShareSettings.NewShareId(), Name = string.IsNullOrEmpty(name) ? picker.SelectedPath : name, Path = picker.SelectedPath });
        await ApplyAsync(shares);
    }

    private async Task RemoveAsync()
    {
        if (_list.SelectedItems.Count != 1 || _list.SelectedItems[0].Tag is not ShareStatus share)
        {
            return;
        }

        if (MessageBox.Show(this, Strings.Format(K.FoldersRemoveConfirm, share.Name), Strings.Get(K.FoldersRemove), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        await ApplyAsync(CurrentShares().Where(s => s.ShareId != share.ShareId).ToList());
    }

    private async Task RenameAsync(LabelEditEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Label) || _list.Items[e.Item].Tag is not ShareStatus share)
        {
            e.CancelEdit = true;
            return;
        }

        var shares = CurrentShares().Select(s => s.ShareId == share.ShareId ? s with { Name = e.Label.Trim() } : s).ToList();
        await ApplyAsync(shares);
    }

    private async Task ToggleUploadsAsync()
    {
        if (Selected is not { } share)
        {
            return;
        }

        var allow = !share.UploadsAllowed;
        if (allow && MessageBox.Show(this, Strings.Format(K.FoldersAllowUploadsConfirm, share.Name), Strings.Get(K.FoldersAllowUploads), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        try
        {
            await _control.SetUploadsAllowedAsync(share.ShareId, allow);
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, Strings.Get(K.Error), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        Refresh(_status.GetStatus());
    }

    private async Task ApplyAsync(List<ShareSettings> shares)
    {
        try
        {
            await _control.SetSharesAsync(shares);
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, Strings.Get(K.Error), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        Refresh(_status.GetStatus());
    }

    /// <summary>Spreads the list width over the columns so no horizontal scrollbar appears.</summary>
    private void FitColumns()
    {
        var width = _list.ClientSize.Width;
        if (width <= 0 || _list.Columns.Count != 5)
        {
            return;
        }

        var fixedWidth = _list.Columns[3].Width + _list.Columns[4].Width;
        var rest = Math.Max(0, width - fixedWidth - 1);
        _list.Columns[0].Width = rest * 20 / 100;
        _list.Columns[1].Width = rest * 38 / 100;
        _list.Columns[2].Width = rest - _list.Columns[0].Width - _list.Columns[1].Width;
    }
}
