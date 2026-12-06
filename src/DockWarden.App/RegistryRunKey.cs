using DockWarden.Core.Policy;
using Microsoft.Win32;

namespace DockWarden.App;

internal sealed class RegistryRunKey : IRunKey
{
    private const string Path = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? Get(string name)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Path, writable: false);
        return k?.GetValue(name) as string;
    }

    public void Set(string name, string value)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Path, writable: true);
        k.SetValue(name, value, RegistryValueKind.String);
    }

    public void Delete(string name)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Path, writable: true);
        k?.DeleteValue(name, throwOnMissingValue: false);
    }
}
