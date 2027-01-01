using System.Diagnostics;
using BonelabServerBrowser.Fusion;
using FusionDedicated.Protocol;
using FusionDedicated.Server.Audit;
using FusionDedicated.Server.Safety;
using Steamworks;

namespace FusionDedicated.Server;

public sealed record ServerLogEntry(DateTime At, string Level, string Message);

/// <summary>
/// A headless Fusion host: accepts connections, runs the join handshake, allocates
/// IDs and relays traffic between clients.
///
/// It deliberately never takes ownership of an entity. In Fusion only an entity's
/// owner simulates it, so a server that owns nothing needs no physics at all, it
/// only has to remember what exists so late joiners can be caught up.
/// </summary>
public sealed class FusionServer : IDisposable
{
    public ServerConfig Config { get; }

    public PlayerRegistry Players { get; } = new();
    public EntityRegistry Entities { get; } = new();

    public DateTime StartedAt { get; } = DateTime.UtcNow;

    public SpawnGuard Guard { get; }
    public ResourceMonitor Resources { get; } = new();

    public long PacketsIn { get; private set; }
    public long PacketsOut { get; private set; }
    public long BytesIn { get; private set; }
    public long BytesOut { get; private set; }

    /// <summary>Sends Steam refused, which count toward neither PacketsOut nor BytesOut.</summary>
    public long SendsRefused { get; private set; }

    /// <summary>Refused reliable messages that went out on a later try.</summary>
    public long SendsRetried { get; private set; }

    /// <summary>Refused reliable messages dropped because a player's retry queue was full.</summary>
    public long RetriesDropped { get; private set; }

    /// <summary>Retries Steam refused again, counted apart from the traffic that was refused first time.</summary>
    public long RetriesRefused { get; private set; }

    /// <summary>Poses not sent to a player whose send buffer was over the limit, and what they weighed.</summary>
    public long PosesShed { get; private set; }

    public long PosesShedBytes { get; private set; }

    private readonly ISocketTransport _transport;

    private readonly List<ServerLogEntry> _log = new();
    private readonly object _logLock = new();

    private BlocklistEvaluator _blocklist = new(new HashSet<string>(StringComparer.Ordinal));
    private SpawnRateLimiter _rateLimiter = new(0);
    private RefusalGuard _refusals = new(0, TimeSpan.FromSeconds(5));
    private NicknameGuard _nicknames = new(0, Array.Empty<string>());
    private readonly MessageBudget _budget;
    private readonly HitBudget _hits;
    private readonly FlightCheck _flight;
    private readonly AvatarStrikes _avatarStrikes;

    /// <summary>Caps LogRpc at 30 lines a second overall; the smallId key is unused, there is only ever the one line of traffic.</summary>
    private readonly SpawnRateLimiter _rpcLogLimiter = new(30);

    public FusionServer(ServerConfig config, ISocketTransport? transport = null)
    {
        _transport = transport ?? new SteamSocketTransport(message => Log("ERROR", $"Failed to read a packet: {message}"));
        Config = config;
        _voiceGate = new VoiceGate(config);
        Players.MaxPlayers = config.MaxPlayers;
        Entities.Capacity = config.MaxEntities;
        Entities.Clock = () => Clock();
        Entities.DescribePlayer = id => Players.Get(id) is { } p ? $"{p.DisplayName} ({p.PlatformId})" : $"player {id}";
        Guard = new SpawnGuard(config);
        _budget = new MessageBudget(config);
        _hits = new HitBudget(config);
        _flight = new FlightCheck(config);
        _avatarStrikes = new AvatarStrikes(config);
        _refusals = new RefusalGuard(config.RefusalKickPerSecond, TimeSpan.FromSeconds(5));

        // A prop's saved variables go with it, or a busy level fills the cache and
        // newer props stop being replayed to anybody who joins.
        Entities.Removed += id => _rpcVariables.ForgetEntity(id);
        Entities.Removed += id =>
        {
            foreach (var hidden in _keptHidden.Values)
            {
                hidden.Remove(id);
            }
        };

        // Nobody holds a prop that has gone.
        Entities.Removed += id => _grabs.ForgetEntity(id);

        Entities.Removed += id => _seats.ForgetEntity(id);
        Entities.Removed += id =>
        {
            lock (_seatLock)
            {
                _everSeated.Remove(id);
            }
        };
        Entities.Removed += ForgetAttachments;

        _seatRefusals = new SeatRefusals(() => Clock(), () => Config.SeatRefusalCooldownSeconds);
        Entities.Removed += id => _seatRefusals.ForgetEntity(id);

        // A removed id can be handed out again, so its throttle history must not linger.
        Entities.Removed += id => _poseLog.Forget(id);
        Entities.Removed += id => _thinning.ForgetEntity(id);

        Entities.Removed += DropConstraintsHolding;

        _confirmations = new OwnershipConfirmations(() => Clock());
        Entities.Removed += id => _confirmations.ForgetEntity(id);

        _ownershipHold = new OwnershipHold(() => Clock(), () => Config.OwnershipHoldMilliseconds);
        Entities.Removed += id => _ownershipHold.ForgetEntity(id);

        _holdAnswers = new OwnershipConfirmations(() => Clock());
        Entities.Removed += id => _holdAnswers.ForgetEntity(id);

        _seatedPoseHold = new OwnershipHold(() => Clock(), () => Config.OwnershipHoldMilliseconds);
        Entities.Removed += id => _seatedPoseHold.ForgetEntity(id);

        _recentRemovals = new RecentRemovals(() => Clock());
        Entities.Removed += id => _recentRemovals.Note(id);

        _removedLately = new RecentRemovals(() => Clock(), TimeSpan.FromMinutes(2));
        Entities.Removed += id => _removedLately.Note(id);

        _removedThisLevel = new RecentRemovals(() => Clock(), TimeSpan.FromMinutes(30));
        Entities.Removed += NoteRemovedThisLevel;

        _ghosts = new GhostProbe(() => Clock());

        // Plugins hear what left, who owned it and why, for refunds and records of their own.
        Entities.RemovedWith += (entity, reason) => Plugins?.Removed.Notify(new Plugins.RemovedEvent(
            entity.Id, entity.Barcode,
            _carriedBy.TryGetValue(entity.Id, out ulong leaver) ? leaver
                : entity.OwnerSmallId is { } small ? Players.Get(small)?.PlatformId ?? 0UL : 0UL,
            reason));

        _catchup = new CatchupOutbox(() => Config.CatchupMessagesPerSecond, () => Clock(),
            (player, message, reliable) =>
            {
                // A message handed to a connection that is already behind could be dropped from
                // the retry queue, and nothing asks for catch-up twice, so it waits in the outbox
                // instead, which is allowed to be as long as the join needs.
                if (_retry.Waiting(player.Connection.m_HSteamNetConnection) > 0)
                {
                    return false;
                }

                SendTo(player.Connection, message, reliable);
                return true;
            },
            warn: message => Log("WARN", message));
    }

    public void Start()
    {
        _transport.Start(OnConnecting, HandleDisconnect);

        RebuildBlocklist();

        foreach (string avatarSetting in AvatarStatsCheck.SettingWarnings(Config))
        {
            Log("WARN", avatarSetting);
        }

        Log("INFO", $"Relay socket listening as SteamID {_transport.LocalSteamId}");
    }

    public SafetyListStore? SafetyLists { get; set; }

    /// <summary>When set, takes precedence over the config permission list.</summary>
    public Ranks.RankStore? Ranks { get; set; }

    /// <summary>The owner's editable blocklist.json, when present.</summary>
    public BlocklistStore? Blocklist { get; set; }

    /// <summary>Props that outlive a restart, when the file is in use.</summary>
    public Props.PersistentPropStore? Props { get; set; }

    /// <summary>Plugin events, when a host is running. Null means no plugins.</summary>
    public Plugins.PluginEvents? Plugins { get; set; }

    /// <summary>Module tags plugins have claimed, when a host is running.</summary>
    public Plugins.PluginModules? PluginModules { get; set; }

    /// <summary>
    /// The RPC surface plugins read and write through. Set by the host, along with
    /// the sender that turns a plugin's call into a message.
    /// </summary>
    public FusionDedicated.Plugins.PluginRpc? PluginRpc { get; set; }

    /// <summary>Records module messages nothing handled, for writing a plugin against.</summary>
    public Plugins.ModuleInspector ModuleInspector { get; } = new();

    /// <summary>When set, bans.json is authoritative over the config ban list.</summary>
    public Bans.BanStore? BanList { get; set; }

    /// <summary>Voice mutes, for this session only.</summary>
    public MuteList Mutes { get; } = new();

    /// <summary>Members-only door. Off unless the operator turns it on.</summary>
    public Whitelist? Members { get; set; }

    /// <summary>Record of who was moderated and how.</summary>
    public AuditLog? AuditTrail { get; set; }

    public void RebuildBlocklist()
    {
        var file = Blocklist?.Current;

        _blocklist = new BlocklistEvaluator(
            new HashSet<string>(Config.BlacklistedBarcodes, StringComparer.Ordinal),
            Config.GlobalListsEnabled ? SafetyLists?.Mods : null,
            Config.ModCatalog
                .Where(m => m.ModId > 0)
                .GroupBy(m => m.Barcode)
                .ToDictionary(g => g.Key, g => g.First().ModId, StringComparer.Ordinal),
            file,
            Config.ExtendedProtection,
            Config.AllowExplosions);

        var limits = ExtendedLimits.Resolve(Config.ExtendedProtection, file);

        // Adjusted rather than replaced. This runs on every join, leave and kick,
        // and a new object each time threw away what everybody had spent, so the
        // per-second spawn cap reset for the whole server whenever anybody came
        // or went.
        _rateLimiter.SetLimit(limits.MaxSpawnsPerSecond);
        _nicknames.SetLimits(limits.MaxNicknameChangesPerMinute, limits.ReservedNicknames);
    }

    public void Dispose()
    {
        _logFile?.Dispose();
        _transport.Dispose();
    }

    // ---- logging ----

    public IReadOnlyList<ServerLogEntry> RecentLog(int count = 200)
    {
        lock (_logLock)
        {
            return _log.TakeLast(count).ToList();
        }
    }

    private StreamWriter? _logFile;
    private DateTime _logFileDay = DateTime.MinValue;

    /// <summary>
    /// Appends to a dated file the server owns. stdout is redirected by the start
    /// command with '>', so that copy is wiped on every relaunch; this one is not.
    /// </summary>
    private void WriteToFile(ServerLogEntry entry)
    {
        try
        {
            var day = entry.At.Date;

            if (_logFile == null || day != _logFileDay)
            {
                _logFile?.Dispose();

                string dir = Path.IsPathRooted(Config.LogDirectory)
                    ? Config.LogDirectory
                    : Path.Combine(AppContext.BaseDirectory, Config.LogDirectory);

                Directory.CreateDirectory(dir);

                _logFile = new StreamWriter(
                    Path.Combine(dir, $"server-{day:yyyy-MM-dd}.log"), append: true)
                {
                    AutoFlush = true,
                };

                _logFileDay = day;
            }

            _logFile.WriteLine($"[{entry.At.ToLocalTime():HH:mm:ss}] {entry.Level,-5} {entry.Message}");
        }
        catch
        {
            // Logging must never be able to take the server down.
        }
    }

    /// <param name="console">
    /// False for lines that arrive too often to read, such as every hit landed.
    /// They still reach the panel and the log file.
    /// </param>
    public void Log(string level, string message, bool console = true)
    {
        var entry = new ServerLogEntry(DateTime.UtcNow, level, message);

        lock (_logLock)
        {
            _log.Add(entry);

            if (_log.Count > 2000)
            {
                _log.RemoveRange(0, 500);
            }

            WriteToFile(entry);
        }

        if (!console)
        {
            return;
        }

        var colour = level switch
        {
            "ERROR" => ConsoleColor.Red,
            "WARN" => ConsoleColor.Yellow,
            "JOIN" => ConsoleColor.Green,
            "LEAVE" => ConsoleColor.Magenta,
            _ => ConsoleColor.Gray,
        };

        Console.ForegroundColor = colour;
        Console.WriteLine($"[{entry.At:HH:mm:ss}] {level,-5} {message}");
        Console.ResetColor();
    }

    // ---- connection lifecycle ----

    private void OnConnecting(HSteamNetConnection connection)
    {
        if (Players.IsFull)
        {
            Log("WARN", $"Refused a connection: server is full ({Players.Count}/{Players.MaxPlayers})");
            CloseConnection(connection, "Server full");
            return;
        }

        _transport.Accept(connection);

        Log("INFO", $"Transport connected (conn {connection.m_HSteamNetConnection}), awaiting ConnectionRequest");

        WatchForJoinRequest(connection);
    }

    private static readonly TimeSpan JoinRequestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>When each accepted connection that has not asked to join yet was accepted.</summary>
    private readonly Dictionary<uint, DateTime> _awaitingRequest = new();

    private void WatchForJoinRequest(HSteamNetConnection connection)
    {
        uint handle = connection.m_HSteamNetConnection;
        var acceptedAt = Clock();

        _awaitingRequest[handle] = acceptedAt;

        Defer(JoinRequestTimeout, () =>
        {
            // Steam reuses handles, so only the connection this timer was started for is closed.
            if (!_awaitingRequest.TryGetValue(handle, out var waitingSince) || waitingSince != acceptedAt)
            {
                return;
            }

            _awaitingRequest.Remove(handle);
            CloseConnection(connection, "Never asked to join");
            Log("WARN", $"Closed a connection that never asked to join (conn {handle})");
        });
    }

    private void HandleDisconnect(HSteamNetConnection connection, string reason)
    {
        _awaitingRequest.Remove(connection.m_HSteamNetConnection);

        if (Players.Remove(connection) is { } player)
        {
            Depart(player, reason);
        }
    }

    /// <summary>
    /// Everything that has to happen when somebody is no longer here.
    ///
    /// Separate from the disconnect callback because a kick never reaches that
    /// callback: Steam does not raise one for a connection the server closes
    /// itself, only for one the peer closes or that faults. So a kicked or banned
    /// player was removed from their own game and left standing in everybody
    /// else's, holding entities nobody could clean up.
    ///
    /// Safe to reach twice. The peer's own close arrives moments later, and by
    /// then they are already out of the register, so this does not run again.
    /// </summary>
    /// <param name="announce">
    /// What the other clients are told, which is never the reason.
    ///
    /// The reason a socket closed is a Steam string like "Closing Connection",
    /// and the reason for a kick is whatever an operator typed: ban reasons name
    /// alt accounts and other servers and are nobody else's business. Both are
    /// for the log. Everybody else gets a plain sentence.
    /// </param>
    private void Depart(ConnectedPlayer player, string reason, string? announce = null)
    {
        Log("LEAVE", $"{player.DisplayName} left (SmallID {player.SmallId}, Steam {player.PlatformId}), {reason}");

        // A drop nobody chose leaves only this to say what reached them last.
        if ((reason == "Closing Connection" || IsFault(reason))
            && _outbound.Summary(player.Connection.m_HSteamNetConnection, Clock(), NameOfTag) is { } reached)
        {
            Log("INFO", $"What reached {player.DisplayName} in their last {OutboundTrail.Window.TotalSeconds:0} s: {reached}");
        }

        _outbound.Forget(player.Connection.m_HSteamNetConnection);

        Plugins?.Left.Notify(new Plugins.LeaveEvent(player.PlatformId, player.DisplayName));

        NoteDeparture(player.DisplayName, reason);

        Guard.Forget(player.SmallId);
        _dupes.Forget(player.SmallId);
        _rateLimiter.Forget(player.SmallId);
        _budget.Forget(player.SmallId);
        _hits.Forget(player.SmallId);
        _flight.Forget(player.SmallId);
        _avatarStrikes.Forget(player.SmallId);
        _thinning.ForgetPlayer(player.SmallId);
        _voiceProxies.Forget(player.SmallId);
        _voiceGate.Forget(player.SmallId);
        _explosions.Forget(player.SmallId);

        foreach (var key in _leftoverTold.Keys.Where(k => k.Player == player.SmallId).ToList())
        {
            _leftoverTold.Remove(key);
        }
        _keptHidden.Remove(player.SmallId);
        _retry.Forget(player.Connection.m_HSteamNetConnection);
        _congestionLog.Remove(player.SmallId);
        _refusals.Forget(player.SmallId);
        _nicknames.Forget(player.SmallId);
        _ownershipRefusalLog.Remove(player.SmallId);
        _brokenPoseLog.Remove(player.SmallId);
        _seatRefusalLog.Remove(player.SmallId);
        _holdRefusalLog.Remove(player.SmallId);
        _confirmations.ForgetPlayer(player.SmallId);
        _holdAnswers.ForgetPlayer(player.SmallId);
        _catchup.Forget(player.SmallId);
        _ghosts.Depart(player.SmallId);

        // Fusion sends no egress for a leaver, so the others would see them frozen in the seat.
        // Sent before the disconnect, while their clients still know who the rider is.
        if (_seats.SeatOf(player.SmallId) is { } seat)
        {
            Broadcast(FusionProtocol.BuildSeat(player.SmallId, seat.EntityId, seat.Index, ingress: false),
                reliable: true, except: player.SmallId);
        }

        SeatForgetRider(player.SmallId);
        _seatRefusals.ForgetRider(player.SmallId);

        // Small ids are reused, so the next holder of this one is a different
        // person with a different set of mods and has never been asked anything.
        _askedFor.RemoveWhere(a => a.Holder == player.SmallId);

        var carried = _grabs.All().Where(h => h.Player == player.SmallId).Select(h => h.EntityId).ToList();

        // The next player given this small id starts with empty hands, and nobody is holding them.
        _grabs.ForgetPlayer(player.SmallId);
        _grabs.ForgetEntity(player.SmallId);

        // Their body slots go with them, so nobody is told to holster anything on
        // a rig that no longer exists. A rig's slots are keyed by its small id,
        // and the next player given that id would inherit them.
        IReadOnlyList<ushort> unholstered;

        lock (_cacheLock)
        {
            _slotted.ForgetSlots(slot => Entities.Get(slot)?.OwnerSmallId == player.SmallId);
            unholstered = _slotted.ForgetRig(player.SmallId);
        }

        foreach (ushort weapon in unholstered)
        {
            Entities.SetAttached(weapon, false);
        }

        DespawnCarried(player, carried, unholstered);

        foreach (var (barcode, holders) in _barcodeHolders.ToList())
        {
            holders.Remove(player.SmallId);

            // Nobody here holds it now, and keeping an empty set for every barcode ever seen only grows.
            if (holders.Count == 0)
            {
                _barcodeHolders.Remove(barcode);
            }
        }

        // A rig's RPC variables are keyed by its small id, and the next player given
        // that id would be replayed them as their own.
        lock (_cacheLock)
        {
            _rpcVariables.ForgetEntity(player.SmallId);
        }

        // A constraint on their rig went with it on every client, and a joiner
        // given their SmallID next would otherwise be handed it on their own rig.
        DropConstraintsNaming(player.SmallId, $"{player.DisplayName} left");

        // Their entities lost the only machine simulating them. A vehicle goes to
        // somebody still sitting in it and a held thing to somebody still holding it.
        // The rest is left unowned: handing ~600 props to one heir timed their game
        // out, and whoever grabs or bumps one claims it.
        var affected = Entities.OrphanWith(player.SmallId, entity =>
            WorldCatchup.HeirFor(DriverFirstRidersOf(entity.Id), HoldersOf(entity.Id), null, player.SmallId));

        // Before the heirs, because a client that locked a vehicle to the driver who
        // left ignores any new owner until it has cleaned that driver up.
        Broadcast(ServerProtocol.WriteDisconnect(player.PlatformId, announce ?? "Player left"),
            reliable: true);

        // Every client has already dropped the owner of these, so unless they are
        // told who has them now nobody simulates them and they freeze.
        var heirs = new List<(ushort EntityId, ConnectedPlayer Heir)>();

        foreach (var entity in affected)
        {
            if (entity.OwnerSmallId is { } newOwner)
            {
                AnnounceOwner(entity.Id, newOwner);

                if (Players.Get(newOwner) is { } heir)
                {
                    heirs.Add((entity.Id, heir));
                }
            }
        }

        ReannounceHeirs(heirs);

        foreach (var handed in affected.GroupBy(e => e.OwnerSmallId))
        {
            Log("INFO", handed.Key.HasValue
                ? $"{handed.Count()} entities handed to player {handed.Key}"
                : $"{handed.Count()} entities left without an owner");
        }

        PushSettings();
    }

    /// <summary>
    /// Removes the guns a leaver held or holstered, and the magazines in them, or every screen keeps its own copy
    /// wherever it fell. A held item goes only once it is known to be a gun. Anything they did not own, anything
    /// somebody else still holds, and anything anybody has sat in, stays.
    /// </summary>
    private void DespawnCarried(ConnectedPlayer leaver, IReadOnlyList<ushort> held, IReadOnlyList<ushort> holstered)
    {
        bool KnownGun(ushort id)
        {
            string? barcode = Entities.Get(id)?.Barcode;

            lock (_cacheLock)
            {
                return _loaded.ContainsValue(id) || (barcode != null && _holsteredBarcodes.Contains(barcode));
            }
        }

        bool EverSeated(ushort id)
        {
            lock (_seatLock)
            {
                return _everSeated.Contains(id);
            }
        }

        var guns = held.Where(KnownGun).Concat(holstered).Distinct()
            .Where(id => Entities.Get(id) is { Removable: true, Discovered: false, Synthetic: false } entity
                         && entity.OwnerSmallId == leaver.SmallId
                         && _grabs.HoldersOf(id).Count == 0
                         && !EverSeated(id))
            .ToList();

        List<ushort> magazines;

        lock (_cacheLock)
        {
            magazines = _loaded.Where(m => guns.Contains(m.Value)).Select(m => m.Key).ToList();
        }

        var removed = new List<ushort>();

        foreach (ushort id in guns.Concat(magazines))
        {
            if (Entities.Get(id) is not { Removable: true } entity)
            {
                continue;
            }

            _carriedBy[id] = leaver.PlatformId;
            bool gone;

            try
            {
                gone = Entities.Remove(id, FusionDedicated.Plugins.RemovalReason.Left);
            }
            finally
            {
                _carriedBy.TryRemove(id, out _);
            }

            if (!gone)
            {
                continue;
            }

            removed.Add(id);
            Log("INFO", $"Despawned {entity.ShortName} (entity {id}), which {leaver.DisplayName} carried when they left",
                console: false);
        }

        DespawnOnClients(removed);
    }

    /// <summary>
    /// Names the heirs again a moment later, while each still owns what it was given
    /// and is still here. A vehicle locked to the driver who left only lets go once
    /// the driver's seat is cleaned up, so a client can drop the first announcement.
    /// </summary>
    private void ReannounceHeirs(IReadOnlyList<(ushort EntityId, ConnectedPlayer Heir)> heirs)
    {
        if (heirs.Count == 0)
        {
            return;
        }

        Defer(TimeSpan.FromSeconds(1), () =>
        {
            int sent = 0;

            foreach (var (entityId, heir) in heirs)
            {
                if (Entities.Get(entityId)?.OwnerSmallId != heir.SmallId || Players.Get(heir.SmallId) != heir)
                {
                    continue;
                }

                AnnounceOwner(entityId, heir.SmallId);
                sent++;
            }

            if (sent > 0)
            {
                Log("INFO", $"Announced the new owner of {sent} inherited entity(ies) again", console: false);
            }
        });
    }

