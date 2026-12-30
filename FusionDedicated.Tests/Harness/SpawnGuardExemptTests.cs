using BonelabServerBrowser.Fusion;

namespace FusionDedicated.Tests.Harness;

/// <summary>
/// Opening an ammo can spawns a pile of its contents at once, and the per-second cap and the
/// spam guard dropped them and struck the player. The game's own spawns of those are let through.
/// </summary>
public class SpawnGuardExemptTests
{
    private const string Contents = "doge15567.AmmoCan.Spawnable.AmmoContents";

    private static (World World, FakePlayer Joel) Build()
    {
        var world = new World(new ServerConfig { CullOrphanedEntities = false, AntiSpamEnabled = true, SpawnBurstLimit = 5 });
        var joel = world.Join(76561198000000001, "Joel");
        joel.FinishLoading();
        return (world, joel);
    }

    private static int Spawned(World world) => world.Server.Entities.Entities.Count(e => e.Barcode == Contents);

    [Fact]
    public void An_ammo_can_opening_spawns_all_its_contents()
    {
        var (world, joel) = Build();
        using var _ = world;

        joel.SendMany(Enumerable.Range(0, 15).Select(i => FusionProtocol.BuildSpawnRequest(
            joel.SmallId, Contents, new Vec3(0, 0, 0), (uint)i, source: FusionProtocol.SourceScene)));

        Assert.Equal(15, Spawned(world));
        Assert.DoesNotContain(world.Server.RecentLog(500), e => e.Message.StartsWith("Spam guard:", StringComparison.Ordinal));
    }

    [Fact]
    public void The_same_contents_from_a_spawn_menu_are_still_held_to_the_caps()
    {
        var (world, joel) = Build();
        using var _ = world;

        joel.SendMany(Enumerable.Range(0, 15).Select(i => FusionProtocol.BuildSpawnRequest(
            joel.SmallId, Contents, new Vec3(0, 0, 0), (uint)i, source: FusionProtocol.SourcePlayer)));

        Assert.True(Spawned(world) < 15);
    }
}
