using BonelabServerBrowser.Fusion;
using FusionDedicated.Protocol;

namespace FusionDedicated.Tests.Harness;

/// <summary>
/// A player still building an item when it was deleted kept their copy, and the server took their
/// pose for it as a new piece of the map that nobody could remove. A copy of something the server
/// removed a moment ago is now told to go.
/// </summary>
public class LeftoverCopyTests
{
    private const ushort Hammer = 300;

    private static (World World, FakePlayer Joel, FakePlayer Frost) WorldWithDeletedHammer()
    {
        var world = new World();
        var joel = world.Join(76561198000000001, "Joel");
        joel.FinishLoading();
        var frost = world.Join(76561198000000002, "Frost");
        frost.FinishLoading();

        world.Spawn(joel, Hammer, "Drax.DraxPack.Spawnable.ToySledgehammer", 1, 2, 3);
        Assert.True(world.Server.DespawnEntity(Hammer));
        world.Sync();

        return (world, joel, frost);
    }

    private static int DropsSentTo(World world, FakePlayer player, ushort id)
        => world.Transport.SentTo(player.Connection).Count(sent => sent.Message[0] == ServerProtocol.TagDespawnResponse
            && Envelope.Read(sent.Message) is { } e && e.Payload.Length >= 3 && (e.Payload[1] << 8 | e.Payload[2]) == id);

    [Fact]
    public void A_pose_for_a_deleted_item_tells_that_player_to_drop_their_copy()
    {
        var (world, _, frost) = WorldWithDeletedHammer();
        using var _ = world;
        int before = DropsSentTo(world, frost, Hammer);

        world.Advance(TimeSpan.FromSeconds(30));
        frost.Send(FusionProtocol.BuildEntityPoseUpdate(frost.SmallId, Hammer, new Vec3(1, 2, 3), Quat.Identity, new Vec3(0, 0, 0), new Vec3(0, 0, 0)));

        Assert.Null(world.Server.Entities.Get(Hammer));
        Assert.Equal(before + 1, DropsSentTo(world, frost, Hammer));
    }

    [Fact]
    public void Asking_to_own_a_deleted_item_tells_that_player_to_drop_their_copy()
    {
        var (world, _, frost) = WorldWithDeletedHammer();
        using var _ = world;
        int before = DropsSentTo(world, frost, Hammer);

        world.Advance(TimeSpan.FromSeconds(30));
        frost.Send(FusionProtocol.BuildOwnershipRequest(frost.SmallId, Hammer));

        Assert.Null(world.Server.Entities.Get(Hammer));
        Assert.Equal(before + 1, DropsSentTo(world, frost, Hammer));
    }

    [Fact]
    public void A_pose_for_an_id_never_spawned_is_still_a_piece_of_the_map()
    {
        using var world = new World();
        var frost = world.Join(76561198000000002, "Frost");
        frost.FinishLoading();

        frost.Send(FusionProtocol.BuildEntityPoseUpdate(frost.SmallId, 700, new Vec3(1, 2, 3), Quat.Identity, new Vec3(0, 0, 0), new Vec3(0, 0, 0)));

        Assert.True(world.Server.Entities.Get(700)?.Discovered);
    }
}
