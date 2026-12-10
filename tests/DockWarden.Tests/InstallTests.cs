using DockWarden.Core.Install;

namespace DockWarden.Tests;

public class InstallTests
{
    private static readonly InstallLayout L = InstallLayout.For(@"C:\Users\me\AppData\Local", @"C:\Users\me\AppData\Roaming\Microsoft\Windows\Start Menu\Programs");

    [Fact]
    public void Installs_per_user_under_Programs_with_a_start_menu_shortcut()
    {
        Assert.Equal(@"C:\Users\me\AppData\Local\Programs\DockWarden", L.InstallDir);
        Assert.Equal(@"C:\Users\me\AppData\Local\Programs\DockWarden\DockWarden.exe", L.ExePath);
        Assert.Equal(@"C:\Users\me\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\DockWarden.lnk", L.StartMenuShortcut);
        Assert.True(L.IsInstalledExe(@"c:\users\me\appdata\local\programs\dockwarden\DOCKWARDEN.EXE"));
        Assert.False(L.IsInstalledExe(@"C:\src\publish\DockWarden.exe"));
        Assert.False(L.IsInstalledExe(null));
    }

    [Theory]
    [InlineData(@"C:\dl\DockWardenSetup.exe", true)]
    [InlineData(@"C:\dl\dockwarden-setup (1).exe", true)]
    [InlineData(@"C:\dl\DockWarden.exe", false)]
    [InlineData(null, false)]
    public void Setup_is_detected_by_file_name(string? path, bool expected) =>
        Assert.Equal(expected, InstallLayout.IsSetupName(path));

    [Fact]
    public void Apps_and_features_entry_uninstalls_via_the_installed_exe()
    {
        var v = L.UninstallValues("0.2.0", 50L * 1024 * 1024);
        Assert.Equal("DockWarden", v["DisplayName"]);
        Assert.Equal("0.2.0", v["DisplayVersion"]);
        Assert.Equal($"\"{L.ExePath}\" --uninstall", v["UninstallString"]);
        Assert.Equal(51200, v["EstimatedSize"]);
        Assert.Equal(1, v["NoModify"]);
    }
}
