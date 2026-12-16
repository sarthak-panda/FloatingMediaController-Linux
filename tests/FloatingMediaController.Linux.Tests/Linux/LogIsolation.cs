using System.Runtime.CompilerServices;
using FloatingMediaController.Infrastructure;

namespace FloatingMediaController.Tests.Linux;

internal static class LogIsolation
{
    /// <summary>
    /// Tests log to a temporary directory, never to the user's ~/.local/state, and see temporary config and
    /// state directories: a view model reads (and may rewrite) the autostart entry in ~/.config/autostart.
    /// </summary>
    [ModuleInitializer]
    internal static void Initialize()
    {
        var root = Path.Combine(Path.GetTempPath(), "fmc-test-" + Environment.ProcessId);
        Log.Directory = Path.Combine(root, "logs");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(root, "config"));
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Combine(root, "state"));
    }
}