    /// <summary>
    /// Whether a disconnect reason indicates something went wrong rather than
    /// somebody simply leaving. "Closing Connection" is the ordinary path; a timeout
    /// means their client stopped responding while the relay was still healthy.
    /// </summary>
    private static bool IsFault(string reason)
        => reason.Contains("Timeout", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("problem", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("Bad cert", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Tells every client to remove these entities. Attributed to a connected player
    /// because clients ignore a despawn from a sender they cannot resolve, and the
    /// relay itself is never announced as one.
    /// </summary>
    private void DespawnOnClients(IEnumerable<ushort> ids)
    {
        var doomed = ids.ToList();

        if (doomed.Count == 0)
        {
            return;
        }

        var players = Players.Players.ToList();
        var present = players.Select(p => p.SmallId).ToList();

        // Each player is told by somebody else, because a despawn credited to the
        // player receiving it is not acted on by their own client.
        foreach (var recipient in players)
        {
            byte despawner = DespawnAttribution.For(recipient.SmallId, present);

            foreach (ushort id in doomed)
            {
                SendTo(recipient.Connection,
                    ServerProtocol.WriteDespawnResponse(despawner, id, false), reliable: true);
            }
        }
    }

    /// <summary>Recent departures, used to spot a whole lobby emptying at once.</summary>
    private readonly List<(DateTime At, string Who, string Reason)> _departures = new();

    /// <summary>
    /// Players leaving one by one is ordinary. Several going within a few seconds of
    /// each other is not, it means one shared cause, and the reasons the transport
    /// gave are the only clue to what it was. Worth calling out loudly at the time,
    /// because reconstructing it afterwards is close to impossible.
    /// </summary>
    private void NoteDeparture(string who, string reason)
    {
        var now = DateTime.UtcNow;
        var window = TimeSpan.FromSeconds(15);

        lock (_logLock)
        {
            _departures.RemoveAll(d => now - d.At > window);
            _departures.Add((now, who, reason));
        }

        List<(DateTime At, string Who, string Reason)> recent;

        lock (_logLock)
        {
            recent = _departures.ToList();
        }

        if (recent.Count < 3)
        {
            return;
        }

        var span = (now - recent[0].At).TotalSeconds;

        // People do leave together, friends finishing a session look exactly like a
        // fault if you only count departures. What separates the two is the reason
        // the transport gave: a clean close is somebody choosing to go, while a
        // timeout means their client stopped answering.
        int faults = recent.Count(d => IsFault(d.Reason));

        if (faults < 2)
        {
            Log("INFO", $"{recent.Count} players left within {span:F1}s, all disconnecting " +
                        $"normally, {Players.Count} remain");
            return;
        }

        Log("ERROR", $"MASS DISCONNECT: {faults} of {recent.Count} departures in {span:F1}s " +
                     $"look like faults, {Players.Count} remain, {Entities.Count} entities in world");

        foreach (var (at, name, why) in recent)
        {
            Log("ERROR", $"  {at.ToLocalTime():HH:mm:ss}  {(IsFault(why) ? "FAULT" : "clean")}  {name}, {why}");
        }
    }

    // ---- receive pump ----

    /// <summary>
    /// Drains the poll group. One pass returns at most a bufferful, which at a 16ms
    /// tick caps throughput around 8000 messages a second, reachable on a busy
    /// server, and the backlog only grows once it is. Keep pulling until a short
    /// batch comes back, bounded so a flood cannot starve the rest of the loop.
    /// </summary>
    public void Receive()
    {
        for (var pass = 0; pass < MaxReceivePasses; pass++)
        {
            if (_transport.Receive(ReceiveBatchSize, HandlePacket) < ReceiveBatchSize)
            {
                return;
            }
        }
    }

    /// <summary>Avatar swaps dropped in a minute that get the sender kicked. Browsing avatars drops a few at most.</summary>
    private const int AvatarFloodKick = 30;

    /// <summary>Bounds one tick at 2048 messages, leaving room for ticks and lobby updates.</summary>
    private const int MaxReceivePasses = 16;

    private const int ReceiveBatchSize = 128;

    private void HandlePacket(HSteamNetConnection connection, byte[] bytes)
    {
        PacketsIn++;
        BytesIn += bytes.Length;
        long start = Stopwatch.GetTimestamp();

        try
        {
            HandleMessage(connection, bytes);
        }
        catch (Exception ex)
        {
            Log("ERROR", $"Failed to handle a packet: {ex.Message}");
        }

        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        string sender = ms > Loop.SlowestMs ? Players.GetByConnection(connection)?.DisplayName ?? "a new connection" : "";
        Loop.Message(bytes.Length > 0 ? bytes[0] : (byte)0, sender, ms);
    }

    /// <summary>Times the main loop's passes; Program feeds it the phases.</summary>
    public LoopTimer Loop { get; } = new();

    private void HandleMessage(HSteamNetConnection connection, byte[] message)
    {
        if (message.Length < 1)
        {
            return;
        }

        byte tag = message[0];

        // Being torn down. Their entry has already gone, so nothing below would
        // recognise them anyway, and a ConnectionRequest would be taken as a new
        // arrival. It also keeps their in-flight packets out of the log.
        lock (_closingLock)
        {
            if (_closing.Contains(connection.m_HSteamNetConnection))
            {
                return;
            }
        }

        var sender = Players.GetByConnection(connection);

        if (sender != null)
        {
            // Their socket is still closing; nothing they send now should be acted on.
            if (sender.Kicked)
            {
                return;
            }

            sender.LastSeen = DateTime.UtcNow;
            sender.BytesIn += message.Length;
        }
        else
        {
            // Anything arriving before a player is registered is part of the join
            // attempt, a path worth seeing in full while it is still new.
            Log("INFO", $"Packet from an unidentified connection: tag={tag}, {message.Length} bytes, " +
                        $"hex={Convert.ToHexString(message.AsSpan(0, Math.Min(message.Length, 24)))}");
        }

        // Clients read the prefix with Fusion's rules, so any other shape could show them bytes nothing here checked.
        if (WirePrefix.Problem(message) is { } malformed)
        {
            string count = sender != null ? $" ({++sender.MalformedMessages} so far)" : "";

            Log("WARN", $"Dropped a malformed message from {sender?.DisplayName ?? "an unidentified connection"}: " +
                        $"tag {tag}, {malformed}{count}", console: false);
            return;
        }

        switch (tag)
        {
            case FusionProtocol.TagConnectionRequest:
                HandleConnectionRequest(connection, message);
                return;

            case FusionProtocol.TagSpawnRequest when sender != null:
                HandleSpawnRequest(sender, message);
                return;

            case FusionProtocol.TagEntityOwnershipRequest when sender != null:
                HandleOwnershipRequest(sender, message);
                return;

            case FusionProtocol.TagPlayerRepSeat when sender != null:
                HandleSeat(sender, message);
                return;

            case FusionProtocol.TagEntityUnqueueRequest when sender != null:
                HandleUnqueueRequest(sender, message);
                return;

            case FusionProtocol.TagEntityDataRequest when sender != null:
                HandleEntityDataRequest(sender, message);
                return;

            case FusionProtocol.TagNetworkPropCreate when sender != null:
                NotePropCreate(sender, message);
                break;

            case 209 when sender != null:
            case 210 when sender != null:
            case 211 when sender != null:
            case 212 when sender != null:
            case 213 when sender != null:
            case 214 when sender != null:
            {
                // Before the cache and the plugins see it, so a dropped one leaves no trace.
                if (!WithinBudget(sender, MessageKind.Rpc))
                {
                    LogRpc(sender, tag, message, "dropped by budget");
                    return;
                }

                if (tag != 209)
                {
                    MarkRpcVariableStale(tag, message);
                }

                // A plugin gets it before anybody else, which is what lets a prop
                // built in Unity and shipped on mod.io be answered by the server.
                if (OfferRpcToPlugins(sender, tag, message) == FusionDedicated.Plugins.RpcActionKind.Drop)
                {
                    return;
                }

                // Kept after the plugins, so a value a plugin dropped is never told to a
                // joiner. An event is a one-shot and there is nothing to keep.
                if (tag != 209)
                {
                    NoteRpcVariable(tag, sender.SmallId, message);
                }

                break;
            }

            case GateProtocol.TagPointItemEquipState when sender != null:
                // Kept as it changes. The join catch-up sends each player's
                // cosmetics, and it was only ever what they arrived wearing.
                if (GateProtocol.TryReadEquipState(message) is var (barcode, equipped))
                {
                    sender.SetEquipped(barcode, equipped);
                }

                break;

            case GateProtocol.TagPlayerMetadataRequest when sender != null:
                HandleMetadataRequest(sender, message);
                return;

            case ModuleProtocol.TagModule when sender != null:
                HandleModuleMessage(sender, message);
                return;

            case ServerProtocol.TagModInfoRequest when sender != null:
                HandleModInfoRequest(sender, message);
                return;

            case ServerProtocol.TagModInfoResponse when sender != null:
                HandleModInfoResponse(sender, message);
                return;

            case ServerProtocol.TagDespawnRequest when sender != null:
                HandleDespawnRequest(sender, message);
                return;

            case ServerProtocol.TagPermissionCommandRequest when sender != null:
                HandlePermissionCommand(sender, message);
                return;

            case FusionProtocol.TagPlayerPoseUpdate when sender != null:
                if (!TrackPlayerPose(sender, message))
                {
                    return;
                }

                if (Config.FarPoseRange > 0 && Config.FarPoseDivisor > 1 && ServerProtocol.ReadRoute(message).RelayType == 3)
                {
                    RelayPlayerPose(sender, message);
                    return;
                }

                break;

            case FusionProtocol.TagEntityPoseUpdate when sender != null:
            {
                // A pose, broken or bodiless too, notes its sender as a builder. Only a witness's pose settles a probe.
                bool settled = false;

                if (FusionProtocol.TryReadEntityPoseId(message) is { } posed && Entities.Get(posed) is { } posedEntity)
                {
                    NoteBuilder(posedEntity, sender);
                    settled = _ghosts.Count > 0 && IsWitness(posedEntity, sender) && _ghosts.Answered(posed);
                }

                if (FusionProtocol.EntityPoseProblem(message) is { } problem)
                {
                    LogBrokenPose(sender, problem);
                    return;
                }

                var pose = FusionProtocol.TryReadEntityPose(message);

                if (pose is { } read)
                {
                    TrackEntityPose(sender, read, quiet: settled);

                    if (Entities.Get(read.EntityId) is { Discovered: true }
                        && FusionProtocol.TryReadEntityBodyRotations(message) is { } bodies)
                    {
                        Entities.NoteBodyRotations(read.EntityId, bodies);
                    }
                }

                RelayEntityPose(sender, message, pose);
                return;
            }

            case FusionProtocol.TagPlayerRepGrab when sender != null:
                NoteGrab(sender, message);
                break;

            case FusionProtocol.TagPlayerRepRelease when sender != null:
                if (FusionProtocol.TryReadRelease(message) is { } releasedHand
                    && _grabs.Release(sender.SmallId, releasedHand) is { } released)
                {
                    PassToHolder(sender, released);
                }

                break;

            case FusionProtocol.TagEntityCullStatus when sender != null:
                // Watched, then passed on like anything else. Only the owner's
                // word counts, which is the same rule the clients apply.
                if (FusionProtocol.TryReadCullStatus(message) is var (culledId, culled)
                    && Entities.Get(culledId)?.OwnerSmallId == sender.SmallId
                    && !(culled && PassCulledVehicleToARider(culledId, sender)))
                {
                    Entities.SetCulledForOwner(culledId, culled);
                }

                break;

            case FusionProtocol.TagPlayerVoiceChat when sender != null:
                if (Mutes.IsMuted(sender.PlatformId))
                {
                    return;
                }

                _voiceBySender[sender.DisplayName] = _voiceBySender.GetValueOrDefault(sender.DisplayName) + message.Length;

                if (_voiceGate.Filter(sender.SmallId, message, Clock()) is not { } gatedVoice)
                {
                    return;
                }

                message = gatedVoice;

                if (Config.VoiceRelayRange > 0 && ServerProtocol.ReadRoute(message).RelayType == 3)
                {
                    RelayVoice(sender, message);
                    return;
                }

                break;

            case GateProtocol.TagPlayerRepDamage when sender != null:
            {
                if (!PassesGates(sender, tag, message))
                {
                    return;
                }

                var (_, _, hitTarget) = ServerProtocol.ReadRoute(message);
                ulong targetPlatformId = hitTarget is { } targetSmall
                    ? Players.Get(targetSmall)?.PlatformId ?? 0UL
                    : 0UL;

                var pluginDamage = Plugins?.Damage.Raise(new Plugins.DamageEvent(
                    sender.PlatformId, sender.DisplayName, targetPlatformId,
                    GateProtocol.TryReadDamage(message) ?? 0f));

                if (pluginDamage is { Allowed: false })
                {
                    return;
                }

                RecordHit(sender, message);
                break;
            }

            case GateProtocol.TagPlayerRepAvatar when sender != null:
            {
                // Before the gates and the plugins, so a swap over the allowance costs nothing.
                if (!WithinBudget(sender, MessageKind.Avatar))
                {
                    // Even the swaps let through made everyone near a flooder reload their avatar.
                    if (_budget.Dropped(sender.SmallId, MessageKind.Avatar) >= AvatarFloodKick)
                    {
                        Kick(sender.SmallId, "Flooding avatar swaps");
                    }

                    return;
                }

                if (!PassesGates(sender, tag, message))
                {
                    return;
                }

                string worn = GateProtocol.TryReadAvatarBarcode(message) ?? "";

                if (RepeatedAvatar(sender, worn, GateProtocol.TryReadAvatarStats(message)))
                {
                    return;
                }

                var pluginAvatar = Plugins?.Avatar.Raise(new Plugins.AvatarEvent(
                    sender.PlatformId, sender.DisplayName, sender.Permission, worn));

                if (pluginAvatar is { Allowed: false })
                {
                    Log("WARN", $"{sender.DisplayName} tried to wear '{worn}', refused by a " +
                                $"plugin: {pluginAvatar.Reason}");
                    return;
                }

                // The measurements travel with the barcode and were never kept, so
                // a newcomer was told the proportions each player joined in.
                if (GateProtocol.TryReadAvatarStats(message) is { Length: > 0 } stats)
                {
                    sender.AvatarStats = stats;
                }

                // The panel and the lobby info read this, and it was only ever set
                // during the handshake, so everybody kept the avatar they arrived in.
                if (worn.Length > 0)
                {
                    sender.AvatarBarcode = worn;

                    RememberHolder(worn, sender.SmallId);
                    AskWhereItComesFrom(sender, worn);
                }

                // A new avatar is a new rig, with nothing in its hands.
                _grabs.ForgetPlayer(sender.SmallId);
                sender.AvatarRelayedAt = Clock();

                break;
            }

            case GateProtocol.TagPlayerRepTeleport when sender != null:
            {
                if (!PassesGates(sender, tag, message))
                {
                    return;
                }

                var pluginTeleport = Plugins?.Teleport.Raise(new Plugins.TeleportEvent(
                    sender.PlatformId, sender.DisplayName, sender.Permission));

                if (pluginTeleport is { Allowed: false })
                {
                    return;
                }

                break;
            }

            case GateProtocol.TagSlowMoButton when sender != null:
                if (!PassesGates(sender, tag, message))
                {
                    return;
                }

                break;
        }

        if (sender != null)
        {
            Relay(sender, message);
        }
    }

    // ---- join handshake ----

    private void HandleConnectionRequest(HSteamNetConnection connection, byte[] message)
    {
        _awaitingRequest.Remove(connection.m_HSteamNetConnection);

        var request = ServerProtocol.TryReadConnectionRequest(message);

        if (request == null)
        {
            Log("WARN", "ConnectionRequest did not parse, rejecting");
            CloseConnection(connection, "Bad request");
            return;
        }

        // The identity on the connection is authoritative; the payload's id is a fallback.
        ulong platformId = request.PlatformId;

        ulong remote = _transport.RemoteSteamId(connection);

        if (remote != 0)
        {
            platformId = remote;
        }

        // The log can name the real cause when the player is shown Fusion's own vaguer text.
        void Reject(string reason, string? logged = null)
        {
            Log("WARN", $"Rejected {platformId}: {logged ?? reason}");
            SendTo(connection, ServerProtocol.WriteDisconnect(platformId, reason), reliable: true);

            // A joined player asking again keeps their connection, since closing it ourselves would skip Depart.
            if (Players.GetByConnection(connection) == null)
            {
                CloseSoon(connection, reason);
            }
        }

        if (Players.Contains(platformId))
        {
            Reject("You attempted to join, but the server detects you as already in it?");
            return;
        }

        if (Players.IsFull)
        {
            Reject("Server is full! Wait for someone to leave.");
            return;
        }

        if (Members is { Enabled: true } members && !members.MayJoin(platformId))
        {
            Log("WARN", $"Refused {platformId}: not on the whitelist");
            CloseConnection(connection, "Not on this server's whitelist");
            return;
        }

        if (BanList?.Find(platformId) is { } fileBan)
        {
            Log("WARN", $"Refused {platformId}: banned ({fileBan.Reason})");
            CloseConnection(connection, fileBan.Reason);
            return;
        }

        if (Config.FindBan(platformId) is { } ban)
        {
            Reject(ban.Reason);
            return;
        }

        if (request.Version.Major != Config.VersionMajor || request.Version.Minor != Config.VersionMinor)
        {
            Reject($"Version mismatch: server is v{Config.VersionMajor}.{Config.VersionMinor}");
            return;
        }

        if (PrivacyRefusal(platformId) is { } privacy)
        {
            Reject("Server is private.", privacy);
            return;
        }

        // Everybody here would be sent these stats, the same as an avatar swap carries.
        byte[] joinStats = request.AvatarStats;
        var joinVerdict = Config.ExtendedProtection ? AvatarStatsCheck.Check(joinStats, Config) : default;

        if (joinVerdict.Problem is { } joinProblem)
        {
            string joiner = request.Metadata.GetValueOrDefault("Username", "") is { Length: > 0 } username
                ? username
                : platformId.ToString();

            byte[]? clamped = joinVerdict.Impossible ? null : AvatarStatsCheck.Clamp(joinStats, Config);

            // A bound of infinity or a subnormal one makes the clamp land on a value no
            // avatar can have, so the clamped block is checked. The swap gate reads the same way.
            if (clamped == null || AvatarStatsCheck.Problem(clamped, Config) != null)
            {
                Reject(joinVerdict.Impossible ? "impossible avatar stats" : "avatar stats the limits could not clamp",
                    $"{joiner} joined with an avatar with {joinProblem}, refused");
                return;
            }

            Log("WARN", $"{joiner} joined with an avatar with {joinProblem}, clamped to the limits");
            joinStats = clamped;
        }

        string joinName = request.Metadata.GetValueOrDefault("Username", "");
        var joinRank = Ranks?.Get(platformId) ?? Config.GetPermission(platformId);

        // Everybody here loads the avatar a player joins in, so it gets the same checks as a swap.
        string joinAvatar = request.AvatarBarcode;
        var avatarBlock = _blocklist.Check(joinAvatar, joinRank);
        var pluginAvatar = avatarBlock.Blocked
            ? null
            : Plugins?.Avatar.Raise(new Plugins.AvatarEvent(platformId, joinName, joinRank, joinAvatar));

        if (avatarBlock.Blocked || pluginAvatar is { Allowed: false })
        {
            string why = avatarBlock.Blocked ? $"the {avatarBlock.Layer} blocklist: {avatarBlock.Reason}" : $"a plugin: {pluginAvatar!.Reason}";
            Reject($"Change your avatar: {joinAvatar} is not allowed here",
                $"{joinName} joined wearing '{joinAvatar}', refused by {why}");
            return;
        }

        // Before a slot is given, so a plugin refusing costs nothing.
        var pluginJoin = Plugins?.Joining.Raise(new Plugins.JoinEvent(platformId, joinName, joinRank));

        if (pluginJoin is { Allowed: false })
        {
            Reject(pluginJoin.Reason);
            return;
        }

        byte? smallId = Players.AllocateSmallId();

        if (smallId == null)
        {
            Reject("Server ran out of space! Wait for someone to leave.");
            return;
        }

        var player = new ConnectedPlayer
        {
            Connection = connection,
            PlatformId = platformId,
            SmallId = smallId.Value,
            JoinedAt = Clock(),
            AvatarBarcode = request.AvatarBarcode,
            AvatarStats = joinStats,
            Metadata = request.Metadata,
            EquippedItems = request.EquippedItems,
            Version = request.Version,
        };

        player.Username = request.Metadata.GetValueOrDefault("Username", "");
        player.Nickname = request.Metadata.GetValueOrDefault("Nickname", "");

        if (!string.IsNullOrWhiteSpace(player.Nickname))
        {
            var nickVerdict = _nicknames.Allow(player.SmallId, player.Nickname, DateTime.UtcNow);

            if (!nickVerdict.Allowed)
            {
                Log("WARN", $"{player.Username} joined with nickname '{player.Nickname}': " +
                            $"{nickVerdict.Reason}. Falling back to their Steam name.");
                player.Nickname = "";
            }
        }

        // The client sends its own idea of its permission level; the server's list is
        // what counts, so overwrite it before anyone else sees the metadata.
        player.Permission = Ranks?.Get(platformId) ?? Config.GetPermission(platformId);

        player.SetServerMetadata(PermissionMetadataKey, player.Permission.ToFusionString());

        if (GlobalBanCheck.Find(SafetyLists?.Bans, platformId) is { } globalBan)
        {
            Log("WARN", $"{player.DisplayName} is on Fusion's global ban list " +
                        $"as '{globalBan.Username}': {globalBan.Reason}. " +
                        "Not enforced, ban them here if you agree.");
        }

        Players.Add(player);

        Log("JOIN", $"{player.DisplayName} joined. Steam {player.PlatformId}, SmallID {player.SmallId}, " +
                    $"v{request.Version.Major}.{request.Version.Minor}, " +
                    $"{player.Permission.ToFusionString()}, avatar '{request.AvatarBarcode}'");

        // 1. Announce the newcomer to everyone, including themselves.
        Broadcast(ServerProtocol.WriteConnectionResponse(player.PlatformId, player.SmallId,
            player.Metadata, player.EquippedItems, player.AvatarBarcode, player.AvatarStats, true), reliable: true);

        // 1b. The server itself as player 0, before anything that makes a client look
        //     for the host. A client that knew no player 0 threw building constraints.
        SendTo(connection, ServerPlayer.ConnectionResponse(HostPlatformId, Config.ServerName), reliable: true);

        // 2. Catch the newcomer up on everyone already here.
        foreach (var existing in Players.Players.Where(p => p.SmallId != player.SmallId))
        {
            SendTo(connection, ServerProtocol.WriteConnectionResponse(existing.PlatformId, existing.SmallId,
                existing.Metadata, existing.EquippedItems, existing.AvatarBarcode, existing.AvatarStats, false),
                reliable: true);
        }

        // 3. Tell them which level to load.
        SendTo(connection, ServerProtocol.WriteSceneLoad(Config.LevelBarcode, Config.LoadingScreenBarcode),
            reliable: true);

        // 4. Gamemode metadata, empty on a plain relay.
        SendTo(connection, ServerProtocol.WriteEmptyDynamicsAssignment(), reliable: true);

        // 5. The rules: privacy, combat toggles and which level each action needs.
        SendSettings(player, BuildLobbyInfoJson());

        // 6. What is already in the world. Nobody else does this: Fusion only
        //    sends creation catch-up when it is the host, and no client here is,
        //    so without this a player who joins sees an empty level and the guns
        //    everyone else is holding are not there.
        EnsurePersistentProps(player);

        int caught = SendWorldCatchup(player);
        int scene = SendSceneProps(player);
        int welds = SendConstraints(player);

        Log("INFO", $"Catch-up sent: {Players.Count - 1} players, {caught} entities, " +
                    $"{scene} scene objects, {welds} constraints, " +
                    $"level '{Config.LevelBarcode}'");

        ReportPacing(player);

        // Everyone's copy of LobbyInfo now has a stale player list.
        PushSettings();

        // Holsters and loaded magazines, once their entities have had time to
        // exist on the newcomer's machine.
        ReseatAttachments(player);

        // Last, and after the newcomer has been registered and told it is in.
        //
        // This used to fire before Players.Add, which meant a plugin answering it
        // could neither see the person who had just joined nor send them
        // anything: a broadcast walks the register, and they were not in it yet.
        // LabRP's balance is sent that way, so a joining player was the one
        // person who never received it and their wrist HUD stayed empty until
        // somebody else joined behind them.
        Plugins?.Joined.Notify(new Plugins.JoinEvent(
            platformId, player.DisplayName, player.Permission));
    }

    // ---- world bookkeeping ----

    /// <summary>
    /// Gives a real id to something a client has networked on its own.
    ///
    /// A scene object is not networked until somebody interacts with it: grabs
    /// it, sits in it, or hits it hard enough. The client builds the entity
    /// locally, parks it under a temporary id, and asks the server for a real
    /// one. Only the host answers, so on a relay nothing did, and the client
    /// waited for ever.
    ///
    /// Everything downstream waits with it. The registration callback never
    /// fires, so NetworkPropCreate is never sent and nobody else ever hears the
    /// object exists. That is a destructible door that works alone and not
    /// together, and a passenger who never looks seated because the seat itself
    /// was still waiting for this.
    /// </summary>
    private void HandleUnqueueRequest(ConnectedPlayer sender, byte[] message)
    {
        var request = FusionProtocol.TryReadUnqueueRequest(message);

        if (request == null)
        {
            Log("WARN", $"EntityUnqueueRequest from {sender.DisplayName} did not parse");
            return;
        }

        // The asker is named in the payload, but it is their own claim. Answering
        // whoever actually sent it stops one client asking for ids on another's
        // behalf and stuffing an id into somebody else's queue.
        ushort allocated = Entities.AllocateId();

        // An unqueue costs an entity that no cull reclaims, so it is held to the
        // same per player count as spawning. Without it, two thousand of these
        // filled the world permanently and nobody could spawn anything again.
        int owned = Entities.DiscoveredOwnedBy(sender.SmallId);

        bool room = Entities.Count < Config.MaxEntities * 2
            && (Config.MaxEntitiesPerPlayer <= 0 || owned < Config.MaxEntitiesPerPlayer);

        // Answered whatever happens. The client has no retry and no timeout: it
        // waits on this reply before the grab or the seat that asked for it can
        // proceed, so a silent refusal is that object dead for the session.
        // Above the cap the id is still given and simply not tracked.
        if (room)
        {
            // Registered as theirs, discovered rather than spawned: it was
            // already in the level, so a newcomer's own copy has it and the join
            // catch-up must not send it as a spawn.
            var entity = Entities.Register(allocated, "", sender.SmallId, 0, 0, 0);
            entity.Discovered = true;
            entity.PositionKnown = false;
            NoteScenePropId(allocated);
        }
        else
        {
            if (_unqueueRefused.Add(sender.SmallId))
            {
                Log("WARN", $"Unqueue for {sender.DisplayName} answered but not tracked: " +
                            "at the entity limit");
            }
        }

        SendTo(sender.Connection, FusionProtocol.BuildUnqueueResponse(
            sender.SmallId, request.Value.QueuedId, allocated), reliable: true);
    }

    /// <summary>
    /// Passes on a metadata key a player set on themselves.
    ///
    /// Only the host answers this, so on a relay nothing did and a value never
    /// left the person who set it. Anything reading somebody else's metadata,
    /// which is how mods carry per-player state, saw nothing at all.
    ///
    /// The authority rule is Fusion's own: you may write your own keys, and an
    /// operator may write anybody's. A client naming somebody else is refused
    /// rather than trusted, since the name in the payload is only their claim.
    /// </summary>
    /// <summary>
    /// Remembers a scene object somebody networked, then lets it carry on to the
    /// other clients as usual.
    ///
    /// Kept so a player who joins later can be told the same id everybody else
    /// is using. Without it they never hear of the object, network it again under
    /// a second id, and every message either way about that object is discarded
    /// by the other side for the rest of the session: their seat is never seen,
    /// and a door they break stays whole for everyone else.
    /// </summary>
    private void NotePropCreate(ConnectedPlayer sender, byte[] message)
    {
        var prop = FusionProtocol.TryReadPropCreate(message);

        if (prop == null)
        {
            return;
        }

        // Keyed on what names the object inside the level, so the same object is
        // never remembered twice.
        var key = (prop.Value.Hash, prop.Value.Index);

        lock (_cacheLock)
        {
            // Room only for something already known once the ceiling is reached,
            // so a flood cannot push out what is real.
            if (_sceneProps.Count >= MaxCachedProps && !_sceneProps.ContainsKey(key))
            {
                if (_cacheFull.Add("props"))
                {
                    Log("WARN", $"Holding {MaxCachedProps} scene objects and not taking more. " +
                                "A level does not have this many, so somebody is sending them.");
                }

                return;
            }

            _sceneProps[key] = prop.Value with { OwnerSmallId = sender.SmallId };
        }
    }

    /// <summary>
    /// Scene objects somebody has networked, by what names them in the level.
    /// Cleared with the world, since the next level has its own.
    /// </summary>
    private readonly Dictionary<(int Hash, int Index), FusionProtocol.PropCreate> _sceneProps = new();

    /// <summary>The entity a level object was networked as, for a plugin. Null when nobody has or it has gone.</summary>
    public ushort? SceneEntityOf(int hash, int index)
    {
        lock (_cacheLock)
        {
            return _sceneProps.TryGetValue((hash, index), out var prop) && Entities.Get(prop.EntityId) != null
                ? prop.EntityId
                : null;
        }
    }

    /// <summary>
    /// Guards the three caches below.
    ///
    /// They are written from the message loop and cleared from the panel and the
    /// console, which are their own threads. A Dictionary written from two at
    /// once corrupts rather than complains, so every touch takes this.
    /// </summary>
    private readonly object _cacheLock = new();

    /// <summary>
    /// What the caches will hold before they stop taking new entries.
    ///
    /// Everything in them comes from a message a client sent, keyed on numbers
    /// the client chose, so without a ceiling one player can make the server hold
    /// whatever they like for the life of the level, and make every future join
    /// carry it. A real level has tens of these, not thousands.
    /// </summary>
    private const int MaxCachedProps = 4096;

    /// <summary>The most of a message body worth keeping. A real one is tiny.</summary>
    private const int MaxCachedBody = 512;

    /// <summary>
    /// Constraints that exist, keyed on the first of their two ends, with the
    /// payload exactly as it was sent on. Replayed to a newcomer.
    /// </summary>
    private readonly Dictionary<ushort, StoredConstraint> _constraints = new();

    /// <summary>
    /// The last value of every RPC variable, by tag and by which variable it is.
    ///
    /// A level's own state lives in these: lights, gates, elevators, anything an
    /// SDK map wires up. A host replays them to a newcomer; nothing did here, so
    /// somebody joining saw the level in its default state while everybody else
    /// saw the real one. A prop's values go when the prop does.
    /// </summary>
    private readonly RpcVariableCache _rpcVariables = new();

    /// <summary>Which caches have already said they are full, so it is said once.</summary>
    private readonly HashSet<string> _cacheFull = new();

    /// <summary>RPC paths already logged as too big to keep on this level, so each is said once.</summary>
    private readonly HashSet<string> _oversizedRpcPaths = new();

    /// <summary>Players already told they are at the limit, so it is said once.</summary>
    private readonly HashSet<byte> _unqueueRefused = new();

    /// <summary>Players whose level props stopped being tracked on this level, by SteamID, so it is said once a level.</summary>
    private readonly HashSet<ulong> _levelPropsRefused = new();

    private bool HasLevelVariables
    {
        get { lock (_cacheLock) { return _rpcVariables.Count > 0; } }
    }

    /// <summary>How many RPC variables are held for the next joiner, out of <see cref="RpcVariableCache.MaxVariables"/>.</summary>
    public int CachedRpcVariables
    {
        get { lock (_cacheLock) { return _rpcVariables.Count; } }
    }

    /// <summary>
    /// Tells a newcomer about every scene object already networked.
    ///
    /// The owner is rewritten to somebody who is still here. A client resolves
    /// the owner it is given and then asks that player for the object's state; an
    /// owner it cannot resolve gives it null, and the call it makes next
    /// dereferences that, so the state never arrives.
    /// </summary>
    private int SendSceneProps(ConnectedPlayer player)
    {
        int sent = 0;

        List<FusionProtocol.PropCreate> props;

        lock (_cacheLock)
        {
            props = _sceneProps.Values.ToList();
        }

        foreach (var prop in props)
        {
            // Gone from the world, so the id may already belong to something
            // else. Telling a newcomer about it would weld their copy of the
            // level to whatever holds that id now.
            var entity = Entities.Get(prop.EntityId);

            if (entity == null)
            {
                lock (_cacheLock)
                {
                    _sceneProps.Remove((prop.Hash, prop.Index));
                }

                continue;
            }

            _catchup.Enqueue(player, () =>
            {
                FusionProtocol.PropCreate current;

                lock (_cacheLock)
                {
                    if (!_sceneProps.TryGetValue((prop.Hash, prop.Index), out current))
                    {
                        return null;
                    }
                }

                // The id may since have gone to something else entirely: removed and
                // reused, or renetworked under a fresh record. Either way this record
                // no longer names the object the newcomer would be told about.
                if (current.EntityId != prop.EntityId || !ReferenceEquals(Entities.Get(prop.EntityId), entity))
                {
                    return null;
                }

                byte owner = WorldCatchup.PropOwner(
                    entity.OwnerSmallId,
                    current.OwnerSmallId,
                    player.SmallId,
                    id => Players.Get(id) != null,
                    Players.SteadiestPlayer(except: player.SmallId)?.SmallId);

                return FusionProtocol.BuildPropCreate(
                    owner, prop.Hash, prop.Index, prop.EntityId);
            }, reliable: true);

            sent++;
        }

        return sent;
    }

    /// <summary>
    /// Tells a newcomer about every constraint already in the world.
    ///
    /// The payload is the one that was broadcast, ids and all, so their copy
    /// agrees with everybody else's. Sent as the maker if they are still here,
    /// otherwise as somebody who is, since a client resolves the name it is given
    /// and cannot resolve one who has left.
    /// </summary>
    private int SendConstraints(ConnectedPlayer player)
    {
        int sent = 0;

        List<(ushort End, StoredConstraint Constraint)> welds;

        lock (_cacheLock)
        {
            welds = _constraints.Select(c => (c.Key, c.Value)).ToList();
        }

        foreach (var (end, constraint) in welds)
        {
            if (Entities.Get(end) == null)
            {
                DropConstraint(end, constraint, "its end is gone");
                continue;
            }

            // Constraints are forgotten as what they hold goes, so this only catches one that slipped past.
            if (constraint.IsStale(smallId => Players.Get(smallId)?.PlatformId, id => Entities.Get(id) != null))
            {
                DropConstraint(end, constraint, "what it held has gone");
                continue;
            }

            _catchup.Enqueue(player, () =>
            {
                StoredConstraint? current;

                lock (_cacheLock)
                {
                    _constraints.TryGetValue(end, out current);
                }

                if (!ReferenceEquals(current, constraint) || Entities.Get(end) == null)
                {
                    return null;
                }

                // Owner != player.SmallId guards a departed maker's freed id being handed straight
                // back to the newcomer being caught up, the same reuse PropOwner guards against.
                byte from = constraint.Owner != player.SmallId && Players.Get(constraint.Owner) != null
                    ? constraint.Owner
                    : Players.SteadiestPlayer(except: player.SmallId)?.SmallId
                        ?? player.SmallId;

                return ModuleProtocol.WriteModuleToClients(
                    ModuleProtocol.ConstraintCreateTag, from, constraint.Payload);
            }, reliable: true);

            sent++;
        }

        return sent;
    }

    /// <summary>
    /// Forgets a stored constraint and both of its ends. Nothing is sent, because clients
    /// drop a constraint themselves when its rig, prop or end goes.
    /// </summary>
    private void DropConstraint(ushort end, StoredConstraint constraint, string why)
    {
        lock (_cacheLock)
        {
            if (!_constraints.Remove(end))
            {
                return;
            }
        }

        Entities.Remove(end);
        Entities.Remove(constraint.Partner);

        Log("INFO", $"Dropped constraint {end} and {constraint.Partner}: {why}");
    }

    /// <summary>Forgets every constraint on a player's rig, for when they leave.</summary>
    private void DropConstraintsNaming(byte smallId, string why)
    {
        List<(ushort End, StoredConstraint Constraint)> named;

        lock (_cacheLock)
        {
            named = _constraints.Where(c => c.Value.NamesPlayer(smallId)).Select(c => (c.Key, c.Value)).ToList();
        }

        foreach (var (end, constraint) in named)
        {
            DropConstraint(end, constraint, why);
        }
    }

    /// <summary>
    /// Forgets every constraint on a prop that has been removed. Dropping one does not recurse,
    /// because DropConstraint takes it out of the dictionary before removing its ends.
    /// </summary>
    private void DropConstraintsHolding(ushort entityId)
    {
        if (entityId < EntityRegistry.FirstEntityId)
        {
            return;
        }

        List<(ushort End, StoredConstraint Constraint)> held;

        lock (_cacheLock)
        {
            held = _constraints.Where(c => c.Value.NamesProp(entityId)).Select(c => (c.Key, c.Value)).ToList();
        }

        foreach (var (end, constraint) in held)
        {
            DropConstraint(end, constraint, $"prop {entityId} is gone");
        }
    }

    /// <summary>
    /// Marks a held RPC variable stale when a player sends a different value. A plugin
    /// may put back the server's value, and the sender does not hold it.
    /// </summary>
    private void MarkRpcVariableStale(byte tag, byte[] message)
    {
        byte[]? body = GateProtocol.TryReadBody(message, tag);

        if (body == null || GateProtocol.TryReadRpcPath(body) is not { } path)
        {
            return;
        }

        lock (_cacheLock)
        {
            _rpcVariables.MarkStaleIfDifferent(tag, body, path);
        }
    }

    /// <summary>
    /// Remembers the latest value of an RPC variable, then lets it carry on.
    /// </summary>
    private void NoteRpcVariable(byte tag, byte from, byte[] message)
    {
        byte[]? body = GateProtocol.TryReadBody(message, tag);

        if (body == null || GateProtocol.TryReadRpcPath(body) is not { } path)
        {
            return;
        }

        // Only the latest matters. A gate opened and closed forty times needs one
        // message to say which it is now.
        if (body.Length > MaxCachedBody)
        {
            // Relayed but too big to keep, so a smaller value held for this path is no longer what players have.
            lock (_cacheLock)
            {
                _rpcVariables.Forget(tag, path);
            }

            NoteOversizedRpc(body.Length, path);
            return;
        }

        CacheRpcVariable(tag, from, body, path);
        ResendEarlyVariables(path);
    }

    /// <summary>
    /// Holds an RPC variable's latest value, so somebody who joins later is told
    /// it. Split out because the server sets variables of its own, on behalf of
    /// plugins, and those have to be replayed the same way a client's are.
    /// </summary>
    private void CacheRpcVariable(byte tag, byte from, byte[] body, byte[] path)
    {
        lock (_cacheLock)
        {
            if (!_rpcVariables.Set(tag, from, body, path) && _cacheFull.Add("variables"))
            {
                Log("WARN", $"Holding {RpcVariableCache.MaxVariables} level variables and not taking " +
                            "more. A level does not have this many.");
            }
        }
    }

    /// <summary>
    /// Says once per path per level that a value was too big to keep, so an author can
    /// see why somebody who joins later does not get it.
    /// </summary>
    private void NoteOversizedRpc(int length, byte[] path)
    {
        string key = Convert.ToHexString(path);

        lock (_cacheLock)
        {
            // Paths come from clients, so this is capped like the cache it reports on.
            if (_oversizedRpcPaths.Count >= RpcVariableCache.MaxVariables || !_oversizedRpcPaths.Add(key))
            {
                return;
            }
        }

        Log("WARN", $"Not keeping an RPC value of {length} bytes for {key}, players who join later will not get it");
    }

    /// <summary>
    /// Sends a player every RPC variable's current value.
    ///
    /// Not at join. These carry SkipHandleWhileLoading, which means a client
    /// throws them away rather than queueing them while it loads, so sending
    /// during the handshake would be sending them into nothing. This runs when
    /// the player says they have finished loading instead.
    /// </summary>
    private int SendRpcVariables(ConnectedPlayer player)
    {
        int sent = 0;

        List<(byte Tag, byte[] Path)> variables;

        lock (_cacheLock)
        {
            variables = _rpcVariables.AllPaths();
        }

        foreach (var (tag, path) in variables)
        {
            SendRpcVariable(player, tag, path);
            sent++;
        }

        return sent;
    }

    /// <summary>
    /// Sends one held variable as the player who set it, and only while they are
    /// still here. A value stamped as the server would present whatever somebody put
    /// in the cache to every later joiner as though the level said it.
    /// </summary>
    private void SendRpcVariable(ConnectedPlayer player, byte tag, byte from, byte[] body)
    {
        byte source = Players.Get(from) != null ? from : player.SmallId;

        SendTo(player.Connection,
            GateProtocol.BuildRpcVariable(tag, player.SmallId, source, body), reliable: true);
    }

    /// <summary>The paced counterpart. Looks up the value fresh through the outbox, since a queued send can go out well after this was called.</summary>
    private void SendRpcVariable(ConnectedPlayer player, byte tag, byte[] path)
    {
        _catchup.Enqueue(player, () =>
        {
            (byte From, byte[] Body)? current;

            lock (_cacheLock)
            {
                current = _rpcVariables.Current(tag, path);
            }

            if (current == null)
            {
                return null;
            }

            byte source = Players.Get(current.Value.From) != null ? current.Value.From : player.SmallId;
            return GateProtocol.BuildRpcVariable(tag, player.SmallId, source, current.Value.Body);
        }, reliable: true);
    }

    private void HandleMetadataRequest(ConnectedPlayer sender, byte[] message)
    {
        var request = FusionProtocol.TryReadMetadataRequest(message);

        if (request == null)
        {
            Log("WARN", $"PlayerMetadataRequest from {sender.DisplayName} did not parse");
            return;
        }

        // Player 0 is the server. Loading false on it would build it a body.
        if (request.Value.PlayerSmallId == PlayerRegistry.ServerSmallId)
        {
            Refuse(sender, "metadata", $"{sender.DisplayName} tried to set metadata on the server's player 0");
            return;
        }

        if (request.Value.PlayerSmallId != sender.SmallId
            && !sender.Permission.IsAtLeast(PermissionLevel.Operator))
        {
            Refuse(sender, "metadata", $"{sender.DisplayName} tried to set metadata on SmallID " +
                        $"{request.Value.PlayerSmallId}, which is not theirs");
            return;
        }

        // The rank key is the server's to set, from a join or a permission command,
        // never from the metadata a client sends.
        if (string.Equals(request.Value.Key, PermissionMetadataKey, StringComparison.OrdinalIgnoreCase))
        {
            Refuse(sender, "metadata", $"{sender.DisplayName} tried to set their own {PermissionMetadataKey}");
            return;
        }

        // Before the budget, so a dropped change still counts. Only their own key says whether their game is loading.
        if (request.Value.PlayerSmallId == sender.SmallId
            && WorldCatchup.LoadingState(request.Value.Key, request.Value.Value) is { } loading)
        {
            if (!loading && !sender.Loaded)
            {
                sender.LoadedAt = Clock();
            }

            sender.Loaded = !loading;
            sender.Loading = loading;
        }

        var target = Players.Get(request.Value.PlayerSmallId);

        // A key set to what it already holds changes nothing, so nobody is told again,
        // and it must not spend the allowance a real change later in the same second needs.
        // The loading checks at the end still run.
        bool unchanged = target is { } holder && holder.HoldsMetadata(request.Value.Key, request.Value.Value);

        // After the refusals, before anything is kept or sent. The finished-loading signal is
        // never dropped or counted, because LevelStateSent already stops it being repeated.
        if (!unchanged
            && !WorldCatchup.FinishedLoading(request.Value.Key, request.Value.Value)
            && !WithinBudget(sender, MessageKind.Metadata))
        {
            return;
        }

        // A nickname is metadata like any other, so handling metadata at all
        // opened a way around both nickname guards: the reserved names that stop
        // somebody calling themselves an operator, and the cap on how often a
        // name may change. Neither was reachable before, because this message was
        // dropped and a name could only be set at the handshake.
        if (!unchanged
            && string.Equals(request.Value.Key, "Nickname", StringComparison.OrdinalIgnoreCase)
            && target is { } named)
        {
            var verdict = _nicknames.Allow(
                named.SmallId, request.Value.Value, DateTime.UtcNow);

            if (!verdict.Allowed)
            {
                if (verdict.Report)
                {
                    string more = verdict.Silenced > 0
                        ? $", and {verdict.Silenced} more since the last of these"
                        : "";

                    Log("WARN", $"{named.DisplayName} tried the nickname " +
                                $"'{request.Value.Value}': {verdict.Reason}{more}");
                }

                return;
            }

            // The panel and the lobby read this rather than the metadata, so it
            // showed the name they arrived with while everybody in game saw the
            // new one.
            named.Nickname = request.Value.Value;
        }

        // Kept as well as passed on. The join catch-up sends each player's
        // metadata, and it was only ever what they arrived with, so a nickname or
        // a mod's per-player state reverted for whoever joined next.
        if (!unchanged)
        {
            if (target is { } owner
                && !owner.SetMetadata(request.Value.Key, request.Value.Value)
                && !owner.MetadataCapLogged)
            {
                owner.MetadataCapLogged = true;

                Log("WARN", $"Not keeping all of {owner.DisplayName}'s metadata: a player may hold " +
                            $"{ConnectedPlayer.MaxMetadataKeys} keys of up to " +
                            $"{ConnectedPlayer.MaxMetadataLength} characters each, so players who " +
                            "join later will not get the rest");
            }

            Broadcast(FusionProtocol.BuildMetadataResponse(
                request.Value.PlayerSmallId, request.Value.Key, request.Value.Value), reliable: true);
        }

        // A client says so here when it has finished loading the level, which is
        // the only moment it will accept the level's own state. Anything sent
        // before this was thrown away rather than queued.
        bool finishedLoading = WorldCatchup.FinishedLoading(request.Value.Key, request.Value.Value);

        if (finishedLoading
            && !sender.LevelStateSent
            && HasLevelVariables)
        {
            // Once each. They say when they are ready and the answer is the whole
            // level's state, so repeating the claim would be a cheap way to make
            // the server send it again and again.
            sender.LevelStateSent = true;

            int replayed = SendRpcVariables(sender);

            if (replayed > 0)
            {
                Log("INFO", $"{sender.DisplayName} finished loading, sent {replayed} " +
                            "level variables");
            }

            ReportPacing(sender);
        }

        // Holsters and magazines, once. The send after joining is thrown away by
        // a client still loading, so a loading client gets it only here.
        if (finishedLoading
            && request.Value.PlayerSmallId == sender.SmallId
            && !sender.AttachmentsResent)
        {
            sender.AttachmentsResent = true;
            ReseatAttachments(sender, ReseatAfterLoading);
            ResendOwnVariables(sender, AfterLoadingDelays);
        }
    }

    private void HandleSpawnRequest(ConnectedPlayer sender, byte[] message)
    {
        var request = FusionProtocol.TryReadSpawnRequest(message);

        if (request == null)
        {
            Refuse(sender, "spawn", $"SpawnRequest from {sender.DisplayName} did not parse");
            return;
        }

        // Spawned by the game, not a menu, so a burst of these is what the prop does when used.
        bool guardExempt = request.Value.Source == FusionProtocol.SourceScene
            && Config.SpawnGuardExempt.Any(w => request.Value.Barcode.Contains(w, StringComparison.OrdinalIgnoreCase));

        // First, so a flood of requests that would all be refused is cut off before any other work.
        if (!guardExempt && !_rateLimiter.Allow(sender.SmallId, Clock()))
        {
            Refuse(sender, "spawn", $"Spawn by {sender.DisplayName} denied: over the per-second rate cap");
            return;
        }

        // Before the rank check and at every rank. A duplication mod asks for a
        // holstered barcode again with EntitySource None, and the game asks the same way
        // for loot drops, so the first match is allowed and the barcode is suspected
        // from then on.
        if (Config.BlockHolsterDuplicates
            && request.Value.Source == FusionProtocol.SourceNone
            && !string.IsNullOrWhiteSpace(request.Value.Barcode))
        {
            // One reading for the pair. Two would let the arming check pass on a
            // suspicion that the count then prunes as stale.
            var now = Clock();
            var window = Seconds(Config.HolsterDuplicateWindowSeconds);
            byte? carried = HolsterSlotFor(sender.SmallId, request.Value.Barcode, now);

            // The cheat puts its copy back itself, so the slots stop knowing about it
            // after the first draw and only the suspicion is left to go on.
            if (carried != null || _dupes.Armed(sender.SmallId, request.Value.Barcode, now, window))
            {
                var (attempt, slotIndex) = _dupes.Note(
                    sender.SmallId, request.Value.Barcode, carried, now, window);

                if (attempt > 1)
                {
                    Refuse(sender, "spawn", $"Spawn of '{request.Value.Barcode}' by {sender.DisplayName} " +
                                $"denied: attempt {attempt} to respawn what is in their holster slot {slotIndex}");

                    EnforceSpamVerdict(
                        sender,
                        Guard.StrikeFor(sender, $"asked to spawn '{request.Value.Barcode}' from their " +
                                                $"holster slot {slotIndex}, attempt {attempt}"),
                        "Kicked for duplicating a holstered item");

                    return;
                }

                Log("INFO", $"Holster: {sender.DisplayName} spawned '{request.Value.Barcode}' while their " +
                            $"slot {slotIndex} holds one, allowed as a first match", console: false);
            }
        }

        // blocklist.json is reread when saved; server.json is not, so the exemptions
        // there can be tuned without a restart.
        bool explosion = Config.AllowExplosions
            && request.Value.Barcode.Contains(BuiltInSafety.ExplosionKeyword, StringComparison.OrdinalIgnoreCase);

        // A detonation spawns its explosion for whoever threw it, so it goes past the spawn rank
        // the way a magazine does.
        var exempt = Config.SpawningExempt
            .Concat(Blocklist?.Current?.SpawnExempt ?? Enumerable.Empty<string>())
            .Concat(explosion ? new[] { BuiltInSafety.ExplosionKeyword } : Array.Empty<string>());

        var rankVerdict = SpawnAuthority.Check(
            sender.Permission, Config.Spawning, request.Value.Barcode, exempt,
            request.Value.Source, Config.SpawningExemptSources);

        if (rankVerdict.Blocked)
        {
            Refuse(sender, "spawn", $"Spawn of '{request.Value.Barcode}' by {sender.DisplayName} " +
                        $"denied: {rankVerdict.Reason} (source={request.Value.Source})");
            return;
        }

        var blockVerdict = _blocklist.Check(request.Value.Barcode, sender.Permission);

        if (blockVerdict.Blocked)
        {
            Refuse(sender, "spawn", $"Spawn of '{request.Value.Barcode}' by {sender.DisplayName} " +
                        $"denied by the {blockVerdict.Layer} blocklist: {blockVerdict.Reason}");
            return;
        }

        if (explosion && !_explosions.Allow(sender.SmallId, Config.ExplosionsPerMinute, Clock()))
        {
            Refuse(sender, "spawn", $"Spawn of '{request.Value.Barcode}' by {sender.DisplayName} " +
                        $"denied: over {Config.ExplosionsPerMinute} explosions a minute");
            return;
        }

        var toolVerdict = ToolGate.Check(request.Value.Barcode, sender.Permission, ToolGatesFromConfig());

        if (toolVerdict.Blocked)
        {
            Refuse(sender, "spawn", $"Spawn of '{request.Value.Barcode}' by {sender.DisplayName} " +
                        $"denied: {toolVerdict.Reason}");
            return;
        }

        var pluginSpawn = Plugins?.Spawn.Raise(new Plugins.SpawnEvent(
            sender.PlatformId, sender.DisplayName, sender.Permission,
            request.Value.Barcode, request.Value.Source));

        if (pluginSpawn is { Allowed: false })
        {
            Refuse(sender, "spawn", $"Spawn of '{request.Value.Barcode}' by {sender.DisplayName} " +
                        $"denied by a plugin: {pluginSpawn.Reason}");
            return;
        }

        if (Entities.SpawnedCount >= Config.MaxEntities)
        {
            // Make room from abandoned props rather than refusing. A refused spawn is
            // invisible to the player, they pull the trigger and nothing happens -
            // and once the world is full it stays full, so every spawn after that
            // fails for everyone.
            var evicted = Entities.EvictOldest(Config.EvictBatchSize, inUse: EntitiesInUse(),
                neverCull: Config.NeverCullBarcodes);

            if (evicted.Count > 0)
            {
                DespawnOnClients(evicted);
                Log("INFO", $"World at capacity, evicted {evicted.Count} abandoned entities");
            }

            if (Entities.SpawnedCount >= Config.MaxEntities)
            {
                // Nothing abandoned to take, so take the oldest thing there is.
                // A world that stays full refuses every spawn from every player
                // until somebody restarts the server, which is a worse outcome
                // than one stale prop going.
                // Only things that have sat still for two minutes. Anything in
                // use keeps sending poses, so a player's own work is never taken
                // out from under them, and somebody adding entities quickly
                // cannot aim the eviction at anybody else.
                var forced = Entities.EvictOldest(
                    Config.EvictBatchSize, anyOwner: true, idleFor: TimeSpan.FromMinutes(2),
                    inUse: EntitiesInUse(), neverCull: Config.NeverCullBarcodes);

                if (forced.Count > 0)
                {
                    DespawnOnClients(forced);
                    Log("WARN", $"World still at capacity with nothing abandoned, so the " +
                                $"{forced.Count} entities nobody has touched in two minutes " +
                                "were removed. Set IdleTimeoutSeconds so it does not come to this.");
                }
            }

            if (Entities.SpawnedCount >= Config.MaxEntities)
            {
                Refuse(sender, "spawn", $"Spawn denied: entity limit reached ({Config.MaxEntities}) " +
                            "and nothing could be evicted");
                return;
            }
        }

        // Only what they actually spawned. The last player standing inherits everyone
        // else's leftovers, one player was holding 1071 entities after a night of
        // this, and counting those would have the guard purge and eventually kick
        // whoever stayed longest, for other people's props.
        int owned = Entities.SpawnsOwnedBy(sender.SmallId);
        var verdict = guardExempt ? new SpawnGuard.Verdict(true, false, false, "") : Guard.Check(sender, owned);

        if (Guard.ExemptOverrun is { } overrun)
        {
            Log("WARN", $"Spam guard: {overrun}");
        }

        if (!verdict.Allowed)
        {
            EnforceSpamVerdict(sender, verdict, "Kicked for spawning too many items too quickly");
            return;
        }

        RememberHolder(request.Value.Barcode, sender.SmallId);

        // While the spawner is still here to answer. Everyone else is about to be
        // told about this thing, and the ones who have not got it will go asking.
        AskWhereItComesFrom(sender, request.Value.Barcode);

        ushort entityId = Entities.AllocateId();

        var spawned = Entities.Register(entityId, request.Value.Barcode, sender.SmallId,
            request.Value.Position.X, request.Value.Position.Y, request.Value.Position.Z,
            request.Value.Rotation);

        // Echoed rather than chosen. A real host passes the request's own source
        // through, and it decides how a client treats the thing afterwards.
        //
        // Held to the three the enum has, unlike the host, because we keep it and
        // repeat it to everybody who joins for the rest of the level.
        spawned.Source = request.Value.Source <= FusionProtocol.SourcePlayer
            ? request.Value.Source
            : FusionProtocol.SourcePlayer;

        // The request's transform is the crate root, which the first pose then measures its first body against.
        spawned.SpawnRoot = new SpawnRoot(request.Value.Position, request.Value.Rotation);

        Broadcast(FusionProtocol.BuildSpawnResponse(sender.SmallId, sender.SmallId, entityId,
            request.Value.Barcode, request.Value.Position, request.Value.Rotation,
            request.Value.TrackerId, request.Value.SpawnEffect,
            source: request.Value.Source), reliable: true);

        // Source and effect are logged because they are what tells a reload apart
        // from a spawn menu, which a barcode alone does not.
        Log("SPAWN", $"id={entityId} '{request.Value.Barcode}' by {sender.DisplayName} " +
                    $"(source={request.Value.Source}, effect={request.Value.SpawnEffect})");
    }

    /// <summary>
    /// The spawn gun's delete mode sends a DespawnRequest, which is addressed to the
    /// server alone. Clients only remove an object when they receive a matching
    /// DespawnResponse, so the server has to answer or nothing ever disappears.
    /// </summary>
    /// <summary>
    /// Extended protection for message types that are otherwise relayed unread.
    /// Returns false when the message should be dropped instead of forwarded.
    /// </summary>
    private bool PassesGates(ConnectedPlayer sender, byte tag, byte[] message)
    {
        if (!Config.ExtendedProtection)
        {
            return true;
        }

        switch (tag)
        {
            case GateProtocol.TagPlayerRepDamage:
                float? damage = GateProtocol.TryReadDamage(message);

                if (damage is { } dealt && Config.MaxRemoteDamage > 0 && dealt > Config.MaxRemoteDamage)
                {
                    Log("WARN", $"{sender.DisplayName} sent {dealt:0} damage, over the " +
                                $"{Config.MaxRemoteDamage:0} cap, dropped");
                    return false;
                }

                return HitAllowed(sender, message);

            case GateProtocol.TagPlayerRepTeleport:
                if (!sender.Permission.IsAtLeast(Config.Teleportation))
                {
                    Log("WARN", $"{sender.DisplayName} tried to teleport someone but is " +
                                $"{sender.Permission.ToFusionString()}, not " +
                                $"{Config.Teleportation.ToFusionString()}, dropped");
                    return false;
                }

                return true;

            case GateProtocol.TagPlayerRepAvatar:
                // Every other game gives the model these masses, so a huge one flings whoever it touches.
                var stats = GateProtocol.TryReadAvatarStats(message);
                string? barcode = GateProtocol.TryReadAvatarBarcode(message);

                if (stats == null || barcode == null)
                {
                    Log("WARN", $"{sender.DisplayName} sent an avatar with no readable stats or barcode, dropped");
                    return false;
                }

                var statsVerdict = AvatarStatsCheck.Check(stats, Config);

                if (statsVerdict.Problem is { } statsProblem)
                {
                    // A small avatar is an ordinary thing to wear, so it is pulled into
                    // the limits and relayed rather than taken off the player.
                    byte[]? clamped = statsVerdict.Impossible ? null : AvatarStatsCheck.Clamp(stats, Config);

                    // A bound of infinity or a subnormal one makes the clamp land on a value
                    // no avatar can have, so the clamped block is checked rather than trusted.
                    if (clamped == null
                        || AvatarStatsCheck.Problem(clamped, Config) != null
                        || !GateProtocol.TryWriteAvatarStats(message, clamped))
                    {
                        Log("WARN", $"{sender.DisplayName} sent an avatar with {statsProblem}, dropped");

                        // Only values no real avatar has count, so a big modded avatar is never kicked for its size.
                        if (statsVerdict.Impossible && _avatarStrikes.Strike(sender.SmallId, Clock()))
                        {
                            Kick(sender.SmallId, "Kicked for sending impossible avatar stats");
                        }

                        return false;
                    }

                    Log("WARN", $"{sender.DisplayName} sent an avatar with {statsProblem}, clamped to the limits");
                }

                var verdict = _blocklist.Check(barcode, sender.Permission);

                if (verdict.Blocked)
                {
                    Log("WARN", $"{sender.DisplayName} tried to wear '{barcode}', denied by " +
                                $"the {verdict.Layer} blocklist: {verdict.Reason}");
                    return false;
                }

                return true;

            case GateProtocol.TagSlowMoButton:
                if (Config.SlowMoMode == 0)
                {
                    Log("WARN", $"{sender.DisplayName} pressed slow motion, which is disabled, dropped");
                    return false;
                }

                return true;

            default:
                return true;
        }
    }

    /// <summary>Ids removed in the last few seconds, so a resent despawn for one is dropped.</summary>
    private readonly RecentRemovals _recentRemovals;

    /// <summary>
    /// Ids removed in the last half hour. A client still downloading a mod drops the despawn, then
    /// spawns the item anyway once the download ends.
    /// </summary>
    private readonly RecentRemovals _removedThisLevel;

    /// <summary>The leaver behind each prop DespawnCarried is removing, as they are already out of Players.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, ulong> _carriedBy = new();

    /// <summary>Live ids the server learned of as level objects, with no barcode. Locked, as removals come from any thread.</summary>
    private readonly HashSet<ushort> _scenePropIds = new();

    private void NoteScenePropId(ushort id)
    {
        lock (_scenePropIds)
        {
            _scenePropIds.Add(id);
        }
    }

    /// <summary>A scene prop is left out, or a late data request for it would despawn part of the level.</summary>
    private void NoteRemovedThisLevel(ushort id)
    {
        lock (_scenePropIds)
        {
            if (_scenePropIds.Remove(id))
            {
                return;
            }
        }

        _removedThisLevel.Note(id);
    }

    private void HandleDespawnRequest(ConnectedPlayer sender, byte[] message)
    {
        var request = ServerProtocol.TryReadDespawnRequest(message);

        if (request == null)
        {
            Log("WARN", $"DespawnRequest from {sender.DisplayName} did not parse");
            return;
        }

        var (entityId, despawnEffect) = request.Value;
        var target = Entities.Get(entityId);

        // Later joiners are given a kept prop back, so despawning it here split the world in two.
        // Whatever the rank, it goes from the control panel.
        if (target is { Persistent: true })
        {
            Refuse(sender, "despawn", $"{sender.DisplayName} tried to despawn kept prop {entityId} " +
                        $"('{target.ShortName}'); remove it from the control panel");
            return;
        }

        if (Config.ExtendedProtection
            && target != null
            && !DespawnAuthority.MayDespawn(target.OwnerSmallId, sender.SmallId, sender.Permission))
        {
            Refuse(sender, "despawn", $"{sender.DisplayName} tried to despawn entity {entityId}, " +
                        "which belongs to someone else");
            return;
        }

        // A tool resends a despawn, and every copy for an id already gone went to everybody again.
        if (target == null && _recentRemovals.Contains(entityId))
        {
            return;
        }

        Entities.Remove(entityId);

        Broadcast(ServerProtocol.WriteDespawnResponse(sender.SmallId, entityId, despawnEffect),
            reliable: true);

        Log("INFO", $"Despawn: id={entityId} by {sender.DisplayName}");
    }

    /// <summary>
    /// What a spawn guard strike does: say so, take back what they spawned, and
    /// remove them once the strikes run out.
    /// </summary>
    private void EnforceSpamVerdict(ConnectedPlayer sender, SpawnGuard.Verdict verdict, string kickReason)
    {
        Log("WARN", $"Spam guard: {sender.DisplayName} {verdict.Reason}");

        if (verdict.Purge)
        {
            int purged = PurgeEntitiesOf(sender.SmallId);

            if (purged > 0)
            {
                Log("WARN", $"Removed {purged} entities spawned by {sender.DisplayName}");
            }
        }

        if (verdict.Kick)
        {
            Kick(sender.SmallId, kickReason);
        }
    }

    /// <summary>Logs a refused request without letting a flood of them stall the server, and kicks whoever floods.</summary>
    private void Refuse(ConnectedPlayer sender, string kind, string line)
    {
        var verdict = _refusals.Note(sender.SmallId, kind, Clock());

        if (verdict.Log)
        {
            Log("WARN", verdict.Suppressed > 0 ? $"{line} ({verdict.Suppressed} more like it before this)" : line);
        }

        if (verdict.Kick)
        {
            Kick(sender.SmallId, "Flooding the server with refused requests");
        }
    }

    /// <summary>
    /// Whether one more message of this kind from them fits their allowance. Limited
    /// like the spawn guard: only while anti-spam is on, and never at the exempt rank.
    /// </summary>
    private bool WithinBudget(ConnectedPlayer sender, MessageKind kind)
        => !Config.AntiSpamEnabled
        || sender.Permission.IsAtLeast(Config.AntiSpamExemptLevel)
        || _budget.Allow(sender.SmallId, kind, Clock());

    /// <summary>
    /// A client holding another player sends them a hit on every physics tick, which knocks them
    /// out, so hits on a held player are dropped and the rest are held to an allowance.
    /// </summary>
    private bool HitAllowed(ConnectedPlayer sender, byte[] message)
    {
        if (ServerProtocol.ReadRoute(message).Target is not { } target)
        {
            return true;
        }

        if (_grabs.HoldersOf(target).Contains(sender.SmallId))
        {
            _hits.DropWhileHolding(sender.SmallId, target, Clock());
            return false;
        }

        return _hits.Allow(sender.SmallId, target, Clock());
    }

    /// <summary>
    /// Whether this avatar is the one last relayed for them, inside AvatarRepeatSeconds. Fusion
    /// rebuilds the rig on every client for each copy, and the owner's rank skips the allowance.
    /// </summary>
    private bool RepeatedAvatar(ConnectedPlayer sender, string worn, byte[]? stats)
    {
        DateTime now = Clock();

        if (Config.AvatarRepeatSeconds <= 0
            || sender.AvatarRelayedAt is not { } last
            || now < last
            || now - last >= TimeSpan.FromSeconds(Config.AvatarRepeatSeconds)
            || worn != sender.AvatarBarcode
            || stats == null
            || !stats.AsSpan().SequenceEqual(sender.AvatarStats))
        {
            return false;
        }

        if (sender.RepeatAvatarsDropped++ == 0)
        {
            sender.RepeatAvatarsFirstDrop = now;
        }

        return true;
    }

    /// <summary>One line per player and kind for messages dropped over the allowance, at most once a minute.</summary>
    private void LogDroppedMessages()
    {
        foreach (var player in Players.Players)
        {
            if (player.RepeatAvatarsDropped > 0 && Clock() - player.RepeatAvatarsFirstDrop >= TimeSpan.FromMinutes(1))
            {
                Log("WARN", $"Dropped {player.RepeatAvatarsDropped} repeated avatar messages from " +
                            $"{player.DisplayName} ({player.AvatarBarcode})");
                player.RepeatAvatarsDropped = 0;
            }
        }

        foreach (var (smallId, kind, dropped) in _budget.DueSummaries(Clock()))
        {
            string name = Players.Get(smallId)?.DisplayName ?? $"player {smallId}";

            // Ownership requests stay in the detailed log. Every impact sends one, so a busy
            // evening summarises a player most minutes and the console would fill with it.
            Log("WARN", $"Dropped {dropped} {MessageBudget.Word(kind)} messages from {name} in the last minute",
                console: kind != MessageKind.Ownership);
        }

        foreach (var (attacker, target, dropped, whileHolding) in _hits.DueSummaries(Clock()))
        {
            string from = Players.Get(attacker)?.DisplayName ?? $"player {attacker}";
            string on = Players.Get(target)?.DisplayName ?? $"player {target}";
            string held = whileHolding > 0 ? $", {whileHolding} while holding them" : "";
            Log("WARN", $"Dropped {dropped} hits from {from} on {on} in the last minute{held}");
        }
    }

    // ---- moderation ----

    public const string PermissionMetadataKey = "PermissionLevel";

    /// <summary>
    /// Handles a moderation command a player issued from the in-game menu. The client
    /// hides the buttons it thinks you may not use, but that is only a hint, the
    /// server is the thing that actually decides.
    /// </summary>
    private void HandlePermissionCommand(ConnectedPlayer sender, byte[] message)
    {
        var request = ServerProtocol.TryReadPermissionCommand(message);

        if (request == null)
        {
            Log("WARN", $"A moderation command from {sender.DisplayName} did not parse");
            return;
        }

        var (command, targetId) = request.Value;

        if (!targetId.HasValue)
        {
            Log("WARN", $"{sender.DisplayName} sent a {command} naming nobody");
            return;
        }

        if (targetId.Value == PlayerRegistry.ServerSmallId)
        {
            Log("WARN", $"{sender.DisplayName} tried to {command} SmallID 0, which is the server");
            return;
        }

        var target = Players.Get(targetId.Value);

        // Every one of these used to return in silence, so a moderator pressing
        // the button saw nothing happen and there was nothing in the log either.
        if (target == null)
        {
            Log("WARN", $"{sender.DisplayName} tried to {command} SmallID " +
                        $"{targetId.Value}, who is no longer connected");
            return;
        }

        if (target.SmallId == sender.SmallId)
        {
            Log("WARN", $"{sender.DisplayName} tried to {command} themselves");
            return;
        }

        void Deny(string action, PermissionLevel required)
        {
            var verdict = Moderation.Check(
                action, sender.Permission, target.Permission, required);

            Log("WARN", $"{sender.DisplayName} tried to {action} {target.DisplayName}: " +
                        $"{verdict.Reason}");
        }

        var pluginModeration = Plugins?.Moderation.Raise(new Plugins.ModerationEvent(
            sender.PlatformId, sender.DisplayName, target.PlatformId, command.ToString()));

        if (pluginModeration is { Allowed: false })
        {
            Log("WARN", $"{sender.DisplayName} tried to {command} {target.DisplayName}, " +
                        $"refused by a plugin: {pluginModeration.Reason}");
            return;
        }

        switch (command)
        {
            case ServerProtocol.PermissionCommand.Kick:
                if (!Moderation.Check("kick", sender.Permission, target.Permission,
                        Config.Kicking).Allowed)
                {
                    Deny("kick", Config.Kicking);
                    return;
                }

                Log("WARN", $"{sender.DisplayName} kicked {target.DisplayName}");
                Kick(target.SmallId, $"Kicked by {sender.DisplayName}");
                return;

            case ServerProtocol.PermissionCommand.Ban:
                if (!Moderation.Check("ban", sender.Permission, target.Permission,
                        Config.Banning).Allowed)
                {
                    Deny("ban", Config.Banning);
                    return;
                }

                Log("WARN", $"{sender.DisplayName} banned {target.DisplayName}");
                Ban(target.PlatformId, target.Username, $"Banned by {sender.Username}");
                return;

            case ServerProtocol.PermissionCommand.TeleportToThem:
            case ServerProtocol.PermissionCommand.TeleportToMe:
                if (!sender.Permission.IsAtLeast(Config.Teleportation))
                {
                    Deny("teleport", Config.Teleportation);
                    return;
                }

                if (!sender.HasPosition || !target.HasPosition)
                {
                    Log("WARN", $"{sender.DisplayName} tried to teleport {target.DisplayName} " +
                                "but one of them has not reported a position yet");
                    return;
                }

                // Relay drops anything addressed to the server, so passing the request
                // on did nothing at all. The server has to send the teleport itself.
                var plan = TeleportPlanner.For(command,
                    sender.SmallId, sender.LastPosition,
                    target.SmallId, target.LastPosition);

                if (plan is not { } move || Players.Get(move.MoveSmallId) is not { } moved)
                {
                    return;
                }

                SendTo(moved.Connection,
                    ServerProtocol.WritePlayerTeleport(sender.SmallId, move.To), reliable: true);

                Log("INFO", $"{sender.DisplayName} teleported {moved.DisplayName}");
                return;
        }
    }

    /// <summary>
    /// Answers a client that is missing the current level and wants to know which
    /// mod.io mod to fetch. A real host reads this out of its own installed pallets;
    /// a headless server has none, so it repeats what the operator configured.
    /// </summary>
    /// <summary>Who has been seen using each barcode, so requests can be brokered.</summary>
    private readonly Dictionary<string, HashSet<byte>> _barcodeHolders = new();

    /// <summary>How many barcodes somebody is known to hold. Exposed so leaving and level changes can be seen to shrink it.</summary>
    public int BarcodesWithHolders => _barcodeHolders.Count;

    /// <summary>Forwarded requests, so the reply can be matched back to its barcode.</summary>
    private readonly Dictionary<(byte Requester, uint Tracker), (string Barcode, DateTime Asked)>
        _pendingModInfo = new();

    /// <summary>Who has already been asked about a barcode, so nobody is asked twice.</summary>
    private readonly HashSet<(string Barcode, byte Holder)> _askedFor = new();

    /// <summary>Tracker ids for the server's own questions. Counts from one.</summary>
    private uint _modInfoTracker = 1;

    private const int MaxPendingModInfo = 512;
    private const int MaxAskedFor = 4096;
    private static readonly TimeSpan ModInfoPatience = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A question nobody answers is never removed, so this drops the ones whose
    /// asker gave up long ago. Fusion waits five seconds; thirty is generous.
    /// </summary>
    private void PruneModInfo()
    {
        var cutoff = DateTime.UtcNow - ModInfoPatience;

        foreach (var key in _pendingModInfo
                     .Where(p => p.Value.Asked < cutoff)
                     .Select(p => p.Key)
                     .ToList())
        {
            _pendingModInfo.Remove(key);
        }

        if (_pendingModInfo.Count > MaxPendingModInfo)
        {
            foreach (var key in _pendingModInfo
                         .OrderBy(p => p.Value.Asked)
                         .Take(_pendingModInfo.Count - MaxPendingModInfo)
                         .Select(p => p.Key)
                         .ToList())
            {
                _pendingModInfo.Remove(key);
            }
        }
    }

    /// <summary>
    /// Asks a player where a barcode comes from, so the server can hand the answer
    /// to anybody else who needs it.
    ///
    /// A client that meets something it has not got asks whoever owns it, never the
    /// server, so none of that traffic taught the server anything. It then had
    /// nothing to say when somebody joined after the owner left, or when the owner
    /// installed the mod by hand and so had no mod.io listing to quote. Asking once,
    /// when a barcode first appears, fills the catalogue while the owner is still
    /// here.
    /// </summary>
    private void AskWhereItComesFrom(ConnectedPlayer holder, string barcode)
    {
        if (string.IsNullOrWhiteSpace(barcode) ||
            IsBaseGame(barcode) ||
            Config.FindMod(barcode) != null ||
            _askedFor.Count >= MaxAskedFor ||
            !_askedFor.Add((barcode, holder.SmallId)))
        {
            return;
        }

        PruneModInfo();

        uint tracker = _modInfoTracker++;
        _pendingModInfo[(PlayerRegistry.ServerSmallId, tracker)] = (barcode, DateTime.UtcNow);

        SendTo(holder.Connection,
            ServerProtocol.WriteModInfoRequest(holder.SmallId, barcode, tracker),
            reliable: true);
    }

    /// <summary>
    /// Content that ships with the game. Everybody already has it, and a client
    /// asked about one answers nothing because there is no mod.io listing behind
    /// it, so asking would fill the asked list with questions that never resolve.
    /// </summary>
    private static bool IsBaseGame(string barcode)
        => barcode.StartsWith("SLZ.", StringComparison.OrdinalIgnoreCase) ||
           barcode.StartsWith("fa534c5a868247138f50c62e424c4144.", StringComparison.OrdinalIgnoreCase) ||
           barcode.StartsWith("c3534c5a", StringComparison.OrdinalIgnoreCase);

    private void RememberHolder(string barcode, byte smallId)
    {
        if (string.IsNullOrWhiteSpace(barcode))
        {
            return;
        }

        if (!_barcodeHolders.TryGetValue(barcode, out var holders))
        {
            holders = new HashSet<byte>();
            _barcodeHolders[barcode] = holders;
        }

        holders.Add(smallId);
    }

    private void HandleModInfoRequest(ConnectedPlayer sender, byte[] message)
    {
        var request = ServerProtocol.TryReadModInfoRequest(message);

        if (request == null)
        {
            return;
        }

        var (target, barcode, trackerId) = request.Value;

        // A client asking another client, which is what a missing spawnable or
        // avatar produces. It still goes to whoever was asked, but the server
        // answers too when it knows: the owner returns in silence if the mod was
        // installed by hand rather than from mod.io, and the asker then waits out
        // its five second fuse with nothing to show. Fusion keeps only the first
        // reply, so a second one costs nothing.
        if (target.HasValue && target.Value != PlayerRegistry.ServerSmallId)
        {
            Relay(sender, message);

            if (Config.FindMod(barcode) is { } known)
            {
                SendTo(sender.Connection,
                    ServerProtocol.WriteModInfoResponse(sender.SmallId, known.ModId, known.ModFileId,
                        Config.ModPlatform, trackerId),
                    reliable: true);

                Log("INFO", $"{sender.DisplayName} asked {target.Value} about '{barcode}'; " +
                            $"answered from the catalogue as mod.io {known.ModId}");
            }
            else
            {
                Log("INFO", $"{sender.DisplayName} asked {target.Value} about '{barcode}', " +
                            "which the server has no id for");

                // Ask as well, so the next person who needs it is not left waiting
                // on somebody who may have gone by then.
                if (Players.Get(target.Value) is { } owner)
                {
                    AskWhereItComesFrom(owner, barcode);
                }
            }

            return;
        }

        int modId = -1;
        int? fileId = null;

        if (Config.FindMod(barcode) is { } learned)
        {
            modId = learned.ModId;
            fileId = learned.ModFileId;
        }
        else if (Config.Levels.FirstOrDefault(l => l.Barcode == barcode && l.ModId > 0) is { } level)
        {
            modId = level.ModId;
            fileId = level.ModFileId;
        }
        else if (barcode == Config.LevelBarcode && Config.LevelModId > 0)
        {
            modId = Config.LevelModId;
            fileId = Config.LevelModFileId;
        }

        if (modId > 0)
        {
            SendTo(sender.Connection,
                ServerProtocol.WriteModInfoResponse(sender.SmallId, modId, fileId, Config.ModPlatform, trackerId),
                reliable: true);

            Log("INFO", $"Answered {sender.DisplayName}: '{barcode}' is mod.io {modId}");
            return;
        }

        // The server owns no mods, so it cannot look this up itself, but whoever
        // spawned the item can. Hand the question to them; their reply is already
        // addressed back to the asker, and the server learns the answer in passing.
        byte? holder = FindHolder(barcode, except: sender.SmallId);

        if (holder.HasValue &&
            ServerProtocol.RetargetToTarget(ServerProtocol.StampSender(message, sender.SmallId), holder.Value)
                is { } forwarded &&
            Players.Get(holder.Value) is { } holderPlayer)
        {
            PruneModInfo();
            _pendingModInfo[(sender.SmallId, trackerId)] = (barcode, DateTime.UtcNow);

            SendTo(holderPlayer.Connection, forwarded, reliable: true);

            Log("INFO", $"Asked {holderPlayer.DisplayName} where '{barcode}' comes from, " +
                        $"for {sender.DisplayName}");
            return;
        }

        Log("WARN", $"{sender.DisplayName} asked for mod info on '{barcode}', " +
                    "nobody here knows it, so they cannot download it");
    }

    /// <summary>Picks a connected player known to have a barcode.</summary>
    private byte? FindHolder(string barcode, byte except)
    {
        if (_barcodeHolders.TryGetValue(barcode, out var holders))
        {
            foreach (byte candidate in holders)
            {
                if (candidate != except && Players.Get(candidate) != null)
                {
                    return candidate;
                }
            }
        }

        // Fall back to whoever currently owns one in the world.
        var owner = Entities.Entities
            .FirstOrDefault(e => e.Barcode == barcode && e.OwnerSmallId.HasValue && e.OwnerSmallId != except);

        return owner?.OwnerSmallId is { } id && Players.Get(id) != null ? id : null;
    }

    /// <summary>
    /// Watches replies going past so the server builds up a catalogue of the mods its
    /// players use. Once learned, a barcode can be served directly, including to
    /// someone who joins long after the original owner left.
    /// </summary>
    private void HandleModInfoResponse(ConnectedPlayer sender, byte[] message)
    {
        var response = ServerProtocol.TryReadModInfoResponse(message);

        if (response is { } r && r.Target.HasValue &&
            _pendingModInfo.Remove((r.Target.Value, r.TrackerId), out var pending) &&
            r.ModId > 0)
        {
            RememberHolder(pending.Barcode, sender.SmallId);

            if (Config.LearnMod(pending.Barcode, r.ModId, r.ModFileId))
            {
                Config.Save(Program.ConfigPath);
                Log("INFO", $"Learned '{pending.Barcode}' is mod.io {r.ModId}, " +
                            "the server can serve it from now on");
            }

            // The server asked this one itself, so there is nobody to pass it to.
            if (r.Target.Value == PlayerRegistry.ServerSmallId)
            {
                return;
            }
        }

        Relay(sender, message);
    }

    // ---- world control ----

    /// <summary>
    /// Removes every entity a player owns, telling all clients to despawn them.
    /// Used when the spam guard trips, so the flood is cleaned up rather than left
    /// hanging in everyone's world.
    /// </summary>
    /// <summary>
    /// Sends a module message to one player, stamped as coming from the server.
    /// Some mods refuse anything whose sender is not the server, so the small id
    /// is not the plugin's to choose.
    /// </summary>
    public void SendModuleTo(ulong platformId, long handlerTag, byte[] payload)
    {
        if (Players.GetByPlatformId(platformId) is not { } target)
        {
            return;
        }

        SendTo(target.Connection, ModuleProtocol.WriteModuleToClients(
            handlerTag, PlayerRegistry.ServerSmallId, payload), reliable: true);
    }

    /// <summary>Sends a module message to everybody, stamped as from the server.</summary>
    public void BroadcastModule(long handlerTag, byte[] payload)
        => Broadcast(ModuleProtocol.WriteModuleToClients(
            handlerTag, PlayerRegistry.ServerSmallId, payload), reliable: true);

    /// <summary>
    /// Puts the world in front of somebody who has just arrived.
    ///
    /// A relay is not a host, and Fusion's own catch-up runs on the host alone,
    /// so nothing tells a joining player what already exists. Every entity we
    /// know about is sent as the spawn it originally was, with its own ID and its
    /// original owner, so the newcomer agrees with everybody else about which
    /// entity is which.
    ///
    /// No spawn effect, because these are not being spawned now. Once a client
    /// knows an entity exists it asks that entity's owner for the rest, which is
    /// how a holstered gun ends up in the right hand rather than on the floor.
    /// </summary>
    /// <returns>How many were sent.</returns>
    private int SendWorldCatchup(ConnectedPlayer player)
    {
        var replay = WorldCatchup.For(Entities.Entities);

        int sent = 0;

        foreach (var entity in replay)
        {
            _catchup.Enqueue(player, () => CatchupSpawnFor(entity, player), reliable: true);

            sent++;
        }

        return sent;
    }

    /// <summary>The spawn that puts an entity in front of one player, or null once it is gone.</summary>
    /// <param name="atKeptSpot">Place a kept prop where it was kept, as a joiner is shown it, or where it lies now.</param>
    private byte[]? CatchupSpawnFor(TrackedEntity entity, ConnectedPlayer player, bool atKeptSpot = true)
    {
        // Gone, or this id now belongs to something else, by the time this is sent.
        if (!ReferenceEquals(Entities.Get(entity.Id), entity))
        {
            return null;
        }

        // An owner every client will agree on. A client registers what it is
        // told it owns with its own update loop and starts sending poses for
        // it, so naming the person being caught up meant each new arrival
        // took ownership of every ownerless prop and they all simulated the
        // same object against each other. That is what flinging looks like.
        //
        // Adopting rather than naming one for this message alone, so the next
        // person told about it hears the same answer.
        //
        // Only what somebody rides or holds, or a plugin spawned, and a kept prop
        // while kept props are not frozen. Anything else goes as owned by player 0,
        // who is nobody, so every game freezes it and the first grab claims it.
        bool frozenKept = entity.Persistent && Config.FreezeKeptProps;
        byte owner = entity.OwnerSmallId
            ?? (((entity.PluginSpawned || entity.Persistent) && !frozenKept) || entity.Occupied
                || HoldersOf(entity.Id).Count > 0
                ? Adopt(entity, player)
                : PlayerRegistry.ServerSmallId);

        // A kept prop goes where it was kept. Its owner's game can report it
        // anywhere, even before that game has loaded the level.
        var keptAt = atKeptSpot ? entity.KeptAt : null;
        var (x, y, z) = keptAt ?? (entity.X, entity.Y, entity.Z);
        byte[] rotation = keptAt != null ? entity.KeptRotation : RestingRotation(entity);
        var position = new Vec3(x, y, z);

        // A spawn places the root, but a pose only tells us where the first body is.
        if (keptAt == null && entity.RootOffset?.Apply(position, rotation) is { } root)
        {
            position = root.Position;
            rotation = root.Rotation;
        }

        // Not tracker zero. A client counts its own spawn trackers up from
        // zero, and a catch-up naming a tracker it is waiting on would fire
        // that callback with the wrong thing. Nothing counts this high.
        return FusionProtocol.BuildSpawnResponse(
            owner, owner,
            entity.Id, entity.Barcode,
            position, rotation,
            CatchupTracker,
            spawnEffect: false, source: entity.Source);
    }

    /// <summary>
    /// Gives an ownerless entity to somebody, once, so every catch-up after this
    /// names the same person. The longest-standing player rather than the newest,
    /// because they are the least likely to leave next.
    /// </summary>
    private byte Adopt(TrackedEntity entity, ConnectedPlayer joining)
    {
        // Somebody who is already here, so the newcomer is never told it owns
        // something it is only being introduced to. A real host never does that,
        // and on the receiving client it also fires the spawn callback for
        // tracker 0, which is a real tracker number somebody may be waiting on.
        byte owner = Players.SteadiestPlayer(except: joining.SmallId)?.SmallId ?? joining.SmallId;

        Entities.SetOwner(entity.Id, owner);

        // They did not spawn it, so it must not count against their limits.
        // A plugin spawn is never inherited, so it stays safe from the cull
        // timeout even once the server that placed it has a joiner.
        entity.Inherited = !entity.PluginSpawned;
        AnnounceOwner(entity.Id, owner);

        return owner;
    }

    /// <summary>
    /// Registers this level's placed props, once, the first time anybody needs them.
    ///
    /// Only registering. The catch-up above sends every entity it knows about,
    /// props included, so sending them here as well put each prop on a client
    /// twice. They are registered ownerless. With FreezeKeptProps they stay that way,
    /// or else the catch-up adopts each one to an online player. Being persistent is what stops a cull taking them.
    /// </summary>
    private void EnsurePersistentProps(ConnectedPlayer player)
    {
        if (Props is not { } store)
        {
            return;
        }

        var claimed = new HashSet<ushort>();

        foreach (var prop in store.For(Config.LevelBarcode))
        {
            var existing = ClaimKept(prop, claimed);

            ushort id;

            if (existing != null)
            {
                id = existing.Id;
            }
            else
            {
                id = Entities.AllocateId();

                var tracked = Entities.Register(id, prop.Barcode, player.SmallId,
                    prop.X, prop.Y, prop.Z, prop.RotationBytes());

                tracked.Persistent = true;
                tracked.KeptAt = (prop.X, prop.Y, prop.Z);
                tracked.KeptRotation = prop.RotationBytes();
                Entities.SetOwner(id, null);
            }

            claimed.Add(id);
        }
    }

    /// <summary>
    /// The live kept entity a record belongs to. Props side by side can both be in
    /// range of one entity, so each record takes the closest one not yet taken.
    /// </summary>
    private TrackedEntity? ClaimKept(Props.PersistentProp prop, HashSet<ushort> claimed)
        => Entities.Entities
            .Where(e => e.Persistent
                && !claimed.Contains(e.Id)
                && string.Equals(e.Barcode, prop.Barcode, StringComparison.OrdinalIgnoreCase)
                && MatchesKeptPosition(e, prop))
            .OrderBy(e => KeptDistanceSquared(e, prop))
            .FirstOrDefault();

    /// <summary>
    /// Matches a kept record against where the entity was kept, not where it has
    /// since settled to, falling back to its live position for one with no record.
    /// </summary>
    private static bool MatchesKeptPosition(TrackedEntity entity, Props.PersistentProp prop)
    {
        var (x, y, z) = entity.KeptAt ?? (entity.X, entity.Y, entity.Z);

        return Math.Abs(x - prop.X) < 0.5f
            && Math.Abs(y - prop.Y) < 0.5f
            && Math.Abs(z - prop.Z) < 0.5f;
    }

    private static float KeptDistanceSquared(TrackedEntity entity, Props.PersistentProp prop)
    {
        var (x, y, z) = entity.KeptAt ?? (entity.X, entity.Y, entity.Z);

        return (x - prop.X) * (x - prop.X) + (y - prop.Y) * (y - prop.Y) + (z - prop.Z) * (z - prop.Z);
    }

    /// <summary>Marks a tracked entity to be put back after a restart.</summary>
    public bool KeepProp(ushort entityId, string note)
    {
        if (Props is not { } store || Entities.Get(entityId) is not { } entity)
        {
            return false;
        }

        // The ends of a constraint are tracked under a barcode the server made
        // up. Writing one to the file would put it back on every restart as a
        // spawn of something no pallet has, and the entity that came back would
        // not be marked synthetic, so it would reach the join catch-up too.
        if (entity.Synthetic)
        {
            Log("WARN", $"'{entity.ShortName}' is part of a constraint, not a prop, " +
                        "so it cannot be kept");
            return false;
        }

        // A second record would bring a second copy back on the next join, and Drop
        // only removes one. Drop it first to keep it somewhere else.
        if (entity.Persistent)
        {
            Log("INFO", $"'{entity.ShortName}' is already kept; drop it to keep it somewhere else");
            return false;
        }

        entity.Persistent = true;
        entity.KeptAt = (entity.X, entity.Y, entity.Z);
        entity.KeptRotation = entity.Rotation.ToArray();

        store.Add(new Props.PersistentProp
        {
            Barcode = entity.Barcode,
            Level = Config.LevelBarcode,
            X = entity.X,
            Y = entity.Y,
            Z = entity.Z,
            Rotation = Convert.ToHexString(entity.Rotation),
            Note = note,
        });

        store.Save();

        // Frozen, its keeper keeps simulating it until the sweep hands it to nobody and tells
        // everybody. Otherwise the next join catch-up adopts it to an online player.
        if (!Config.FreezeKeptProps)
        {
            Entities.SetOwner(entityId, null);
        }

        Log("INFO", $"'{entity.ShortName}' will be put back on {Config.LevelTitle}");
        return true;
    }

    /// <summary>
    /// Stops putting a prop back, and lets the culls have it again. Returns false
    /// for an entity that does not exist or is not kept.
    /// </summary>
    public bool ForgetProp(ushort entityId)
    {
        if (Props is not { } store || Entities.Get(entityId) is not { Persistent: true } entity)
        {
            return false;
        }

        entity.Persistent = false;

        var (x, y, z) = entity.KeptAt ?? (entity.X, entity.Y, entity.Z);
        entity.KeptAt = null;
        entity.KeptRotation = Array.Empty<byte>();

        if (!store.Remove(entity.Barcode, Config.LevelBarcode, x, y, z))
        {
            Log("WARN", $"'{entity.ShortName}' had no record where it was kept, so none was removed");
        }

        store.Save();

        Log("INFO", $"'{entity.ShortName}' will not be put back");
        return true;
    }

    /// <summary>Every kept entity in the world, with the note on the record the join catch-up links it to.</summary>
    public List<(TrackedEntity Entity, string Note)> KeptProps()
    {
        var claimed = new HashSet<ushort>();
        var notes = new Dictionary<ushort, string>();

        foreach (var prop in Props?.For(Config.LevelBarcode) ?? Array.Empty<Props.PersistentProp>())
        {
            if (ClaimKept(prop, claimed) is { } entity)
            {
                claimed.Add(entity.Id);
                notes[entity.Id] = prop.Note;
            }
        }

        return Entities.Entities
            .Where(e => e.Persistent)
            .Select(e => (e, notes.GetValueOrDefault(e.Id, "")))
            .ToList();
    }

    public IEnumerable<ConnectedPlayer> OnlineStaff()
        => Players.Players.Where(p => p.Permission.IsAtLeast(PermissionLevel.Operator));

    /// <summary>Sends an online Operator or Owner to 1 m above a tracked entity. Returns why not, or null once sent.</summary>
    public string? TeleportStaffTo(byte smallId, ushort entityId, string by)
    {
        if (Players.Get(smallId) is not { } player)
        {
            return "That player is not online.";
        }

        if (!player.Permission.IsAtLeast(PermissionLevel.Operator))
        {
            return "Only an Operator or Owner can be teleported from here.";
        }

        if (Entities.Get(entityId) is not { } entity)
        {
            return "That prop is no longer in the world.";
        }

        SendTo(player.Connection,
            ServerProtocol.WritePlayerTeleport(player.SmallId, new Vec3(entity.X, entity.Y + 1f, entity.Z)),
            reliable: true);

        Log("INFO", $"{by} teleported {player.DisplayName} to {entity.ShortName} (id {entityId})");
        return null;
    }

    /// <summary>
    /// Brings everybody to one player. For gathering a server up before a round,
    /// or getting people out of somewhere they have fallen into.
    ///
    /// A player who has not reported a position yet is left where they are, since
    /// there is nothing to send them to and moving them to the origin would drop
    /// them through the level.
    /// </summary>
    /// <returns>How many were moved, and how many were skipped.</returns>
    public (int Moved, int Skipped) GatherEveryoneTo(byte targetSmallId)
    {
        if (Players.Get(targetSmallId) is not { } target || !target.HasPosition)
        {
            return (0, 0);
        }

        int moved = 0;
        int skipped = 0;

        foreach (var player in Players.Players)
        {
            if (player.SmallId == targetSmallId)
            {
                continue;
            }

            if (!player.HasPosition)
            {
                skipped++;
                continue;
            }

            SendTo(player.Connection,
                ServerProtocol.WritePlayerTeleport(targetSmallId, target.LastPosition),
                reliable: true);

            moved++;
        }

        Log("WARN", $"Everyone was brought to {target.DisplayName}: {moved} moved" +
                    (skipped > 0 ? $", {skipped} had no position yet" : ""));

        return (moved, skipped);
    }

    /// <summary>
    /// Removes one entity for a plugin, the way the panel's Remove does: a kept prop
    /// stops being kept first, or the next restart puts it straight back.
    /// </summary>
    public bool RemoveEntity(ushort entityId)
    {
        if (Entities.Get(entityId) is { Persistent: true })
        {
            ForgetProp(entityId);
        }

        return DespawnEntity(entityId);
    }

    /// <summary>Removes one entity and tells the clients. For plugins.</summary>
    public bool DespawnEntity(ushort entityId)
    {
        if (!Entities.Remove(entityId))
        {
            return false;
        }

        DespawnOnClients(new[] { entityId });
        return true;
    }

    /// <summary>
    /// Puts a crate into the world for a plugin, announced the way the join catch-up
    /// announces a kept prop. With nobody connected it is only registered, and the
    /// catch-up tells whoever joins.
    /// </summary>
    /// <returns>The new entity id, or 0 when the barcode is empty.</returns>
    public ushort SpawnForPlugin(string barcode, float x, float y, float z, byte[] rotation)
    {
        if (string.IsNullOrWhiteSpace(barcode))
        {
            return 0;
        }

        ushort id = Entities.AllocateId();
        byte? owner = Players.SteadiestPlayer()?.SmallId;

        var spawned = Entities.Register(id, barcode, owner ?? 0, x, y, z, rotation);
        spawned.PluginSpawned = true;
        spawned.SpawnRoot = new SpawnRoot(new Vec3(x, y, z), rotation);
        Entities.SetOwner(id, owner);

        if (owner is { } named)
        {
            Broadcast(FusionProtocol.BuildSpawnResponse(named, named, id, barcode,
                new Vec3(x, y, z), rotation, CatchupTracker, spawnEffect: false), reliable: true);
        }

        Log("SPAWN", $"id={id} '{barcode}' by a plugin");
        return id;
    }

    /// <summary>
    /// Puts a crate into the world for a plugin, owned by one player, so their game
    /// simulates it and can holster it. Refused as a player's own spawn would be when
    /// the blocklist names it or the world is full.
    /// </summary>
    /// <returns>The new entity id, or 0 when refused or the player is not here.</returns>
    public ushort SpawnForPlayer(string barcode, float x, float y, float z, byte[] rotation, ulong platformId)
    {
        if (string.IsNullOrWhiteSpace(barcode) || Players.GetByPlatformId(platformId) is not { } owner)
        {
            return 0;
        }

        if (_blocklist.Check(barcode, owner.Permission).Blocked || Entities.SpawnedCount >= Config.MaxEntities)
        {
            Log("WARN", $"A plugin spawn of '{barcode}' for {owner.DisplayName} was refused");
            return 0;
        }

        ushort id = Entities.AllocateId();

        var spawned = Entities.Register(id, barcode, owner.SmallId, x, y, z, rotation);
        spawned.PluginSpawned = true;
        spawned.SpawnRoot = new SpawnRoot(new Vec3(x, y, z), rotation);

        Broadcast(FusionProtocol.BuildSpawnResponse(owner.SmallId, owner.SmallId, id, barcode,
            new Vec3(x, y, z), rotation, CatchupTracker, spawnEffect: false), reliable: true);

        Log("SPAWN", $"id={id} '{barcode}' by a plugin for {owner.DisplayName}");
        return id;
    }

    /// <summary>When a plugin holster is sent again, for a game that had not finished building the item.</summary>
    private static readonly TimeSpan[] PluginHolsterDelays = { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6) };

    /// <summary>
    /// Puts an entity into one of a player's body slots for a plugin, as their own holstering would.
    /// Recorded like a real insert, so joiners are told and a cull leaves it alone.
    /// </summary>
    /// <returns>False when the player or the entity is missing.</returns>
    public bool HolsterForPlugin(ushort entityId, ulong platformId, byte slotIndex)
    {
        if (Entities.Get(entityId) is not { } entity || Players.GetByPlatformId(platformId) is not { } player)
        {
            return false;
        }

        lock (_cacheLock)
        {
            _slotted.Insert(player.SmallId, slotIndex, entityId);
            _holsteredBarcodes.Add(entity.Barcode);
            _holsterAwaitingPose[entityId] = player.SmallId;
        }

        _grabs.ReleaseEntity(player.SmallId, entityId);
        Entities.SetAttached(entityId, true);

        SendHolster(player, entityId, slotIndex);

        foreach (var delay in PluginHolsterDelays)
        {
            Defer(delay, () => SendHolster(player, entityId, slotIndex));
        }

        Log("INFO", $"Holster: a plugin put {entity.ShortName} (entity {entityId}) in " +
                    $"{player.DisplayName}'s slot {slotIndex}", console: false);
        return true;
    }

    /// <summary>Sends a plugin holster to everybody while the item is still recorded in that slot.</summary>
    private void SendHolster(ConnectedPlayer player, ushort entityId, byte slotIndex)
    {
        if (Players.Get(player.SmallId) != player)
        {
            return;
        }

        lock (_cacheLock)
        {
            if (_slotted.Find(entityId) is not { } slot || slot.Slot != player.SmallId || slot.Index != slotIndex)
            {
                return;
            }
        }

        BroadcastModule(ModuleProtocol.InventorySlotInsertTag,
            ModuleProtocol.WriteInventorySlotInsert(player.SmallId, entityId, slotIndex));
    }

    public int PurgeEntitiesOf(byte smallId)
    {
        // Their own spawns only. Kept props, level props, constraint ends, inherited
        // props and plugin spawns were never theirs to lose.
        var doomed = Entities.Entities
            .Where(e => e.OwnerSmallId == smallId && EntityRegistry.CountsAgainstOwner(e))
            .Select(e => e.Id)
            .ToList();

        foreach (ushort id in doomed)
        {
            Entities.Remove(id);
        }

        DespawnOnClients(doomed);

        return doomed.Count;
    }

    /// <summary>
    /// Wipes the world.
    ///
    /// The despawn is attributed to a connected player rather than to the relay's own
    /// ID. A dedicated server never announces itself as a player, so small ID 0 names
    /// nobody the clients know about, and a despawn from a sender they cannot resolve
    /// is not acted on, the entity would disappear from the server's books while
    /// staying in everyone's world.
    /// </summary>
    public int ClearAllEntities()
    {
        var doomed = Entities.Clear();

        DespawnOnClients(doomed);

        if (doomed.Count > 0)
        {
            Log("WARN", $"Cleared {doomed.Count} entities from the world");
        }

        return doomed.Count;
    }

    /// <summary>
    /// Sends everyone to a different level. Entities belong to the level that was
    /// loaded when they spawned, so the world is dropped at the same time.
    /// </summary>
    public void SetLevel(string barcode, string title, int modId, int? modFileId)
    {
        Config.LevelBarcode = barcode;
        Config.LevelTitle = string.IsNullOrWhiteSpace(title) ? barcode : title;
        Config.LevelModId = modId;
        Config.LevelModFileId = modFileId;

        // Constraints first, so removing every entity does not drop them one by one.
        lock (_cacheLock)
        {
            _constraints.Clear();
        }

        // Everything goes, props included. Anything placed on the new level is put
        // back as players arrive on it.
        Entities.Forget();

        // Clients send no releases as the scene unloads, and a grab on an id the
        // registry never knew is not cleared when the entities go.
        _grabs.Clear();
        _confirmations.Clear();
        _holdAnswers.Clear();
        _voiceProxies.Clear();

        // Seats an entity the server never knew was refused for are not covered by Forget.
        _seatRefusals.Clear();

        // Before the new SceneLoad, so nothing meant for the old level is sent after it.
        _catchup.Clear();

        // After Forget, which noted every entity on the old level as removed.
        _recentRemovals.Clear();
        _removedThisLevel.Clear();

        lock (_scenePropIds)
        {
            _scenePropIds.Clear();
        }

        _levelPropsRefused.Clear();

        lock (_cacheLock)
        {
            _sceneProps.Clear();
            _constraints.Clear();
            _rpcVariables.Clear();
            _oversizedRpcPaths.Clear();
            _cacheFull.Clear();
        }

        // Dropped with the rest of the level's bookkeeping, so it cannot grow for the life of the server.
        _barcodeHolders.Clear();
        _dupes.Clear();

        // A new level means new state, so everybody is owed it again.
        foreach (var player in Players.Players)
        {
            player.LevelStateSent = false;
            player.AttachmentsResent = false;
            player.Loaded = false;
            player.LoadedAt = null;
        }

        Broadcast(ServerProtocol.WriteSceneLoad(Config.LevelBarcode, Config.LoadingScreenBarcode),
            reliable: true);

        PushSettings();

        Log("INFO", $"Level changed to '{Config.LevelTitle}' ({barcode})" +
                    (modId > 0 ? $", mod.io {modId}" : ""));
    }

    /// <summary>
    /// Disconnects everyone with a warning, then re-launches the process. Kicking
    /// first means players get told why instead of watching a connection die.
    /// </summary>
    public async Task RestartAsync(string reason, int graceSeconds)
    {
        Log("WARN", $"Restart requested, disconnecting {Players.Count} players");

        foreach (var player in Players.Players)
        {
            Kick(player.SmallId, reason);
        }

        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(graceSeconds, 1, 30)));

        RestartRequested?.Invoke();
    }

