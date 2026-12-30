using BonelabServerBrowser.Fusion;
using FusionDedicated.Protocol;
using FusionDedicated.Server;

namespace FusionDedicated.Tests.Harness;

/// <summary>
/// Hundreds of kept props were loaded and drawn in every game wherever its player stood. With
/// culling on, a kept prop is taken out of a far player's game and given back as they come near.
/// </summary>
public class KeptPropRangeTests
{
    private const ushort Kiosk = 900;
    private const ushort Payphone = 901;
    private const string KioskBarcode = "spudgun1001.NPCShopKeeper.Spawnable.ShopKiosk";
    private const string PayphoneBarcode = "spudgun1001.Payphone.Spawnable.PayphoneWall";

    private static ServerConfig Culling(bool on = true) => new()
    {
        CullOrphanedEntities = false,
        FreezeKeptProps = true,
        CullKeptPropsByRange = on,
    };

    /// <summary>Joel stands by the props at the origin; Kanza starts 100 m out.</summary>
    private static (World World, FakePlayer Joel, FakePlayer Kanza) Build(ServerConfig? config = null)
    {
        var world = new World(config ?? Culling());
        var joel = world.Join(76561198000000001, "Joel");
        joel.FinishLoading();
        var kanza = world.Join(76561198000000002, "Kanza");
        kanza.FinishLoading();

        Keep(world, Kiosk, KioskBarcode, 0);
        Keep(world, Payphone, PayphoneBarcode, 2);
        world.Sync();

        StandAt(joel, 0);
        StandAt(kanza, 100);

        return (world, joel, kanza);
    }

    private static void Keep(World world, ushort id, string barcode, float x)
    {
        var kept = world.Server.Entities.Register(id, barcode, PlayerRegistry.ServerSmallId, x, 0, 0);
        kept.Persistent = true;
        world.Server.Entities.SetOwner(id, null);
        world.Server.Broadcast(FusionProtocol.BuildSpawnResponse(PlayerRegistry.ServerSmallId, PlayerRegistry.ServerSmallId,
            id, barcode, new Vec3(x, 0, 0), rotation: null, trackerId: uint.MaxValue), reliable: true);
    }

    private static void StandAt(FakePlayer player, float x)
        => player.Send(FusionProtocol.BuildPlayerPoseUpdate(player.SmallId, new FusionRigPose { PelvisPosition = new Vec3(x, 0, 0) }));

    private static void Second(World world)
    {
        world.Advance(TimeSpan.FromSeconds(1.1));
        world.Sync();
    }

    private static bool Has(FakePlayer player, ushort id) => player.View.Entities.ContainsKey(id);

    [Fact]
    public void A_far_player_loses_a_kept_prop_and_a_near_one_keeps_it()
    {
        var (world, joel, kanza) = Build();
        using var _ = world;

        Second(world);

        Assert.True(Has(joel, Kiosk));
        Assert.False(Has(kanza, Kiosk));
    }

    [Fact]
    public void Nothing_is_taken_away_while_culling_is_off()
    {
        var (world, _, kanza) = Build(Culling(on: false));
        using var __ = world;

        Second(world);

        Assert.True(Has(kanza, Kiosk));
    }

    [Fact]
    public void A_kept_prop_comes_back_with_its_screen_as_the_player_walks_up()
    {
        var (world, joel, kanza) = Build();
        using var _ = world;
        Second(world);
        world.Server.SendRpc(RpcKind.String, KioskScreen, RpcValue.OfString("Open"), null);
        world.Sync();

        StandAt(kanza, 10);
        Second(world);

        Assert.True(Has(kanza, Kiosk));
        Assert.Contains(world.Server.RecentLog(500), e => e.Message.Contains($"variable(s) on entity {Kiosk} to Kanza", StringComparison.Ordinal));
    }

    private static readonly string KioskScreen = RpcProtocol.PathFor(Kiosk, 0);

    [Fact]
    public void A_player_at_the_edge_neither_loses_nor_gets_back_a_kept_prop()
    {
        var (world, joel, kanza) = Build();
        using var _ = world;

        StandAt(kanza, 70);
        Second(world);
        Assert.True(Has(kanza, Kiosk));

        StandAt(kanza, 100);
        Second(world);
        StandAt(kanza, 70);
        Second(world);
        Assert.False(Has(kanza, Kiosk));
    }

    [Fact]
    public void A_small_prop_goes_at_its_own_shorter_range()
    {
        var (world, joel, kanza) = Build();
        using var _ = world;

        StandAt(kanza, 50);
        Second(world);

        Assert.True(Has(kanza, Kiosk));
        Assert.False(Has(kanza, Payphone));
    }

    [Fact]
    public void A_kept_prop_somebody_holds_reaches_everybody()
    {
        var (world, joel, kanza) = Build();
        using var _ = world;
        Second(world);

        joel.Grab(Kiosk);
        Second(world);

        Assert.True(Has(kanza, Kiosk));
    }

