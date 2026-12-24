using System.Drawing.Imaging;
using System.Globalization;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Pairing;
using PaperlessAgent.Host.Presentation;

namespace PaperlessAgent.Tray;

/// <summary>
/// <c>PaperlessAgent.exe --screenshots &lt;dir&gt;</c>: renders the tray icon of every state, the
/// menu per state and both dialogs with sample data to PNG files (German UI). CI runs this
/// on Windows so every PR has current screenshots for the manual test checklist.
/// </summary>
internal static class Screenshots
{
    public static int Run(string directory)
    {
        Directory.CreateDirectory(directory);
        var culture = new CultureInfo("de-DE");
        Thread.CurrentThread.CurrentUICulture = culture;
        Thread.CurrentThread.CurrentCulture = culture;
        Strings.Culture = culture;

        using var icons = new TrayIcons();
        foreach (var state in Enum.GetValues<TrayState>())
        {
            using var icon = new Icon(icons.Get(state), 64, 64);
            using var bmp = icon.ToBitmap();
            using var large = new Bitmap(bmp, new Size(64, 64));
            large.Save(Path.Combine(directory, $"icon-{state}.png"), ImageFormat.Png);
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var (name, snapshot) in Samples(now))
        {
            var view = TrayPresenter.Present(snapshot, now);
            RenderMenu(view, Path.Combine(directory, $"menu-{name}.png"), icons);
        }

        var status = new FakeStatus(Samples(now).First(s => s.Name == "Syncing").Snapshot);
        using (var folders = new FoldersDialog(status, new FakeControl()))
        {
            folders.SelectForScreenshot("s-1");
            Capture(folders, Path.Combine(directory, "dialog-folders.png"));
        }

        using (var mode = new ModeDialog("Dokumente", ShareMode.MoveRename))
        {
            Capture(mode, Path.Combine(directory, "dialog-mode.png"));
        }

        using (var pairing = new PairingDialog(new FakeControl()))
        {
            Capture(pairing, Path.Combine(directory, "dialog-pairing.png"));
        }

        return 0;
    }

    private static IEnumerable<(string Name, AgentStatusSnapshot Snapshot)> Samples(DateTimeOffset now)
    {
        var shares = new List<ShareStatus>
        {
            new("s-1", "Dokumente", @"D:\Dokumente", "enabled", ShareIndexState.Ready, 12_480, ShareMode.MoveRename),
            new("s-2", "Scans", @"\\nas\scans", "pending", ShareIndexState.Ready, 311, ShareMode.MoveRenameDelete, RecycleBin: false),
            new("s-3", "USB-Archiv", @"E:\Archiv", "enabled", ShareIndexState.Unavailable, 2_034),
        };
        AgentStatusSnapshot S(ConnectionState c, bool paused = false, bool paired = true, int pending = 0) =>
            new(new ConnectionStatus(c, now, null, c == ConnectionState.Offline ? now.AddMinutes(2) : null), paused, paired, pending, shares, new Uri("https://paperless.example.com/"), null, now.AddMinutes(-3), TrashFolder: @"\\nas\scans\Paperless-Papierkorb");

        yield return ("Connected", S(ConnectionState.Connected));
        yield return ("Syncing", S(ConnectionState.Connected, pending: 1_204));
        yield return ("Paused", S(ConnectionState.Connected, paused: true));
        yield return ("Offline", S(ConnectionState.Offline));
        yield return ("Error", S(ConnectionState.UpdateRequired));
        yield return ("PairingRequired", S(ConnectionState.PairingRequired, paired: false));
    }

