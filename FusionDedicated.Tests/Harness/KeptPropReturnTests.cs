using BonelabServerBrowser.Fusion;
using FusionDedicated.Server;

namespace FusionDedicated.Tests.Harness;

/// <summary>
/// A kept prop somebody took goes back to nobody once nobody holds it, with a pose from
/// player 0 that sets every game's freeze timer going again.
/// </summary>
public class KeptPropReturnTests
{
    private const ushort Kept = 900;

    internal static ServerConfig Frozen(bool freeze = true) => new() { CullOrphanedEntities = false, FreezeKeptProps = freeze };

    private static (World World, FakePlayer Joel, FakePlayer Newbie) WorldWithKeptPropOwnedByJoel(bool freeze = true)
    {
        var world = new World(Frozen(freeze));
        var joel = world.Join(76561198000000001, "Joel");
        joel.FinishLoading();
        var newbie = world.Join(76561198000000002, "Newbie");
        newbie.FinishLoading();

        var kept = world.Server.Entities.Register(Kept, "spudgun1001.Payphone.Spawnable.PayphoneWall", joel.SmallId, 1f, 2f, 3f);
        kept.Persistent = true;
        world.Sync();

        return (world, joel, newbie);
    }

    private static List<Envelope> SentSince(World world, FakePlayer player, int from)
        => world.Transport.SentTo(player.Connection).Skip(from)
            .Select(s => Envelope.Read(s.Message))
            .Where(e => e != null)
            .Select(e => e!.Value)
            .ToList();

    // Fusion writes ids big-endian.
    private static ushort IdAt(byte[] payload, int at) => (ushort)(payload[at] << 8 | payload[at + 1]);

    private static bool IsOwnershipToNobody(Envelope e)
        => e.Tag == FusionProtocol.TagEntityOwnershipResponse
           && e.Payload.Length >= 3 && e.Payload[0] == PlayerRegistry.ServerSmallId
           && IdAt(e.Payload, 1) == Kept;

    private static bool IsPoseFor(Envelope e)
        => e.Tag == FusionProtocol.TagEntityPoseUpdate && IdAt(e.Payload, 0) == Kept;

    private static void Release(FakePlayer player)
        => player.Send(FusionProtocol.BuildRelease(player.SmallId, FusionProtocol.Handedness.RIGHT));

    [Fact]
    public void A_kept_prop_let_go_of_goes_back_to_nobody()
    {
        var (world, joel, newbie) = WorldWithKeptPropOwnedByJoel();
        using var _ = world;
        joel.Grab(Kept);
        Release(joel);
        int from = world.Transport.SentTo(newbie.Connection).Count;

        world.Advance(TimeSpan.FromSeconds(3));
        world.Tick();

        Assert.Null(world.Server.Entities.Get(Kept)!.OwnerSmallId);
        var sent = SentSince(world, newbie, from);
        int handBack = sent.FindIndex(IsOwnershipToNobody);
        int wake = sent.FindIndex(IsPoseFor);
        Assert.True(handBack >= 0, "no ownership change to nobody");
        Assert.True(wake > handBack, "no pose after the ownership change");
        Assert.Equal(PlayerRegistry.ServerSmallId, sent[wake].Sender);
        Assert.Equal(0, sent[wake].Payload[2]);
    }

    [Fact]
    public void A_kept_prop_still_held_keeps_its_owner()
    {
        var (world, joel, _) = WorldWithKeptPropOwnedByJoel();
        using var __ = world;
        joel.Grab(Kept);

        world.Advance(TimeSpan.FromSeconds(3));
        world.Tick();

        Assert.Equal((byte?)joel.SmallId, world.Server.Entities.Get(Kept)!.OwnerSmallId);
    }

    [Fact]
    public void A_kept_prop_let_go_of_moments_ago_keeps_its_owner()
    {
        var (world, joel, _) = WorldWithKeptPropOwnedByJoel();
        using var __ = world;
        joel.Grab(Kept);
        Release(joel);

        world.Advance(TimeSpan.FromSeconds(1));
        world.Tick();

        Assert.Equal((byte?)joel.SmallId, world.Server.Entities.Get(Kept)!.OwnerSmallId);
    }

    [Fact]
    public void A_kept_seat_with_a_rider_keeps_its_owner()
    {
        var (world, joel, _) = WorldWithKeptPropOwnedByJoel();
        using var __ = world;
        world.Server.Entities.Get(Kept)!.Occupied = true;

        world.Advance(TimeSpan.FromSeconds(3));
        world.Tick();

        Assert.Equal((byte?)joel.SmallId, world.Server.Entities.Get(Kept)!.OwnerSmallId);
    }

    [Fact]
    public void A_kept_prop_taken_without_a_grab_goes_back_to_nobody()
    {
        var (world, _, _) = WorldWithKeptPropOwnedByJoel();
        using var __ = world;

        world.Advance(TimeSpan.FromSeconds(3));
        world.Tick();

        Assert.Null(world.Server.Entities.Get(Kept)!.OwnerSmallId);
    }

