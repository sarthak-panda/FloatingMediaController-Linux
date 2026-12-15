using AudioProbe;

// Phase 0 probe: can Linux give the widget what GSMTC + Core Audio give it on Windows?
//
//   audioprobe report                      desktop, MPRIS players, audio streams, sinks, matching, tray, shortcuts
//   audioprobe mpris <bus> <PlayPause|Play|Pause|Next|Previous>
//   audioprobe seek <bus> <seconds>        absolute seek through SetPosition
//   audioprobe volume <streamIndex> <0..1> per-stream volume, balance kept
//   audioprobe mute <streamIndex> <on|off>
//   audioprobe move <streamIndex> <sinkIndex>
//   audioprobe watch <seconds>             print MPRIS and PulseAudio events as they arrive

var cmd = args.Length > 0 ? args[0] : "report";
try
{
    switch (cmd)
    {
        case "report": await Report(); break;
        case "mpris":
        {
            using var m = await Mpris.ConnectAsync();
            await m.CallAsync(args[1], args[2]);
            Console.WriteLine($"ok: {args[2]} → {args[1]}");
            break;
        }
        case "seek":
        {
            using var m = await Mpris.ConnectAsync();
            var p = await m.ReadPlayerAsync(args[1]);
            if (p.TrackId == null) { Console.WriteLine("player has no mpris:trackid; using relative Seek"); await m.SeekAsync(args[1], TimeSpan.FromSeconds(double.Parse(args[2])) - (p.Position ?? TimeSpan.Zero)); }
            else await m.SetPositionAsync(args[1], p.TrackId, TimeSpan.FromSeconds(double.Parse(args[2])));
            Console.WriteLine("ok: seek sent");
            break;
        }
        case "volume":
        {
            using var pa = PulseClient.Connect(TimeSpan.FromSeconds(5));
            Console.WriteLine(pa.SetStreamLevel(uint.Parse(args[1]), double.Parse(args[2])) ? "ok" : "failed");
            break;
        }
        case "mute":
        {
            using var pa = PulseClient.Connect(TimeSpan.FromSeconds(5));
            Console.WriteLine(pa.SetStreamMute(uint.Parse(args[1]), args[2] == "on") ? "ok" : "failed");
            break;
        }
        case "move":
        {
            using var pa = PulseClient.Connect(TimeSpan.FromSeconds(5));
            Console.WriteLine(pa.MoveStream(uint.Parse(args[1]), uint.Parse(args[2])) ? "ok" : "failed");
            break;
        }
        case "watch": await Watch(TimeSpan.FromSeconds(args.Length > 1 ? double.Parse(args[1]) : 10)); break;
        default: Console.Error.WriteLine($"unknown command {cmd}"); return 2;
    }
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"error: {e.GetType().Name}: {e.Message}");
    return 1;
}

