namespace BonelabServerBrowser.Fusion;

public static class FusionProtocol
{
    // Tags from LabFusion NativeMessageTag.
    public const byte TagConnectionRequest = 1;
    public const byte TagConnectionResponse = 2;
    public const byte TagDisconnect = 3;
    public const byte TagPlayerPoseUpdate = 4;

    private const byte RelayTypeToOtherClients = 3;
    private const byte ChannelUnreliable = 1;

    // RelayType.None, used before the client has a proper player ID assigned.
    private const byte RelayTypeNone = 0;

    // NetworkChannel.Reliable
    private const byte ChannelReliable = 0;

    /// <summary>
    /// Number of floats in SerializedAvatarStats: 73 plain floats + 8 soft ellipses of 4 floats.
    /// </summary>
    public const int AvatarStatFloatCount = 73 + (8 * 4);

    /// <summary>
    /// Builds a full ConnectionRequest packet, matching what LabFusion's
    /// ConnectionSender.SendConnectionRequest would put on the wire.
    /// </summary>
    public static byte[] BuildConnectionRequest(
        ulong platformId,
        Version version,
        string avatarBarcode,
        Dictionary<string, string> metadata,
        List<string> equippedItems,
        byte[]? avatarStats = null)
    {
        // Payload: the serialized ConnectionRequestData.
        var payload = new FusionNetWriter();

        payload.Write(platformId);

        payload.Write(version.Major);
        payload.Write(version.Minor);
        payload.Write(Math.Max(version.Build, 0));

        payload.Write(avatarBarcode);

        if (avatarStats != null && avatarStats.Length == AvatarStatsSize)
        {
            // Real proportions captured from a live player, see TryReadConnectionResponse.
            payload.WriteRaw(avatarStats);
        }
        else
        {
            WriteNeutralAvatarStats(payload);
        }

        payload.Write(metadata);
        payload.Write(equippedItems);

        // Envelope: MessagePrefix followed by the length-prefixed payload.
        var message = new FusionNetWriter();

        message.Write(TagConnectionRequest);
        message.Write(RelayTypeNone);
        message.Write(ChannelReliable);

        // Route.Type is None, so no Sender byte is written.

        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    /// <summary>
    /// Writes avatar proportions as all-ones rather than zeros.
    /// The host builds a player rig from these numbers, and zeroed proportions
    /// would divide by zero on their machine.
    /// </summary>
    private static void WriteNeutralAvatarStats(FusionNetWriter writer)
    {
        for (var i = 0; i < AvatarStatFloatCount; i++)
        {
            writer.Write(1f);
        }
    }

    /// <summary>
    /// Reads the reason string out of a Disconnect message, if that's what this is.
    /// Returns null for any other message type.
    /// </summary>
    public static string? TryReadDisconnectReason(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            byte tag = reader.ReadByte();

            if (tag != TagDisconnect)
            {
                return null;
            }

            ReadRouteAndSender(ref reader);

            reader.ReadInt32(); // payload length

            reader.ReadUInt64(); // target platform ID

            return reader.ReadString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads a MessageRoute out of a prefix and returns the Sender.
    ///
    /// The shape depends on the relay type. ToTarget carries a nullable target byte
    /// and ToTargets a length-prefixed list, both BEFORE the sender. Assuming a fixed
    /// layout silently shifts every later field, which is what broke SpawnResponse
    /// parsing: real responses arrive as ToTarget, not ToClients.
    /// </summary>
    /// <summary>Who a relayed message is from, or null for one the server wrote itself.</summary>
    public static byte? SenderOf(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);
            reader.ReadByte();
            return ReadRouteAndSender(ref reader);
        }
        catch
        {
            return null;
        }
    }

    private static byte? ReadRouteAndSender(ref FusionNetReader reader)
    {
        byte relayType = reader.ReadByte();
        reader.ReadByte(); // channel

        switch (relayType)
        {
            case 4: // ToTarget
                reader.ReadNullableByte();
                break;

            case 5: // ToTargets
                int count = reader.ReadInt32();
                reader.ReadRaw(count);
                break;
        }

        // Sender is only present when the message is relayed at all.
        return relayType != RelayTypeNone ? reader.ReadNullableByte() : null;
    }

    public static byte? TryReadTag(ReadOnlySpan<byte> message)
    {
        return message.Length > 0 ? message[0] : null;
    }

    /// <summary>
    /// Number of bytes in a serialized SerializedAvatarStats block.
    /// </summary>
    public const int AvatarStatsSize = AvatarStatFloatCount * sizeof(float);

