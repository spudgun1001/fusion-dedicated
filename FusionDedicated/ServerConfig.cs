using System.Text.Json;
using System.Text.Json.Serialization;

namespace FusionDedicated;

public sealed class PermissionEntry
{
    public ulong PlatformId { get; set; }
    public string Username { get; set; } = "";
    public PermissionLevel Level { get; set; } = PermissionLevel.Default;
    public string Note { get; set; } = "";
}

public sealed class LevelEntry
{
    public string Title { get; set; } = "";
    public string Barcode { get; set; } = "";

    /// <summary>-1 for vanilla levels that need no download.</summary>
    public int ModId { get; set; } = -1;

    public int? ModFileId { get; set; }
}

/// <summary>
/// A barcode the server has learned the mod.io origin of. The server owns no mods
/// itself, so this is built up from what players tell it, see FusionServer's mod
/// info brokering.
/// </summary>
public sealed class ModCatalogEntry
{
    public string Barcode { get; set; } = "";
    public int ModId { get; set; } = -1;
    public int? ModFileId { get; set; }
    public DateTime LearnedAt { get; set; } = DateTime.UtcNow;
}

public sealed class BanEntry
{
    public ulong PlatformId { get; set; }
    public string Username { get; set; } = "";
    public string Reason { get; set; } = "Banned from Server";

    /// <summary>For the other admins. The banned player is shown the reason.</summary>
    public string Note { get; set; } = "";

    public DateTime BannedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Accepts the several ways a control panel spells a boolean. Pterodactyl variables
/// are strings, and jq will happily write 1 or "true" into the file.
/// </summary>
public sealed class ForgivingBoolConverter : JsonConverter<bool>
{
    public override bool Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        => reader.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            JsonTokenType.Number => reader.GetInt32() != 0,
            JsonTokenType.String => ParseString(reader.GetString()),
            _ => throw new JsonException($"Cannot read a boolean from {reader.TokenType}."),
        };

    private static bool ParseString(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "true" or "1" or "yes" or "on" => true,
        "false" or "0" or "no" or "off" => false,
        _ => throw new JsonException($"'{raw}' is not a boolean."),
    };

    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options)
        => writer.WriteBooleanValue(value);
}

public sealed class ServerConfig
{
    // ---- identity ----

    /// <summary>Shown in the in-game server browser.</summary>
    public string ServerName { get; set; } = "Dedicated Fusion Server";

    public string Description { get; set; } = "Headless relay, no host required";

    /// <summary>0 public, 1 private, 2 friends only, 3 locked.</summary>
    public int Privacy { get; set; } = 0;

    public int MaxPlayers { get; set; } = 10;

    public string ServerCode { get; set; } = "";

    /// <summary>
    /// Seconds between searches for our own lobby the way Fusion's browser searches.
    /// Zero turns the check off.
    /// </summary>
    public int LobbyVisibilityCheckSeconds { get; set; } = 300;

    /// <summary>
    /// Clients refuse to join across a major/minor mismatch, so this has to track
    /// whatever Fusion build the players are on.
    /// </summary>
    public int VersionMajor { get; set; } = 1;

    public int VersionMinor { get; set; } = 14;
    public int VersionPatch { get; set; } = 2;

    // ---- world ----

    /// <summary>The level joiners are told to load.</summary>
    public string LevelBarcode { get; set; } = "fa534c5a868247138f50c62e424c4144.Level.VoidG114";

    public string LevelTitle { get; set; } = "15 - Void G114";

    public string LoadingScreenBarcode { get; set; } = "";

    /// <summary>
    /// mod.io id of the level's mod, or -1 for a vanilla level. Two things read it:
    /// the server browser downloads that mod's thumbnail and shows it as the server's
    /// picture, and a client missing the level asks the host for this id so it can
    /// download the map itself.
    /// </summary>
    public int LevelModId { get; set; } = -1;

    /// <summary>Specific modfile id. Null lets the client take the newest build.</summary>
    public int? LevelModFileId { get; set; }

