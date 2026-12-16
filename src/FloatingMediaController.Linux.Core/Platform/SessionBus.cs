using FloatingMediaController.Infrastructure;
using Tmds.DBus.Protocol;

namespace FloatingMediaController.Platform;

/// <summary>The session bus address, or null when there is none.</summary>
internal static class SessionBus
{
    /// <summary>
    /// <see cref="DBusAddress.Session"/> without its exceptions. Without $DBUS_SESSION_BUS_ADDRESS it looks for the
    /// bus through X11 and the machine id, and an empty /etc/machine-id (as in Arch and openSUSE containers) makes it
    /// throw. The widget then runs without the bus: no MPRIS players, tray or portal.
    /// </summary>
    public static string? Address => Find(static () => DBusAddress.Session);

    internal static string? Find(Func<string?> lookup)
    {
        try
        {
            return lookup();
        }
        catch (Exception ex)
        {
            Log.Info($"No D-Bus session bus address ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }
}