    private static void RenderMenu(TrayView view, string file, TrayIcons icons)
    {
        // A static rendering of the context menu (a real ContextMenuStrip cannot be drawn off-screen).
        using var form = new Form { FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-2000, -2000), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = SystemColors.Menu };
        var strip = new ToolStrip { Dock = DockStyle.Fill, LayoutStyle = ToolStripLayoutStyle.VerticalStackWithOverflow, GripStyle = ToolStripGripStyle.Hidden, RenderMode = ToolStripRenderMode.System, AutoSize = true };
        strip.Items.Add(new ToolStripLabel(view.Tooltip.Replace("\n", " · ", StringComparison.Ordinal)) { Image = icons.Get(view.State).ToBitmap(), Font = new Font(SystemFonts.MenuFont!, FontStyle.Bold) });
        strip.Items.Add(new ToolStripSeparator());
        foreach (var text in new[] { view.StatusLine, view.DetailLine, view.FoldersLine })
        {
            strip.Items.Add(new ToolStripLabel(text) { ForeColor = SystemColors.GrayText });
        }

        strip.Items.Add(new ToolStripSeparator());
        strip.Items.Add(new ToolStripLabel(Strings.Get(view.Paused ? Strings.Keys.MenuResume : Strings.Keys.MenuPause)) { Enabled = view.CanPause });
        strip.Items.Add(new ToolStripLabel(Strings.Get(Strings.Keys.MenuOpenPaperless)));
        strip.Items.Add(new ToolStripLabel(Strings.Get(Strings.Keys.MenuManageFolders)));
        strip.Items.Add(new ToolStripSeparator());
        strip.Items.Add(new ToolStripLabel(Strings.Get(view.Paired ? Strings.Keys.MenuUnpair : Strings.Keys.MenuPair)));
        strip.Items.Add(new ToolStripLabel("✓ " + Strings.Get(Strings.Keys.MenuAutostart)));
        strip.Items.Add(new ToolStripLabel(Strings.Get(Strings.Keys.MenuOpenLogFolder)));
        strip.Items.Add(new ToolStripLabel(Strings.Get(Strings.Keys.MenuExportDiagnostics)));
        strip.Items.Add(new ToolStripSeparator());
        strip.Items.Add(new ToolStripLabel(Strings.Get(Strings.Keys.MenuAbout)));
        strip.Items.Add(new ToolStripLabel(Strings.Get(Strings.Keys.MenuQuit)));
        foreach (ToolStripItem item in strip.Items)
        {
            item.Alignment = ToolStripItemAlignment.Left;
            item.TextAlign = ContentAlignment.MiddleLeft;
            item.Padding = new Padding(8, 2, 24, 2);
        }

        form.Controls.Add(strip);
        Capture(form, file);
    }

    private static void Capture(Form form, string file)
    {
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-4000, -4000);
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();
        using var bitmap = new Bitmap(Math.Max(1, form.Width), Math.Max(1, form.Height));
        form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
        bitmap.Save(file, ImageFormat.Png);
        form.Hide();
    }

    private sealed class FakeStatus(AgentStatusSnapshot snapshot) : IAgentStatus
    {
        public event Action? StatusChanged
        {
            add { }
            remove { }
        }

        public AgentStatusSnapshot GetStatus() => snapshot;
    }

    private sealed class FakeControl : IAgentControl
    {
        public Task SetPausedAsync(bool paused) => Task.CompletedTask;

        public Task SetSharesAsync(IReadOnlyList<ShareSettings> shares) => Task.CompletedTask;

        public Task SetModeAsync(string shareId, ShareMode mode) => Task.CompletedTask;

        public Task<TrashFolderProblem> SetTrashFolderAsync(string? path) => Task.FromResult(TrashFolderProblem.None);

        public Task<PairingResult> PairAsync(Uri serverUrl, string code, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PairingResult(PairingOutcome.InvalidCode));

        public Task UnpairAsync() => Task.CompletedTask;

        public void ReconnectNow()
        {
        }

        public Task ExportDiagnosticsAsync(string zipPath) => Task.CompletedTask;

        public void NotifyResumed()
        {
        }

        public Task SetAutoUpdateAsync(bool enabled) => Task.CompletedTask;

        public void CheckForUpdates()
        {
        }
    }
}