    /// <summary>
    /// Builds a PlayerPoseUpdate. Unlike the connection request this carries a real
    /// relay route, so the host knows which player the pose belongs to, it is
    /// dropped outright without our assigned SmallID.
    /// </summary>
    public static byte[] BuildPlayerPoseUpdate(byte senderSmallId, FusionRigPose pose)
    {
        var payload = new FusionNetWriter(FusionRigPose.Size);
        pose.Write(payload);

        var message = new FusionNetWriter();

        message.Write(TagPlayerPoseUpdate);
        message.Write(RelayTypeToOtherClients);
        message.Write(ChannelUnreliable);

        // Route.Type != None, so the prefix carries a nullable Sender.
        message.WriteNullable(senderSmallId);

        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    public const byte TagPlayerRepAction = 50;
    public const byte TagPlayerVoiceChat = 67;
    public const byte TagPlayerRepGrab = 9;
    public const byte TagPlayerRepRelease = 10;
    public const byte TagPlayerRepSeat = 8;

    public enum Handedness : byte
    {
        UNDEFINED = 0,
        LEFT = 1,
        RIGHT = 2,
    }

    /// <summary>GrabGroup.ENTITY, the only group whose grab names an entity.</summary>
    public const byte GrabGroupEntity = 1;

    /// <summary>SerializedTransform: three floats, then a rotation in seven bytes.</summary>
    private const int SerializedTransformSize = 19;

    /// <summary>
    /// Builds a PlayerRepGrab for a networked entity.
    ///
    /// Layout confirmed byte-for-byte against a capture of a real grab:
    ///   Handedness(1) GrabGroup(1) IsGrabbed(1) TargetInBase(19) index(2) id(2) = 26
    /// TargetInBase is the grip attach offset, position as 3 raw floats, then a
    /// SerializedQuaternion (3 shorts + a sign byte).
    /// </summary>
    public static byte[] BuildGrab(byte senderSmallId, Handedness hand, ushort gripIndex, ushort entityId,
        Vec3 targetPosition = default, Quat targetRotation = default)
    {
        var payload = new FusionNetWriter(64);

        payload.Write((byte)hand);
        payload.Write(GrabGroupEntity);
        payload.Write(true); // IsGrabbed. RequestGrab drops the message without it

        // SerializedTransform: uncompressed position, compressed rotation.
        payload.Write(targetPosition.X);
        payload.Write(targetPosition.Y);
        payload.Write(targetPosition.Z);
        WriteSerializedQuaternion(payload, targetRotation);

        payload.WriteUInt16(gripIndex);
        payload.WriteUInt16(entityId);

        return WrapReliableToOtherClients(TagPlayerRepGrab, senderSmallId, payload.ToArray());
    }

    /// <summary>
    /// Release carries nothing but the hand, confirmed against a 10 byte capture.
    /// </summary>
    public static byte[] BuildRelease(byte senderSmallId, Handedness hand)
    {
        var payload = new FusionNetWriter(4);
        payload.Write((byte)hand);

        return WrapReliableToOtherClients(TagPlayerRepRelease, senderSmallId, payload.ToArray());
    }

    /// <summary>A grab as read off the wire. EntityId is 0 for any group but an entity.</summary>
    public readonly record struct GrabInfo(byte Hand, byte Group, bool IsGrabbed, ushort EntityId);

    /// <summary>
    /// Reads a PlayerRepGrab: hand, group, IsGrabbed, then for an entity the grip
    /// offset, grip index and entity id.
    /// </summary>
    public static GrabInfo? TryReadGrab(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            if (reader.ReadByte() != TagPlayerRepGrab)
            {
                return null;
            }

            ReadRouteAndSender(ref reader);

            reader.ReadInt32(); // payload length

            byte hand = reader.ReadByte();
            byte group = reader.ReadByte();
            bool grabbed = reader.ReadBool();

            if (group != GrabGroupEntity)
            {
                return new GrabInfo(hand, group, grabbed, 0);
            }

            reader.ReadRaw(SerializedTransformSize);
            reader.ReadUInt16(); // grip index

            return new GrabInfo(hand, group, grabbed, reader.ReadUInt16());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Reads which hand a PlayerRepRelease let go with.</summary>
    public static byte? TryReadRelease(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            if (reader.ReadByte() != TagPlayerRepRelease)
            {
                return null;
            }

            ReadRouteAndSender(ref reader);

            reader.ReadInt32(); // payload length

            return reader.ReadByte();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>A PlayerRepSeat as read off the wire, with the route it came by.</summary>
    public readonly record struct SeatInfo(byte RelayType, ushort SeatId, byte Index, bool Ingress);

    /// <summary>
    /// Reads a PlayerRepSeat: the seat's entity, which seat on it, then in or out.
    /// The relay type is kept because a live seat arrives ToOtherClients, while
    /// Fusion's catch-up reply arrives ToTarget and names the wrong rider.
    /// </summary>
    public static SeatInfo? TryReadSeat(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            if (reader.ReadByte() != TagPlayerRepSeat)
            {
                return null;
            }

            byte relayType = message[1];

            ReadRouteAndSender(ref reader);

            reader.ReadInt32(); // payload length

            return new SeatInfo(relayType, reader.ReadUInt16(), reader.ReadByte(), reader.ReadBool());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Writes a PlayerRepSeat as the rider would. A client seats whoever sent it,
    /// so the rider has to be the sender.
    /// </summary>
    public static byte[] BuildSeat(byte rider, ushort seatId, byte index, bool ingress)
    {
        var payload = new FusionNetWriter(8);

        payload.WriteUInt16(seatId);
        payload.Write(index);
        payload.Write(ingress);

        return WrapReliableToOtherClients(TagPlayerRepSeat, rider, payload.ToArray());
    }

    private static byte[] WrapReliableToOtherClients(byte tag, byte senderSmallId, byte[] payload)
    {
        var message = new FusionNetWriter(payload.Length + 32);

        message.Write(tag);
        message.Write(RelayTypeToOtherClients);
        message.Write(ChannelReliable);
        message.WriteNullable(senderSmallId);
        message.WriteBlock(payload);

        return message.ToArray();
    }

    /// <summary>
    /// SerializedQuaternion: the three smallest components as shorts, plus a byte
    /// marking which component was dropped. See SerializedQuaternion.cs.
    /// </summary>
    internal static void WriteSerializedQuaternion(FusionNetWriter writer, Quat q)
    {
        if (q == default)
        {
            q = Quat.Identity;
        }

        float[] components = { q.X, q.Y, q.Z, q.W };

        int largest = 0;

        for (var i = 1; i < 4; i++)
        {
            if (MathF.Abs(components[i]) > MathF.Abs(components[largest]))
            {
                largest = i;
            }
        }

        // Flip so the dropped component is positive and can be reconstructed.
        if (components[largest] < 0f)
        {
            for (var i = 0; i < 4; i++)
            {
                components[i] = -components[i];
            }
        }

        for (var i = 0; i < 4; i++)
        {
            if (i == largest)
            {
                continue;
            }

            // SerializedQuaternion.PRECISION_OFFSET, note this is 10000, unlike the
            // 30000 used by SerializedShortVector3.
            writer.WriteInt16((short)(components[i] * 10000f));
        }

        writer.Write((byte)largest);
    }


    private const byte RelayTypeToClients = 2;

    public enum PlayerActionType : byte
    {
        UNKNOWN = 0,
        JUMP = 1,
        DEATH = 2,
        DYING = 3,
        RECOVERY = 4,
        RESPAWN = 5,
    }

    /// <summary>
    /// Builds a PlayerRepAction. The host applies JUMP to the rig directly
    /// (remapHeptaRig.Jump()), so this is the only real "gesture" Fusion syncs.
    /// </summary>
    public static byte[] BuildPlayerAction(byte senderSmallId, PlayerActionType action, byte? otherPlayer = null)
    {
        var payload = new FusionNetWriter(8);

        payload.Write((byte)action);
        payload.WriteNullable(otherPlayer);

        var message = new FusionNetWriter();

        message.Write(TagPlayerRepAction);
        message.Write(RelayTypeToClients);
        message.Write(ChannelReliable);
        message.WriteNullable(senderSmallId);

        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    /// <summary>
    /// Reads an incoming PlayerPoseUpdate, returning the sender's SmallID and pose.
    /// </summary>
    public static (byte SmallId, FusionRigPose Pose)? TryReadPlayerPoseUpdate(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            if (reader.ReadByte() != TagPlayerPoseUpdate)
            {
                return null;
            }

            byte? sender = ReadRouteAndSender(ref reader);

            if (!sender.HasValue)
            {
                return null;
            }

            int payloadLength = reader.ReadInt32();

            if (payloadLength < FusionRigPose.Size)
            {
                return null;
            }

            return (sender.Value, FusionRigPose.Read(reader.ReadRaw(FusionRigPose.Size)));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Fusion's EntitySource: None, Scene, Player. Nothing else is a member of
    /// it, and we were sending three on every spawn, which is not one.
    ///
    /// A client reads it into the enum and compares against it. MagazineExtender
    /// only attaches its cleaner when the source is Player, so every magazine
    /// spawned on this server was never cleaned up on any client and the world
    /// filled with them.
    /// </summary>
    public const byte SourceNone = 0;
    public const byte SourceScene = 1;
    public const byte SourcePlayer = 2;

    public const byte TagSpawnRequest = 20;
    public const byte TagSpawnResponse = 21;

    /// <summary>
    /// Asks the host to spawn a spawnable. The host allocates the entity ID and
    /// answers with SpawnResponse, so this is how we learn what we created.
    ///
    /// Payload is SerializedSpawnData:
    ///   string Barcode, SerializedTransform(19), uint TrackerID, bool SpawnEffect,
    ///   EntitySource(1 byte)
    /// </summary>
    /// <param name="spawnEffect">Live clients send false; a real capture showed 0 here.</param>
    /// <param name="source">EntitySource. Captured traffic from a working client uses 1
    /// (Scene). The 3 previously guessed here produced no response at all.</param>
    public static byte[] BuildSpawnRequest(byte senderSmallId, string barcode, Vec3 position,
        uint trackerId, bool spawnEffect = false, byte source = 1, Quat rotation = default)
    {
        var payload = new FusionNetWriter(128);

        payload.Write(barcode);

        payload.Write(position.X);
        payload.Write(position.Y);
        payload.Write(position.Z);
        WriteSerializedQuaternion(payload, rotation);

        payload.WriteUInt32(trackerId);
        payload.Write(spawnEffect);
        payload.Write(source);

        var message = new FusionNetWriter(160);

        message.Write(TagSpawnRequest);
        message.Write(RelayTypeToServer);
        message.Write(ChannelReliable);
        message.WriteNullable(senderSmallId);
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    /// <summary>A SerializedQuaternion on the wire: three shorts and a byte.</summary>
    public const int RotationBytes = 7;

    /// <summary>EntityCullStatus, which says the owner has stopped simulating something.</summary>
    public const byte TagEntityCullStatus = 80;

    /// <summary>
    /// Reads an EntityCullStatus. The payload is the entity then a flag, and
    /// nothing else.
    /// </summary>
    public static (ushort EntityId, bool Culled)? TryReadCullStatus(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            reader.ReadByte();                  // tag
            byte relayType = reader.ReadByte();
            reader.ReadByte();                  // channel

            if (relayType == 4)
            {
                reader.ReadNullableByte();      // target
            }

            if (relayType != RelayTypeNone)
            {
                reader.ReadNullableByte();      // sender
            }

            reader.ReadInt32();                 // payload length

            return (reader.ReadUInt16(), reader.ReadBool());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Writes an EntityCullStatus as the owner would.
    ///
    /// Stamped as coming from the owner rather than from the server, because a
    /// client only believes one that comes from the entity's current owner. The
    /// server is repeating what that owner already said, to somebody who was not
    /// there to hear it.
    /// </summary>
    public static byte[] BuildCullStatus(byte owner, byte target, ushort entityId, bool culled)
    {
        var payload = new FusionNetWriter(8);

        payload.WriteUInt16(entityId);
        payload.Write(culled);

        var message = new FusionNetWriter(32);

        message.Write(TagEntityCullStatus);
        message.Write((byte)4);          // ToTarget
        message.Write(ChannelReliable);
        message.WriteNullable(target);
        message.WriteNullable(owner);
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    public readonly record struct SpawnRequestInfo(
        string Barcode, Vec3 Position, byte[] Rotation, uint TrackerId, bool SpawnEffect,
        byte Source);

    /// <summary>
    /// Reads a SpawnRequest. The rotation is kept as its wire bytes so the response
    /// can repeat it exactly.
    /// </summary>
    public static SpawnRequestInfo? TryReadSpawnRequest(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            reader.ReadByte(); // tag
            byte relayType = reader.ReadByte();
            reader.ReadByte(); // channel

            if (relayType != RelayTypeNone)
            {
                reader.ReadNullableByte();
            }

            reader.ReadInt32(); // payload length

            string barcode = reader.ReadString() ?? "";

            var position = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            byte[] rotation = reader.ReadRaw(RotationBytes).ToArray();
            uint trackerId = reader.ReadUInt32();

            // Live clients ask for no effect, which is what makes a reload quiet.
            // Read separately so a client that stops here still gets its spawn.
            bool spawnEffect = false;
            // Player, matching every other default here. Zero is EntitySource
            // None, which is the exact state this change exists to avoid: a
            // client only cleans a magazine up when the source says Player.
            byte source = SourcePlayer;

            try
            {
                spawnEffect = reader.ReadBool();
                source = reader.ReadByte();
            }
            catch
            {
                // Nothing after the tracker id, so take the quiet default.
            }

            return new SpawnRequestInfo(
                barcode, position, rotation, trackerId, spawnEffect, source);
        }
        catch
        {
            return null;
        }
    }

    public sealed record SpawnResponseInfo(byte OwnerId, ushort EntityId, string? Barcode, uint TrackerId);

    /// <summary>
    /// Writes a SpawnResponse exactly as LabFusion's SpawnResponseData would. Used to
    /// round-trip the layout offline; the host is the only real source of these.
    /// </summary>
    /// <param name="rotation">The seven rotation bytes from the request, passed
    /// straight through. Decoding and re-encoding them would round the value, and
    /// anything other than seven bytes would shift every field after it, so a
    /// wrong length is replaced with an upright rotation rather than written.</param>
    public static byte[] BuildSpawnResponse(byte senderSmallId, byte ownerId, ushort entityId,
        string barcode, Vec3 position, byte[]? rotation, uint trackerId,
        bool spawnEffect = true, byte source = SourcePlayer)
    {
        var payload = new FusionNetWriter(160);

        payload.Write(ownerId);
        payload.WriteUInt16(entityId);

        // SerializedSpawnData
        payload.Write(barcode);
        payload.Write(position.X);
        payload.Write(position.Y);
        payload.Write(position.Z);

        if (rotation is { Length: RotationBytes })
        {
            payload.WriteRaw(rotation);
        }
        else
        {
            WriteSerializedQuaternion(payload, Quat.Identity);
        }
        payload.WriteUInt32(trackerId);
        payload.Write(spawnEffect);
        payload.Write(source);

        var message = new FusionNetWriter(200);

        message.Write(TagSpawnResponse);
        message.Write(RelayTypeToClients);
        message.Write(ChannelReliable);
        message.WriteNullable(senderSmallId);
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    /// <summary>
    /// Reads a SpawnResponse. Also the way to learn valid barcodes: every spawn any
    /// player performs is broadcast with its barcode attached.
    /// </summary>
    /// <summary>
    /// Set to receive an explanation whenever a SpawnResponse fails to parse, with the
    /// raw bytes. Without this a bad layout just looks like "no spawns happened".
    /// </summary>
    public static Action<string>? OnParseFailure { get; set; }

    public static SpawnResponseInfo? TryReadSpawnResponse(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            if (reader.ReadByte() != TagSpawnResponse)
            {
                return null;
            }

            ReadRouteAndSender(ref reader);

            reader.ReadInt32(); // payload length

            byte ownerId = reader.ReadByte();
            ushort entityId = reader.ReadUInt16();

            string? barcode = reader.ReadString();

            // Skip the transform: 3 floats + SerializedQuaternion (3 shorts + byte).
            reader.ReadRaw(12 + 7);

            uint trackerId = reader.ReadUInt32();

            return new SpawnResponseInfo(ownerId, entityId, barcode, trackerId);
        }
        catch (Exception ex)
        {
            OnParseFailure?.Invoke(
                $"SpawnResponse не разобрался ({ex.GetType().Name}: {ex.Message})\n" +
                $"       {message.Length} байт: {Convert.ToHexString(message[..Math.Min(message.Length, 256)])}");

            return null;
        }
    }

    public const byte TagEntityPoseUpdate = 17;
    public const byte TagEntityUnqueueRequest = 13;
    public const byte TagNetworkPropCreate = 18;

    /// <summary>
    /// A client telling everyone it has networked a scene object.
    ///
    /// Hash and Index name the object within the level, the same way on every
    /// machine, which is what lets a client find its own copy of it.
    /// </summary>
    public readonly record struct PropCreate(byte OwnerSmallId, int Hash, int Index, ushort EntityId);

    /// <summary>Reads a NetworkPropCreate, or null when it does not parse.</summary>
    public static PropCreate? TryReadPropCreate(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            reader.ReadByte();                  // tag
            byte relayType = reader.ReadByte();
            reader.ReadByte();                  // channel

            if (relayType == 4)
            {
                reader.ReadNullableByte();
            }
            else if (relayType == 5)
            {
                // A length prefixed list of small ids where a target would be.
                int targets = reader.ReadInt32();

                for (int i = 0; i < targets && i < 256; i++)
                {
                    reader.ReadByte();
                }
            }

            if (relayType != 0)
            {
                reader.ReadNullableByte();      // sender
            }

            reader.ReadInt32();                 // payload length

            byte owner = reader.ReadByte();
            int hash = reader.ReadInt32();
            int index = reader.ReadInt32();

            return new PropCreate(owner, hash, index, reader.ReadUInt16());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Tells one player about a scene object somebody else already networked.
    ///
    /// Only a host replays these, so a newcomer never heard of them and went on
    /// to network the same object again under a second id. Everybody else
    /// discards that, because their copy of the object is already registered, so
    /// from then on nothing the newcomer does to it is seen and nothing anybody
    /// else does to it reaches them.
    /// </summary>
    public static byte[] BuildPropCreate(byte ownerSmallId, int hash, int index, ushort entityId)
    {
        var payload = new FusionNetWriter(16);

        payload.Write(ownerSmallId);
        payload.Write(hash);
        payload.Write(index);
        payload.WriteUInt16(entityId);

        var message = new FusionNetWriter(48);

        message.Write(TagNetworkPropCreate);
        message.Write((byte)3);                 // ToOtherClients, as the client sends it
        message.Write((byte)0);                 // Reliable
        message.WriteNullable(ownerSmallId);    // sender
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    public const byte TagPlayerMetadataResponse = 60;

    /// <summary>A player asking for one of their metadata keys to be set.</summary>
    public readonly record struct MetadataRequest(byte PlayerSmallId, string Key, string Value);

    /// <summary>Reads a PlayerMetadataRequest, or null when it does not parse.</summary>
    public static MetadataRequest? TryReadMetadataRequest(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            reader.ReadByte();                  // tag
            byte relayType = reader.ReadByte();
            reader.ReadByte();                  // channel

            if (relayType == 4)
            {
                reader.ReadNullableByte();
            }
            else if (relayType == 5)
            {
                // A length prefixed list of small ids where a target would be.
                int targets = reader.ReadInt32();

                for (int i = 0; i < targets && i < 256; i++)
                {
                    reader.ReadByte();
                }
            }

            if (relayType != 0)
            {
                reader.ReadNullableByte();      // sender
            }

            reader.ReadInt32();                 // payload length

            byte player = reader.ReadByte();    // PlayerReference is one byte
            string? key = reader.ReadString();
            string? value = reader.ReadString();

            return key == null ? null : new MetadataRequest(player, key, value ?? "");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Tells everyone a metadata key was set.
    ///
    /// The host validates that somebody may write their own keys and then sends
    /// this. Nothing did on a relay, so a value a player set never left them and
    /// anything reading it elsewhere saw nothing.
    /// </summary>
    public static byte[] BuildMetadataResponse(byte playerSmallId, string key, string value)
    {
        var payload = new FusionNetWriter(key.Length + value.Length + 32);

        payload.Write(playerSmallId);
        payload.Write(key);
        payload.Write(value);

        var message = new FusionNetWriter(key.Length + value.Length + 64);

        message.Write(TagPlayerMetadataResponse);
        message.Write((byte)2);          // ToClients
        message.Write((byte)0);          // Reliable
        message.WriteNullable((byte)0);  // sender: the server
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    public const byte TagEntityUnqueueResponse = 14;

    /// <summary>
    /// A client asking for a real id for something it has networked locally.
    /// </summary>
    /// <param name="UserSmallId">Who asked, and where the answer goes.</param>
    /// <param name="QueuedId">Their own temporary id, echoed back so they can match it.</param>
    public readonly record struct UnqueueRequest(byte UserSmallId, ushort QueuedId);

    /// <summary>Reads an EntityUnqueueRequest, or null when it does not parse.</summary>
    public static UnqueueRequest? TryReadUnqueueRequest(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            reader.ReadByte();                  // tag
            byte relayType = reader.ReadByte();
            reader.ReadByte();                  // channel

            if (relayType == 4)
            {
                reader.ReadNullableByte();      // the route's target
            }
            else if (relayType == 5)
            {
                // A length prefixed list of small ids where a target would be.
                int targets = reader.ReadInt32();

                for (int i = 0; i < targets && i < 256; i++)
                {
                    reader.ReadByte();
                }
            }

            if (relayType != 0)
            {
                reader.ReadNullableByte();      // sender
            }

            reader.ReadInt32();                 // payload length

            return new UnqueueRequest(reader.ReadByte(), reader.ReadUInt16());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Answers one, with the id the server picked.
    ///
    /// Routed to the one player who asked. A real host sends this from
    /// EntityUnqueueRequestMessage; without it the client waits for ever, the
    /// entity is never registered, and everything downstream of it silently does
    /// not happen: no NetworkPropCreate, so nobody else ever hears of the object.
    /// </summary>
    public static byte[] BuildUnqueueResponse(byte targetSmallId, ushort queuedId, ushort allocatedId)
    {
        var payload = new FusionNetWriter(8);

        payload.WriteUInt16(queuedId);
        payload.WriteUInt16(allocatedId);

        var message = new FusionNetWriter(24);

        message.Write(TagEntityUnqueueResponse);
        message.Write((byte)4);                    // ToTarget
        message.Write((byte)0);                    // Reliable
        message.WriteNullable(targetSmallId);      // the route's target, a nullable byte
        message.WriteNullable((byte)0);            // sender: the server
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    public const byte TagEntityOwnershipRequest = 15;
    public const byte TagEntityOwnershipResponse = 16;

    private const byte RelayTypeToServer = 1;

    /// <summary>
    /// Claims ownership of a world entity. The host only accepts EntityPoseUpdate from
    /// an entity's owner, so this must succeed before we can carry or throw anything.
    /// Payload is EntityPlayerData: byte PlayerID + ushort EntityID.
    /// </summary>
    public static byte[] BuildOwnershipRequest(byte senderSmallId, ushort entityId)
    {
        var payload = new FusionNetWriter(8);

        payload.Write(senderSmallId);
        payload.WriteUInt16(entityId);

        var message = new FusionNetWriter(32);

        message.Write(TagEntityOwnershipRequest);
        message.Write(RelayTypeToServer);
        message.Write(ChannelReliable);
        message.WriteNullable(senderSmallId);
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    /// <summary>
    /// Hands an entity to another player. The host echoes back whatever PlayerID the
    /// request names, so passing the host's ID gives physics authority back to it.
    /// </summary>
    public static byte[] BuildOwnershipTransfer(byte senderSmallId, byte hostSmallId, ushort entityId)
    {
        var payload = new FusionNetWriter(8);

        payload.Write(hostSmallId);
        payload.WriteUInt16(entityId);

        var message = new FusionNetWriter(32);

        message.Write(TagEntityOwnershipRequest);
        message.Write(RelayTypeToServer);
        message.Write(ChannelReliable);
        message.WriteNullable(senderSmallId);
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    /// <summary>
    /// Reads an ownership response, telling us who now owns an entity.
    /// </summary>
    public static (byte PlayerId, ushort EntityId)? TryReadOwnershipResponse(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            if (reader.ReadByte() != TagEntityOwnershipResponse)
            {
                return null;
            }

            byte relayType = reader.ReadByte();
            reader.ReadByte();

            if (relayType != RelayTypeNone)
            {
                reader.ReadNullableByte();
            }

            reader.ReadInt32();

            return (reader.ReadByte(), reader.ReadUInt16());
        }
        catch
        {
            return null;
        }
    }

    public const byte TagEntityDataRequest = 79;

    /// <summary>
    /// A client asking an entity's owner for its state. Target is who the route
    /// named and PlayerId is who is asking.
    /// </summary>
    public readonly record struct EntityDataRequest(byte? Target, byte PlayerId, ushort EntityId);

    /// <summary>Reads an EntityDataRequest, whose payload is EntityPlayerData.</summary>
    public static EntityDataRequest? TryReadEntityDataRequest(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            if (reader.ReadByte() != TagEntityDataRequest)
            {
                return null;
            }

            byte relayType = reader.ReadByte();
            reader.ReadByte(); // channel

            byte? target = null;

            if (relayType == 4) // ToTarget
            {
                target = reader.ReadNullableByte();
            }
            else if (relayType == 5) // ToTargets
            {
                reader.ReadRaw(reader.ReadInt32());
            }

            if (relayType != RelayTypeNone)
            {
                reader.ReadNullableByte(); // sender
            }

            reader.ReadInt32(); // payload length

            return new EntityDataRequest(target, reader.ReadByte(), reader.ReadUInt16());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Asks an entity's owner for its state on behalf of a player, stamped as that
    /// player. The owner answers whoever the payload names.
    /// </summary>
    public static byte[] BuildEntityDataRequest(byte requester, byte target, ushort entityId)
    {
        var payload = new FusionNetWriter(8);

        payload.Write(requester);
        payload.WriteUInt16(entityId);

        var message = new FusionNetWriter(32);

        message.Write(TagEntityDataRequest);
        message.Write((byte)4);             // ToTarget
        message.Write(ChannelReliable);
        message.WriteNullable(target);      // the route's target
        message.WriteNullable(requester);   // sender
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    /// <summary>Tells clients who owns an entity now, stamped as that owner.</summary>
    public static byte[] BuildOwnershipResponse(byte owner, ushort entityId)
    {
        var payload = new FusionNetWriter(8);

        payload.Write(owner);
        payload.WriteUInt16(entityId);

        var message = new FusionNetWriter(32);

        message.Write(TagEntityOwnershipResponse);
        message.Write(RelayTypeToClients);
        message.Write(ChannelReliable);
        message.WriteNullable(owner);
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    /// <summary>
    /// Drives a world entity we own. Velocity matters for throwing, the receiving
    /// side extrapolates from it, so a release with velocity reads as a throw.
    /// </summary>
    public static byte[] BuildEntityPoseUpdate(byte senderSmallId, ushort entityId, Vec3 position,
        Quat rotation, Vec3 velocity, Vec3 angularVelocity)
    {
        var payload = new FusionNetWriter(64);

        payload.WriteUInt16(entityId);
        payload.Write((byte)1); // one body

        FusionRigPose.WriteBodyPose(payload, position, rotation, velocity, angularVelocity);

        var message = new FusionNetWriter(96);

        message.Write(TagEntityPoseUpdate);
        message.Write(RelayTypeToOtherClients);
        message.Write(ChannelUnreliable);
        message.WriteNullable(senderSmallId);
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    /// <summary>
    /// A pose with no bodies. Fusion cannot apply it, so nothing moves, but it still
    /// restarts the half second after which a game freezes a prop it does not own.
    /// </summary>
    public static byte[] BuildEntityWakePose(byte senderSmallId, ushort entityId)
    {
        var payload = new FusionNetWriter(4);

        payload.WriteUInt16(entityId);
        payload.Write((byte)0);

        var message = new FusionNetWriter(32);

        message.Write(TagEntityPoseUpdate);
        message.Write(RelayTypeToOtherClients);
        message.Write(ChannelUnreliable);
        message.WriteNullable(senderSmallId);
        message.WriteBlock(payload.ToArray());

        return message.ToArray();
    }

    /// <summary>The entity a pose is for, whatever its bodies hold, or null.</summary>
    public static ushort? TryReadEntityPoseId(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            if (reader.ReadByte() != TagEntityPoseUpdate)
            {
                return null;
            }

            ReadRouteAndSender(ref reader);
            reader.ReadInt32();

            return reader.ReadUInt16();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Why no working game could have sent this entity pose, or null. A body is 28 bytes, and only its
    /// position, velocity and spin magnitudes are floats, so those are what can carry a NaN.
    /// </summary>
    public static string? EntityPoseProblem(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            if (reader.ReadByte() != TagEntityPoseUpdate)
            {
                return null;
            }

            ReadRouteAndSender(ref reader);
            reader.ReadInt32();
            reader.ReadUInt16();
            byte bodies = reader.ReadByte();

            for (int i = 0; i < bodies; i++)
            {
                var body = reader.ReadRaw(28);

                foreach (int at in new[] { 6, 17, 24 })
                {
                    if (!float.IsFinite(System.Buffers.Binary.BinaryPrimitives.ReadSingleBigEndian(body[at..])))
                    {
                        return "a NaN or infinite number";
                    }
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads an entity's networked pose: a ushort ID, a body count, then one
    /// BodyPose per body. Validated against a 31 byte capture (2 + 1 + 28).
    /// </summary>
    /// <returns>
    /// The rotation comes back as the seven bytes a spawn carries, not the four
    /// a pose uses, so it can be repeated to somebody joining later. Without it
    /// the catch-up sent the rotation a thing was spawned at, however it has been
    /// turned since.
    /// </returns>
    public static (ushort EntityId, Vec3 Position, Vec3 Velocity, byte[] Rotation)?
        TryReadEntityPose(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            if (reader.ReadByte() != TagEntityPoseUpdate)
            {
                return null;
            }

            ReadRouteAndSender(ref reader);

            reader.ReadInt32(); // payload length

            ushort entityId = reader.ReadUInt16();

            byte bodyCount = reader.ReadByte();

            if (bodyCount == 0)
            {
                return null;
            }

            // Only the first body is needed to locate the object.
            var body = FusionRigPose.ReadBodyPose(ref reader);

            var rotation = new FusionNetWriter(8);
            WriteSerializedQuaternion(rotation, body.Rotation);

            return (entityId, body.Position, body.Velocity, rotation.ToArray());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Every body's rotation in an entity pose, in the order the client sent them, or null.</summary>
    public static Quat[]? TryReadEntityBodyRotations(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);
            if (reader.ReadByte() != TagEntityPoseUpdate) return null;
            ReadRouteAndSender(ref reader);
            reader.ReadInt32();
            reader.ReadUInt16();
            byte count = reader.ReadByte();
            var rotations = new Quat[count];
            for (int i = 0; i < count; i++)
            {
                rotations[i] = FusionRigPose.ReadBodyPose(ref reader).Rotation;
            }
            return rotations;
        }
        catch
        {
            return null;
        }
    }

    public sealed record ConnectionResponseInfo(
        ulong PlatformID,
        byte SmallID,
        string? AvatarBarcode,
        byte[] AvatarStats,
        bool IsInitialJoin,
        IReadOnlyDictionary<string, string> Metadata);

    /// <summary>
    /// Parses a ConnectionResponse. The host sends one of these for the joining client
    /// and one for every player already present, so this yields both our assigned
    /// SmallID and real avatar proportions taken straight off the wire.
    /// </summary>
    public static ConnectionResponseInfo? TryReadConnectionResponse(ReadOnlySpan<byte> message)
    {
        try
        {
            var reader = new FusionNetReader(message);

            if (reader.ReadByte() != TagConnectionResponse)
            {
                return null;
            }

            ReadRouteAndSender(ref reader);

            reader.ReadInt32(); // payload length

            // PlayerID
            ulong platformId = reader.ReadUInt64();
            byte smallId = reader.ReadByte();

            int metadataCount = reader.ReadInt32();
            var metadata = new Dictionary<string, string>();

            for (var i = 0; i < metadataCount; i++)
            {
                string key = reader.ReadString() ?? "";
                metadata[key] = reader.ReadString() ?? "";
            }

            int equippedCount = reader.ReadInt32();

            for (var i = 0; i < equippedCount; i++)
            {
                reader.ReadString();
            }

            string? barcode = reader.ReadString();

            var stats = reader.ReadRaw(AvatarStatsSize).ToArray();

            bool isInitialJoin = reader.ReadBool();

            return new ConnectionResponseInfo(platformId, smallId, barcode, stats, isInitialJoin, metadata);
        }
        catch
        {
            return null;
        }
    }
}
