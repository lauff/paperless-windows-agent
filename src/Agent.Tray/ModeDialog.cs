using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Host.Presentation;
using K = PaperlessAgent.Host.Presentation.Strings.Keys;

namespace PaperlessAgent.Tray;

/// <summary>Selects what Paperless may do in one shared folder (#41).</summary>
internal sealed class ModeDialog : Form
{
    private const int TextWidth = 460;

    private readonly Dictionary<ShareMode, RadioButton> _choices = [];

    public ModeDialog(string folder, ShareMode current)
    {
        Text = Strings.Format(K.ModeTitle, folder);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = false;
        Padding = new Padding(12);

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
        foreach (var mode in ModeTexts.Selectable)
        {
            var choice = new RadioButton
            {
                Text = ModeTexts.Name(mode),
                AutoSize = true,
                Checked = mode == current,
                Font = new Font(Font, FontStyle.Bold),
                Margin = new Padding(3, 6, 3, 0),
                AccessibleDescription = ModeTexts.Description(mode),
            };
            _choices[mode] = choice;
            layout.Controls.Add(choice);
            layout.Controls.Add(new Label
            {
                Text = ModeTexts.Description(mode),
                AutoSize = true,
                MaximumSize = new Size(TextWidth, 0),
                Margin = new Padding(22, 2, 3, 6),
            });
        }

        var ok = new Button { Text = Strings.Get(K.OK), AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = Strings.Get(K.Cancel), AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(3, 12, 3, 3) };
        buttons.Controls.AddRange([cancel, ok]);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    /// <summary>The selected mode, or null if none is.</summary>
    public ShareMode? Mode => _choices.Where(c => c.Value.Checked).Select(c => (ShareMode?)c.Key).FirstOrDefault();
}
