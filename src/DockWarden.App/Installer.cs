using System.Diagnostics;
using System.Reflection;
using DockWarden.App.Theme;
using DockWarden.Core;
using DockWarden.Core.Install;
using DockWarden.Core.Logging;
using DockWarden.Core.Policy;
using DockWarden.Core.Settings;
using Microsoft.Win32;

namespace DockWarden.App;

/// <summary>Per-user installer and uninstaller built into the exe (no admin, nothing outside the user's profile).</summary>
internal static class Installer
{
    private static readonly AppLog Log = new(AppPaths.LogDir);

    private static string Version =>
        typeof(Installer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <param name="quiet">No windows: defaults (start at login, open after), closes a running DockWarden without asking.</param>
    public static void Install(bool quiet = false)
    {
        var layout = InstallLayout.Current;
        var self = Environment.ProcessPath ?? Application.ExecutablePath;
        using var form = new InstallForm(layout, layout.IsInstalledExe(self) ? null : self);
        if (!quiet && form.ShowDialog() != DialogResult.OK) return;

        try
        {
            if (!StopOtherInstances(ask: !quiet)) return;

            Directory.CreateDirectory(layout.InstallDir);
            if (!layout.IsInstalledExe(self)) CopyWithRetry(self, layout.ExePath);

            CreateShortcut(layout.StartMenuShortcut, layout.ExePath, layout.InstallDir);

            using (var k = Registry.CurrentUser.CreateSubKey(InstallLayout.UninstallKey, writable: true))
            {
                foreach (var (name, value) in layout.UninstallValues(Version, new FileInfo(layout.ExePath).Length))
                    k.SetValue(name, value, value is int ? RegistryValueKind.DWord : RegistryValueKind.String);
            }

            var startup = new StartupRegistration(new RegistryRunKey(), layout.ExePath);
            if (form.StartAtLogin) startup.Enable(); else startup.Disable();
            var store = new SettingsStore(AppPaths.SettingsFile, Log);
            var settings = store.Load();
            settings.StartAtLoginDefaultApplied = true; // the choice made here stands
            store.Save(settings);

            Log.Info("install", $"Installed {Version} to {layout.ExePath}; Start menu shortcut {layout.StartMenuShortcut}; start at login {(form.StartAtLogin ? "on" : "off")}");

            if (form.LaunchNow) Process.Start(new ProcessStartInfo(layout.ExePath) { UseShellExecute = true, WorkingDirectory = layout.InstallDir });
            else if (!quiet) MessageBox.Show("DockWarden is installed. Find it in the Start menu.", "DockWarden", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            Log.Problem("install", "Install failed", ex.ToString());
            if (!quiet) MessageBox.Show("Install failed: " + ex.Message, "DockWarden", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    public static void Uninstall()
    {
        var layout = InstallLayout.Current;
        var answer = MessageBox.Show(
            "Remove DockWarden from this PC?\n\nThis removes the app, its Start menu shortcut and its start-at-login entry.\n" +
            $"Your settings and logs in {AppPaths.AppDataDir} are kept.",
            "Uninstall DockWarden", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.OK) return;

        if (!StopOtherInstances(ask: true)) return;
        try
        {
            if (File.Exists(layout.StartMenuShortcut)) File.Delete(layout.StartMenuShortcut);
            var run = new RegistryRunKey();
            var current = run.Get(StartupRegistration.ValueName);
            if (current is not null && current.Contains(layout.ExePath, StringComparison.OrdinalIgnoreCase)) run.Delete(StartupRegistration.ValueName);
            Registry.CurrentUser.DeleteSubKeyTree(InstallLayout.UninstallKey, throwOnMissingSubKey: false);
            Log.Info("install", $"Uninstalled from {layout.InstallDir} (settings and logs kept)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Problem("install", "Uninstall incomplete", ex.ToString());
        }

        // The running exe can't delete itself: remove only our own install folder shortly after this process exits.
        var dir = layout.InstallDir;
        if (dir.EndsWith(Path.Combine("Programs", AppPaths.AppName), StringComparison.OrdinalIgnoreCase) && Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{dir}\"")
            {
                CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath(),
            });
        }
        MessageBox.Show("DockWarden was removed.", "DockWarden", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>A running DockWarden locks the exe and holds the single-instance lock: ask, then close it.</summary>
    private static bool StopOtherInstances(bool ask)
    {
        var others = Process.GetProcessesByName(AppPaths.AppName).Concat(Process.GetProcessesByName(AppPaths.AppName + "Setup"))
            .Where(p => p.Id != Environment.ProcessId).ToList();
        if (others.Count == 0) return true;
        var ok = !ask || MessageBox.Show("DockWarden is running. Close it to continue?", "DockWarden",
            MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
        if (!ok) return false;
        foreach (var p in others)
        {
            try { p.Kill(); p.WaitForExit(10_000); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        Log.Info("install", $"Closed {others.Count} running DockWarden process(es) for install/uninstall");
        return true;
    }

    private static void CopyWithRetry(string from, string to)
    {
        for (var i = 0; ; i++)
        {
            try { File.Copy(from, to, overwrite: true); return; }
            catch (IOException) when (i < 20) { Thread.Sleep(500); } // file lock lingers briefly after a process exits
        }
    }

    private static void CreateShortcut(string lnkPath, string target, string workDir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lnkPath)!);
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("Windows Script Host is not available");
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic lnk = shell.CreateShortcut(lnkPath);
            lnk.TargetPath = target;
            lnk.WorkingDirectory = workDir;
            lnk.Description = "DockWarden: Docker and disk storage manager";
            lnk.IconLocation = target + ",0";
            lnk.Save();
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(lnk);
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }

    /// <summary>Diagnostic: render the setup window to a PNG without installing anything.</summary>
    public static void Snapshot(string png)
    {
        using var form = new InstallForm(InstallLayout.Current, Environment.ProcessPath) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000) };
        form.Shown += async (_, _) =>
        {
            await Task.Delay(300);
            using var bmp = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bmp, new Rectangle(Point.Empty, form.Size));
            bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            form.Close();
        };
        form.ShowDialog();
    }

    private sealed class InstallForm : Form
    {
        private readonly CheckBox _login = Flag("Start DockWarden when I sign in to Windows", true);
        private readonly CheckBox _launch = Flag("Open DockWarden when setup finishes", true);
        public bool StartAtLogin => _login.Checked;
        public bool LaunchNow => _launch.Checked;

        public InstallForm(InstallLayout layout, string? source)
        {
            Text = "DockWarden Setup";
            BackColor = Neon.Void;
            ForeColor = Neon.Text;
            Font = Neon.Body();
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(620, 330);
            Neon.UseDarkTitleBar(this);

            var flow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                Padding = new Padding(22, 18, 22, 8), BackColor = Neon.Void,
            };
            flow.Controls.Add(new Label { Text = Neon.Track("INSTALL DOCKWARDEN"), AutoSize = true, ForeColor = Neon.Cyan, Font = Neon.Heading(13f), Margin = new Padding(0, 0, 0, 12) });
            flow.Controls.Add(new Label
            {
                AutoSize = false, Width = 570, Height = 110, ForeColor = Neon.TextDim, Font = Neon.Body(9.5f),
                Text = $"Installs for you only (no admin needed):\n" +
                       $"  •  App:  {layout.ExePath}\n" +
                       $"  •  Start menu shortcut: DockWarden\n" +
                       $"  •  Entry in Settings › Apps, to uninstall later\n" +
                       (source is null ? "Already installed here: this repairs the shortcut and entries."
                        : File.Exists(layout.ExePath) ? "Replaces the installed version. Settings and logs are kept."
                        : "Settings and logs go to " + AppPaths.AppDataDir + "."),
            });
            flow.Controls.Add(_login);
            flow.Controls.Add(_launch);

            var ok = new NeonButton { Text = "Install", Width = 150, Accent = Neon.Cyan };
            var cancel = new NeonButton { Text = "Cancel", Width = 120, Accent = Neon.TextDim };
            ok.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };
            cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
            CancelButton = cancel;
            AcceptButton = ok;
            var bottom = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom, Height = 58, FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(14, 10, 14, 8), BackColor = Neon.Surface,
            };
            bottom.Controls.AddRange([ok, cancel]);
            Controls.Add(flow);
            Controls.Add(bottom);
            ActiveControl = ok;
        }

        private static CheckBox Flag(string text, bool on) => new()
        {
            Text = text, Checked = on, AutoSize = true, ForeColor = Neon.Text, BackColor = Color.Transparent, Margin = new Padding(0, 4, 0, 4),
        };
    }
}
