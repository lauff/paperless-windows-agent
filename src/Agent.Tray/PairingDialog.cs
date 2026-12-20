using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Pairing;
using PaperlessAgent.Host.Presentation;
using K = PaperlessAgent.Host.Presentation.Strings.Keys;

namespace PaperlessAgent.Tray;

/// <summary>Pairing takes one paste: the combined link, or URL and code separately (#9).</summary>
internal sealed class PairingDialog : Form
{
    private readonly IAgentControl _control;
    private readonly TextBox _link = new() { Dock = DockStyle.Fill };
    private readonly TextBox _server = new() { Dock = DockStyle.Fill };
    private readonly TextBox _code = new() { Dock = DockStyle.Fill, CharacterCasing = CharacterCasing.Upper, MaxLength = 9 };
    private readonly Label _result = new() { AutoSize = true, MaximumSize = new Size(460, 0) };
    private readonly Button _pair = new() { AutoSize = true };
    private readonly Button _cancel = new() { AutoSize = true, DialogResult = DialogResult.Cancel };

    public PairingDialog(IAgentControl control)
    {
        _control = control;
        Text = Strings.Get(K.PairTitle);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        AutoScaleMode = AutoScaleMode.Dpi;
        Padding = new Padding(12);

        _pair.Text = Strings.Get(K.PairButton);
        _cancel.Text = Strings.Get(K.Cancel);
        _pair.Click += async (_, _) => await PairAsync();
        _link.TextChanged += (_, _) =>
        {
            if (PairingLink.TryParse(_link.Text, out var url, out var code))
            {
                _server.Text = url.ToString();
                _code.Text = PairingLink.Format(code);
            }
        };
        AcceptButton = _pair;
        CancelButton = _cancel;

        var layout = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Width = 480 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 340));
        AddRow(layout, new Label { Text = Strings.Get(K.PairIntro), AutoSize = true, MaximumSize = new Size(460, 0), Padding = new Padding(0, 0, 0, 8) }, span: true);
        AddRow(layout, new Label { Text = Strings.Get(K.PairLinkLabel), AutoSize = true }, span: true);
        AddRow(layout, _link, span: true);
        AddRow(layout, new Label { Text = Strings.Get(K.PairOrSeparately), AutoSize = true, Padding = new Padding(0, 8, 0, 0) }, span: true);
        layout.Controls.Add(new Label { Text = Strings.Get(K.PairServerLabel), AutoSize = true, Anchor = AnchorStyles.Left });
        layout.Controls.Add(_server);
        layout.Controls.Add(new Label { Text = Strings.Get(K.PairCodeLabel), AutoSize = true, Anchor = AnchorStyles.Left });
        layout.Controls.Add(_code);
        AddRow(layout, _result, span: true);
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.Add(_cancel);
        buttons.Controls.Add(_pair);
        AddRow(layout, buttons, span: true);
        Controls.Add(layout);
    }

    private static void AddRow(TableLayoutPanel layout, Control control, bool span)
    {
        layout.Controls.Add(control);
        if (span)
        {
            layout.SetColumnSpan(control, 2);
        }
    }

    private async Task PairAsync()
    {
        if (!PairingLink.TryParseServerUrl(_server.Text, out var url) || !PairingLink.TryNormalizeCode(_code.Text, out var code))
        {
            ShowResult(Strings.Get(K.PairInvalidInput), error: true);
            return;
        }

        _pair.Enabled = false;
        ShowResult(Strings.Get(K.PairWorking), error: false);
        try
        {
            var result = await _control.PairAsync(url, code);
            if (result.Succeeded)
            {
                ShowResult(Strings.Get(K.PairSuccess), error: false);
                await Task.Delay(800);
                Close();
                return;
            }

            ShowResult(Describe(result), error: true);
        }
        finally
        {
            if (!IsDisposed)
            {
                _pair.Enabled = true;
            }
        }
    }

    internal static string Describe(PairingResult result) => result.Outcome switch
    {
        PairingOutcome.InvalidCode => Strings.Get(K.PairInvalidCode),
        PairingOutcome.RateLimited => Strings.Format(K.PairRateLimited, (int)(result.RetryAfter?.TotalSeconds ?? 60)),
        PairingOutcome.TlsError => Strings.Format(K.PairTlsError, result.Detail),
        PairingOutcome.Unreachable => Strings.Format(K.PairUnreachable, result.Detail),
        PairingOutcome.InsecureUrl => Strings.Get(K.PairInsecureUrl),
        _ => Strings.Format(K.PairServerError, result.Detail),
    };

    private void ShowResult(string text, bool error)
    {
        _result.Text = text;
        _result.ForeColor = error ? Color.Firebrick : SystemColors.ControlText;
    }
}
