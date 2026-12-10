namespace DockWarden.Core.Policy;

/// <summary>HKCU\Software\Microsoft\Windows\CurrentVersion\Run, abstracted for tests.</summary>
public interface IRunKey
{
    string? Get(string name);
    void Set(string name, string value);
    void Delete(string name);
}

/// <summary>"Start at login": a per-user Run entry pointing at this exe. No admin needed.</summary>
public sealed class StartupRegistration(IRunKey key, string exePath)
{
    public const string ValueName = "DockWarden";

    public string Command => $"\"{exePath}\"";

    public bool IsEnabled => key.Get(ValueName) is not null;

    public void Enable() => key.Set(ValueName, Command);

    public void Disable()
    {
        if (IsEnabled) key.Delete(ValueName);
    }

    /// <summary>
    /// First run: turn start at login on, once. Returns true when it was switched on now.
    /// After that the user's choice in Settings stands, even if they turn it off.
    /// </summary>
    public bool EnableByDefaultOnce(bool alreadyApplied)
    {
        if (alreadyApplied || IsEnabled) return false;
        Enable();
        return true;
    }

    /// <summary>If the exe was moved, point the existing entry at the new location. Returns true if it changed.</summary>
    public bool RepairPathIfMoved()
    {
        var current = key.Get(ValueName);
        if (current is null || string.Equals(current, Command, StringComparison.OrdinalIgnoreCase)) return false;
        key.Set(ValueName, Command);
        return true;
    }
}
