using DockWarden.App.Theme;
using DockWarden.Core;
using DockWarden.Core.Ops;
using DockWarden.Core.Util;

namespace DockWarden.App;

internal sealed class RepairForm : OperationForm
{
    private readonly NeonButton _start = new() { Text = "Repair Docker…", Width = 200, Accent = Neon.Orange };
    private readonly NeonButton _stale = new() { Text = "Old repair folders…", Width = 300, Accent = Neon.TextDim };

    public RepairForm(TrayContext ctx) : base(ctx, "Repair Docker", RepairService.Steps)
    {
        Buttons.Controls.AddRange([_start, _stale]);
        _start.Click += async (_, _) => await RunAsync();
        _stale.Click += (_, _) => CleanStale();
        Shown += (_, _) => Describe();
    }

    private void Describe()
    {
        var engine = Ctx.LastSnapshot?.Engine;
        Info.Text =
            $"Engine: {engine?.Label ?? "unknown"}{(engine is null ? "" : " · " + engine.Detail)}\n" +
            "Fixes Docker Desktop hanging or not starting after a crash, sleep or WSL shutdown:\n" +
            "stops all Docker processes, runs wsl --shutdown (stops ALL WSL distros), renames Docker's run and\n" +
            "docker-secrets-engine folders to *.stale-<timestamp> (renamed, not deleted), starts Docker Desktop and waits.";
        var stale = StaleFolders.Find(AppPaths.DockerLocalDir);
        _stale.Text = $"Old repair folders ({stale.Count})…";
        Summary.Text = "";
    }

    public async Task RunAsync()
    {
        var distros = await Ctx.Wsl.RunningDistrosAsync();
        var ok = ConfirmDialog.Ask(this, "Repair Docker",
            "Docker Desktop will be force-stopped and ALL WSL distros shut down" +
            (distros.Count > 0 ? $" ({string.Join(", ", distros)})" : "") + ". Running containers stop too.",
            string.Join(Environment.NewLine, RepairService.Steps.Select((s, i) => $"{i + 1}. {s}")),
            "Repair now", Neon.Orange);
        if (!ok) return;
        if (Ctx.InMaintenance) { Summary.Text = "Another operation is running. Try again when it finishes."; Summary.ForeColor = Neon.Orange; return; }

        ResetSteps(RepairService.Steps);
        SetBusy(true);
        Summary.Text = "Repairing…";
        Summary.ForeColor = Neon.Cyan;
        try
        {
            var r = await Ctx.Repair.RunAsync(new Progress<StepUpdate>(OnStep));
            Summary.Text = (r.EngineUp ? "✓ " : "✗ ") + r.Summary + $" ({r.Duration.TotalSeconds:0}s)";
            Summary.ForeColor = r.EngineUp ? Neon.Green : Neon.Red;
        }
        catch (Exception ex)
        {
            Summary.Text = "✗ Repair stopped: " + ex.Message;
            Summary.ForeColor = Neon.Red;
            Ctx.Log.Problem("repair", "Repair stopped unexpectedly", ex.ToString());
        }
        finally
        {
            SetBusy(false);
            _ = Ctx.RefreshAsync();
            _stale.Text = $"Old repair folders ({StaleFolders.Find(AppPaths.DockerLocalDir).Count})…";
        }
    }

    private void CleanStale()
    {
        var all = StaleFolders.Find(AppPaths.DockerLocalDir);
        var doomed = StaleFolders.SelectForDeletion(all, keepNewest: 3);
        if (doomed.Count == 0)
        {
            Summary.Text = $"{all.Count} old repair folder(s); the newest 3 are always kept. Nothing to delete.";
            Summary.ForeColor = Neon.Cyan;
            return;
        }
        var details = "KEEP (newest 3):" + Environment.NewLine +
                      string.Join(Environment.NewLine, all.Take(3).Select(f => $"  {f.LastWrite:yyyy-MM-dd HH:mm}  {f.Name}")) +
                      Environment.NewLine + Environment.NewLine + "DELETE:" + Environment.NewLine +
                      string.Join(Environment.NewLine, doomed.Select(f => $"  {f.LastWrite:yyyy-MM-dd HH:mm}  {ByteSize.Format(f.SizeBytes),9}  {f.Name}"));
        var ok = ConfirmDialog.Ask(this, "Delete old repair folders",
            $"Permanently delete {doomed.Count} old copies of Docker's run/secrets folders ({ByteSize.Format(doomed.Sum(f => f.SizeBytes))})? " +
            "They were left by earlier repairs. The live folders are never touched. This cannot be undone.",
            details, $"Delete {doomed.Count} folders", Neon.Orange);
        if (!ok) return;
        var (n, bytes, errors) = StaleFolders.Delete(doomed, AppPaths.DockerLocalDir, Ctx.Log);
        Summary.Text = $"Deleted {n} folder(s), {ByteSize.Format(bytes)}." + (errors.Count > 0 ? $" {errors.Count} could not be deleted (see Problems)." : "");
        Summary.ForeColor = errors.Count > 0 ? Neon.Amber : Neon.Green;
        _stale.Text = $"Old repair folders ({StaleFolders.Find(AppPaths.DockerLocalDir).Count})…";
    }
}
