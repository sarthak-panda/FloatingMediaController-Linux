namespace FloatingMediaController.Platform;

/// <summary>What /proc tells about a process.</summary>
/// <param name="SandboxAppId">"com.spotify.Client" for a Flatpak app, "snap.firefox" for a Snap, else null.</param>
internal sealed record ProcessFacts(uint Pid, uint ParentPid, string? Comm, string? Exe, string? SandboxAppId);

/// <summary>Read access to processes; an interface so matching can be tested with fixtures.</summary>
internal interface IProcessTree
{
    ProcessFacts? Get(uint pid);
}

internal static class ProcessTreeExtensions
{
    /// <summary>True when <paramref name="pid"/> is <paramref name="ancestor"/> or one of its descendants.</summary>
    public static bool IsSameOrDescendant(this IProcessTree tree, uint pid, uint ancestor)
    {
        if (pid == 0 || ancestor == 0)
            return false;

        for (var depth = 0; depth < 64 && pid > 1; depth++)
        {
            if (pid == ancestor)
                return true;
            var facts = tree.Get(pid);
            if (facts is null || facts.ParentPid == pid)
                return false;
            pid = facts.ParentPid;
        }

        return false;
    }
}

/// <summary>Reads /proc. Nothing is cached: PIDs are reused, and callers ask rarely (on audio or player changes).</summary>
internal sealed class ProcFs : IProcessTree
{
    public static ProcFs Instance { get; } = new();

    public ProcessFacts? Get(uint pid)
    {
        if (pid == 0)
            return null;

        var dir = $"/proc/{pid}";
        var stat = Read(dir, "stat");
        if (stat is null)
            return null;

        // "pid (comm) state ppid …": comm may contain spaces and ')' itself, so parse after the last ')'.
        uint ppid = 0;
        var close = stat.LastIndexOf(')');
        if (close > 0 && close + 2 < stat.Length)
        {
            var rest = stat[(close + 2)..].Split(' ');
            if (rest.Length > 1)
                uint.TryParse(rest[1], out ppid);
        }

        string? exe = null;
        try
        {
            exe = new FileInfo(Path.Combine(dir, "exe")).LinkTarget; // unreadable for other users' processes
        }
        catch
        {
            // Gone, or not ours.
        }

        if (exe is not null && exe.EndsWith(" (deleted)", StringComparison.Ordinal))
            exe = exe[..^10]; // updated on disk while running

        return new ProcessFacts(pid, ppid, Read(dir, "comm")?.Trim(), exe, SandboxAppId(Read(dir, "cgroup")));
    }

    private static string? Read(string dir, string file)
    {
        try
        {
            return File.ReadAllText(Path.Combine(dir, file));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Flatpak and Snap run each app in a systemd scope named after it:
    /// "app-flatpak-com.spotify.Client-12345.scope" and "snap.firefox.firefox-1f2e….scope".
    /// </summary>
    internal static string? SandboxAppId(string? cgroup)
    {
        if (cgroup is null)
            return null;

        foreach (var part in cgroup.Split('/', '\n'))
        {
            if (part.StartsWith("app-flatpak-", StringComparison.Ordinal) && part.EndsWith(".scope", StringComparison.Ordinal))
            {
                var id = part["app-flatpak-".Length..^".scope".Length];
                var dash = id.LastIndexOf('-');
                return dash > 0 ? id[..dash] : id;
            }

            if (part.StartsWith("snap.", StringComparison.Ordinal))
            {
                var pieces = part.Split('.');
                if (pieces.Length > 2 && pieces[1].Length > 0)
                    return "snap." + pieces[1];
            }
        }

        return null;
    }
}
