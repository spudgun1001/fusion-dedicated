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
}