    [Fact]
    public void A_player_still_loading_keeps_every_kept_prop()
    {
        var world = new World(Culling());
        using var _ = world;
        var joel = world.Join(76561198000000001, "Joel");
        joel.FinishLoading();
        Keep(world, Kiosk, KioskBarcode, 0);
        world.Sync();
        var late = world.Join(76561198000000003, "Late");
        StandAt(late, 100);

        Second(world);

        Assert.DoesNotContain(world.Transport.SentTo(late.Connection), sent => sent.Message[0] == ServerProtocol.TagDespawnResponse);
    }

    private static int SpawnsOf(World world, FakePlayer player, ushort id)
        => world.Transport.SentTo(player.Connection)
            .Count(sent => sent.Message[0] == FusionProtocol.TagSpawnResponse
                           && FusionProtocol.TryReadSpawnResponse(sent.Message)?.EntityId == id);

    [Fact]
    public void A_kept_prop_given_back_while_sends_are_held_up_reaches_the_player_once()
    {
        var (world, joel, kanza) = Build();
        using var _ = world;
        Second(world);
        int before = SpawnsOf(world, kanza, Kiosk);

        world.Transport.FailSendsWith = "k_EResultLimitExceeded";
        StandAt(kanza, 10);
        Second(world);
        Second(world);
        world.Transport.FailSendsWith = null;
        Second(world);
        Second(world);

        Assert.Equal(before + 1, SpawnsOf(world, kanza, Kiosk));
    }

    [Fact]
    public void A_kept_prop_carried_away_is_judged_from_where_it_lies()
    {
        var (world, joel, kanza) = Build();
        using var _ = world;
        var kiosk = world.Server.Entities.Get(Kiosk)!;
        kiosk.KeptAt = (0f, 0f, 0f);
        kiosk.X = 100;
        Second(world);

        Assert.True(Has(kanza, Kiosk));
        Assert.False(Has(joel, Kiosk));
    }

    [Fact]
    public void A_welded_kept_prop_is_never_taken_away()
    {
        var (world, joel, kanza) = Build();
        using var _ = world;
        joel.Send(ModuleProtocol.WriteModuleToClients(ModuleProtocol.ConstraintCreateTag, joel.SmallId,
            ConstraintPayloads.Build(joel.SmallId, new EntityEnd(Kiosk), new SceneEnd("/Level/Wall"))));
        world.Sync();

        Second(world);

        Assert.True(Has(kanza, Kiosk));
    }

    [Fact]
    public void A_kept_prop_given_back_brings_its_owners_culled_status()
    {
        var (world, joel, kanza) = Build(new ServerConfig { CullOrphanedEntities = false, CullKeptPropsByRange = true });
        using var _ = world;
        world.Server.Entities.SetOwner(Kiosk, joel.SmallId);
        Second(world);
        world.Server.Entities.SetCulledForOwner(Kiosk, true);

        StandAt(kanza, 10);
        Second(world);

        Assert.Contains(world.Transport.SentTo(kanza.Connection),
            sent => FusionProtocol.TryReadCullStatus(sent.Message) is { EntityId: Kiosk, Culled: true });
    }

    [Fact]
    public void A_player_handed_a_kept_prop_they_lack_is_given_it_at_once()
    {
        var world = new World(new ServerConfig { CullOrphanedEntities = false, CullKeptPropsByRange = true });
        using var _ = world;
        var kanza = world.Join(76561198000000002, "Kanza");
        kanza.FinishLoading();
        Keep(world, Kiosk, KioskBarcode, 0);
        world.Sync();
        StandAt(kanza, 100);
        Second(world);
        Assert.False(Has(kanza, Kiosk));

        // The newcomer's catch-up adopts the ownerless kept prop to the longest-standing player.
        var newbie = world.Join(76561198000000003, "Newbie");
        world.Sync();

        Assert.Equal(kanza.SmallId, world.Server.Entities.Get(Kiosk)!.OwnerSmallId);
        Assert.True(Has(kanza, Kiosk));
    }

    [Fact]
    public void Kept_props_given_back_to_one_player_stop_at_twenty_a_second()
    {
        var world = new World(Culling());
        using var _ = world;
        var kanza = world.Join(76561198000000002, "Kanza");
        kanza.FinishLoading();

        for (ushort i = 0; i < 25; i++)
        {
            Keep(world, (ushort)(1000 + i), KioskBarcode, 0);
        }

        world.Sync();
        StandAt(kanza, 200);
        Second(world);
        int before = Enumerable.Range(1000, 25).Sum(id => SpawnsOf(world, kanza, (ushort)id));

        StandAt(kanza, 0);
        Second(world);

        Assert.Equal(before + 20, Enumerable.Range(1000, 25).Sum(id => SpawnsOf(world, kanza, (ushort)id)));
    }

    [Fact]
    public void A_kept_prop_nobody_has_moved_reports_its_kept_rotation_to_plugins()
    {
        var (world, _, _) = Build();
        using var __ = world;
        var kiosk = world.Server.Entities.Get(Kiosk)!;
        kiosk.KeptRotation = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };

        Assert.Equal(kiosk.KeptRotation, world.Server.FindMotion(Kiosk)!.Value.Rotation);

        kiosk.Rotation = new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 };

        Assert.Equal(kiosk.Rotation, world.Server.FindMotion(Kiosk)!.Value.Rotation);
    }
}