    /// <summary>Raised once everyone has been told to leave and the process may go down.</summary>
    public event Action? RestartRequested;

    /// <summary>Changes a player's level and tells every client, without a reconnect.</summary>
    public void SetPermission(ulong platformId, string username, PermissionLevel level)
    {
        Config.SetPermission(platformId, username, level);

        Ranks?.Set(platformId, username, level);
        Ranks?.Save();

        var player = Players.GetByPlatformId(platformId);

        if (player != null)
        {
            player.Permission = level;
            player.SetServerMetadata(PermissionMetadataKey, level.ToFusionString());

            Broadcast(ServerProtocol.WritePlayerMetadataResponse(
                player.SmallId, PermissionMetadataKey, level.ToFusionString()), reliable: true);

            Log("INFO", $"{player.DisplayName} is now {level.ToFusionString()}");
        }
        else
        {
            Log("INFO", $"{(string.IsNullOrWhiteSpace(username) ? platformId.ToString() : username)} " +
                        $"is now {level.ToFusionString()} (offline)");
        }
    }

    public void Ban(ulong platformId, string username, string reason)
        => Ban(platformId, username, reason, null, AuditChannel.Panel);

    public void Ban(ulong platformId, string username, string reason,
        TimeSpan? duration, AuditChannel channel, string actor = "", string note = "")
    {
        AuditTrail?.Record(channel, duration is null ? "ban" : "tempban", username, platformId,
            reason, actor);
        BanInternal(platformId, username, reason, duration, note);
    }

