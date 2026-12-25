using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Security.Cryptography;
using Hkmp.Api.Server;
using Hkmp.Api.Server.Networking;
using Hkmp.Networking.Packet.Data;
using HkmpItemSync.Diagnostics;
using HkmpItemSync.Shared;
using Newtonsoft.Json;

namespace HkmpItemSync.Server.Rooms
{
    internal sealed class RoomMember
    {
        public ushort PlayerId;
        public string Username;
        public byte TeamId;
        public bool Ready;
        public long JoinedOrder;
    }

    internal sealed class BaselineTransfer
    {
        public string TransferId;
        public string RoomId;
        public string SessionId;
        public int ChunkCount;
        public int ByteCount;
        public int EncodedLength;
        public readonly Dictionary<int, string> Chunks = new Dictionary<int, string>();
    }

    internal sealed class SaveUploadTransfer
    {
        public string TransferId;
        public string RoomId;
        public string SessionId;
        public SaveTransferPurpose Purpose;
        public int ChunkCount;
        public int ByteCount;
        public int EncodedLength;
        public string SaveFingerprint;
        public string ArchiveSha256;
        public readonly Dictionary<int, string> Chunks = new Dictionary<int, string>();
    }

    internal sealed class PendingSaveArchiveSend
    {
        public string TransferId;
        public string RoomId;
        public string SessionId;
        public SaveTransferPurpose Purpose;
        public int ByteCount;
        public string SaveFingerprint;
        public string ArchiveSha256;
        public string EncodedArchive;
        public int ChunkCount;
        public bool HeaderSent;
        public int NextChunkIndex;
        public int ConsecutiveFailures;
    }

    internal sealed class RoomRecord
    {
        public string RoomId;
        public string Code;
        public string Name;
        public string OwnerName;
        public string PasswordSalt = string.Empty;
        public string PasswordHash = string.Empty;
        public ushort OwnerId = ushort.MaxValue;
        public RoomStatus Status;
        public string SessionId;
        public ushort HostProgressSourcePlayerId = ushort.MaxValue;
        public string HostProgressSourceName = string.Empty;
        public long Sequence;
        public long MemberOrder;
        public long EmptySinceUtcTicks;
        public RoomSettingsDto Settings = new RoomSettingsDto();
        public string HostSaveFingerprint = string.Empty;
        public readonly Dictionary<string, string> MemberSaveFingerprints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> MemberOriginalSaveFingerprints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> MemberOriginalProfileIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<ushort, SaveUploadTransfer> SaveUploads = new Dictionary<ushort, SaveUploadTransfer>();
        public readonly Dictionary<ushort, RoomMember> Members = new Dictionary<ushort, RoomMember>();
        public readonly List<SyncEventDto> ItemHistory = new List<SyncEventDto>();
        public readonly Dictionary<string, WorldStateDto> WorldStates = new Dictionary<string, WorldStateDto>(StringComparer.Ordinal);
        public readonly HashSet<string> SeenEvents = new HashSet<string>(StringComparer.Ordinal);
        public readonly HashSet<string> SeenSingleItems = new HashSet<string>(StringComparer.Ordinal);
        public readonly HashSet<ushort> BaselineExpected = new HashSet<ushort>();
        public readonly Dictionary<ushort, RoomSnapshotDto> Baselines = new Dictionary<ushort, RoomSnapshotDto>();
        public readonly Dictionary<ushort, BaselineTransfer> BaselineTransfers = new Dictionary<ushort, BaselineTransfer>();
        public string StartingPreviousSessionId = string.Empty;
        public long StartingPreviousSequence;
        public long StartingDeadlineUtcTicks;
        public RoomStatus StartingPreviousStatus = RoomStatus.Lobby;
        public bool PersistenceDirty;
        internal readonly SessionActivityLog Activity = new SessionActivityLog();
        internal readonly HashSet<string> LoggedActions = new HashSet<string>(StringComparer.Ordinal);
        internal readonly Queue<string> LoggedOrder = new Queue<string>();
    }

    internal sealed class RoomManager : IDisposable
    {
        private const int MaximumSnapshotBytes = Identifier.MaximumSnapshotBytes;
        private const int MaximumSnapshotChunks = Identifier.MaximumSnapshotChunks;
        private const int MaximumItemHistory = 4000;
        private const int MaximumWorldStates = 2000;
        private const int MaximumAcceptedEvents = 30000;
        private const int MaximumRoomNameLength = 32;
        private const int MaximumRoomCodeLength = 10;
        private const int MaximumMembersHardLimit = 16;
        private const int MaximumRooms = 128;
        private static readonly long EmptyRoomRetentionTicks = TimeSpan.FromMinutes(30).Ticks;
        private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        private readonly object _gate = new object();
        private readonly Dictionary<string, RoomRecord> _roomsById = new Dictionary<string, RoomRecord>(StringComparer.Ordinal);
        private readonly Dictionary<string, RoomRecord> _roomsByCode = new Dictionary<string, RoomRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly RoomSettingsDto _globalSaveSettings = new RoomSettingsDto();
        private readonly Dictionary<ushort, SaveUploadTransfer> _globalSaveUploads = new Dictionary<ushort, SaveUploadTransfer>();
        private readonly Dictionary<ushort, SnapshotSend> _pendingSnapshots = new Dictionary<ushort, SnapshotSend>();
        private readonly Dictionary<ushort, PendingSaveArchiveSend> _pendingSaveArchiveSends = new Dictionary<ushort, PendingSaveArchiveSend>();
        private readonly HashSet<ushort> _compressedSaveDownloadClients = new HashSet<ushort>();
        private byte[] _globalHostSaveArchive;
        private string _globalHostSaveFingerprint = string.Empty;
        private readonly IServerApi _api;
        private readonly IServerAddonNetworkSender<SyncClientPacketId> _sender;
        private readonly RoomPersistenceService _persistence;
        private readonly Dictionary<string, string> _returnRooms = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Random _random = new Random();
        private readonly Timer _persistenceTimer;
        private readonly Timer _saveArchiveSendTimer;
        private bool _transferScheduled;
        private bool _disposed;
        private static readonly long StartingTimeoutTicks = TimeSpan.FromSeconds(60).Ticks;

        public RoomManager(IServerApi api, IServerAddonNetworkSender<SyncClientPacketId> sender)
        {
            _api = api;
            _sender = sender;
            _persistence = new RoomPersistenceService(Path.Combine(Environment.CurrentDirectory, "ItemSyncRooms"));
            if (!string.IsNullOrWhiteSpace(_persistence.StorageWarning))
                ItemSyncDiagnostics.Warn(_persistence.StorageWarning);
            ItemSyncDiagnostics.Record("ROOM.SERVER", "ROOM_STORAGE_READY", "available=" + _persistence.IsAvailable);
            _persistence.ClearAll();
            _persistenceTimer = new Timer(FlushDirtyRoomPersistence, null, 1000, Timeout.Infinite);
            _saveArchiveSendTimer = new Timer(PumpSaveArchiveChunks, null, Timeout.Infinite, Timeout.Infinite);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _persistenceTimer.Dispose();
                _saveArchiveSendTimer.Dispose();
                _pendingSnapshots.Clear();
                _pendingSaveArchiveSends.Clear();
                _compressedSaveDownloadClients.Clear();
                _globalSaveUploads.Clear();
                foreach (var room in _roomsById.Values)
                {
                    room.SaveUploads.Clear();
                    if (room.PersistenceDirty) Persist(room);
                }
            }
        }

