using BonelabServerBrowser.Fusion;

namespace FusionDedicated.Tests.Harness;

/// <summary>
/// A grenade going off spawns its explosion, and the built-in "explosion" keyword and the spawn
/// rank refused every one. With explosions allowed they go off, nukes stay refused, and each
/// player is held to a number a minute.
/// </summary>
public class ExplosionTests
{
    private const string Grenade = "Bonewar.BWsGrenadePack.Spawnable.Explosion";

    private static (World World, FakePlayer Joel) Build(bool allow, int perMinute = 20)
    {
        var world = new World(new ServerConfig
        {
            CullOrphanedEntities = false,
            Spawning = PermissionLevel.Operator,
            ExtendedProtection = true,
            AllowExplosions = allow,
            ExplosionsPerMinute = perMinute,
        });
        var joel = world.Join(76561198000000001, "Joel");
        joel.FinishLoading();

        return (world, joel);
    }

    private static void SetOff(FakePlayer player, string barcode, uint tracker)
        => player.Send(FusionProtocol.BuildSpawnRequest(player.SmallId, barcode, new Vec3(0, 0, 0), tracker));

    private static int Spawned(World world, string barcode)
        => world.Server.Entities.Entities.Count(e => e.Barcode == barcode);

    [Fact]
    public void Explosions_are_refused_while_they_are_not_allowed()
    {
        var (world, joel) = Build(allow: false);
        using var _ = world;

        SetOff(joel, Grenade, 1);

        Assert.Equal(0, Spawned(world, Grenade));
    }

    [Fact]
    public void A_player_without_spawn_rank_sets_off_an_explosion_once_they_are_allowed()
    {
        var (world, joel) = Build(allow: true);
        using var _ = world;

        SetOff(joel, Grenade, 1);

        Assert.Equal(1, Spawned(world, Grenade));
    }

    [Fact]
    public void Explosions_past_the_cap_in_a_minute_are_refused()
    {
        var (world, joel) = Build(allow: true, perMinute: 2);
        using var _ = world;

        SetOff(joel, Grenade, 1);
        SetOff(joel, Grenade, 2);
        SetOff(joel, Grenade, 3);

        Assert.Equal(2, Spawned(world, Grenade));
        Assert.Contains(world.Server.RecentLog(200), e => e.Message.Contains("over 2 explosions a minute", StringComparison.Ordinal));

        world.Advance(TimeSpan.FromSeconds(61));
        SetOff(joel, Grenade, 4);

        Assert.Equal(3, Spawned(world, Grenade));
    }

    [Fact]
    public void Turning_explosions_on_while_running_takes_effect_once_the_blocklist_is_rebuilt()
    {
        var (world, joel) = Build(allow: false);
        using var _ = world;

        world.Server.Config.AllowExplosions = true;
        world.Server.RebuildBlocklist();
        SetOff(joel, Grenade, 1);

        Assert.Equal(1, Spawned(world, Grenade));
    }

    [Fact]
    public void A_nuke_going_off_stays_refused()
    {
        var (world, joel) = Build(allow: true);
        using var _ = world;

        SetOff(joel, "BaBaCorp.MiscExplosiveDevices.Spawnable.ExplosionTimedNuke", 1);

        Assert.Equal(0, Spawned(world, "BaBaCorp.MiscExplosiveDevices.Spawnable.ExplosionTimedNuke"));
    }
}