    private void BanInternal(ulong platformId, string username, string reason, TimeSpan? duration,
        string note = "")
    {
        if (BanList is { } list)
        {
            list.Ban(platformId, username, reason, duration, note);
            list.Save();
        }
        else
        {
            Config.Ban(platformId, username, reason);
        }

        var player = Players.GetByPlatformId(platformId);

        if (player != null)
        {
            Kick(player.SmallId, reason);
        }

        Log("WARN", $"Banned {(string.IsNullOrWhiteSpace(username) ? platformId.ToString() : username)}: {reason}");
    }

    public void MutePlayer(ulong platformId, string name)
    {
        if (Mutes.Mute(platformId))
        {
            AuditTrail?.Record(AuditChannel.Console, "mute", name, platformId, "");
            Log("WARN", $"Muted {(string.IsNullOrWhiteSpace(name) ? platformId.ToString() : name)}");
        }
    }

    public void UnmutePlayer(ulong platformId, string name)
    {
        if (Mutes.Unmute(platformId))
        {
            AuditTrail?.Record(AuditChannel.Console, "unmute", name, platformId, "");
            Log("INFO", $"Unmuted {(string.IsNullOrWhiteSpace(name) ? platformId.ToString() : name)}");
        }
    }

    public bool Unban(ulong platformId)
    {
        bool removed = BanList is { } list && list.Unban(platformId);

        if (removed)
        {
            BanList!.Save();
        }

        // A ban made before bans.json existed still lives in the config.
        removed |= Config.Unban(platformId);

        if (!removed)
        {
            return false;
        }

        Log("INFO", $"Unbanned {platformId}");
        return true;
    }

