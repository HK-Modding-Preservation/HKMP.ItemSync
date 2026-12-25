using System;
using Hkmp.Api.Server;
using Hkmp.Api.Server.Networking;
using Hkmp.Networking.Packet.Data;
using HkmpItemSync.Server.Rooms;
using HkmpItemSync.Shared;
using HkmpItemSync.Diagnostics;

namespace HkmpItemSync.Server
{
    public sealed partial class SyncServerAddon : ServerAddon
    {
        private static SyncServerAddon _activeInstance;
        private IServerApi _serverApi;
        private RoomManager _rooms;
        private IServerAddonNetworkReceiver<SyncServerPacketId> _receiver;

        protected override string Name => Identifier.Name;
        protected override string Version => Identifier.Version;
        public override bool NeedsNetwork => true;

        public override void Initialize(IServerApi serverApi)
        {
            try
            {
                if (_activeInstance != null && _activeInstance != this)
                    _activeInstance.ReleaseServerResources();
                ReleaseServerResources();
                _activeInstance = this;
                _serverApi = serverApi;
                ItemSyncDiagnostics.InitializeServer(serverApi, Logger);
                var sender = serverApi.NetServer.GetNetworkSender<SyncClientPacketId>(this);
                _rooms = new RoomManager(serverApi, sender);
                _receiver = serverApi.NetServer.GetNetworkReceiver<SyncServerPacketId>(this, Instantiate);
                _receiver.RegisterPacketHandler<RoomActionPacket>(SyncServerPacketId.RoomAction, (id, packet) => _rooms?.HandleRoomAction(id, packet.Data));
                _receiver.RegisterPacketHandler<SyncEventPacket>(SyncServerPacketId.Event, (id, packet) => _rooms?.HandleEvent(id, packet.Data));
                _receiver.RegisterPacketHandler<BaselineHeaderPacket>(SyncServerPacketId.BaselineHeader, (id, packet) => _rooms?.HandleBaselineHeader(id, packet));
                _receiver.RegisterPacketHandler<BaselineChunkPacket>(SyncServerPacketId.BaselineChunk, (id, packet) => _rooms?.HandleBaselineChunk(id, packet));
                _receiver.RegisterPacketHandler<BaselineFailurePacket>(SyncServerPacketId.BaselineFailure, (id, packet) => _rooms?.HandleBaselineFailure(id, packet.Data));
                _receiver.RegisterPacketHandler<SaveTransferHeaderPacket>(SyncServerPacketId.SaveTransferHeader, (id, packet) => _rooms?.HandleSaveTransferHeader(id, packet));
                _receiver.RegisterPacketHandler<SaveTransferChunkPacket>(SyncServerPacketId.SaveTransferChunk, (id, packet) => _rooms?.HandleSaveTransferChunk(id, packet));
                serverApi.ServerManager.PlayerDisconnectEvent += _rooms.HandlePlayerDisconnect;
            }
            catch (Exception exception)
            {
                ReleaseServerResources();
                ItemSyncDiagnostics.Error("Could not initialize ItemSync server: " + exception);
                throw;
            }
        }

        internal static void Shutdown()
        {
            try
            {
                _activeInstance?.ReleaseServerResources();
            }
            finally
            {
                ItemSyncDiagnostics.Shutdown();
            }
        }

        private void ReleaseServerResources()
        {
            if (_activeInstance != this && _rooms == null && _receiver == null) return;
            try
            {
                var manager = _serverApi?.ServerManager;
                if (manager != null && _rooms != null)
                    manager.PlayerDisconnectEvent -= _rooms.HandlePlayerDisconnect;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not detach ItemSync disconnect handler: " + exception.Message);
            }
            if (_receiver != null)
            {
                foreach (SyncServerPacketId id in Enum.GetValues(typeof(SyncServerPacketId)))
                {
                    try { _receiver.DeregisterPacketHandler(id); }
                    catch (Exception exception)
                    {
                        ItemSyncDiagnostics.Warn("Could not detach ItemSync server packet " + id + ": " + exception.Message);
                    }
                }
                _receiver = null;
            }
            if (_activeInstance == this) _activeInstance = null;
            _rooms?.Dispose();
            _rooms = null;
            _serverApi = null;
        }

        private static Hkmp.Networking.Packet.IPacketData Instantiate(SyncServerPacketId packetId)
        {
            switch (packetId)
            {
                case SyncServerPacketId.RoomAction: return new RoomActionPacket();
                case SyncServerPacketId.Event: return new PacketDataCollection<SyncEventPacket>();
                case SyncServerPacketId.BaselineHeader: return new BaselineHeaderPacket();
                case SyncServerPacketId.BaselineChunk: return new PacketDataCollection<BaselineChunkPacket>();
                case SyncServerPacketId.BaselineFailure: return new BaselineFailurePacket();
                case SyncServerPacketId.SaveTransferHeader: return new SaveTransferHeaderPacket();
                case SyncServerPacketId.SaveTransferChunk: return new PacketDataCollection<SaveTransferChunkPacket>();
                default: return null;
            }
        }
    }
}