    /// <summary>
    /// Platform string the mod files were built for. A client whose platform differs
    /// ignores the file id and resolves the newest build for its own platform instead.
    /// </summary>
    public string ModPlatform { get; set; } = "windows";

    /// <summary>Levels offered in the panel's map picker.</summary>
    public List<LevelEntry> Levels { get; set; } = new();

    /// <summary>
    /// Barcodes whose mod.io origin the server has learned from players. Persisted, so
    /// once anyone has brought a mod into the server it can be handed to newcomers
    /// even after the original owner leaves.
    /// </summary>
    public List<ModCatalogEntry> ModCatalog { get; set; } = new();

    // ---- gameplay (pushed to clients as LobbyInfo) ----

    public bool NameTags { get; set; } = true;
    public bool VoiceChat { get; set; } = true;
    public bool PlayerConstraining { get; set; }
    public bool Mortality { get; set; } = true;
    public bool FriendlyFire { get; set; }
    public bool Knockout { get; set; }
    public int KnockoutLength { get; set; } = 10;
    public float MaxAvatarHeight { get; set; } = 20f;

    /// <summary>TimeScaleMode: 0 disabled, 1 low gravity, 2 host only, 3 everyone, 4 client side.</summary>
    public int SlowMoMode { get; set; } = 1;

    public int TimeBetweenGamemodeRounds { get; set; } = 30;

    // ---- permission gates ----
    // Each names the minimum level a player needs to use that feature. Clients gate
    // their own UI on these, and the server re-checks anything it can enforce.

    public PermissionLevel DevTools { get; set; } = PermissionLevel.Default;
    public PermissionLevel Constrainer { get; set; } = PermissionLevel.Default;
    public PermissionLevel Nimbus { get; set; } = PermissionLevel.Default;

    /// <summary>The minimum rank to spawn anything, whatever spawned it.</summary>
    public PermissionLevel Spawning { get; set; } = PermissionLevel.Default;

    /// <summary>
    /// Words or whole barcodes that ignore <see cref="Spawning"/>. A gun asking for
    /// a magazine spawns it the same way a menu would, so without these, raising the
    /// spawn rank would stop people reloading. Base game barcodes carry no readable
    /// name, so those have to be named in full.
    /// </summary>
    /// <summary>
    /// Deliberately conservative. Every word here lets anyone spawn anything
    /// carrying it, so "mag" is not on the list: it would exempt a magnum as
    /// readily as a magazine. Mods that name a magazine something else have to be
    /// named in full, or exempted by their spawn source instead.
    /// </summary>
    public static readonly string[] DefaultSpawningExempt =
        { "magazine", "ammo", "cartridge", "speedloader", "clip" };

    public List<string> SpawningExempt { get; set; } = new(DefaultSpawningExempt);

    /// <summary>
    /// Spawn sources that ignore <see cref="Spawning"/>. A spawn menu reports 2, and
    /// a capture of an ordinary client spawn reported 1, so listing the sources the
    /// game uses for itself holds back menus without stopping normal play. Empty
    /// means the rank covers every spawn whatever asked for it.
    /// </summary>
    public List<int> SpawningExemptSources { get; set; } = new();

    /// <summary>
    /// Let grenades and other explosives go off. A detonation spawns an explosion, which the built-in
    /// "explosion" keyword and the spawn rank otherwise refuse. Nukes stay refused either way.
    /// </summary>
    public bool AllowExplosions { get; set; }

    /// <summary>
    /// Words in a barcode that the game itself may spawn in a burst, past the per-second cap and the
    /// spam guard. An ammo can spawns its contents all at once. The same barcode from a menu is still capped.
    /// </summary>
    public List<string> SpawnGuardExempt { get; set; } = new() { "AmmoContents" };

    /// <summary>Explosions one player may set off in a minute while they are allowed. Zero means no limit.</summary>
    public int ExplosionsPerMinute { get; set; } = 20;
    public PermissionLevel CustomAvatars { get; set; } = PermissionLevel.Default;
    public PermissionLevel Kicking { get; set; } = PermissionLevel.Operator;
    public PermissionLevel Banning { get; set; } = PermissionLevel.Operator;
    public PermissionLevel Teleportation { get; set; } = PermissionLevel.Operator;