        private void FlushDirtyRoomPersistence(object state)
        {
            lock (_gate)
            {
                if (_disposed) return;
                try
                {
                    ExpireStartingRooms();
                    foreach (var room in _roomsById.Values)
                        if (room.PersistenceDirty) Persist(room);
                }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Error("Could not update ItemSync rooms: " + exception);
                }
                finally
                {
                    if (!_disposed) _persistenceTimer.Change(1000, Timeout.Infinite);
                }
            }
        }

        private void QueuePersist(RoomRecord room)
        {
            if (room == null) return;
            room.PersistenceDirty = true;
        }

        public void HandleRoomAction(ushort playerId, RoomActionDto action)
        {
            if (action == null)
            {
                ItemSyncDiagnostics.Record("ROOM.SERVER", "ROOM_ACTION_REJECTED", "player=" + playerId + "; reason=null-action");
                SendResult(playerId, false, "Invalid room request.");
                return;
            }

            IServerPlayer player;
            if (!_api.ServerManager.TryGetPlayer(playerId, out player) || player == null)
            {
                ItemSyncDiagnostics.Record("ROOM.SERVER", "ROOM_ACTION_REJECTED", "player=" + playerId + "; reason=unknown-player");
                return;
            }
            ItemSyncDiagnostics.Record("ROOM.SERVER", "ROOM_ACTION_RECEIVED", "player=" + playerId + "; username=" + player.Username + "; action=" + action.Action + "; code=" + (action.RoomCode ?? string.Empty));

            lock (_gate)
            {
                if (_disposed) return;
                if (action.AcceptCompressedSaveDownload) _compressedSaveDownloadClients.Add(playerId);
                try
                {
                    ExpireStartingRooms();
                    PurgeExpiredRooms();
                    switch (action.Action)
                    {
                        case RoomActionKind.Create:
                            CreateRoom(player, action);
                            break;
                        case RoomActionKind.Join:
                            JoinRoom(player, action.RoomCode, action.RoomPassword, action.SaveSyncFingerprint,
                                action.ProfileId, action.RecoverySessionId, action.PersonalSaveFingerprint);
                            break;
                        case RoomActionKind.Leave:
                            LeaveRoom(playerId, true);
                            break;
                        case RoomActionKind.SetReady:
                            SetReady(player, action.Ready);
                            break;
                        case RoomActionKind.Start:
                            StartRoom(player, _globalSaveSettings.SaveSyncMode == SaveSyncMode.PersonalSave
                                ? InitialProgressPolicy.MergeProgress : InitialProgressPolicy.HostBaseline);
                            break;
                        case RoomActionKind.Stop:
                            StopRoom(player);
                            break;
                        case RoomActionKind.Close:
                            CloseRoom(player);
                            break;
                        case RoomActionKind.UpdateSettings:
                            UpdateSettings(player, action.RoomCode, action.Settings);
                            break;
                        case RoomActionKind.RequestSnapshot:
                            SendSnapshotForMember(playerId);
                            break;
                        case RoomActionKind.ListRooms:
                            SendRoomDirectory(playerId);
                            break;
                        case RoomActionKind.Refresh:
                            Refresh(player, action.RoomCode, action.RoomPassword, action.SaveSyncFingerprint,
                                action.ProfileId, action.RecoverySessionId, action.PersonalSaveFingerprint);
                            break;
                        case RoomActionKind.LockSaveBaseline:
                            SendResult(player.Id, false, "Choose Any or import a Host Shared Save in global save settings.");
                            break;
                        case RoomActionKind.PublishSaveReference:
                            RequestHostSaveUpload(player, action.RoomCode);
                            break;
                        case RoomActionKind.KickMember:
                            KickRoomMember(player, action.TargetPlayerId);
                            break;
                        default:
                            SendResult(playerId, false, "Unsupported room operation.");
                            break;
                    }
                }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Error("ItemSync room operation failed: " + exception);
                    SendResult(playerId, false, "The server could not complete the room operation.");
                }
            }
        }

        public void HandleEvent(ushort playerId, SyncEventDto incoming)
        {
            if (incoming == null)
            {
                ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_REJECTED", "player=" + playerId + "; reason=null-event");
                return;
            }
            if (!_api.ServerManager.TryGetPlayer(playerId, out var player) || player == null)
            {
                ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_REJECTED", "player=" + playerId + "; event=" + incoming.EventId + "; reason=unknown-player");
                return;
            }
            ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_RECEIVED", "player=" + playerId + "; event=" + incoming.EventId + "; category=" + incoming.Category + "; state=" + (incoming.StateId ?? incoming.ItemSyncId) + "; room=" + incoming.RoomId + "; session=" + incoming.SessionId);
            lock (_gate)
            {
                if (_disposed) return;
                var room = FindRoomForPlayer(playerId);
                if (room == null || room.Status != RoomStatus.Running || string.IsNullOrEmpty(room.SessionId))
                {
                    RejectEvent(playerId, incoming, "The ItemSync room is not running. The event was not accepted.");
                    return;
                }
                if (!string.Equals(incoming.RoomId, room.RoomId, StringComparison.Ordinal) ||
                    !string.Equals(incoming.SessionId, room.SessionId, StringComparison.Ordinal))
                {
                    RejectEvent(playerId, incoming, "The event belongs to a different ItemSync room or session.");
                    return;
                }
                var member = FindMember(room, playerId);
                if (member == null)
                {
                    RejectEvent(playerId, incoming, "You are no longer a member of this ItemSync room.");
                    return;
                }
                var teamChanged = UpdateMemberTeam(room, player);
                if (incoming.Subcategory == SyncSubcategory.None)
                    incoming.Subcategory = RoomSettingsDto.InferSubcategory(incoming.Category, incoming.ItemSyncId, incoming.StateId);
                if ((room.Settings.TeamLockEnabled && member.TeamId != room.Settings.LockedTeamId) ||
                    !room.Settings.CanReport(incoming.Category, incoming.Subcategory, incoming.ItemSyncId, incoming.StateId) || !ValidateEvent(incoming))
                {
                    var rejection = room.Settings.TeamLockEnabled && member.TeamId != room.Settings.LockedTeamId
                        ? "The room is locked to another HKMP team."
                        : !room.Settings.CanReport(incoming.Category, incoming.Subcategory, incoming.ItemSyncId, incoming.StateId)
                            ? "This synchronization category is disabled by the room settings."
                            : "The server rejected an invalid synchronization event.";
                    RejectEvent(playerId, incoming, rejection);
                    if (teamChanged) BroadcastRoomState(room);
                    return;
                }
                if (room.Settings.Scope == RoomSyncScope.TeamWithinRoom && member.TeamId == 0)
                {
                    RejectEvent(playerId, incoming, "Choose a playable HKMP team before synchronizing in this room.");
                    if (teamChanged) BroadcastRoomState(room);
                    return;
                }
                incoming.SenderId = playerId;
                incoming.SenderName = player.Username;
                incoming.SenderTeamId = room.Settings.Scope == RoomSyncScope.TeamWithinRoom ? member.TeamId : (byte)0;
                incoming.Sequence = 0;
                if (RoomSettingsDto.IsLogOnly(incoming.Category, incoming.Subcategory))
                {
                    if (room.LoggedActions.Add(incoming.EventId))
                    {
                        room.LoggedOrder.Enqueue(incoming.EventId);
                        if (room.LoggedOrder.Count > 4096) room.LoggedActions.Remove(room.LoggedOrder.Dequeue());
                        room.Activity.Append(room, incoming, member.TeamId);
                    }
                    TrySendEvent(playerId, incoming);
                    if (teamChanged) BroadcastRoomState(room);
                    return;
                }
                if (room.SeenEvents.Contains(incoming.EventId))
                {
                    ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_DUPLICATE", "player=" + playerId + "; event=" + incoming.EventId);
                    TrySendEvent(playerId, incoming);
                    if (teamChanged) BroadcastRoomState(room);
                    return;
                }
                if (room.SeenEvents.Count >= MaximumAcceptedEvents)
                {
                    ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_REJECTED", "player=" + playerId + "; event=" + incoming.EventId + "; reason=event-history-limit");
                    SendResult(playerId, false, "The room has reached its event-history limit. Start a new session to continue syncing.", false, incoming.EventId);
                    if (teamChanged) BroadcastRoomState(room);
                    return;
                }

                var eventTeamId = incoming.SenderTeamId;
                if (incoming.Category == SyncCategory.Items || incoming.Category == SyncCategory.Collectibles)
                {
                    if (incoming.Operation != SyncOperation.Grant || string.IsNullOrWhiteSpace(incoming.ItemSyncId))
                    {
                        RejectEvent(playerId, incoming, "The server rejected an item event with an invalid operation or identifier.");
                        if (teamChanged) BroadcastRoomState(room);
                        return;
                    }
                    if (string.Equals(incoming.Persistence, "Single", StringComparison.OrdinalIgnoreCase) &&
                        room.SeenSingleItems.Contains(SingleItemKey(eventTeamId, incoming.ItemSyncId)))
                    {
                        ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_DUPLICATE_SINGLE_ITEM", "player=" + playerId + "; event=" + incoming.EventId + "; item=" + incoming.ItemSyncId);
                        TrySendEvent(playerId, incoming);
                        if (teamChanged) BroadcastRoomState(room);
                        return;
                    }
                }
                else
                {
                    if (incoming.Operation != SyncOperation.SetState && incoming.Operation != SyncOperation.AddVisitFlags)
                    {
                        RejectEvent(playerId, incoming, "The server rejected an invalid world-state operation.");
                        if (teamChanged) BroadcastRoomState(room);
                        return;
                    }
                    var stateKey = StateKey(room.Settings.Scope, eventTeamId, incoming.Category, incoming.StateId);
                    if (!room.WorldStates.ContainsKey(stateKey) && room.WorldStates.Count >= MaximumWorldStates)
                    {
                        ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_REJECTED", "player=" + playerId + "; event=" + incoming.EventId + "; reason=world-state-limit");
                        SendResult(playerId, false, "The room has reached its world-state limit.", false, incoming.EventId);
                        if (teamChanged) BroadcastRoomState(room);
                        return;
                    }
                }

                if ((incoming.Category == SyncCategory.Items || incoming.Category == SyncCategory.Collectibles) && room.ItemHistory.Count >= MaximumItemHistory)
                {
                    ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_REJECTED", "player=" + playerId + "; event=" + incoming.EventId + "; reason=item-history-limit");
                    SendResult(playerId, false, "The room has reached its item-history limit.", false, incoming.EventId);
                    if (teamChanged) BroadcastRoomState(room);
                    return;
                }

                room.SeenEvents.Add(incoming.EventId);
                if ((incoming.Category == SyncCategory.Items || incoming.Category == SyncCategory.Collectibles) &&
                    string.Equals(incoming.Persistence, "Single", StringComparison.OrdinalIgnoreCase))
                {
                    room.SeenSingleItems.Add(SingleItemKey(eventTeamId, incoming.ItemSyncId));
                }

                string previousPayload = null;
                incoming.Sequence = ++room.Sequence;
                ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_ACCEPTED", "player=" + playerId + "; event=" + incoming.EventId + "; sequence=" + incoming.Sequence + "; category=" + incoming.Category + "; team=" + eventTeamId);
                if (incoming.Category == SyncCategory.Items || incoming.Category == SyncCategory.Collectibles)
                {
                    room.ItemHistory.Add(CloneEvent(incoming));
                }
                else
                {
                    var stateKey = StateKey(room.Settings.Scope, incoming.SenderTeamId, incoming.Category, incoming.StateId);
                    WorldStateDto previous;
                    var current = new WorldStateDto
                    {
                        Category = incoming.Category,
                        Subcategory = incoming.Subcategory,
                        StateId = incoming.StateId,
                        Payload = incoming.Payload,
                        Operation = incoming.Operation,
                        EventId = incoming.EventId,
                        TeamId = incoming.SenderTeamId,
                        Sequence = incoming.Sequence,
                        SenderId = playerId,
                        SenderName = player.Username
                    };
                    if (room.WorldStates.TryGetValue(stateKey, out previous))
                    {
                        previousPayload = previous.Payload;
                        current = MergeWorldState(previous, current);
                    }
                    room.WorldStates[stateKey] = current;
                }

                room.Activity.Append(room, incoming, member.TeamId, previousPayload);
                QueuePersist(room);
                var recipients = GetRecipients(room, playerId);
                ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_FANOUT",
                    "event=" + incoming.EventId + "; scope=" + room.Settings.Scope + "; senderTeam=" + incoming.SenderTeamId +
                    "; recipientCount=" + recipients.Count + "; recipients=" + string.Join(",", recipients));
                TrySendEvent(playerId, incoming);
                foreach (var recipient in recipients) TrySendEvent(recipient, incoming);
                if (teamChanged) BroadcastRoomState(room);
            }
        }

        public void HandleBaselineHeader(ushort playerId, BaselineHeaderPacket header)
        {
            ItemSyncDiagnostics.Record("SNAPSHOT.SERVER", "BASELINE_HEADER_RECEIVED", header == null ? "player=" + playerId + "; <null>" : "player=" + playerId + "; transfer=" + header.TransferId + "; chunks=" + header.ChunkCount + "; bytes=" + header.ByteCount + "; room=" + header.RoomId + "; session=" + header.SessionId);
            if (header == null || !Guid.TryParseExact(header.TransferId, "N", out _) || !_api.ServerManager.TryGetPlayer(playerId, out _))
            {
                ItemSyncDiagnostics.Record("SNAPSHOT.SERVER", "BASELINE_HEADER_REJECTED", "player=" + playerId + "; reason=invalid-header-or-player");
                return;
            }
            lock (_gate)
            {
                if (_disposed) return;
                ExpireStartingRooms();
                var room = FindRoomForPlayer(playerId);
                if (room == null || room.Status != RoomStatus.Starting || !room.BaselineExpected.Contains(playerId) ||
                    !string.Equals(header.RoomId, room.RoomId, StringComparison.Ordinal) ||
                    !string.Equals(header.SessionId, room.SessionId, StringComparison.Ordinal)) return;
                if (header.ChunkCount < 1 || header.ChunkCount > MaximumSnapshotChunks || header.ByteCount < 1 || header.ByteCount > MaximumSnapshotBytes)
                {
                    AbortStarting(room, "A participant sent an invalid initial progress snapshot header.");
                    return;
                }
                room.BaselineTransfers[playerId] = new BaselineTransfer
                {
                    TransferId = header.TransferId,
                    RoomId = header.RoomId,
                    SessionId = header.SessionId,
                    ChunkCount = header.ChunkCount,
                    ByteCount = header.ByteCount
                };
                ItemSyncDiagnostics.Record("SNAPSHOT.SERVER", "BASELINE_TRANSFER_ACCEPTED", "player=" + playerId + "; transfer=" + header.TransferId + "; chunks=" + header.ChunkCount + "; bytes=" + header.ByteCount);
            }
        }

        public void HandleBaselineChunk(ushort playerId, BaselineChunkPacket chunk)
        {
            ItemSyncDiagnostics.Record("SNAPSHOT.SERVER", "BASELINE_CHUNK_RECEIVED", chunk == null ? "player=" + playerId + "; <null>" : "player=" + playerId + "; transfer=" + chunk.TransferId + "; index=" + chunk.Index);
            lock (_gate)
            {
                if (_disposed) return;
                ExpireStartingRooms();
                var room = FindRoomForPlayer(playerId);
                if (room == null || room.Status != RoomStatus.Starting || !room.BaselineExpected.Contains(playerId)) return;
                if (chunk == null || string.IsNullOrEmpty(chunk.TransferId) || chunk.Data == null || !room.BaselineTransfers.TryGetValue(playerId, out var transfer))
                {
                    AbortStarting(room, "A participant sent an invalid initial progress snapshot chunk.");
                    return;
                }
                if (!string.Equals(transfer.RoomId, room.RoomId, StringComparison.Ordinal) || !string.Equals(transfer.SessionId, room.SessionId, StringComparison.Ordinal)) return;
                if (!string.Equals(transfer.TransferId, chunk.TransferId, StringComparison.Ordinal) || chunk.Index < 0 || chunk.Index >= transfer.ChunkCount || chunk.Data.Length > Identifier.SnapshotChunkLength + 32)
                {
                    AbortStarting(room, "A participant sent an invalid initial progress snapshot chunk.");
                    return;
                }
                if (transfer.Chunks.TryGetValue(chunk.Index, out var existingChunk))
                {
                    if (!string.Equals(existingChunk, chunk.Data, StringComparison.Ordinal))
                        AbortStarting(room, "A participant sent conflicting initial progress chunks.");
                    return;
                }
                var expectedEncodedLength = ((transfer.ByteCount + 2) / 3) * 4;
                if (transfer.EncodedLength + chunk.Data.Length > expectedEncodedLength)
                {
                    AbortStarting(room, "A participant sent an oversized initial progress snapshot.");
                    return;
                }
                room.StartingDeadlineUtcTicks = DateTime.UtcNow.Ticks + StartingTimeoutTicks;
                transfer.Chunks.Add(chunk.Index, chunk.Data);
                transfer.EncodedLength += chunk.Data.Length;
                ItemSyncDiagnostics.Record("SNAPSHOT.SERVER", "BASELINE_CHUNK_ACCEPTED", "player=" + playerId + "; transfer=" + chunk.TransferId + "; received=" + transfer.Chunks.Count + "/" + transfer.ChunkCount);
                if (transfer.Chunks.Count != transfer.ChunkCount) return;
                if (transfer.EncodedLength != expectedEncodedLength)
                {
                    AbortStarting(room, "An initial progress snapshot had an invalid encoded length.");
                    return;
                }

                try
                {
                    var encoded = new StringBuilder();
                    for (var i = 0; i < transfer.ChunkCount; i++)
                    {
                        if (!transfer.Chunks.TryGetValue(i, out var data)) return;
                        encoded.Append(data);
                    }
                    var bytes = Convert.FromBase64String(encoded.ToString());
                    if (bytes.Length != transfer.ByteCount || bytes.Length > MaximumSnapshotBytes) throw new InvalidDataException("Baseline size mismatch.");
                    var baseline = JsonConvert.DeserializeObject<RoomSnapshotDto>(Encoding.UTF8.GetString(bytes));
                    if (baseline == null || baseline.SchemaVersion != Identifier.ProtocolVersion || baseline.RoomId != room.RoomId || baseline.SessionId != room.SessionId)
                        throw new InvalidDataException("Baseline session mismatch.");
                    room.Baselines[playerId] = baseline;
                    room.BaselineTransfers.Remove(playerId);
                    ItemSyncDiagnostics.Record("SNAPSHOT.SERVER", "BASELINE_APPLIED", "player=" + playerId + "; items=" + (baseline.ItemHistory == null ? 0 : baseline.ItemHistory.Count) + "; worldStates=" + (baseline.WorldStates == null ? 0 : baseline.WorldStates.Count));
                    if (room.Baselines.Count == room.BaselineExpected.Count) CompleteStarting(room);
                }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Record("SNAPSHOT.SERVER", "BASELINE_REJECTED", "player=" + playerId + "; exception=" + exception);
                    ItemSyncDiagnostics.Warn("ItemSync rejected a baseline from player " + playerId + ": " + exception.Message);
                    AbortStarting(room, "The initial progress snapshot from " + playerId + " was invalid.");
                }
            }
        }

        public void HandleBaselineFailure(ushort playerId, BaselineFailureDto failure)
        {
            ItemSyncDiagnostics.Record("SNAPSHOT.SERVER", "BASELINE_FAILURE_RECEIVED", failure == null ? "player=" + playerId + "; <null>" : "player=" + playerId + "; room=" + failure.RoomId + "; session=" + failure.SessionId + "; message=" + failure.Message);
            if (failure == null) return;
            lock (_gate)
            {
                if (_disposed) return;
                ExpireStartingRooms();
                var room = FindRoomForPlayer(playerId);
                if (room == null || room.Status != RoomStatus.Starting || !room.BaselineExpected.Contains(playerId)) return;
                if (!string.Equals(failure.RoomId, room.RoomId, StringComparison.Ordinal) ||
                    !string.Equals(failure.SessionId, room.SessionId, StringComparison.Ordinal)) return;
                AbortStarting(room, "Initial progress collection failed: " + SafeMessage(failure.Message));
            }
        }

        public void HandleSaveTransferHeader(ushort playerId, SaveTransferHeaderPacket header)
        {
            if (header == null)
            {
                var message = "The server received an empty host-save transfer header.";
                ItemSyncDiagnostics.Record("SAVE.SERVER", "HOST_SAVE_HEADER_REJECTED",
                    "player=" + playerId + "; reason=null-header; serverVersion=" + Identifier.Version);
                ItemSyncDiagnostics.Warn(message + " playerId=" + playerId);
                SendResult(playerId, false, message);
                return;
            }
            if (!Guid.TryParseExact(header.TransferId, "N", out _))
            {
                var message = "The server rejected the host-save transfer header because its transfer ID is invalid.";
                ItemSyncDiagnostics.Record("SAVE.SERVER", "HOST_SAVE_HEADER_REJECTED",
                    "player=" + playerId + "; reason=invalid-transfer-id; serverVersion=" + Identifier.Version);
                SendResult(playerId, false, message);
                return;
            }
            if (!_api.ServerManager.TryGetPlayer(playerId, out var player) || player == null)
            {
                var message = "ItemSync received the host-save header, but HKMP could not resolve its sender. Check the server's player connection state.";
                ItemSyncDiagnostics.Record("SAVE.SERVER", "HOST_SAVE_HEADER_REJECTED",
                    "player=" + playerId + "; transfer=" + header.TransferId + "; reason=player-not-resolved; serverVersion=" + Identifier.Version);
                ItemSyncDiagnostics.Warn("ItemSync could not resolve the HKMP player for a save-transfer header; playerId=" + playerId + "; transfer=" + header.TransferId + "; serverVersion=" + Identifier.Version + ". A rejection response was attempted.");
                SendResult(playerId, false, message);
                return;
            }
            if (header.Purpose == (int)SaveTransferPurpose.HostReference)
                ItemSyncDiagnostics.Record("SAVE.SERVER", "HOST_SAVE_HEADER_RECEIVED",
                    "player=" + playerId + "; username=" + (player.Username ?? string.Empty) + "; transfer=" + header.TransferId + "; room=" + (header.RoomId ?? string.Empty) + "; chunks=" + header.ChunkCount + "; bytes=" + header.ByteCount + "; serverVersion=" + Identifier.Version);
            lock (_gate)
            {
                if (_disposed) return;
                if (header.Purpose < (int)SaveTransferPurpose.HostReference || header.Purpose > (int)SaveTransferPurpose.MemberSession)
                {
                    SendResult(playerId, false, "The save-profile transfer header was invalid or is not allowed in this room.");
                    return;
                }

                var purpose = (SaveTransferPurpose)header.Purpose;
                var isRoomlessAdminUpload = purpose == SaveTransferPurpose.HostReference &&
                    string.IsNullOrWhiteSpace(header.RoomId) && player.IsAuthorized;
                RoomRecord room;
                if (purpose == SaveTransferPurpose.HostReference)
                {
                    if (isRoomlessAdminUpload || string.IsNullOrWhiteSpace(header.RoomId) || !_roomsById.TryGetValue(header.RoomId, out room))
                        room = null;
                }
                else
                {
                    room = FindRoomForPlayer(playerId);
                }

                var expectedRoomId = room == null ? string.Empty : room.RoomId;
                var expectedSessionId = room == null ? string.Empty : room.SessionId ?? string.Empty;
                if (room == null && !isRoomlessAdminUpload ||
                    purpose == SaveTransferPurpose.MemberSession &&
                    (FindRoomForPlayer(playerId) != room ||
                     room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave) ||
                    !string.Equals(header.RoomId ?? string.Empty, expectedRoomId, StringComparison.Ordinal) ||
                    !string.Equals(header.SessionId ?? string.Empty, expectedSessionId, StringComparison.Ordinal) ||
                    !IsValidFingerprint(header.SaveFingerprint) || !IsValidFingerprint(header.ArchiveSha256) ||
                    header.ByteCount < 1 || header.ByteCount > Identifier.MaximumSaveArchiveBytes ||
                    header.ChunkCount > Identifier.MaximumSaveTransferChunks ||
                    !Identifier.IsValidSaveTransferChunkCount(header.ByteCount, header.ChunkCount))
                {
                    if (purpose == SaveTransferPurpose.HostReference)
                        ItemSyncDiagnostics.Record("SAVE.SERVER", "HOST_SAVE_HEADER_REJECTED",
                            "player=" + playerId + "; transfer=" + header.TransferId + "; reason=invalid-header-room-session-or-policy; serverVersion=" + Identifier.Version);
                    SendResult(playerId, false, "The save-profile transfer header was invalid or is not allowed in this room.");
                    return;
                }

                if (purpose == SaveTransferPurpose.HostReference &&
                    (room == null ? !isRoomlessAdminUpload : !CanManageRoom(player, room)))
                {
                    ItemSyncDiagnostics.Record("SAVE.SERVER", "HOST_SAVE_HEADER_REJECTED",
                        "player=" + playerId + "; transfer=" + header.TransferId + "; reason=permission; serverVersion=" + Identifier.Version);
                    SendResult(playerId, false, "Only the room owner or an authorized server administrator can publish the shared save.");
                    return;
                }
                if (purpose == SaveTransferPurpose.HostReference && HasActiveRoomSession())
                {
                    ItemSyncDiagnostics.Record("SAVE.SERVER", "HOST_SAVE_HEADER_REJECTED",
                        "player=" + playerId + "; transfer=" + header.TransferId + "; reason=active-room-session; serverVersion=" + Identifier.Version);
                    SendResult(playerId, false, "The shared save cannot be replaced while any room session is active or starting.");
                    return;
                }

                var transfer = new SaveUploadTransfer
                {
                    TransferId = header.TransferId,
                    RoomId = header.RoomId ?? string.Empty,
                    SessionId = header.SessionId ?? string.Empty,
                    Purpose = purpose,
                    ChunkCount = header.ChunkCount,
                    ByteCount = header.ByteCount,
                    SaveFingerprint = header.SaveFingerprint,
                    ArchiveSha256 = header.ArchiveSha256
                };
                if (room == null) _globalSaveUploads[playerId] = transfer;
                else room.SaveUploads[playerId] = transfer;

                if (purpose == SaveTransferPurpose.HostReference)
                {
                    ItemSyncDiagnostics.Record("SAVE.SERVER", "HOST_SAVE_HEADER_ACCEPTED",
                        "player=" + playerId + "; transfer=" + transfer.TransferId + "; chunks=" + transfer.ChunkCount + "; bytes=" + transfer.ByteCount + "; serverVersion=" + Identifier.Version);
                    var acknowledgementSent = SendResult(playerId, true, "HOST_SAVE_UPLOAD_READY:" + transfer.TransferId);
                    ItemSyncDiagnostics.Record("SAVE.SERVER", acknowledgementSent ? "HOST_SAVE_HEADER_ACK_QUEUED" : "HOST_SAVE_HEADER_ACK_SEND_FAILED",
                        "player=" + playerId + "; transfer=" + transfer.TransferId + "; serverVersion=" + Identifier.Version);
                }
            }
        }

        public void HandleSaveTransferChunk(ushort playerId, SaveTransferChunkPacket chunk)
        {
            if (chunk == null || string.IsNullOrEmpty(chunk.TransferId) || chunk.Data == null) return;
            lock (_gate)
            {
                if (_disposed) return;
                var room = _roomsById.Values.FirstOrDefault(candidate =>
                    candidate.SaveUploads.TryGetValue(playerId, out var pendingTransfer) &&
                    string.Equals(pendingTransfer.TransferId, chunk.TransferId, StringComparison.Ordinal));
                SaveUploadTransfer transfer;
                var isGlobalUpload = room == null;
                if (isGlobalUpload)
                {
                    if (!_globalSaveUploads.TryGetValue(playerId, out transfer) ||
                        !string.Equals(transfer.TransferId, chunk.TransferId, StringComparison.Ordinal)) return;
                }
                else if (!room.SaveUploads.TryGetValue(playerId, out transfer))
                {
                    return;
                }

                if (transfer.Purpose == SaveTransferPurpose.HostReference &&
                    (!_api.ServerManager.TryGetPlayer(playerId, out var uploader) || uploader == null ||
                     (room == null ? !uploader.IsAuthorized : !CanManageRoom(uploader, room))))
                {
                    if (isGlobalUpload) _globalSaveUploads.Remove(playerId);
                    else room.SaveUploads.Remove(playerId);
                    SendResult(playerId, false, "Only the room owner or an authorized server administrator can publish the shared save.");
                    return;
                }
                if (transfer.Purpose == SaveTransferPurpose.MemberSession && FindRoomForPlayer(playerId) != room)
                {
                    room.SaveUploads.Remove(playerId);
                    return;
                }
                if (transfer.Purpose == SaveTransferPurpose.HostReference && HasActiveRoomSession())
                {
                    if (isGlobalUpload) _globalSaveUploads.Remove(playerId);
                    else room.SaveUploads.Remove(playerId);
                    SendResult(playerId, false, "A room session started before the global host save upload completed. Publish it again after stopping every room session.");
                    return;
                }
                if (transfer.Purpose == SaveTransferPurpose.MemberSession &&
                    room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave)
                {
                    room.SaveUploads.Remove(playerId);
                    SendResult(playerId, false, "Save archives are only available in Host Shared Save mode.");
                    return;
                }

                var expectedRoomId = room == null ? string.Empty : room.RoomId;
                var expectedSessionId = room == null ? string.Empty : room.SessionId ?? string.Empty;
                if (!string.Equals(transfer.TransferId, chunk.TransferId, StringComparison.Ordinal) ||
                    !string.Equals(transfer.RoomId, expectedRoomId, StringComparison.Ordinal) ||
                    !string.Equals(transfer.SessionId, expectedSessionId, StringComparison.Ordinal) ||
                    chunk.Index < 0 || chunk.Index >= transfer.ChunkCount || chunk.Data.Length > Identifier.SnapshotChunkLength)
                {
                    if (isGlobalUpload) _globalSaveUploads.Remove(playerId);
                    else room.SaveUploads.Remove(playerId);
                    SendResult(playerId, false, "The save-profile transfer contained an invalid chunk.");
                    return;
                }

                if (transfer.Chunks.TryGetValue(chunk.Index, out var previousChunk))
                {
                    if (!string.Equals(previousChunk, chunk.Data, StringComparison.Ordinal))
                    {
                        if (isGlobalUpload) _globalSaveUploads.Remove(playerId);
                        else room.SaveUploads.Remove(playerId);
                        SendResult(playerId, false, "The save-profile transfer contained conflicting chunks.");
                    }
                    return;
                }

                var encodedLength = ((transfer.ByteCount + 2) / 3) * 4;
                if (transfer.EncodedLength + chunk.Data.Length > encodedLength)
                {
                    if (isGlobalUpload) _globalSaveUploads.Remove(playerId);
                    else room.SaveUploads.Remove(playerId);
                    SendResult(playerId, false, "The save-profile transfer exceeded its declared size.");
                    return;
                }
                transfer.Chunks.Add(chunk.Index, chunk.Data);
                transfer.EncodedLength += chunk.Data.Length;
                if (transfer.Purpose == SaveTransferPurpose.HostReference && transfer.Chunks.Count % 32 == 0)
                    ItemSyncDiagnostics.Record("SAVE.SERVER", "HOST_SAVE_CHUNK_PROGRESS",
                        "player=" + playerId + "; transfer=" + transfer.TransferId +
                        "; received=" + transfer.Chunks.Count + "; total=" + transfer.ChunkCount);
                if (transfer.Chunks.Count != transfer.ChunkCount) return;
                if (isGlobalUpload) _globalSaveUploads.Remove(playerId);
                else room.SaveUploads.Remove(playerId);

                try
                {
                    if (transfer.EncodedLength != encodedLength) throw new InvalidDataException("The encoded save length did not match the header.");
                    var encoded = new StringBuilder(encodedLength);
                    for (var index = 0; index < transfer.ChunkCount; index++)
                    {
                        if (!transfer.Chunks.TryGetValue(index, out var part)) throw new InvalidDataException("A save-profile chunk was missing.");
                        encoded.Append(part);
                    }
                    var archive = Convert.FromBase64String(encoded.ToString());
                    if (archive.Length != transfer.ByteCount || archive.Length > Identifier.MaximumSaveArchiveBytes ||
                        !string.Equals(ComputeSha256(archive), transfer.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The save-profile archive failed its size or SHA-256 integrity check.");
                    var archiveFingerprint = ComputeSaveArchiveFingerprint(archive);
                    if (!string.Equals(archiveFingerprint, transfer.SaveFingerprint, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The save-profile fingerprint did not match the transferred .dat and modded sidecar files.");

                    if (transfer.Purpose == SaveTransferPurpose.HostReference)
                    {
                        var affectedRooms = _roomsById.Values.ToList();
                        foreach (var targetRoom in affectedRooms)
                            _persistence.SaveSaveArchive(targetRoom.RoomId, string.Empty, archive);

                        _globalHostSaveArchive = (byte[])archive.Clone();
                        _globalHostSaveFingerprint = transfer.SaveFingerprint;
                        _globalSaveSettings.SaveSyncMode = SaveSyncMode.HostSharedSave;
                        foreach (var targetRoom in affectedRooms)
                        {
                            targetRoom.Settings.SaveSyncMode = SaveSyncMode.HostSharedSave;
                            targetRoom.HostSaveFingerprint = _globalHostSaveFingerprint;
                            targetRoom.MemberSaveFingerprints.Clear();
                            foreach (var member in targetRoom.Members.Values.ToList())
                                EnsureMemberSaveCheckpoint(targetRoom, member.Username, archive, targetRoom.HostSaveFingerprint, true);
                            Persist(targetRoom);
                        }
                        foreach (var targetRoom in affectedRooms)
                            BroadcastRoomState(targetRoom);
                        foreach (var targetRoom in affectedRooms)
                        {
                            foreach (var member in targetRoom.Members.Values.Where(member => member.PlayerId != playerId).ToList())
                                SendSaveArchive(member.PlayerId, targetRoom, archive, SaveTransferPurpose.HostReference, targetRoom.HostSaveFingerprint);
                        }
                        var publicationAcknowledgementSent = SendResult(playerId, true, "The shared save profile was published to all rooms.");
                        ItemSyncDiagnostics.Record("SAVE.SERVER", "HOST_SAVE_ARCHIVE_PUBLISHED",
                            "player=" + playerId + "; transfer=" + transfer.TransferId + "; rooms=" + affectedRooms.Count +
                            "; responseQueued=" + publicationAcknowledgementSent + "; serverVersion=" + Identifier.Version);
                        SendRoomDirectory(playerId);
                        return;
                    }

                    if (!_api.ServerManager.TryGetPlayer(playerId, out var currentUploader) || currentUploader == null) return;
                    var memberKey = MemberSaveKey(currentUploader.Username);
                    _persistence.SaveSaveArchive(room.RoomId, memberKey, archive);
                    room.MemberSaveFingerprints[memberKey] = transfer.SaveFingerprint;
                    Persist(room);
                    SendResult(playerId, true, "Your room-specific save progress was checkpointed.");
                    BroadcastRoomState(room);
                }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Warn("ItemSync rejected a save-profile archive from player " + playerId + ": " + exception.GetBaseException().Message);
                    SendResult(playerId, false, "The save-profile archive could not be stored: " + exception.GetBaseException().Message);
                }
            }
        }

        private void RequestHostSaveUpload(IServerPlayer player, string roomCode)
        {
            var room = string.IsNullOrWhiteSpace(roomCode)
                ? FindRoomForPlayer(player.Id)
                : _roomsByCode.TryGetValue(roomCode.Trim(), out var selectedRoom) ? selectedRoom : null;
            if (room == null || !CanManageRoom(player, room))
            {
                SendResult(player.Id, false, "Only the room owner or an authorized server administrator can publish a shared save profile.");
                return;
            }
            if (HasActiveRoomSession())
            {
                SendResult(player.Id, false, "Stop every room session before replacing the global shared save profile.");
                return;
            }
            SendSaveTransferRequest(player.Id, room, SaveTransferPurpose.HostReference);
        }

        private void SendSaveTransferRequest(ushort playerId, RoomRecord room, SaveTransferPurpose purpose)
        {
            if (room == null) return;
            TrySend(SyncClientPacketId.SaveTransferRequest, new SaveTransferRequestPacket(new SaveTransferRequestDto
            {
                RoomId = room.RoomId,
                SessionId = room.SessionId ?? string.Empty,
                Purpose = purpose
            }), playerId);
        }

        private void EnsureMemberSaveCheckpoint(RoomRecord room, string username, byte[] initialArchive, string fingerprint, bool replaceExisting = false)
        {
            if (room == null || initialArchive == null || initialArchive.Length == 0 || !IsValidFingerprint(fingerprint)) return;
            var memberKey = MemberSaveKey(username);
            if (!replaceExisting && _persistence.HasSaveArchive(room.RoomId, memberKey) &&
                room.MemberSaveFingerprints.TryGetValue(memberKey, out var existingFingerprint) &&
                IsValidFingerprint(existingFingerprint)) return;

            try
            {
                _persistence.SaveSaveArchive(room.RoomId, memberKey, initialArchive);
                room.MemberSaveFingerprints[memberKey] = fingerprint;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not initialize the room save checkpoint for " + (username ?? "a participant") + ": " + exception.GetBaseException().Message);
            }
        }

        private void EnsureSharedMemberSaveCheckpoint(RoomRecord room, string username, byte[] archive, string fingerprint)
        {
            if (room == null || room.Settings == null || room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave) return;
            EnsureMemberSaveCheckpoint(room, username, archive, fingerprint);
        }

        private byte[] GetRoomHostSaveArchive(RoomRecord room)
        {
            if (!IsValidFingerprint(room.HostSaveFingerprint)) return null;
            if (_globalHostSaveArchive != null && string.Equals(room.HostSaveFingerprint, _globalHostSaveFingerprint, StringComparison.OrdinalIgnoreCase))
                return _globalHostSaveArchive;
            return _persistence.LoadSaveArchive(room.RoomId, string.Empty);
        }

        private void SendSaveArchiveToMember(ushort playerId, RoomRecord room)
        {
            if (room == null || !_api.ServerManager.TryGetPlayer(playerId, out var player) || player == null) return;
            var memberKey = MemberSaveKey(player.Username);
            var memberArchive = _persistence.LoadSaveArchive(room.RoomId, memberKey);
            if (memberArchive != null && memberArchive.Length > 0 &&
                room.MemberSaveFingerprints.TryGetValue(memberKey, out var memberFingerprint) && IsValidFingerprint(memberFingerprint))
            {
                ItemSyncDiagnostics.Record("SAVE.SERVER", "SAVE_ARCHIVE_OFFERED",
                    "player=" + playerId + "; username=" + player.Username + "; room=" + room.RoomId +
                    "; purpose=MemberSession; source=member-checkpoint; bytes=" + memberArchive.Length);
                SendSaveArchive(playerId, room, memberArchive, SaveTransferPurpose.MemberSession, memberFingerprint);
                return;
            }

            if (room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave)
                return;

            var hostArchive = GetRoomHostSaveArchive(room);
            if (hostArchive != null && hostArchive.Length > 0 && IsValidFingerprint(room.HostSaveFingerprint))
            {
                ItemSyncDiagnostics.Record("SAVE.SERVER", "SAVE_ARCHIVE_OFFERED",
                    "player=" + playerId + "; username=" + player.Username + "; room=" + room.RoomId +
                    "; purpose=HostReference; source=host-archive; bytes=" + hostArchive.Length);
                SendSaveArchive(playerId, room, hostArchive, SaveTransferPurpose.HostReference, room.HostSaveFingerprint);
                return;
            }

            ItemSyncDiagnostics.Record("SAVE.SERVER", "SAVE_ARCHIVE_UNAVAILABLE",
                "player=" + playerId + "; username=" + player.Username + "; room=" + room.RoomId +
                "; memberArchive=" + (memberArchive != null) + "; hostArchive=" + (hostArchive != null));
            if (CanManageRoom(player, room))
                SendSaveTransferRequest(playerId, room, SaveTransferPurpose.HostReference);
            else
            {
                var host = room.Members.Values.FirstOrDefault(member => member.PlayerId == room.OwnerId);
                if (host != null) SendSaveTransferRequest(host.PlayerId, room, SaveTransferPurpose.HostReference);
                SendResult(playerId, false, "The room's shared save is not available yet. The host has been asked to publish it.");
            }
        }

        private bool CanSendHostSave(IServerPlayer player)
        {
            return player != null && _globalHostSaveArchive != null && IsValidFingerprint(_globalHostSaveFingerprint) &&
                _globalSaveSettings.SaveSyncMode != SaveSyncMode.PersonalSave &&
                (player.IsAuthorized || !_roomsById.Values.Any(room => room.Status != RoomStatus.Closed) ||
                 _roomsById.Values.Any(room => room.Status != RoomStatus.Closed && string.IsNullOrEmpty(room.PasswordHash)));
        }

        private void SendSaveArchive(ushort playerId, RoomRecord room, byte[] archive, SaveTransferPurpose purpose, string fingerprint)
        {
            if (room != null)
                SendSaveArchive(playerId, room.RoomId, room.SessionId ?? string.Empty, archive, purpose, fingerprint);
        }

        private void SendSaveArchive(ushort playerId, string roomId, string sessionId, byte[] archive,
            SaveTransferPurpose purpose, string fingerprint)
        {
            if (archive == null || archive.Length == 0 || archive.Length > Identifier.MaximumSaveArchiveBytes) return;
            lock (_gate)
            {
                if (_disposed) return;
                if (_pendingSaveArchiveSends.TryGetValue(playerId, out var pending) &&
                    pending.RoomId == roomId && pending.SessionId == sessionId &&
                    pending.Purpose == purpose && pending.SaveFingerprint == fingerprint) return;
                var payload = SaveArchiveTransport.EncodeDownload(archive, _compressedSaveDownloadClients.Contains(playerId));
                var encoded = Convert.ToBase64String(payload);
                var chunkCount = (encoded.Length + Identifier.SaveTransferChunkLength - 1) / Identifier.SaveTransferChunkLength;
                if (chunkCount < 1 || chunkCount > Identifier.MaximumSaveTransferChunks ||
                    !Identifier.IsValidSaveTransferChunkCount(payload.Length, chunkCount)) return;
                var transfer = new PendingSaveArchiveSend
                {
                    TransferId = Guid.NewGuid().ToString("N"),
                    RoomId = roomId,
                    SessionId = sessionId,
                    Purpose = purpose,
                    ByteCount = payload.Length,
                    SaveFingerprint = fingerprint ?? string.Empty,
                    ArchiveSha256 = ComputeSha256(payload),
                    EncodedArchive = encoded,
                    ChunkCount = chunkCount
                };
                _pendingSaveArchiveSends[playerId] = transfer;
                ScheduleTransfers();
                ItemSyncDiagnostics.Record("SAVE.SERVER", "SAVE_ARCHIVE_SEND_QUEUED",
                    "player=" + playerId + "; transfer=" + transfer.TransferId + "; purpose=" + purpose +
                    "; chunks=" + chunkCount + "; bytes=" + payload.Length + "; archiveBytes=" + archive.Length);
            }
        }

        private void ScheduleTransfers()
        {
            if (_disposed || _transferScheduled || (_pendingSaveArchiveSends.Count == 0 && _pendingSnapshots.Count == 0)) return;
            _transferScheduled = true;
            _saveArchiveSendTimer.Change(Identifier.TransferIntervalMilliseconds, Timeout.Infinite);
        }

        private void PumpSaveArchiveChunks(object state)
        {
            lock (_gate)
            {
                if (_disposed) return;
                try
                {
                    SendPendingChunks();
                }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Error("Could not send ItemSync chunks: " + exception);
                }
                finally
                {
                    _transferScheduled = false;
                    ScheduleTransfers();
                }
            }
        }

        private void SendPendingChunks()
        {
            foreach (var playerId in _pendingSnapshots.Keys.ToList())
            {
                if (!_pendingSnapshots.TryGetValue(playerId, out var transfer)) continue;
                if (!_roomsById.TryGetValue(transfer.RoomId, out var room) || room.Status != RoomStatus.Running ||
                    room.SessionId != transfer.SessionId || !room.Members.ContainsKey(playerId) ||
                    !TrySendCollection(SyncClientPacketId.SnapshotChunk, new SnapshotChunkPacket
                    {
                        TransferId = transfer.TransferId,
                        Index = transfer.Index,
                        Data = transfer.CurrentChunk()
                    }, playerId) || !transfer.Advance())
                    _pendingSnapshots.Remove(playerId);
            }
            foreach (var playerId in _pendingSaveArchiveSends.Keys.ToList())
            {
                if (!_pendingSaveArchiveSends.TryGetValue(playerId, out var transfer)) continue;
                var allowed = transfer.RoomId == Guid.Empty.ToString("N")
                    ? _api.ServerManager.TryGetPlayer(playerId, out var player) && CanSendHostSave(player) &&
                      transfer.SaveFingerprint == _globalHostSaveFingerprint && FindRoomForPlayer(playerId) == null
                    : _roomsById.TryGetValue(transfer.RoomId, out var room) && room.Members.ContainsKey(playerId) &&
                      (room.SessionId ?? string.Empty) == transfer.SessionId;
                if (!allowed)
                {
                    _pendingSaveArchiveSends.Remove(playerId);
                    continue;
                }

                var sent = transfer.HeaderSent
                    ? transfer.NextChunkIndex < transfer.ChunkCount && TrySendCollection(
                        SyncClientPacketId.SaveTransferChunk,
                        new SaveTransferChunkPacket
                        {
                            TransferId = transfer.TransferId,
                            Index = transfer.NextChunkIndex,
                            Data = transfer.EncodedArchive.Substring(
                                transfer.NextChunkIndex * Identifier.SaveTransferChunkLength,
                                Math.Min(Identifier.SaveTransferChunkLength,
                                    transfer.EncodedArchive.Length - transfer.NextChunkIndex * Identifier.SaveTransferChunkLength))
                        }, playerId)
                    : TrySend(SyncClientPacketId.SaveTransferHeader, new SaveTransferHeaderPacket
                    {
                        TransferId = transfer.TransferId,
                        RoomId = transfer.RoomId,
                        SessionId = transfer.SessionId,
                        Purpose = (int)transfer.Purpose,
                        ChunkCount = transfer.ChunkCount,
                        ByteCount = transfer.ByteCount,
                        SaveFingerprint = transfer.SaveFingerprint,
                        ArchiveSha256 = transfer.ArchiveSha256
                    }, playerId);

                if (!sent)
                {
                    transfer.ConsecutiveFailures++;
                    if (transfer.ConsecutiveFailures >= 4)
                    {
                        _pendingSaveArchiveSends.Remove(playerId);
                        ItemSyncDiagnostics.Record("SAVE.SERVER", "SAVE_ARCHIVE_SEND_ABORTED",
                            "player=" + playerId + "; transfer=" + transfer.TransferId +
                            "; stage=" + (transfer.HeaderSent ? "chunk" : "header") +
                            "; index=" + transfer.NextChunkIndex + "; attempts=" + transfer.ConsecutiveFailures);
                        SendResult(playerId, false, "The shared save archive could not be sent. Check the connection and rejoin the room.");
                    }
                }
                else
                {
                    transfer.ConsecutiveFailures = 0;
                    if (!transfer.HeaderSent)
                    {
                        transfer.HeaderSent = true;
                        ItemSyncDiagnostics.Record("SAVE.SERVER", "SAVE_ARCHIVE_HEADER_SENT",
                            "player=" + playerId + "; transfer=" + transfer.TransferId + "; chunks=" + transfer.ChunkCount);
                    }
                    else
                    {
                        transfer.NextChunkIndex++;
                        if (transfer.NextChunkIndex == transfer.ChunkCount)
                        {
                            _pendingSaveArchiveSends.Remove(playerId);
                            ItemSyncDiagnostics.Record("SAVE.SERVER", "SAVE_ARCHIVE_CHUNKS_SENT",
                                "player=" + playerId + "; transfer=" + transfer.TransferId +
                                "; chunks=" + transfer.ChunkCount + "; bytes=" + transfer.ByteCount);
                        }
                        else if (transfer.NextChunkIndex % 32 == 0)
                        {
                            ItemSyncDiagnostics.Record("SAVE.SERVER", "SAVE_ARCHIVE_CHUNK_PROGRESS",
                                "player=" + playerId + "; transfer=" + transfer.TransferId +
                                "; sent=" + transfer.NextChunkIndex + "; total=" + transfer.ChunkCount);
                        }
                    }
                }
            }
        }

        private bool IsSessionSaveAllowed(RoomRecord room, string username, out string message)
        {
            message = string.Empty;
            if (room == null || room.Settings == null || room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave) return true;

            var memberKey = MemberSaveKey(username);
            var hasMemberArchive = room.MemberSaveFingerprints.TryGetValue(memberKey, out var memberFingerprint) &&
                IsValidFingerprint(memberFingerprint) && _persistence.HasSaveArchive(room.RoomId, memberKey);
            var hasHostArchive = IsValidFingerprint(room.HostSaveFingerprint) &&
                (_persistence.HasSaveArchive(room.RoomId, string.Empty) ||
                 _globalHostSaveArchive != null && string.Equals(room.HostSaveFingerprint, _globalHostSaveFingerprint, StringComparison.OrdinalIgnoreCase));
            if (!hasMemberArchive && !hasHostArchive)
            {
                message = "This room uses a shared save, but no valid server-side save archive is available for this participant or the host.";
                ItemSyncDiagnostics.Record("SAVE.SERVER", "SHARED_SAVE_ADMISSION_REJECTED",
                    "room=" + room.RoomId + "; username=" + (username ?? string.Empty) +
                    "; memberArchive=false; hostArchive=false; mode=" + room.Settings.SaveSyncMode);
                return false;
            }

            ItemSyncDiagnostics.Record("SAVE.SERVER", "SHARED_SAVE_ADMISSION_ALLOWED",
                "room=" + room.RoomId + "; username=" + (username ?? string.Empty) +
                "; source=" + (hasMemberArchive ? "member-checkpoint" : "host-archive") +
                "; memberArchive=" + hasMemberArchive + "; hostArchive=" + hasHostArchive +
                "; mode=" + room.Settings.SaveSyncMode);
            return true;
        }

        private static string MemberSaveKey(string username)
        {
            var normalized = (username ?? string.Empty).Trim().ToUpperInvariant();
            return ComputeSha256(Encoding.UTF8.GetBytes(normalized));
        }

        private static string ComputeSaveArchiveFingerprint(byte[] archive)
        {
            if (archive == null || archive.Length < 24 || archive.Length > Identifier.MaximumSaveArchiveBytes)
                throw new InvalidDataException("The save-profile archive size is invalid.");

            using (var source = new MemoryStream(archive, false))
            using (var reader = new BinaryReader(source, Encoding.UTF8, true))
            {
                var magic = reader.ReadBytes(Encoding.ASCII.GetByteCount(Identifier.SaveProfileArchiveMagic));
                if (!string.Equals(Encoding.ASCII.GetString(magic), Identifier.SaveProfileArchiveMagic, StringComparison.Ordinal) ||
                    reader.ReadInt32() != Identifier.SaveProfileArchiveVersion)
                    throw new InvalidDataException("The save-profile archive format is not supported.");

                var sourceProfileId = reader.ReadInt32();
                var saveLength = reader.ReadInt32();
                var moddedLength = reader.ReadInt32();
                if (sourceProfileId < 0 || sourceProfileId > Identifier.MaximumProfileIndex || saveLength <= 0 || saveLength > Identifier.MaximumSaveArchiveFileBytes ||
                    moddedLength < 0 || moddedLength > Identifier.MaximumSaveArchiveFileBytes ||
                    saveLength + (long)moddedLength != source.Length - source.Position)
                    throw new InvalidDataException("The save-profile archive contains invalid file lengths.");

                var saveBytes = reader.ReadBytes(saveLength);
                var moddedBytes = reader.ReadBytes(moddedLength);
                if (saveBytes.Length != saveLength || moddedBytes.Length != moddedLength || source.Position != source.Length)
                    throw new InvalidDataException("The save-profile archive is incomplete.");

                using (var canonical = new MemoryStream())
                using (var writer = new BinaryWriter(canonical, Encoding.UTF8, true))
                {
                    writer.Write(saveBytes.Length);
                    writer.Write(moddedBytes.Length);
                    writer.Write(saveBytes);
                    writer.Write(moddedBytes);
                    writer.Flush();
                    return ComputeSha256(canonical.ToArray());
                }
            }
        }

        private static string ComputeSha256(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(bytes).Select(value => value.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
        }

        private void AbortStarting(RoomRecord room, string message)
        {
            if (room == null || room.Status != RoomStatus.Starting) return;
            RestoreStartingState(room);
            foreach (var member in room.Members.Values) member.Ready = false;
            Persist(room);
            BroadcastRoomState(room);
            foreach (var member in room.Members.Values) SendResult(member.PlayerId, false, message);
        }

        private static string SafeMessage(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return "A participant could not produce a snapshot.";
            var normalized = message.Trim();
            return normalized.Length > 180 ? normalized.Substring(0, 180) : normalized;
        }

        public void HandlePlayerDisconnect(IServerPlayer player)
        {
            if (player == null) return;
            lock (_gate)
            {
                if (_disposed) return;
                _compressedSaveDownloadClients.Remove(player.Id);
                _globalSaveUploads.Remove(player.Id);
                foreach (var room in _roomsById.Values) room.SaveUploads.Remove(player.Id);
                var previous = FindRoomForPlayer(player.Id);
                if (previous != null && previous.Members.TryGetValue(player.Id, out var member))
                    _returnRooms[MemberSaveKey(member.Username)] = previous.RoomId;
                LeaveRoom(player.Id, false);
            }
        }

        private void CreateRoom(IServerPlayer player, RoomActionDto action)
        {
            if (_roomsById.Count >= MaximumRooms)
            {
                SendResult(player.Id, false, "This server has reached its room limit. Try again after an inactive room expires.");
                return;
            }
            if (FindRoomForPlayer(player.Id) != null)
            {
                SendResult(player.Id, false, "Leave your current room before creating another.");
                return;
            }
            var name = (action.RoomName ?? string.Empty).Trim();
            if (name.Length == 0) name = player.Username + "'s Room";
            if (name.Length > MaximumRoomNameLength)
            {
                SendResult(player.Id, false, "Room name is too long.");
                return;
            }

            var code = string.IsNullOrWhiteSpace(action.RoomCode) ? GenerateRoomCode() : NormalizeRoomCode(action.RoomCode);
            if (!IsValidRoomCode(code))
            {
                SendResult(player.Id, false, "Room code must contain 4 to 10 letters or digits.");
                return;
            }
            if (_roomsByCode.ContainsKey(code))
            {
                SendResult(player.Id, false, "That room code is already in use.");
                return;
            }

            var room = new RoomRecord
            {
                RoomId = Guid.NewGuid().ToString("N"),
                Code = code,
                Name = name,
                OwnerName = player.Username,
                OwnerId = player.Id,
                HostProgressSourcePlayerId = player.Id,
                HostProgressSourceName = player.Username ?? string.Empty,
                Status = RoomStatus.Lobby,
                Settings = action.Settings == null ? new RoomSettingsDto() : action.Settings.Copy()
            };
            ValidateSettings(room.Settings);
            ApplyGlobalSaveSettings(room.Settings);
            if (!TryConfigureRoomPassword(room, action.RoomPassword, out var passwordError))
            {
                SendResult(player.Id, false, passwordError);
                return;
            }
            if (room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave &&
                (_globalHostSaveArchive == null || !IsValidFingerprint(_globalHostSaveFingerprint)))
            {
                SendResult(player.Id, false, "The global host save is not available. Select and publish it from GLOBAL SAVE SETTINGS in the room list first.");
                return;
            }
            room.Settings.TeamLockAdminLocked = player.IsAuthorized && room.Settings.TeamLockEnabled;
            if (room.Settings.TeamLockEnabled && !IsPlayableTeamId(room.Settings.LockedTeamId))
            {
                SendResult(player.Id, false, "The selected locked team is not available on this server.");
                return;
            }
            AddMember(room, player, action.ProfileId, GetPersonalSaveFingerprint(action));
            if (_globalHostSaveArchive != null && room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave)
            {
                _persistence.SaveSaveArchive(room.RoomId, string.Empty, _globalHostSaveArchive);
                room.HostSaveFingerprint = _globalHostSaveFingerprint;
            }
            _roomsById.Add(room.RoomId, room);
            _roomsByCode.Add(room.Code, room);
            Persist(room);
            SendResult(player.Id, true, "Room created.");
            SendRoomState(player.Id, room);
            SendRoomDirectory(player.Id);
            if (_globalHostSaveArchive != null && room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave)
                SendSaveArchiveToMember(player.Id, room);
        }

        private void JoinRoom(IServerPlayer player, string rawCode, string roomPassword,
            string saveSyncFingerprint, int profileId, string recoverySessionId, string personalSaveFingerprint)
        {
            if (FindRoomForPlayer(player.Id) != null)
            {
                SendResult(player.Id, false, "Leave your current room before joining another.");
                return;
            }
            var code = NormalizeRoomCode(rawCode);
            if (!IsValidRoomCode(code) || !_roomsByCode.TryGetValue(code, out var room) || room.Status == RoomStatus.Closed)
            {
                SendResult(player.Id, false, "Room not found.");
                return;
            }
            if (room.Status == RoomStatus.Starting)
            {
                SendResult(player.Id, false, "The room is starting. Try joining again when the session is ready.");
                return;
            }
            if (!player.IsAuthorized && !VerifyRoomPassword(room, roomPassword))
            {
                SendResult(player.Id, false, "This room is password-protected. Enter the correct room password to join.");
                return;
            }
            if (!IsSessionRejoinAllowed(room, player.Username, recoverySessionId, profileId,
                string.IsNullOrWhiteSpace(personalSaveFingerprint) ? saveSyncFingerprint : personalSaveFingerprint, out var rejoinMessage))
            {
                SendResult(player.Id, false, rejoinMessage, true);
                SendRoomState(player.Id, null);
                return;
            }
            if (!IsSessionSaveAllowed(room, player.Username, out var saveMessage))
            {
                SendResult(player.Id, false, saveMessage);
                SendRoomState(player.Id, null);
                return;
            }

            if (room.Members.Count >= Math.Min(room.Settings.MaxPlayers, MaximumMembersHardLimit))
            {
                SendResult(player.Id, false, "Room is full.");
                return;
            }
            AddMember(room, player, profileId, string.IsNullOrWhiteSpace(personalSaveFingerprint) ? saveSyncFingerprint : personalSaveFingerprint);
            EnsureSharedMemberSaveCheckpoint(room, player.Username, GetRoomHostSaveArchive(room), room.HostSaveFingerprint);
            if (!string.IsNullOrWhiteSpace(room.HostProgressSourceName) &&
                string.Equals(room.HostProgressSourceName, player.Username, StringComparison.OrdinalIgnoreCase))
                room.HostProgressSourcePlayerId = player.Id;
            else if (room.HostProgressSourcePlayerId == ushort.MaxValue)
            {
                room.HostProgressSourcePlayerId = player.Id;
                room.HostProgressSourceName = player.Username ?? string.Empty;
            }
            if (room.OwnerId == ushort.MaxValue || string.Equals(room.OwnerName, player.Username, StringComparison.OrdinalIgnoreCase))
            {
                room.OwnerId = player.Id;
                room.OwnerName = player.Username;
            }
            Persist(room);
            SendResult(player.Id, true, "Joined room.");
            BroadcastRoomState(room);
            if (room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave)
                SendSaveArchiveToMember(player.Id, room);
            if (room.Status == RoomStatus.Running)
            {
                var joinedMember = FindMember(room, player.Id);
                SendRoomState(player.Id, room, true);
                if (joinedMember == null || !IsMemberTeamAllowed(room, joinedMember))
                    SendResult(player.Id, false, "Select the room's required HKMP team. The room snapshot will be sent after the team change.");
                else
                    SendSnapshot(player.Id, room);
            }
        }

        private void Refresh(IServerPlayer player, string roomCode, string roomPassword,
            string saveSyncFingerprint, int profileId, string recoverySessionId, string personalSaveFingerprint)
        {
            var room = FindRoomForPlayer(player.Id);
            var joined = false;
            if (room == null && string.IsNullOrWhiteSpace(roomCode) && CanSendHostSave(player))
            {
                SendSaveArchive(player.Id, Guid.Empty.ToString("N"), string.Empty, _globalHostSaveArchive,
                    SaveTransferPurpose.HostReference, _globalHostSaveFingerprint);
                return;
            }
            if (room == null && !string.IsNullOrWhiteSpace(roomCode))
            {
                var code = NormalizeRoomCode(roomCode);
                if (IsValidRoomCode(code) && _roomsByCode.TryGetValue(code, out var candidate) && candidate.Status != RoomStatus.Closed)
                {
                    if (candidate.Status == RoomStatus.Starting)
                    {
                        SendResult(player.Id, false, Identifier.SavedRoomStarting);
                        SendRoomState(player.Id, null);
                        return;
                    }
                    if (!player.IsAuthorized && !VerifyRoomPassword(candidate, roomPassword))
                    {
                        SendResult(player.Id, false, "This saved room is password-protected. Enter its access code in CODE:PASSWORD format before reconnecting.");
                        SendRoomState(player.Id, null);
                        return;
                    }
                    if (!IsSessionRejoinAllowed(candidate, player.Username, recoverySessionId, profileId,
                        string.IsNullOrWhiteSpace(personalSaveFingerprint) ? saveSyncFingerprint : personalSaveFingerprint, out var rejoinMessage))
                    {
                        SendResult(player.Id, false, rejoinMessage, true);
                        SendRoomState(player.Id, null);
                        return;
                    }
                    if (!IsSessionSaveAllowed(candidate, player.Username, out var saveMessage))
                    {
                        SendResult(player.Id, false, saveMessage);
                        SendRoomState(player.Id, null);
                        return;
                    }

                    if (candidate.Members.Count < Math.Min(candidate.Settings.MaxPlayers, MaximumMembersHardLimit))
                    {
                        AddMember(candidate, player, profileId, string.IsNullOrWhiteSpace(personalSaveFingerprint) ? saveSyncFingerprint : personalSaveFingerprint);
                        if (!string.IsNullOrWhiteSpace(candidate.HostProgressSourceName) &&
                            string.Equals(candidate.HostProgressSourceName, player.Username, StringComparison.OrdinalIgnoreCase))
                            candidate.HostProgressSourcePlayerId = player.Id;
                        else if (candidate.HostProgressSourcePlayerId == ushort.MaxValue)
                        {
                            candidate.HostProgressSourcePlayerId = player.Id;
                            candidate.HostProgressSourceName = player.Username ?? string.Empty;
                        }
                        room = candidate;
                        joined = true;
                        if (room.OwnerId == ushort.MaxValue || string.Equals(room.OwnerName, player.Username, StringComparison.OrdinalIgnoreCase))
                        {
                            room.OwnerId = player.Id;
                            room.OwnerName = player.Username;
                        }
                    }
                }
            }
            if (room == null)
            {
                SendRoomState(player.Id, null);
                return;
            }
            if (!joined && !IsSessionRejoinAllowed(room, player.Username, recoverySessionId, profileId,
                string.IsNullOrWhiteSpace(personalSaveFingerprint) ? saveSyncFingerprint : personalSaveFingerprint, out var existingMemberRejoinMessage))
            {
                SendResult(player.Id, false, existingMemberRejoinMessage, true);
                SendRoomState(player.Id, null);
                return;
            }
            if (!IsSessionSaveAllowed(room, player.Username, out var existingMemberSaveMessage))
            {
                SendResult(player.Id, false, existingMemberSaveMessage);
                SendRoomState(player.Id, null);
                return;
            }

            var teamChanged = UpdateMemberTeam(room, player);
            EnsureSharedMemberSaveCheckpoint(room, player.Username, GetRoomHostSaveArchive(room), room.HostSaveFingerprint);
            var currentMember = FindMember(room, player.Id);
            if (joined || teamChanged)
            {
                Persist(room);
                BroadcastRoomState(room);
            }
            if (room.Status == RoomStatus.Running)
            {
                SendRoomState(player.Id, room, true);
                if (room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave)
                    SendSaveArchiveToMember(player.Id, room);
                if (currentMember == null || !IsMemberTeamAllowed(room, currentMember))
                    SendResult(player.Id, false, "Select the room's required HKMP team. The room snapshot will be sent after the team change.");
                else
                    SendSnapshot(player.Id, room);
            }
            else
            {
                SendRoomState(player.Id, room);
                if (room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave)
                    SendSaveArchiveToMember(player.Id, room);
            }
        }

        private static bool IsValidFingerprint(string value)
        {
            return value != null && value.Length == 64 && value.All(character =>
                character >= '0' && character <= '9' ||
                character >= 'A' && character <= 'F' ||
                character >= 'a' && character <= 'f');
        }

        private void SetReady(IServerPlayer player, bool ready)
        {
            var room = FindRoomForPlayer(player.Id);
            if (room == null || (room.Status != RoomStatus.Lobby && room.Status != RoomStatus.Created && room.Status != RoomStatus.Completed))
            {
                SendResult(player.Id, false, "Ready can only be changed in the lobby.");
                return;
            }
            var member = FindMember(room, player.Id);
            if (member == null) return;
            UpdateMemberTeam(room, player);
            if (ready && !IsMemberTeamAllowed(room, member))
            {
                SendResult(player.Id, false, "Select the room's required HKMP team before marking yourself ready.");
                BroadcastRoomState(room);
                return;
            }
            member.Ready = ready;
            Persist(room);
            SendResult(player.Id, true, ready ? "Ready." : "Not ready.");
            BroadcastRoomState(room);
        }

        private void StartRoom(IServerPlayer player, InitialProgressPolicy policy)
        {
            var room = FindRoomForPlayer(player.Id);
            if (room == null || !CanManageRoom(player, room))
            {
                SendResult(player.Id, false, "Only the room owner or an authorized server administrator can start the session.");
                return;
            }
            if (room.Status != RoomStatus.Lobby && room.Status != RoomStatus.Created && room.Status != RoomStatus.Completed)
            {
                SendResult(player.Id, false, "The room is not in the lobby.");
                return;
            }
            if (room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave &&
                (!IsValidFingerprint(room.HostSaveFingerprint) || !_persistence.HasSaveArchive(room.RoomId, string.Empty)))
            {
                SendResult(player.Id, false, "Publish the global host save profile before starting this room.");
                return;
            }
            if (room.Members.Keys.Any(id => _pendingSaveArchiveSends.ContainsKey(id)))
            {
                SendResult(player.Id, false, "Wait for all room saves to finish downloading before starting sync.");
                return;
            }
            if (room.Members.Count == 0 || room.Members.Values.Any(member => !member.Ready))
            {
                SendResult(player.Id, false, "Every room member must be ready.");
                return;
            }
            if (room.Settings.Scope == RoomSyncScope.TeamWithinRoom && room.Members.Values.Any(member => member.TeamId == 0))
            {
                SendResult(player.Id, false, "Every participant must choose a playable team before a team-scoped session can start.");
                return;
            }
            if (room.Settings.TeamLockEnabled && room.Members.Values.Any(member => member.TeamId != room.Settings.LockedTeamId))
            {
                SendResult(player.Id, false, "Every participant must join the room's locked team before the session can start.");
                return;
            }
            if (!Enum.IsDefined(typeof(InitialProgressPolicy), policy)) policy = room.Settings.InitialProgress;
            room.Settings.InitialProgress = policy;

            RoomMember sourceMember = null;
            if (policy == InitialProgressPolicy.HostBaseline)
            {
                sourceMember = FindMember(room, room.HostProgressSourcePlayerId);
                if (sourceMember == null && !string.IsNullOrWhiteSpace(room.HostProgressSourceName))
                    sourceMember = room.Members.Values.FirstOrDefault(member => string.Equals(member.Username, room.HostProgressSourceName, StringComparison.OrdinalIgnoreCase));
                if (sourceMember == null)
                    sourceMember = FindMember(room, room.OwnerId);
                if (sourceMember == null)
                {
                    SendResult(player.Id, false, "The selected host progress source is not available.");
                    return;
                }
                room.HostProgressSourcePlayerId = sourceMember.PlayerId;
                room.HostProgressSourceName = sourceMember.Username ?? string.Empty;
            }

            if (policy == InitialProgressPolicy.FreshSession)
            {
                room.SessionId = Guid.NewGuid().ToString("N");
                room.Sequence = 0;
                room.ItemHistory.Clear();
                room.WorldStates.Clear();
                room.SeenEvents.Clear();
                room.SeenSingleItems.Clear();
                room.BaselineExpected.Clear();
                room.Baselines.Clear();
                room.BaselineTransfers.Clear();
                room.Status = RoomStatus.Running;
                Persist(room);
                BroadcastRoomState(room);
                foreach (var member in room.Members.Values)
                {
                    SendRoomState(member.PlayerId, room, true);
                    SendSnapshot(member.PlayerId, room);
                }
                SendResult(player.Id, true, "Session started with a fresh state.");
                return;
            }

            room.StartingPreviousSessionId = room.SessionId ?? string.Empty;
            room.StartingPreviousSequence = room.Sequence;
            room.StartingPreviousStatus = room.Status;
            room.StartingDeadlineUtcTicks = DateTime.UtcNow.Ticks + StartingTimeoutTicks;
            room.SessionId = Guid.NewGuid().ToString("N");
            room.Status = RoomStatus.Starting;
            room.BaselineExpected.Clear();
            room.Baselines.Clear();
            room.BaselineTransfers.Clear();
            if (policy == InitialProgressPolicy.HostBaseline)
                room.BaselineExpected.Add(sourceMember.PlayerId);
            else
                foreach (var member in room.Members.Values) room.BaselineExpected.Add(member.PlayerId);

            Persist(room);
            BroadcastRoomState(room);
            foreach (var memberId in room.BaselineExpected)
            {
                TrySend(SyncClientPacketId.BaselineRequest, new BaselineRequestPacket(new BaselineRequestDto
                {
                    RoomId = room.RoomId,
                    SessionId = room.SessionId,
                    Policy = policy,
                }), memberId);
            }
            SendResult(player.Id, true, "Collecting the initial progress snapshots.");
        }

        private void CompleteStarting(RoomRecord room)
        {
            if (room.Status != RoomStatus.Starting || room.Baselines.Count != room.BaselineExpected.Count) return;

            var merged = new RoomRecord
            {
                RoomId = room.RoomId,
                SessionId = room.SessionId,
                Settings = room.Settings.Copy()
            };
            foreach (var baselineEntry in room.Baselines)
            {
                var member = FindMember(room, baselineEntry.Key);
                if (member == null) continue;
                var teamId = room.Settings.Scope == RoomSyncScope.TeamWithinRoom ? member.TeamId : (byte)0;
                var baseline = baselineEntry.Value;
                foreach (var item in baseline.ItemHistory ?? new List<SyncEventDto>())
                {
                    if (!MergeBaselineItem(merged, item, teamId))
                    {
                        AbortStarting(room, "The combined item history exceeds the room limit.");
                        return;
                    }
                }
                foreach (var state in baseline.WorldStates ?? new List<WorldStateDto>())
                {
                    if (state == null || !ValidateBaselineWorldState(state) || !merged.Settings.IsEnabled(state.Category, state.Subcategory, null, state.StateId)) continue;
                    if (!merged.SeenEvents.Add(state.EventId)) continue;
                    if (merged.SeenEvents.Count > MaximumAcceptedEvents)
                    {
                        AbortStarting(room, "The combined initial progress exceeds the room event-history limit.");
                        return;
                    }
                    var clonedState = CloneState(state);
                    clonedState.TeamId = teamId;
                    clonedState.Sequence = ++merged.Sequence;
                    var key = StateKey(merged.Settings.Scope, teamId, clonedState.Category, clonedState.StateId);
                    if (merged.WorldStates.TryGetValue(key, out var oldState)) merged.WorldStates[key] = MergeWorldState(oldState, clonedState);
                    else if (merged.WorldStates.Count < MaximumWorldStates) merged.WorldStates[key] = clonedState;
                    else
                    {
                        AbortStarting(room, "The combined world-state snapshot exceeds the room limit.");
                        return;
                    }
                }
            }

            room.Sequence = merged.Sequence;
            room.ItemHistory.Clear();
            room.ItemHistory.AddRange(merged.ItemHistory);
            room.WorldStates.Clear();
            foreach (var state in merged.WorldStates) room.WorldStates[state.Key] = state.Value;
            room.SeenEvents.Clear();
            room.SeenEvents.UnionWith(merged.SeenEvents);
            room.SeenSingleItems.Clear();
            room.SeenSingleItems.UnionWith(merged.SeenSingleItems);
            room.Status = RoomStatus.Running;
            ClearStartingState(room);
            Persist(room);
            BroadcastRoomState(room);
            foreach (var member in room.Members.Values)
            {
                SendRoomState(member.PlayerId, room, true);
                SendSnapshot(member.PlayerId, room);
            }
        }

        private void ExpireStartingRooms()
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            foreach (var room in _roomsById.Values.ToList())
            {
                if (room.Status == RoomStatus.Starting && room.StartingDeadlineUtcTicks > 0 &&
                    nowTicks >= room.StartingDeadlineUtcTicks)
                    AbortStarting(room, "Initial progress collection timed out. The room was returned to the lobby; retry when all players are loaded into their saves. The server waited 60 seconds for every baseline.");
            }
        }

        private static void ClearStartingState(RoomRecord room)
        {
            room.StartingPreviousSessionId = string.Empty;
            room.StartingPreviousSequence = 0;
            room.StartingPreviousStatus = RoomStatus.Lobby;
            room.StartingDeadlineUtcTicks = 0;
            room.BaselineExpected.Clear();
            room.Baselines.Clear();
            room.BaselineTransfers.Clear();
        }

        private static void RestoreStartingState(RoomRecord room)
        {
            room.Status = room.StartingPreviousStatus == RoomStatus.Starting || room.StartingPreviousStatus == RoomStatus.Closed
                ? RoomStatus.Lobby
                : room.StartingPreviousStatus;
            room.SessionId = room.StartingPreviousSessionId ?? string.Empty;
            room.Sequence = room.StartingPreviousSequence;
            ClearStartingState(room);
        }

        private bool MergeBaselineItem(RoomRecord room, SyncEventDto baselineItem, byte teamId)
        {
            if (baselineItem == null ||
                (baselineItem.Category != SyncCategory.Items && baselineItem.Category != SyncCategory.Collectibles) ||
                !room.Settings.IsEnabled(baselineItem.Category, baselineItem.Subcategory, baselineItem.ItemSyncId, baselineItem.StateId) ||
                !ValidateEvent(baselineItem) ||
                baselineItem.Operation != SyncOperation.Grant)
                return true;
            var singleKey = SingleItemKey(teamId, baselineItem.ItemSyncId);
            if (string.Equals(baselineItem.Persistence, "Single", StringComparison.OrdinalIgnoreCase) && room.SeenSingleItems.Contains(singleKey)) return true;
            var item = CloneEvent(baselineItem);
            item.EventId = StableEventId("baseline:" + teamId.ToString() + ":" + item.ItemSyncId + ":" + item.Persistence);
            if (room.SeenEvents.Contains(item.EventId)) return true;
            if (room.SeenEvents.Count >= MaximumAcceptedEvents) return false;
            if (room.ItemHistory.Count >= MaximumItemHistory) return false;
            room.SeenEvents.Add(item.EventId);
            if (string.Equals(item.Persistence, "Single", StringComparison.OrdinalIgnoreCase)) room.SeenSingleItems.Add(singleKey);
            item.RoomId = room.RoomId;
            item.SessionId = room.SessionId;
            item.SenderTeamId = teamId;
            item.Sequence = ++room.Sequence;
            room.ItemHistory.Add(item);
            return true;
        }

        private static bool ValidateBaselineWorldState(WorldStateDto state)
        {
            if (!Guid.TryParseExact(state.EventId, "N", out _) ||
                string.IsNullOrWhiteSpace(state.StateId) || state.StateId.Length > 256 ||
                state.Payload == null || state.Payload.Length > 1200 ||
                !Enum.IsDefined(typeof(SyncCategory), state.Category) ||
                !Enum.IsDefined(typeof(SyncOperation), state.Operation) ||
                !Enum.IsDefined(typeof(SyncSubcategory), state.Subcategory) ||
                state.Category == SyncCategory.Items || state.Category == SyncCategory.Collectibles)
                return false;
            if (state.Operation != SyncOperation.SetState && state.Operation != SyncOperation.AddVisitFlags) return false;
            if (state.Category == SyncCategory.ItemChangerVisit)
            {
                if (state.Operation != SyncOperation.AddVisitFlags) return false;
                try
                {
                    var payload = JsonConvert.DeserializeObject<VisitStatePayloadDto>(state.Payload);
                    if (payload == null || payload.Flags < 0 || payload.PreviewType > 2 || payload.PreviewTexts == null || payload.PreviewTexts.Length > 8) return false;
                    return payload.PreviewTexts.All(value => value == null || value.Length <= 128);
                }
                catch
                {
                    return false;
                }
            }
            if (state.Operation != SyncOperation.SetState) return false;
            if (state.StateId == "playerdata/geo")
                return state.Category == SyncCategory.WorldProgress && int.TryParse(state.Payload, out var balance) && balance >= 0;
            return state.Payload == "true" || state.Payload == "false" || state.Category == SyncCategory.WorldProgress;
        }

        private void StopRoom(IServerPlayer player)
        {
            var room = FindRoomForPlayer(player.Id);
            if (room == null || !CanManageRoom(player, room))
            {
                SendResult(player.Id, false, "Only the room owner or an authorized server administrator can stop the session.");
                return;
            }
            if (room.Status != RoomStatus.Running && room.Status != RoomStatus.Starting)
            {
                SendResult(player.Id, false, "No active session to stop.");
                return;
            }
            if (room.Status == RoomStatus.Starting)
            {
                AbortStarting(room, "The room owner cancelled initial progress collection.");
                SendResult(player.Id, true, "Session start cancelled. The previous room state was preserved.");
                return;
            }
            room.Status = RoomStatus.Completed;
            foreach (var member in room.Members.Values) member.Ready = false;
            Persist(room);
            BroadcastRoomState(room);
            SendResult(player.Id, true, "Session completed. Progress has been preserved.");
        }

        private void CloseRoom(IServerPlayer player)
        {
            var room = FindRoomForPlayer(player.Id);
            if (room == null || !CanManageRoom(player, room))
            {
                SendResult(player.Id, false, "Only the room owner or an authorized server administrator can close the room.");
                return;
            }
            foreach (var member in room.Members.Values.ToList())
            {
                _pendingSaveArchiveSends.Remove(member.PlayerId);
                _pendingSnapshots.Remove(member.PlayerId);
                SendRoomState(member.PlayerId, null);
            }
            RemoveReturnRooms(room.RoomId);
            _roomsById.Remove(room.RoomId);
            _roomsByCode.Remove(room.Code);
            _persistence.Delete(room.RoomId);
            SendResult(player.Id, true, "Room closed.");
        }

        private void KickRoomMember(IServerPlayer actor, ushort targetPlayerId)
        {
            var room = FindRoomForPlayer(actor.Id);
            if (room == null || !CanManageRoom(actor, room))
            {
                SendResult(actor.Id, false, "Only the room owner or an authorized server administrator can kick participants.");
                return;
            }

            if (targetPlayerId == actor.Id || (targetPlayerId == room.OwnerId && !actor.IsAuthorized))
            {
                SendResult(actor.Id, false, "A room owner cannot kick themselves, and only a server administrator can kick the room owner.");
                return;
            }

            var member = FindMember(room, targetPlayerId);
            if (member == null || !_api.ServerManager.TryGetPlayer(targetPlayerId, out _))
            {
                SendResult(actor.Id, false, "That participant is no longer connected to this room.");
                return;
            }

            _api.ServerManager.DisconnectPlayer(targetPlayerId, DisconnectReason.Kicked);
            SendResult(actor.Id, true, "Kick request sent for " + (member.Username ?? "the participant") + ".");
        }

        private void UpdateGlobalSaveSettingsWithoutRoom(IServerPlayer player, RoomSettingsDto settings)
        {
            if (settings == null)
            {
                SendResult(player.Id, false, "Global save settings are missing.");
                return;
            }

            var normalizedSettings = settings.Copy();
            ValidateSettings(normalizedSettings);
            var switchToPersonalSaves = normalizedSettings.SaveSyncMode == SaveSyncMode.PersonalSave &&
                _globalSaveSettings.SaveSyncMode != SaveSyncMode.PersonalSave;
            var unsupportedSaveModeChange = normalizedSettings.SaveSyncMode != _globalSaveSettings.SaveSyncMode && !switchToPersonalSaves;
            if (unsupportedSaveModeChange)
            {
                SendResult(player.Id, false, "A shared save can only be selected by importing a host .dat file from SAVE SETTINGS.");
                return;
            }
            if (switchToPersonalSaves && HasActiveRoomSession())
            {
                SendResult(player.Id, false, "Global save settings cannot be changed while any room session is active or starting.");
                return;
            }
            if (switchToPersonalSaves && _globalSaveSettings.SaveSyncModeAdminLocked && !player.IsAuthorized)
            {
                SendResult(player.Id, false, "The global save mode was locked by a server administrator.");
                return;
            }

            if (switchToPersonalSaves)
            {
                _globalSaveSettings.SaveSyncMode = SaveSyncMode.PersonalSave;
                _globalHostSaveArchive = null;
                _globalHostSaveFingerprint = string.Empty;
                _globalSaveUploads.Clear();
            }

            var targetRooms = _roomsById.Values.ToList();
            foreach (var targetRoom in targetRooms)
            {
                if (switchToPersonalSaves)
                {
                    targetRoom.HostSaveFingerprint = string.Empty;
                    targetRoom.MemberSaveFingerprints.Clear();
                    targetRoom.SaveUploads.Clear();
                }
                ApplyGlobalSaveSettings(targetRoom.Settings);
                Persist(targetRoom);
            }

            SendResult(player.Id, true, "Any save is now active in every room.");
            BroadcastAllRoomStates();
            SendRoomDirectory(player.Id);
        }

        private void UpdateSettings(IServerPlayer player, string roomCode, RoomSettingsDto settings)
        {
            var room = string.IsNullOrWhiteSpace(roomCode)
                ? FindRoomForPlayer(player.Id)
                : _roomsByCode.TryGetValue(roomCode.Trim(), out var selectedRoom) ? selectedRoom : null;
            if (room == null && string.IsNullOrWhiteSpace(roomCode) && player.IsAuthorized)
            {
                UpdateGlobalSaveSettingsWithoutRoom(player, settings);
                return;
            }
            if (room == null || !CanManageRoom(player, room))
            {
                SendResult(player.Id, false, "Only a room owner or an authorized server administrator can change room settings.");
                return;
            }
            if (settings == null)
            {
                SendResult(player.Id, false, "Room settings are missing.");
                return;
            }
            if (room.Status == RoomStatus.Starting)
            {
                SendResult(player.Id, false, "Room settings cannot be changed while initial progress is being collected.");
                return;
            }

            var normalizedSettings = settings.Copy();
            ValidateSettings(normalizedSettings);
            var switchToPersonalSaves = normalizedSettings.SaveSyncMode == SaveSyncMode.PersonalSave &&
                _globalSaveSettings.SaveSyncMode != SaveSyncMode.PersonalSave;
            var unsupportedSaveModeChange = normalizedSettings.SaveSyncMode != _globalSaveSettings.SaveSyncMode && !switchToPersonalSaves;
            if (unsupportedSaveModeChange)
            {
                SendResult(player.Id, false, "A shared save can only be selected by importing a host .dat file from SAVE SETTINGS.");
                return;
            }
            if (switchToPersonalSaves && HasActiveRoomSession())
            {
                SendResult(player.Id, false, "Global save settings cannot be changed while any room session is active or starting.");
                return;
            }
            if (switchToPersonalSaves && _globalSaveSettings.SaveSyncModeAdminLocked && !player.IsAuthorized)
            {
                SendResult(player.Id, false, "The global save mode was locked by a server administrator.");
                return;
            }

            var teamPresetChanged = normalizedSettings.TeamLockEnabled != room.Settings.TeamLockEnabled ||
                normalizedSettings.LockedTeamId != room.Settings.LockedTeamId;
            if (teamPresetChanged && !string.IsNullOrEmpty(room.SessionId))
            {
                SendResult(player.Id, false, "The room team preset is locked after the first session starts.");
                return;
            }
            if (teamPresetChanged && room.Settings.TeamLockAdminLocked && !player.IsAuthorized)
            {
                SendResult(player.Id, false, "The room team preset was locked by a server administrator.");
                return;
            }
            if (normalizedSettings.TeamLockEnabled && !IsPlayableTeamId(normalizedSettings.LockedTeamId))
            {
                SendResult(player.Id, false, "The selected locked team is not available on this server.");
                return;
            }
            normalizedSettings.TeamLockAdminLocked = player.IsAuthorized
                ? normalizedSettings.TeamLockEnabled && (room.Settings.TeamLockAdminLocked || teamPresetChanged)
                : room.Settings.TeamLockAdminLocked;

            if (switchToPersonalSaves)
            {
                _globalSaveSettings.SaveSyncMode = SaveSyncMode.PersonalSave;
                _globalHostSaveArchive = null;
                _globalHostSaveFingerprint = string.Empty;
                _globalSaveUploads.Clear();
            }

            ApplyGlobalSaveSettings(normalizedSettings);
            room.Settings = normalizedSettings;
            if (switchToPersonalSaves)
            {
                foreach (var targetRoom in _roomsById.Values.ToList())
                {
                    targetRoom.HostSaveFingerprint = string.Empty;
                    targetRoom.MemberSaveFingerprints.Clear();
                    targetRoom.SaveUploads.Clear();
                    ApplyGlobalSaveSettings(targetRoom.Settings);
                    Persist(targetRoom);
                }
                SendResult(player.Id, true, "Any save is now active in every room.");
                BroadcastAllRoomStates();
                SendRoomDirectory(player.Id);
                return;
            }

            Persist(room);
            SendResult(player.Id, true, "Room settings updated.");
            BroadcastRoomState(room);
        }



        private void LeaveRoom(ushort playerId, bool notify)
        {
            _pendingSaveArchiveSends.Remove(playerId);
            _pendingSnapshots.Remove(playerId);
            var room = FindRoomForPlayer(playerId);
            if (room == null) return;
            var ownerChanged = room.OwnerId == playerId;
            var previousOwnerId = room.OwnerId;
            var previousStatus = room.Status;
            var previousSessionId = room.SessionId ?? string.Empty;
            room.Members.Remove(playerId);
            room.BaselineExpected.Remove(playerId);
            room.Baselines.Remove(playerId);
            room.BaselineTransfers.Remove(playerId);
            room.SaveUploads.Remove(playerId);
            if (room.Status == RoomStatus.Starting)
            {
                RestoreStartingState(room);
                foreach (var member in room.Members.Values) member.Ready = false;
                foreach (var member in room.Members.Values)
                    SendResult(member.PlayerId, false, "Session start was cancelled because a participant disconnected. The previous room state was preserved.");
                ItemSyncDiagnostics.Warn("Room start was cancelled because a member disconnected.");
            }
            if (room.HostProgressSourcePlayerId == playerId)
            {
                var sourceCandidates = room.Members.Values.OrderBy(member => member.JoinedOrder);
                var nextSource = sourceCandidates.FirstOrDefault();
                room.HostProgressSourcePlayerId = nextSource == null ? ushort.MaxValue : nextSource.PlayerId;
                room.HostProgressSourceName = nextSource == null ? string.Empty : nextSource.Username ?? string.Empty;
            }
            if (room.OwnerId == playerId)
            {
                var candidates = room.Members.Values.OrderBy(member => member.JoinedOrder);
                var next = candidates.FirstOrDefault();
                room.OwnerId = next == null ? ushort.MaxValue : next.PlayerId;
                if (next != null) room.OwnerName = next.Username;
            }
            if (room.Members.Count == 0)
            {
                room.EmptySinceUtcTicks = DateTime.UtcNow.Ticks;
                if (room.Status == RoomStatus.Lobby) room.Status = RoomStatus.Created;
            }

            if (previousStatus == RoomStatus.Running)
            {
                room.Status = RoomStatus.Running;
                room.SessionId = previousSessionId;
            }

            Persist(room);
            if (notify) SendRoomState(playerId, null);
            BroadcastRoomState(room);
            if (ownerChanged)
            {
                ItemSyncDiagnostics.Record("ROOM.SERVER", "ROOM_OWNER_HANDOFF",
                    "room=" + room.RoomId + "; oldOwner=" + previousOwnerId + "; newOwner=" + room.OwnerId +
                    "; previousStatus=" + previousStatus + "; status=" + room.Status +
                    "; session=" + (room.SessionId ?? string.Empty) + "; members=" + room.Members.Count +
                    "; sessionPreserved=" + (previousStatus != RoomStatus.Running ||
                        room.Status == RoomStatus.Running && string.Equals(previousSessionId, room.SessionId ?? string.Empty, StringComparison.Ordinal)));
                foreach (var member in room.Members.Values.ToList())
                    SendRoomDirectory(member.PlayerId);
            }
        }

        private void SendRoomDirectory(ushort playerId)
        {
            var hasViewer = _api.ServerManager.TryGetPlayer(playerId, out var viewer) && viewer != null;
            var canJoinProtectedRooms = hasViewer && viewer.IsAuthorized;
            string returnId = null;
            if (hasViewer) _returnRooms.TryGetValue(MemberSaveKey(viewer.Username), out returnId);
            var directory = new RoomDirectoryDto
            {
                ReturnRoomId = returnId,
                GeneratedUtcTicks = DateTime.UtcNow.Ticks,
                CanManageGlobalSaveSettings = hasViewer &&
                    (viewer.IsAuthorized || _roomsById.Values.Any(room => room.Status != RoomStatus.Closed && CanManageRoom(viewer, room))),
                IsServerAdmin = hasViewer && viewer.IsAuthorized,
                GlobalSaveSettings = BuildDirectorySettings(_globalSaveSettings),
                Rooms = _roomsById.Values
                    .Where(room => room.Status != RoomStatus.Closed)
                    .OrderByDescending(room => room.RoomId == returnId)
                    .ThenByDescending(room => room.Status == RoomStatus.Running)
                    .ThenByDescending(room => room.Members.Count)
                    .ThenBy(room => room.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(MaximumRooms)
                    .Select(room => new RoomSummaryDto
                    {
                        RoomId = room.RoomId,
                        RoomCode = room.Code,
                        RoomName = room.Name,
                        OwnerName = room.OwnerName,
                        SessionId = hasViewer && CanManageRoom(viewer, room) ? room.SessionId ?? string.Empty : string.Empty,
                        CanManage = hasViewer && CanManageRoom(viewer, room),
                        IsServerAdmin = hasViewer && viewer.IsAuthorized,
                        Status = room.Status,
                        PlayerCount = room.Members.Count,
                        MaxPlayers = room.Settings.MaxPlayers,
                        IsJoinable = room.Status != RoomStatus.Starting && room.Members.Count < Math.Min(room.Settings.MaxPlayers, MaximumMembersHardLimit),
                        RequiresPassword = !string.IsNullOrEmpty(room.PasswordHash),
                        CanJoinWithoutPassword = canJoinProtectedRooms,
                        Settings = BuildDirectorySettings(room.Settings),
                        Members = room.Members.Values.OrderBy(member => member.JoinedOrder).Select(member => new RoomMemberDto
                        {
                            Username = member.Username ?? string.Empty,
                            TeamId = member.TeamId,
                            Ready = member.Ready,
                            IsOwner = member.PlayerId == room.OwnerId
                        }).ToList()
                    })
                    .ToList()
            };
            LimitDirectorySize(directory);
            ItemSyncDiagnostics.Record("ROOM.SERVER", "ROOM_DIRECTORY_SENT", "player=" + playerId + "; count=" + directory.Rooms.Count);
            TrySend(SyncClientPacketId.RoomDirectory, new RoomDirectoryPacket(directory), playerId);
        }

        internal static void LimitDirectorySize(RoomDirectoryDto directory)
        {
            var rooms = directory.Rooms;
            if (rooms.Count == 0) return;
            directory.Rooms = new List<RoomSummaryDto>(rooms.Count);
            var bytes = Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(directory));
            foreach (var room in rooms)
            {
                var length = Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(room));
                if (directory.Rooms.Count > 0) length++;
                if (bytes + length > Identifier.MaxPacketTextLength)
                {
                    ItemSyncDiagnostics.Warn("The room directory reached its packet size limit. Additional rooms are accessible by code.");
                    break;
                }
                directory.Rooms.Add(room);
                bytes += length;
            }
        }

        private void SendSnapshotForMember(ushort playerId)
        {
            var room = FindRoomForPlayer(playerId);
            if (room == null || !_api.ServerManager.TryGetPlayer(playerId, out var player) || player == null) return;
            if (UpdateMemberTeam(room, player))
            {
                _pendingSnapshots.Remove(playerId);
                QueuePersist(room);
                BroadcastRoomState(room);
            }
            if (room.Status != RoomStatus.Running || _pendingSnapshots.ContainsKey(playerId)) return;
            SendRoomState(playerId, room, true);
            SendSnapshot(playerId, room);
        }

        private void SendSnapshot(ushort playerId, RoomRecord room)
        {
            if (room == null || room.Status != RoomStatus.Running) return;
            var member = FindMember(room, playerId);
            if (member == null || !IsMemberTeamAllowed(room, member)) return;
            var teamId = room.Settings.Scope == RoomSyncScope.TeamWithinRoom ? member.TeamId : (byte)0;
            var itemHistory = room.ItemHistory.Where(item => room.Settings.Scope == RoomSyncScope.RoomWide || item.SenderTeamId == teamId).Select(CloneEvent).ToList();
            var worldStates = room.WorldStates.Values.Where(state =>
                (room.Settings.Scope == RoomSyncScope.RoomWide || state.TeamId == teamId) &&
                room.Settings.IsEnabled(state.Category, state.Subcategory, null, state.StateId)).Select(CloneState).ToList();
            var snapshot = new RoomSnapshotDto
            {
                RoomId = room.RoomId,
                SessionId = room.SessionId,
                LastSequence = room.Sequence,
                ItemHistory = itemHistory,
                WorldStates = worldStates,
                ProcessedEventIds = room.SeenEvents.ToList()
            };
            ItemSyncDiagnostics.Record("SNAPSHOT.SERVER", "SNAPSHOT_CAPTURED", "player=" + playerId + "; room=" + room.RoomId + "; session=" + room.SessionId + "; items=" + itemHistory.Count + "; worldStates=" + worldStates.Count + "; sequence=" + room.Sequence);
            SendChunkedSnapshot(playerId, snapshot);
        }

        private void SendChunkedSnapshot(ushort playerId, RoomSnapshotDto snapshot)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(snapshot));
            if (bytes.Length > MaximumSnapshotBytes)
            {
                SendResult(playerId, false, "Room snapshot exceeds the transfer limit.");
                return;
            }
            var transfer = new SnapshotSend(bytes, snapshot.RoomId, snapshot.SessionId);
            if (TrySend(SyncClientPacketId.SnapshotHeader, new SnapshotHeaderPacket
            {
                TransferId = transfer.TransferId,
                SessionId = snapshot.SessionId,
                ChunkCount = transfer.ChunkCount,
                ByteCount = bytes.Length,
                Sequence = snapshot.LastSequence
            }, playerId))
            {
                _pendingSnapshots[playerId] = transfer;
                ScheduleTransfers();
            }
        }

        private void SendRoomState(ushort playerId, RoomRecord room)
        {
            SendRoomState(playerId, room, false);
        }

        private void SendRoomState(ushort playerId, RoomRecord room, bool snapshotPending)
        {
            var info = BuildRoomInfo(room, playerId);
            var roomId = room == null ? string.Empty : room.RoomId;
            var status = room == null ? "<none>" : room.Status.ToString();
            var memberCount = room == null || room.Members == null ? 0 : room.Members.Count;
            ItemSyncDiagnostics.Record("ROOM.SERVER", "ROOM_STATE_SENT", "player=" + playerId + "; room=" + roomId + "; status=" + status + "; members=" + memberCount + "; snapshotPending=" + snapshotPending);
            info.SnapshotPending = snapshotPending;
            TrySend(SyncClientPacketId.RoomState, new RoomStatePacket(info), playerId);
        }

        private RoomInfoDto BuildRoomInfo(RoomRecord room, ushort viewerId)
        {
            if (room == null) return new RoomInfoDto();
            var hasViewer = _api.ServerManager.TryGetPlayer(viewerId, out var viewer) && viewer != null;
            var canManage = hasViewer && CanManageRoom(viewer, room);
            var isServerAdmin = hasViewer && viewer.IsAuthorized;
            var members = room.Members.Values.OrderBy(member => member.JoinedOrder).Select(member => new RoomMemberDto
            {
                PlayerId = member.PlayerId,
                Username = member.Username,
                TeamId = member.TeamId,
                Ready = member.Ready,
                IsOwner = member.PlayerId == room.OwnerId,
                IsSelf = member.PlayerId == viewerId,
                HasSaveFingerprint = room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave
                    ? _persistence.HasSaveArchive(room.RoomId, MemberSaveKey(member.Username))
                    : room.MemberOriginalSaveFingerprints.ContainsKey(MemberSaveKey(member.Username)),
                SaveMatchesReference = true
            }).ToList();
            return new RoomInfoDto
            {
                IsInRoom = true,
                CanManage = canManage,
                IsServerAdmin = isServerAdmin,
                RoomId = room.RoomId,
                RoomCode = room.Code,
                RoomName = room.Name,
                OwnerName = room.OwnerName,
                OwnerId = room.OwnerId,
                Status = room.Status,
                SessionId = room.SessionId,
                EventSequence = room.Sequence,
                Settings = room.Settings.Copy(),
                SaveMismatch = false,
                SavePolicyMessage = room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave ? "Any" : "Host Shared Save",
                HasHostSave = !string.IsNullOrEmpty(room.HostSaveFingerprint) && _persistence.HasSaveArchive(room.RoomId, string.Empty),
                HasMemberSave = hasViewer && _persistence.HasSaveArchive(room.RoomId, MemberSaveKey(viewer.Username)),
                Members = members
            };
        }

        private static RoomSettingsDto BuildDirectorySettings(RoomSettingsDto source)
        {
            var settings = source == null ? new RoomSettingsDto() : source.Copy();
            settings.RequiredSaveFingerprint = string.Empty;
            settings.SaveReferenceSetBy = string.Empty;
            return settings;
        }

        private void BroadcastRoomState(RoomRecord room)
        {
            if (room == null) return;
            foreach (var member in room.Members.Values.ToList())
            {
                SendRoomState(member.PlayerId, room);
            }
        }

        private bool SendResult(ushort playerId, bool success, string message, bool disconnectClient = false, string eventId = null)
        {
            ItemSyncDiagnostics.Record("ROOM.SERVER", "OPERATION_RESULT_SENT", "player=" + playerId + "; success=" + success + "; disconnect=" + disconnectClient + "; event=" + (eventId ?? string.Empty) + "; message=" + (message ?? string.Empty));
            return TrySend(SyncClientPacketId.OperationResult, new OperationResultPacket(new OperationResultDto
            {
                Success = success,
                Message = message ?? string.Empty,
                DisconnectClient = disconnectClient,
                EventId = eventId ?? string.Empty
            }), playerId);
        }

        private List<ushort> GetRecipients(RoomRecord room, ushort sourceId)
        {
            var source = FindMember(room, sourceId);
            var recipients = new List<ushort>();
            if (source == null) return recipients;
            foreach (var member in room.Members.Values)
            {
                if (member.PlayerId == sourceId) continue;
                if (room.Settings.Scope == RoomSyncScope.TeamWithinRoom && member.TeamId != source.TeamId) continue;
                if (room.Settings.TeamLockEnabled && member.TeamId != room.Settings.LockedTeamId) continue;
                if (!IsMemberTeamAllowed(room, member)) continue;
                if (_api.ServerManager.TryGetPlayer(member.PlayerId, out _)) recipients.Add(member.PlayerId);
                else ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_RECIPIENT_OFFLINE", "room=" + room.RoomId + "; recipient=" + member.PlayerId + "; username=" + (member.Username ?? string.Empty));
            }
            return recipients;
        }

        private RoomRecord FindRoomForPlayer(ushort playerId)
        {
            return _roomsById.Values.FirstOrDefault(room => room.Members.ContainsKey(playerId));
        }

        private static RoomMember FindMember(RoomRecord room, ushort playerId)
        {
            room.Members.TryGetValue(playerId, out var member);
            return member;
        }

        private void AddMember(RoomRecord room, IServerPlayer player, int profileId, string personalSaveFingerprint)
        {
            _returnRooms.Remove(MemberSaveKey(player.Username));
            room.EmptySinceUtcTicks = 0;
            room.Members[player.Id] = new RoomMember
            {
                PlayerId = player.Id,
                Username = player.Username,
                TeamId = GetTeamId(player),
                Ready = false,
                JoinedOrder = ++room.MemberOrder
            };
            var memberKey = MemberSaveKey(player.Username);
            if (!room.MemberOriginalSaveFingerprints.ContainsKey(memberKey) && IsValidFingerprint(personalSaveFingerprint))
                room.MemberOriginalSaveFingerprints[memberKey] = personalSaveFingerprint;
            if (!room.MemberOriginalProfileIds.ContainsKey(memberKey) && profileId >= 0 && profileId <= Identifier.MaximumProfileIndex)
                room.MemberOriginalProfileIds[memberKey] = profileId;
            if (room.OwnerId == ushort.MaxValue)
            {
                room.OwnerId = player.Id;
                room.OwnerName = player.Username;
            }
        }

        private static string GetPersonalSaveFingerprint(RoomActionDto action)
        {
            if (action == null) return string.Empty;
            return IsValidFingerprint(action.PersonalSaveFingerprint) ? action.PersonalSaveFingerprint : action.SaveSyncFingerprint ?? string.Empty;
        }

        private bool IsSessionRejoinAllowed(RoomRecord room, string username, string recoverySessionId,
            int profileId, string personalSaveFingerprint, out string message)
        {
            message = string.Empty;
            if (room == null || room.Settings == null || room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave) return true;
            var memberKey = MemberSaveKey(username);
            var hasProfile = room.MemberOriginalProfileIds.TryGetValue(memberKey, out var expectedProfileId);
            var hasOriginalFingerprint = room.MemberOriginalSaveFingerprints.TryGetValue(memberKey, out var expectedFingerprint) &&
                IsValidFingerprint(expectedFingerprint);
            if (!hasProfile && !hasOriginalFingerprint) return true;

            if (hasProfile && profileId != expectedProfileId)
            {
                message = "Open your original personal save slot and reconnect to this server.";
                return false;
            }

            if (!hasOriginalFingerprint)
            {
                if (string.IsNullOrWhiteSpace(room.SessionId)) return true;
                message = "This room has no verifiable personal-save identity for your previous session. The old recovery record cannot safely authorize this save; ask the host to start a new session.";
                return false;
            }
            if (!IsValidFingerprint(personalSaveFingerprint) ||
                !string.Equals(expectedFingerprint, personalSaveFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                message = "This room is bound to your original personal save. Restore the saved ItemSync session from the title screen; joining with a different save is not allowed.";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(room.SessionId) &&
                !string.Equals(room.SessionId, recoverySessionId ?? string.Empty, StringComparison.Ordinal))
            {
                message = "Open your original personal save and reconnect to this server.";
                return false;
            }
            return true;
        }

        private static bool CanManageRoom(IServerPlayer player, RoomRecord room)
        {
            return player != null && room != null && (player.Id == room.OwnerId || player.IsAuthorized);
        }

        private static bool IsPlayableTeamId(int teamId)
        {
            if (teamId >= 1 && teamId <= 4) return true;
            if (teamId < 1 || teamId > byte.MaxValue) return false;
            try
            {
                var bridge = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(assembly => assembly.GetType("HKMP.MoreTeams.MoreTeamsBridge", false))
                    .FirstOrDefault(type => type != null);
                var method = bridge == null ? null : bridge.GetMethod("IsPlayableTeam", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, null, new[] { typeof(int) }, null);
                if (method == null)
                {
                    var addon = AppDomain.CurrentDomain.GetAssemblies()
                        .Select(assembly => assembly.GetType("HKMP.MoreTeams.MoreTeamsServerAddon", false))
                        .FirstOrDefault(type => type != null);
                    method = addon?.GetMethod("HasTeam", System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                        null, new[] { typeof(int) }, null);
                }
                return method != null && method.Invoke(null, new object[] { teamId }) is bool playable && playable;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsMemberTeamAllowed(RoomRecord room, RoomMember member)
        {
            if (room == null || member == null) return false;
            return !room.Settings.TeamLockEnabled || member.TeamId == room.Settings.LockedTeamId;
        }

        private static byte GetTeamId(IServerPlayer player)
        {
            var value = Convert.ToInt32(player.Team);
            return value < 0 || value > byte.MaxValue ? (byte)0 : (byte)value;
        }

        private bool UpdateMemberTeam(RoomRecord room, IServerPlayer player)
        {
            var member = FindMember(room, player.Id);
            if (member == null) return false;
            var teamId = GetTeamId(player);
            if (member.TeamId == teamId) return false;
            if (room.Settings.Scope == RoomSyncScope.TeamWithinRoom || room.Settings.TeamLockEnabled)
                _pendingSnapshots.Remove(player.Id);
            member.TeamId = teamId;
            return true;
        }

        private void TrySendEvent(ushort playerId, SyncEventDto syncEvent)
        {
            if (syncEvent == null) return;
            ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_DELIVERY_ATTEMPT",
                "event=" + syncEvent.EventId + "; recipient=" + playerId + "; sequence=" + syncEvent.Sequence + "; category=" + syncEvent.Category);
            TrySendCollection(SyncClientPacketId.SyncEvent, new SyncEventPacket(CloneEvent(syncEvent)), playerId);
        }

        private bool TrySend(SyncClientPacketId packetId, Hkmp.Networking.Packet.IPacketData packet, ushort playerId)
        {
            try
            {
                _sender.SendSingleData(packetId, packet, playerId);
                ItemSyncDiagnostics.Record("NETWORK.SERVER", "PACKET_SENT", "kind=single; packet=" + packetId + "; player=" + playerId);
                return true;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Record("NETWORK.SERVER", "PACKET_SEND_FAILED", "kind=single; packet=" + packetId + "; player=" + playerId + "; exception=" + exception);
                ItemSyncDiagnostics.Warn("ItemSync packet send failed for player " + playerId + ": " + exception.Message);
                return false;
            }
        }

        private bool TrySendCollection<TPacket>(SyncClientPacketId packetId, TPacket packet, ushort playerId) where TPacket : Hkmp.Networking.Packet.IPacketData, new()
        {
            try
            {
                _sender.SendCollectionData(packetId, packet, playerId);
                ItemSyncDiagnostics.Record("NETWORK.SERVER", "PACKET_SENT", "kind=collection; packet=" + packetId + "; player=" + playerId);
                return true;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Record("NETWORK.SERVER", "PACKET_SEND_FAILED", "kind=collection; packet=" + packetId + "; player=" + playerId + "; exception=" + exception);
                ItemSyncDiagnostics.Warn("ItemSync chunk send failed for player " + playerId + ": " + exception.Message);
                return false;
            }
        }

        private void Persist(RoomRecord room)
        {
            if (!_persistence.IsAvailable)
            {
                room.PersistenceDirty = false;
                return;
            }
            try
            {
                _persistence.Save(new PersistedRoomDto
                {
                    DataVersion = Identifier.ProtocolVersion,
                    RoomId = room.RoomId,
                    RoomCode = room.Code,
                    RoomName = room.Name,
                    OwnerName = room.OwnerName,
                    Status = room.Status == RoomStatus.Starting ? room.StartingPreviousStatus : room.Status,
                    SessionId = room.Status == RoomStatus.Starting ? room.StartingPreviousSessionId : room.SessionId,
                    EventSequence = room.Status == RoomStatus.Starting ? room.StartingPreviousSequence : room.Sequence,
                    EmptySinceUtcTicks = room.EmptySinceUtcTicks,
                    Settings = room.Settings.Copy(),
                    HostProgressSourcePlayerId = room.HostProgressSourcePlayerId,
                    HostProgressSourceName = room.HostProgressSourceName,
                    HostSaveFingerprint = room.HostSaveFingerprint,
                    MemberSaveFingerprints = new Dictionary<string, string>(room.MemberSaveFingerprints, StringComparer.OrdinalIgnoreCase),
                    MemberOriginalSaveFingerprints = new Dictionary<string, string>(room.MemberOriginalSaveFingerprints, StringComparer.OrdinalIgnoreCase),
                    MemberOriginalProfileIds = new Dictionary<string, int>(room.MemberOriginalProfileIds, StringComparer.OrdinalIgnoreCase),
                    ItemHistory = room.ItemHistory.Select(CloneEvent).ToList(),
                    WorldStates = room.WorldStates.Values.Select(CloneState).ToList(),
                    SeenEventIds = room.SeenEvents.ToList(),
                    SeenSingleItemIds = room.SeenSingleItems.ToList()
                });
                room.PersistenceDirty = false;
            }
            catch (Exception exception)
            {
                room.PersistenceDirty = true;
                ItemSyncDiagnostics.Error("Could not persist ItemSync room " + room.Code + ": " + exception);
            }
        }

        private void RemoveReturnRooms(string roomId)
        {
            foreach (var key in _returnRooms.Where(pair => pair.Value == roomId).Select(pair => pair.Key).ToArray())
                _returnRooms.Remove(key);
        }

        private void PurgeExpiredRooms()
        {
            var now = DateTime.UtcNow.Ticks;
            foreach (var room in _roomsById.Values.Where(candidate =>
                candidate.Members.Count == 0 && candidate.EmptySinceUtcTicks > 0 &&
                now - candidate.EmptySinceUtcTicks >= EmptyRoomRetentionTicks).ToList())
            {
                RemoveReturnRooms(room.RoomId);
                _roomsById.Remove(room.RoomId);
                _roomsByCode.Remove(room.Code);
                _persistence.Delete(room.RoomId);
            }
        }

        private static bool TryConfigureRoomPassword(RoomRecord room, string password, out string message)
        {
            message = string.Empty;
            var value = (password ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                room.PasswordSalt = string.Empty;
                room.PasswordHash = string.Empty;
                return true;
            }
            if (value.Length < 4 || value.Length > 64)
            {
                message = "Room password must contain between 4 and 64 characters.";
                return false;
            }

            var salt = new byte[16];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(salt);
            using (var derive = new Rfc2898DeriveBytes(value, salt, 120000))
            {
                room.PasswordSalt = Convert.ToBase64String(salt);
                room.PasswordHash = Convert.ToBase64String(derive.GetBytes(32));
            }
            return true;
        }

        private static bool VerifyRoomPassword(RoomRecord room, string password)
        {
            if (room == null) return false;
            if (string.IsNullOrEmpty(room.PasswordHash)) return true;
            if (string.IsNullOrWhiteSpace(password) || password.Length > 64 || string.IsNullOrEmpty(room.PasswordSalt)) return false;
            try
            {
                var salt = Convert.FromBase64String(room.PasswordSalt);
                var expected = Convert.FromBase64String(room.PasswordHash);
                if (salt.Length != 16 || expected.Length != 32) return false;
                byte[] actual;
                using (var derive = new Rfc2898DeriveBytes(password.Trim(), salt, 120000)) actual = derive.GetBytes(expected.Length);
                var difference = 0;
                for (var index = 0; index < expected.Length; index++) difference |= expected[index] ^ actual[index];
                return difference == 0;
            }
            catch
            {
                return false;
            }
        }

        private void RejectEvent(ushort playerId, SyncEventDto syncEvent, string message)
        {
            var eventId = syncEvent != null && Guid.TryParseExact(syncEvent.EventId, "N", out _) ? syncEvent.EventId : string.Empty;
            ItemSyncDiagnostics.Record("SYNC.SERVER", "SYNC_EVENT_REJECTED", "player=" + playerId + "; event=" + eventId + "; reason=" + message);
            SendResult(playerId, false, message, false, eventId);
        }

        private bool HasActiveRoomSession()
        {
            return _roomsById.Values.Any(room => room.Status == RoomStatus.Running || room.Status == RoomStatus.Starting);
        }

        private void ApplyGlobalSaveSettings(RoomSettingsDto settings)
        {
            if (settings == null) return;
            settings.SaveSyncMode = _globalSaveSettings.SaveSyncMode;
            settings.SaveSyncModeAdminLocked = _globalSaveSettings.SaveSyncModeAdminLocked;
        }

        private void BroadcastAllRoomStates()
        {
            foreach (var room in _roomsById.Values.ToList())
                BroadcastRoomState(room);
        }

        private void ValidateSettings(RoomSettingsDto settings, bool validateTeamAvailability = true)
        {
            settings.MaxPlayers = Math.Max(2, Math.Min(MaximumMembersHardLimit, settings.MaxPlayers));
            if (!Enum.IsDefined(typeof(RoomSyncScope), settings.Scope)) settings.Scope = RoomSyncScope.RoomWide;
            if (!Enum.IsDefined(typeof(InitialProgressPolicy), settings.InitialProgress)) settings.InitialProgress = InitialProgressPolicy.MergeProgress;
            settings.ApplyWorldRules();
            settings.SavePolicy = SaveAccessPolicy.AllowAnySave;
            settings.RequiredSaveFingerprint = string.Empty;
            settings.SaveReferenceSetBy = string.Empty;
            settings.SavePolicyAdminLocked = false;
            if (settings.SaveSyncMode != SaveSyncMode.HostSharedSave) settings.SaveSyncMode = SaveSyncMode.PersonalSave;
            if (settings.TeamLockEnabled && (settings.LockedTeamId == 0 || (validateTeamAvailability && !IsPlayableTeamId(settings.LockedTeamId)))) settings.TeamLockEnabled = false;
            if (!settings.TeamLockEnabled) settings.LockedTeamId = 0;
            settings.Scope = settings.TeamLockEnabled ? RoomSyncScope.TeamWithinRoom : RoomSyncScope.RoomWide;
        }

        private static bool ValidateEvent(SyncEventDto syncEvent)
        {
            if (syncEvent.SchemaVersion != Identifier.ProtocolVersion) return false;
            if (!Guid.TryParseExact(syncEvent.EventId, "N", out _)) return false;
            if (!Enum.IsDefined(typeof(SyncCategory), syncEvent.Category) ||
                !Enum.IsDefined(typeof(SyncSubcategory), syncEvent.Subcategory) ||
                !Enum.IsDefined(typeof(SyncOperation), syncEvent.Operation)) return false;
            if (string.IsNullOrWhiteSpace(syncEvent.StateId) || syncEvent.StateId.Length > 256) return false;
            if (syncEvent.Payload == null) return false;
            if (syncEvent.StateId == "playerdata/geo" && (syncEvent.Category != SyncCategory.WorldProgress ||
                !int.TryParse(syncEvent.Payload, out var balance) || balance < 0)) return false;
            if (syncEvent.Category == SyncCategory.Items || syncEvent.Category == SyncCategory.Collectibles)
            {
                if (syncEvent.Operation != SyncOperation.Grant || syncEvent.Payload.Length > 128 || string.IsNullOrWhiteSpace(syncEvent.ItemSyncId) || syncEvent.ItemSyncId.Length > 256) return false;
                if (syncEvent.Persistence != "Single" && syncEvent.Persistence != "Persistent" && syncEvent.Persistence != "SemiPersistent") return false;
            }
            else
            {
                if (syncEvent.Payload.Length > 1200) return false;
                if (syncEvent.Category == SyncCategory.ItemChangerVisit)
                {
                    if (syncEvent.Operation != SyncOperation.AddVisitFlags) return false;
                    try
                    {
                        var payload = JsonConvert.DeserializeObject<VisitStatePayloadDto>(syncEvent.Payload);
                        if (payload == null || payload.Flags < 0 || payload.PreviewType > 2 || payload.PreviewTexts == null || payload.PreviewTexts.Length > 8) return false;
                        if (!payload.PreviewTexts.All(value => value == null || value.Length <= 128)) return false;
                    }
                    catch
                    {
                        return false;
                    }
                }
                else if (syncEvent.Operation != SyncOperation.SetState)
                {
                    return false;
                }
            }
            if (syncEvent.ItemSyncId != null && syncEvent.ItemSyncId.Length > 256) return false;
            return true;
        }

        private static string StableEventId(string value)
        {
            using (var md5 = System.Security.Cryptography.MD5.Create())
            {
                var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(value ?? string.Empty));
                return new Guid(hash).ToString("N");
            }
        }

        private static string StateKey(RoomSyncScope scope, byte teamId, SyncCategory category, string stateId)
        {
            var group = scope == RoomSyncScope.TeamWithinRoom ? teamId.ToString() : "0";
            return group + ":" + ((byte)category).ToString() + ":" + stateId;
        }

        private static string SingleItemKey(byte teamId, string itemSyncId)
        {
            return teamId.ToString() + ":" + (itemSyncId ?? string.Empty);
        }

        private static WorldStateDto MergeWorldState(WorldStateDto oldState, WorldStateDto newState)
        {
            if (oldState.Category == SyncCategory.ItemChangerVisit && oldState.Operation == SyncOperation.AddVisitFlags && newState.Operation == SyncOperation.AddVisitFlags)
            {
                var previous = JsonConvert.DeserializeObject<VisitStatePayloadDto>(oldState.Payload ?? string.Empty) ?? new VisitStatePayloadDto();
                var current = JsonConvert.DeserializeObject<VisitStatePayloadDto>(newState.Payload ?? string.Empty) ?? new VisitStatePayloadDto();
                current.Flags |= previous.Flags;
                if (current.PreviewType == 0 && previous.PreviewType != 0)
                {
                    current.PreviewType = previous.PreviewType;
                    current.PreviewTexts = previous.PreviewTexts;
                }
                newState.Payload = JsonConvert.SerializeObject(current);
            }
            else if (oldState.Category != SyncCategory.Switches && oldState.Category != SyncCategory.Doors && oldState.Subcategory != SyncSubcategory.DoorsAndGates && string.Equals(oldState.Payload, "true", StringComparison.OrdinalIgnoreCase))
            {
                newState.Payload = "true";
            }
            return newState;
        }

        private static WorldStateDto CloneState(WorldStateDto state)
        {
            return new WorldStateDto
            {
                Category = state.Category,
                Subcategory = state.Subcategory,
                StateId = state.StateId,
                Payload = state.Payload,
                Operation = state.Operation,
                EventId = state.EventId,
                TeamId = state.TeamId,
                Sequence = state.Sequence,
                SenderId = state.SenderId,
                SenderName = state.SenderName
            };
        }

        private static SyncEventDto CloneEvent(SyncEventDto syncEvent)
        {
            return new SyncEventDto
            {
                EventId = syncEvent.EventId,
                RoomId = syncEvent.RoomId,
                SessionId = syncEvent.SessionId,
                SenderId = syncEvent.SenderId,
                SenderName = syncEvent.SenderName,
                Sequence = syncEvent.Sequence,
                SchemaVersion = syncEvent.SchemaVersion,
                SenderTeamId = syncEvent.SenderTeamId,
                Category = syncEvent.Category,
                Subcategory = syncEvent.Subcategory,
                Operation = syncEvent.Operation,
                StateId = syncEvent.StateId,
                ItemSyncId = syncEvent.ItemSyncId,
                Persistence = syncEvent.Persistence,
                Payload = syncEvent.Payload,
                CreatedUtcTicks = syncEvent.CreatedUtcTicks
            };
        }

        private static string NormalizeRoomCode(string code)
        {
            return (code ?? string.Empty).Trim().ToUpperInvariant();
        }

        private static bool IsValidRoomCode(string code)
        {
            if (code == null || code.Length < 4 || code.Length > MaximumRoomCodeLength) return false;
            return code.All(character => CodeAlphabet.IndexOf(character) >= 0);
        }

        private string GenerateRoomCode()
        {
            for (var attempt = 0; attempt < 64; attempt++)
            {
                var chars = new char[6];
                for (var i = 0; i < chars.Length; i++) chars[i] = CodeAlphabet[_random.Next(CodeAlphabet.Length)];
                var code = new string(chars);
                if (!_roomsByCode.ContainsKey(code)) return code;
            }
            throw new InvalidOperationException("Could not allocate a unique room code.");
        }
    }
}
