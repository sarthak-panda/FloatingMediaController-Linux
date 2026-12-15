using System.Runtime.CompilerServices;
using FloatingMediaController.Infrastructure;

namespace FloatingMediaController.Tests.Linux;

internal static class LogIsolation
{
    /// <summary>Tests log to a temporary directory, never to the user's ~/.local/state.</summary>
    [ModuleInitializer]
    internal static void Initialize() => Log.Directory = Path.Combine(Path.GetTempPath(), "fmc-test-logs");
}
