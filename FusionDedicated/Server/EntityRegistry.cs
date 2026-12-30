using BonelabServerBrowser.Fusion;
using FusionDedicated.Plugins;

namespace FusionDedicated.Server;

public sealed class TrackedEntity
{
    public required ushort Id { get; init; }
    public required string Barcode { get; init; }

    public byte? OwnerSmallId { get; set; }

    /// <summary>
    /// True once this was handed to somebody because its previous owner left. The
    /// current owner did not ask for it, so it must not count against their limits.
    /// </summary>
    public bool Inherited { get; set; }

    /// <summary>
    /// Learned from a pose update rather than a spawn request, so its barcode is
    /// unknown and it may be a scene prop somebody picked up rather than a spawn.
    /// </summary>
    public bool Discovered { get; set; }

    /// <summary>
    /// Put in the world by a plugin, for a player or for nobody in particular. The
    /// owner did not spawn it, so it must not count against their limits.
    /// </summary>
    public bool PluginSpawned { get; set; }

    public DateTime SpawnedAt { get; init; } = DateTime.UtcNow;

    /// <summary>Who it was registered for, by name and platform id, kept in case they leave.</summary>
    public string SpawnedBy { get; init; } = "";

    /// <summary>Players whose game showed it built this, by asking for its state or sending its pose. Lock it to use it.</summary>
    public HashSet<byte> Builders { get; } = new();

    /// <summary>Set once a "Possible ghost" line has been logged for this, so each joiner asking does not repeat it.</summary>
    public bool NoWitnessLogged { get; set; }

    /// <summary>Set once a dropped ghost check has been logged for this, so it is said once.</summary>
    public bool DropLogged { get; set; }

    public DateTime LastUpdate { get; set; } = DateTime.UtcNow;

    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }

    /// <summary>How fast it was moving at its latest pose. Zero for a spawn nobody has moved.</summary>
    public float VelocityX { get; set; }
    public float VelocityY { get; set; }
    public float VelocityZ { get; set; }

    /// <summary>
    /// How far the player who sent its latest pose was standing from it, or null
    /// when their position was not known. For the ammo cull's log line.
    /// </summary>
    public float? OwnerDistanceAtPose { get; set; }

    /// <summary>True once a pose has given this entity a real position.</summary>
    public bool PositionKnown { get; set; } = true;

    /// <summary>
    /// The seven rotation bytes this was spawned with, kept so a prop can be put
    /// back the way round it was. Empty for anything the server only learned about
    /// from a pose update.
    /// </summary>
    public byte[] Rotation { get; set; } = Array.Empty<byte>();

    /// <summary>Every body's last rotation, kept only for level objects, whose later bodies (a door's leaf) move alone.</summary>
    public Quat[] BodyRotations { get; set; } = Array.Empty<Quat>();

    /// <summary>Where a spawn put the crate's root, until the first pose after it. Null for anything else.</summary>
    public SpawnRoot? SpawnRoot { get; set; }

    /// <summary>How the root sits against the first body, so a joiner is sent the root. Null until learned.</summary>
    public RootOffset? RootOffset { get; set; }

    /// <summary>
    /// Placed on purpose and meant to stay. Exempt from every cull, from eviction
    /// at the entity cap, and from Clear all.
    /// </summary>
    public bool Persistent { get; set; }

    /// <summary>Where a kept prop's record puts it, so forgetting it finds that record after it drifts.</summary>
    public (float X, float Y, float Z)? KeptAt { get; set; }

    /// <summary>The rotation bytes a kept prop was kept with, so a joiner gets it the way round it was kept.</summary>
    public byte[] KeptRotation { get; set; } = Array.Empty<byte>();

    /// <summary>When the last hand left a kept prop, so it is not taken back mid-swing.</summary>
    public DateTime? LetGoAt { get; set; }

    /// <summary>
    /// True when this is not a spawnable at all. The ends of a constraint are
    /// tracked so they count against the cap and can be culled, but their barcode
    /// is one we made up: asking a client to spawn it would be asking for
    /// something no pallet has.
    /// </summary>
    public bool Synthetic { get; set; }

    /// <summary>
    /// In a gun, or in a body slot, rather than lying loose.
    ///
    /// A magazine inside a gun is kinematic, so it sleeps, stops sending pose
    /// updates and from the outside is indistinguishable from one dropped on the
    /// floor an hour ago. Without this the ammo clock emptied holstered guns.
    /// </summary>
    public bool Attached { get; set; }

    /// <summary>
    /// True when the owner's own game has stopped simulating this, because it is
    /// too far away or in a zone they have left.
    ///
    /// Nothing moves it while that is true, so it hangs wherever it was. A client
    /// standing next to it takes it over and it falls, but only if it has been
    /// told the owner is not simulating it, and that is announced once when it
    /// happens. Anybody who joins afterwards never hears it.
    /// </summary>
    public bool CulledForOwner { get; set; }

    /// <summary>
    /// Somebody is sitting in it. A parked vehicle sleeps with its riders in it and
    /// sends no poses, so it is exempt from every cull and from eviction.
    /// </summary>
    public bool Occupied { get; set; }

    /// <summary>Somebody has sat in it, so a level seat never counts against the sitter's level prop limit.</summary>
    public bool SatIn { get; set; }

    /// <summary>
    /// Fusion's EntitySource, as the spawn carried it. Repeated to a newcomer so
    /// their copy agrees with everybody else's about what the thing is.
    /// </summary>
    public byte Source { get; set; } = 2;

    /// <summary>
    /// The other end of the same constraint, when this is one. A delete names
    /// only one of the two, and clients drop both, so without this the other end
    /// stayed on our books for good and counted against the cap for ever.
    /// </summary>
    public ushort? Partner { get; set; }

    /// <summary>
    /// True when the owner left and nobody has taken over. A dedicated server runs no
    /// physics, so an orphan simply hangs wherever it was, it needs adopting or culling.
    /// </summary>
    public bool IsOrphaned => OwnerSmallId == null;

    /// <summary>
    /// A persistent prop is registered ownerless, like any other entity waiting for
    /// the join catch-up to adopt it. That would normally make it an orphan to be
    /// culled, which is why every cull asks this first.
    /// </summary>
    public bool Removable => !Persistent;

    public string ShortName
    {
        get
        {
            var parts = Barcode.Split('.');
            return parts.Length > 0 ? parts[^1] : Barcode;
        }
    }
}