    // ---- settings ----

    /// <summary>Steam ID this server runs under; used as the LobbyInfo's lobby ID.</summary>
    public ulong HostPlatformId { get; set; }

    /// <summary>Whether a SteamID is a Steam friend of the account the server runs as, for Friends only privacy.</summary>
    public Func<ulong, bool> IsFriend { get; set; } = _ => false;

    /// <summary>
    /// Why Privacy keeps this player out, or null when it lets them in. Matches Fusion's NetworkVerification, where only
    /// Public and Private admit strangers and anything past Friends only admits nobody.
    /// </summary>
    private string? PrivacyRefusal(ulong platformId) => Config.Privacy switch
    {
        0 or 1 => null,
        2 => IsFriend(platformId) ? null : "Privacy is Friends only and they are not a Steam friend of the server's account",
        3 => "Privacy is Locked",
        _ => $"Privacy is {Config.Privacy}, which admits nobody",
    };

    public string BuildLobbyInfoJson()
        => LobbyInfoBuilder.Serialize(Config, Players.Players, HostPlatformId);

    /// <summary>Last mortality warning said, so it is not repeated every tick.</summary>
    private string? _mortalityWarning;

    /// <summary>The name last sent for player 0, so a rename in the panel reaches connected players.</summary>
    private string? _serverPlayerName;

    /// <summary>Sends a player the settings unless they already have them. A refused send is tried again next tick.</summary>
    private void SendSettings(ConnectedPlayer player, string settings)
    {
        if (player.SettingsSent == settings)
        {
            return;
        }

        var message = ServerProtocol.WriteServerSettings(settings);

        if (SendTo(player.Connection, message, reliable: true))
        {
            player.SettingsSent = settings;
            player.BytesOut += message.Length;
        }
    }

    /// <summary>
    /// Pushes the current settings to everyone connected. Without this a change made
    /// in the panel would only reach players who join afterwards.
    /// </summary>
    public void PushSettings()
    {
        Players.MaxPlayers = Config.MaxPlayers;

        RebuildBlocklist();

        string? unkillable = MortalityCheck.WhyUnkillable(Config.Mortality, Config.Knockout);

        if (unkillable != _mortalityWarning)
        {
            _mortalityWarning = unkillable;

            if (unkillable != null)
            {
                Log("WARN", unkillable);
            }
        }

        string settings = BuildLobbyInfoJson();

        foreach (var player in Players.Players)
        {
            SendSettings(player, settings);
        }

        // Player 0 carries the server's name. Stored only when it is sent, so a rename
        // from the panel thread cannot be recorded without reaching players.
        string serverName = Config.ServerName;

        if (_serverPlayerName != serverName)
        {
            _serverPlayerName = serverName;

            Broadcast(FusionProtocol.BuildMetadataResponse(
                PlayerRegistry.ServerSmallId, "Username", serverName), reliable: true);
        }
    }

    private ToolGates ToolGatesFromConfig()
        => new(Config.DevTools, Config.Constrainer, Config.Nimbus);

    /// <summary>
    /// Whether a player may take a tool that already exists. Taking it away is the
    /// only answer that holds, because refusing ownership stops the tool syncing but
    /// the client holding it still runs it, which is how a nimbus gun keeps flying.
    ///
    /// Only entities the server saw spawned have a barcode, so a tool placed in the
    /// level itself is not something this can recognise.
    /// </summary>
    private bool MayHold(ConnectedPlayer sender, ushort entityId)
    {
        var entity = Entities.Get(entityId);

        if (entity == null || string.IsNullOrEmpty(entity.Barcode))
        {
            return true;
        }

        var pluginTool = Plugins?.Tool.Raise(new Plugins.ToolEvent(
            sender.PlatformId, sender.DisplayName, sender.Permission, entity.Barcode, entityId));

        if (pluginTool is { Allowed: false })
        {
            Log("WARN", $"{sender.DisplayName} took '{entity.ShortName}' against a plugin: " +
                        $"{pluginTool.Reason}, removing it");

            Entities.Remove(entityId);
            DespawnOnClients(new[] { entityId });

            return false;
        }

        var verdict = ToolGate.Check(entity.Barcode, sender.Permission, ToolGatesFromConfig());

        if (!verdict.Blocked)
        {
            return true;
        }

        Log("WARN", $"{sender.DisplayName} took '{entity.ShortName}' without the rank for it " +
                    $"({verdict.Reason}), removing it");

        Entities.Remove(entityId);
        DespawnOnClients(new[] { entityId });

        return false;
    }

    /// <summary>Module handler tags already reported, so each is said once.</summary>
    private readonly HashSet<long> _unknownModules = new();

    /// <summary>
    /// Connections being torn down. Nothing they send is listened to, including a
    /// fresh ConnectionRequest, which is the only message that does not need a
    /// known sender and would otherwise let a kicked client back in during the
    /// quarter second before the socket closes.
    /// </summary>
    private readonly HashSet<uint> _closing = new();

    /// <summary>Host-only tags a client has tried to send, so it is said once.</summary>
    private readonly HashSet<byte> _forgedTags = new();

    private readonly object _closingLock = new();

    /// <summary>
    /// Module messages carry whatever Fusion's own modules define. The only one the
    /// server has to act on is a constraint, which needs the host to hand out an
    /// entity id for each end before anybody can build it.
    /// </summary>
    private void HandleModuleMessage(ConnectedPlayer sender, byte[] message)
    {
        long? handler = ModuleProtocol.TryReadHandlerTag(message);

        if (handler == null)
        {
            return;
        }

        // A plugin sees the message first, and Forward is how it hands control
        // back, so a plugin that only watches constraints does not stop them.
        if (PluginModules is { } modules && modules.Claims(handler.Value))
        {
            var action = modules.Dispatch(new FusionDedicated.Plugins.ModuleRequest(
                sender.PlatformId, sender.DisplayName, sender.Permission, handler.Value,
                ModuleProtocol.TryReadHandlerPayload(message) ?? Array.Empty<byte>()));

            switch (action.Kind)
            {
                case FusionDedicated.Plugins.ModuleActionKind.Drop:
                    return;

                case FusionDedicated.Plugins.ModuleActionKind.Rewrite:
                    Broadcast(ModuleProtocol.WriteModuleToClients(
                        handler.Value, sender.SmallId, action.Payload), reliable: true);
                    return;

                case FusionDedicated.Plugins.ModuleActionKind.Reply:
                    SendTo(sender.Connection, ModuleProtocol.WriteModuleToClients(
                        handler.Value, sender.SmallId, action.Payload), reliable: true);
                    return;
            }
        }

        if (handler == ModuleProtocol.ConstraintDeleteTag)
        {
            HandleConstraintDelete(sender, message);
            return;
        }

        // Fusion answers a joiner's magazine catch-up with a claim to them alone and no hand, and the
        // joiner loads the magazine with the owner's last picked cartridge. A live pouch claim names a hand.
        if (handler == ModuleProtocol.MagazineClaimTag && !Config.RelayCatchupMagazineClaims
            && ServerProtocol.ReadRoute(message).RelayType == 4
            && ModuleProtocol.TryReadHandlerPayload(message) is { Length: >= 4 } claim && claim[3] == 0)
        {
            _catchupClaimsDropped++;
            return;
        }

        // Watched, not acted on: these still go on to everybody afterwards.
        NoteAttachment(sender, handler.Value, message);

        if (handler != ModuleProtocol.ConstraintCreateTag)
        {
            if (_unknownModules.Add(handler.Value))
            {
                Log("INFO", $"Module message {handler.Value} is not handled here, passing it on");
            }

            // The tag alone names the door. This is what shows what came through
            // it, which is what writing a plugin to host that mod needs.
            ModuleInspector.Note(handler.Value, sender.SmallId, sender.DisplayName,
                ModuleProtocol.TryReadHandlerPayload(message) ?? Array.Empty<byte>());

            // Passed on rather than dropped. A module message is one mod talking
            // to the same mod on another client, and Fusion's own relay forwards
            // it unless a handler says otherwise. Swallowing them here broke
            // every client mod that speaks over modules, and clearing a
            // constraint with it: the delete never left the person who sent it.
            Relay(sender, message);
            return;
        }

        HandleConstraintCreate(sender, message);
    }

    /// <summary>
    /// Shows an RPC to whatever plugins are watching, and says whether it should
    /// still go on to the other clients.
    /// </summary>
    internal FusionDedicated.Plugins.RpcActionKind OfferRpcToPlugins(ConnectedPlayer sender, byte tag, byte[] message)
    {
        if (PluginRpc is not { Watched: true } rpc)
        {
            return FusionDedicated.Plugins.RpcActionKind.Pass;
        }

        byte[]? body = GateProtocol.TryReadBody(message, tag);

        if (body == null)
        {
            LogRpc(sender, tag, message, "body unreadable");
            return FusionDedicated.Plugins.RpcActionKind.Pass;
        }

        if (RpcProtocol.TryReadPath(body) is not { } path)
        {
            LogRpc(sender, tag, message, "path unreadable");
            return FusionDedicated.Plugins.RpcActionKind.Pass;
        }

        var kind = RpcProtocol.KindOf(tag);

        var result = rpc.Dispatch(new FusionDedicated.Plugins.RpcRequest(
            sender.PlatformId, sender.DisplayName, sender.Permission, kind,
            path.Key, path.HasEntity, path.EntityId, path.ComponentIndex,
            RpcProtocol.ReadValue(kind, body))).Kind;

        LogRpc(sender, tag, message, $"offered: {result}", path);

        return result;
    }

    /// <summary>
    /// One line per RPC message while <see cref="ServerConfig.LogRpc"/> is on, for chasing why a
    /// plugin never saw one. Rate-limited overall so turning it on cannot flood the log.
    /// </summary>
    private void LogRpc(ConnectedPlayer sender, byte tag, byte[] message, string outcome, RpcProtocol.RpcPath? path = null)
    {
        if (!Config.LogRpc || !_rpcLogLimiter.Allow(0, Clock()))
        {
            return;
        }

        string hex = Convert.ToHexString(message.AsSpan(0, Math.Min(message.Length, 32)));
        string pathInfo = path is { } p
            ? $", HasEntity={p.HasEntity}, EntityId={p.EntityId}, ComponentIndex={p.ComponentIndex}, hash={p.Key}"
            : "";

        Log("INFO", $"RPC from {sender.DisplayName}: tag={tag}, {message.Length} bytes, hex={hex} - {outcome}{pathInfo}",
            console: false);
    }

    /// <summary>
    /// Sends an RPC as a plugin asked, to one player or to everybody.
    ///
    /// Stamped as coming from the server. Nothing on the receiving side checks who
    /// sent an RPC, so this is honest rather than necessary: the value really is
    /// the server's, unlike the ones replayed from the cache.
    /// </summary>
    public void SendRpc(BonelabServerBrowser.Fusion.RpcKind kind, string path,
        BonelabServerBrowser.Fusion.RpcValue value, ulong? platformId)
    {
        byte[] pathBytes;

        try
        {
            pathBytes = Convert.FromHexString(path);
        }
        catch (FormatException)
        {
            Log("WARN", $"A plugin asked to set an RPC on '{path}', which is not a path");
            return;
        }

        byte[] payload = RpcProtocol.WriteValue(kind, pathBytes, value);

        // Held so somebody who joins afterwards is told it too. An unchanged
        // broadcast is skipped, so a plugin undoes a per-player value with another per-player send.
        if (platformId == null && kind != BonelabServerBrowser.Fusion.RpcKind.Event)
        {
            lock (_cacheLock)
            {
                if (payload.Length > MaxCachedBody)
                {
                    // Too big to keep, so a smaller value held for this path is no longer what players have.
                    _rpcVariables.Forget((byte)kind, pathBytes);
                    NoteOversizedRpc(payload.Length, pathBytes);
                }
                else if (_rpcVariables.IsUnchanged((byte)kind, payload, pathBytes))
                {
                    return;
                }
                else
                {
                    CacheRpcVariable((byte)kind, PlayerRegistry.ServerSmallId, payload, pathBytes);
                }
            }

            ResendEarlyVariables(pathBytes);
        }

        // Stamped as the player being told rather than as the server, which is
        // what the level variable replay does and what clients are known to
        // accept. The server has no player of its own on a relay, and a small ID
        // naming nobody is the one difference between this and the path that
        // works.
        if (platformId is { } who)
        {
            if (Players.GetByPlatformId(who) is { } target)
            {
                SendTo(target.Connection, GateProtocol.BuildRpcVariable(
                    (byte)kind, target.SmallId, target.SmallId, payload), reliable: true);
            }

            return;
        }

        foreach (var player in Players.Players)
        {
            SendTo(player.Connection, GateProtocol.BuildRpcVariable(
                (byte)kind, player.SmallId, player.SmallId, payload), reliable: true);
        }
    }

    /// <summary>Entities with a resend of their early variables waiting.</summary>
    private readonly HashSet<TrackedEntity> _earlyResends = new();

    /// <summary>
    /// A client drops a variable on an entity it is still building, so one set just after a spawn
    /// is lost there. Sends the entity's variables to everybody but their setter once more, at the
    /// end of the window, which fires the prop's change events again.
    /// </summary>
    private void ResendEarlyVariables(byte[] path)
    {
        double seconds = Config.EarlyVariableWindowSeconds;
        var window = TimeSpan.FromSeconds(double.IsFinite(seconds) ? Math.Clamp(seconds, 0, 60) : 0);

        if (RpcProtocol.TryReadPath(path) is not { HasEntity: true } named
            || Entities.Get(named.EntityId) is not { } entity
            || entity.SpawnedAt + window <= Clock())
        {
            return;
        }

        lock (_earlyResends)
        {
            if (!_earlyResends.Add(entity))
            {
                return;
            }
        }

        Defer(entity.SpawnedAt + window - Clock(), () =>
        {
            lock (_earlyResends)
            {
                _earlyResends.Remove(entity);
            }

            // Gone, or its id now belongs to another entity.
            if (Entities.Get(entity.Id) != entity)
            {
                return;
            }

            List<(byte Tag, byte From, byte[] Body)> variables;

            lock (_cacheLock)
            {
                variables = _rpcVariables.ForEntity(entity.Id);
            }

            if (variables.Count == 0)
            {
                return;
            }

            var players = Players.Players.ToList();

            foreach (var player in players)
            {
                foreach (var (tag, from, body) in variables)
                {
                    // The setter has it already, and may have changed it since.
                    if (from == player.SmallId)
                    {
                        continue;
                    }

                    SendRpcVariable(player, tag, from, body);
                }
            }

            Log("INFO", $"Resent {variables.Count} early variable(s) on entity {entity.Id} ({entity.Barcode}) " +
                        $"to {players.Count} player(s), {window.TotalSeconds:0.#}s after its spawn", console: false);
        });
    }

    /// <summary>
    /// One entity, for a plugin that needs to look one up. Null when it has gone.
    /// </summary>
    public FusionDedicated.Plugins.PluginEntity? FindEntity(ushort entityId)
    {
        if (Entities.Get(entityId) is not { } entity)
        {
            return null;
        }

        ulong owner = entity.OwnerSmallId is { } small
            ? Players.Get(small)?.PlatformId ?? 0UL
            : 0UL;

        return new FusionDedicated.Plugins.PluginEntity(
            entity.Id, entity.Barcode, owner, entity.X, entity.Y, entity.Z, entity.Persistent)
        {
            KeptAt = entity.KeptAt,
        };
    }

    /// <summary>
    /// Its last reported rotation, or where it was kept when it has never reported one. A frozen
    /// kept prop sends no poses, and an empty rotation turned it to face nowhere in particular.
    /// </summary>
    private static byte[] RestingRotation(TrackedEntity entity)
        => entity.Rotation.Length > 0 ? entity.Rotation : entity.KeptRotation;

    /// <summary>Rotation and velocity of one entity, for a plugin. Null when it has gone.</summary>
    public FusionDedicated.Plugins.PluginMotion? FindMotion(ushort entityId)
        => Entities.Get(entityId) is { } entity
            ? new FusionDedicated.Plugins.PluginMotion(
                RestingRotation(entity), entity.VelocityX, entity.VelocityY, entity.VelocityZ, entity.LastUpdate)
            : null;

    /// <summary>Each body's rotation of a level object, for plugins, or empty.</summary>
    public IReadOnlyList<(float X, float Y, float Z, float W)> BodyRotationsOf(ushort id)
        => Entities.Get(id)?.BodyRotations.Select(q => (q.X, q.Y, q.Z, q.W)).ToList()
           ?? (IReadOnlyList<(float, float, float, float)>)Array.Empty<(float, float, float, float)>();

    /// <summary>
    /// Everything in the world, for a plugin that has to find its own props.
    ///
    /// A prop cannot announce itself reliably. Anything it fires as it comes into
    /// the world leaves before Fusion has given it a network entity, so it
    /// arrives naming no entity and cannot be answered. Reading the world instead
    /// is the only way a plugin can find what it owns.
    /// </summary>
    public IReadOnlyList<FusionDedicated.Plugins.PluginEntity> AllEntities()
        => Entities.Entities
            .Select(e => new FusionDedicated.Plugins.PluginEntity(
                e.Id,
                e.Barcode,
                e.OwnerSmallId is { } small ? Players.Get(small)?.PlatformId ?? 0UL : 0UL,
                e.X, e.Y, e.Z, e.Persistent)
            {
                KeptAt = e.KeptAt,
            })
            .ToList();

    /// <summary>Gives one entity to one player, for a plugin. False when either is missing.</summary>
    public bool GiveOwner(ushort entityId, ulong platformId)
    {
        if (Entities.Get(entityId) is not { })
        {
            return false;
        }

        if (Players.GetByPlatformId(platformId) is not { } player)
        {
            return false;
        }

        Entities.SetOwner(entityId, player.SmallId);
        AnnounceOwner(entityId, player.SmallId);

        return true;
    }

    /// <summary>What each player has in their hands.</summary>
    private readonly GrabBook _grabs = new();

    /// <summary>Who holds an entity, earliest grab first.</summary>
    public IReadOnlyList<byte> HoldersOf(ushort entityId) => _grabs.HoldersOf(entityId);

    /// <summary>What is in one player's body slots, for a plugin.</summary>
    public IReadOnlyList<FusionDedicated.Plugins.PluginSlot> HolsteredBy(ulong platformId)
    {
        if (Players.GetByPlatformId(platformId) is not { } player)
        {
            return Array.Empty<FusionDedicated.Plugins.PluginSlot>();
        }

        lock (_cacheLock)
        {
            return _slotted.SlotsOf(player.SmallId)
                .Select(s => new FusionDedicated.Plugins.PluginSlot(s.Index, s.Weapon))
                .ToList();
        }
    }

    /// <summary>A setting in seconds, never negative.</summary>
    private static TimeSpan Seconds(int value) => TimeSpan.FromSeconds(Math.Max(0, value));

    /// <summary>
    /// Which of a player's own body slots holds this barcode, or which one they drew it
    /// from a moment ago. Slots hold entities rather than barcodes, so one the registry
    /// cannot name is passed over.
    /// </summary>
    private byte? HolsterSlotFor(byte smallId, string barcode, DateTime now)
    {
        IReadOnlyList<(byte Index, ushort Weapon)> slots;

        lock (_cacheLock)
        {
            slots = _slotted.SlotsOf(smallId);
        }

        // Lowest index first, so a barcode in two slots always names the same one.
        foreach (var slot in slots)
        {
            if (string.Equals(Entities.Get(slot.Weapon)?.Barcode, barcode, StringComparison.OrdinalIgnoreCase))
            {
                return slot.Index;
            }
        }

        return _dupes.DrawnFrom(smallId, barcode, now, Seconds(Config.HolsterDrawSeconds));
    }

    /// <summary>What one player is holding, for a plugin.</summary>
    public IReadOnlyList<ushort> HeldBy(ulong platformId)
        => Players.GetByPlatformId(platformId) is { } player
            ? _grabs.All().Where(h => h.Player == player.SmallId && h.EntityId >= EntityRegistry.FirstEntityId)
                .Select(h => h.EntityId).Distinct().ToList()
            : Array.Empty<ushort>();

    /// <summary>What players are holding or have holstered, for the cull and the eviction to leave alone.</summary>
    private HashSet<ushort> EntitiesInUse()
    {
        List<ushort> holstered;
        List<(ushort Magazine, ushort Gun)> loaded;

        lock (_cacheLock)
        {
            holstered = _slotted.All().Select(s => s.Weapon).ToList();
            loaded = _loaded.Select(m => (m.Key, m.Value)).ToList();
        }

        return InUse.Of(_grabs.All().Select(h => h.EntityId), holstered, loaded);
    }

    /// <summary>Which weapon is in which body slot, so a drop knows what left.</summary>
    private readonly HolsterSlots _slotted = new();

    /// <summary>Barcodes that have been in a body slot this run, which is how a held item is known to be a gun.</summary>
    private readonly HashSet<string> _holsteredBarcodes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long after the holder's first pose their plugin holster is sent again.</summary>
    private static readonly TimeSpan HolderPoseReplayDelay = TimeSpan.FromSeconds(1);

    /// <summary>Plugin holsters whose holder has not sent a pose for the item yet, by entity, then the holder.</summary>
    private readonly Dictionary<ushort, byte> _holsterAwaitingPose = new();

    /// <summary>What each player has just drawn or already respawned once, so a copy is told from a loot drop.</summary>
    private readonly HolsterDuplicates _dupes = new();

    /// <summary>Which gun each magazine is in, so a newcomer can be told.</summary>
    private readonly Dictionary<ushort, ushort> _loaded = new();

    /// <summary>When each magazine went in, so one that moved since is not taken for a used-up shell.</summary>
    private readonly Dictionary<ushort, DateTime> _loadedAt = new();

    /// <summary>Guns seen using a shell up on insert, by entity, so a misread stays with one gun.</summary>
    private readonly HashSet<ushort> _clearOnInsert = new();

    /// <summary>A pose this soon after an insert can be the in-hand one sent just before it.</summary>
    private static readonly TimeSpan InsertPoseGrace = TimeSpan.FromSeconds(1);

    /// <summary>A magazine each for a great many guns.</summary>
    private const int MaxSlotsTracked = 2048;

    /// <summary>Work waiting on a clock, drained by the main loop.</summary>
    private readonly List<(DateTime Due, Action Work)> _deferred = new();

    private readonly object _deferredLock = new();

    /// <summary>What a joining player is caught up with, paced by CatchupMessagesPerSecond.</summary>
    private readonly CatchupOutbox _catchup;

    /// <summary>What deferred work counts time by. Tests set it to step through delays.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    private void Defer(TimeSpan delay, Action work)
    {
        lock (_deferredLock)
        {
            _deferred.Add((Clock() + delay, work));
        }
    }

    /// <summary>
    /// The world lock. The main loop holds it for each pass, and the panel, console
    /// and RCON take it around their server calls.
    ///
    /// Nothing a plugin calls may take it, and no thread holding a plugin's lock may
    /// wait for it. Plugins hold their own locks while calling in, so waiting here
    /// could deadlock against the loop running their handlers. Plugin actions that
    /// need it go through OnLoop instead.
    /// </summary>
    private readonly object _worldLock = new();

    /// <summary>Runs work while holding the world lock.</summary>
    public void Exclusive(Action work)
    {
        lock (_worldLock)
        {
            work();
        }
    }

    /// <summary>Runs work while holding the world lock, and returns what it gives.</summary>
    public T Exclusive<T>(Func<T> work)
    {
        lock (_worldLock)
        {
            return work();
        }
    }

    /// <summary>
    /// Runs work on the main loop: at once when this thread already holds the world
    /// lock, otherwise on the next pass. Never waits, so plugin code may call it.
    /// </summary>
    public void OnLoop(Action work)
    {
        if (Monitor.IsEntered(_worldLock))
        {
            work();
            return;
        }

        Defer(TimeSpan.Zero, work);
    }

