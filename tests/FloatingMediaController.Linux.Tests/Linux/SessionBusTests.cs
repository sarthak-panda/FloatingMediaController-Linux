using FloatingMediaController.Platform;
using Xunit;

namespace FloatingMediaController.Tests.Linux;

public class SessionBusTests
{
    [Fact]
    public void A_failed_lookup_means_no_bus()
    {
        // As Tmds.DBus.Protocol throws with an empty /etc/machine-id and no $DBUS_SESSION_BUS_ADDRESS.
        Assert.Null(SessionBus.Find(() => "".Substring(0, 32)));
    }

    [Fact]
    public void A_found_address_is_returned()
    {
        Assert.Equal("unix:path=/run/user/1000/bus", SessionBus.Find(() => "unix:path=/run/user/1000/bus"));
        Assert.Null(SessionBus.Find(() => null));
    }
}