/// <summary>What <see cref="EntityRegistry.NotePose"/> did with a pose.</summary>
public enum PoseNoted
{
    /// <summary>A known entity was moved.</summary>
    Updated,

    /// <summary>An unknown id was registered as a discovered entity.</summary>
    Discovered,

    /// <summary>Not tracked, because the id is a player rig or the world is past its cap.</summary>
    Ignored,

    /// <summary>Not tracked, because the owner already has the most discovered entities allowed.</summary>
    OwnerAtCap,
}

/// <summary>
/// Allocates entity IDs and remembers what exists in the world.
///
/// This is the piece that replaces physics on a dedicated server. Fusion gives each
/// entity an owner, and only that owner simulates it; the host merely relays. So a
/// server that never owns anything never simulates anything, but it must still know
/// what exists, in order to catch late joiners up.
/// </summary>
public sealed class EntityRegistry
{
    private readonly Dictionary<ushort, TrackedEntity> _entities = new();
    private readonly object _lock = new();

    private ushort _nextId = FirstEntityId;

    /// <summary>The clock every stamp and cutoff reads, swappable so tests can move it.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>How a spawner is named in the books. The server sets it to their name and platform id.</summary>
    public Func<byte, string> DescribePlayer { get; set; } = id => $"player {id}";

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entities.Count;
            }
        }
    }

    public int OrphanCount
    {
        get
        {
            lock (_lock)
            {
                return _entities.Values.Count(e => e.IsOrphaned);
            }
        }
    }

    public IReadOnlyList<TrackedEntity> Entities
    {
        get
        {
            lock (_lock)
            {
                return _entities.Values.OrderBy(e => e.Id).ToList();
            }
        }
    }

    /// <summary>
    /// First id a prop may take.
    ///
    /// Clients permanently reserve entity ids 0-255 for player rigs, every client
    /// runs ReserveID over the whole player range at startup, and a player's rig is
    /// registered under their own small id. Allocating a prop below this therefore
    /// does not merely clash with another prop, it lands on top of a person, so a
    /// real host never hands out anything under 256.
    /// </summary>
    /// <summary>
    /// Things somebody spawned, which is what the world cap is about.
    ///
    /// A scene object is not clutter: it was in the level already and became
    /// networked because somebody touched it. Counting those against the cap let
    /// a busy level fill it with its own furniture and refuse every spawn, and
    /// nothing reclaims them, so it never recovered.
    /// </summary>
    public int SpawnedCount
    {
        get { lock (_lock) { return _entities.Values.Count(e => !e.Discovered); } }
    }

    public int DiscoveredCount
    {
        get { lock (_lock) { return _entities.Values.Count(e => e.Discovered); } }
    }

    /// <summary>
    /// Whether an entity counts toward its owner's spawn limit and goes when their spawns
    /// are purged. Only something the owner spawned themselves does.
    /// </summary>
    public static bool CountsAgainstOwner(TrackedEntity entity)
        => !entity.Persistent
            && !entity.Discovered
            && !entity.Synthetic
            && !entity.Inherited
            && !entity.PluginSpawned;

    /// <summary>How many entities count against this player, by <see cref="CountsAgainstOwner"/>.</summary>
    public int SpawnsOwnedBy(byte smallId)
    {
        lock (_lock)
        {
            return _entities.Values.Count(e => e.OwnerSmallId == smallId && CountsAgainstOwner(e));
        }
    }

    /// <summary>How many discovered entities this player owns, unqueued ones included and seats left out.</summary>
    public int DiscoveredOwnedBy(byte smallId)
    {
        lock (_lock)
        {
            return _entities.Values.Count(e => e.OwnerSmallId == smallId && e.Discovered && !e.SatIn);
        }
    }

    public const ushort FirstEntityId = 256;

    /// <summary>
    /// A prop has left the books, however it left. Raised outside the lock, so a
    /// listener can read the registry without deadlocking it.
    /// </summary>
    public event Action<ushort>? Removed;

    /// <summary>The same news with the prop as it was and why it went, for plugins.</summary>
    public event Action<TrackedEntity, RemovalReason>? RemovedWith;

    /// <summary>
    /// The most entities to hold, or zero for no limit. Only consulted where an
    /// entity would be created from something a client sent unprompted.
    /// </summary>
    public int Capacity
    {
        get => _capacity;
        set => _capacity = value;
    }

    private int _capacity;

    /// <summary>Next id the allocator will try. Exposed so pressure is visible.</summary>
    public ushort NextId
    {
        get
        {
            lock (_lock)
            {
                return _nextId;
            }
        }
    }

    private const int PropIdCount = ushort.MaxValue - FirstEntityId + 1;

    /// <exception cref="InvalidOperationException">Every prop id is in use.</exception>
    public ushort AllocateId()
    {
        lock (_lock)
        {
            if (_nextId < FirstEntityId)
            {
                _nextId = FirstEntityId;
            }

            int tried = 0;

            while (_entities.ContainsKey(_nextId))
            {
                // A full pass with nothing free means every id is taken, and going round again would hang the main loop.
                if (++tried >= PropIdCount)
                {
                    throw new InvalidOperationException(
                        $"Every entity id from {FirstEntityId} to {ushort.MaxValue} is in use");
                }

                // Ids are a ushort on the wire, so wrap back to the first prop id
                // rather than overflowing into the player range.
                _nextId = _nextId >= ushort.MaxValue ? FirstEntityId : (ushort)(_nextId + 1);
            }

            ushort allocated = _nextId;

            _nextId = _nextId >= ushort.MaxValue ? FirstEntityId : (ushort)(_nextId + 1);

            return allocated;
        }
    }

    public TrackedEntity Register(ushort id, string barcode, byte owner, float x, float y, float z,
        byte[]? rotation = null)
    {
        var spawnedAt = Clock();

        var entity = new TrackedEntity
        {
            Id = id,
            Barcode = barcode,
            OwnerSmallId = owner,
            SpawnedBy = DescribePlayer(owner),
            X = x,
            Y = y,
            Z = z,
            Rotation = rotation ?? Array.Empty<byte>(),
            SpawnedAt = spawnedAt,
            LastUpdate = spawnedAt,
        };

        lock (_lock)
        {
            _entities[id] = entity;
        }

        return entity;
    }

    public TrackedEntity? Get(ushort id)
    {
        lock (_lock)
        {
            return _entities.GetValueOrDefault(id);
        }
    }

    /// <summary>Records that an entity's owner has stopped simulating it, or resumed.</summary>
    public void SetCulledForOwner(ushort id, bool culled)
    {
        lock (_lock)
        {
            if (_entities.TryGetValue(id, out var entity))
            {
                entity.CulledForOwner = culled;
            }
        }
    }

    /// <summary>Marks an entity as being in a gun or a slot, or no longer in one.</summary>
    public void SetAttached(ushort id, bool attached)
    {
        lock (_lock)
        {
            if (_entities.TryGetValue(id, out var entity))
            {
                entity.Attached = attached;
            }
        }
    }

    /// <summary>
    /// Records whether anybody is sitting in an entity. The last rider getting out
    /// restarts its clock, so a car parked for an hour is not culled as they step out.
    /// </summary>
    public void SetOccupied(ushort id, bool occupied)
    {
        lock (_lock)
        {
            if (!_entities.TryGetValue(id, out var entity))
            {
                return;
            }

            if (entity.Occupied && !occupied)
            {
                entity.LastUpdate = Clock();
            }

            entity.Occupied = occupied;
        }
    }

    public void SetOwner(ushort id, byte? owner)
    {
        lock (_lock)
        {
            if (_entities.TryGetValue(id, out var entity))
            {
                // The flag was the old owner's word. A new owner's game reports its own.
                if (entity.OwnerSmallId != owner)
                {
                    entity.CulledForOwner = false;
                }

                entity.OwnerSmallId = owner;
                entity.LastUpdate = Clock();
            }
        }
    }

    public void UpdatePosition(ushort id, float x, float y, float z)
    {
        lock (_lock)
        {
            if (_entities.TryGetValue(id, out var entity))
            {
                entity.X = x;
                entity.Y = y;
                entity.Z = z;
                entity.LastUpdate = Clock();
            }
        }
    }

    /// <summary>Records each body's rotation of a level object. Anything else is left alone.</summary>
    public void NoteBodyRotations(ushort id, Quat[] rotations)
    {
        lock (_lock)
        {
            if (_entities.TryGetValue(id, out var entity) && entity.Discovered)
            {
                entity.BodyRotations = rotations;
            }
        }
    }

    /// <summary>
    /// Records a pose, registering the entity if this is the first we have heard of
    /// it. Ids below FirstEntityId are player rigs and are left alone.
    /// </summary>
    /// <param name="rotation">
    /// How it is turned now, in the seven byte form a spawn carries. Kept so a
    /// player joining later is told the object as it stands rather than as it was
    /// first spawned.
    /// </param>
    /// <param name="maxDiscoveredPerOwner">
    /// The most discovered entities one owner may have before a pose for an unknown id
    /// is no longer registered. Zero for no limit.
    /// </param>
    /// <returns>What became of the pose.</returns>
    public PoseNoted NotePose(ushort id, byte owner, float x, float y, float z,
        byte[]? rotation = null, float vx = 0f, float vy = 0f, float vz = 0f,
        float? ownerDistance = null, int maxDiscoveredPerOwner = 0)
    {
        if (id < FirstEntityId)
        {
            return PoseNoted.Ignored;
        }

        lock (_lock)
        {
            if (_entities.TryGetValue(id, out var entity))
            {
                entity.X = x;
                entity.Y = y;
                entity.Z = z;
                entity.VelocityX = vx;
                entity.VelocityY = vy;
                entity.VelocityZ = vz;

                if (rotation is { Length: > 0 })
                {
                    entity.Rotation = rotation;
                }

                // Once, from the first pose after a spawn, whether or not it could be learned.
                if (entity.SpawnRoot is { } root)
                {
                    entity.RootOffset = RootOffset.Capture(root, entity.SpawnedAt, Clock(), new Vec3(x, y, z),
                        rotation ?? Array.Empty<byte>());
                    entity.SpawnRoot = null;
                }

                entity.OwnerDistanceAtPose = ownerDistance;
                entity.PositionKnown = true;
                entity.LastUpdate = Clock();
                return PoseNoted.Updated;
            }

            // A pose for an id nobody spawned is how scene props are noticed, and
            // it is also a free entity from an unauthenticated packet. Refusing
            // past the cap stops a client inflating the count, which is what made
            // the eviction below something a player could aim.
            if (_capacity > 0 && _entities.Count >= _capacity * 2)
            {
                return PoseNoted.Ignored;
            }

            // Held to the per player limit as well, so one client cannot make
            // hundreds of permanent entities out of made-up ids.
            if (maxDiscoveredPerOwner > 0 && DiscoveredOwnedBy(owner) >= maxDiscoveredPerOwner)
            {
                return PoseNoted.OwnerAtCap;
            }

            var discoveredAt = Clock();

            _entities[id] = new TrackedEntity
            {
                Id = id,
                Barcode = "",
                OwnerSmallId = owner,
                Discovered = true,
                X = x,
                Y = y,
                Z = z,
                VelocityX = vx,
                VelocityY = vy,
                VelocityZ = vz,
                OwnerDistanceAtPose = ownerDistance,
                PositionKnown = true,
                SpawnedAt = discoveredAt,
                LastUpdate = discoveredAt,
            };
        }

        return PoseNoted.Discovered;
    }

    public bool Remove(ushort id, RemovalReason reason = RemovalReason.Despawned)
    {
        TrackedEntity? gone;

        lock (_lock)
        {
            _entities.Remove(id, out gone);
        }

        if (gone == null)
        {
            return false;
        }

        // Plugins first, so a listener that removes a partner cannot make them hear it out of order.
        RemovedWith?.Invoke(gone, reason);
        Removed?.Invoke(id);

        return true;
    }

    private void Announce(List<TrackedEntity> removed, RemovalReason reason)
    {
        foreach (var entity in removed)
        {
            RemovedWith?.Invoke(entity, reason);
            Removed?.Invoke(entity.Id);
        }
    }

    /// <summary>
    /// Called when a player leaves. Their entities lose their simulator, so they are
    /// handed to whoever is named as heir, or left orphaned if the server is alone.
    /// </summary>
    public List<TrackedEntity> Orphan(byte departedSmallId, byte? heir)
        => OrphanWith(departedSmallId, _ => heir);

    /// <summary>
    /// The same, choosing an heir for each entity. <paramref name="heirFor"/> runs
    /// under the registry lock, so it must not call back into the registry.
    /// </summary>
    public List<TrackedEntity> OrphanWith(byte departedSmallId, Func<TrackedEntity, byte?> heirFor)
    {
        var affected = new List<TrackedEntity>();

        lock (_lock)
        {
            foreach (var entity in _entities.Values.Where(e => e.OwnerSmallId == departedSmallId))
            {
                byte? heir = heirFor(entity);

                if (heir != entity.OwnerSmallId)
                {
                    entity.CulledForOwner = false;
                }

                entity.OwnerSmallId = heir;
                entity.Inherited = heir.HasValue;
                entity.LastUpdate = Clock();
                affected.Add(entity);
            }
        }

        return affected;
    }

    /// <summary>
    /// Drops orphans that nobody has claimed for a while. Without this they accumulate
    /// forever, frozen in mid-air, because no one is left to apply gravity to them.
    /// </summary>
    public List<ushort> CullOrphans(TimeSpan olderThan)
    {
        var removed = new List<TrackedEntity>();
        var cutoff = Clock() - olderThan;

        lock (_lock)
        {
            foreach (var entity in _entities.Values
                .Where(e => e.Removable && !e.Discovered && !e.Synthetic
                    && e.IsOrphaned && e.LastUpdate < cutoff)
                .ToList())
            {
                _entities.Remove(entity.Id);
                removed.Add(entity);
            }
        }

        Announce(removed, RemovalReason.Cleanup);

        return removed.Select(e => e.Id).ToList();
    }

    /// <summary>
    /// Removes props nobody is using: true orphans, inherited props that have not
    /// moved for a while, and, when an idle timeout is given, props whose owner is
    /// still connected but has not touched them since. Inherited ones matter because
    /// they are never ownerless, so orphan culling alone lets the world grow until it
    /// hits the cap. The idle clock matters because a magazine dropped by somebody
    /// still playing is neither orphaned nor inherited, so nothing else removes it.
    /// </summary>
    /// <param name="idleTimeout">Zero to leave a connected player's props alone.</param>
    /// <param name="ammoTimeout">
    /// A shorter clock for magazines, which are the bulk of what a busy server
    /// accumulates and the only props nobody misses. Applied to whichever branch
    /// the magazine falls in, so one dropped by somebody still here goes at the
    /// same age as one left behind. Zero leaves ammunition to the ordinary rules.
    /// </param>
    public List<ushort> CullStale(
        TimeSpan orphanTimeout, TimeSpan inheritedTimeout, TimeSpan idleTimeout = default,
        TimeSpan ammoTimeout = default, IReadOnlySet<ushort>? inUse = null,
        IReadOnlyCollection<string>? shortLived = null)
        => CullStaleDetailed(orphanTimeout, inheritedTimeout, idleTimeout, ammoTimeout, inUse, shortLived)
            .Select(e => e.Id)
            .ToList();

    /// <summary>
    /// The same cull, handing back the entities themselves so the log can say why
    /// each one went.
    /// </summary>
    public List<TrackedEntity> CullStaleDetailed(
        TimeSpan orphanTimeout, TimeSpan inheritedTimeout, TimeSpan idleTimeout = default,
        TimeSpan ammoTimeout = default, IReadOnlySet<ushort>? inUse = null,
        IReadOnlyCollection<string>? shortLived = null, TimeSpan gadgetTimeout = default,
        IReadOnlyCollection<string>? neverCull = null)
    {
        var removed = new List<TrackedEntity>();
        var now = Clock();

        lock (_lock)
        {
            foreach (var entity in _entities.Values.ToList())
            {
                if (!entity.Removable)
                {
                    continue;
                }

                // A discovered entity is part of the level rather than a spawn.
                // Despawning one desynchronises everybody: with a poolee it
                // vanishes from the world, and without one the clients keep the
                // id while the server frees it to be handed out again.
                //
                // Only the idle branch used to say so. A vehicle or door somebody
                // networked and then left behind became inherited, and fifteen
                // minutes later it went.
                if (entity.Discovered)
                {
                    continue;
                }

                // A constraint end never moves, so it always looks idle. It goes
                // when a client deletes the constraint, or the level changes.
                if (entity.Synthetic)
                {
                    continue;
                }

                if (entity.Occupied)
                {
                    continue;
                }

                // Held or holstered, so it sleeps while somebody is carrying it.
                if (inUse?.Contains(entity.Id) == true)
                {
                    continue;
                }

                TimeSpan timeout;

                // Only the idle clock treats zero as "leave them alone". An
                // orphan or an inherited prop is culled on the number given,
                // whatever it is, which is how both have always behaved.
                bool zeroMeansNever = false;

                if (entity.IsOrphaned)
                {
                    timeout = orphanTimeout;
                }
                else if (entity.Inherited)
                {
                    timeout = inheritedTimeout;
                }
                else
                {
                    timeout = idleTimeout;
                    zeroMeansNever = true;
                }

                // Never longer than the branch would have allowed, so switching
                // this on can only ever remove a magazine sooner.
                // Attached is checked first and costs nothing: a magazine in a
                // gun, or a gun in a holster, is in use however long it has been
                // since it moved, so the shorter clock must never reach it. A pouch
                // magazine counts as loose once it is out of the hand.
                if (ammoTimeout > TimeSpan.Zero
                    && !entity.Attached
                    && (timeout <= TimeSpan.Zero || ammoTimeout < timeout)
                    && (Safety.Ammunition.IsAmmo(entity.Barcode)
                        || Matches(entity.Barcode, shortLived)))
                {
                    timeout = ammoTimeout;
                    zeroMeansNever = false;
                }

                if (gadgetTimeout > TimeSpan.Zero
                    && !entity.Attached
                    && (timeout <= TimeSpan.Zero || gadgetTimeout < timeout)
                    && Safety.ToolGate.IsGadget(entity.Barcode))
                {
                    timeout = gadgetTimeout;
                    zeroMeansNever = false;
                }

                bool stale = (!zeroMeansNever || timeout > TimeSpan.Zero)
                    && now - entity.LastUpdate > timeout;

                if (stale && !Matches(entity.Barcode, neverCull))
                {
                    _entities.Remove(entity.Id);
                    removed.Add(entity);
                }
            }
        }

        Announce(removed, RemovalReason.Cleanup);

        return removed;
    }

    private static bool Matches(string barcode, IReadOnlyCollection<string>? words)
        => words?.Any(w => !string.IsNullOrWhiteSpace(w) && barcode.Contains(w, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>
    /// Frees space at the cap by dropping the least recently touched abandoned props.
    /// Only inherited or ownerless ones are eligible, so a player's own work is never
    /// taken away to make room for someone else.
    /// </summary>
    /// <param name="anyOwner">
    /// A last resort. When every entity belongs to somebody still connected there is
    /// nothing abandoned to take, and a full world stays full: from then on every
    /// spawn is refused, for everybody, until a restart. A busy server reached that
    /// after three hours and nobody could spawn anything. Losing the least recently
    /// touched prop is worse for one player than the world being locked is for all
    /// of them, so this widens the search rather than refusing.
    /// </param>
    /// <param name="idleFor">
    /// With <paramref name="anyOwner"/>, how long an entity must have sat still
    /// before it can be taken. Without it a player's own prop is destroyed while
    /// they are holding it, and worse, the order is by last update, so anybody
    /// who can add entities faster than they are evicted decides whose work
    /// goes. Requiring real idleness means nothing in use is ever a candidate.
    /// </param>
    public List<ushort> EvictOldest(int count, bool anyOwner = false, TimeSpan idleFor = default,
        IReadOnlySet<ushort>? inUse = null, IReadOnlyCollection<string>? neverCull = null)
    {
        var cutoff = Clock() - (idleFor == default ? TimeSpan.FromMinutes(2) : idleFor);
        List<TrackedEntity> candidates;

        lock (_lock)
        {
            candidates = _entities.Values
                // Discovered ones came with the level and synthetic ones are not
                // spawnables, so despawning either tells clients about something
                // they cannot act on. That held on the last resort pass and not
                // on this one, so the same prop was safe from the timer and taken
                // in a burst at the cap instead.
                .Where(e => e.Removable
                    && !e.Discovered
                    && !e.Synthetic
                    // Somebody is sitting in it, so it is in use on either pass.
                    && !e.Occupied
                    && inUse?.Contains(e.Id) != true
                    && !Matches(e.Barcode, neverCull)
                    // A magazine in a gun or a gun in a holster sleeps, so it
                    // looks idle while somebody is carrying it.
                    && (anyOwner
                        ? e.LastUpdate < cutoff && !e.Attached
                        : e.Inherited || e.IsOrphaned))
                .OrderBy(e => e.LastUpdate)
                .Take(count)
                .ToList();

            foreach (var entity in candidates)
            {
                _entities.Remove(entity.Id);
            }
        }

        Announce(candidates, RemovalReason.Cleanup);

        return candidates.Select(e => e.Id).ToList();
    }

    /// <summary>
    /// Empties the books completely, persistent props included. For a level change,
    /// where the old world is gone whatever it was made of. The props themselves are
    /// kept in their own file and go back on the level they belong to.
    /// </summary>
    public List<ushort> Forget()
    {
        List<TrackedEntity> removed;

        lock (_lock)
        {
            removed = _entities.Values.ToList();
            _entities.Clear();
        }

        Announce(removed, RemovalReason.Cleanup);

        return removed.Select(e => e.Id).ToList();
    }

    /// <summary>Removes every spawned item and reports what went. Kept props and map objects stay.</summary>
    public List<ushort> Clear()
    {
        List<TrackedEntity> removed;

        lock (_lock)
        {
            // Surviving a clear is the point of marking something persistent, so
            // Clear all leaves them and removing one is its own deliberate press.
            removed = _entities.Values
                // A constraint end stays until the server drops its constraint: when what
                // it holds goes, one of its ends goes missing, or it is cleared.
                // Map objects such as doors are never cleared (owner, 2026-10-11).
                .Where(e => e.Removable && !e.Synthetic && !e.Discovered)
                .ToList();

            foreach (var entity in removed)
            {
                _entities.Remove(entity.Id);
            }
        }

        Announce(removed, RemovalReason.Despawned);

        return removed.Select(e => e.Id).ToList();
    }
}
