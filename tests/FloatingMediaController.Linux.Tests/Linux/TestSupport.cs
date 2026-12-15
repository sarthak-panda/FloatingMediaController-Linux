using FloatingMediaController.Platform;
using FloatingMediaController.Services;

namespace FloatingMediaController.Tests.Linux;

/// <summary>A process tree from fixture data.</summary>
internal sealed class FakeTree : IProcessTree
{
    private readonly Dictionary<uint, ProcessFacts> _facts = new();

    public FakeTree Add(uint pid, uint parent, string exe, string? sandbox = null)
    {
        _facts[pid] = new ProcessFacts(pid, parent, Path.GetFileName(exe), exe, sandbox);
        return this;
    }

    public ProcessFacts? Get(uint pid) => _facts.GetValueOrDefault(pid);
}

/// <summary>A temporary directory, deleted afterwards.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir() => Directory.CreateDirectory(Path);

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fmc-test-" + Guid.NewGuid().ToString("N"));

    public string Write(string relative, string content)
    {
        var full = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public string Touch(string relative) => Write(relative, string.Empty);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, true);
        }
        catch (IOException)
        {
        }
    }
}

internal static class Fixtures
{
    public static AudioSessionSnapshot Stream(uint pid, string name, string? sandbox = null, string? icon = null, string? app = null, bool verified = true) =>
        new($"pa:{pid}{name}", pid, name, sandbox, null, 1f, false, true, app, icon, null, "speakers", verified);

    public static MprisPlayer Player(string bus, uint pid, string? processName, string appId, string? sandbox = null, string? desktop = null) =>
        new(new MediaSessionSnapshot("mpris:" + bus, appId, "Title", "Artist", true, true, null), "org.mpris.MediaPlayer2." + bus, ":1.42",
            pid, processName, sandbox, null, null, desktop, null);
}
