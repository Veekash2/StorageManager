using DockWarden.App.Theme;
using DockWarden.Core.Docker;
using DockWarden.Core.Monitoring;
using DockWarden.Core.Ops;
using DockWarden.Core.Util;

namespace DockWarden.App;

internal sealed class ShrinkForm : OperationForm
{
    private readonly NeonButton _check = new() { Text = "Check again", Width = 150 };
    private readonly NeonButton _start = new() { Text = "Shrink disk…", Width = 180, Accent = Neon.Orange, Enabled = false };
    private readonly CheckBox _restart = new()
    {
        Text = "Start Docker Desktop afterwards", Checked = true, AutoSize = true,
        ForeColor = Neon.Text, BackColor = Color.Transparent, Margin = new Padding(16, 10, 0, 0),
    };
    private ShrinkPreflight? _pre;

    public ShrinkForm(TrayContext ctx) : base(ctx, "Shrink disk", ShrinkService.Steps)
    {
        Buttons.Controls.AddRange([_check, _start, _restart]);
        _check.Click += async (_, _) => await CheckAsync();
        _start.Click += async (_, _) => await RunAsync();
        Shown += async (_, _) => await CheckAsync();
    }

    protected override bool ButtonEnabled(Control b) => b != _start || _pre is { CanRun: true };

    public async Task CheckAsync()
    {
        Summary.Text = "Checking…";
        Summary.ForeColor = Neon.Cyan;
        await Ctx.RefreshAsync();
        var snap = Ctx.LastSnapshot;
        var engine = snap?.Engine.State ?? EngineState.Unknown;
        _pre = await Ctx.Shrink.PreflightAsync(snap?.Vhdx?.Path, engine);

        var lines = new List<string>();
        if (snap?.Vhdx is { } v)
        {
            lines.Add($"Disk: {v.Path}");
            lines.Add($"Size: {ByteSize.FormatGb(v.SizeOnDisk)}   ·   Docker uses: {(snap.DockerUsedBytes is { } u ? ByteSize.FormatGb(u) : "unknown (engine down)")}" +
                      $"   ·   Could free about: {(snap.ShrinkableBytes is { } g ? ByteSize.FormatGb(g) : "?")}");
        }
        lines.Add("This stops Docker Desktop and shuts down ALL of WSL" +
                  (_pre.RunningDistros.Count > 0 ? $", including running distros: {string.Join(", ", _pre.RunningDistros)}." : "."));
        lines.Add("Windows will ask for admin rights for the compaction step only. It can take 10–30 minutes.");
        Info.Text = string.Join(Environment.NewLine, lines);

        Summary.Text = (_pre.CanRun ? "✓ " : "✗ ") + _pre.Reason +
                       (_pre.RunningContainers.Count > 0 ? "  Running: " + string.Join(", ", _pre.RunningContainers.Take(8)) : "");
        Summary.ForeColor = _pre.CanRun ? Neon.Green : Neon.Orange;
        if (snap is not null && _pre.CanRun && !HealthEvaluator.SuggestShrink(snap, Ctx.Settings) && snap.ShrinkableBytes is not null)
        {
            Summary.Text += "  (The gap is small, so a shrink won't gain much.)";
        }
        _start.Enabled = _pre.CanRun && !Busy;
    }

    private async Task RunAsync()
    {
        var path = Ctx.LastSnapshot?.Vhdx?.Path;
        if (_pre is not { CanRun: true } || path is null) return;
        var ok = ConfirmDialog.Ask(this, "Shrink disk",
            "Docker Desktop will be stopped and ALL WSL distros shut down" +
            (_pre.RunningDistros.Count > 0 ? $" ({string.Join(", ", _pre.RunningDistros)})" : "") +
            ". Save anything open in WSL first. An admin prompt will appear for the compaction.",
            string.Join(Environment.NewLine, ShrinkService.Steps.Select((s, i) => $"{i + 1}. {s}")) +
            $"{Environment.NewLine}{Environment.NewLine}Disk: {path}",
            "Stop Docker and shrink", Neon.Orange);
        if (!ok) return;
        if (Ctx.InMaintenance) { Summary.Text = "Another operation is running. Try again when it finishes."; Summary.ForeColor = Neon.Orange; return; }

        ResetSteps(ShrinkService.Steps);
        SetBusy(true);
        Summary.Text = "Shrinking…";
        Summary.ForeColor = Neon.Cyan;
        try
        {
            var result = await Ctx.Shrink.RunAsync(path, _restart.Checked, new Progress<StepUpdate>(OnStep));
            Summary.Text = result.Success
                ? $"✓ {result.Summary} in {result.Duration.TotalMinutes:0.0} min"
                : "✗ " + result.Summary;
            Summary.ForeColor = result.Success ? Neon.Green : Neon.Red;
        }
        catch (Exception ex)
        {
            Summary.Text = "✗ Shrink stopped: " + ex.Message;
            Summary.ForeColor = Neon.Red;
            Ctx.Log.Problem("shrink", "Shrink stopped unexpectedly", ex.ToString());
        }
        finally
        {
            SetBusy(false);
            _start.Enabled = false; // check again before another run
            _ = Ctx.RefreshAsync();
        }
    }
}