    /// <summary>
    /// Per-player levels, remembered across sessions by SteamID. A player not listed
    /// here joins as <see cref="PermissionLevel.Default"/>.
    /// </summary>
    public List<PermissionEntry> Permissions { get; set; } = new();

    public List<BanEntry> Bans { get; set; } = new();

    /// <summary>
    /// Older config files stored bans as a bare id list. Kept so an existing
    /// server.json still loads; migrated into <see cref="Bans"/> on read.
    /// </summary>
    public List<ulong> BannedPlatformIds { get; set; } = new();

    // ---- limits ----

    /// <summary>Cap on tracked entities, to stop a spawn flood exhausting memory.</summary>
    public int MaxEntities { get; set; } = 2000;

    /// <summary>
    /// A dedicated server simulates nothing, so entities whose owner left have no one
    /// applying gravity to them, they hang in place. Culling keeps the world tidy.
    /// </summary>
    /// <summary>Records every hit landed, for the panel's combat log.</summary>
    public bool LogCombat { get; set; } = true;

    /// <summary>
    /// Whether plugins in plugins/ are loaded. Off unless asked for, because a
    /// plugin is arbitrary code running inside the server.
    /// </summary>
    public bool PluginsEnabled { get; set; }

    /// <summary>
    /// Lets the egg's Plugins switch decide, since nothing else in the panel does.
    /// Only PLUGINS_ENABLED is read this way: every other setting is edited in the
    /// web panel and lives in server.json, and an environment variable quietly
    /// putting one back on every restart would be a trap.
    /// </summary>
    /// <returns>The value it was set to, or null when the variable is not set.</returns>
    public bool? ApplyPluginEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        PluginsEnabled = value.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

