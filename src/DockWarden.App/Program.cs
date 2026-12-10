namespace DockWarden.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Elevated helper: compaction only. Started by ElevatedCompact with a UAC prompt; no UI, no tray, no mutex.
        if (args is ["--shrink-helper", var vhdx, var resultFile])
        {
            var log = new DockWarden.Core.Logging.AppLog(DockWarden.Core.AppPaths.LogDir);
            log.Info("shrink-helper", $"Elevated compaction of {vhdx} started");
            var helper = new DockWarden.Core.Ops.ShrinkHelper(new DockWarden.Core.Process.ProcessRunner(), Path.GetTempPath());
            var result = helper.CompactAsync(vhdx).GetAwaiter().GetResult();
            log.Info("shrink-helper", $"Elevated compaction finished: success={result.Success} via {result.Method}");
            File.WriteAllText(resultFile, result.ToJson());
            Environment.Exit(result.Success ? 0 : 1);
        }

        // Elevated helper for the fast storage scan: reads the NTFS file table (read-only) into a temp file. No UI.
        if (args is ["--mft-scan", var mftDrive, var mftOut])
        {
            Environment.Exit(Storage.FastScan.RunHelper(mftDrive, mftOut));
        }

        // Elevated helper: empties the standby (cached) memory list. Started from the Memory window with a UAC prompt.
        if (args is ["--mem-purge-standby", var purgeErr])
        {
            Environment.Exit(Memory.MemoryOps.PurgeStandbyHelper(purgeErr));
        }

        // Diagnostic: `DockWarden.exe --memory-snapshot out.png` renders the Memory window (read-only: nothing is trimmed or closed).
        if (args is ["--memory-snapshot", var memPng])
        {
            ApplicationConfiguration.Initialize();
            using var ctx = new TrayContext(startTimers: false);
            var form = new Memory.MemoryForm(ctx) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000) };
            form.Shown += async (_, _) =>
            {
                await Task.Delay(1500);
                Save(form, memPng);
                Application.Exit();
            };
            Application.Run(form);
            return;
        }

        // Diagnostic (run elevated): `DockWarden.exe --mft-inspect <file> out.txt` dumps that file's raw MFT record.
        if (args is ["--mft-inspect", var inspectFile, var inspectOut])
        {
            try
            {
                using var fh = File.OpenHandle(inspectFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var id = Storage.FileId.Get(fh);
                using var vol = new DockWarden.Core.Storage.Mft.Win32VolumeReader(inspectFile[0]);
                var (raw, parsed) = new DockWarden.Core.Storage.Mft.MftScanner(vol).Inspect(id & 0xFFFFFFFFFFFF);
                File.WriteAllLines(inspectOut, [$"record {id & 0xFFFFFFFFFFFF}  length {new FileInfo(inspectFile).Length}", parsed, Convert.ToHexString(raw)]);
            }
            catch (Exception ex) { File.WriteAllText(inspectOut, ex.ToString()); }
            return;
        }

        // Diagnostic: `DockWarden.exe --mft-compare C:\ out.txt` runs the fast scan (one UAC prompt) and the normal scan, and compares them.
        if (args is ["--mft-compare", var cmpPath, var cmpOut])
        {
            File.WriteAllText(cmpOut, Storage.StorageBench.Compare(cmpPath));
            return;
        }

        // Diagnostic: `DockWarden.exe --temp-snapshot out.png` renders the temp cleanup window after a dry run (deletes nothing).
        if (args is ["--temp-snapshot", var tempPng])
        {
            ApplicationConfiguration.Initialize();
            using var ctx = new TrayContext(startTimers: false);
            var form = new Storage.TempCleanupForm(ctx) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000) };
            form.Shown += async (_, _) =>
            {
                await form.PreviewAsync();
                await Task.Delay(400);
                Save(form, tempPng);
                Application.Exit();
            };
            Application.Run(form);
            return;
        }

        // Diagnostic: `DockWarden.exe --scan-bench C:\ out.txt` times a read-only storage scan and writes a summary.
        if (args is ["--scan-bench", var benchPath, var benchOut])
        {
            File.WriteAllText(benchOut, Storage.StorageBench.Run(benchPath));
            return;
        }

        // Diagnostic: `DockWarden.exe --storage-snapshot C:\some\folder out.png` scans (read-only) and renders the storage explorer.
        if (args is ["--storage-snapshot", var scanPath, var storagePng])
        {
            ApplicationConfiguration.Initialize();
            using var ctx = new TrayContext(startTimers: false);
            var form = new Storage.StorageForm(ctx) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000) };
            form.Shown += async (_, _) =>
            {
                await form.ScanForSnapshotAsync(scanPath);
                await Task.Delay(500);
                Save(form, storagePng);
                form.ShowTabForSnapshot(2);
                await Task.Delay(300);
                Save(form, Path.ChangeExtension(storagePng, null) + "-hogs.png");
                form.ShowTabForSnapshot(1);
                await Task.Delay(300);
                Save(form, Path.ChangeExtension(storagePng, null) + "-types.png");
                Application.Exit();
            };
            Application.Run(form);
            return;
        }

        // Diagnostic: `DockWarden.exe --snapshot out.png` runs one read-only scan, renders the dashboard to a PNG, exits.
        if (args is ["--snapshot", var png, ..])
        {
            ApplicationConfiguration.Initialize();
            using var ctx = new TrayContext(startTimers: false);
            var form = new DashboardForm(ctx) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000) };
            form.Shown += async (_, _) =>
            {
                await ctx.RefreshAsync();
                // One PNG per tab: out.png -> out-0.png … out-3.png
                for (var tab = 0; tab < 4; tab++)
                {
                    form.SelectTab(tab);
                    await Task.Delay(300);
                    using var bmp = new Bitmap(form.Width, form.Height);
                    form.DrawToBitmap(bmp, new Rectangle(Point.Empty, form.Size));
                    bmp.Save(Path.ChangeExtension(png, null) + $"-{tab}.png", System.Drawing.Imaging.ImageFormat.Png);
                }

                // Cleanup window after a dry-run preview (read-only), and the volumes window.
                var cleanup = new CleanupForm(ctx) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000) };
                cleanup.Show();
                await cleanup.PreviewAsync();
                await Task.Delay(300);
                Save(cleanup, Path.ChangeExtension(png, null) + "-cleanup.png");
                cleanup.Close();

                var volumes = new VolumesForm(ctx, autoLoad: false) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000) };
                volumes.Show();
                await volumes.LoadAsync();
                await Task.Delay(300);
                Save(volumes, Path.ChangeExtension(png, null) + "-volumes.png");
                volumes.Close();

                // Stage 3 windows: preflight/description only. Nothing is stopped, renamed or written.
                Form[] readOnly = [new ShrinkForm(ctx), new RepairForm(ctx), new WslConfigForm(ctx), new PolicyForm(ctx)];
                string[] names = ["shrink", "repair", "wslconfig", "policy"];
                for (var i = 0; i < readOnly.Length; i++)
                {
                    var f = readOnly[i];
                    f.ShowInTaskbar = false;
                    f.StartPosition = FormStartPosition.Manual;
                    f.Location = new Point(-4000, -4000);
                    f.Show();
                    if (f is ShrinkForm sf) await sf.CheckAsync();
                    await Task.Delay(800);
                    Save(f, Path.ChangeExtension(png, null) + $"-{names[i]}.png");
                    f.Close();
                }
                Application.Exit();
            };
            Application.Run(form);
            return;
        }

        // Installer: `DockWardenSetup.exe` (or `DockWarden.exe --install`); uninstall from Settings > Apps.
        if (args is ["--install"] || (args.Length == 0 && DockWarden.Core.Install.InstallLayout.IsSetupName(Environment.ProcessPath)))
        {
            ApplicationConfiguration.Initialize();
            Installer.Install(quiet: false);
            return;
        }
        if (args is ["--install", "--quiet"])
        {
            ApplicationConfiguration.Initialize();
            Installer.Install(quiet: true);
            return;
        }
        if (args is ["--uninstall"])
        {
            ApplicationConfiguration.Initialize();
            Installer.Uninstall();
            return;
        }
        if (args is ["--install-snapshot", var installPng])
        {
            ApplicationConfiguration.Initialize();
            Installer.Snapshot(installPng);
            return;
        }

        RunTray();
    }

    private static void Save(Form f, string path)
    {
        using var bmp = new Bitmap(f.Width, f.Height);
        f.DrawToBitmap(bmp, new Rectangle(Point.Empty, f.Size));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static void RunTray()
    {
        using var mutex = new Mutex(initiallyOwned: true, @"Local\DockWarden.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            MessageBox.Show("DockWarden is already running in the system tray.", "DockWarden",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        using var context = new TrayContext();
        Application.ThreadException += (_, e) => context.ReportCrash(e.Exception);
        Application.Run(context);
    }
}
