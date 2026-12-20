using System.Globalization;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Host.Presentation;
using K = PaperlessAgent.Host.Presentation.Strings.Keys;

namespace PaperlessAgent.Tray;

/// <summary>
/// Manage shared folders and the upload target (#10). Adding or removing a folder only changes
/// what paperless may read; nothing on disk is changed.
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
    private readonly Label _upload = new() { AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private readonly Button _chooseUpload = new() { AutoSize = true };
    private readonly Button _clearUpload = new() { AutoSize = true };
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
        _list.Columns.Add(Strings.Get(K.FoldersColumnFiles), 80, HorizontalAlignment.Right);
        _list.ClientSizeChanged += (_, _) => FitColumns();
        Load += (_, _) => FitColumns();
        _list.SelectedIndexChanged += (_, _) => _remove.Enabled = _rename.Enabled = _list.SelectedItems.Count == 1;
        _list.AfterLabelEdit += async (_, e) => await RenameAsync(e);

        _add.Text = Strings.Get(K.FoldersAdd);
        _remove.Text = Strings.Get(K.FoldersRemove);
        _rename.Text = Strings.Get(K.FoldersRename);
        _chooseUpload.Text = Strings.Get(K.FoldersChoose);
        _clearUpload.Text = Strings.Get(K.FoldersClear);
        _close.Text = Strings.Get(K.Close);
        _add.Click += async (_, _) => await AddAsync();
        _remove.Click += async (_, _) => await RemoveAsync();
        _rename.Click += (_, _) => _list.SelectedItems.Cast<ListViewItem>().FirstOrDefault()?.BeginEdit();
        _chooseUpload.Click += async (_, _) => await ChooseUploadAsync();
        _clearUpload.Click += async (_, _) => await _control.SetUploadTargetAsync(null);
        _close.Click += (_, _) => Close();
        CancelButton = _close;

        var intro = new Label { Text = Strings.Get(K.FoldersIntro), AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(0, 0, 0, 8) };
        var listButtons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Right, AutoSize = true };
        listButtons.Controls.AddRange([_add, _remove, _rename]);

        var uploadPanel = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 3, Padding = new Padding(0, 8, 0, 0) };
        uploadPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        uploadPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        uploadPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var uploadLabel = new Label { Text = Strings.Get(K.FoldersUploadTarget), AutoSize = true };
        uploadPanel.Controls.Add(uploadLabel);
        uploadPanel.SetColumnSpan(uploadLabel, 3);
        uploadPanel.Controls.Add(_upload);
        uploadPanel.Controls.Add(_chooseUpload);
        uploadPanel.Controls.Add(_clearUpload);

        var bottom = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, AutoSize = true };
        bottom.Controls.Add(_close);

        Controls.Add(_list);
        Controls.Add(listButtons);
        Controls.Add(intro);
        Controls.Add(uploadPanel);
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
            item.SubItems.Add(TrayPresenter.ShareStateText(share));
            item.SubItems.Add(share.Files.ToString("N0", CultureInfo.CurrentCulture));
            item.Selected = share.ShareId == selected;
            _list.Items.Add(item);
        }

        _list.EndUpdate();
        _upload.Text = snapshot.UploadTarget ?? Strings.Get(K.FoldersUploadNone);
        _clearUpload.Enabled = snapshot.UploadTarget is not null;
    }

    private List<ShareSettings> CurrentShares() =>
        _status.GetStatus().Shares.Select(s => new ShareSettings { ShareId = s.ShareId, Name = s.Name, Path = s.Path }).ToList();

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

    private async Task ChooseUploadAsync()
    {
        using var picker = new FolderBrowserDialog { Description = Strings.Get(K.FoldersPickUploadDescription), UseDescriptionForTitle = true, ShowNewFolderButton = true };
        if (picker.ShowDialog(this) == DialogResult.OK)
        {
            await _control.SetUploadTargetAsync(picker.SelectedPath);
        }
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
        if (width <= 0 || _list.Columns.Count != 4)
        {
            return;
        }

        var files = _list.Columns[3].Width;
        var rest = Math.Max(0, width - files - 1);
        _list.Columns[0].Width = rest * 22 / 100;
        _list.Columns[1].Width = rest * 46 / 100;
        _list.Columns[2].Width = rest - _list.Columns[0].Width - _list.Columns[1].Width;
    }
}
