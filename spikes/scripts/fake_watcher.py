# Minimal org.kde.StatusNotifierWatcher, standing in for KDE / Waybar / GNOME's AppIndicator extension.
# Logs each item that registers, then reads its properties and menu like a tray host would.
import sys, gi
gi.require_version('Gio', '2.0')
from gi.repository import Gio, GLib
XML = """<node><interface name="org.kde.StatusNotifierWatcher">
<method name="RegisterStatusNotifierItem"><arg type="s" direction="in"/></method>
<method name="RegisterStatusNotifierHost"><arg type="s" direction="in"/></method>
<property name="RegisteredStatusNotifierItems" type="as" access="read"/>
<property name="IsStatusNotifierHostRegistered" type="b" access="read"/>
<property name="ProtocolVersion" type="i" access="read"/>
<signal name="StatusNotifierItemRegistered"><arg type="s"/></signal>
</interface></node>"""
items = []
bus = Gio.bus_get_sync(Gio.BusType.SESSION)
def inspect(service, path):
    try:
        props = bus.call_sync(service, path, 'org.freedesktop.DBus.Properties', 'GetAll',
                              GLib.Variant('(s)', ('org.kde.StatusNotifierItem',)), None, 0, 3000, None).unpack()[0]
        pix = props.get('IconPixmap') or []
        print(f"[tray] item props: Id={props.get('Id')} Title={props.get('Title')} Status={props.get('Status')} "
              f"ToolTip={props.get('ToolTip', ('',[],'',''))[2]!r} IconPixmap={[(w,h) for w,h,_ in pix]} Menu={props.get('Menu')}", flush=True)
        menu = props.get('Menu')
        if menu:
            layout = bus.call_sync(service, menu, 'com.canonical.dbusmenu', 'GetLayout',
                                   GLib.Variant('(iias)', (0, -1, [])), None, 0, 3000, None).unpack()
            labels = [c[1].get('label') for c in layout[1][2]]
            print(f"[tray] menu items: {labels}", flush=True)
    except Exception as e:
        print(f"[tray] inspect failed: {e}", flush=True)
    return False
def on_call(conn, sender, path, iface, method, params, inv):
    if method == 'RegisterStatusNotifierItem':
        arg = params.unpack()[0]
        service, objpath = (sender, arg) if arg.startswith('/') else (arg, '/StatusNotifierItem')
        items.append(f"{service}{objpath}")
        print(f"[tray] RegisterStatusNotifierItem from {sender}: {arg}", flush=True)
        conn.emit_signal(None, '/StatusNotifierWatcher', 'org.kde.StatusNotifierWatcher', 'StatusNotifierItemRegistered', GLib.Variant('(s)', (items[-1],)))
        GLib.timeout_add(800, inspect, service, objpath)
    inv.return_value(None)
def on_get(conn, sender, path, iface, prop):
    return {'RegisteredStatusNotifierItems': GLib.Variant('as', items),
            'IsStatusNotifierHostRegistered': GLib.Variant('b', True),
            'ProtocolVersion': GLib.Variant('i', 0)}[prop]
node = Gio.DBusNodeInfo.new_for_xml(XML)
bus.register_object('/StatusNotifierWatcher', node.interfaces[0], on_call, on_get, None)
Gio.bus_own_name_on_connection(bus, 'org.kde.StatusNotifierWatcher', 0, lambda *a: print('[tray] watcher ready', flush=True), None)
GLib.MainLoop().run()
