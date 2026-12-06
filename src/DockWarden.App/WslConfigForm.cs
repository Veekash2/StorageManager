using DockWarden.App.Theme;
using DockWarden.Core.Ops;

namespace DockWarden.App;

/// <summary>Edits WSL resource caps in %USERPROFILE%\.wslconfig. Backs the file up first and keeps other lines intact.</summary>
internal sealed class WslConfigForm : Form
{
    private readonly TrayContext _ctx;
    private readonly WslConfigFile _file;
    private readonly TextBox _memory = Box();
    private readonly NumericUpDown _cpus = new() { Minimum = 0, Maximum = 256, BackColor = Neon.Surface, ForeColor = Neon.Cyan, Width = 80 };
    private readonly TextBox _swap = Box();
    private readonly TextBox _vhdSize = Box();
    private readonly ComboBox _reclaim = new() { DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Neon.Surface, ForeColor = Neon.Cyan, FlatStyle = FlatStyle.Flat, Width = 160 };
    private readonly CheckBox _sparse = new() { Text = "sparseVhd: new WSL disks give space back automatically", AutoSize = true, ForeColor = Neon.Text, BackColor = Color.Transparent };
    private readonly TextBox _preview = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
        BackColor = Neon.Surface, ForeColor = Neon.Text, Font = Neon.Mono(9.5f), BorderStyle = BorderStyle.None,
    };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 44, ForeColor = Neon.TextDim, BackColor = Color.Transparent };
    private string _original = "";

    public WslConfigForm(TrayContext ctx)
    {
        _ctx = ctx;
        _file = new WslConfigFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig"), ctx.Log);
        Text = "DockWarden: WSL limits (.wslconfig)";
        BackColor = Neon.Void;
        ForeColor = Neon.Text;
        Font = Neon.Body();
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(980, 640);
        Neon.UseDarkTitleBar(this);
        _reclaim.Items.AddRange(["(not set)", "disabled", "gradual", "dropCache"]);

        var form = new TableLayoutPanel { Dock = DockStyle.Left, Width = 470, ColumnCount = 2, Padding = new Padding(18, 14, 8, 8), BackColor = Color.Transparent };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Row(form, "memory (e.g. 12GB)", _memory);
        Row(form, "processors (0 = not set)", _cpus);
        Row(form, "swap (e.g. 8GB, 0 = off)", _swap);
        Row(form, "defaultVhdSize (new distros)", _vhdSize);
        Row(form, "autoMemoryReclaim", _reclaim);
        form.Controls.Add(_sparse);
        form.SetColumnSpan(_sparse, 2);
        form.Controls.Add(new Label
        {
            AutoSize = false, Width = 430, Height = 120, ForeColor = Neon.TextDim, BackColor = Color.Transparent, Font = Neon.Body(8.5f),
            Text = "Changes apply after `wsl --shutdown` (which stops Docker). Docker's own data disk size limit is set in " +
                   "Docker Desktop → Settings → Resources, not here; defaultVhdSize and sparseVhd only affect WSL disks created " +
                   "after the change. The current file is backed up to .wslconfig.bak-<timestamp> before saving.",
        });
        form.SetColumnSpan(form.Controls[^1], 2);
        var save = new NeonButton { Text = "Back up and save", Width = 220, Accent = Neon.Orange };
        save.Click += (_, _) => Save();
        form.Controls.Add(save);
        form.SetColumnSpan(save, 2);

        var previewHost = new GridPanel { Dock = DockStyle.Fill, Padding = new Padding(8, 14, 18, 8) };
        previewHost.Controls.Add(_preview);
        previewHost.Controls.Add(new Label { Dock = DockStyle.Top, Height = 26, Text = Neon.Track("Result preview"), ForeColor = Neon.Cyan, BackColor = Color.Transparent, Font = Neon.Body(8f) });

        var root = new GridPanel { Dock = DockStyle.Fill };
        root.Controls.Add(previewHost);
        root.Controls.Add(form);
        root.Controls.Add(_status);
        Controls.Add(root);

        Load_();
        Shown += (_, _) => { ActiveControl = _memory; _preview.Select(0, 0); };
        foreach (Control c in new Control[] { _memory, _swap, _vhdSize }) c.TextChanged += (_, _) => UpdatePreview();
        _cpus.ValueChanged += (_, _) => UpdatePreview();
        _reclaim.SelectedIndexChanged += (_, _) => UpdatePreview();
        _sparse.CheckedChanged += (_, _) => UpdatePreview();
    }

    private void Load_()
    {
        _original = _file.ReadText();
        var c = WslConfig.Parse(_original);
        _memory.Text = c.Get("wsl2", "memory") ?? "";
        _cpus.Value = int.TryParse(c.Get("wsl2", "processors"), out var p) ? Math.Clamp(p, 0, 256) : 0;
        _swap.Text = c.Get("wsl2", "swap") ?? "";
        _vhdSize.Text = c.Get("wsl2", "defaultVhdSize") ?? "";
        var reclaim = c.Get("experimental", "autoMemoryReclaim");
        _reclaim.SelectedIndex = Math.Max(0, _reclaim.Items.IndexOf(reclaim ?? "(not set)"));
        _sparse.Checked = string.Equals(c.Get("experimental", "sparseVhd"), "true", StringComparison.OrdinalIgnoreCase);
        UpdatePreview();
        _status.Text = $"Editing {_file.Path}";
    }

    private string Build()
    {
        var c = WslConfig.Parse(_original);
        c.Set("wsl2", "memory", _memory.Text.Trim());
        c.Set("wsl2", "processors", _cpus.Value == 0 ? null : ((int)_cpus.Value).ToString());
        c.Set("wsl2", "swap", _swap.Text.Trim());
        c.Set("wsl2", "defaultVhdSize", _vhdSize.Text.Trim());
        c.Set("experimental", "autoMemoryReclaim", _reclaim.SelectedIndex <= 0 ? null : (string)_reclaim.SelectedItem!);
        var hadSparse = WslConfig.Parse(_original).Get("experimental", "sparseVhd") is not null;
        c.Set("experimental", "sparseVhd", _sparse.Checked ? "true" : hadSparse ? "false" : null);
        return c.ToText();
    }

    private void UpdatePreview()
    {
        _preview.Text = Build();
        _preview.Select(0, 0);
    }

    private void Save()
    {
        var bad = new[] { ("memory", _memory.Text), ("swap", _swap.Text), ("defaultVhdSize", _vhdSize.Text) }
            .Where(x => !WslConfig.IsSize(x.Item2) && x.Item2.Trim() != "0").Select(x => x.Item1).ToList();
        if (bad.Count > 0)
        {
            _status.Text = $"Use sizes like 12GB or 512MB for: {string.Join(", ", bad)}";
            _status.ForeColor = Neon.Red;
            return;
        }
        var text = Build();
        if (text.ReplaceLineEndings() == _original.ReplaceLineEndings())
        {
            _status.Text = "No changes.";
            return;
        }
        var backup = _file.Save(text);
        _original = text;
        _status.Text = $"Saved. Backup: {backup ?? "(no previous file)"}. Takes effect after the next wsl --shutdown (e.g. a Repair or Shrink).";
        _status.ForeColor = Neon.Green;
    }

    private static TextBox Box() => new() { BackColor = Neon.Surface, ForeColor = Neon.Cyan, BorderStyle = BorderStyle.FixedSingle, Width = 160 };

    private static void Row(TableLayoutPanel t, string label, Control c)
    {
        t.Controls.Add(new Label { Text = label, AutoSize = false, Width = 185, Height = 30, ForeColor = Neon.TextDim, BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleLeft });
        t.Controls.Add(c);
    }
}