    /// <summary>
    /// Runs anything whose time has come. Called every pass of the main loop, so
    /// this is the only place with a clock finer than the ten second tick.
    /// </summary>
    public void PumpDeferred()
    {
        MeasureSendPressure();
        RetrySends();

        _catchup.Pump();
        CheckGhostProbes();
        CullKeptPropsByRange();

        List<Action> due;

        lock (_deferredLock)
        {
            if (_deferred.Count == 0)
            {
                return;
            }

            var now = Clock();

            due = _deferred.Where(d => d.Due <= now).Select(d => d.Work).ToList();
            _deferred.RemoveAll(d => d.Due <= now);
        }

        foreach (var work in due)
        {
            try
            {
                work();
            }
            catch (Exception e)
            {
                Log("ERROR", $"Deferred work failed: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Everything the catch-up spawn could not say, for somebody who has just
    /// joined: holstered guns back on hips, magazines back in guns, and which
    /// props their owner has stopped simulating.
    ///
    /// All three are things that stopped sending pose updates, so the catch-up
    /// can only place them where they were last simulated, which is usually
    /// mid-air, and nothing moves them afterwards either. The cull status is the
    /// one that lets the newcomer fix it themselves: told that nobody is
    /// simulating a prop, their client takes it over when they walk up to it and
    /// it falls. Announced once when it happens, so anybody arriving later never
    /// hears it.
    ///
    /// A real host replays all of this through its own entity catch-up, which
    /// runs on the host alone and so never runs here.
    ///
    /// Sent late rather than with the rest of the catch-up: the client builds its
    /// entities from the spawn responses asynchronously, and a message naming an
    /// entity it has not finished making is dropped without a word. Once, after
    /// loading. This pass after joining is only for a game that has said nothing
    /// about loading by then; if it loads later it gets the pass after loading too.
    /// </summary>
    private void ReseatAttachments(ConnectedPlayer player)
        => ReseatAttachments(player, AfterJoinDelays, onlyIfSilent: true);

    private static readonly TimeSpan[] AfterJoinDelays = { TimeSpan.FromSeconds(3) };

    /// <summary>The one pass after loading, late enough for a slow machine to have built the props.</summary>
    private static readonly TimeSpan[] ReseatAfterLoading = { TimeSpan.FromSeconds(6) };

    /// <summary>
    /// After loading. Spawns wait for the level and are then built over a moment,
    /// so these are not sent the instant loading ends either.
    /// </summary>
    private static readonly TimeSpan[] AfterLoadingDelays = { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6) };

    private void ReseatAttachments(ConnectedPlayer player, TimeSpan[] delays, bool onlyIfSilent = false)
    {
        foreach (var delay in delays)
        {
            Defer(delay, () =>
            {
                // A loading game drops these, and the resend once it has loaded covers it.
                if (Players.Get(player.SmallId) != player || player.Loading || (onlyIfSilent && player.Loaded))
                {
                    return;
                }

                int sent = SendAttachments(player);

                if (sent > 0)
                {
                    Log("INFO", $"Re-seated {sent} attachment(s) for {player.DisplayName}");
                }

                ReportPacing(player);
            });
        }
    }

    /// <summary>
    /// Values on props the player owns. After a restart the first player owns every
    /// kept prop, and their client never asks about those, so a payphone showed no number.
    /// </summary>
    private void ResendOwnVariables(ConnectedPlayer player, TimeSpan[] delays)
    {
        foreach (var delay in delays)
        {
            Defer(delay, () =>
            {
                if (Players.Get(player.SmallId) != player)
                {
                    return;
                }

                var owned = WorldCatchup.OwnedBy(
                    Entities.Entities.Select(e => (e.Id, e.OwnerSmallId)), player.SmallId);

                foreach (ushort entityId in owned)
                {
                    ReplayVariables(player, entityId, paced: true);
                }

                ReportPacing(player);
            });
        }
    }

    /// <summary>Says once a level when a player's catch-up is more than their allowance sends at once.</summary>
    private void ReportPacing(ConnectedPlayer player)
    {
        int waiting = _catchup.BacklogToReport(player.SmallId);

        if (waiting > 0)
        {
            Log("INFO", $"Pacing catch-up for {player.DisplayName}: {waiting} messages waiting");
        }
    }

    /// <summary>Takes a removed prop off the holster and magazine books, as a holster or as what was in one.</summary>
    private void ForgetAttachments(ushort entityId)
    {
        lock (_cacheLock)
        {
            _slotted.ForgetEntity(entityId);
            _holsterAwaitingPose.Remove(entityId);
            _loadedAt.Remove(entityId);
            _clearOnInsert.Remove(entityId);

            foreach (ushort magazine in _loaded
                         .Where(m => m.Key == entityId || m.Value == entityId)
                         .Select(m => m.Key)
                         .ToList())
            {
                _loaded.Remove(magazine);
                _loadedAt.Remove(magazine);
                Entities.SetAttached(magazine, false);
            }
        }
    }

    /// <returns>How many were sent.</returns>
    private int SendAttachments(ConnectedPlayer player)
    {
        List<(ushort Magazine, ushort Gun)> magazines;
        IReadOnlyList<(ushort Slot, byte Index, ushort Weapon)> holsters;

        lock (_cacheLock)
        {
            magazines = _loaded.Select(m => (m.Key, m.Value)).ToList();
            holsters = _slotted.All();
        }

        int sent = 0;

        // Anything its owner has stopped simulating. Without this the newcomer
        // believes somebody is still moving it, so it never takes it over when it
        // walks up to it, and the thing hangs in the air for the whole session.
        foreach (var entity in Entities.Entities)
        {
            if (!entity.CulledForOwner || entity.OwnerSmallId is not { } owner
                || owner == player.SmallId || Players.Get(owner) == null)
            {
                continue;
            }

            _catchup.Enqueue(player, () =>
            {
                if (!ReferenceEquals(Entities.Get(entity.Id), entity) || !entity.CulledForOwner
                    || entity.OwnerSmallId is not { } currentOwner
                    || currentOwner == player.SmallId || Players.Get(currentOwner) == null)
                {
                    return null;
                }

                return FusionProtocol.BuildCullStatus(currentOwner, player.SmallId, entity.Id, true);
            }, reliable: true);

            sent++;
        }

        foreach (var (magazine, gun) in magazines)
        {
            if (Entities.Get(magazine) == null || Entities.Get(gun) == null)
            {
                lock (_cacheLock)
                {
                    _loaded.Remove(magazine);
                    _loadedAt.Remove(magazine);
                }

                continue;
            }

            _catchup.Enqueue(player, () =>
            {
                bool stillLoaded;

                lock (_cacheLock)
                {
                    stillLoaded = _loaded.TryGetValue(magazine, out ushort currentGun) && currentGun == gun;
                }

                if (!stillLoaded || Entities.Get(magazine) == null || Entities.Get(gun) == null)
                {
                    return null;
                }

                return ModuleProtocol.WriteModuleToClients(
                    ModuleProtocol.MagazineInsertTag, PlayerRegistry.ServerSmallId,
                    ModuleProtocol.WriteMagazineInsert(magazine, gun));
            }, reliable: true);

            sent++;
        }

        foreach (var (slot, index, weapon) in holsters)
        {
            if (Entities.Get(weapon) == null)
            {
                lock (_cacheLock)
                {
                    _slotted.Forget(slot, index);
                }

                continue;
            }

            if (!WorldCatchup.ShouldReseat(_grabs.HoldersOf(weapon)))
            {
                continue;
            }

            EnqueueHolster(player, slot, index, weapon);
            sent++;
        }

        return sent;
    }

    /// <summary>Queues a slot insert for one player, sent only if the weapon is still in that slot and nobody holds it.</summary>
    private void EnqueueHolster(ConnectedPlayer player, ushort slot, byte index, ushort weapon)
    {
        _catchup.Enqueue(player, () =>
        {
            bool stillSlotted;

            lock (_cacheLock)
            {
                stillSlotted = _slotted.Find(weapon) is { } found && found.Slot == slot && found.Index == index;
            }

            if (!stillSlotted || Entities.Get(weapon) == null || !WorldCatchup.ShouldReseat(_grabs.HoldersOf(weapon)))
            {
                return null;
            }

            Log("INFO", HolsterLog.Resent(Entities.Get(weapon)?.ShortName ?? "an untracked item", weapon,
                    HolsterLog.SlotOwner(slot, smallId => Players.Get(smallId)?.DisplayName), index, player.DisplayName),
                console: false);

            return ModuleProtocol.WriteModuleToClients(
                ModuleProtocol.InventorySlotInsertTag, PlayerRegistry.ServerSmallId,
                ModuleProtocol.WriteInventorySlotInsert(slot, weapon, index));
        }, reliable: true);
    }

    /// <summary>Tells a player which slot an entity is in, for a game that has just built it.</summary>
    private void ReplayHolster(ConnectedPlayer player, ushort weapon)
    {
        (ushort Slot, byte Index)? slotted;

        lock (_cacheLock)
        {
            slotted = _slotted.Find(weapon);
        }

        if (slotted is { } found)
        {
            EnqueueHolster(player, found.Slot, found.Index, weapon);
        }
    }

    /// <summary>
    /// Follows a magazine into a gun and a weapon into a holster, so the ammo
    /// clock can tell one in use from one abandoned.
    ///
    /// Reading only. These belong to the clients and are passed on untouched.
    /// </summary>
    private void NoteAttachment(ConnectedPlayer sender, long handler, byte[] message)
    {
        var payload = ModuleProtocol.TryReadHandlerPayload(message);

        if (payload == null)
        {
            return;
        }

        var change = ModuleProtocol.ReadAttachment(handler, payload);

        switch (change.Kind)
        {
            case ModuleProtocol.AttachmentKind.Attach:
                Entities.SetAttached(change.Entity, true);

                List<(ushort Id, DateTime InsertedAt)> replaced;
                bool usesUpShells;
                var now = Clock();

                lock (_cacheLock)
                {
                    usesUpShells = _clearOnInsert.Contains(change.Holder);

                    replaced = _loaded.Where(m => m.Value == change.Holder && m.Key != change.Entity)
                        .Select(m => (m.Key, _loadedAt.GetValueOrDefault(m.Key, DateTime.MinValue))).ToList();

                    foreach (var (previous, _) in replaced)
                    {
                        _loaded.Remove(previous);
                        _loadedAt.Remove(previous);
                    }

                    if (!usesUpShells && _loaded.Count < MaxSlotsTracked)
                    {
                        _loaded[change.Entity] = change.Holder;
                        _loadedAt[change.Entity] = now;
                    }
                }

                // A gun holds one magazine. A shell cleared on insert sends no eject and no pose after it, so the
                // next insert means it was used up. One that moved since was ejected where the server never saw it.
                // Outside the lock, because removing it runs every Removed handler.
                foreach (var (previous, insertedAt) in replaced)
                {
                    if (Entities.Get(previous) is { } magazine && magazine.LastUpdate <= insertedAt + InsertPoseGrace)
                    {
                        _shellsUsedUp += Entities.Remove(previous) ? 1 : 0;
                        usesUpShells = true;
                    }
                    else
                    {
                        Entities.SetAttached(previous, false);
                    }
                }

                // Once a gun has used a shell up, every shell loaded into it is used up too, the last one included.
                if (usesUpShells)
                {
                    lock (_cacheLock)
                    {
                        _clearOnInsert.Add(change.Holder);
                        _loaded.Remove(change.Entity);
                        _loadedAt.Remove(change.Entity);
                    }

                    _shellsUsedUp += Entities.Remove(change.Entity) ? 1 : 0;
                }

                return;

            case ModuleProtocol.AttachmentKind.Detach:
                Entities.SetAttached(change.Entity, false);

                lock (_cacheLock)
                {
                    _loaded.Remove(change.Entity);
                    _loadedAt.Remove(change.Entity);

                    // A clear-on-insert port never sends an eject, so a gun named in one does not use shells up.
                    // MagazineEjectData is player, magazine, gun, hand.
                    _clearOnInsert.Remove(System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(3, 2)));
                }

                return;

            case ModuleProtocol.AttachmentKind.SlotInsert:
                // Only their own body. A record on somebody else's is a claim about a
                // player who did not make it, and this rule can kick over one.
                if (change.Slot < EntityRegistry.FirstEntityId && change.Slot != sender.SmallId)
                {
                    Log("INFO", $"Holster: {sender.DisplayName} claimed slot {change.SlotIndex} on " +
                                $"{HolsterLog.SlotOwner(change.Slot, id => Players.Get(id)?.DisplayName)}, " +
                                "which is not theirs", console: false);
                    return;
                }

                Entities.SetAttached(change.Entity, true);

                // A hand lets go of what it holsters. The release message can be lost, so the slot insert itself ends the hold.
                _grabs.ReleaseEntity(sender.SmallId, change.Entity);

                lock (_cacheLock)
                {
                    _slotted.Insert(change.Slot, change.SlotIndex, change.Entity);
                }

                // Their own body only. Reporting the item onto a prop instead would
                // otherwise clear the memory while the copy stays in the slot.
                if (change.Slot == sender.SmallId && Entities.Get(change.Entity)?.Barcode is { } stowed)
                {
                    _dupes.Holstered(sender.SmallId, stowed);

                    lock (_cacheLock)
                    {
                        _holsteredBarcodes.Add(stowed);
                    }
                }

                LogHolsterChange(sender, change, change.Entity);

                return;

            case ModuleProtocol.AttachmentKind.SlotDrop:
                ushort? dropped;

                lock (_cacheLock)
                {
                    dropped = _slotted.Drop(change.Slot, change.SlotIndex);

                    if (dropped is { } weapon)
                    {
                        Entities.SetAttached(weapon, false);
                        _holsterAwaitingPose.Remove(weapon);
                    }
                }

                // A copy request rides on the same grab as this drop, and the two mods
                // sending them can arrive in either order.
                if (dropped is { } drawn && Entities.Get(drawn)?.Barcode is { } drawnBarcode)
                {
                    _dupes.Drew(sender.SmallId, drawnBarcode, change.SlotIndex, Clock());
                }

                LogHolsterChange(sender, change, dropped);

                return;
        }
    }

    /// <summary>Notes something going into or out of a slot, for the detailed log.</summary>
    private void LogHolsterChange(ConnectedPlayer sender, ModuleProtocol.AttachmentChange change, ushort? item)
    {
        string itemName = item is { } id ? Entities.Get(id)?.ShortName ?? "an untracked item" : "";
        string slotOwner = HolsterLog.SlotOwner(change.Slot, smallId => Players.Get(smallId)?.DisplayName);

        if (HolsterLog.Change(change, item, itemName, slotOwner, sender.DisplayName) is { } line)
        {
            Log("INFO", line, console: false);
        }
    }


    /// <summary>
    /// Clears a constraint, and takes it off our books.
    ///
    /// The delete carries the constraint's entity ID and nothing else. Passing it
    /// on is what makes the constraint disappear on everybody's screen; forgetting
    /// the entity is what stops a constrained pair counting against the cap for
    /// the rest of the session.
    /// </summary>
    private void HandleConstraintDelete(ConnectedPlayer sender, byte[] message)
    {
        // No rank gate here, unlike creating one. A client deletes its own copy
        // only when this message comes back to it, so refusing one leaves the
        // constraint on every screen with nothing able to remove it, including
        // when a constrained prop is despawned. Ownership is the check that
        // matters, and it is below.
        var payload = ModuleProtocol.TryReadHandlerPayload(message);

        if (payload is not { Length: >= 2 })
        {
            return;
        }

        ushort id = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(payload);
        var entity = Entities.Get(id);

        switch (ConstraintDeleteRule.Decide(entity, sender.SmallId, sender.Permission, Config.ExtendedProtection))
        {
            case ConstraintDeleteVerdict.PassOn:
                Log("INFO", $"{sender.DisplayName} cleared constraint {id}, which the server had no record of");
                Relay(sender, message);
                return;

            case ConstraintDeleteVerdict.NotAConstraint:
                Log("WARN", $"{sender.DisplayName} tried to clear {id}, which is not a constraint");
                return;

            case ConstraintDeleteVerdict.NotYours:
                Log("WARN", $"{sender.DisplayName} tried to clear a constraint belonging to " +
                            $"SmallID {entity!.OwnerSmallId}");
                return;
        }

        // Both ends. The message names one, the clients drop both, and an end
        // left on our books would count against the cap for the rest of the
        // session with nothing able to remove it.
        ushort? partner = entity!.Partner;

        lock (_cacheLock)
        {
            _constraints.Remove(id);

            if (partner.HasValue)
            {
                _constraints.Remove(partner.Value);
            }
        }

        if (Entities.Remove(id))
        {
            Log("INFO", partner.HasValue
                ? $"{sender.DisplayName} cleared constraint {id} and {partner.Value}"
                : $"{sender.DisplayName} cleared constraint {id}");
        }

        if (partner.HasValue)
        {
            Entities.Remove(partner.Value);
        }

        Relay(sender, message);
    }

    /// <summary>
    /// Answers a constraint. The two ends become entities of their own, so the host
    /// allocates an id for each, writes them into the message and passes it on. They
    /// are the last two fields, so none of the constraint data before them has to be
    /// understood to do it.
    /// </summary>
    private void HandleConstraintCreate(ConnectedPlayer sender, byte[] message)
    {
        // Said on arrival, before any of the gates below.
        //
        // A client deletes its own constraint before sending this and waits for
        // the server to send it back, so anything refused here looks in game like
        // the constrainer doing nothing at all, for everybody including the person
        // holding it. Without this line there is no way to tell that apart from
        // the message never arriving.
        Log("INFO", $"Constraint request from {sender.DisplayName}");

        if (!sender.Permission.IsAtLeast(Config.Constrainer))
        {
            Log("WARN", $"{sender.DisplayName} tried to constrain but is " +
                        $"{sender.Permission.ToFusionString()}, not " +
                        $"{Config.Constrainer.ToFusionString()}, dropped. " +
                        "Lower the Constrainer rank in the panel to allow it.");
            return;
        }

        var pluginConstraint = Plugins?.Constraint.Raise(new Plugins.ConstraintEvent(
            sender.PlatformId, sender.DisplayName, sender.Permission));

        if (pluginConstraint is { Allowed: false })
        {
            Log("WARN", $"Constraint by {sender.DisplayName} denied by a plugin: " +
                        $"{pluginConstraint.Reason}");
            return;
        }

        // The same per-second cap as spawning, so a flood is cut off before any other work.
        if (!_rateLimiter.Allow(sender.SmallId, Clock()))
        {
            Refuse(sender, "constraint", $"Constraint by {sender.DisplayName} denied: over the per-second rate cap");
            return;
        }

        byte[]? payload = ModuleProtocol.TryReadHandlerPayload(message);

        if (payload == null)
        {
            Log("WARN", $"Constraint from {sender.DisplayName} did not parse");
            return;
        }

        // Two more entities per constraint, so the world cap has to hold here as
        // well or constraint spam walks straight past it.
        if (Entities.SpawnedCount + 2 > Config.MaxEntities)
        {
            Log("WARN", $"Constraint by {sender.DisplayName} denied: the world is full " +
                        $"({Entities.SpawnedCount}/{Config.MaxEntities}). Clear some props " +
                        "or raise Max entities.");
            return;
        }

        // Two entities each, so constraining answers to the spawn guard too, strikes included.
        var verdict = Guard.Check(sender, Entities.SpawnsOwnedBy(sender.SmallId));

        if (Guard.ExemptOverrun is { } overrun)
        {
            Log("WARN", $"Spam guard: {overrun}");
        }

        if (!verdict.Allowed)
        {
            EnforceSpamVerdict(sender, verdict, "Kicked for making too many constraints too quickly");
            return;
        }

        ushort point1 = Entities.AllocateId();
        ushort point2 = Entities.AllocateId();

        byte[]? rewritten = ModuleProtocol.WithPointIds(payload, point1, point2);

        if (rewritten == null)
        {
            Log("WARN", $"Constraint from {sender.DisplayName} was too short to carry its ids");
            return;
        }

        var end1 = Entities.Register(point1, ConstraintBarcode, sender.SmallId, 0, 0, 0);
        var end2 = Entities.Register(point2, ConstraintBarcode, sender.SmallId, 0, 0, 0);

        end1.Synthetic = true;
        end2.Synthetic = true;
        end1.Partner = point2;
        end2.Partner = point1;

        // What each end holds, so the constraint can be forgotten when that goes
        // rather than replayed onto whoever is given the same id next.
        var ends = ConstraintEnds.TryRead(payload);

        if (ends == null)
        {
            Log("WARN", $"Constraint by {sender.DisplayName} could not be read, so it is kept " +
                        "until it is cleared or the level changes");
        }

        var stored = StoredConstraint.For(sender.SmallId, rewritten, point2, ends,
            smallId => Players.Get(smallId)?.PlatformId);

        // Kept so somebody joining later is told about it. A host replays every
        // constraint on catch-up; without this everything welded together comes
        // apart for a newcomer while staying joined for everyone else.
        lock (_cacheLock)
        {
            _constraints[point1] = stored;
        }

        Broadcast(ModuleProtocol.WriteModuleToClients(
            ModuleProtocol.ConstraintCreateTag, sender.SmallId, rewritten), reliable: true);

        Log("INFO", $"Constraint by {sender.DisplayName}, ends {point1} and {point2}, " +
                    $"sent to {Players.Count} player(s)");
    }

    /// <summary>Stands in for a barcode so the panel and the culls can see these.</summary>
    private const string ConstraintBarcode = "fusion.constraint";

    /// <summary>
    /// The tracker id used for a catch-up spawn. A client allocates its own from
    /// zero upwards, so this is a number none of them will reach.
    /// </summary>
    private const uint CatchupTracker = uint.MaxValue;

    /// <summary>Keeps the "Refused an ownership request" line from repeating every tick.</summary>
    private readonly Dictionary<byte, DateTime> _ownershipRefusalLog = new();
    private readonly Dictionary<byte, DateTime> _brokenPoseLog = new();
    private readonly OutboundTrail _outbound = new();

    /// <summary>Keeps the line for a request refused because somebody sits in the vehicle to one per player.</summary>
    private readonly Dictionary<byte, DateTime> _seatRefusalLog = new();

    /// <summary>Keeps the line for a request refused because the entity has just changed hands to one per player.</summary>
    private readonly Dictionary<byte, DateTime> _holdRefusalLog = new();

    /// <summary>When an owner asking again for what it owns was last answered.</summary>
    private readonly OwnershipConfirmations _confirmations;

    /// <summary>When each entity last changed hands, so it is not flipped again straight away.</summary>
    private readonly OwnershipHold _ownershipHold;

    /// <summary>When a player refused by the hold was last told who owns it.</summary>
    private readonly OwnershipConfirmations _holdAnswers;

    /// <summary>
    /// When a rider's pose last took a vehicle. Two riders whose games both claim one would
    /// otherwise trade it at the network tick, which no request of theirs ever reaches.
    /// </summary>
    private readonly OwnershipHold _seatedPoseHold;

    private void HandleOwnershipRequest(ConnectedPlayer sender, byte[] message)
    {
        var request = TryReadOwnership(message);

        if (request == null)
        {
            // Silence here is a gun that stays where it was for everybody else
            // while the person holding it sees it in their hand: they asked to
            // own it, nothing answered, so they never start simulating it.
            Log("WARN", $"EntityOwnershipRequest from {sender.DisplayName} did not parse");
            return;
        }

        var (requestedOwner, entityId) = request.Value;

        // A LabFusion client only ever asks ownership for itself. A request naming
        // somebody else is spoofed, so it is refused before it reaches a plugin or
        // a tool gate, and nothing is set or announced.
        if (requestedOwner != sender.SmallId)
        {
            DateTime now = Clock();
            var lastRefusal = _ownershipRefusalLog.TryGetValue(sender.SmallId, out var when) ? when : (DateTime?)null;

            if (PoseLogThrottle.ShouldLog(lastRefusal, now))
            {
                _ownershipRefusalLog[sender.SmallId] = now;
                Log("WARN", $"Refused an ownership request from {sender.DisplayName} naming player " +
                            $"{requestedOwner} for entity {entityId}", console: false);
            }

            return;
        }

        if (Entities.Get(entityId) == null && TellToDropLeftover(sender, entityId))
        {
            return;
        }

        if (!MayHold(sender, entityId))
        {
            return;
        }

        var entity = Entities.Get(entityId);

        // Riding or bumping a car sends a request on every impact, and granting them set the owner
        // bouncing. Nobody is answered, since a client only changes owner when it is told to.
        if (WorldCatchup.RidersKeep(sender.SmallId, _seats.RidersOf(entityId)))
        {
            DateTime now = Clock();
            var lastRefusal = _seatRefusalLog.TryGetValue(sender.SmallId, out var when) ? when : (DateTime?)null;

            if (PoseLogThrottle.ShouldLog(lastRefusal, now))
            {
                _seatRefusalLog[sender.SmallId] = now;
                Log("INFO", $"Refused {sender.DisplayName} ownership of entity {entityId}, which somebody " +
                            "is sitting in", console: false);
            }

            return;
        }

        // Every client that saw the seat has locked the owner to the driver, so granting it to a
        // fellow rider only set the owner bouncing. This is refused silently too.
        if (entity?.OwnerSmallId is { } driver
            && WorldCatchup.DriverKeeps(sender.SmallId, driver, _seats.SeatOf(driver)?.EntityId,
                _seats.SeatOf(sender.SmallId)?.EntityId, _grabs.HoldersOf(entityId), entityId))
        {
            return;
        }

        // A client asks again on every impact, and each copy went to every player. Only the
        // asker is answered, at most every half second, so a client whose view drifted still heals.
        if (entity?.OwnerSmallId == requestedOwner)
        {
            if (_confirmations.ShouldConfirm(sender.SmallId, entityId))
            {
                SendTo(sender.Connection, FusionProtocol.BuildOwnershipResponse(requestedOwner, entityId), reliable: true);
            }

            return;
        }

        // A client asks again on every physics contact, and one van nine of them fought over
        // came to about 58 requests a second. Only asks that could change an owner are counted,
        // since the repeats above cost a send every half second at most.
        if (!WithinBudget(sender, MessageKind.Ownership))
        {
            return;
        }

        // Every change snaps the entity to the new owner's copy, so one that has just changed
        // hands keeps them for a moment. One nobody owns is nobody's to keep, so it is let through.
        if (entity?.OwnerSmallId is { } currentOwner
            && _ownershipHold.Holding(entityId)
            && !MayTakeHeldEntity(sender, entityId))
        {
            // Answered on a throttle of its own. Sharing the one above would leave a player who
            // has just lost the entity with silence, which is the case that most needs the answer.
            if (_holdAnswers.ShouldConfirm(sender.SmallId, entityId))
            {
                SendTo(sender.Connection, FusionProtocol.BuildOwnershipResponse(currentOwner, entityId),
                    reliable: true);
            }

            DateTime refusedAt = Clock();
            var lastHoldRefusal = _holdRefusalLog.TryGetValue(sender.SmallId, out var last) ? last : (DateTime?)null;

            if (PoseLogThrottle.ShouldLog(lastHoldRefusal, refusedAt))
            {
                _holdRefusalLog[sender.SmallId] = refusedAt;
                Log("INFO", $"Refused {sender.DisplayName} ownership of entity {entityId}, which changed hands " +
                            "a moment ago", console: false);
            }

            return;
        }

        ulong ownerPlatformId = entity?.OwnerSmallId is { } ownerSmall
            ? Players.Get(ownerSmall)?.PlatformId ?? 0UL
            : 0UL;

        var ownershipVerdict = Plugins?.Ownership.Raise(new Plugins.OwnershipEvent(
            sender.PlatformId, sender.SmallId, sender.DisplayName, sender.Permission,
            entityId, entity?.Barcode ?? "", ownerPlatformId));

        if (ownershipVerdict is { Allowed: false })
        {
            Log("INFO", $"A plugin refused {sender.DisplayName} ownership of entity {entityId}: " +
                        $"{ownershipVerdict.Reason}", console: false);
            return;
        }

        Entities.SetOwner(entityId, requestedOwner);
        _ownershipHold.Note(entityId);

        // The host's only job here is to confirm; it never claims anything itself.
        AnnounceOwner(entityId, requestedOwner);

        Log("INFO", $"Ownership of entity {entityId} given to player {requestedOwner}, " +
                    $"asked for by {sender.DisplayName}", console: false);
    }

    /// <summary>
    /// Who may take an entity that has just changed hands: whoever sits in it and whoever
    /// holds it. Waiting out the hold would leave a rider's own vehicle simulated elsewhere.
    /// </summary>
    private bool MayTakeHeldEntity(ConnectedPlayer sender, ushort entityId)
        => _seats.SeatOf(sender.SmallId)?.EntityId == entityId
        || _grabs.HoldersOf(entityId).Contains(sender.SmallId);

    /// <summary>
    /// Tells everybody who owns an entity now.
    ///
    /// Deciding it here and saying nothing is not enough. When a player leaves,
    /// every client independently drops the owner of everything they held, so a
    /// prop handed to an heir is owned by nobody as far as any of them knows.
    /// Nobody simulates it, and after half a second without a pose their copy
    /// freezes it in place. Adopting an ownerless prop for a newcomer had the
    /// same shape: the server knew, and only the newcomer was told.
    /// </summary>
    private void AnnounceOwner(ushort entityId, byte owner)
    {
        RevealKeptTo(entityId, owner);

        Broadcast(FusionProtocol.BuildOwnershipResponse(owner, entityId), reliable: true);
    }

    /// <summary>
    /// Seat changes go through these so the registry's Occupied flag follows the
    /// seat book, for the entity a rider left and the one they sat in.
    /// </summary>
    private void SeatIngress(byte rider, ushort entityId, byte index, DateTime now)
    {
        lock (_seatLock)
        {
            ushort? before = _seats.SeatOf(rider)?.EntityId;

            _seats.Ingress(rider, entityId, index, now);
            _everSeated.Add(entityId);

            if (Entities.Get(entityId) is { } entity)
            {
                entity.SatIn = true;
            }

            SyncOccupied(before);
            SyncOccupied(entityId);
        }
    }

    private bool SeatEgress(byte rider)
    {
        lock (_seatLock)
        {
            ushort? before = _seats.SeatOf(rider)?.EntityId;

            bool left = _seats.Egress(rider);

            SyncOccupied(before);

            return left;
        }
    }

    private int SeatForgetRider(byte rider)
    {
        lock (_seatLock)
        {
            ushort? before = _seats.SeatOf(rider)?.EntityId;

            int forgotten = _seats.ForgetRider(rider);

            SyncOccupied(before);

            return forgotten;
        }
    }

    private void SyncOccupied(ushort? entityId)
    {
        if (entityId is { } id)
        {
            Entities.SetOccupied(id, _seats.IsOccupied(id));
        }
    }

    /// <summary>
    /// Remembers where a player is standing. Teleporting needs it, and so does
    /// noticing a rider who left a seat without the server hearing.
    /// </summary>
    private void LogBrokenPose(ConnectedPlayer sender, string problem)
    {
        DateTime now = Clock();
        var last = _brokenPoseLog.TryGetValue(sender.SmallId, out var when) ? when : (DateTime?)null;

        if (PoseLogThrottle.ShouldLog(last, now))
        {
            _brokenPoseLog[sender.SmallId] = now;
            Log("WARN", $"Dropped a broken pose from {sender.DisplayName}: {problem}, which would crash the players near them");
        }
    }

    /// <summary>Tracks where a player is. False for a pose that is dropped rather than passed on.</summary>
    private bool TrackPlayerPose(ConnectedPlayer sender, byte[] message)
    {
        var pose = FusionProtocol.TryReadPlayerPoseUpdate(message);

        if (pose == null)
        {
            return true;
        }

        if (pose.Value.Pose.Problem is { } problem)
        {
            LogBrokenPose(sender, problem);
            return false;
        }

        sender.LastPosition = pose.Value.Pose.PelvisPosition;
        sender.HasPosition = true;
        sender.LastVelocity = pose.Value.Pose.PelvisVelocity;

        CheckForFlight(sender);

        // An egress is sent once and can be missed, which would leave the rider
        // replayed into a vehicle they are nowhere near.
        if (_seats.SeatOf(sender.SmallId) is { } seat
            && Entities.Get(seat.EntityId) is { } vehicle
            && vehicle.PositionKnown
            && SeatBook.IsStale(sender.LastPosition.X, sender.LastPosition.Y, sender.LastPosition.Z,
                vehicle.X, vehicle.Y, vehicle.Z))
        {
            SeatEgress(sender.SmallId);

            Log("INFO", $"{sender.DisplayName} is more than 15 m from entity {seat.EntityId}, " +
                        $"taken out of seat {seat.Index}", console: false);
        }

        return true;
    }

    /// <summary>
    /// Watches a player's height for a flight. A fly mod spawns its gun on the player's own machine, so
    /// the server never sees the gun, only where their body goes. Staff, and anybody in a seat, are left
    /// alone, and enough flights inside the window are a kick.
    /// </summary>
    private void CheckForFlight(ConnectedPlayer sender)
    {
        if (sender.Permission.IsAtLeast(Config.FlightExemptLevel) || _seats.SeatOf(sender.SmallId) != null)
        {
            return;
        }

        var now = Clock();
        var flight = _flight.Note(sender.SmallId, sender.LastPosition.Y, now);

        if (flight.Kind == FlightKind.None)
        {
            return;
        }

        string way = flight.Kind == FlightKind.Climb ? "climbed" : "descended";
        string tool = HoldsANimbus(sender.SmallId) ? ", holding a Nimbus gun" : "";

        Log("WARN", $"{sender.DisplayName} {way} {flight.Speed:0.0} m/s for " +
                    $"{Config.FlightWindowSeconds:0.#} s at {sender.LastPosition.Y:0} m{tool}, which looks like flying");

        if (_flight.Strike(sender.SmallId, now))
        {
            Kick(sender.SmallId, "Flying");
        }
    }

    /// <summary>Whether a player holds a nimbus gun the server knows about, which only a spawned one is.</summary>
    private bool HoldsANimbus(byte smallId)
        => _grabs.All()
            .Where(h => h.Player == smallId)
            .Any(h => Entities.Get(h.EntityId) is { } entity && ToolGate.Family(entity.Barcode) == ToolFamily.Nimbus);

    /// <summary>
    /// Notes a hit for the panel. Kept off the console because a firefight would
    /// scroll everything else away.
    /// </summary>
    private void RecordHit(ConnectedPlayer sender, byte[] message)
    {
        if (!Config.LogCombat || GateProtocol.TryReadDamage(message) is not { } damage
            || !CombatLog.IsWorthLogging(damage))
        {
            return;
        }

        var (_, _, target) = ServerProtocol.ReadRoute(message);
        string? name = target.HasValue ? Players.Get(target.Value)?.DisplayName : null;

        Log(CombatLog.Level, CombatLog.Describe(sender.DisplayName, name, damage), console: false);
    }

    /// <summary>Keeps the ignored-pose and kept-prop-moved log lines from repeating every tick.</summary>
    private readonly PoseLogThrottle _poseLog = new();

    /// <param name="quiet">True for an answer to a ghost probe, which a settled player sends for a prop nobody owns.</param>
    private void TrackEntityPose(ConnectedPlayer sender, (ushort EntityId, Vec3 Position, Vec3 Velocity, byte[] Rotation) pose,
        bool quiet = false)
    {
        ushort vehicleId = pose.EntityId;

        // The buyer never asks about its own spawn, and its first pose for it is the sign it has built it.
        bool holsterDue;

        lock (_cacheLock)
        {
            holsterDue = _holsterAwaitingPose.TryGetValue(vehicleId, out byte holder) && holder == sender.SmallId
                         && _holsterAwaitingPose.Remove(vehicleId);
        }

        // Later, so a draw this unreliable pose overtook has landed and the replay finds the slot empty.
        if (holsterDue)
        {
            Defer(HolderPoseReplayDelay, () =>
            {
                if (Players.Get(sender.SmallId) == sender)
                {
                    ReplayHolster(sender, vehicleId);
                }
            });
        }

        // A vehicle follows whoever is in its driver seat, which is the client
        // Fusion's AtvExtender has simulating it. This runs before the pose below
        // is judged, so a driver who has just sat down owns the vehicle before
        // their own pose is weighed against the registry.
        // The hold here is against the last pose that took the vehicle rather than any change,
        // so a driver sitting down still takes the wheel from whoever just asked for the car.
        if (_seats.SeatOf(sender.SmallId) is { } seat
            && Entities.Get(vehicleId) is { } vehicle
            && WorldCatchup.OwnerFromSeatedPose(sender.SmallId, vehicle.OwnerSmallId, seat.EntityId, vehicleId,
                seat.Index, Config.DriverSeatIndex)
            && !_seatedPoseHold.Holding(vehicleId))
        {
            // MayHold can remove the entity outright, so a refusal must stop
            // here rather than fall into the pose gate below and register the
            // id again as a fresh discovered entity.
            if (!MayHold(sender, vehicleId))
            {
                return;
            }

            Entities.SetOwner(vehicleId, sender.SmallId);
            _ownershipHold.Note(vehicleId);
            _seatedPoseHold.Note(vehicleId);
            AnnounceOwner(vehicleId, sender.SmallId);

            Log("INFO", $"Entity {vehicleId} now owned by {sender.DisplayName} (player {sender.SmallId}), " +
                        $"who sits in it in seat {seat.Index}", console: false);
        }

        var known = Entities.Get(vehicleId);

        if (known == null && TellToDropLeftover(sender, vehicleId))
        {
            return;
        }

        // A pose from anybody but the entity's current owner is a stale or racing
        // copy: a client only applies a pose from the owner it was told about, so
        // recording this one would silently move the entity for whoever catches up
        // next. A pose for an id nobody spawned is exempt, since that is how scene
        // props are noticed in the first place.
        if (known != null && known.OwnerSmallId != sender.SmallId)
        {
            if (!quiet && _poseLog.AllowIgnored(vehicleId, sender.SmallId, Clock()))
            {
                string ownerName = known.OwnerSmallId is { } ownerId
                    ? Players.Get(ownerId)?.DisplayName ?? "nobody"
                    : "nobody";

                Log("INFO", $"Ignored a pose for entity {vehicleId} ('{known.ShortName}') from " +
                            $"{sender.DisplayName}, owned by {ownerName}", console: false);
            }

            return;
        }

        // How far the sender stood from it, for the ammo cull's log line.
        float? ownerDistance = sender.HasPosition
            ? new Vec3(
                pose.Position.X - sender.LastPosition.X,
                pose.Position.Y - sender.LastPosition.Y,
                pose.Position.Z - sender.LastPosition.Z).Magnitude
            : null;

        var noted = Entities.NotePose(vehicleId, sender.SmallId,
            pose.Position.X, pose.Position.Y, pose.Position.Z,
            pose.Rotation,
            pose.Velocity.X, pose.Velocity.Y, pose.Velocity.Z,
            ownerDistance, Config.MaxEntitiesPerPlayer);

        if (noted == PoseNoted.Discovered)
        {
            NoteScenePropId(vehicleId);
        }

        // The pose is still relayed, so a real level prop keeps working for everybody else.
        if (noted == PoseNoted.OwnerAtCap && _levelPropsRefused.Add(sender.PlatformId))
        {
            Log("WARN", $"Not tracking more level props for {sender.DisplayName}: they already have " +
                        $"{Entities.DiscoveredOwnedBy(sender.SmallId)}");
        }

        if (known is { Persistent: true, KeptAt: { } keptAt })
        {
            float moved = new Vec3(
                known.X - keptAt.X, known.Y - keptAt.Y, known.Z - keptAt.Z).Magnitude;

            if (moved > 0.5f && _poseLog.AllowKeptMoved(vehicleId, Clock()))
            {
                Log("INFO", $"Kept '{known.ShortName}' (entity {vehicleId}) is {moved:0.0} m from where " +
                            $"it was kept, pose from {sender.DisplayName}", console: false);
            }
        }
    }

    /// <summary>
    /// Passes a player's pose on, sending a player further than FarPoseRange only every FarPoseDivisor'th.
    /// Voice's test of distance is used, so a loading player or an unknown position is sent everything.
    /// A seated rider moves with the vehicle, so neither end being seated is thinned.
    /// </summary>
    private void RelayPlayerPose(ConnectedPlayer sender, byte[] message)
    {
        var stamped = ServerProtocol.StampSender(message, sender.SmallId);
        bool senderSeated = _seats.SeatOf(sender.SmallId) != null;
        int count = sender.PosesRelayed++;

        foreach (var player in Players.Players)
        {
            // Offset by the receiver, so far players are not all sent the same tick's pose.
            if (player.SmallId == sender.SmallId
                || ((count + player.SmallId) % Config.FarPoseDivisor != 0
                    && !senderSeated && _seats.SeatOf(player.SmallId) == null
                    && !VoiceReach.Reaches(sender, player, Config.FarPoseRange)))
            {
                continue;
            }

            if (SendTo(player.Connection, stamped, reliable: false))
            {
                player.BytesOut += stamped.Length;
            }
        }
    }

    private readonly PoseThinning _thinning = new();

    /// <summary>
    /// Passes a prop's pose on, sending a moving prop's poses to players far from it only a few
    /// times a second. Its resting pose is reliable and always sent, so it still ends up in place.
    /// </summary>
    private void RelayEntityPose(ConnectedPlayer sender, byte[] message,
        (ushort EntityId, Vec3 Position, Vec3 Velocity, byte[] Rotation)? pose)
    {
        var (relayType, channel, _) = ServerProtocol.ReadRoute(message);

        if (Config.PoseThinDistance <= 0 || Config.FarPosesPerSecond <= 0 || pose is not { } read
            || relayType != 3 || channel != 1)
        {
            Relay(sender, message);
            return;
        }

        var stamped = ServerProtocol.StampSender(message, sender.SmallId);
        var now = Clock();

        foreach (var player in Players.Players)
        {
            if (player.SmallId == sender.SmallId || SkipsWhileLoading(player, stamped, reliable: false))
            {
                continue;
            }

            if (player.HasPosition
                && new Vec3(read.Position.X - player.LastPosition.X, read.Position.Y - player.LastPosition.Y,
                    read.Position.Z - player.LastPosition.Z).Magnitude > Config.PoseThinDistance
                && !_thinning.ShouldSend(read.EntityId, player.SmallId, now, Config.FarPosesPerSecond))
            {
                continue;
            }

            // A far player's slot is spent here even if SendTo then holds the pose back for a
            // full buffer, which costs them at most one slot of the thinned rate.
            if (SendTo(player.Connection, stamped, reliable: false))
            {
                player.BytesOut += stamped.Length;
            }
        }
    }

    /// <summary>Passes a voice packet on to the players close enough to hear it, or to everyone while it feeds a radio or phone.</summary>
    private void RelayVoice(ConnectedPlayer sender, byte[] message)
    {
        var stamped = ServerProtocol.StampSender(message, sender.SmallId);
        bool reliable = ServerProtocol.ReadRoute(message).Channel != 1;
        bool everywhere = _voiceProxies.Feeds(sender.SmallId);
        var hook = Plugins?.Voice;

        // Walls are a plugin's to judge; a proxy voice is meant to carry everywhere, and a
        // loading player's position is stale, so both are left to range alone.
        bool ask = !everywhere && hook is { Count: > 0 } && sender.HasPosition && !sender.Loading;
        float reach = ask ? VoiceReach.ReachOf(sender, Config.VoiceRelayRange) : 0;

        foreach (var player in Players.Players)
        {
            if (player.SmallId == sender.SmallId
                || !(everywhere || VoiceReach.Reaches(sender, player, Config.VoiceRelayRange)))
            {
                continue;
            }

            if (ask && player.HasPosition && !player.Loading
                && !hook!.Raise(new Plugins.VoiceEvent(sender.PlatformId, player.PlatformId,
                    sender.LastPosition.X, sender.LastPosition.Y, sender.LastPosition.Z,
                    player.LastPosition.X, player.LastPosition.Y, player.LastPosition.Z,
                    reach)).Allowed)
            {
                continue;
            }

            if (SendTo(player.Connection, stamped, reliable))
            {
                player.BytesOut += stamped.Length;
            }
        }
    }

    private readonly VoiceProxyInputs _voiceProxies = new();

    private readonly VoiceGate _voiceGate;

    private readonly ExplosionLimit _explosions = new();

    /// <summary>Ids removed in the last two minutes, so a copy a player kept of one can be told to go.</summary>
    private readonly RecentRemovals _removedLately;

    private readonly Dictionary<(byte Player, ushort Id), DateTime> _leftoverTold = new();

    /// <summary>
    /// A player still building an item when it was removed keeps their copy, and their poses for it
    /// read as a new piece of the map. Tells their game to drop it, at most every five seconds.
    /// </summary>
    /// <returns>True when the id is one the server removed lately, so the caller stops there.</returns>
    private bool TellToDropLeftover(ConnectedPlayer sender, ushort id)
    {
        if (!_removedLately.Contains(id))
        {
            return false;
        }

        var now = Clock();

        if (!_leftoverTold.TryGetValue((sender.SmallId, id), out var told) || now - told >= TimeSpan.FromSeconds(5))
        {
            _leftoverTold[(sender.SmallId, id)] = now;
            SendTo(sender.Connection, ServerProtocol.WriteDespawnResponse(PlayerRegistry.ServerSmallId, id, despawnEffect: false),
                reliable: true);
            Log("INFO", $"Told {sender.DisplayName} to drop their copy of entity {id}, which was removed", console: false);
        }

        return true;
    }

    /// <summary>Kept props each player's game was told to drop for being far away.</summary>
    private readonly Dictionary<byte, HashSet<ushort>> _keptHidden = new();

    private DateTime _lastKeptCull = DateTime.MinValue;

    /// <summary>
    /// Once a second, drops kept props from the games of players far from them and gives them back
    /// as those players come near. One somebody holds, rides or took goes to everybody, and nobody
    /// is touched while they load or are still being caught up.
    /// </summary>
    private void CullKeptPropsByRange()
    {
        var now = Clock();

        if (!Config.CullKeptPropsByRange || now - _lastKeptCull < TimeSpan.FromSeconds(1))
        {
            return;
        }

        _lastKeptCull = now;

        var kept = Entities.Entities.Where(e => e.Persistent).Select(e => (Entity: e, Range: KeptRangeFor(e.Barcode))).ToList();

        if (kept.Count == 0)
        {
            return;
        }

        var inUse = EntitiesInUse();
        HashSet<ushort> welded;

        lock (_cacheLock)
        {
            welded = _constraints.Values.SelectMany(c => c.Props).ToHashSet();
        }

        foreach (var player in Players.Players)
        {
            if (!player.Loaded || player.Loading || !player.HasPosition || _catchup.Waiting(player.SmallId) > 0
                || Backlogged(player))
            {
                continue;
            }

            if (!_keptHidden.TryGetValue(player.SmallId, out var hidden))
            {
                hidden = new HashSet<ushort>();
                _keptHidden[player.SmallId] = hidden;
            }

            var at = player.LastPosition;
            int shown = 0;

            foreach (var (entity, range) in kept)
            {
                bool busy = inUse.Contains(entity.Id) || welded.Contains(entity.Id) || entity.Occupied
                            || entity.OwnerSmallId == player.SmallId
                            || (Config.FreezeKeptProps && entity.OwnerSmallId != null);

                // Where it lies, not where it was kept, since somebody may have carried it off.
                float distance = new Vec3(entity.X - at.X, entity.Y - at.Y, entity.Z - at.Z).Magnitude;

                if (hidden.Contains(entity.Id))
                {
                    if ((busy || distance <= range) && shown < KeptShowsPerSecond && ShowKept(player, entity))
                    {
                        hidden.Remove(entity.Id);
                        shown++;
                    }
                }
                else if (!busy && distance > range + Config.KeptPropRangeMargin
                         && Delivered(player, ServerProtocol.WriteDespawnResponse(
                             PlayerRegistry.ServerSmallId, entity.Id, despawnEffect: false)))
                {
                    hidden.Add(entity.Id);
                }
            }
        }
    }

    /// <summary>Kept props given back to one player a second, so walking into a crowd of them is not a burst.</summary>
    private const int KeptShowsPerSecond = 20;

    /// <summary>Sent now, or held behind what already waits for them, which still reaches them in order.</summary>
    private bool Delivered(ConnectedPlayer player, byte[] message)
        => SendTo(player.Connection, message, reliable: true)
           || _retry.Waiting(player.Connection.m_HSteamNetConnection) > 0;

    /// <summary>
    /// Gives a player back a kept prop where it lies, with its owner's cull status as a joiner is
    /// told it. Its variables follow once their game asks about it.
    /// </summary>
    private bool ShowKept(ConnectedPlayer player, TrackedEntity entity)
    {
        if (CatchupSpawnFor(entity, player, atKeptSpot: false) is not { } spawn || !Delivered(player, spawn))
        {
            return false;
        }

        if (entity.CulledForOwner && entity.OwnerSmallId is { } owner && owner != player.SmallId
            && Players.Get(owner) != null)
        {
            Delivered(player, FusionProtocol.BuildCullStatus(owner, player.SmallId, entity.Id, true));
        }

        return true;
    }

    /// <summary>Gives a new owner a kept prop their game was told to drop, before they are told they own it.</summary>
    private void RevealKeptTo(ushort entityId, byte owner)
    {
        if (_keptHidden.TryGetValue(owner, out var hidden) && hidden.Contains(entityId)
            && Entities.Get(entityId) is { } entity && Players.Get(owner) is { } player
            && ShowKept(player, entity))
        {
            hidden.Remove(entityId);
        }
    }

    private float KeptRangeFor(string barcode)
        => Config.KeptPropRanges
            .Where(r => barcode.StartsWith(r.Key, StringComparison.Ordinal))
            .OrderByDescending(r => r.Key.Length)
            .Select(r => (float?)r.Value)
            .FirstOrDefault() ?? Config.KeptPropRange;

    /// <summary>Voice bytes each player sent since the last health line, so an open mic shows up.</summary>
    private readonly Dictionary<string, long> _voiceBySender = new();

    /// <summary>
    /// Follows what a player holds, reading only, so the grab carries on to the other
    /// clients as usual. Grabbing anything but an entity empties that hand.
    /// </summary>
    private void NoteGrab(ConnectedPlayer sender, byte[] message)
    {
        if (FusionProtocol.TryReadGrab(message) is not { } grab)
        {
            return;
        }

        // The bytes the other clients are about to get, kept so a joiner can be sent the
        // same grab rather than one built from a record that has no grip in it.
        byte[] stamped = ServerProtocol.StampSender(message, sender.SmallId);

        // StampSender hands back the same array when there is nobody to address, and a
        // grab with no sender in it reaches nobody live and is dropped by a joiner too.
        bool addressed = !ReferenceEquals(stamped, message);

        bool grabbed = grab.Group == FusionProtocol.GrabGroupEntity && grab.IsGrabbed && addressed
                       && WorldCatchup.KnownGrabTarget(grab.EntityId, sender.SmallId,
                           id => Entities.Get(id) != null, id => Players.Get(id) != null);

        ushort? letGo = grabbed
            ? _grabs.Grab(sender.SmallId, grab.Hand, grab.EntityId, stamped)
            : _grabs.Release(sender.SmallId, grab.Hand);

        // A gun in a hand has left its slot, so the holder's first pose must not put it back.
        if (grabbed)
        {
            lock (_cacheLock)
            {
                _holsterAwaitingPose.Remove(grab.EntityId);
            }
        }

        if (letGo is { } released)
        {
            PassToHolder(sender, released);
        }
    }

    /// <summary>
    /// Gives an item its owner let go of to whoever still holds it. Fusion only takes an
    /// item back when the last hand on it is the same player's, so nobody asked.
    /// </summary>
    private void PassToHolder(ConnectedPlayer releaser, ushort entityId)
    {
        var entity = Entities.Get(entityId);

        if (entity is { Persistent: true })
        {
            entity.LetGoAt = Clock();
        }

        if (entity == null
            || WorldCatchup.NextHolder(releaser.SmallId, entity.OwnerSmallId, _grabs.HoldersOf(entityId)) is not { } next
            || Players.Get(next) is not { } holder)
        {
            return;
        }

        // Every client that saw the seat has locked a vehicle to its driver, and while anybody sits
        // in it only its riders may take it.
        if (WorldCatchup.RidersKeep(next, _seats.RidersOf(entityId))
            || WorldCatchup.DriverKeeps(next, entity.OwnerSmallId, _seats.SeatOf(releaser.SmallId)?.EntityId,
                _seats.SeatOf(next)?.EntityId, _grabs.HoldersOf(entityId), entityId))
        {
            return;
        }

        if (!MayHold(holder, entityId))
        {
            return;
        }

        Entities.SetOwner(entityId, next);
        AnnounceOwner(entityId, next);

        Log("INFO", $"Entity {entityId} passed to {holder.DisplayName}, who is still holding it", console: false);
    }

    /// <summary>
    /// Sends a client's request for an entity's state to whoever owns it now, and
    /// tells the asker who that is. Relayed as it was, a request naming an owner who
    /// had left, an old owner, or player 0 was never answered, so the gun in the real
    /// owner's hand floated for the newcomer.
    /// </summary>
    private void HandleEntityDataRequest(ConnectedPlayer sender, byte[] message)
    {
        if (FusionProtocol.TryReadEntityDataRequest(message) is not { } request)
        {
            Relay(sender, message);
            return;
        }

        // The item was spawned late on this client after it was despawned here, so it asks about a dead id.
        if (Entities.Get(request.EntityId) == null && _removedThisLevel.Contains(request.EntityId))
        {
            byte despawner = DespawnAttribution.For(sender.SmallId, Players.Players.Select(p => p.SmallId).ToList());

            SendTo(sender.Connection,
                ServerProtocol.WriteDespawnResponse(despawner, request.EntityId, false), reliable: true);

            Log("INFO", $"Data request by {sender.DisplayName} for removed entity {request.EntityId} " +
                        "answered with a despawn", console: false);
            return;
        }

        var entity = Entities.Get(request.EntityId);

        // A game asks exactly when it builds the entity.
        if (entity != null)
        {
            NoteBuilder(entity, sender);
        }

        byte? target = WorldCatchup.DataRequestTarget(
            request.Target,
            entity?.OwnerSmallId,
            sender.SmallId,
            id => Players.Get(id) != null);

        // Nobody here owns it, so the request went to nobody. A player whose game built it can answer instead.
        if (target == null && entity != null && Probeable(entity)
            && (entity.OwnerSmallId is not { } absent || Players.Get(absent) == null)
            && SteadiestBuilder(entity, sender.SmallId) is { } settled)
        {
            target = settled.SmallId;
        }

        ConnectedPlayer? asked;

        if (target is { } owner && Players.Get(owner) is { } current)
        {
            SendTo(sender.Connection,
                FusionProtocol.BuildOwnershipResponse(owner, request.EntityId), reliable: true);

            bool sent = SendTo(current.Connection,
                FusionProtocol.BuildEntityDataRequest(sender.SmallId, owner, request.EntityId),
                reliable: true);

            Log("INFO", $"Data request by {sender.DisplayName} for entity {request.EntityId} " +
                        $"redirected from {request.Target?.ToString() ?? "nobody"} to player {owner}", console: false);

            // A refused send never reached them, so they cannot count as asked.
            asked = sent ? current : null;
        }
        else
        {
            asked = Relay(sender, message) && request.Target is { } named ? Players.Get(named) : null;
        }

        ProbeForGhost(sender, entity, asked);

        ReplayVariables(sender, request.EntityId);
        ReplaySeats(sender, request.EntityId);
        ReplayGrabs(sender, request.EntityId);

        // A game drops a slot insert for a gun it has not built, and it asks this once it has.
        ReplayHolster(sender, request.EntityId);
    }

    /// <summary>Spawned items whose owner was asked about them and has not answered with a pose yet.</summary>
    private readonly GhostProbe _ghosts;

    /// <summary>Spawned crates only: level objects, kept props and constraint ends are not ours to judge, or never answer.</summary>
    private static bool Probeable(TrackedEntity entity)
        => entity is { Discovered: false, Persistent: false, Synthetic: false } && !string.IsNullOrEmpty(entity.Barcode);

    /// <summary>
    /// Watches for an answer from a witness to the entity: whoever the request went to when they are one,
    /// or else the steadiest witness, asked here. A game that never built it is silent for no reason.
    /// </summary>
    private void ProbeForGhost(ConnectedPlayer requester, TrackedEntity? entity, ConnectedPlayer? sentTo)
    {
        // A requester who saw it spawn was told about it live, so there is no catch-up to check.
        if (entity == null || !Probeable(entity) || entity.OwnerSmallId == requester.SmallId || _ghosts.Has(entity.Id)
            || SawSpawn(entity, requester))
        {
            return;
        }

        var asked = sentTo != null && sentTo != requester && Askable(entity, sentTo)
            ? sentTo
            : AskWitness(entity, requester.SmallId, null);

        if (asked == null)
        {
            var others = Players.Players.Where(p => p.Loaded && p != requester).ToList();

            // Under a deadline old, the spawner may simply not have posed it yet.
            if (others.Count > 0 && !others.Any(p => IsWitness(entity, p)) && Clock() - entity.SpawnedAt >= GhostProbe.Wait)
            {
                LogPossibleGhost(entity, "nobody here who saw it spawned has shown they have it");
            }

            return;
        }

        string owner = entity.OwnerSmallId is { } id ? Players.Get(id)?.DisplayName ?? $"player {id}" : "nobody";
        _ghosts.Start(entity, requester.SmallId, asked.SmallId, asked.DisplayName, owner);
    }

    /// <summary>
    /// Notes a game that showed it built the entity, if its player was here when it was registered. A later
    /// joiner built it from our own list, so it would vouch for a ghost too.
    /// </summary>
    private static void NoteBuilder(TrackedEntity entity, ConnectedPlayer player)
    {
        if (!SawSpawn(entity, player))
        {
            return;
        }

        lock (entity.Builders)
        {
            entity.Builders.Add(player.SmallId);
        }
    }

    /// <summary>Whether their game had loaded when the entity was registered, so it was told about it live.</summary>
    private static bool SawSpawn(TrackedEntity entity, ConnectedPlayer player)
        => player.LoadedAt is { } loaded && loaded <= entity.SpawnedAt;

    /// <summary>
    /// Whether this player saw the entity spawn and their game showed it built it. The load time is
    /// checked too, because whoever is given a leaver's small id inherits their place in Builders.
    /// </summary>
    private static bool IsWitness(TrackedEntity entity, ConnectedPlayer player)
    {
        if (!SawSpawn(entity, player))
        {
            return false;
        }

        lock (entity.Builders)
        {
            return entity.Builders.Contains(player.SmallId);
        }
    }

    /// <summary>A loaded witness who will hear a request now, not behind a backlog.</summary>
    private bool Askable(TrackedEntity entity, ConnectedPlayer player)
        => player.Loaded && IsWitness(entity, player) && !Backlogged(player);

    private bool Backlogged(ConnectedPlayer player)
        => _retry.Waiting(player.Connection.m_HSteamNetConnection) > 0
           || _congested.Contains(player.Connection.m_HSteamNetConnection);

    /// <summary>The steadiest askable witness, leaving out the requester and anybody else given.</summary>
    private IEnumerable<ConnectedPlayer> Witnesses(TrackedEntity entity, byte requester, byte? alsoExcept)
        => Players.Players
            .Where(p => p.SmallId != requester && p.SmallId != alsoExcept && Askable(entity, p))
            .OrderBy(p => p.JoinedAt)
            .ThenBy(p => p.SmallId);

    private ConnectedPlayer? SteadiestBuilder(TrackedEntity entity, byte except)
        => Witnesses(entity, except, null).FirstOrDefault();

    /// <summary>Sends a data request for the requester to the steadiest witness whose send goes out.</summary>
    private ConnectedPlayer? AskWitness(TrackedEntity entity, byte requester, byte? alsoExcept)
    {
        foreach (var witness in Witnesses(entity, requester, alsoExcept).ToList())
        {
            if (SendTo(witness.Connection, FusionProtocol.BuildEntityDataRequest(requester, witness.SmallId, entity.Id),
                    reliable: true))
            {
                return witness;
            }
        }

        return null;
    }

    /// <summary>Once per entity, since every joiner asks about it.</summary>
    private void LogPossibleGhost(TrackedEntity entity, string why)
    {
        if (entity.NoWitnessLogged)
        {
            return;
        }

        entity.NoWitnessLogged = true;
        Log("INFO", $"Possible ghost: entity {entity.Id} ('{entity.ShortName}'), {why}", console: false);
    }

    /// <summary>
    /// Asks a second witness about each entity the first did not answer for, and removes it everywhere
    /// when they are silent too. A joiner is built from this list, so they alone saw such an item.
    /// Removal takes two silences, each from a witness still here and not backlogged at their deadline.
    /// </summary>
    private void CheckGhostProbes()
    {
        foreach (var probe in _ghosts.TakeDue())
        {
            var entity = probe.Entity;

            // Gone, handed on, or nobody left to answer on behalf of, so there is nothing to judge.
            if (!ReferenceEquals(Entities.Get(entity.Id), entity) || entity.OwnerSmallId != probe.Owner
                || Players.Get(probe.Requester) == null)
            {
                continue;
            }

            var current = Players.Get(probe.Second ?? probe.Asked);
            bool here = current != null && IsWitness(entity, current);

            // Too backlogged to have heard us, so the silence says nothing yet.
            if (here && Backlogged(current!))
            {
                if (++probe.Rearms <= 3)
                {
                    _ghosts.Requeue(probe);
                }
                else if (!entity.DropLogged)
                {
                    entity.DropLogged = true;
                    Log("INFO", $"Ghost check dropped for entity {entity.Id} ('{entity.ShortName}'): " +
                                $"{current!.DisplayName} stayed backlogged", console: false);
                }

                continue;
            }

            // The first player asked left before their deadline, so somebody else is asked first instead.
            if (probe.Second == null && !here)
            {
                if (AskWitness(entity, probe.Requester, null) is { } replacement)
                {
                    probe.Asked = replacement.SmallId;
                    probe.AskedName = replacement.DisplayName;
                    _ghosts.Requeue(probe);
                }
                else
                {
                    LogPossibleGhost(entity, $"{probe.AskedName} left before answering and nobody else who saw it spawned could be asked");
                }

                continue;
            }

            // The first was silent, or the second left before their deadline.
            if (probe.Second == null || !here)
            {
                if (AskWitness(entity, probe.Requester, probe.Asked) is { } next)
                {
                    probe.Second = next.SmallId;
                    probe.SecondName = next.DisplayName;
                    _ghosts.Requeue(probe);
                }
                else
                {
                    LogPossibleGhost(entity, $"{probe.AskedName} did not answer for it and nobody else who saw it spawned could be asked");
                }

                continue;
            }

            // Written before the despawn, whose hooks can kick somebody.
            string flags = (entity.PluginSpawned ? ", plugin spawned" : "") + (entity.Inherited ? ", inherited" : "");
            string line = $"Ghost removed: entity {entity.Id} ('{entity.ShortName}', {entity.Barcode}), spawned by " +
                          $"{(entity.PluginSpawned ? "a plugin" : entity.SpawnedBy)} at {entity.SpawnedAt:HH:mm:ss} UTC, " +
                          $"owned by {probe.OwnerName}, last update {(Clock() - entity.LastUpdate).TotalSeconds:0} s ago " +
                          $"at ({entity.X:0.0}, {entity.Y:0.0}, {entity.Z:0.0}){flags}; " +
                          $"neither {probe.AskedName} nor {probe.SecondName} had it";

            if (DespawnEntity(entity.Id))
            {
                Log("WARN", line);
            }
        }
    }

    // ---- vehicle seats ----

    /// <summary>
    /// Who sits in which vehicle seat. Fusion sends a seat once, when the rider
    /// sits, so this is the only record a player who arrives later can be given.
    /// </summary>
    private readonly SeatBook _seats = new();

    /// <summary>Around each seat change and its occupancy sync, since Kick can run Depart off the message loop.</summary>
    private readonly object _seatLock = new();

    /// <summary>Everything somebody has sat in, so a leaver's car is never taken with them. Under the seat lock.</summary>
    private readonly HashSet<ushort> _everSeated = new();

    /// <summary>Who a plugin has just refused a seat, so their game asking again is dropped quietly.</summary>
    private readonly SeatRefusals _seatRefusals;

    /// <summary>Who is sitting in a vehicle, by small id, first to sit first.</summary>
    public IReadOnlyList<byte> RidersOf(ushort entityId)
        => _seats.RidersOf(entityId).Select(s => s.Rider).ToList();

    /// <summary>
    /// Hands a vehicle to one of its riders when its owner culls it from outside. He has
    /// stopped simulating it, and a van full of players would freeze where it stood.
    /// </summary>
    /// <returns>False when nobody else is sitting in it, so the cull is recorded as usual.</returns>
    private bool PassCulledVehicleToARider(ushort entityId, ConnectedPlayer owner)
    {
        var riders = DriverFirstRidersOf(entityId);

        if (riders.Count == 0 || riders.Contains(owner.SmallId))
        {
            return false;
        }

        byte heir = riders[0];

        Entities.SetOwner(entityId, heir);
        _ownershipHold.Note(entityId);
        AnnounceOwner(entityId, heir);

        Log("INFO", $"Entity {entityId} now owned by {Players.Get(heir)?.DisplayName ?? "nobody"} (player {heir}), " +
                    $"who rides in it, because {owner.DisplayName} culled it from outside", console: false);

        return true;
    }

    /// <summary>The same riders with the driver first, so a vehicle its owner left goes to whoever can drive it.</summary>
    private IReadOnlyList<byte> DriverFirstRidersOf(ushort entityId)
        => _seats.RidersOf(entityId)
            .OrderBy(s => s.Index == Config.DriverSeatIndex ? 0 : 1)
            .Select(s => s.Rider)
            .ToList();

    /// <summary>Stands a seated player up for everybody, for a plugin. False when they are not here or not seated.</summary>
    public bool UnseatForPlugin(ulong platformId)
    {
        if (Players.GetByPlatformId(platformId) is not { } rider
            || _seats.SeatOf(rider.SmallId) is not { } seat
            || !SeatEgress(rider.SmallId))
        {
            return false;
        }

        StandUp(rider, seat.EntityId, seat.Index);

        Broadcast(FusionProtocol.BuildSeat(rider.SmallId, seat.EntityId, seat.Index, ingress: false),
            reliable: true, except: rider.SmallId);

        Log("INFO", $"A plugin stood {rider.DisplayName} up from seat {seat.Index} of entity {seat.EntityId}",
            console: false);

        return true;
    }

    /// <summary>The seat a player sits in, for a plugin, or null.</summary>
    public FusionDedicated.Plugins.PluginSeat? SeatOfPlayer(ulong platformId)
        => Players.GetByPlatformId(platformId) is { } player && _seats.SeatOf(player.SmallId) is { } seat
            ? new FusionDedicated.Plugins.PluginSeat(seat.EntityId, seat.Index)
            : null;

    /// <summary>
    /// Keeps the seat book in step with PlayerRepSeat, then passes the message on
    /// as before. A plugin may refuse a live ingress, which stands the rider up instead.
    ///
    /// Only a live seat is kept. One sent ToTarget is Fusion's catch-up reply,
    /// stamped with whoever answered rather than the rider. A seat in an entity
    /// the server does not know is passed on but not kept, since nothing would
    /// ever clear it.
    /// </summary>
    private void HandleSeat(ConnectedPlayer sender, byte[] message)
    {
        if (FusionProtocol.TryReadSeat(message) is { } seat)
        {
            var vehicle = Entities.Get(seat.SeatId);
            bool known = vehicle != null;

            // A catch-up reply names whoever answered rather than the rider, so only live seats are asked about.
            // An egress is asked about only when there is a recorded seat to leave.
            if (WorldCatchup.IsLiveSeat(seat.RelayType)
                && (seat.Ingress || _seats.SeatOf(sender.SmallId) != null))
            {
                // Fusion registers the seat again while the rider stands in its trigger, so a
                // refusal and the egress answering it ran about three times a second. They are
                // stood up once and then left alone, seated in their own game until they move.
                if (seat.Ingress && _seatRefusals.Cooling(sender.SmallId, seat.SeatId, seat.Index))
                {
                    return;
                }

                var seatVerdict = Plugins?.Seat.Raise(new Plugins.SeatEvent(
                    sender.PlatformId, sender.SmallId, sender.DisplayName, sender.Permission,
                    seat.SeatId, vehicle?.Barcode ?? "", seat.Index, seat.Ingress));

                if (seat.Ingress && seatVerdict is { Allowed: false })
                {
                    int suppressed = _seatRefusals.Note(sender.SmallId, seat.SeatId, seat.Index);

                    // Sitting down means leaving any seat on record, so the others are told of that too.
                    if (_seats.SeatOf(sender.SmallId) is { } left && SeatEgress(sender.SmallId))
                    {
                        Broadcast(FusionProtocol.BuildSeat(sender.SmallId, left.EntityId, left.Index, ingress: false),
                            reliable: true, except: sender.SmallId);
                    }

                    StandUp(sender, seat.SeatId, seat.Index);

                    Log("INFO", $"A plugin refused {sender.DisplayName} seat {seat.Index} of entity " +
                                $"{seat.SeatId}: {seatVerdict.Reason}" +
                                (suppressed > 0 ? $" ({suppressed} more attempts suppressed before this)" : ""),
                        console: false);
                    return;
                }
            }

            if (!seat.Ingress)
            {
                SeatEgress(sender.SmallId);
            }
            else if (WorldCatchup.KeepSeat(seat.RelayType, seat.Ingress, known))
            {
                SeatIngress(sender.SmallId, seat.SeatId, seat.Index, DateTime.UtcNow);
            }
            else if (WorldCatchup.IsLiveSeat(seat.RelayType))
            {
                // Not kept because the entity is unknown, so the sender must not
                // be left recorded in whatever seat they were in before this one.
                SeatEgress(sender.SmallId);
            }

            Log("INFO", $"{sender.DisplayName} " +
                        $"{(!seat.Ingress ? "got out of" : seat.RelayType == 4 ? "sent a catch-up reply for" : "sat in")} " +
                        $"seat {seat.Index} " +
                        $"of entity {seat.SeatId}, {(known ? "known" : "not known")} to the server, " +
                        $"relay type {seat.RelayType}", console: false);

            if (!WorldCatchup.PassSeatMessage(seat.RelayType, seat.Ingress,
                    _seats.IsRecorded(seat.SeatId, seat.Index)))
            {
                return;
            }
        }

        Relay(sender, message);
    }

    /// <summary>
    /// Stands a rider up in their own game with an egress stamped as theirs, then tells them who owns
    /// the vehicle, since sitting down locked it to them.
    /// </summary>
    private void StandUp(ConnectedPlayer rider, ushort entityId, byte index)
    {
        SendTo(rider.Connection, FusionProtocol.BuildSeat(rider.SmallId, entityId, index, ingress: false),
            reliable: true);

        if (Entities.Get(entityId)?.OwnerSmallId is { } owner)
        {
            SendTo(rider.Connection, FusionProtocol.BuildOwnershipResponse(owner, entityId), reliable: true);
        }
    }

    /// <summary>
    /// Sends a client a prop's variables once it has the prop. The replay after
    /// loading lands before a kept prop is spawned, so those values were dropped.
    /// </summary>
    /// <param name="paced">Through the catch-up outbox. A reply to the player's own request is not.</param>
    private void ReplayVariables(ConnectedPlayer requester, ushort entityId, bool paced = false)
    {
        if (paced)
        {
            List<(byte Tag, byte[] Path)> queued;

            lock (_cacheLock)
            {
                queued = _rpcVariables.EntityPaths(entityId);
            }

            foreach (var (tag, path) in queued)
            {
                SendRpcVariable(requester, tag, path);
            }

            return;
        }

        List<(byte Tag, byte From, byte[] Body)> variables;

        lock (_cacheLock)
        {
            variables = _rpcVariables.ForEntity(entityId);
        }

        foreach (var (tag, from, body) in variables)
        {
            SendRpcVariable(requester, tag, from, body);
        }

        if (variables.Count > 0)
        {
            Log("INFO", $"Replayed {variables.Count} variable(s) on entity {entityId} to {requester.DisplayName}",
                console: false);
        }
    }

    /// <summary>
    /// Tells a client who is sitting in a vehicle it has just asked about.
    ///
    /// Fusion's own answer seats whoever answered instead of the rider, so a
    /// player who arrived after the riders saw them on the hood. Each seat goes
    /// out as its rider would have sent it.
    /// </summary>
    private void ReplaySeats(ConnectedPlayer requester, ushort entityId)
    {
        var seats = WorldCatchup.SeatsToReplay(_seats.RidersOf(entityId), entityId, requester.SmallId,
            id => Players.Get(id) != null);

        foreach (var seat in seats)
        {
            SendTo(requester.Connection, FusionProtocol.BuildSeat(seat.Rider, entityId, seat.Index, true),
                reliable: true);
        }

        if (seats.Count > 0)
        {
            Log("INFO", $"Replayed {seats.Count} seat(s) in entity {entityId} to {requester.DisplayName}",
                console: false);
        }
    }

    /// <summary>
    /// Tells a client what is held in whatever it has just built: an entity, or a
    /// player's rig, whose id is below the first entity id.
    ///
    /// Fusion asks the holder for this and the answer does not always arrive, so the
    /// item sat where it was and followed nobody. Queued rather than sent, so it lands
    /// behind whatever put the entity and the rig in front of them.
    /// </summary>
    private void ReplayGrabs(ConnectedPlayer requester, ushort id)
    {
        bool Present(byte smallId) => Players.Get(smallId) != null;

        var grabs = id < EntityRegistry.FirstEntityId
            ? WorldCatchup.HandsToReplay(_grabs.All(), (byte)id, requester.SmallId, Present)
            : WorldCatchup.GrabsToReplay(_grabs.All(), id, requester.SmallId, Present);

        foreach (var grab in grabs)
        {
            // Read at send time, not at queue time: the book is emptied by a release, a
            // despawn and a departure, and a regrab replaces the bytes with the new grip.
            _catchup.Enqueue(requester, () => _grabs.Message(grab.Player, grab.Hand, grab.EntityId), reliable: true);
        }

        if (grabs.Count > 0)
        {
            string of = id < EntityRegistry.FirstEntityId ? "player" : "entity";

            Log("INFO", $"Replayed {grabs.Count} grab(s) on {of} {id} to {requester.DisplayName}", console: false);
        }
    }

    // ---- relaying ----

    /// <summary>Server-addressed tags already reported, so each is said once.</summary>
    private readonly HashSet<byte> _unhandledTags = new();

    /// <summary>
    /// Messages only a host may send. A client sending one is ignored.
    ///
    /// Fusion refuses these on the receiving side: a handler marked ClientsOnly
    /// throws when it sees a message the receiver handled as the server, and the
    /// throw is swallowed. So on a real lobby a client forging one of these
    /// achieves nothing.
    ///
    /// A relay forwards on the route byte alone, which handed every one of them
    /// straight through. That is not a small hole. SpawnResponse alone puts any
    /// barcode in front of every player without passing the blocklist, the tool
    /// gate, the rank check, the rate limiter, the entity cap or any plugin;
    /// Disconnect names a player and their game leaves; SceneLoad moves the whole
    /// server; EntityOwnershipResponse takes an object out of somebody's hands.
    /// Every gate this server has was reachable around.
    /// </summary>
    private static readonly HashSet<byte> HostOnlyTags = new()
    {
        2,    // ConnectionResponse, invents players
        3,    // Disconnect, removes them
        12,   // SceneLoad, moves everybody
        14,   // EntityUnqueueResponse, corrupts another client's queue
        16,   // EntityOwnershipResponse, takes an object from its holder
        21,   // SpawnResponse, spawns anything past every gate
        23,   // DespawnResponse, removes anything
        45,   // ServerSettings, rewrites the rules on every client
        60,   // PlayerMetadataResponse, writes anybody's metadata
        69,   // PlayerRepTeleport, moves a player
        201,  // DynamicsAssignment
        202,  // GamemodeMetadataSet
        203,  // GamemodeMetadataRemove
    };

    /// <returns>False when a message for one player was not sent to them.</returns>
    private bool Relay(ConnectedPlayer sender, byte[] message)
    {
        if (HostOnlyTags.Contains(message[0]))
        {
            if (_forgedTags.Add(message[0]))
            {
                Log("WARN", $"{sender.DisplayName} sent tag {message[0]} " +
                            $"({NameOfTag(message[0])}), which only a server may send. " +
                            "Ignored. A stock client does not do this.");
            }

            return true;
        }

        var (relayType, channel, target) = ServerProtocol.ReadRoute(message);

        bool reliable = channel != 1;
        var stamped = ServerProtocol.StampSender(message, sender.SmallId);

        switch (relayType)
        {
            case 0: // None, meant for the server alone
            case 1: // ToServer
                // Nothing forwards a message addressed to the server, so anything
                // reaching here is a request nobody implemented, and it fails in
                // silence. Teleporting was lost this way for months. Once per tag,
                // because a client that keeps asking would fill the log.
                if (_unhandledTags.Add(message[0]))
                {
                    Log("WARN", $"Message tag {message[0]} ({NameOfTag(message[0])}) is " +
                                "addressed to the server and nothing here answers it, so it " +
                                "was dropped");
                }

                return true;

            case 2: // ToClients, everyone, sender included
                Broadcast(stamped, reliable);
                return true;

            case 3: // ToOtherClients
                Broadcast(stamped, reliable, except: sender.SmallId);
                return true;

            case 4: // ToTarget
                return target.HasValue && Players.Get(target.Value) is { } recipient
                       && SendTo(recipient.Connection, stamped, reliable);

            case 5: // ToTargets, the listed players only
                foreach (byte listedId in ServerProtocol.ReadTargets(message))
                {
                    if (Players.Get(listedId) is { } listed)
                    {
                        SendTo(listed.Connection, stamped, reliable);
                    }
                }

                return true;

            default:
                Broadcast(stamped, reliable, except: sender.SmallId);
                return true;
        }
    }

    /// <summary>
    /// What a native tag is called, for the one log line that says something was
    /// dropped. Every message a client addresses to the server is named here, so
    /// that line points at the gap instead of leaving somebody to find a number
    /// in the decompiled game.
    /// </summary>
    private static string NameOfTag(byte tag) => tag switch
    {
        1 => "ConnectionRequest",
        3 => "Disconnect",
        13 => "EntityUnqueueRequest",
        15 => "EntityOwnershipRequest",
        20 => "SpawnRequest",
        22 => "DespawnRequest",
        59 => "PlayerMetadataRequest",
        2 => "ConnectionResponse",
        12 => "SceneLoad",
        14 => "EntityUnqueueResponse",
        16 => "EntityOwnershipResponse",
        18 => "NetworkPropCreate",
        21 => "SpawnResponse",
        23 => "DespawnResponse",
        45 => "ServerSettings",
        60 => "PlayerMetadataResponse",
        62 => "LevelRequest, which only the panel may do here",
        69 => "PlayerRepTeleport",
        201 => "DynamicsAssignment",
        202 => "GamemodeMetadataSet",
        203 => "GamemodeMetadataRemove",
        209 => "RPCEvent addressed to the server, which needs a game to run it",
        68 => "PermissionCommandRequest",
        _ => "unknown",
    };

    public void Broadcast(byte[] message, bool reliable, byte? except = null)
    {
        foreach (var player in Players.Players)
        {
            if ((except.HasValue && player.SmallId == except.Value) || SkipsWhileLoading(player, message, reliable))
            {
                continue;
            }

            if (SendTo(player.Connection, message, reliable))
            {
                player.BytesOut += message.Length;
            }
        }
    }

    public bool SendTo(HSteamNetConnection connection, byte[] message, bool reliable)
    {
        uint handle = connection.m_HSteamNetConnection;
        _outbound.Note(handle, message, Clock());

        // Every voice proxy toggle a client is sent passes here, whoever wrote it.
        _voiceProxies.Note(message);

        // Poses are a large share of the outbound and they heal themselves, so a player whose send
        // buffer is filling up gets none of them until it drains and the reliable traffic gets through.
        if (!reliable && IsPose(message) && _congested.Contains(handle))
        {
            PosesShed++;
            PosesShedBytes += message.Length;
            _shedSinceSummary++;
            _shedBytesSinceSummary += message.Length;
            return false;
        }

        if (reliable)
        {
            int waiting = _retry.Waiting(handle);

            // Behind whatever is already held for them, so reliable messages keep their order.
            // A lane still holding something wins even if the queue has just been turned off,
            // so nothing can overtake it while it drains.
            if (waiting > 0)
            {
                HoldForRetry(connection, message, Math.Max(Config.SendRetryQueue, waiting));
                return false;
            }
        }

        bool sent = _transport.Send(connection, message, reliable);

        if (sent)
        {
            PacketsOut++;
            BytesOut += message.Length;
            _sentByTag[message[0]] += message.Length;
            return true;
        }

        NoteRefusal(connection);

        if (reliable && Config.SendRetryQueue > 0)
        {
            HoldForRetry(connection, message, Config.SendRetryQueue);
        }

        return false;
    }

    /// <summary>
    /// A moving prop's pose to a game that says it is loading. Fusion skips it while loading and
    /// has no props built before the level is, so it is only bandwidth the catch-up needs.
    /// </summary>
    private static bool SkipsWhileLoading(ConnectedPlayer player, byte[] message, bool reliable)
        => player.Loading && !reliable && message[0] == FusionProtocol.TagEntityPoseUpdate;

    private static bool IsPose(byte[] message)
        => message.Length > 0
           && message[0] is FusionProtocol.TagPlayerPoseUpdate or FusionProtocol.TagEntityPoseUpdate;

    private readonly SendRetry _retry = new();

    /// <summary>Closes a connection and forgets whatever is still held for it.</summary>
    private void CloseConnection(HSteamNetConnection connection, string reason)
    {
        _retry.Forget(connection.m_HSteamNetConnection);
        _transport.Close(connection, reason);
    }

    private void HoldForRetry(HSteamNetConnection connection, byte[] message, int limit)
    {
        var (dropped, firstOverflow) = _retry.Queue(connection.m_HSteamNetConnection, message, limit);

        RetriesDropped += dropped;
        _droppedSinceSummary += dropped;

        if (!firstOverflow)
        {
            return;
        }

        string name = Players.GetByConnection(connection)?.DisplayName
                      ?? $"conn {connection.m_HSteamNetConnection}";

        Log("WARN", $"{name} is {limit} messages behind on the send queue, " +
                    "so the oldest are being dropped", console: false);
    }

    /// <summary>Sends again what each connection was holding, as far as its buffer now allows.</summary>
    private void RetrySends()
    {
        _retry.Drain((handle, message) =>
        {
            var connection = new HSteamNetConnection(handle);

            if (!_transport.Send(connection, message, reliable: true))
            {
                // Counted apart from a first refusal: the drain runs every pass, so one stuck
                // connection would otherwise add sixty a second to the number the log reports.
                RetriesRefused++;
                _retryRefusalsSinceSummary++;
                return false;
            }

            PacketsOut++;
            BytesOut += message.Length;
            _sentByTag[message[0]] += message.Length;
            SendsRetried++;
            _retriedSinceSummary++;

            if (Players.GetByConnection(connection) is { } player)
            {
                player.BytesOut += message.Length;
            }

            return true;
        });
    }

    private HashSet<uint> _congested = new();
    private readonly Dictionary<byte, DateTime> _congestionLog = new();
    private DateTime _lastPressureRead = DateTime.MinValue;

    /// <summary>
    /// Reads each player's send buffer, so sending a message only has a set to check. Ten times a
    /// second, which is finer than the half second of queue the limit stands for.
    /// </summary>
    private void MeasureSendPressure()
    {
        var now = Clock();

        if (now - _lastPressureRead < TimeSpan.FromMilliseconds(100))
        {
            return;
        }

        _lastPressureRead = now;

        if (Config.CongestedPendingBytes <= 0)
        {
            // Replaced rather than emptied, because a send on another thread reads it.
            _congested = new HashSet<uint>();
            return;
        }

        var congested = new HashSet<uint>();

        foreach (var player in Players.Players)
        {
            if (_transport.Health(player.Connection) is not { } health
                || health.PendingBytes < Config.CongestedPendingBytes)
            {
                continue;
            }

            congested.Add(player.Connection.m_HSteamNetConnection);

            // Named at most once a minute each, since a connection hovering on the limit crosses
            // it many times a second and the aggregate line alone never says who it was.
            if (_congestionLog.TryGetValue(player.SmallId, out var told) && now - told < TimeSpan.FromMinutes(1))
            {
                continue;
            }

            _congestionLog[player.SmallId] = now;

            Log("INFO", $"{player.DisplayName} has {health.PendingBytes / 1000f:0.0} KB unsent, " +
                        "so their poses are held back until it drains", console: false);
        }

        _congested = congested;
    }

    private void NoteRefusal(HSteamNetConnection connection)
    {
        SendsRefused++;
        _refusedSinceSummary++;
        _lastRefusal = _transport.LastSendFailure ?? "unknown";
        _lastRefusedTo = Players.GetByConnection(connection)?.DisplayName
                         ?? $"conn {connection.m_HSteamNetConnection}";
    }

    private int _refusedSinceSummary;
    private int _retriedSinceSummary;
    private int _retryRefusalsSinceSummary;
    private int _droppedSinceSummary;
    private int _shedSinceSummary;
    private long _shedBytesSinceSummary;
    private string _lastRefusal = "";
    private string _lastRefusedTo = "";
    private DateTime _lastRefusalSummary = DateTime.MinValue;

    /// <summary>At most once a minute, since a player dropping off can refuse hundreds of sends in a second.</summary>
    private void SummariseRefusedSends()
    {
        var now = Clock();

        if (now - _lastRefusalSummary < TimeSpan.FromMinutes(1))
        {
            return;
        }

        if (_refusedSinceSummary == 0 && _retriedSinceSummary == 0 && _retryRefusalsSinceSummary == 0
            && _droppedSinceSummary == 0 && _shedSinceSummary == 0)
        {
            return;
        }

        if (_refusedSinceSummary > 0)
        {
            Log("WARN", $"{_refusedSinceSummary} sends refused by Steam in the last minute, " +
                        $"last: {_lastRefusal} to {_lastRefusedTo}");
        }

        if (_retriedSinceSummary > 0 || _retryRefusalsSinceSummary > 0 || _droppedSinceSummary > 0
            || _shedSinceSummary > 0)
        {
            Log("INFO", $"Send pressure in the last minute: {_retriedSinceSummary} reliable message(s) " +
                        $"sent again, {_retryRefusalsSinceSummary} retry attempt(s) refused, " +
                        $"{_droppedSinceSummary} dropped from full queues, " +
                        $"{_shedSinceSummary} pose(s) held back ({_shedBytesSinceSummary / 1000f:0.0} KB)",
                console: false);
        }

        _refusedSinceSummary = 0;
        _retriedSinceSummary = 0;
        _retryRefusalsSinceSummary = 0;
        _droppedSinceSummary = 0;
        _shedSinceSummary = 0;
        _shedBytesSinceSummary = 0;
        _lastRefusalSummary = now;
    }

    private DateTime _lastHealthLog = DateTime.MinValue;

    /// <summary>
    /// Hands a kept prop nobody holds or rides back to nobody, so no game simulates it.
    /// The ownership change stops every game's freeze timer, so a bodiless pose from
    /// player 0, its owner now, starts it again. A prop still moving waits, or every
    /// game would freeze it in mid air.
    /// </summary>
    private void ReturnKeptProps(DateTime now)
    {
        var rest = TimeSpan.FromSeconds(2);
        var inUse = EntitiesInUse();
        var taken = Entities.Entities
            .Where(e => e.Persistent && e.OwnerSmallId != null && !e.Occupied && !inUse.Contains(e.Id)
                        && now - e.LastUpdate >= rest
                        && (e.LetGoAt == null || now - e.LetGoAt >= rest))
            .ToList();

        foreach (var entity in taken)
        {
            Entities.SetOwner(entity.Id, null);
            AnnounceOwner(entity.Id, PlayerRegistry.ServerSmallId);
            Broadcast(FusionProtocol.BuildEntityWakePose(PlayerRegistry.ServerSmallId, entity.Id), reliable: true);
        }

        if (taken.Count > 0)
        {
            Log("INFO", $"Kept props returned to nobody: {taken.Count}", console: false);
        }
    }

    /// <summary>
    /// Once a minute, what Steam measures of each player's connection, so a player who lags can be told
    /// apart from one whose game is slow. Only a bad connection reaches the console.
    /// </summary>
    private void LogConnectionHealth()
    {
        var now = Clock();

        if (now - _lastHealthLog < TimeSpan.FromMinutes(1))
        {
            return;
        }

        _lastHealthLog = now;

        var kept = Entities.Entities.Where(e => e.Persistent).ToList();

        if (kept.Count > 0)
        {
            Log("INFO", $"Kept props with an owner: {kept.Count(e => e.OwnerSmallId != null)} of {kept.Count}",
                console: false);
        }

        foreach (var player in Players.Players)
        {
            if (_transport.Health(player.Connection) is { } health)
            {
                Log(health.IsPoor ? "WARN" : "INFO", health.Describe(player.DisplayName), console: health.IsPoor);
            }
        }

        var top = Enumerable.Range(0, 256).Where(t => _sentByTag[t] > 0)
            .OrderByDescending(t => _sentByTag[t]).Take(6)
            .Select(t => _sentByTag[t] >= 10_000 ? $"{t} {_sentByTag[t] / 1000} KB" : $"{t} {_sentByTag[t]} B").ToList();

        if (top.Count > 0)
        {
            Log("INFO", $"Sent by tag in the last minute: {string.Join(", ", top)}", console: false);
        }

        Array.Clear(_sentByTag);

        var talkers = _voiceBySender.Where(v => v.Value >= 10_000).OrderByDescending(v => v.Value).Take(5)
            .Select(v => $"{v.Key} {v.Value / 1000} KB").ToList();

        if (talkers.Count > 0)
        {
            Log("INFO", $"Voice by sender in the last minute, before the gate: {string.Join(", ", talkers)}", console: false);
        }

        _voiceBySender.Clear();

        if (_voiceGate.TakeTally() is { Packets: > 0 } gate)
        {
            var bands = VoiceGate.Bands.Select((edge, i) => $"<{edge:0.###} {gate.Loudness[i]}")
                .Append($"louder {gate.Loudness[^1]}");

            Log("INFO", $"Voice gate ({(Config.VoiceGateMeasureOnly ? "measuring" : "on")}): {gate.Packets} packet(s), " +
                        $"{gate.Bytes / 1000} KB; no speech in {gate.Gated} ({gate.GatedBytes / 1000} KB); " +
                        $"hiss squelch {gate.SquelchSavedBytes / 1000} KB; loudest sample {string.Join(", ", bands)}",
                console: false);
        }

        if (_magazinesCulled + _gadgetsCulled + _shellsUsedUp > 0)
        {
            Log("INFO", $"Culled in the last minute: {_magazinesCulled} magazine(s), {_gadgetsCulled} gadget(s), " +
                        $"{_shellsUsedUp} used shell(s)", console: false);
        }

        _magazinesCulled = 0;
        _gadgetsCulled = 0;
        _shellsUsedUp = 0;

        if (_catchupClaimsDropped > 0)
        {
            Log("INFO", $"Dropped {_catchupClaimsDropped} catch-up magazine claim(s) in the last minute", console: false);
        }

        _catchupClaimsDropped = 0;
    }

    private int _magazinesCulled;
    private int _gadgetsCulled;
    private int _shellsUsedUp;
    private int _catchupClaimsDropped;

    /// <summary>Bytes sent per message tag since the last health line, to show where the bandwidth goes.</summary>
    private readonly long[] _sentByTag = new long[256];

    public void Kick(byte smallId, string reason)
    {
        var player = Players.Get(smallId);

        if (player == null || player.Kicked)
        {
            return;
        }

        player.Kicked = true;

        Log("WARN", $"Kicked {player.DisplayName}: {reason}");

        var connection = player.Connection;

        // Them first, so they are told why before the socket goes. Whatever was held for them is
        // dropped first, so the reason goes straight to Steam rather than behind a backlog that
        // Depart is about to throw away anyway.
        _retry.Forget(connection.m_HSteamNetConnection);
        SendTo(connection, ServerProtocol.WriteDisconnect(player.PlatformId, reason), reliable: true);

        // Then everybody else, here rather than from the disconnect callback,
        // because closing the connection ourselves does not raise one.
        // Kicked, not why. The reason belongs to them and the log.
        if (Players.Remove(connection) is { } gone)
        {
            Depart(gone, reason, announce: "Removed from the server");
        }

        // Their entry is gone, so nothing downstream can recognise them any more.
        // ConnectionRequest is the one message with no sender check, and without
        // this a kicked client could hand in a fresh request inside the window
        // before the socket closes and be let straight back in.
        CloseSoon(connection, reason);
    }

    /// <summary>
    /// Closes a connection a quarter second from now on the main loop, so the disconnect message sent just before gets out first.
    /// Nothing it sends in the meantime is listened to.
    /// </summary>
    private void CloseSoon(HSteamNetConnection connection, string reason)
    {
        lock (_closingLock)
        {
            _closing.Add(connection.m_HSteamNetConnection);
        }

        Defer(TimeSpan.FromMilliseconds(250), () =>
        {
            // Released whatever happens. Steam reuses connection handles, so one
            // left behind here silently refuses whoever lands on it next.
            try
            {
                CloseConnection(connection, reason);
            }
            finally
            {
                lock (_closingLock)
                {
                    _closing.Remove(connection.m_HSteamNetConnection);
                }
            }
        });
    }

    /// <summary>Periodic housekeeping: republish settings and drop dead entities.</summary>
    public void Tick()
    {
        // Settings go only to players whose copy is out of date, such as after an avatar
        // change or a send Steam refused. Fusion's client keeps its copy until it disconnects.
        if (Players.Count > 0)
        {
            PushSettings();
        }

        foreach (var (player, kind, count) in _refusals.Flush(Clock()))
        {
            string name = Players.Get(player)?.DisplayName ?? $"player {player}";
            Log("WARN", $"{name}: {count} more {kind} refusal(s) held back from the log");
        }

        LogDroppedMessages();

        SummariseRefusedSends();

        if (Config.FreezeKeptProps)
        {
            ReturnKeptProps(Clock());
        }

        LogConnectionHealth();

        if (!Config.CullOrphanedEntities)
        {
            return;
        }

        var culled = Entities.CullStaleDetailed(
            TimeSpan.FromSeconds(Config.OrphanTimeoutSeconds),
            TimeSpan.FromSeconds(Config.InheritedTimeoutSeconds),
            TimeSpan.FromSeconds(Math.Max(0, Config.IdleTimeoutSeconds)),
            TimeSpan.FromSeconds(Math.Max(0, Config.AmmoTimeoutSeconds)),
            EntitiesInUse(),
            Config.ShortLivedBarcodes,
            TimeSpan.FromSeconds(Math.Max(0, Config.GadgetTimeoutSeconds)),
            neverCull: Config.NeverCullBarcodes);

        _magazinesCulled += culled.Count(e => Ammunition.IsAmmo(e.Barcode));
        _gadgetsCulled += culled.Count(e => ToolGate.IsGadget(e.Barcode));

        var removed = culled.Select(e => e.Id).ToList();

        if (removed.Count > 0)
        {
            // Forgetting them here is not enough: they stay in every client's world,
            // and their ids go back in the pool. Since ids are only a ushort, a busy
            // server works its way round the range in about a week and would then
            // hand a recycled id to a prop the clients still have, two different
            // objects under one id. So the cull has to be broadcast, not just booked.
            DespawnOnClients(removed);

            Log("INFO", $"Culled {removed.Count} abandoned entities " +
                        $"({Entities.Count} left in world)");

            var now = Clock();

            foreach (var entity in culled)
            {
                bool ownerOnline = entity.OwnerSmallId is { } owner && Players.Get(owner) != null;

                if (AmmoDiagnostics.DescribeCull(entity, ownerOnline, now) is { } line)
                {
                    Log("INFO", line, console: false);
                }
            }
        }

        // Warn before the allocator laps rather than after.
        if (Entities.NextId > ushort.MaxValue - 4096)
        {
            Log("WARN", $"Entity ids near the top of the range ({Entities.NextId}/{ushort.MaxValue}); " +
                        "the allocator will wrap and reuse freed ids");
        }
    }

    // ---- small readers ----

    private static (byte Owner, ushort EntityId)? TryReadOwnership(byte[] message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            reader.ReadByte(); // tag
            byte relayType = reader.ReadByte();
            reader.ReadByte(); // channel

            if (relayType != 0)
            {
                reader.ReadNullableByte();
            }

            reader.ReadInt32(); // payload length

            return (reader.ReadByte(), reader.ReadUInt16());
        }
        catch
        {
            return null;
        }
    }
}
