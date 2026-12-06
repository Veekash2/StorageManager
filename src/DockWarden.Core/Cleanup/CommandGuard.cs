namespace DockWarden.Core.Cleanup;

/// <summary>
/// Last line of defence: the only docker commands that may change state. Anything else (force flags,
/// `system prune`, `volume prune`, removing a volume through a plan, ...) is refused before it runs.
/// </summary>
public static class CommandGuard
{
    public static bool IsAllowed(IReadOnlyList<string> args, out string why)
    {
        why = "";
        string[] a = [.. args];
        if (a.Any(x => x is "--force" or "--volumes" or "-v" or "-a" or "--all"))
        {
            why = "force, volume or 'all' flags are never allowed";
            return false;
        }
        switch (a)
        {
            case ["container", "rm", var id] when IsPlainArg(id):
                return true;
            case ["image", "rm", .. var refs] when refs.Length > 0 && refs.All(IsPlainArg) && !refs.Contains("-f"):
                return true;
            case ["builder", "prune", "-f", "--max-used-space" or "--keep-storage", var n] when long.TryParse(n, out var b) && b > 0:
                return true; // here -f only skips the y/N prompt
            case ["volume", "rm", var name] when IsPlainArg(name):
                return true; // only reachable from the manual volume dialog
            default:
                why = "not an allowed cleanup command";
                return false;
        }
    }

    public static void EnsureAllowed(IReadOnlyList<string> args)
    {
        if (!IsAllowed(args, out var why))
            throw new InvalidOperationException($"Blocked: docker {string.Join(' ', args)} ({why})");
    }

    private static bool IsPlainArg(string s) => s.Length > 0 && !s.StartsWith('-');
}