static async Task Report()
{
    var d = Desktop.Detect();
    Console.WriteLine("== Desktop");
    Console.WriteLine($"session={d.SessionType} desktop={d.CurrentDesktop} compositor={d.Compositor ?? "?"} wayland={d.HasWaylandDisplay} x11={d.HasX11Display}");

    using var m = await Mpris.ConnectAsync();
    var players = new List<MprisPlayer>();
    Console.WriteLine("\n== MPRIS players");
    foreach (var name in await m.ListPlayerNamesAsync())
    {
        try
        {
            var p = await m.ReadPlayerAsync(name);
            players.Add(p);
            var proc = p.ProcessId is { } pid ? Desktop.Proc(pid) : null;
            Console.WriteLine($"{p.BusName}  pid={p.ProcessId} comm={proc?.Comm} sandbox={proc?.SandboxAppId ?? "-"}");
            Console.WriteLine($"   identity={p.Identity} desktopEntry={p.DesktopEntry} status={p.Status}");
            Console.WriteLine($"   title={p.Title} artist={p.Artist} art={p.ArtUrl}");
            Console.WriteLine($"   position={p.Position} length={p.Length} rate={p.Rate} track={p.TrackId}");
            Console.WriteLine($"   can: play={p.CanPlay} pause={p.CanPause} next={p.CanGoNext} prev={p.CanGoPrevious} seek={p.CanSeek} control={p.CanControl}");
        }
        catch (Exception e) { Console.WriteLine($"{name}: unreadable ({e.Message})"); }
    }
    if (players.Count == 0) Console.WriteLine("(none)");

    Console.WriteLine("\n== Audio (libpulse)");
    IReadOnlyList<PulseStream> streams = Array.Empty<PulseStream>();
    try
    {
        using var pa = PulseClient.Connect(TimeSpan.FromSeconds(5));
        var server = pa.Server();
        Console.WriteLine($"server={server.Name} {server.Version} defaultSink={server.DefaultSink}");
        foreach (var s in pa.Sinks())
            Console.WriteLine($"sink #{s.Index} {s.Name} \"{s.Description}\" level={s.Level:P0} muted={s.Muted}{(s.Name == server.DefaultSink ? " (default)" : "")}");
        streams = pa.Streams();
        foreach (var s in streams)
            Console.WriteLine($"stream #{s.Index} sink={s.SinkIndex} pid={s.ProcessId} binary={s.Binary} app=\"{s.AppName}\" icon={s.IconName} role={s.Role ?? "-"} flatpak={s.FlatpakId ?? "-"} name=\"{s.Name}\" level={s.Level:P0} muted={s.Muted} corked={s.Corked} ch={s.Channels}");
        if (streams.Count == 0) Console.WriteLine("(no streams)");
    }
    catch (Exception e) { Console.WriteLine($"unavailable: {e.Message}"); }

    Console.WriteLine("\n== Matching (MPRIS player ↔ audio streams)");
    foreach (var p in players)
    {
        var matched = Match(p, streams).ToList();
        Console.WriteLine($"{p.BusName} → {(matched.Count == 0 ? "no stream" : string.Join(", ", matched.Select(x => $"#{x.Stream.Index} by {x.How}")))}");
    }

    Console.WriteLine("\n== Desktop services");
    Console.WriteLine("tray: " + await Desktop.TrayStatusAsync(m.Bus));
    Console.WriteLine("global shortcut: " + await Desktop.GlobalShortcutsStatusAsync(m.Bus));
}

static IEnumerable<(PulseStream Stream, string How)> Match(MprisPlayer p, IReadOnlyList<PulseStream> streams)
{
    var proc = p.ProcessId is { } pid ? Desktop.Proc(pid) : null;
    foreach (var s in streams)
    {
        if (p.ProcessId is { } ppid && s.ProcessId is { } spid)
        {
            if (spid == ppid) { yield return (s, "pid"); continue; }
            if (Desktop.IsSameOrDescendant(spid, ppid)) { yield return (s, "child pid"); continue; }
        }
        if (proc?.SandboxAppId != null && string.Equals(proc.SandboxAppId, s.FlatpakId, StringComparison.OrdinalIgnoreCase)) { yield return (s, "sandbox app id"); continue; }
        if (p.DesktopEntry != null && (string.Equals(p.DesktopEntry, s.IconName, StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(p.DesktopEntry, s.Binary, StringComparison.OrdinalIgnoreCase))) { yield return (s, "desktop entry"); continue; }
        if (proc?.Comm != null && string.Equals(proc.Comm, s.Binary, StringComparison.Ordinal)) { yield return (s, "binary"); continue; }
    }
}

static async Task Watch(TimeSpan duration)
{
    using var m = await Mpris.ConnectAsync();
    var start = DateTime.UtcNow;
    void Log(string s) => Console.WriteLine($"[{(DateTime.UtcNow - start).TotalSeconds,6:F2}s] {s}");
    await m.WatchAsync(s => Log("mpris " + s));
    using var pa = PulseClient.Connect(TimeSpan.FromSeconds(5));
    pa.Event += (what, idx) => Log($"pulse {what} #{idx}");
    pa.Subscribe();
    Log("watching");
    await Task.Delay(duration);
}
