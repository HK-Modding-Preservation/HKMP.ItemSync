using Hkmp.Networking.Packet;
using Newtonsoft.Json;

namespace HkmpItemSync.Shared
{
    public enum SyncServerPacketId : byte
    {
        RoomAction,
        Event,
        BaselineHeader,
        BaselineChunk,
        BaselineFailure,
        SaveTransferHeader,
        SaveTransferChunk
    }

    public enum SyncClientPacketId : byte
    {
        RoomState,
        SnapshotHeader,
        SnapshotChunk,
        SyncEvent,
        OperationResult,
        BaselineRequest,
        RoomDirectory,
        SaveTransferRequest,
        SaveTransferHeader,
        SaveTransferChunk
    }

    public abstract class JsonPacket<T> : IPacketData
    {
        public T Data { get; set; }
        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => false;

        protected JsonPacket()
        {
        }

        protected JsonPacket(T data)
        {
            Data = data;
        }

        public virtual void WriteData(IPacket packet)
        {
            packet.Write(JsonConvert.SerializeObject(Data));
        }

        public virtual void ReadData(IPacket packet)
        {
            var json = packet.ReadString(Identifier.MaxPacketTextLength);
            if (string.IsNullOrWhiteSpace(json))
            {
                Data = default;
                return;
            }
            try
            {
                Data = JsonConvert.DeserializeObject<T>(json);
            }
            catch (JsonException)
            {
                Data = default;
                Diagnostics.ItemSyncDiagnostics.Warn("Invalid ItemSync packet for " + typeof(T).Name + ".");
            }
        }
    }

    public sealed class RoomActionPacket : JsonPacket<RoomActionDto>
    {
        public RoomActionPacket()
        {
        }

        public RoomActionPacket(RoomActionDto data) : base(data)
        {
        }
    }

    public sealed class SyncEventPacket : JsonPacket<SyncEventDto>
    {
        public SyncEventPacket()
        {
        }

        public SyncEventPacket(SyncEventDto data) : base(data)
        {
        }
    }

    public sealed class RoomStatePacket : JsonPacket<RoomInfoDto>
    {
        public RoomStatePacket()
        {
        }

        public RoomStatePacket(RoomInfoDto data) : base(data)
        {
        }
    }

    public sealed class RoomDirectoryPacket : JsonPacket<RoomDirectoryDto>
    {
        public RoomDirectoryPacket()
        {
        }

        public RoomDirectoryPacket(RoomDirectoryDto data) : base(data)
        {
        }
    }

    public sealed class OperationResultPacket : JsonPacket<OperationResultDto>
    {
        public OperationResultPacket()
        {
        }

        public OperationResultPacket(OperationResultDto data) : base(data)
        {
        }
    }

    public sealed class BaselineRequestPacket : JsonPacket<BaselineRequestDto>
    {
        public BaselineRequestPacket()
        {
        }

        public BaselineRequestPacket(BaselineRequestDto data) : base(data)
        {
        }
    }

    public sealed class SaveTransferRequestPacket : JsonPacket<SaveTransferRequestDto>
    {
        public SaveTransferRequestPacket()
        {
        }

        public SaveTransferRequestPacket(SaveTransferRequestDto data) : base(data)
        {
        }
    }

    public sealed class SaveTransferHeaderPacket : IPacketData
    {
        public string TransferId { get; set; } = string.Empty;
        public string RoomId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public int Purpose { get; set; }
        public int ChunkCount { get; set; }
        public int ByteCount { get; set; }
        public string SaveFingerprint { get; set; } = string.Empty;
        public string ArchiveSha256 { get; set; } = string.Empty;
        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => false;

        public void WriteData(IPacket packet)
        {
            packet.Write(TransferId ?? string.Empty);
            packet.Write(RoomId ?? string.Empty);
            packet.Write(SessionId ?? string.Empty);
            packet.Write(Purpose);
            packet.Write(ChunkCount);
            packet.Write(ByteCount);
            packet.Write(SaveFingerprint ?? string.Empty);
            packet.Write(ArchiveSha256 ?? string.Empty);
        }