        return PluginsEnabled;
    }

    /// <summary>
    /// Records module messages nothing handled, so a plugin can be written to host
    /// a client mod. Off unless asked for: payloads may carry player content.
    /// </summary>
    public bool ModuleInspection { get; set; }

    /// <summary>
    /// Logs one line per level RPC message (tags 209-214) received: sender, tag,
    /// length, the first bytes and what happened to it. Off unless asked for, since
    /// it is for chasing why a plugin never saw an RPC rather than everyday use.
    /// Capped at 30 lines a second so it cannot flood the log.
    /// </summary>
    public bool LogRpc { get; set; }

    public bool CullOrphanedEntities { get; set; } = true;

    public int OrphanTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// How long an inherited prop may sit untouched before it is removed.
    ///
    /// When a player leaves, their props are handed to whoever is still here so they
    /// keep being simulated instead of freezing mid-air. The side effect is that they
    /// stop being ownerless, so orphan culling never sees them again and the world
    /// only ever grows. Left alone it reaches the entity cap and every spawn after
    /// that is refused. Anything a player is actually using keeps sending pose
    /// updates, so only genuinely abandoned props age out.
    /// </summary>
    public int InheritedTimeoutSeconds { get; set; } = 900;

    /// <summary>
    /// Seconds before a prop whose owner is still connected is removed, counted from
    /// the last time it moved. Zero leaves them alone, which is how it behaved before.
    /// Dropped magazines are the reason this exists; a build that nobody touches is
    /// the reason it is off unless asked for.
    /// </summary>
    public int IdleTimeoutSeconds { get; set; } = 0;

    /// <summary>
    /// Seconds before a dropped magazine is removed, counted from the last time it
    /// moved. Zero leaves ammunition to the idle timeout above.
    ///
    /// Separate from that timeout because the two want opposite numbers. Spent
    /// magazines are the single biggest source of props on a busy server and
    /// nobody misses one, while a build somebody spent an hour on sits perfectly
    /// still and must not go. Turning the idle timeout down far enough to catch
    /// the magazines would take the build with it.
    /// </summary>
    public int AmmoTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Words in a crate name that put it on the ammo clock too, for effects like spray
    /// mist that nobody misses.
    /// </summary>
    public List<string> ShortLivedBarcodes { get; set; } = new() { "Mist" };

    /// <summary>Words in a crate name that keep it out of the cull and eviction, such as vehicles.</summary>
    public List<string> NeverCullBarcodes { get; set; } = new();

    /// <summary>
    /// Seconds before a nimbus gun or spawn gun nobody is holding or wearing is removed, counted
    /// from the last time it moved. Zero leaves them to the ordinary rules.
    /// </summary>
    public int GadgetTimeoutSeconds { get; set; } = 180;

    /// <summary>
    /// When the world is at <see cref="MaxEntities"/>, drop this many of the oldest
    /// abandoned props to make room rather than refusing the spawn. Refusing looks
    /// like a broken server to the player pressing the trigger.
    /// </summary>
    public int EvictBatchSize { get; set; } = 32;

    public List<string> BlacklistedBarcodes { get; set; } = new();

    /// <summary>The built-in grief payload list is enforced either way.</summary>
    public bool GlobalListsEnabled { get; set; } = true;

    /// <summary>
    /// Turns on the per-second spawn cap, despawn authority and nickname rules from
    /// blocklist.json. The blocklist itself applies regardless.
    /// </summary>
    public bool ExtendedProtection { get; set; } = true;

    /// <summary>Largest single hit a client may deal to another. 0 disables the cap.</summary>
    public float MaxRemoteDamage { get; set; } = 200f;

    /// <summary>
    /// Hits one player may land on another a second. A client can send one on every physics
    /// tick, so the ones over this are dropped. Zero means no limit.
    /// </summary>
    public int HitsPerSecond { get; set; } = 20;

    /// <summary>
    /// Heaviest avatar a client may send, in total. Other players' games give the model
    /// this mass, and a huge one flings whoever it touches. Zero or less means no limit.
    /// </summary>
    public float MaxAvatarMass { get; set; } = 5000f;

    /// <summary>Heaviest arm, chest, head, leg or pelvis an avatar may have. Zero or less means no limit.</summary>
    public float MaxAvatarPartMass { get; set; } = 2500f;

    /// <summary>
    /// Largest avatar scale a client may send, which also bounds height. Zero or less means no limit.
    /// There is no lower bound: ported avatars are built small on purpose, and raising one only
    /// changes the copy other players are sent.
    /// </summary>
    public float MaxAvatarScale { get; set; } = 50f;

    /// <summary>Avatars with impossible stats inside the window that get a player kicked. Zero never kicks.</summary>
    public int AvatarStrikesBeforeKick { get; set; } = 3;

    public int AvatarStrikeWindowSeconds { get; set; } = 60;

    /// <summary>
    /// Players further than this many metres from a moving prop get its poses only
    /// <see cref="FarPosesPerSecond"/> times a second. Zero sends every pose to everyone.
    /// </summary>
    public float PoseThinDistance { get; set; } = 60f;

    /// <summary>
    /// Poses a second a far player gets of a moving prop. Fusion freezes a prop after half a
    /// second without one, so keep this above 2. Zero sends every pose to everyone.
    /// </summary>
    public int FarPosesPerSecond { get; set; } = 5;

    /// <summary>
    /// Metres a second up or down that counts as flying. A fly mod's gun is spawned on the player's
    /// own machine and never reaches the server, so only how they move gives it away. Zero turns the
    /// check off.
    /// </summary>
    public float FlightSpeed { get; set; } = 6f;

    /// <summary>Seconds they must keep that speed up. A jump is over long before this.</summary>
    public double FlightWindowSeconds { get; set; } = 2;

    /// <summary>
    /// A drop faster than this many metres a second is a fall off something high, not a flight.
    /// </summary>
    public float FlightMaxFallSpeed { get; set; } = 25f;

    /// <summary>Flights inside the window before the player is kicked. Zero only logs them.</summary>
    public int FlightStrikesBeforeKick { get; set; } = 3;

    public double FlightStrikeWindowSeconds { get; set; } = 60;

    /// <summary>This rank and above are never called fliers, since staff fly with Nimbus and dev tools.</summary>
    public PermissionLevel FlightExemptLevel { get; set; } = PermissionLevel.Operator;

    /// <summary>Only players listed in whitelist.json may join when this is on.</summary>
    public bool WhitelistEnabled { get; set; }


    /// <summary>
    /// Whether the claim Fusion answers a joiner's magazine catch-up with is passed on. Off by default:
    /// it loads the magazine with the owner's last picked cartridge, so a pistol showed shotgun shells.
    /// </summary>
    public bool RelayCatchupMagazineClaims { get; set; }

    // ---- crash protection ----
    // A dedicated server never simulates anything, so a spawn flood costs it almost
    // nothing, but every client has to instantiate each prop, and enough of them at
    // once is what drops a whole lobby at the same moment.

    public bool AntiSpamEnabled { get; set; } = true;

    /// <summary>Spawns one player may request inside <see cref="SpawnWindowSeconds"/>.</summary>
    public int SpawnBurstLimit { get; set; } = 25;

    public int SpawnWindowSeconds { get; set; } = 5;

    /// <summary>Entities a single player may own before they are considered a flooder.</summary>
    public int MaxEntitiesPerPlayer { get; set; } = 300;

    /// <summary>
    /// Refused requests a second, of any kind, before a player is kicked for flooding.
    /// Zero never kicks.
    /// </summary>
    public int RefusalKickPerSecond { get; set; } = 50;

    /// <summary>
    /// Trips before a kick. The first strikes only purge the offending props, so an
    /// enthusiastic builder is slowed down rather than ejected.
    /// </summary>
    public int SpamStrikesBeforeKick { get; set; } = 3;

    /// <summary>
    /// Ranks at or above this are exempt from the spawn limits. Kept at Owner: an
    /// operator is a moderator, not someone who should be able to flood the lobby,
    /// and exempting them also makes the guard look broken when the person testing
    /// it is the one running the server.
    /// </summary>
    public PermissionLevel AntiSpamExemptLevel { get; set; } = PermissionLevel.Owner;

    /// <summary>
    /// Refuses a repeat spawn of a barcode the player has in a holster slot, or has
    /// just drawn from one, when the request carries source 0, EntitySource None.
    /// Checked at every rank, and switched here rather than by <see cref="AntiSpamEnabled"/>.
    /// </summary>
    public bool BlockHolsterDuplicates { get; set; } = true;

    /// <summary>
    /// How long an item a player has drawn out of a slot still counts as theirs, since
    /// the copy request and the game's own slot drop arrive in either order. Zero
    /// remembers no draws.
    /// </summary>
    public int HolsterDrawSeconds { get; set; } = 3;

    /// <summary>
    /// How long a barcode stays suspect after it has matched once, so every spawn of it
    /// inside that time is refused. The first is allowed, since the game's own spawns
    /// can name something the player is carrying, and zero refuses nothing.
    /// </summary>
    public int HolsterDuplicateWindowSeconds { get; set; } = 10;

    /// <summary>
    /// Metadata changes one player may send a second; everybody is sent a copy of
    /// each, so the ones over this are dropped. Zero means no limit.
    /// </summary>
    public int MetadataPerSecond { get; set; } = 10;

    /// <summary>Avatar swaps one player may send a second. Zero means no limit.</summary>
    public int AvatarSwapsPerSecond { get; set; } = 2;

    /// <summary>
    /// Seconds an unchanged avatar from one player is not relayed again, at every rank.
    /// Each copy rebuilds their rig on every other client. Zero turns it off.
    /// </summary>
    public int AvatarRepeatSeconds { get; set; } = 2;

    /// <summary>RPC variable and event messages one player may send a second. Zero means no limit.</summary>
    public int RpcMessagesPerSecond { get; set; } = 250;

    /// <summary>Ownership requests one player may send a second. Zero means no limit.</summary>
    public int OwnershipRequestsPerSecond { get; set; } = 10;

    /// <summary>
    /// How long an entity stays with its new owner before it may change hands again, with its
    /// owner, whoever sits in it and whoever holds it never held back. Zero or less lets every
    /// change through.
    /// </summary>
    public int OwnershipHoldMilliseconds { get; set; } = 500;

    /// <summary>
    /// How long a rider a plugin refused a seat is left alone before that seat is put to plugins
    /// again. Fusion asks again while they stand in the seat's trigger, and each refusal stood
    /// them up. Zero or less refuses every attempt.
    /// </summary>
    public double SeatRefusalCooldownSeconds { get; set; } = 2;

    /// <summary>
    /// The seat that drives a vehicle. Only that seat's poses take it, and a vehicle its owner
    /// leaves goes to whoever is in it. Change it for a vehicle whose driver is not seat 0.
    /// </summary>
    public byte DriverSeatIndex { get; set; } = 0;

    /// <summary>Catch-up messages sent to one joining player a second. Zero means no pacing.</summary>
    public int CatchupMessagesPerSecond { get; set; } = 250;

    /// <summary>
    /// A client drops a variable on an entity it is still building, so variables set this soon
    /// after a spawn are sent again once, this long after it, to everybody but their setter. This
    /// fires the prop's change events once more, so keep them safe to repeat. Zero or less sends them
    /// once only, and anything over 60 is held to 60.
    /// </summary>
    public double EarlyVariableWindowSeconds { get; set; } = 3;

    /// <summary>
    /// Reliable messages held for one player when Steam refuses a send, so an ownership answer or a
    /// despawn goes out once their connection drains. The oldest are dropped when the queue is full,
    /// and zero or less throws a refused send away where it stands.
    /// </summary>
    public int SendRetryQueue { get; set; } = 256;

    /// <summary>
    /// Bytes Steam has taken for a player and not yet put on the wire, at or above which they are
    /// sent no more poses until it drains. Steam's send buffer holds SendBufferSize and refuses everything
    /// once it is full. Zero or less sends poses whatever is waiting.
    /// </summary>
    public int CongestedPendingBytes { get; set; } = 131072;

    /// <summary>
    /// Bytes a second Steam sends to each player, where its own default is 256 KB. Steam does not
    /// estimate bandwidth, so it sends at the minimum and the two are best kept equal. Zero keeps Steam's.
    /// </summary>
    public int SendRateMin { get; set; } = 1048576;

    public int SendRateMax { get; set; } = 1048576;

    /// <summary>Bytes Steam holds for one player before it refuses a send, where its own default is 512 KB. Zero keeps Steam's.</summary>
    public int SendBufferSize { get; set; } = 2097152;

    /// <summary>
    /// Metres past which a player is not sent somebody's voice. Fusion mutes a voice past 33 m for a
    /// 1.76 m avatar, further for a taller one. Zero sends every voice to everyone.
    /// </summary>
    public float VoiceRelayRange { get; set; } = 41f;

    /// <summary>
    /// Keep kept props with nobody while nobody uses them, so every game freezes them and nobody
    /// streams them. Off, a joiner takes them on and simulates them as before.
    /// </summary>
    public bool FreezeKeptProps { get; set; }

    /// <summary>
    /// Take a kept prop out of the game of a player who is far from it, and give it back as they
    /// come near, so far props are neither loaded nor drawn. A prop in use reaches everybody.
    /// </summary>
    public bool CullKeptPropsByRange { get; set; }

    /// <summary>Metres within which a player is sent a kept prop.</summary>
    public float KeptPropRange { get; set; } = 60f;

    /// <summary>Metres past the range before a kept prop is taken away, so one at the edge does not flicker.</summary>
    public float KeptPropRangeMargin { get; set; } = 15f;

    /// <summary>Ranges for kept props whose barcode starts with the key, in place of <see cref="KeptPropRange"/>. The longest match wins.</summary>
    public Dictionary<string, float> KeptPropRanges { get; set; } = new()
    {
        ["spudgun1001.Payphone."] = 30f,
        ["spudgun1001.NPCShopKeeper.Spawnable.ATMScreen"] = 30f,
        ["spudgun1001.NPCShopKeeper.Spawnable.StockBoard"] = 30f,
    };

    /// <summary>
    /// Loudest sample, as a fraction of full scale, below which a voice packet holds no speech and is
    /// dropped. Fusion sends anything above 0.03. Zero sends every packet.
    /// </summary>
    public float VoiceGateLevel { get; set; } = 0.04f;

    /// <summary>How long after a talker's last loud packet their quiet ones still go, so words end whole.</summary>
    public int VoiceGateHoldMs { get; set; } = 500;

    /// <summary>
    /// A pause of samples below this fraction of full scale is sent as silence, which Deflate packs to
    /// almost nothing. Fusion plays voice ten times louder than it is sent. Zero leaves samples alone.
    /// </summary>
    public float VoiceSquelchLevel { get; set; } = 0.002f;

    /// <summary>Measure what the gate and the squelch would save and change nothing, to set the levels from a real night.</summary>
    public bool VoiceGateMeasureOnly { get; set; } = true;

    /// <summary>
    /// Metres past which a player is sent only every <see cref="FarPoseDivisor"/>th pose of somebody.
    /// Fusion moves a body on at its last velocity between poses. Zero sends every pose to everyone.
    /// </summary>
    public float FarPoseRange { get; set; } = 80f;

    /// <summary>Which of a far player's poses are sent, one in this many. One or less sends every pose.</summary>
    public int FarPoseDivisor { get; set; } = 3;

    // ---- panel ----

    /// <summary>
    /// Directory for the server's own append-only log. Kept separate from whatever
    /// the start command redirects stdout to, because that file gets truncated every
    /// time the server is relaunched, which is exactly when you least want to lose
    /// the history.
    /// </summary>
    public string LogDirectory { get; set; } = "logs";

    /// <summary>Port for the web control panel.</summary>
    public int DashboardPort { get; set; } = 8778;

    /// <summary>
    /// Which interface the panel listens on.
    ///
    /// Defaults to loopback because the panel has no login of any kind: anyone who
    /// can reach it can kick, ban, restart the server and wipe the world. Set this to
    /// "+" only on a network you trust, and reach it over an SSH tunnel otherwise.
    /// </summary>
    public string DashboardHost { get; set; } = "localhost";

    /// <summary>
    /// The address this server was allocated, used only to print a panel link a
    /// person can actually open. Binding to "+" says nothing about how to reach it.
    /// </summary>
    public string DashboardPublicHost { get; set; } = "";

    /// <summary>Username for the panel's HTTP Basic prompt.</summary>
    public string DashboardUser { get; set; } = "admin";

    /// <summary>Empty disables the check, which is only safe on loopback.</summary>
    public string DashboardPassword { get; set; } = "";

    /// <summary>Port for Source RCON. Only listened on when a password is set.</summary>
    public int RconPort { get; set; } = 27015;

    /// <summary>Empty turns RCON off entirely, which is the default.</summary>
    public string RconPassword { get; set; } = "";

    [JsonIgnore]
    public string Version => $"{VersionMajor}.{VersionMinor}.{VersionPatch}";

    // ---- lookups ----

    public PermissionLevel GetPermission(ulong platformId)
        => Permissions.FirstOrDefault(p => p.PlatformId == platformId)?.Level
           ?? PermissionLevel.Default;

    /// <summary>
    /// Collapses repeated SteamIDs, which a file written by hand or by an older
    /// build can carry. Only the first was ever in effect, so the rest were showing
    /// in the panel without meaning anything. Returns how many went.
    /// </summary>
    public int DedupePermissions()
    {
        var kept = new Dictionary<ulong, PermissionEntry>();
        var order = new List<PermissionEntry>();

        foreach (var entry in Permissions)
        {
            if (kept.TryGetValue(entry.PlatformId, out var first))
            {
                // The highest rank wins, so collapsing never demotes anybody, and a
                // later name replaces an earlier one unless it is blank.
                if (entry.Level > first.Level)
                {
                    first.Level = entry.Level;
                }

                if (!string.IsNullOrWhiteSpace(entry.Username))
                {
                    first.Username = entry.Username;
                }

                continue;
            }

            kept[entry.PlatformId] = entry;
            order.Add(entry);
        }

        int removed = Permissions.Count - order.Count;
        Permissions = order;

        return removed;
    }

    public void SetPermission(ulong platformId, string username, PermissionLevel level)
    {
        var existing = Permissions.FirstOrDefault(p => p.PlatformId == platformId);

        // Default is the implicit state, so storing it would just grow the file.
        if (level == PermissionLevel.Default)
        {
            if (existing != null)
            {
                Permissions.Remove(existing);
            }

            return;
        }

        if (existing == null)
        {
            Permissions.Add(new PermissionEntry
            {
                PlatformId = platformId,
                Username = username,
                Level = level,
            });

            return;
        }

        existing.Level = level;

        if (!string.IsNullOrWhiteSpace(username))
        {
            existing.Username = username;
        }
    }

    public ModCatalogEntry? FindMod(string barcode)
        => ModCatalog.FirstOrDefault(m => m.Barcode == barcode && m.ModId > 0);

    /// <summary>Records a learned barcode. Returns true if this was new.</summary>
    public bool LearnMod(string barcode, int modId, int? modFileId)
    {
        if (string.IsNullOrWhiteSpace(barcode) || modId <= 0)
        {
            return false;
        }

        var existing = ModCatalog.FirstOrDefault(m => m.Barcode == barcode);

        if (existing != null)
        {
            bool changed = existing.ModId != modId || existing.ModFileId != modFileId;

            existing.ModId = modId;
            existing.ModFileId = modFileId;

            return changed;
        }

        ModCatalog.Add(new ModCatalogEntry
        {
            Barcode = barcode,
            ModId = modId,
            ModFileId = modFileId,
        });

        return true;
    }

    public BanEntry? FindBan(ulong platformId)
        => Bans.FirstOrDefault(b => b.PlatformId == platformId);

    public bool IsBanned(ulong platformId) => FindBan(platformId) != null;

    public void Ban(ulong platformId, string username, string reason)
    {
        var existing = FindBan(platformId);

        if (existing != null)
        {
            existing.Reason = reason;
            return;
        }

        Bans.Add(new BanEntry
        {
            PlatformId = platformId,
            Username = username,
            Reason = string.IsNullOrWhiteSpace(reason) ? "Banned from Server" : reason,
        });
    }

    public bool Unban(ulong platformId)
    {
        var existing = FindBan(platformId);

        if (existing == null)
        {
            return false;
        }

        Bans.Remove(existing);
        BannedPlatformIds.Remove(platformId);

        return true;
    }

    // ---- persistence ----

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(), new ForgivingBoolConverter() },
    };

    public static ServerConfig Load(string path) => Load(path, out _);

    /// <summary>
    /// Reads the config, reporting why rather than reverting in silence. A panel that
    /// writes 1 or "true" for a boolean used to throw here, and the old catch handed
    /// back defaults, quietly losing the name, slots and every password with it.
    /// </summary>
    public static ServerConfig Load(string path, out string? error)
    {
        error = null;

        if (!File.Exists(path))
        {
            var fresh = new ServerConfig();
            fresh.Save(path);
            return fresh;
        }

        ServerConfig config;

        try
        {
            config = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(path), Options)
                     ?? new ServerConfig();
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return new ServerConfig();
        }

        // A number too big for a float loads as infinity, and a limit of infinity
        // is obeyed rather than questioned by everything downstream.
        if (typeof(ServerConfig).GetProperties()
                .Where(p => p.PropertyType == typeof(float))
                .FirstOrDefault(p => !float.IsFinite((float)p.GetValue(config)!)) is { } overflowed)
        {
            error = $"{overflowed.Name} is not a finite number";
            return new ServerConfig();
        }

        foreach (ulong legacy in config.BannedPlatformIds)
        {
            if (!config.IsBanned(legacy))
            {
                config.Bans.Add(new BanEntry { PlatformId = legacy, Username = "(imported)" });
            }
        }

        config.BannedPlatformIds.Clear();

        return config;
    }

    public void Save(string path)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(this, Options));
        }
        catch
        {
            // Not fatal, the server runs fine from in-memory defaults.
        }
    }
}
