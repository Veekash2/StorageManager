using DockWarden.App.Theme;

namespace DockWarden.App;

/// <summary>
/// Themed confirmation showing exactly what will happen. Optionally requires typing a word
/// (used before deleting named volumes, which can hold data).
/// </summary>
internal sealed class ConfirmDialog : Form
{
    private readonly TextBox? _typed;
    private readonly NeonButton _ok;
    private readonly string? _requiredWord;

    private ConfirmDialog(string title, string message, string details, string okText, Color accent, string? requiredWord)
    {
        _requiredWord = requiredWord;
        Text = "DockWarden: " + title;
        BackColor = Neon.Void;
        ForeColor = Neon.Text;
        Font = Neon.Body();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(720, 520);
        Neon.UseDarkTitleBar(this);

        var head = new Label
        {
            Dock = DockStyle.Top, Height = 90, Padding = new Padding(18, 14, 18, 6),
            Text = message, ForeColor = accent, Font = Neon.Body(10.5f), BackColor = Neon.Void,
        };
        var list = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
            Text = details, BackColor = Neon.Surface, ForeColor = Neon.Text, Font = Neon.Mono(9f), BorderStyle = BorderStyle.None,
        };
        var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(18, 0, 18, 8), BackColor = Neon.Void };
        listHost.Controls.Add(list);

        _ok = new NeonButton { Text = okText, Width = 220, Accent = accent };
        var cancel = new NeonButton { Text = "Cancel", Width = 120, Accent = Neon.TextDim };
        _ok.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        CancelButton = cancel;

        var bottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 58, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(14, 10, 14, 8), BackColor = Neon.Surface,
        };
        bottom.Controls.AddRange([_ok, cancel]);

        if (requiredWord is not null)
        {
            _ok.Enabled = false;
            _typed = new TextBox { Width = 140, BackColor = Neon.Void, ForeColor = Neon.Orange, BorderStyle = BorderStyle.FixedSingle };
            _typed.TextChanged += (_, _) => _ok.Enabled = _typed.Text.Trim() == requiredWord;
            bottom.Controls.Add(_typed);
            bottom.Controls.Add(new Label
            {
                Text = $"Type {requiredWord} to confirm:", AutoSize = true, ForeColor = Neon.Orange,
                Padding = new Padding(0, 8, 0, 0), BackColor = Neon.Surface,
            });
        }

        Controls.Add(listHost);
        Controls.Add(head);
        Controls.Add(bottom);
        ActiveControl = cancel; // the safe choice has focus
    }

    public static bool Ask(IWin32Window owner, string title, string message, string details, string okText, Color accent, string? requiredWord = null)
    {
        using var d = new ConfirmDialog(title, message, details, okText, accent, requiredWord);
        return d.ShowDialog(owner) == DialogResult.OK;
    }
}