        public void ReadData(IPacket packet)
        {
            TransferId = packet.ReadString(64);
            RoomId = packet.ReadString(64);
            SessionId = packet.ReadString(64);
            Purpose = packet.ReadInt();
            ChunkCount = packet.ReadInt();
            ByteCount = packet.ReadInt();
            SaveFingerprint = packet.ReadString(64);
            ArchiveSha256 = packet.ReadString(64);
        }
    }

    public sealed class SaveTransferChunkPacket : IPacketData
    {
        public string TransferId { get; set; } = string.Empty;
        public int Index { get; set; }
        public string Data { get; set; } = string.Empty;
        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => false;

        public void WriteData(IPacket packet)
        {
            packet.Write(TransferId ?? string.Empty);
            packet.Write(Index);
            packet.Write(Data ?? string.Empty);
        }

        public void ReadData(IPacket packet)
        {
            TransferId = packet.ReadString(64);
            Index = packet.ReadInt();
            Data = packet.ReadString(Identifier.SnapshotChunkLength + 32);
        }
    }

    public sealed class SnapshotHeaderPacket : IPacketData
    {
        public string TransferId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public int ChunkCount { get; set; }
        public int ByteCount { get; set; }
        public long Sequence { get; set; }
        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => false;

        public void WriteData(IPacket packet)
        {
            packet.Write(TransferId ?? string.Empty);
            packet.Write(SessionId ?? string.Empty);
            packet.Write(ChunkCount);
            packet.Write(ByteCount);
            packet.Write(Sequence);
        }

        public void ReadData(IPacket packet)
        {
            TransferId = packet.ReadString(64);
            SessionId = packet.ReadString(64);
            ChunkCount = packet.ReadInt();
            ByteCount = packet.ReadInt();
            Sequence = packet.ReadLong();
        }
    }

    public sealed class SnapshotChunkPacket : IPacketData
    {
        public string TransferId { get; set; } = string.Empty;
        public int Index { get; set; }
        public string Data { get; set; } = string.Empty;
        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => false;

        public void WriteData(IPacket packet)
        {
            packet.Write(TransferId ?? string.Empty);
            packet.Write(Index);
            packet.Write(Data ?? string.Empty);
        }

        public void ReadData(IPacket packet)
        {
            TransferId = packet.ReadString(64);
            Index = packet.ReadInt();
            Data = packet.ReadString(Identifier.SnapshotChunkLength + 32);
        }
    }

    public sealed class BaselineFailurePacket : JsonPacket<BaselineFailureDto>
    {
        public BaselineFailurePacket()
        {
        }

        public BaselineFailurePacket(BaselineFailureDto data) : base(data)
        {
        }
    }

    public sealed class BaselineHeaderPacket : IPacketData
    {
        public string TransferId { get; set; } = string.Empty;
        public string RoomId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public int ChunkCount { get; set; }
        public int ByteCount { get; set; }
        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => false;

        public void WriteData(IPacket packet)
        {
            packet.Write(TransferId ?? string.Empty);
            packet.Write(RoomId ?? string.Empty);
            packet.Write(SessionId ?? string.Empty);
            packet.Write(ChunkCount);
            packet.Write(ByteCount);
        }

        public void ReadData(IPacket packet)
        {
            TransferId = packet.ReadString(64);
            RoomId = packet.ReadString(64);
            SessionId = packet.ReadString(64);
            ChunkCount = packet.ReadInt();
            ByteCount = packet.ReadInt();
        }
    }

    public sealed class BaselineChunkPacket : IPacketData
    {
        public string TransferId { get; set; } = string.Empty;
        public int Index { get; set; }
        public string Data { get; set; } = string.Empty;
        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => false;

        public void WriteData(IPacket packet)
        {
            packet.Write(TransferId ?? string.Empty);
            packet.Write(Index);
            packet.Write(Data ?? string.Empty);
        }

        public void ReadData(IPacket packet)
        {
            TransferId = packet.ReadString(64);
            Index = packet.ReadInt();
            Data = packet.ReadString(Identifier.SnapshotChunkLength + 32);
        }
    }
}