    [Fact]
    public void A_kept_prop_still_moving_keeps_its_owner()
    {
        var (world, joel, _) = WorldWithKeptPropOwnedByJoel();
        using var __ = world;

        world.Advance(TimeSpan.FromSeconds(3));
        joel.Send(FusionProtocol.BuildEntityPoseUpdate(joel.SmallId, Kept, new Vec3(1, 1.5f, 3), Quat.Identity, new Vec3(0, -3, 0), Vec3.Zero));
        world.Tick();

        Assert.Equal((byte?)joel.SmallId, world.Server.Entities.Get(Kept)!.OwnerSmallId);
    }

    [Fact]
    public void A_holstered_kept_prop_keeps_its_owner()
    {
        var (world, joel, _) = WorldWithKeptPropOwnedByJoel();
        using var __ = world;
        joel.Send(ClientMessages.SlotInsert(joel.SmallId, joel.SmallId, Kept, 1));

        world.Advance(TimeSpan.FromSeconds(3));
        world.Tick();

        Assert.Equal((byte?)joel.SmallId, world.Server.Entities.Get(Kept)!.OwnerSmallId);
    }

    [Fact]
    public void A_prop_just_kept_goes_back_to_nobody_for_everybody()
    {
        using var world = new World(Frozen());
        world.Server.Props = new FusionDedicated.Server.Props.PersistentPropStore(
            Path.Combine(Path.GetTempPath(), "fusion-kept-return-" + Guid.NewGuid().ToString("N"), "props.json"));
        var joel = world.Join(76561198000000001, "Joel");
        joel.FinishLoading();
        var newbie = world.Join(76561198000000002, "Newbie");
        newbie.FinishLoading();
        world.Spawn(joel, Kept, "spudgun1001.Payphone.Spawnable.PayphoneWall", 1, 2, 3);
        Assert.True(world.Server.KeepProp(Kept, ""));
        int from = world.Transport.SentTo(newbie.Connection).Count;

        world.Advance(TimeSpan.FromSeconds(3));
        world.Tick();

        Assert.Null(world.Server.Entities.Get(Kept)!.OwnerSmallId);
        Assert.Contains(SentSince(world, newbie, from), IsOwnershipToNobody);
        Assert.Contains(SentSince(world, newbie, from), e => IsPoseFor(e) && e.Sender == PlayerRegistry.ServerSmallId);
    }

    [Fact]
    public void The_minute_log_counts_kept_props_with_an_owner()
    {
        var (world, joel, _) = WorldWithKeptPropOwnedByJoel();
        using var __ = world;
        world.Server.Entities.Register(901, "spudgun1001.Payphone.Spawnable.PayphoneWall", joel.SmallId, 4f, 2f, 3f).Persistent = true;
        world.Server.Entities.SetOwner(901, null);
        joel.Grab(Kept);

        world.Tick();
        world.Advance(TimeSpan.FromMinutes(1));
        world.Tick();

        Assert.Contains(world.Server.RecentLog(2000), e => e.Message == "Kept props with an owner: 1 of 2");
    }

    [Fact]
    public void A_loose_prop_that_is_not_kept_is_left_alone()
    {
        using var world = new World(Frozen());
        var joel = world.Join(76561198000000001, "Joel");
        joel.FinishLoading();
        world.Spawn(joel, 300, "Pack.Spawnable.Crate", 0, 0, 0);

        world.Advance(TimeSpan.FromSeconds(3));
        world.Tick();

        Assert.Equal((byte?)joel.SmallId, world.Server.Entities.Get(300)!.OwnerSmallId);
    }

    [Fact]
    public void With_the_freeze_off_a_kept_prop_let_go_of_keeps_its_owner()
    {
        var (world, joel, _) = WorldWithKeptPropOwnedByJoel(freeze: false);
        using var __ = world;
        joel.Grab(Kept);
        Release(joel);

        world.Advance(TimeSpan.FromSeconds(11));
        world.Tick();

        Assert.NotNull(world.Server.Entities.Get(Kept)!.OwnerSmallId);
    }

    [Fact]
    public void With_the_freeze_off_a_prop_just_kept_has_no_owner_straight_away()
    {
        using var world = new World(Frozen(false));
        world.Server.Props = new FusionDedicated.Server.Props.PersistentPropStore(
            Path.Combine(Path.GetTempPath(), "fusion-kept-return-" + Guid.NewGuid().ToString("N"), "props.json"));
        var joel = world.Join(76561198000000001, "Joel");
        joel.FinishLoading();
        world.Spawn(joel, Kept, "spudgun1001.Payphone.Spawnable.PayphoneWall", 1, 2, 3);

        Assert.True(world.Server.KeepProp(Kept, ""));

        Assert.Null(world.Server.Entities.Get(Kept)!.OwnerSmallId);
    }
}
