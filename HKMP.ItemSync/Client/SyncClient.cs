using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.IO;
using System.Text;
using Hkmp.Api.Client;
using Hkmp.Api.Client.Networking;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using HkmpItemSync.ItemChangerIntegration;
using HkmpItemSync.Diagnostics;
using HkmpItemSync.Teams;
using HkmpItemSync.Shared;
using HkmpItemSync.World;
using Modding;
using Newtonsoft.Json;
using UnityEngine.SceneManagement;
using UnityEngine;

namespace HkmpItemSync.Client
{
    public sealed class SyncClient : IDisposable
    {
        private static string SavedRoomCodeKey => "HKMP.ItemSync.ActiveRoomCode" + SessionRecoveryStore.InstanceSuffix;
        private static string LastRoomCodeKey => "HKMP.ItemSync.LastRoomCode" + SessionRecoveryStore.InstanceSuffix;
        private const string ReceivedItemMessagesKey = "HKMP.ItemSync.ShowReceivedItemMessages";
        private const string ReceivedItemSenderKey = "HKMP.ItemSync.ShowReceivedItemSender";
        private const string PreferredTeamKey = "HKMP.ItemSync.PreferredTeam";
        private const string PendingEventsSuffix = ".PendingEvents";
        private const int MaximumSnapshotBytes = Identifier.MaximumSnapshotBytes;
        private const int MaximumSnapshotChunks = Identifier.MaximumSnapshotChunks;
        private const int MaximumPendingEvents = 128;
        private readonly SyncClientAddon _addon;
        private readonly IClientApi _api;
        private readonly IClientAddonNetworkSender<SyncServerPacketId> _sender;
        private readonly IClientAddonNetworkReceiver<SyncClientPacketId> _receiver;
        private readonly HashSet<string> _appliedEventIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, SyncEventDto> _outgoingEvents = new Dictionary<string, SyncEventDto>(StringComparer.Ordinal);
        private string _outgoingEventStorageKey = string.Empty;
        private string _lastRoomPassword = string.Empty;
        private BaselineRequestDto _pendingBaselineRequest;
        private float _pendingBaselineDeadline;
        private readonly List<SyncEventDto> _bufferedEvents = new List<SyncEventDto>();
        private readonly List<string> _recentEvents = new List<string>();
        private readonly List<RoomSummaryDto> _availableRooms = new List<RoomSummaryDto>();
        private RoomSettingsDto _globalSaveSettings = new RoomSettingsDto();
        private bool _canManageGlobalSaveSettings;
        private bool _isServerAdmin;
        private readonly ItemChangerAdapter _itemChanger;
        private SnapshotTransfer _snapshotTransfer;
        private SnapshotSend _baselineSend;
        private float _nextBaselineChunk;
        private float _nextProfileAttempt;
        private RoomSnapshotDto _pendingSnapshot;
        private bool _snapshotPending;
        private bool _checkpointLoaded;
        private bool _initialized;
        private bool _directoryAfterRefresh;
        private int _lastTransferFrame = -1;
        private int _lastObservedTeamId = int.MinValue;
        private int _lastRequestedLockedTeamId;
        private float _nextTeamSelectionAttempt;
        private bool _lockedTeamRefreshPending;
        private long _lastAppliedSequence;
        private bool _disposed;
        private bool _itemSyncServerResponded;
        private float _roomEntryDeadline;
        private int _incomingSaveProfileId = -1;
        private float _nextOutgoingRetryTime;
        private float _nextSnapshotRequestTime;
        private bool _pendingRecoveryProfileValidation;
        private bool _pendingRecoveryRoomConfirmation;
        private float _hostLookupDeadline;
        private float _nextHostLookup;
        private bool _waitingForHostArchive;
        private bool _resumeHostOnSelection;
        private bool _waitingForSharedRoom;
        private float _recoveryRetryAt;
        private float _recoveryRetryDeadline;
        private bool _preserveRecoverySnapshotOnDisconnect;
        private string _pendingRecoveryRoomId = string.Empty;
        private string _pendingRecoverySessionId = string.Empty;
        private string _pendingRecoveryRoomCode = string.Empty;
        private SessionRecoverySnapshot _recoverySnapshot;
        private long _nextRecoveryPersistUtcTicks;
        private long _nextLocalStoreFlushUtcTicks;
        private bool _outgoingEventsDirty;
        private bool _checkpointDirty;
        private bool _hasSessionRecoverySnapshot;
        private float _nextRecoveryCheckTime;
        private float _nextPlayableTeamRefreshTime;
        private float _nextSaveArchiveUploadTime;
        private float _nextSaveTransferChunkSendTime;
        private float _nextPendingSaveTransitionAttemptTime;
        private float _pendingSaveTransitionRetryDelay = 0.5f;
        private bool _waitingForTitleSceneReady;
        private bool _returningForImport;
        private bool _applyingPendingSaveTransition;
        private bool _deferPersonalRestoreUntilNextTitleEntry;
        private readonly Queue<QueuedSaveTransferChunk> _pendingSaveTransferChunks = new Queue<QueuedSaveTransferChunk>();
        private string _lastUploadedSaveArchiveHash = string.Empty;
        private string _pendingSaveArchiveHash = string.Empty;
        private string _activeSaveRoomId = string.Empty;
        private bool _leaveAfterSaveUpload;
        private float _memberUploadDeadline;
        private string _memberTransferId;
        private bool _repeatMemberUpload;
        private bool _sendingDeferredLeave;
        private bool _restorePersonalAfterCheckpointAck;
        private bool _resumeAfterCheckpoint;
        private TitleCheckpoint _titleCheckpoint;
        private bool _resumingLocalCheckpoint;

        private sealed class TitleCheckpoint
        {
            public string RoomId;
            public string SessionId;
            public int ProfileId;
            public byte[] Archive;
        }
        private bool _requestingSharedLoad;
        private SharedSaveLoad _sharedSaveLoad;
        private bool _sharedSaveRetryNeeded;
        private bool _sharedSaveLoaded;
        private string _importFingerprint;
        private float _saveRefreshAfter;
        private int _roomProfileId = -1;
        private bool _personalSaveRestoredWhileInRoom;
        private byte[] _pendingHostSaveArchive;
        private PendingHostSaveUpload _pendingHostSaveUpload;
        private SaveArchiveTransfer _saveArchiveTransfer;

        private sealed class SharedSaveLoad
        {
            internal string RoomId;
            internal int ProfileId;
            internal float Deadline;
        }

        private sealed class PendingHostSaveUpload
        {
            public string TransferId;
            public string RoomId;
            public string SessionId;
            public int ByteCount;
            public string SaveFingerprint;
            public string ArchiveSha256;
            public List<string> Chunks;
            public float StartedAt;
            public int RetryCount;
            public int PublicationRetryCount;
            public int SentChunkCount;
            public bool AwaitingHeaderAcknowledgement;
            public bool AwaitingPublicationAcknowledgement;
        }
        private sealed class QueuedSaveTransferChunk
        {
            public string TransferId;
            public SaveTransferChunkPacket Packet;
            public bool IsHostUpload;
            public int FailedAttempts;
        }

        private string _pendingSaveImportSessionId = string.Empty;
        private int[] _cachedPlayableTeamIds;
        private sealed class SaveArchiveTransfer
        {
            public string TransferId;
            public string RoomId;
            public string SessionId;
            public int Purpose;
            public int ChunkCount;
            public int ByteCount;
            public int EncodedLength;
            public int ReportedProgress;
            public string SaveFingerprint;
            public string ArchiveSha256;
            public float StartedAt;
            public byte[] CompletedArchive;
            public readonly Dictionary<int, string> Chunks = new Dictionary<int, string>();
        }

        private sealed class SnapshotTransfer
        {
            public string TransferId;
            public string SessionId;
            public int ChunkCount;
            public int ByteCount;
            public long Sequence;
            public float StartedAt;
            public readonly Dictionary<int, string> Chunks = new Dictionary<int, string>();
        }

        public static SyncClient Instance { get; private set; }
        internal object HkmpApiRoot => _api;
        internal static event Action<SyncClient> InstanceChanged;
        public RoomInfoDto CurrentRoom { get; private set; } = new RoomInfoDto();
        internal WorldStateEngine WorldStates { get; }
        public ushort LocalPlayerId => CurrentRoom?.Members?.FirstOrDefault(member => member?.IsSelf == true)?.PlayerId ?? 0;
        public string Username
        {
            get
            {
                if (!_api.NetClient.IsConnected) return string.Empty;
                try { return _api.ClientManager.Username ?? string.Empty; }
                catch { return string.Empty; }
            }
        }
        public string LastResult { get; private set; } = string.Empty;
        public bool ShowReceivedItemMessages { get; private set; } = true;
        public bool ShowReceivedItemSender { get; private set; } = true;
        public IReadOnlyList<string> RecentEvents => _recentEvents;
        public IReadOnlyList<RoomSummaryDto> AvailableRooms => _availableRooms;
        public bool RoomDirectoryLoaded { get; private set; }
        public bool CanManageGlobalSaveSettings => IsConnected && _canManageGlobalSaveSettings;
        public bool IsServerAdmin => _isServerAdmin;
        public RoomSettingsDto GlobalSaveSettings => _globalSaveSettings == null ? new RoomSettingsDto() : _globalSaveSettings.Copy();
        public bool CanPublishGlobalHostSave => CanManageGlobalSaveSettings &&
            !_availableRooms.Any(room => room.Status == RoomStatus.Running || room.Status == RoomStatus.Starting);
        public bool ItemSyncServerResponded => _itemSyncServerResponded;
        internal bool IsRoomSaveReady => HasRoomProfile();
        internal bool IsReceivingHostSave => _waitingForHostArchive || _waitingForSharedRoom ||
            _saveArchiveTransfer != null || HasPendingSaveImport || _sharedSaveLoad != null;
        internal bool SharedSaveNeedsRetry => _sharedSaveRetryNeeded;
        internal bool CanRetryRoomSave => SharedSaveNeedsRetry && CurrentRoom?.IsInRoom == true &&
            CurrentRoom.Settings?.SaveSyncMode == SaveSyncMode.HostSharedSave && !IsReceivingHostSave;
        internal bool IsProgressReady => ItemChangerReady && ReadyForRoomProgress() && !_snapshotPending;
        public bool ItemChangerReady => _itemChanger != null && _itemChanger.IsSaveLoaded;
        public int ItemChangerRegisteredItems => _itemChanger == null ? 0 : _itemChanger.RegisteredItemCount;
        public bool IsConnected => _api.NetClient.IsConnected;
        public string LastRoomCode => UnityEngine.PlayerPrefs.GetString(LastRoomCodeKey, string.Empty);
        public bool HasSessionRecoverySnapshot => _hasSessionRecoverySnapshot;
        public bool CanResumeSavedRoom => _hasSessionRecoverySnapshot && _recoverySnapshot != null &&
            Guid.TryParseExact(_recoverySnapshot.RoomId, "N", out _) &&
            !string.IsNullOrWhiteSpace(_recoverySnapshot.RoomCode) &&
            (_recoverySnapshot.SaveSyncMode != SaveSyncMode.PersonalSave ||
             !string.IsNullOrWhiteSpace(_recoverySnapshot.SessionId) &&
             _recoverySnapshot.ProfileId >= 0 && _recoverySnapshot.ProfileId <= Identifier.MaximumProfileIndex);
        public bool CanResumeAdminSharedSave => CanResumeSavedRoom;
        public string SavedRoomAccessCode => _recoverySnapshot == null ? string.Empty :
            _recoverySnapshot.RoomCode + (string.IsNullOrWhiteSpace(_recoverySnapshot.RoomPassword) ? string.Empty : ":" + _recoverySnapshot.RoomPassword);
        public bool CanPublishHostSave => IsConnected && CurrentRoom != null && CurrentRoom.IsInRoom &&
            CurrentRoom.CanManage && CurrentRoom.Settings != null &&
            CurrentRoom.Status != RoomStatus.Running && CurrentRoom.Status != RoomStatus.Starting;

        public bool CanPublishHostSaveForRoom(string roomCode)
        {
            var room = _availableRooms.FirstOrDefault(candidate =>
                string.Equals(candidate.RoomCode, roomCode ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            return IsConnected && room != null && room.CanManage &&
                !_availableRooms.Any(candidate => candidate.Status == RoomStatus.Running || candidate.Status == RoomStatus.Starting);
        }
        private byte[] _pendingImportArchive;
        public bool HasPendingSaveImport => _pendingImportArchive != null;
        internal bool IsChangingSharedSave => HasPendingSaveImport || _sharedSaveLoad != null ||
            _sharedSaveLoaded && _deferPersonalRestoreUntilNextTitleEntry && SaveProfileService.IsOnTitleScene;
        public int CurrentTeamId => MoreTeamsCompatibility.GetCurrentTeamId(_api.ClientManager);
        public int PreferredTeamId => UnityEngine.PlayerPrefs.GetInt(PreferredTeamKey, 0);
        public event Action StateChanged;
        public event Action RoomDirectoryUpdated;

        public SyncClient(SyncClientAddon addon, IClientApi api)
        {
            _addon = addon;
            _api = api;
            SessionRecoveryStore.ConfigureInstance(UnityEngine.Application.dataPath);
            _recoverySnapshot = SessionRecoveryStore.Load();
            _hasSessionRecoverySnapshot = _recoverySnapshot != null;
            if (_recoverySnapshot != null) _lastRoomPassword = _recoverySnapshot.RoomPassword ?? string.Empty;
            if (_recoverySnapshot != null && _recoverySnapshot.SaveSyncMode != SaveSyncMode.PersonalSave &&
                SaveProfileService.HasPersonalBackup(_recoverySnapshot.RoomId, _recoverySnapshot.ProfileId))
            {
                SaveProfileService.RequestPersonalRestore(_recoverySnapshot.RoomId, _recoverySnapshot.ProfileId);
            }
            ShowReceivedItemMessages = UnityEngine.PlayerPrefs.GetInt(ReceivedItemMessagesKey, 1) != 0;
            ShowReceivedItemSender = UnityEngine.PlayerPrefs.GetInt(ReceivedItemSenderKey, 1) != 0;
            _sender = _api.NetClient.GetNetworkSender<SyncServerPacketId>(_addon);
            _receiver = _api.NetClient.GetNetworkReceiver<SyncClientPacketId>(_addon, Instantiate);
            WorldStates = new WorldStateEngine(TrySendEvent);
            _itemChanger = new ItemChangerAdapter(TrySendEvent);
            _itemChanger.Hooked += OnItemChangerHooked;
            if (SaveProfileService.IsAtTitleScreen) RestorePersonalProfileAtTitle();
            Instance = this;
            InstanceChanged?.Invoke(this);
        }

        public void Initialize()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SyncClient));
            if (_initialized) return;
            _initialized = true;
            ItemSyncDiagnostics.Record("CLIENT.LIFECYCLE", "SYNC_CLIENT_INITIALIZE", "connected=" + _api.NetClient.IsConnected);
            _receiver.RegisterPacketHandler<RoomStatePacket>(SyncClientPacketId.RoomState, packet => OnRoomState(packet.Data));
            _receiver.RegisterPacketHandler<SnapshotHeaderPacket>(SyncClientPacketId.SnapshotHeader, OnSnapshotHeader);
            _receiver.RegisterPacketHandler<SnapshotChunkPacket>(SyncClientPacketId.SnapshotChunk, OnSnapshotChunk);
            _receiver.RegisterPacketHandler<SyncEventPacket>(SyncClientPacketId.SyncEvent, packet => OnSyncEvent(packet.Data));
            _receiver.RegisterPacketHandler<OperationResultPacket>(SyncClientPacketId.OperationResult, packet => OnOperationResult(packet.Data));
            _receiver.RegisterPacketHandler<BaselineRequestPacket>(SyncClientPacketId.BaselineRequest, packet => OnBaselineRequest(packet.Data));
            _receiver.RegisterPacketHandler<RoomDirectoryPacket>(SyncClientPacketId.RoomDirectory, packet => OnRoomDirectory(packet.Data));
            _receiver.RegisterPacketHandler<SaveTransferRequestPacket>(SyncClientPacketId.SaveTransferRequest, packet => OnSaveTransferRequest(packet.Data));
            _receiver.RegisterPacketHandler<SaveTransferHeaderPacket>(SyncClientPacketId.SaveTransferHeader, OnSaveTransferHeader);
            _receiver.RegisterPacketHandler<SaveTransferChunkPacket>(SyncClientPacketId.SaveTransferChunk, OnSaveTransferChunk);
            _api.ClientManager.ConnectEvent += OnConnect;
            _api.ClientManager.DisconnectEvent += OnDisconnect;
            On.GameManager.LoadGame += OnLoadGame;
            ModHooks.SavegameLoadHook += OnSavegameLoad;
            ModHooks.HeroUpdateHook += OnHeroUpdate;
            ModHooks.ApplicationQuitHook += Dispose;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnSceneChanged;
            if (_api.NetClient.IsConnected) OnConnect();
        }

        public bool TryGetRoom(out RoomInfoDto room)
        {
            room = CurrentRoom;
            return room != null && room.IsInRoom;
        }

        public void SendAction(RoomActionKind action, string roomCode = null, string roomName = null, bool ready = false, RoomSettingsDto settings = null)
        {
            SendActionInternal(action, roomCode, roomName, ready, settings, action == RoomActionKind.Refresh ? _lastRoomPassword : string.Empty);
        }

        public void KickRoomMember(ushort targetPlayerId)
        {
            if (CurrentRoom == null || !CurrentRoom.IsInRoom || !CurrentRoom.CanManage)
            {
                LastResult = "Only the room owner or a server administrator can kick participants.";
                StateChanged?.Invoke();
                return;
            }

            SendActionInternal(RoomActionKind.KickMember, null, null, false, null, string.Empty, targetPlayerId);
        }

        public void JoinRoom(string roomCode, string password)
        {
            _lastRoomPassword = (password ?? string.Empty).Trim();
            var room = _availableRooms.FirstOrDefault(candidate =>
                string.Equals(candidate.RoomCode, roomCode, StringComparison.OrdinalIgnoreCase));
            if (room != null && room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave && CurrentRoom?.IsInRoom != true)
            {
                CancelHostLookup();
                JoinSharedRoom(room);
                return;
            }
            SendActionInternal(RoomActionKind.Join, roomCode, null, false, null, _lastRoomPassword);
        }

        public void CreateRoom(string roomCode, string roomName, RoomSettingsDto settings, string password)
        {
            _lastRoomPassword = (password ?? string.Empty).Trim();
            SendActionInternal(RoomActionKind.Create, roomCode, roomName, false, settings, _lastRoomPassword);
        }

        public bool JoinRoomWithAccessCode(string accessCode)
        {
            if (!TrySplitRoomAccessCode(accessCode, out var roomCode, out var password) || string.IsNullOrWhiteSpace(roomCode))
            {
                LastResult = "Enter a room code or CODE:PASSWORD.";
                StateChanged?.Invoke();
                return false;
            }
            JoinRoom(roomCode, password);
            return true;
        }

        public bool CreateRoomWithAccessCode(string accessCode, string roomName, RoomSettingsDto settings)
        {
            var hasAccessCode = !string.IsNullOrWhiteSpace(accessCode);
            if (!TrySplitRoomAccessCode(accessCode, out var roomCode, out var password) ||
                hasAccessCode && string.IsNullOrWhiteSpace(roomCode))
            {
                LastResult = "Use CODE:PASSWORD with a 4–64 character password.";
                StateChanged?.Invoke();
                return false;
            }
            CreateRoom(roomCode, roomName, settings, password);
            return true;
        }

        private static bool TrySplitRoomAccessCode(string accessCode, out string roomCode, out string password)
        {
            var value = (accessCode ?? string.Empty).Trim();
            var separator = value.IndexOf(':');
            roomCode = (separator < 0 ? value : value.Substring(0, separator)).Trim().ToUpperInvariant();
            password = separator < 0 ? string.Empty : value.Substring(separator + 1).Trim();
            return password.Length <= 64 && (separator < 0 || password.Length >= 4);
        }

        private void SendActionInternal(RoomActionKind action, string roomCode, string roomName, bool ready, RoomSettingsDto settings, string roomPassword, ushort targetPlayerId = 0)
        {
            if (action == RoomActionKind.Join || action == RoomActionKind.Create || action == RoomActionKind.Leave)
            {
                CancelHostLookup();
                _resumeHostOnSelection = false;
                ClearPendingRecoveryTarget();
            }
            if (!_api.NetClient.IsConnected)
            {
                ItemSyncDiagnostics.Record("ROOM.CLIENT", "ROOM_ACTION_SKIPPED", "action=" + action + "; reason=HKMP-not-connected");
                return;
            }
            ItemSyncDiagnostics.Record("ROOM.CLIENT", "ROOM_ACTION_SEND", "action=" + action + "; code=" + (roomCode ?? string.Empty) + "; room=" + (CurrentRoom == null ? string.Empty : CurrentRoom.RoomId));
            if (action == RoomActionKind.Leave && CurrentRoom != null && CurrentRoom.IsInRoom)
            {
                UnityEngine.PlayerPrefs.SetString(LastRoomCodeKey, CurrentRoom.RoomCode ?? string.Empty);
                UnityEngine.PlayerPrefs.Save();
                if (CurrentRoom.Settings != null &&
                    CurrentRoom.Settings.SaveSyncMode != SaveSyncMode.PersonalSave &&
                    !_sendingDeferredLeave)
                {
                    if (!SaveProfileService.IsAtTitleScreen)
                    {
                        LastResult = "Return to the title screen to save and leave.";
                        StateChanged?.Invoke();
                        return;
                    }
                    var hasRoomProgressToSave = (!_sharedSaveRetryNeeded || _sharedSaveLoaded) &&
                        SessionSaveSlotService.GetActiveRoomProfileId(CurrentRoom.RoomId) >= 0;
                    if (!_personalSaveRestoredWhileInRoom && hasRoomProgressToSave && SendMemberSaveArchive(true))
                    {
                        _leaveAfterSaveUpload = true;
                        LastResult = "Saving room progress…";
                        StateChanged?.Invoke();
                        return;
                    }
                    if (_personalSaveRestoredWhileInRoom || !hasRoomProgressToSave)
                    {
                        _sendingDeferredLeave = true;
                        try { SendActionInternal(RoomActionKind.Leave, null, null, false, null, string.Empty); }
                        finally { _sendingDeferredLeave = false; }
                        return;
                    }

                    LastResult = string.IsNullOrEmpty(LastResult)
                        ? "Upload failed. You are still in the room."
                        : LastResult + " You are still in the room.";
                    StateChanged?.Invoke();
                    return;
                }
            }
            if (action == RoomActionKind.Join && !string.IsNullOrWhiteSpace(roomCode))
            {
                UnityEngine.PlayerPrefs.SetString(LastRoomCodeKey, roomCode.Trim().ToUpperInvariant());
                UnityEngine.PlayerPrefs.Save();
            }
            var profileSyncFingerprint = string.Empty;
            var sharedSave = _waitingForSharedRoom || _waitingForHostArchive ||
                RoomDirectoryLoaded && _globalSaveSettings.SaveSyncMode != SaveSyncMode.PersonalSave;
            if (!sharedSave && (action == RoomActionKind.Join || action == RoomActionKind.Refresh || action == RoomActionKind.Create))
                SaveProfileService.TryComputeActiveProfileFingerprint(GetCurrentProfileId(), out profileSyncFingerprint, out _);
            var packet = new RoomActionPacket(new RoomActionDto
            {
                Action = action,
                AcceptCompressedSaveDownload = true,
                RoomCode = roomCode ?? string.Empty,
                RoomName = roomName ?? string.Empty,
                Ready = ready,
                Settings = settings == null ? (CurrentRoom != null && CurrentRoom.Settings != null ? CurrentRoom.Settings.Copy() : new RoomSettingsDto()) : settings.Copy(),
                SaveSyncFingerprint = profileSyncFingerprint,
                IsAtTitleScreen = SaveProfileService.IsAtTitleScreen,
                RoomPassword = roomPassword ?? string.Empty,
                ProfileId = GetCurrentProfileId(),
                RecoverySessionId = action == RoomActionKind.Refresh && _recoverySnapshot != null &&
                    string.Equals(_recoverySnapshot.RoomCode, roomCode ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                    ? _recoverySnapshot.SessionId ?? string.Empty : string.Empty,
                PersonalSaveFingerprint = !sharedSave && action == RoomActionKind.Refresh && _recoverySnapshot != null &&
                    string.Equals(_recoverySnapshot.RoomCode, roomCode ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                    ? GetCurrentPersonalSaveFingerprint(_recoverySnapshot, profileSyncFingerprint)
                    : profileSyncFingerprint,
                TargetPlayerId = targetPlayerId
            });
            if (!TrySend(SyncServerPacketId.RoomAction, packet))
            {
                if (action == RoomActionKind.Refresh)
                {
                    CancelHostLookup();
                    ClearPendingRecoveryTarget();
                    if (_directoryAfterRefresh) RequestRoomDirectory();
                }
                if (action == RoomActionKind.Join || action == RoomActionKind.Create || action == RoomActionKind.Refresh)
                {
                    LastResult = "HKMP could not queue the room request. Check the server connection and try again.";
                    StateChanged?.Invoke();
                }
                return;
            }
            if (action == RoomActionKind.Leave) _lastRoomPassword = string.Empty;
            if (action == RoomActionKind.Join || action == RoomActionKind.Create ||
                action == RoomActionKind.Refresh && !string.IsNullOrWhiteSpace(roomCode) && (CurrentRoom == null || !CurrentRoom.IsInRoom))
            {
                _roomEntryDeadline = Time.unscaledTime + 15f;
                _saveArchiveTransfer = null;
                if (_recoveryRetryDeadline <= 0f) LastResult = "Joining room…";
                StateChanged?.Invoke();
            }
        }

        public bool TrySelectTeam(int teamId)
        {
            if (!_api.NetClient.IsConnected)
            {
                LastResult = "Connect to an HKMP server before selecting a team.";
                StateChanged?.Invoke();
                return false;
            }
            if (CurrentRoom != null && CurrentRoom.IsInRoom)
                return TrySelectRoomTeam(teamId);
            if (!MoreTeamsCompatibility.GetPlayableTeamIds().Contains(teamId))
            {
                LastResult = "This team is unavailable.";
                StateChanged?.Invoke();
                return false;
            }
            var selected = MoreTeamsCompatibility.TrySelectTeam(teamId, _api.ClientManager, _api.NetClient);
            LastResult = selected
                ? "Requested team change to " + MoreTeamsCompatibility.GetTeamName(teamId) + "."
                : "HKMP could not queue the selected team change. Check that HKMP.MoreTeams is loaded and teams are enabled.";
            if (selected) SavePreferredTeam(teamId);
            else ItemSyncDiagnostics.Warn(LastResult);
            StateChanged?.Invoke();
            return selected;
        }

        public bool TrySelectRoomTeam(int teamId)
        {
            if (CurrentRoom == null || !CurrentRoom.IsInRoom || !_api.NetClient.IsConnected)
            {
                LastResult = "Join an ItemSync room before selecting its team.";
                return false;
            }
            if (CurrentRoom.Settings.TeamLockEnabled && teamId != CurrentRoom.Settings.LockedTeamId)
            {
                LastResult = "The host requires team " + MoreTeamsCompatibility.GetTeamName(CurrentRoom.Settings.LockedTeamId) + ".";
                return false;
            }
            if (!MoreTeamsCompatibility.GetPlayableTeamIds().Contains(teamId))
            {
                LastResult = "This team is unavailable.";
                return false;
            }
            var selected = MoreTeamsCompatibility.TrySelectTeam(teamId, _api.ClientManager, _api.NetClient);
            LastResult = selected
                ? "Requested team change to " + MoreTeamsCompatibility.GetTeamName(teamId) + "."
                : "HKMP could not queue the selected team change. Check that HKMP.MoreTeams is loaded and teams are enabled.";
            if (selected)
            {
                SavePreferredTeam(teamId);
                _lastRequestedLockedTeamId = teamId;
                _nextTeamSelectionAttempt = Time.unscaledTime + 2f;
                _lockedTeamRefreshPending = true;
                if (CurrentTeamId == teamId)
                {
                    _lockedTeamRefreshPending = false;
                    RequestSnapshot();
                }
            }
            else ItemSyncDiagnostics.Warn(LastResult);
            StateChanged?.Invoke();
            return selected;
        }

        public void RequestSnapshot()
        {
            ItemSyncDiagnostics.Record("SNAPSHOT.CLIENT", "SNAPSHOT_REQUESTED", CurrentRoom == null ? "no-room" : "room=" + CurrentRoom.RoomId + "; session=" + CurrentRoom.SessionId);
            SendAction(RoomActionKind.RequestSnapshot);
        }

        public bool UpdateGlobalSaveSettings(RoomSettingsDto settings)
        {
            if (!_api.NetClient.IsConnected)
            {
                LastResult = "Connect to the HKMP server before changing global save settings.";
                StateChanged?.Invoke();
                return false;
            }
            if (!CanManageGlobalSaveSettings || settings == null)
            {
                LastResult = "Only hosts and server admins can change saves.";
                StateChanged?.Invoke();
                return false;
            }

            var managingRoom = _availableRooms.FirstOrDefault(room => room.CanManage);
            if (managingRoom == null && !_isServerAdmin)
            {
                LastResult = "Create a room before changing saves.";
                StateChanged?.Invoke();
                return false;
            }
            var roomSettings = managingRoom == null || managingRoom.Settings == null
                ? settings.Copy()
                : managingRoom.Settings.Copy();
            roomSettings.SaveSyncMode = settings.SaveSyncMode;
            roomSettings.SaveSyncModeAdminLocked = settings.SaveSyncModeAdminLocked;

            SendActionInternal(RoomActionKind.UpdateSettings, managingRoom == null ? null : managingRoom.RoomCode,
                null, false, roomSettings, string.Empty);
            return true;
        }

        public bool LockCurrentSaveBaseline(string roomCode = null)
        {
            LastResult = "Open Saves to choose personal saves or share a .dat file.";
            StateChanged?.Invoke();
            return false;
        }

        public bool PublishHostSaveFromFile(string datPath, string roomCode = null)
        {
            return PublishHostSave(roomCode, datPath, null);
        }

        internal bool PublishPresetSave(byte[] archive)
        {
            if (archive == null) return false;
            return PublishHostSave(null, null, archive);
        }

        private bool PublishHostSave(string roomCode, string datPath, byte[] archive)
        {
            string roomId;
            string sessionId;
            if (!CanPublishGlobalHostSave)
            {
                LastResult = "Only hosts and admins can share a save. Stop sync in all rooms first.";
                StateChanged?.Invoke();
                return false;
            }

            if (string.IsNullOrWhiteSpace(roomCode) && CurrentRoom != null && CurrentRoom.IsInRoom &&
                (CurrentRoom.CanManage || _isServerAdmin))
            {
                roomId = CurrentRoom.RoomId;
                sessionId = CurrentRoom.SessionId ?? string.Empty;
            }
            else if (string.IsNullOrWhiteSpace(roomCode))
            {
                var directoryRoom = _availableRooms.FirstOrDefault(candidate => candidate.CanManage);
                if (directoryRoom != null)
                {
                    roomId = directoryRoom.RoomId;
                    sessionId = directoryRoom.SessionId ?? string.Empty;
                }
                else if (_isServerAdmin)
                {
                    roomId = string.Empty;
                    sessionId = string.Empty;
                }
                else
                {
                    LastResult = "Create a room before sharing a save.";
                    StateChanged?.Invoke();
                    return false;
                }
            }
            else
            {
                var directoryRoom = _availableRooms.FirstOrDefault(candidate =>
                    string.Equals(candidate.RoomCode, roomCode, StringComparison.OrdinalIgnoreCase));
                if (directoryRoom == null || !directoryRoom.CanManage)
                {
                    LastResult = "Only the host or a server admin can share a save.";
                    StateChanged?.Invoke();
                    return false;
                }
                roomId = directoryRoom.RoomId;
                sessionId = directoryRoom.SessionId ?? string.Empty;
            }

            if (_pendingHostSaveUpload != null)
            {
                LastResult = "A save upload is already in progress.";
                StateChanged?.Invoke();
                return false;
            }
            var profileId = GetCurrentProfileId();
            if (profileId < 0 && SaveProfileService.IsAtTitleScreen) profileId = 0;
            if (profileId < 0 || profileId > Identifier.MaximumProfileIndex)
            {
                LastResult = "Select a save slot before sharing a save.";
                StateChanged?.Invoke();
                return false;
            }
            if (archive == null && !SaveProfileService.TryCaptureExternalArchive(datPath, profileId, out archive, out var captureMessage))
            {
                LastResult = captureMessage;
                ItemSyncDiagnostics.Warn(captureMessage);
                StateChanged?.Invoke();
                return false;
            }
            if (!BeginHostSaveArchiveUpload(roomId, sessionId, archive, true))
            {
                _pendingHostSaveArchive = null;
                _pendingHostSaveUpload = null;
                LastResult = "The selected host save could not be sent to the server.";
                StateChanged?.Invoke();
                return false;
            }
            ItemSyncDiagnostics.Record("SAVE.CLIENT", "HOST_SAVE_UPLOAD_STARTED", "room=" + (roomId ?? string.Empty) + "; bytes=" + archive.Length);
            LastResult = "Preparing to upload the shared save…";
            StateChanged?.Invoke();
            return true;
        }

        private void LoadSharedProfile(int profileId)
        {
            _requestingSharedLoad = true;
            try
            {
                global::GameManager.instance.LoadGameFromUI(profileId + 1);
            }
            finally
            {
                _requestingSharedLoad = false;
            }
        }

        private void OnLoadGame(On.GameManager.orig_LoadGame original, GameManager manager, int slot, Action<bool> callback)
        {
            var load = _sharedSaveLoad;
            if (load == null || slot != load.ProfileId + 1)
            {
                original(manager, slot, callback);
                return;
            }
            original(manager, slot, success =>
            {
                try { callback?.Invoke(success); }
                finally
                {
                    if (!success && ReferenceEquals(_sharedSaveLoad, load))
                        FailSharedSaveLoad("Hollow Knight could not load the shared save.");
                }
            });
        }

        private void FailSharedSaveLoad(string message)
        {
            _sharedSaveLoad = null;
            _sharedSaveRetryNeeded = true;
            ClearPendingSaveImport();
            _saveArchiveTransfer = null;
            _saveRefreshAfter = 0f;
            _returningForImport = false;
            LastResult = message + " Retry the shared save or leave the room and rejoin.";
            ItemSyncDiagnostics.Warn(LastResult);
            StateChanged?.Invoke();
        }

        private void ClearPendingSaveImport()
        {
            _pendingImportArchive = null;
            _incomingSaveProfileId = -1;
            _pendingSaveImportSessionId = string.Empty;
        }

        internal void RetryRoomSave()
        {
            if (!CanRetryRoomSave || !IsConnected || Time.unscaledTime < _saveRefreshAfter) return;
            _saveRefreshAfter = Time.unscaledTime + 5f;
            SendRefresh(CurrentRoom.RoomCode);
        }

        internal bool DeferPersonalLoad(out string reason)
        {
            reason = string.Empty;
            if (_requestingSharedLoad) return false;
            if (_sharedSaveLoad != null || _deferPersonalRestoreUntilNextTitleEntry && _sharedSaveLoaded)
            {
                reason = "Loading shared save…";
                return true;
            }
            if (CanResumeTitleCheckpoint() && IsConnected && SaveProfileService.IsAtTitleScreen &&
                TryActivateTitleCheckpoint(_titleCheckpoint))
            {
                var slot = _titleCheckpoint.ProfileId;
                _titleCheckpoint = null;
                _restorePersonalAfterCheckpointAck = false;
                _resumeAfterCheckpoint = false;
                _resumingLocalCheckpoint = true;
                reason = StartRoomProfile(slot) ? "Loading shared save…" : LastResult;
                return true;
            }
            if (_restorePersonalAfterCheckpointAck)
            {
                _resumeAfterCheckpoint = true;
                reason = "Saving progress. Your session will resume automatically.";
                return true;
            }
            if (HasPendingSaveImport || _saveArchiveTransfer != null || _pendingHostSaveUpload != null)
            {
                reason = "Preparing the shared save…";
                return true;
            }
            if (!IsConnected) return false;
            if (_hostLookupDeadline > 0f || _recoveryRetryAt > 0f || _roomEntryDeadline > 0f && (!RoomDirectoryLoaded ||
                _globalSaveSettings.SaveSyncMode != SaveSyncMode.PersonalSave || _waitingForSharedRoom))
            {
                reason = "Waiting for the room checkpoint…";
                return true;
            }
            if (_resumeHostOnSelection && CurrentRoom?.IsInRoom != true)
            {
                _resumeHostOnSelection = false;
                BeginHostLookup();
                reason = "Requesting the shared save…";
                return true;
            }
            if (_sharedSaveRetryNeeded && CurrentRoom?.IsInRoom != true)
            {
                BeginHostLookup();
                reason = "Requesting the shared save…";
                return true;
            }
            if (CurrentRoom?.IsInRoom != true || CurrentRoom.Settings == null ||
                CurrentRoom.Settings.SaveSyncMode == SaveSyncMode.PersonalSave)
                return false;
            if (_leaveAfterSaveUpload)
            {
                reason = "Finishing the previous session…";
                return true;
            }
            if (_sharedSaveRetryNeeded)
            {
                RetryRoomSave();
                reason = "Requesting the room checkpoint…";
                return true;
            }
            if (_personalSaveRestoredWhileInRoom || Time.unscaledTime >= _saveRefreshAfter)
            {
                _personalSaveRestoredWhileInRoom = false;
                _saveRefreshAfter = Time.unscaledTime + 5f;
                SendRefresh(CurrentRoom.RoomCode);
            }
            reason = "Requesting the shared save…";
            return true;
        }

        private bool CanResumeTitleCheckpoint()
        {
            var room = CurrentRoom;
            return _titleCheckpoint != null && room?.IsInRoom == true &&
                room.Settings?.SaveSyncMode == SaveSyncMode.HostSharedSave &&
                room.RoomId == _titleCheckpoint.RoomId && room.SessionId == _titleCheckpoint.SessionId &&
                !_leaveAfterSaveUpload && !_sharedSaveRetryNeeded && !HasPendingSaveImport &&
                _saveArchiveTransfer == null && _pendingHostSaveUpload == null && _sharedSaveLoad == null;
        }

        private static bool TryActivateTitleCheckpoint(TitleCheckpoint checkpoint)
        {
            var slot = checkpoint.ProfileId;
            var roomId = checkpoint.RoomId;
            if (!TrySelectGameManagerProfileId(slot)) return false;
            if (SessionSaveSlotService.GetActiveRoomProfileId(roomId) == slot &&
                SaveProfileService.TryCaptureActiveArchive(slot, out var local, out _) &&
                local.SequenceEqual(checkpoint.Archive))
                return SessionSaveSlotService.TryActivate(roomId, slot, out _);

            return SaveProfileService.TryInstallRoomCheckpoint(roomId, slot, checkpoint.Archive, out _);
        }

        public bool ApplyPendingSharedSave()
        {
            if (_sharedSaveLoad != null) return true;
            if (HasPendingSaveImport && string.Equals(_activeSaveRoomId, SaveProfileService.GlobalHostSaveRoomId, StringComparison.Ordinal))
                return ApplyPendingGlobalHostSave();

            if (!HasPendingSaveImport || CurrentRoom == null || !CurrentRoom.IsInRoom || CurrentRoom.Settings == null ||
                !string.Equals(_activeSaveRoomId, CurrentRoom.RoomId, StringComparison.Ordinal) ||
                !string.Equals(_pendingSaveImportSessionId, CurrentRoom.SessionId ?? string.Empty, StringComparison.Ordinal))
            {
                LastResult = "There is no confirmed save checkpoint for the current room and session.";
                StateChanged?.Invoke();
                return false;
            }

            if (!SaveProfileService.IsAtTitleScreen)
            {
                return RequestTitleScreenForSaveImport(
                    "Returning to the title screen to load the shared save…");
            }

            var profileId = _incomingSaveProfileId >= 0 ? _incomingSaveProfileId : ResolveRoomProfile(CurrentRoom);
            if (profileId < 0 || profileId > Identifier.MaximumProfileIndex) profileId = 0;
            _roomProfileId = profileId;
            if (!TrySelectGameManagerProfileId(profileId))
            {
                FailSharedSaveLoad("Hollow Knight could not select save slot " + (profileId + 1) + ".");
                return false;
            }

            if (!SaveProfileService.TryInstallRoomCheckpoint(CurrentRoom.RoomId, profileId, _pendingImportArchive, out var message))
            {
                FailSharedSaveLoad(message);
                return false;
            }

            return StartRoomProfile(profileId);
        }

        private bool StartRoomProfile(int profileId)
        {
            if (CurrentRoom.Status == RoomStatus.Running)
            {
                _loadedProfileId = int.MinValue;
                _snapshotPending = true;
                _nextSnapshotRequestTime = 0f;
            }
            PersistRecoverySnapshot(true);
            return StartSharedProfile(CurrentRoom.RoomId, profileId);
        }

        private bool StartSharedProfile(string roomId, int profileId)
        {
            _sharedSaveLoaded = false;
            try
            {
                if (global::GameManager.instance == null) throw new InvalidOperationException("The game manager is unavailable.");
                if (!SessionSaveSlotService.TryEnsureActiveRedirect(out var redirectMessage))
                    throw new InvalidOperationException(redirectMessage);
                ItemSyncDiagnostics.Record("SAVE.CLIENT", "SESSION_SAVE_LOAD_REQUESTED",
                    "room=" + roomId + "; profile=" + profileId +
                    "; gameManagerProfile=" + GetGameManagerProfileId());
                _sharedSaveLoad = new SharedSaveLoad { RoomId = roomId, ProfileId = profileId, Deadline = Time.unscaledTime + 30f };
                _sharedSaveRetryNeeded = false;
                ClearPendingSaveImport();
                LastResult = "Loading shared save…";
                LoadSharedProfile(profileId);
                if (_sharedSaveRetryNeeded) return false;
                _personalSaveRestoredWhileInRoom = false;
                _deferPersonalRestoreUntilNextTitleEntry = true;
                StateChanged?.Invoke();
                return true;
            }
            catch (Exception exception)
            {
                FailSharedSaveLoad("Could not load the shared save: " + exception.GetBaseException().Message);
                return false;
            }
        }

        public bool TryRejoinSessionSave()
        {
            return TryRejoinSessionSave(_lastRoomPassword);
        }

        public bool TryRejoinSessionSave(string roomPassword)
        {
            if (SaveProfileService.IsAtTitleScreen && DeferPersonalLoad(out var reason))
            {
                LastResult = reason;
                StateChanged?.Invoke();
                return true;
            }
            var snapshot = _recoverySnapshot ?? SessionRecoveryStore.Load();
            if (snapshot == null || !Guid.TryParseExact(snapshot.RoomId, "N", out _) ||
                string.IsNullOrWhiteSpace(snapshot.RoomCode) || snapshot.SaveSyncMode == SaveSyncMode.PersonalSave &&
                (string.IsNullOrWhiteSpace(snapshot.SessionId) || snapshot.ProfileId < 0 || snapshot.ProfileId > Identifier.MaximumProfileIndex))
            {
                LastResult = "No saved session is available.";
                StateChanged?.Invoke();
                return false;
            }

            var usesSharedSave = snapshot.SaveSyncMode != SaveSyncMode.PersonalSave;
            var needsProfileLoad = HeroController.instance == null;
            var currentProfile = GetCurrentProfileId();
            if (!usesSharedSave && currentProfile != snapshot.ProfileId)
            {
                if (!needsProfileLoad)
                {
                    LastResult = "Return to the title screen and choose slot " +
                        (snapshot.ProfileId + 1) + " to resume.";
                    StateChanged?.Invoke();
                    return false;
                }
                if (!TrySelectGameManagerProfileId(snapshot.ProfileId))
                {
                    LastResult = "Choose slot " + (snapshot.ProfileId + 1) + " before resuming.";
                    StateChanged?.Invoke();
                    return false;
                }
                currentProfile = GetCurrentProfileId();
                if (currentProfile != snapshot.ProfileId)
                {
                    LastResult = "Could not switch slots. Choose slot " +
                        (snapshot.ProfileId + 1) + " manually and retry.";
                    StateChanged?.Invoke();
                    return false;
                }
            }

            var sameRoom = CurrentRoom != null && CurrentRoom.IsInRoom &&
                string.Equals(CurrentRoom.RoomId, snapshot.RoomId, StringComparison.Ordinal) &&
                (usesSharedSave || string.Equals(CurrentRoom.SessionId ?? string.Empty, snapshot.SessionId ?? string.Empty, StringComparison.Ordinal));
            if (_api.NetClient.IsConnected && CurrentRoom != null && CurrentRoom.IsInRoom && !sameRoom)
            {
                _preserveRecoverySnapshotOnDisconnect = true;
                _api.ClientManager.Disconnect();
            }

            var enteredAccess = (roomPassword ?? string.Empty).Trim();
            if (enteredAccess.IndexOf(':') >= 0)
            {
                if (!TrySplitRoomAccessCode(enteredAccess, out var enteredCode, out var enteredPassword) ||
                    !string.Equals(enteredCode, snapshot.RoomCode, StringComparison.OrdinalIgnoreCase))
                {
                    LastResult = "Enter the saved room code and password as CODE:PASSWORD.";
                    StateChanged?.Invoke();
                    return false;
                }
                _lastRoomPassword = enteredPassword;
            }
            else if (string.IsNullOrWhiteSpace(enteredAccess) ||
                string.Equals(enteredAccess, snapshot.RoomCode, StringComparison.OrdinalIgnoreCase))
            {
                _lastRoomPassword = snapshot.RoomPassword ?? _lastRoomPassword;
            }
            else
            {
                _lastRoomPassword = enteredAccess;
            }
            _recoverySnapshot = snapshot;
            _hasSessionRecoverySnapshot = true;
            UnityEngine.PlayerPrefs.SetString(LastRoomCodeKey, snapshot.RoomCode ?? string.Empty);
            UnityEngine.PlayerPrefs.SetString(SavedRoomCodeKey, snapshot.RoomCode ?? string.Empty);
            UnityEngine.PlayerPrefs.Save();

            if (!usesSharedSave && needsProfileLoad)
            {
                _pendingRecoveryProfileValidation = true;
                try
                {
                    if (global::GameManager.instance == null)
                        throw new InvalidOperationException("The game manager is unavailable.");
                    ItemSyncDiagnostics.Record("SAVE.CLIENT", "RECOVERY_PROFILE_LOAD_REQUESTED",
                        "profile=" + snapshot.ProfileId);
                    SessionSaveSlotService.SelectPersonalPage(snapshot.ProfileId);
                    global::GameManager.instance.LoadGameFromUI(snapshot.ProfileId + 1);
                    LastResult = "Loading slot " + (snapshot.ProfileId + 1) + "…";
                    StateChanged?.Invoke();
                    return true;
                }
                catch (Exception exception)
                {
                    _pendingRecoveryProfileValidation = false;
                    LastResult = "Could not load the saved session profile: " + exception.GetBaseException().Message;
                    StateChanged?.Invoke();
                    return false;
                }
            }

            return PrepareRecoveryRoom(snapshot);
        }

        private static string GetCurrentPersonalSaveFingerprint(SessionRecoverySnapshot snapshot, string fallbackFingerprint)
        {
            if (snapshot != null && SaveProfileService.TryComputePersonalBackupFingerprint(
                snapshot.RoomId, snapshot.PersonalProfileId >= 0 ? snapshot.PersonalProfileId : snapshot.ProfileId,
                out var backupFingerprint, out _) && SaveFingerprintService.IsValidFingerprint(backupFingerprint))
                return backupFingerprint;

            var profileId = snapshot == null ? -1 : (snapshot.PersonalProfileId >= 0 ? snapshot.PersonalProfileId : snapshot.ProfileId);
            if (profileId >= 0 && profileId <= Identifier.MaximumProfileIndex &&
                SaveProfileService.TryComputeActiveProfileFingerprint(profileId, out var activeFingerprint, out _) &&
                SaveFingerprintService.IsValidFingerprint(activeFingerprint))
                return activeFingerprint;

            return fallbackFingerprint ?? string.Empty;
        }

        private bool PrepareRecoveryRoom(SessionRecoverySnapshot snapshot)
        {
            SetPendingRecoveryTarget(snapshot);
            if (_api.NetClient.IsConnected)
            {
                SendAction(RoomActionKind.Refresh, snapshot.RoomCode);
                LastResult = "Rejoining room " + snapshot.RoomCode + "…";
            }
            else
            {
                LastResult = "Saved room " + snapshot.RoomCode + ". Connect to its HKMP server to rejoin.";
            }
            StateChanged?.Invoke();
            return true;
        }

        private void SetPendingRecoveryTarget(SessionRecoverySnapshot snapshot)
        {
            _pendingRecoveryRoomConfirmation = true;
            _waitingForSharedRoom = snapshot.SaveSyncMode != SaveSyncMode.PersonalSave;
            _pendingRecoveryRoomId = snapshot.RoomId ?? string.Empty;
            _pendingRecoverySessionId = snapshot.SessionId ?? string.Empty;
            _pendingRecoveryRoomCode = snapshot.RoomCode ?? string.Empty;
        }

        private void ClearPendingRecoveryTarget()
        {
            _recoveryRetryAt = 0f;
            _recoveryRetryDeadline = 0f;
            _pendingRecoveryRoomConfirmation = false;
            _waitingForSharedRoom = false;
            _pendingRecoveryRoomId = string.Empty;
            _pendingRecoverySessionId = string.Empty;
            _pendingRecoveryRoomCode = string.Empty;
        }

        public bool RejoinLastRoom()
        {
            var code = LastRoomCode;
            if (!_api.NetClient.IsConnected || string.IsNullOrWhiteSpace(code) || CurrentRoom != null && CurrentRoom.IsInRoom)
            {
                ItemSyncDiagnostics.Record("ROOM.CLIENT", "ROOM_REJOIN_SKIPPED", "connected=" + _api.NetClient.IsConnected + "; savedCode=" + (!string.IsNullOrWhiteSpace(code)) + "; alreadyInRoom=" + (CurrentRoom != null && CurrentRoom.IsInRoom));
                return false;
            }
            ItemSyncDiagnostics.Record("ROOM.CLIENT", "ROOM_REJOIN_REQUESTED", "code=" + code);
            if (CanResumeSavedRoom && string.Equals(code, _recoverySnapshot.RoomCode, StringComparison.OrdinalIgnoreCase))
            {
                _lastRoomPassword = _recoverySnapshot.RoomPassword ?? string.Empty;
                return PrepareRecoveryRoom(_recoverySnapshot);
            }
            SendAction(RoomActionKind.Join, code);
            return true;
        }

        public void RequestRoomDirectory()
        {
            if (!_api.NetClient.IsConnected)
            {
                ItemSyncDiagnostics.Record("ROOM.CLIENT", "ROOM_DIRECTORY_REQUEST_SKIPPED", "reason=HKMP-not-connected");
                return;
            }
            _directoryAfterRefresh = false;
            ItemSyncDiagnostics.Record("ROOM.CLIENT", "ROOM_DIRECTORY_REQUESTED");
            SendAction(RoomActionKind.ListRooms);
        }

        public void SetShowReceivedItemMessages(bool enabled)
        {
            ShowReceivedItemMessages = enabled;
            UnityEngine.PlayerPrefs.SetInt(ReceivedItemMessagesKey, enabled ? 1 : 0);
            UnityEngine.PlayerPrefs.Save();
        }

        public void SetShowReceivedItemSender(bool enabled)
        {
            ShowReceivedItemSender = enabled;
            UnityEngine.PlayerPrefs.SetInt(ReceivedItemSenderKey, enabled ? 1 : 0);
            UnityEngine.PlayerPrefs.Save();
        }

        public void Dispose()
        {
            ItemSyncDiagnostics.Record("CLIENT.LIFECYCLE", "SYNC_CLIENT_DISPOSE", "connected=" + _api.NetClient.IsConnected);
            if (_disposed) return;
            _disposed = true;
            _pendingSaveTransferChunks.Clear();
            FlushPendingLocalPersistence(true);
            PersistRecoverySnapshot(true);
            _api.ClientManager.ConnectEvent -= OnConnect;
            _api.ClientManager.DisconnectEvent -= OnDisconnect;
            On.GameManager.LoadGame -= OnLoadGame;
            ModHooks.SavegameLoadHook -= OnSavegameLoad;
            ModHooks.HeroUpdateHook -= OnHeroUpdate;
            ModHooks.ApplicationQuitHook -= Dispose;
            SessionSaveSlotService.DeactivateForTitle();
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnSceneChanged;
            _itemChanger.Hooked -= OnItemChangerHooked;
            foreach (SyncClientPacketId packetId in Enum.GetValues(typeof(SyncClientPacketId)))
            {
                try { _receiver.DeregisterPacketHandler(packetId); }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Warn("Could not detach ItemSync client packet " + packetId + ": " + exception.Message);
                }
            }
            _itemChanger.Dispose();
            WorldStates.Dispose();
            if (Instance == this)
            {
                Instance = null;
                InstanceChanged?.Invoke(null);
            }
        }

        private void OnConnect()
        {
            ItemSyncDiagnostics.Record("HKMP.CLIENT", "CONNECT_EVENT_HANDLED", "username=" + Username);
            _itemSyncServerResponded = false;
            RoomDirectoryLoaded = false;
            _nextPlayableTeamRefreshTime = 0f;
            _availableRooms.Clear();
            BeginHostLookup();
        }

        private void BeginHostLookup()
        {
            _resumeHostOnSelection = false;
            _hostLookupDeadline = Time.unscaledTime + 12f;
            _nextHostLookup = Time.unscaledTime + 1f;
            _waitingForHostArchive = false;
            LastResult = "Checking the host's save…";
            RequestRoomDirectory();
            StateChanged?.Invoke();
        }

        private void CancelHostLookup()
        {
            _hostLookupDeadline = 0f;
            _waitingForHostArchive = false;
        }

        internal static RoomSummaryDto FindReturnRoom(IEnumerable<RoomSummaryDto> rooms, string serverId, string savedId)
        {
            var id = string.IsNullOrEmpty(serverId) ? savedId : serverId;
            return string.IsNullOrEmpty(id) ? null : rooms.FirstOrDefault(room => room.RoomId == id);
        }

        private void LoadConnectedHostSave(string returnRoomId)
        {
            CancelHostLookup();
            if (!IsConnected || CurrentRoom?.IsInRoom == true || HasPendingSaveImport || _roomEntryDeadline > 0f) return;

            var saved = _recoverySnapshot;
            var target = FindReturnRoom(_availableRooms, returnRoomId, saved?.RoomId);
            if (target == null && !string.IsNullOrEmpty(returnRoomId))
            {
                LastResult = "Your previous room is unavailable. Your save has not been changed.";
                return;
            }
            if (target != null && target.PlayerCount >= target.MaxPlayers)
            {
                LastResult = "Your previous room is full. Your save has not been changed.";
                return;
            }
            var shared = _globalSaveSettings.SaveSyncMode != SaveSyncMode.PersonalSave ||
                _availableRooms.Any(room => room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave);
            if (target == null && shared)
            {
                var open = _availableRooms.Where(room => room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave &&
                    (!room.RequiresPassword || room.CanJoinWithoutPassword) && room.PlayerCount < room.MaxPlayers).ToList();
                var occupied = open.Where(room => room.PlayerCount > 0).ToList();
                var team = CurrentTeamId;
                var matching = open.Where(room => room.Settings.TeamLockEnabled && room.Settings.LockedTeamId == team).ToList();
                if (matching.Count == 1) target = matching[0];
                else if (open.Count == 1) target = open[0];
                else if (occupied.Count == 1) target = occupied[0];
                else if (_availableRooms.Count == 0 ||
                    _availableRooms.Any(room => !room.RequiresPassword || room.CanJoinWithoutPassword))
                {
                    _waitingForHostArchive = true;
                    _hostLookupDeadline = Time.unscaledTime + 15f;
                    LastResult = "Receiving the host's save…";
                    SendActionInternal(RoomActionKind.Refresh, string.Empty, null, false, null, string.Empty);
                    return;
                }
            }
            if (target == null)
            {
                LastResult = shared ? "Join a room with its access code to load the shared save." : string.Empty;
                return;
            }

            _lastRoomPassword = target.RoomId == saved?.RoomId ? saved.RoomPassword ?? string.Empty : string.Empty;
            if (target.Settings.SaveSyncMode != SaveSyncMode.PersonalSave)
            {
                JoinSharedRoom(target);
                return;
            }
            if (CanResumeSavedRoom && saved.RoomId == target.RoomId && saved.SaveSyncMode == SaveSyncMode.PersonalSave)
            {
                if (GetCurrentProfileId() != saved.ProfileId)
                {
                    if (SaveProfileService.IsAtTitleScreen) TryRejoinSessionSave();
                    else LastResult = "Open slot " + (saved.ProfileId + 1) + " to rejoin your personal-save room.";
                    return;
                }
                SetPendingRecoveryTarget(saved);
            }
            SendRefresh(target.RoomCode);
        }

        private void JoinSharedRoom(RoomSummaryDto room)
        {
            ClearPendingRecoveryTarget();
            _resumeHostOnSelection = false;
            _pendingRecoveryRoomConfirmation = true;
            _waitingForSharedRoom = true;
            _pendingRecoveryRoomId = room.RoomId;
            _pendingRecoveryRoomCode = room.RoomCode;
            SendRefresh(room.RoomCode);
        }

        private void OnDisconnect()
        {
            FlushPendingLocalPersistence(true);
            if (_preserveRecoverySnapshotOnDisconnect)
                _preserveRecoverySnapshotOnDisconnect = false;
            else
                PersistRecoverySnapshot(true);
            var restorePersonalSave = CurrentRoom != null && CurrentRoom.IsInRoom && CurrentRoom.Settings != null &&
                CurrentRoom.Settings.SaveSyncMode != SaveSyncMode.PersonalSave && !_personalSaveRestoredWhileInRoom;
            if (restorePersonalSave)
                RequestRoomPersonalRestore(CurrentRoom.RoomId);
            else if ((_sharedSaveLoad != null || _sharedSaveRetryNeeded) &&
                SessionSaveSlotService.GetActiveRoomProfileId(SaveProfileService.GlobalHostSaveRoomId) >= 0)
            {
                RequestRoomPersonalRestore(SaveProfileService.GlobalHostSaveRoomId);
                restorePersonalSave = true;
            }
            ItemSyncDiagnostics.Record("HKMP.CLIENT", "DISCONNECT_EVENT_HANDLED", "room=" + (CurrentRoom == null ? string.Empty : CurrentRoom.RoomId));
            _itemSyncServerResponded = false;
            ResetMemberUpload();
            _sharedSaveLoad = null;
            _sharedSaveRetryNeeded = false;
            _sharedSaveLoaded = false;
            _resumeHostOnSelection = false;
            CancelHostLookup();
            _directoryAfterRefresh = false;
            _pendingImportArchive = null;
            _pendingSaveImportSessionId = string.Empty;
            _roomEntryDeadline = 0f;
            _incomingSaveProfileId = -1;
            _pendingHostSaveArchive = null;
            _pendingHostSaveUpload = null;
            _pendingSaveTransferChunks.Clear();
            _nextSaveTransferChunkSendTime = 0f;
            _roomProfileId = -1;
            CurrentRoom = new RoomInfoDto();
            LastResult = "Disconnected from HKMP server.";
            ClearPendingRecoveryTarget();
            _pendingRecoveryProfileValidation = false;
            _snapshotTransfer = null;
            _saveArchiveTransfer = null;
            _pendingSnapshot = null;
            _snapshotPending = false;
            _bufferedEvents.Clear();
            _recentEvents.Clear();
            _availableRooms.Clear();
            RoomDirectoryLoaded = false;
            _appliedEventIds.Clear();
            _outgoingEvents.Clear();
            _outgoingEventStorageKey = string.Empty;
            _baselineSend = null;
            _pendingBaselineRequest = null;
            _lastAppliedSequence = 0;
            _checkpointLoaded = false;
            _lastRequestedLockedTeamId = 0;
            _nextTeamSelectionAttempt = 0f;
            _nextPlayableTeamRefreshTime = 0f;
            _cachedPlayableTeamIds = null;
            _lockedTeamRefreshPending = false;
            _lastObservedTeamId = int.MinValue;
            _nextOutgoingRetryTime = 0f;
            _nextSnapshotRequestTime = 0f;
            _itemChanger.ResetSession();
            WorldStates.ResetSession();
            if (restorePersonalSave) RestorePersonalProfileAtTitle();
            StateChanged?.Invoke();
        }

        private void OnSceneChanged(Scene from, Scene to)
        {
            PersistRecoverySnapshot(true);
            if (to.name != "Menu_Title")
            {
                _deferPersonalRestoreUntilNextTitleEntry = false;
                _waitingForTitleSceneReady = false;
                _nextPendingSaveTransitionAttemptTime = 0f;
                _pendingSaveTransitionRetryDelay = 0.5f;
            }
            if (to.name == "Menu_Title")
            {
                if (!HasPendingSaveImport) _importFingerprint = null;
                _resumingLocalCheckpoint = false;
                _titleCheckpoint = null;
                _returningForImport = false;
                if (_sharedSaveLoad == null && !_sharedSaveRetryNeeded &&
                    (!HasPendingSaveImport || _activeSaveRoomId != SaveProfileService.GlobalHostSaveRoomId) &&
                    SessionSaveSlotService.GetActiveRoomProfileId(SaveProfileService.GlobalHostSaveRoomId) >= 0)
                {
                    _resumeHostOnSelection = IsConnected && CurrentRoom?.IsInRoom != true && !HasPendingSaveImport;
                    RequestRoomPersonalRestore(SaveProfileService.GlobalHostSaveRoomId);
                    RestorePersonalProfileAtTitle();
                }
                var pendingPersonalRestore = SaveProfileService.HasPendingPersonalRestoreRequest &&
                    (CurrentRoom == null || !CurrentRoom.IsInRoom);
                if (HasPendingSaveImport || pendingPersonalRestore)
                {
                    _waitingForTitleSceneReady = true;
                    _nextPendingSaveTransitionAttemptTime = Time.unscaledTime + 0.15f;
                    _pendingSaveTransitionRetryDelay = 0.5f;
                    ItemSyncDiagnostics.Record("SAVE.CLIENT", "TITLE_SCENE_STABILIZATION_STARTED",
                        "from=" + (from.name ?? string.Empty) + "; room=" + (_activeSaveRoomId ?? string.Empty) +
                        "; heroControllerPresent=" + (HeroController.instance != null) +
                        "; gameManagerPresent=" + (global::GameManager.instance != null));
                    LastResult = HasPendingSaveImport
                        ? "Preparing shared save…"
                        : "Preparing personal save…";
                    StateChanged?.Invoke();
                    return;
                }

                var hasActiveSharedRoom = CurrentRoom != null && CurrentRoom.IsInRoom && CurrentRoom.Settings != null &&
                    CurrentRoom.Settings.SaveSyncMode != SaveSyncMode.PersonalSave;
                if (hasActiveSharedRoom)
                {
                    if (_sharedSaveRetryNeeded && !_sharedSaveLoaded || _sharedSaveLoad != null || _saveArchiveTransfer != null ||
                        SessionSaveSlotService.GetActiveRoomProfileId(CurrentRoom.RoomId) < 0)
                        return;
                    if (_api.NetClient.IsConnected && SendMemberSaveArchive(true, captureForResume: true))
                    {
                        _restorePersonalAfterCheckpointAck = true;
                        LastResult = "Saving room progress before restoring your save…";
                        StateChanged?.Invoke();
                    }
                    else
                    {
                        LastResult = "The room checkpoint could not be uploaded. Your personal save remains protected; reconnect before leaving this session.";
                        StateChanged?.Invoke();
                    }
                    return;
                }
                if (RestorePersonalProfileAtTitle())
                {
                    return;
                }
                if (_api.NetClient.IsConnected && _hostLookupDeadline <= 0f && _roomEntryDeadline <= 0f &&
                    CurrentRoom?.IsInRoom == true) SendRefresh(CurrentRoom.RoomCode);
                return;
            }
            if (CurrentRoom != null && CurrentRoom.IsInRoom && CurrentRoom.Status == RoomStatus.Running && _checkpointLoaded && HasRoomProfile())
            {
                var profileId = GetCurrentProfileId();
                if (profileId != _loadedProfileId)
                {
                    _itemChanger.ResetSession();
                    WorldStates.ResetSession();
                    _appliedEventIds.Clear();
                    if (CurrentRoom.Settings.SaveSyncMode == SaveSyncMode.PersonalSave)
                    {
                        _snapshotTransfer = null;
                        _pendingSnapshot = null;
                        _bufferedEvents.Clear();
                    }
                    _snapshotPending = true;
                    LoadCheckpoint();
                    if (_pendingSnapshot == null && _snapshotTransfer == null)
                    {
                        _nextSnapshotRequestTime = Time.unscaledTime + 2f;
                        RequestSnapshot();
                    }
                }
            }
        }

        private bool HasRoomProfile()
        {
            var room = CurrentRoom;
            return room?.Settings != null && room.IsInRoom && !HasPendingSaveImport && _saveArchiveTransfer == null &&
                (room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave ||
                 (!_sharedSaveRetryNeeded || _sharedSaveLoaded) && !_personalSaveRestoredWhileInRoom &&
                 SessionSaveSlotService.IsRoomSaveLoaded(room.RoomId, GetGameManagerProfileId()));
        }

        private bool ReadyForRoomProgress()
        {
            return HasRoomProfile() && (CurrentRoom.Settings.SaveSyncMode == SaveSyncMode.PersonalSave ||
                !SessionSaveSlotService.WaitingForInventory);
        }

        private void OnSavegameLoad(int slot)
        {
            SessionSaveSlotService.RefreshPersonalInventory();
            if (CurrentRoom?.Status == RoomStatus.Running && CurrentRoom.Settings?.SaveSyncMode == SaveSyncMode.HostSharedSave)
            {
                _snapshotPending = true;
                _nextSnapshotRequestTime = 0f;
            }
            _nextProfileAttempt = 0f;
            if (HasRoomProfile()) PrepareProfile(false);
            StateChanged?.Invoke();
        }

        private void PrepareProfile(bool playing)
        {
            try
            {
                _itemChanger.PrepareProfile(playing);
            }
            catch (Exception exception)
            {
                _nextProfileAttempt = float.PositiveInfinity;
                LastResult = "ItemChanger could not load this save. " + exception.GetBaseException().Message;
                ItemSyncDiagnostics.Error(LastResult);
                StateChanged?.Invoke();
            }
        }

        private void OnHeroUpdate()
        {
            SessionSaveSlotService.TickCharmRefresh();
            TickSaveTransfers();
            if (CurrentRoom?.IsInRoom == true && !SaveProfileService.IsOnTitleScene && HasRoomProfile())
            {
                if (!ItemChangerReady && Time.unscaledTime >= _nextProfileAttempt)
                {
                    _nextProfileAttempt = Time.unscaledTime + 2f;
                    PrepareProfile(true);
                }
                if (_pendingBaselineRequest != null && ItemChangerReady) OnItemChangerHooked();
            }
            if (_pendingRecoveryProfileValidation && _recoverySnapshot != null && HeroController.instance != null)
            {
                var snapshot = _recoverySnapshot;
                _pendingRecoveryProfileValidation = false;
                if (snapshot.ProfileId >= 0 && GetCurrentProfileId() != snapshot.ProfileId)
                {
                    ClearPendingRecoveryTarget();
                    LastResult = "The loaded profile does not match the saved ItemSync recovery slot.";
                    StateChanged?.Invoke();
                }
                else
                {
                    PrepareRecoveryRoom(snapshot);
                }
            }
            FlushPendingLocalPersistence(false);
            if (_pendingBaselineRequest != null && Time.unscaledTime >= _pendingBaselineDeadline)
            {
                var expiredBaseline = _pendingBaselineRequest;
                _pendingBaselineRequest = null;
                _pendingBaselineDeadline = 0f;
                FailBaselineRequest(expiredBaseline, "ItemChanger did not finish loading a save profile within 45 seconds. The session start was cancelled safely.");
            }
            if (Time.unscaledTime >= _nextRecoveryCheckTime)
            {
                _nextRecoveryCheckTime = Time.unscaledTime + 1f;
                PersistRecoverySnapshot(false);
            }
            if (!_api.NetClient.IsConnected) return;
            if (_pendingSnapshot != null && IsSafeToApplyIncomingEvents())
            {
                var pendingSnapshot = _pendingSnapshot;
                try
                {
                    ApplySnapshot(pendingSnapshot);
                    _pendingSnapshot = null;
                    _snapshotPending = false;
                    _nextSnapshotRequestTime = 0f;
                    if (CurrentRoom != null) CurrentRoom.SnapshotPending = false;
                    ItemSyncDiagnostics.Record("SNAPSHOT.CLIENT", "SNAPSHOT_APPLIED_ON_SAFE_FRAME", "sequence=" + pendingSnapshot.LastSequence);
                    ResendPendingOutgoingEvents();
                    StateChanged?.Invoke();
                }
                catch (Exception exception)
                {
                    _pendingSnapshot = null;
                    _snapshotPending = true;
                    _nextSnapshotRequestTime = Time.unscaledTime + 2f;
                    LastResult = "Could not apply the deferred room snapshot: " + exception.GetBaseException().Message;
                    ItemSyncDiagnostics.Error(LastResult);
                }
            }
            if (_snapshotTransfer != null && Time.unscaledTime - _snapshotTransfer.StartedAt >= 10f)
            {
                ItemSyncDiagnostics.Warn("Snapshot transfer timed out before all chunks arrived; requesting a fresh transfer.");
                _snapshotTransfer = null;
                _nextSnapshotRequestTime = 0f;
            }
            if (_pendingSnapshot == null && _snapshotPending && _snapshotTransfer == null && CurrentRoom != null && CurrentRoom.IsInRoom &&
                CurrentRoom.Status == RoomStatus.Running && HasRoomProfile() && Time.unscaledTime >= _nextSnapshotRequestTime)
            {
                _nextSnapshotRequestTime = Time.unscaledTime + 2f;
                RequestSnapshot();
            }
            if (!_snapshotPending && _snapshotTransfer == null && _bufferedEvents.Count > 0 && IsSafeToApplyIncomingEvents())
                FlushBufferedEvents();
            var room = CurrentRoom;
            if (room != null && room.IsInRoom)
            {
                if (room.Settings != null && room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave && Time.unscaledTime >= _nextSaveArchiveUploadTime)
                {
                    _nextSaveArchiveUploadTime = Time.unscaledTime + 30f;
                    SendMemberSaveArchive(false);
                }
            }
            if (!_snapshotPending && ItemChangerReady && ReadyForRoomProgress() && HasRequiredTeam()) WorldStates.Poll(room, LocalPlayerId, Username);
            _itemChanger.FlushPendingLocalEvents();
            if (Time.unscaledTime >= _nextOutgoingRetryTime)
            {
                _nextOutgoingRetryTime = Time.unscaledTime + 3f;
                ResendPendingOutgoingEvents();
            }
        }

        private int GetRequiredRoomTeam(RoomInfoDto room, int currentTeamId)
        {
            if (room == null || room.Settings == null) return 0;
            if (room.Settings.TeamLockEnabled) return room.Settings.LockedTeamId;
            if (room.Settings.Scope != RoomSyncScope.TeamWithinRoom) return 0;

            var availableTeams = GetCachedPlayableTeamIds();
            var preferredTeamId = PreferredTeamId;
            if (Array.IndexOf(availableTeams, preferredTeamId) >= 0) return preferredTeamId;
            if (Array.IndexOf(availableTeams, currentTeamId) >= 0)
            {
                SavePreferredTeam(currentTeamId);
                return currentTeamId;
            }

            var fallbackTeamId = availableTeams.Length == 0 ? 0 : availableTeams[0];
            if (fallbackTeamId > 0) SavePreferredTeam(fallbackTeamId);
            return fallbackTeamId;
        }

        private void ObserveRoomTeam()
        {
            var room = CurrentRoom;
            if (room?.IsInRoom != true || room.Settings == null)
            {
                _lastObservedTeamId = int.MinValue;
                return;
            }

            var teamId = CurrentTeamId;
            var changed = _lastObservedTeamId != int.MinValue && _lastObservedTeamId != teamId;
            _lastObservedTeamId = teamId;
            if (changed && !room.Settings.TeamLockEnabled && teamId > 0) SavePreferredTeam(teamId);

            var targetTeamId = GetRequiredRoomTeam(room, teamId);
            var lockedTeamConfirmed = _lockedTeamRefreshPending && targetTeamId > 0 && teamId == targetTeamId;
            if (lockedTeamConfirmed) _lockedTeamRefreshPending = false;
            if (changed || lockedTeamConfirmed) RequestSnapshot();
            EnsureLockedTeam(room, teamId, targetTeamId);
        }

        private int[] GetCachedPlayableTeamIds()
        {
            if (_cachedPlayableTeamIds != null && Time.unscaledTime < _nextPlayableTeamRefreshTime)
                return _cachedPlayableTeamIds;

            var teamIds = MoreTeamsCompatibility.GetPlayableTeamIds()
                .Where(teamId => teamId > 0 && teamId <= byte.MaxValue)
                .Distinct()
                .OrderBy(teamId => teamId)
                .ToArray();
            _cachedPlayableTeamIds = teamIds.Length == 0 ? new[] { 1, 2, 3, 4 } : teamIds;
            _nextPlayableTeamRefreshTime = Time.unscaledTime + 3f;
            return _cachedPlayableTeamIds;
        }

        private static void SavePreferredTeam(int teamId)
        {
            if (teamId <= 0 || teamId > byte.MaxValue) return;
            if (UnityEngine.PlayerPrefs.GetInt(PreferredTeamKey, 0) == teamId) return;
            UnityEngine.PlayerPrefs.SetInt(PreferredTeamKey, teamId);
            UnityEngine.PlayerPrefs.Save();
        }

        private void EnsureLockedTeam(RoomInfoDto room, int currentTeamId, int targetTeamId)
        {
            if (room == null || !room.IsInRoom || room.Settings == null) return;
            if (targetTeamId <= 0 || currentTeamId == targetTeamId ||
                Time.unscaledTime < _nextTeamSelectionAttempt && _lastRequestedLockedTeamId == targetTeamId) return;
            _nextTeamSelectionAttempt = Time.unscaledTime + 2f;
            _lastRequestedLockedTeamId = targetTeamId;
            if (Array.IndexOf(GetCachedPlayableTeamIds(), targetTeamId) < 0)
            {
                LastResult = "The saved room team is not available on this HKMP server.";
                StateChanged?.Invoke();
                return;
            }
            if (MoreTeamsCompatibility.TrySelectTeam(targetTeamId, _api.ClientManager, _api.NetClient))
            {
                _lockedTeamRefreshPending = true;
            }
            else
            {
                LastResult = "Could not select the room's preferred team. Check that the team is available in HKMP.";
                ItemSyncDiagnostics.Warn(LastResult);
                StateChanged?.Invoke();
            }
        }

        private void SendRefresh(string code)
        {
            ItemSyncDiagnostics.Record("ROOM.CLIENT", "ROOM_REFRESH_REQUESTED", "connected=" + _api.NetClient.IsConnected + "; activeRoom=" + (CurrentRoom == null ? string.Empty : CurrentRoom.RoomId));
            if (string.IsNullOrWhiteSpace(code))
            {
                RequestRoomDirectory();
                return;
            }
            _directoryAfterRefresh = true;
            SendAction(RoomActionKind.Refresh, code);
        }

        private bool TrySendEvent(SyncEventDto syncEvent)
        {
            if (syncEvent == null)
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "LOCAL_EVENT_REJECTED", "reason=null-event");
                return false;
            }
            var room = CurrentRoom;
            if (!_api.NetClient.IsConnected || !ReadyForRoomProgress() || room.Status != RoomStatus.Running ||
                !ItemChangerReady && !RoomSettingsDto.IsLogOnly(syncEvent.Category, syncEvent.Subcategory))
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "LOCAL_EVENT_REJECTED", "category=" + syncEvent.Category + "; state=" + (syncEvent.StateId ?? syncEvent.ItemSyncId) + "; reason=not-connected-or-room-not-running");
                return false;
            }
            if (syncEvent.Subcategory == SyncSubcategory.None)
                syncEvent.Subcategory = RoomSettingsDto.InferSubcategory(syncEvent.Category, syncEvent.ItemSyncId, syncEvent.StateId);
            if (!room.Settings.CanReport(syncEvent.Category, syncEvent.Subcategory, syncEvent.ItemSyncId, syncEvent.StateId))
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "LOCAL_EVENT_REJECTED", "category=" + syncEvent.Category + "; reason=category-disabled");
                return false;
            }
            if (room.Settings.Scope == RoomSyncScope.TeamWithinRoom && CurrentTeamId == 0)
            {
                LastResult = "Choose a playable HKMP team before publishing progress to a team-scoped room.";
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "LOCAL_EVENT_REJECTED", "category=" + syncEvent.Category + "; state=" + (syncEvent.StateId ?? syncEvent.ItemSyncId) + "; reason=team-id-zero");
                return false;
            }

            if (string.IsNullOrWhiteSpace(syncEvent.EventId)) syncEvent.EventId = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(syncEvent.StateId) || syncEvent.StateId.Length > 256 ||
                syncEvent.Payload == null || syncEvent.Payload.Length > 1200 ||
                !Enum.IsDefined(typeof(SyncCategory), syncEvent.Category) ||
                !Enum.IsDefined(typeof(SyncOperation), syncEvent.Operation))
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "LOCAL_EVENT_REJECTED", "event=" + syncEvent.EventId + "; reason=invalid-event-data");
                return false;
            }
            if ((!string.IsNullOrWhiteSpace(syncEvent.RoomId) && !string.Equals(syncEvent.RoomId, room.RoomId, StringComparison.Ordinal)) ||
                (!string.IsNullOrWhiteSpace(syncEvent.SessionId) && !string.Equals(syncEvent.SessionId, room.SessionId, StringComparison.Ordinal)))
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "LOCAL_EVENT_REJECTED", "event=" + syncEvent.EventId + "; reason=room-or-session-mismatch");
                return false;
            }

            syncEvent.RoomId = room.RoomId;
            syncEvent.SessionId = room.SessionId;
            syncEvent.SenderName = Username;
            syncEvent.SenderTeamId = (byte)Math.Max(0, Math.Min(byte.MaxValue, CurrentTeamId));
            syncEvent.SchemaVersion = Identifier.ProtocolVersion;

            if (_outgoingEvents.TryGetValue(syncEvent.EventId, out var existing))
            {
                if (!string.Equals(existing.RoomId, syncEvent.RoomId, StringComparison.Ordinal) ||
                    !string.Equals(existing.SessionId, syncEvent.SessionId, StringComparison.Ordinal))
                {
                    ItemSyncDiagnostics.Record("SYNC.CLIENT", "LOCAL_EVENT_REJECTED", "event=" + syncEvent.EventId + "; reason=event-id-session-conflict");
                    return false;
                }
                return true;
            }
            if (_outgoingEvents.Count >= MaximumPendingEvents)
            {
                LastResult = "The local synchronization queue is full. Reconnect or refresh the room before collecting more synchronized progress.";
                ItemSyncDiagnostics.Warn(LastResult);
                return false;
            }

            _outgoingEvents[syncEvent.EventId] = CloneEvent(syncEvent);
            SaveOutgoingEvents();
            PersistRecoverySnapshot();
            ItemSyncDiagnostics.Record("SYNC.CLIENT", "LOCAL_EVENT_QUEUED", "event=" + syncEvent.EventId + "; category=" + syncEvent.Category + "; operation=" + syncEvent.Operation + "; item=" + (syncEvent.ItemSyncId ?? string.Empty) + "; state=" + (syncEvent.StateId ?? string.Empty));
            var sent = TrySendCollection(SyncServerPacketId.Event, new SyncEventPacket(CloneEvent(syncEvent)));
            if (!sent)
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "LOCAL_EVENT_RETAINED", "event=" + syncEvent.EventId + "; reason=transport-send-failed");
            return sent;
        }

        private void OnRoomState(RoomInfoDto room)
        {
            ItemSyncDiagnostics.Record("ROOM.CLIENT", "ROOM_STATE_RECEIVED", room == null ? "<null>" : "inRoom=" + room.IsInRoom + "; room=" + room.RoomId + "; code=" + room.RoomCode + "; status=" + room.Status + "; members=" + (room.Members == null ? 0 : room.Members.Count) + "; sequence=" + room.EventSequence + "; snapshotPending=" + room.SnapshotPending);
            if (room == null || room.IsInRoom && (room.Settings == null || room.Members == null ||
                room.Members.Any(member => member == null) || string.IsNullOrWhiteSpace(room.RoomId))) return;
            _itemSyncServerResponded = true;
            if (!room.IsInRoom && _hostLookupDeadline > 0f && CurrentRoom?.IsInRoom != true) return;
            CancelHostLookup();
            var previous = CurrentRoom;
            var previousCheckpointKey = CheckpointKey();
            var ownerChanged = previous != null && previous.IsInRoom &&
                string.Equals(previous.RoomId, room.RoomId, StringComparison.Ordinal) &&
                previous.OwnerId != room.OwnerId;
            if (_pendingRecoveryRoomConfirmation)
            {
                if (!room.IsInRoom)
                {
                    if (_recoveryRetryAt > 0f) return;
                    var expectedRoomCode = _pendingRecoveryRoomCode;
                    ClearPendingRecoveryTarget();
                    if (LastResult.IndexOf("saved room", StringComparison.OrdinalIgnoreCase) < 0 &&
                        LastResult.IndexOf("saved session", StringComparison.OrdinalIgnoreCase) < 0)
                        LastResult = "Could not rejoin saved room " + expectedRoomCode + ". Check that the host is running the same session.";
                }
                else if (!string.Equals(room.RoomId, _pendingRecoveryRoomId, StringComparison.Ordinal) ||
                         room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave &&
                         !string.Equals(room.SessionId ?? string.Empty, _pendingRecoverySessionId, StringComparison.Ordinal))
                {
                    var expectedRoomCode = _pendingRecoveryRoomCode;
                    _pendingImportArchive = null;
                    _pendingSaveImportSessionId = string.Empty;
                    _saveArchiveTransfer = null;
                    CurrentRoom = new RoomInfoDto();
                    _snapshotPending = false;
                    _snapshotTransfer = null;
                    _pendingSnapshot = null;
                    if (_api.NetClient.IsConnected) _api.ClientManager.Disconnect();
                    LastResult = "Room " + expectedRoomCode + " now hosts a different session. Disconnected without changing your save.";
                    RequestRoomDirectory();
                    StateChanged?.Invoke();
                    return;
                }
                else
                {
                    ClearPendingRecoveryTarget();
                }
            }
            if (!room.IsInRoom)
            {
                if (previous?.IsInRoom == true)
                {
                    _sharedSaveLoad = null;
                    _sharedSaveRetryNeeded = false;
                    _sharedSaveLoaded = false;
                }
                _roomEntryDeadline = 0f;
                FlushPendingLocalPersistence(true);
                ResetMemberUpload();
                _pendingBaselineRequest = null;
                _pendingBaselineDeadline = 0f;
                if (previous != null && previous.IsInRoom && previous.Settings != null &&
                    previous.Settings.SaveSyncMode != SaveSyncMode.PersonalSave && !_personalSaveRestoredWhileInRoom)
                {
                    RequestRoomPersonalRestore(previous.RoomId);
                    RestorePersonalProfileAtTitle();
                }
                CurrentRoom = new RoomInfoDto();
                _roomProfileId = -1;
                _saveArchiveTransfer = null;
                _incomingSaveProfileId = -1;
                _pendingImportArchive = null;
                _pendingSaveImportSessionId = string.Empty;
                _snapshotPending = false;
                _snapshotTransfer = null;
                _pendingSnapshot = null;
                _bufferedEvents.Clear();
                _recentEvents.Clear();
                _baselineSend = null;
                UnityEngine.PlayerPrefs.DeleteKey(SavedRoomCodeKey);
                _checkpointLoaded = false;
                _lastAppliedSequence = 0;
                _lastRequestedLockedTeamId = 0;
                _nextTeamSelectionAttempt = 0f;
                _lockedTeamRefreshPending = false;
                _appliedEventIds.Clear();
                _outgoingEvents.Clear();
                _outgoingEventStorageKey = string.Empty;
                _itemChanger.ResetSession();
                WorldStates.ResetSession();
                UnityEngine.PlayerPrefs.Save();
                StateChanged?.Invoke();
                if (_api.NetClient.IsConnected) RequestRoomDirectory();
                return;
            }

            if (previous != null && previous.IsInRoom && previous.Settings != null && room.Settings != null &&
                previous.Settings.SaveSyncMode != SaveSyncMode.PersonalSave && room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave)
            {
                RequestRoomPersonalRestore(previous.RoomId);
                RestorePersonalProfileAtTitle();
            }

            if (previous?.RoomId != room.RoomId || room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave)
            {
                _titleCheckpoint = null;
                _resumingLocalCheckpoint = false;
                _sharedSaveLoad = null;
                _sharedSaveRetryNeeded = false;
                _sharedSaveLoaded = false;
            }

            var sessionChanged = previous == null || !previous.IsInRoom ||
                !string.Equals(previous.RoomId, room.RoomId, StringComparison.Ordinal) ||
                !string.Equals(previous.SessionId, room.SessionId, StringComparison.Ordinal);
            var ownerHandoffDuringSession = ownerChanged && !sessionChanged && room.Status == RoomStatus.Running;
            var groupChanged = !sessionChanged && previousCheckpointKey.Length > 0 &&
                !string.Equals(previousCheckpointKey, CheckpointKeyFor(room), StringComparison.Ordinal);
            if (_pendingBaselineRequest != null &&
                (room.Status != RoomStatus.Starting ||
                 !string.Equals(_pendingBaselineRequest.RoomId, room.RoomId, StringComparison.Ordinal) ||
                 !string.Equals(_pendingBaselineRequest.SessionId, room.SessionId ?? string.Empty, StringComparison.Ordinal)))
            {
                _pendingBaselineRequest = null;
                _pendingBaselineDeadline = 0f;
            }
            if (sessionChanged || groupChanged)
            {
                FlushPendingLocalPersistence(true);
                _nextProfileAttempt = 0f;
                _snapshotTransfer = null;
                _pendingSnapshot = null;
                _nextSnapshotRequestTime = 0f;
                _bufferedEvents.Clear();
                _appliedEventIds.Clear();
                _outgoingEvents.Clear();
                _outgoingEventStorageKey = string.Empty;
                _lastAppliedSequence = 0;
                _checkpointLoaded = false;
                _itemChanger.ResetSession();
                WorldStates.ResetSession();
                _snapshotPending = room.Status == RoomStatus.Starting || room.Status == RoomStatus.Running;
            }
            else if (room.SnapshotPending || ownerHandoffDuringSession)
            {
                _snapshotPending = true;
                if (ownerHandoffDuringSession)
                {
                    _pendingSnapshot = null;
                    _snapshotTransfer = null;
                    _bufferedEvents.Clear();
                    _nextSnapshotRequestTime = 0f;
                    ItemSyncDiagnostics.Record("ROOM.CLIENT", "OWNER_HANDOFF_SNAPSHOT_REQUIRED",
                        "room=" + room.RoomId + "; previousOwner=" + previous.OwnerId +
                        "; newOwner=" + room.OwnerId + "; session=" + (room.SessionId ?? string.Empty));
                }
            }
            else if (room.Status != RoomStatus.Running && room.Status != RoomStatus.Starting)
            {
                _snapshotPending = false;
                _pendingSnapshot = null;
                _snapshotTransfer = null;
                _bufferedEvents.Clear();
            }

            var restartSaveTransfer = sessionChanged && previous?.RoomId == room.RoomId &&
                room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave &&
                ((_saveArchiveTransfer != null && _saveArchiveTransfer.SessionId != room.SessionId) ||
                 (HasPendingSaveImport && _pendingSaveImportSessionId != room.SessionId) ||
                 (room.Status == RoomStatus.Starting && !_deferPersonalRestoreUntilNextTitleEntry &&
                  !SessionSaveSlotService.IsRoomSaveLoaded(room.RoomId, GetGameManagerProfileId())));
            if (room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave)
                _roomProfileId = -1;
            else
                _roomProfileId = ResolveRoomProfile(room);
            CurrentRoom = room;
            _roomEntryDeadline = 0f;
            if (sessionChanged)
            {
                _importFingerprint = null;
                _saveRefreshAfter = Time.unscaledTime + 5f;
                if (previous?.RoomId != room.RoomId) _personalSaveRestoredWhileInRoom = false;
                ResetMemberUpload();
                _lastUploadedSaveArchiveHash = string.Empty;
                _nextSaveArchiveUploadTime = Time.unscaledTime + 30f;
                if (_saveArchiveTransfer != null &&
                    (!string.Equals(_saveArchiveTransfer.RoomId, room.RoomId, StringComparison.Ordinal) ||
                     !string.Equals(_saveArchiveTransfer.SessionId, room.SessionId ?? string.Empty, StringComparison.Ordinal)))
                    _saveArchiveTransfer = null;
            }
            if (HasPendingSaveImport &&
                (room.Settings == null ||
                 !string.Equals(_activeSaveRoomId, room.RoomId, StringComparison.Ordinal) ||
                 !string.Equals(_pendingSaveImportSessionId, room.SessionId ?? string.Empty, StringComparison.Ordinal)))
            {
                _pendingImportArchive = null;
                _pendingSaveImportSessionId = string.Empty;
                _incomingSaveProfileId = -1;
            }
            _activeSaveRoomId = room.RoomId;
            EnsureLockedTeam(room, CurrentTeamId, room.Settings.LockedTeamId);
            var currentCheckpointKey = CheckpointKey();
            if (sessionChanged || !string.Equals(previousCheckpointKey, currentCheckpointKey, StringComparison.Ordinal) ||
                room.Status == RoomStatus.Running && !_checkpointLoaded)
            {
                LoadCheckpoint();
                _checkpointLoaded = true;
            }
            PersistRecoverySnapshot(true);
            if (_directoryAfterRefresh) RequestRoomDirectory();
            UnityEngine.PlayerPrefs.SetString(SavedRoomCodeKey, room.RoomCode ?? string.Empty);
            UnityEngine.PlayerPrefs.SetString(LastRoomCodeKey, room.RoomCode ?? string.Empty);
            UnityEngine.PlayerPrefs.Save();
            StateChanged?.Invoke();
            if (ownerHandoffDuringSession)
                RequestSnapshot();
            if (restartSaveTransfer && !HasPendingSaveImport && _saveArchiveTransfer == null)
                SendRefresh(room.RoomCode);
            if (HasPendingSaveImport && room.Settings != null &&
                room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave &&
                string.Equals(_activeSaveRoomId, room.RoomId, StringComparison.Ordinal) &&
                string.Equals(_pendingSaveImportSessionId, room.SessionId ?? string.Empty, StringComparison.Ordinal))
                ApplyPendingSharedSave();
            AcceptCompletedRoomSave();
        }

        private void OnOperationResult(OperationResultDto result)
        {
            ItemSyncDiagnostics.Record("ROOM.CLIENT", "OPERATION_RESULT_RECEIVED", result == null ? "<null>" : "success=" + result.Success + "; message=" + result.Message);
            if (result == null) return;
            _itemSyncServerResponded = true;
            if (_waitingForHostArchive && !result.Success && string.IsNullOrEmpty(result.EventId)) CancelHostLookup();
            if (_roomEntryDeadline > 0f && !result.Success && string.IsNullOrEmpty(result.EventId))
            {
                _roomEntryDeadline = 0f;
                if (result.Message == Identifier.SavedRoomStarting && !result.DisconnectClient &&
                    _waitingForSharedRoom && CurrentRoom?.IsInRoom != true)
                {
                    if (_recoveryRetryDeadline <= 0f) _recoveryRetryDeadline = Time.unscaledTime + 65f;
                    if (Time.unscaledTime + 2f < _recoveryRetryDeadline)
                    {
                        _recoveryRetryAt = Time.unscaledTime + 2f;
                        LastResult = "Waiting for the room to finish loading progress…";
                        StateChanged?.Invoke();
                        return;
                    }
                }
                if (_directoryAfterRefresh && !result.DisconnectClient) RequestRoomDirectory();
                if (CurrentRoom == null || !CurrentRoom.IsInRoom) _saveArchiveTransfer = null;
            }
            const string hostSaveReadyPrefix = "HOST_SAVE_UPLOAD_READY:";
            if (result.Success && result.Message != null && result.Message.StartsWith(hostSaveReadyPrefix, StringComparison.Ordinal))
            {
                HandleHostSaveUploadReady(result.Message.Substring(hostSaveReadyPrefix.Length));
                return;
            }
            if (!string.IsNullOrWhiteSpace(result.EventId))
            {
                var removed = RemoveOutgoingEvent(result.EventId);
                _itemChanger.RejectPendingLocalEvent(result.EventId);
                SaveOutgoingEvents();
                LastResult = result.Message ?? "The server rejected a synchronization event.";
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "SYNC_EVENT_REJECTED_BY_SERVER", "event=" + result.EventId + "; removed=" + removed + "; reason=" + LastResult);
                StateChanged?.Invoke();
                return;
            }
            var previousResult = LastResult;
            LastResult = result.Message ?? string.Empty;
            if (!result.Success) ItemSyncDiagnostics.Warn(LastResult);
            var hostSavePublished = result.Success && result.Message != null &&
                result.Message.IndexOf("shared save profile was published", StringComparison.OrdinalIgnoreCase) >= 0 &&
                _pendingHostSaveUpload != null;
            if (hostSavePublished)
            {
                _titleCheckpoint = null;
                _resumingLocalCheckpoint = false;
                RemoveQueuedSaveTransferChunks(_pendingHostSaveUpload.TransferId);
                var archive = _pendingHostSaveArchive;
                _pendingHostSaveArchive = null;
                _pendingHostSaveUpload = null;
                if (archive == null)
                {
                    LastResult = "The shared save profile was published to all rooms.";
                    StateChanged?.Invoke();
                    return;
                }
                var hasCurrentRoom = CurrentRoom != null && CurrentRoom.IsInRoom;
                _importFingerprint = null;
                _pendingImportArchive = archive;
                if (hasCurrentRoom)
                {
                    _incomingSaveProfileId = -1;
                    _activeSaveRoomId = CurrentRoom.RoomId;
                    _pendingSaveImportSessionId = CurrentRoom.SessionId ?? string.Empty;
                    ApplyPendingSharedSave();
                }
                else
                {
                    _activeSaveRoomId = SaveProfileService.GlobalHostSaveRoomId;
                    _pendingSaveImportSessionId = string.Empty;
                    ApplyPendingSharedSave();
                }
            }
            else if (!result.Success && _pendingHostSaveUpload != null)
            {
                RemoveQueuedSaveTransferChunks(_pendingHostSaveUpload.TransferId);
                ItemSyncDiagnostics.Record("SAVE.CLIENT", "HOST_SAVE_UPLOAD_REJECTED",
                    "transfer=" + _pendingHostSaveUpload.TransferId + "; stage=" +
                    (_pendingHostSaveUpload.AwaitingHeaderAcknowledgement ? "header" :
                     _pendingHostSaveUpload.AwaitingPublicationAcknowledgement ? "publication" : "unknown") +
                    "; message=" + (result.Message ?? string.Empty));
                _pendingHostSaveArchive = null;
                _pendingHostSaveUpload = null;
            }
            var checkpointAcknowledged = _memberTransferId != null && result.Message != null &&
                result.Message.IndexOf("checkpointed", StringComparison.OrdinalIgnoreCase) >= 0 &&
                !HasQueuedSaveTransferChunks(_memberTransferId);
            if (checkpointAcknowledged)
            {
                if (result.Success && !string.IsNullOrEmpty(_pendingSaveArchiveHash))
                    _lastUploadedSaveArchiveHash = _pendingSaveArchiveHash;
                _pendingSaveArchiveHash = string.Empty;
                _memberTransferId = null;
                _memberUploadDeadline = 0f;
                if (!result.Success)
                {
                    ResetMemberUpload();
                    _nextSaveArchiveUploadTime = Time.unscaledTime + 2f;
                }
                else if (_repeatMemberUpload)
                {
                    _repeatMemberUpload = false;
                    if (_sharedSaveLoad != null)
                    {
                        _nextSaveArchiveUploadTime = 0f;
                        return;
                    }
                    if (!SendMemberSaveArchive(true))
                    {
                        ResetMemberUpload();
                        LastResult = "The latest room save could not be uploaded. You remain in the room.";
                        StateChanged?.Invoke();
                    }
                    return;
                }
            }
            if (checkpointAcknowledged && result.Success && !_leaveAfterSaveUpload && !_restorePersonalAfterCheckpointAck && !SaveProfileService.IsAtTitleScreen)
            {
                LastResult = previousResult;
                return;
            }
            if (_restorePersonalAfterCheckpointAck && result.Success && checkpointAcknowledged)
            {
                _restorePersonalAfterCheckpointAck = false;
                if (_resumeAfterCheckpoint && SaveProfileService.IsAtTitleScreen && CurrentRoom?.IsInRoom == true)
                {
                    _resumeAfterCheckpoint = false;
                    var slot = SessionSaveSlotService.GetActiveRoomProfileId(CurrentRoom.RoomId);
                    if (slot >= 0 && !HasPendingSaveImport && _saveArchiveTransfer == null &&
                        SaveProfileService.TryCaptureActiveArchive(slot, out var local, out _) &&
                        string.Equals(_lastUploadedSaveArchiveHash, ComputeArchiveSha256(local), StringComparison.OrdinalIgnoreCase) &&
                        TrySelectGameManagerProfileId(slot) &&
                        SessionSaveSlotService.TryActivate(CurrentRoom.RoomId, slot, out _) && StartRoomProfile(slot)) return;
                    SendRefresh(CurrentRoom.RoomCode);
                    LastResult = "Restoring the room checkpoint…";
                    StateChanged?.Invoke();
                    return;
                }
                if (CurrentRoom != null && CurrentRoom.IsInRoom && CurrentRoom.Settings != null &&
                    CurrentRoom.Settings.SaveSyncMode != SaveSyncMode.PersonalSave)
                {
                    RequestRoomPersonalRestore(CurrentRoom.RoomId);
                    if (RestorePersonalProfileAtTitle())
                    {
                        _saveRefreshAfter = 0f;
                        LastResult = "Room progress saved. Open any slot to continue in this room.";
                        StateChanged?.Invoke();
                        return;
                    }
                }
            }
            if (_leaveAfterSaveUpload && result.Success && checkpointAcknowledged)
            {
                _leaveAfterSaveUpload = false;
                _sendingDeferredLeave = true;
                try { SendAction(RoomActionKind.Leave); }
                finally { _sendingDeferredLeave = false; }
                return;
            }
            if (_leaveAfterSaveUpload && !result.Success)
            {
                _leaveAfterSaveUpload = false;
                LastResult += " You are still in the room.";
            }
            if (result.DisconnectClient && _api.NetClient.IsConnected)
            {
                var rejectionMessage = LastResult;
                _api.ClientManager.Disconnect();
                LastResult = rejectionMessage + " You were disconnected from this HKMP server because this profile could not resume the room session.";
                StateChanged?.Invoke();
                return;
            }
            StateChanged?.Invoke();
        }

        private bool RestorePersonalProfileAtTitle()
        {
            if (!SaveProfileService.TryRestoreRequestedPersonalProfile(out var restoredProfileId, out var restoreMessage))
            {
                if (!string.IsNullOrEmpty(restoreMessage))
                {
                    LastResult = restoreMessage;
                    StateChanged?.Invoke();
                }
                return false;
            }

            TrySetGameManagerProfileId(restoredProfileId);
            if (CurrentRoom != null && CurrentRoom.IsInRoom && CurrentRoom.Settings != null &&
                CurrentRoom.Settings.SaveSyncMode != SaveSyncMode.PersonalSave)
                _personalSaveRestoredWhileInRoom = true;
            LastResult = "Personal save restored.";
            StateChanged?.Invoke();
            return true;
        }

        private void OnRoomDirectory(RoomDirectoryDto directory)
        {
            ItemSyncDiagnostics.Record("ROOM.CLIENT", "ROOM_DIRECTORY_RECEIVED", "count=" + (directory == null || directory.Rooms == null ? 0 : directory.Rooms.Count));
            if (directory == null) return;
            _itemSyncServerResponded = true;
            _availableRooms.Clear();
            _canManageGlobalSaveSettings = directory.CanManageGlobalSaveSettings;
            _isServerAdmin = directory.IsServerAdmin;
            _globalSaveSettings = directory.GlobalSaveSettings == null
                ? new RoomSettingsDto()
                : directory.GlobalSaveSettings.Copy();
            if (directory.Rooms != null)
            {
                foreach (var room in directory.Rooms)
                {
                    if (room?.Settings == null || room.Members == null || room.Members.Any(member => member == null) ||
                        string.IsNullOrWhiteSpace(room.RoomCode) || string.IsNullOrWhiteSpace(room.RoomId)) continue;
                    _availableRooms.Add(room);
                }
            }
            RoomDirectoryLoaded = true;
            if (_hostLookupDeadline > 0f && !_waitingForHostArchive && IsConnected) LoadConnectedHostSave(directory.ReturnRoomId);
            RoomDirectoryUpdated?.Invoke();
            StateChanged?.Invoke();
        }

        private void OnSnapshotHeader(SnapshotHeaderPacket header)
        {
            ItemSyncDiagnostics.Record("SNAPSHOT.CLIENT", "SNAPSHOT_HEADER_RECEIVED", header == null ? "<null>" : "transfer=" + header.TransferId + "; chunks=" + header.ChunkCount + "; bytes=" + header.ByteCount + "; sequence=" + header.Sequence);
            if (header == null || string.IsNullOrWhiteSpace(header.TransferId) || header.ChunkCount < 1 || header.ChunkCount > MaximumSnapshotChunks || header.ByteCount < 1 || header.ByteCount > MaximumSnapshotBytes) return;
            if (CurrentRoom == null || !CurrentRoom.IsInRoom || CurrentRoom.Status != RoomStatus.Running ||
                !string.Equals(header.SessionId, CurrentRoom.SessionId, StringComparison.Ordinal)) return;
            _pendingSnapshot = null;
            _snapshotPending = true;
            _nextSnapshotRequestTime = Time.unscaledTime + 2f;
            _snapshotTransfer = new SnapshotTransfer
            {
                TransferId = header.TransferId,
                SessionId = header.SessionId,
                ChunkCount = header.ChunkCount,
                ByteCount = header.ByteCount,
                Sequence = header.Sequence,
                StartedAt = Time.unscaledTime
            };
        }

        private void OnSnapshotChunk(SnapshotChunkPacket chunk)
        {
            var transfer = _snapshotTransfer;
            if (transfer == null || chunk == null || !string.Equals(transfer.TransferId, chunk.TransferId, StringComparison.Ordinal)) return;
            if (chunk.Index < 0 || chunk.Index >= transfer.ChunkCount || chunk.Data == null || chunk.Data.Length > Identifier.SnapshotChunkLength + 32) return;
            if (transfer.Chunks.ContainsKey(chunk.Index)) return;
            transfer.StartedAt = Time.unscaledTime;
            transfer.Chunks.Add(chunk.Index, chunk.Data);
            ItemSyncDiagnostics.Record("SNAPSHOT.CLIENT", "SNAPSHOT_CHUNK_RECEIVED", "transfer=" + chunk.TransferId + "; index=" + chunk.Index + "; received=" + transfer.Chunks.Count + "/" + transfer.ChunkCount);
            if (transfer.Chunks.Count != transfer.ChunkCount) return;

            var snapshotApplied = false;
            var snapshotQueued = false;
            try
            {
                var encoded = new StringBuilder();
                for (var index = 0; index < transfer.ChunkCount; index++)
                {
                    if (!transfer.Chunks.TryGetValue(index, out var data)) throw new InvalidOperationException("Snapshot transfer is missing chunk " + index + ".");
                    encoded.Append(data);
                }
                var bytes = Convert.FromBase64String(encoded.ToString());
                if (bytes.Length != transfer.ByteCount || bytes.Length > MaximumSnapshotBytes) throw new InvalidOperationException("Snapshot size mismatch.");
                var snapshot = JsonConvert.DeserializeObject<RoomSnapshotDto>(Encoding.UTF8.GetString(bytes));
                if (snapshot == null || snapshot.SchemaVersion != Identifier.ProtocolVersion || snapshot.LastSequence != transfer.Sequence || CurrentRoom == null || snapshot.RoomId != CurrentRoom.RoomId || snapshot.SessionId != transfer.SessionId)
                    throw new InvalidOperationException("Snapshot does not match the active room session.");
                ItemSyncDiagnostics.Record("SNAPSHOT.CLIENT", "SNAPSHOT_DESERIALIZED", "items=" + (snapshot.ItemHistory == null ? 0 : snapshot.ItemHistory.Count) + "; worldStates=" + (snapshot.WorldStates == null ? 0 : snapshot.WorldStates.Count) + "; sequence=" + snapshot.LastSequence);
                if (IsSafeToApplyIncomingEvents())
                {
                    ApplySnapshot(snapshot);
                    snapshotApplied = true;
                }
                else
                {
                    _pendingSnapshot = snapshot;
                    snapshotQueued = true;
                    ItemSyncDiagnostics.Record("SNAPSHOT.CLIENT", "SNAPSHOT_QUEUED_FOR_SAFE_FRAME", "sequence=" + snapshot.LastSequence);
                }
            }
            catch (Exception exception)
            {
                LastResult = "Could not apply room snapshot: " + exception.GetBaseException().Message;
                ItemSyncDiagnostics.Error(LastResult);
            }
            finally
            {
                _snapshotTransfer = null;
                if (snapshotApplied)
                {
                    _snapshotPending = false;
                    _nextSnapshotRequestTime = 0f;
                }
                else if (snapshotQueued)
                {
                    _snapshotPending = true;
                    _nextSnapshotRequestTime = float.MaxValue;
                }
                else
                {
                    _snapshotPending = true;
                    _nextSnapshotRequestTime = Time.unscaledTime + 2f;
                }
            }

            if (snapshotQueued)
            {
                StateChanged?.Invoke();
                return;
            }
            if (!snapshotApplied)
            {
                ItemSyncDiagnostics.Record("SNAPSHOT.CLIENT", "SNAPSHOT_APPLY_FAILED", LastResult);
                return;
            }
            ItemSyncDiagnostics.Record("SNAPSHOT.CLIENT", "SNAPSHOT_APPLIED", "sequence=" + _lastAppliedSequence);
            if (CurrentRoom != null) CurrentRoom.SnapshotPending = false;
            if (IsSafeToApplyIncomingEvents()) FlushBufferedEvents();
            ResendPendingOutgoingEvents();
            StateChanged?.Invoke();
        }

        private bool HasRequiredTeam()
        {
            var settings = CurrentRoom?.Settings;
            return settings != null && (!settings.TeamLockEnabled ||
                CurrentTeamId == settings.LockedTeamId &&
                CurrentRoom.Members.Any(member => member.IsSelf && member.TeamId == settings.LockedTeamId));
        }

        private bool IsSafeToApplyIncomingEvents()
        {
            if (!ReadyForRoomProgress() || !HasRequiredTeam() || CurrentRoom.Status != RoomStatus.Running || !ItemChangerReady ||
                SaveProfileService.IsOnTitleScene || HeroController.instance == null) return false;
            try
            {
                var sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? string.Empty;
                if (sceneName.IndexOf("Cinematic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    sceneName.IndexOf("Cutscene", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;

                var gameManager = global::GameManager.instance;
                if (gameManager == null) return false;
                var managerType = gameManager.GetType();
                for (var current = managerType; current != null; current = current.BaseType)
                {
                    foreach (var memberName in new[] { "IsInSceneTransition", "isInSceneTransition", "isTransitioning", "IsInCutscene", "isInCutscene" })
                    {
                        var property = current.GetProperty(memberName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);
                        if (property != null && property.PropertyType == typeof(bool) && property.GetIndexParameters().Length == 0 && (bool)property.GetValue(gameManager, null)) return false;
                        var field = current.GetField(memberName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);
                        if (field != null && field.FieldType == typeof(bool) && (bool)field.GetValue(gameManager)) return false;
                    }
                }
                var hero = HeroController.instance;
                if (hero == null) return false;
                if (HasAnyTrueBooleanMember(hero, "isDead", "dead", "IsDead", "isRespawning", "respawning", "IsRespawning"))
                    return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool HasAnyTrueBooleanMember(object instance, params string[] names)
        {
            if (instance == null || names == null) return false;
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            for (var current = instance.GetType(); current != null; current = current.BaseType)
            {
                foreach (var name in names)
                {
                    try
                    {
                        var property = current.GetProperty(name, flags | System.Reflection.BindingFlags.DeclaredOnly | System.Reflection.BindingFlags.IgnoreCase);
                        if (property != null && property.PropertyType == typeof(bool) && property.GetIndexParameters().Length == 0 && (bool)property.GetValue(instance, null)) return true;
                    }
                    catch { }
                    try
                    {
                        var field = current.GetField(name, flags | System.Reflection.BindingFlags.DeclaredOnly | System.Reflection.BindingFlags.IgnoreCase);
                        if (field != null && field.FieldType == typeof(bool) && (bool)field.GetValue(instance)) return true;
                    }
                    catch { }
                }
            }
            return false;
        }

        private void FlushBufferedEvents()
        {
            if (_bufferedEvents.Count == 0 || !IsSafeToApplyIncomingEvents()) return;
            var pending = _bufferedEvents.OrderBy(item => item.Sequence).ToList();
            _bufferedEvents.Clear();
            foreach (var syncEvent in pending)
            {
                if (syncEvent == null || syncEvent.Sequence <= _lastAppliedSequence) continue;
                if (syncEvent.RoomId != CurrentRoom?.RoomId || syncEvent.SessionId != CurrentRoom?.SessionId) continue;
                ApplyEvent(syncEvent);
            }
            ItemSyncDiagnostics.Record("SYNC.CLIENT", "SAFE_DELIVERY_QUEUE_FLUSHED", "count=" + pending.Count + "; lastSequence=" + _lastAppliedSequence);
        }

        private void OnSyncEvent(SyncEventDto syncEvent)
        {
            if (syncEvent == null)
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_DROPPED", "reason=null-event");
                return;
            }
            ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_RECEIVED", "event=" + syncEvent.EventId + "; category=" + syncEvent.Category + "; sequence=" + syncEvent.Sequence + "; sender=" + syncEvent.SenderName + "; state=" + (syncEvent.StateId ?? syncEvent.ItemSyncId));
            if (CurrentRoom == null || !CurrentRoom.IsInRoom)
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_DROPPED", "event=" + syncEvent.EventId + "; reason=not-in-room");
                return;
            }
            if (syncEvent.RoomId != CurrentRoom.RoomId || syncEvent.SessionId != CurrentRoom.SessionId)
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_DROPPED", "event=" + syncEvent.EventId + "; reason=room-or-session-mismatch");
                return;
            }
            if (syncEvent.Sequence <= 0)
            {
                if (RemoveOutgoingEvent(syncEvent.EventId)) SaveOutgoingEvents();
                return;
            }
            var currentTeamId = CurrentTeamId;
            if (CurrentRoom.Settings.TeamLockEnabled && currentTeamId != CurrentRoom.Settings.LockedTeamId)
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_DROPPED", "event=" + syncEvent.EventId + "; reason=local-team-lock-mismatch");
                return;
            }
            if (CurrentRoom.Settings.Scope == RoomSyncScope.TeamWithinRoom)
            {
                var member = FindLocalMember(CurrentRoom);
                var ownTeamId = member == null ? currentTeamId : member.TeamId;
                if (ownTeamId <= 0 || syncEvent.SenderTeamId != ownTeamId)
                {
                    ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_DROPPED", "event=" + syncEvent.EventId + "; reason=team-scope-mismatch; local=" + ownTeamId + "; sender=" + syncEvent.SenderTeamId);
                    return;
                }
            }
            if (!_snapshotPending && _snapshotTransfer == null && CurrentRoom.Settings.Scope == RoomSyncScope.RoomWide &&
                syncEvent.Sequence > 0 && _lastAppliedSequence > 0 && syncEvent.Sequence > _lastAppliedSequence + 1)
            {
                if (!_bufferedEvents.Any(item => string.Equals(item.EventId, syncEvent.EventId, StringComparison.Ordinal)))
                    _bufferedEvents.Add(syncEvent);
                _snapshotPending = true;
                _nextSnapshotRequestTime = 0f;
                LastResult = "A synchronization event was missed. Refreshing the room checkpoint.";
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "ROOM_WIDE_SEQUENCE_GAP", "received=" + syncEvent.Sequence + "; last=" + _lastAppliedSequence + "; event=" + syncEvent.EventId);
                RequestSnapshot();
                StateChanged?.Invoke();
                return;
            }
            if (_snapshotPending || _snapshotTransfer != null || _bufferedEvents.Count > 0 || !IsSafeToApplyIncomingEvents())
            {
                if (_bufferedEvents.Count >= 10000)
                {
                    _bufferedEvents.Clear();
                    _snapshotTransfer = null;
                    _pendingSnapshot = null;
                    _snapshotPending = true;
                    _nextSnapshotRequestTime = 0f;
                    LastResult = "Snapshot event buffer reached its limit. Requesting a fresh snapshot.";
                    ItemSyncDiagnostics.Warn(LastResult);
                    RequestSnapshot();
                    return;
                }
                _bufferedEvents.Add(syncEvent);
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_BUFFERED", "event=" + syncEvent.EventId + "; buffered=" + _bufferedEvents.Count);
                return;
            }
            ApplyEvent(syncEvent);
        }

        private void ApplySnapshot(RoomSnapshotDto snapshot)
        {
            if (snapshot.ItemHistory == null || snapshot.WorldStates == null ||
                snapshot.ItemHistory.Any(item => item == null) || snapshot.WorldStates.Any(state => state == null))
                throw new InvalidDataException("Snapshot contains invalid item or world-state records.");
            foreach (var item in snapshot.ItemHistory.OrderBy(item => item.Sequence))
            {
                if (RemoveOutgoingEvent(item.EventId)) continue;
                if (item.Sequence <= _lastAppliedSequence) continue;
                if (CurrentRoom.Settings.IsEnabled(item.Category, item.Subcategory, item.ItemSyncId, item.StateId)) _itemChanger.ApplySnapshotItem(item);
            }
            foreach (var state in snapshot.WorldStates)
            {
                RemoveOutgoingEvent(state.EventId);
                if (!CurrentRoom.Settings.IsEnabled(state.Category, state.Subcategory, null, state.StateId)) continue;
                if (state.Category == SyncCategory.ItemChangerVisit) _itemChanger.ApplyVisitState(state);
                else WorldStates.Apply(state);
            }
            if (CurrentRoom.Settings.Geo && snapshot.WorldStates.Any(state => state.StateId == "playerdata/geo"))
            {
                foreach (var eventId in _outgoingEvents.Where(pair => pair.Value.StateId == "playerdata/geo").Select(pair => pair.Key).ToList())
                    RemoveOutgoingEvent(eventId);
            }
            foreach (var eventId in snapshot.ProcessedEventIds ?? new List<string>()) RemoveOutgoingEvent(eventId);
            _lastAppliedSequence = Math.Max(_lastAppliedSequence, snapshot.LastSequence);
            SaveCheckpoint();
            SaveOutgoingEvents();
        }

        private void ApplyEvent(SyncEventDto syncEvent)
        {
            if (syncEvent == null) return;
            ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_APPLY_START", "event=" + syncEvent.EventId + "; category=" + syncEvent.Category + "; item=" + (syncEvent.ItemSyncId ?? string.Empty) + "; state=" + (syncEvent.StateId ?? string.Empty) + "; sequence=" + syncEvent.Sequence);
            AddRecentEvent(syncEvent);
            if (RemoveOutgoingEvent(syncEvent.EventId))
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_IS_LOCAL_ECHO", "event=" + syncEvent.EventId);
                if (syncEvent.Sequence > _lastAppliedSequence) _lastAppliedSequence = syncEvent.Sequence;
                SaveCheckpoint();
                SaveOutgoingEvents();
                return;
            }
            if (CurrentRoom != null && CurrentRoom.Settings != null &&
                !CurrentRoom.Settings.IsEnabled(syncEvent.Category, syncEvent.Subcategory, syncEvent.ItemSyncId, syncEvent.StateId))
            {
                _appliedEventIds.Add(syncEvent.EventId ?? string.Empty);
                if (syncEvent.Sequence > _lastAppliedSequence)
                {
                    _lastAppliedSequence = syncEvent.Sequence;
                    SaveCheckpoint();
                }
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_DROPPED", "event=" + syncEvent.EventId + "; reason=category-disabled-at-apply");
                return;
            }
            if (!_appliedEventIds.Add(syncEvent.EventId ?? string.Empty))
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_DROPPED", "event=" + syncEvent.EventId + "; reason=duplicate-event-id");
                return;
            }
            if (syncEvent.Sequence > 0 && syncEvent.Sequence <= _lastAppliedSequence)
            {
                ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_DROPPED", "event=" + syncEvent.EventId + "; reason=stale-sequence; sequence=" + syncEvent.Sequence + "; last=" + _lastAppliedSequence);
                return;
            }
            if (syncEvent.Category == SyncCategory.Items || syncEvent.Category == SyncCategory.Collectibles)
            {
                _itemChanger.ApplySnapshotItem(syncEvent);
            }
            else
            {
                var state = new WorldStateDto
                {
                    Category = syncEvent.Category,
                    Subcategory = syncEvent.Subcategory,
                    StateId = syncEvent.StateId,
                    Payload = syncEvent.Payload,
                    Operation = syncEvent.Operation,
                    EventId = syncEvent.EventId,
                    TeamId = syncEvent.SenderTeamId,
                    Sequence = syncEvent.Sequence,
                    SenderId = syncEvent.SenderId,
                    SenderName = syncEvent.SenderName
                };
                if (syncEvent.Category == SyncCategory.ItemChangerVisit) _itemChanger.ApplyVisitState(state);
                else WorldStates.Apply(state);
            }
            ItemSyncDiagnostics.Record("SYNC.CLIENT", "REMOTE_EVENT_APPLY_COMPLETE", "event=" + syncEvent.EventId + "; category=" + syncEvent.Category + "; sequence=" + syncEvent.Sequence);
            if (syncEvent.Sequence > _lastAppliedSequence)
            {
                _lastAppliedSequence = syncEvent.Sequence;
                SaveCheckpoint();
            }
        }

        private void AddRecentEvent(SyncEventDto syncEvent)
        {
            var sender = string.IsNullOrWhiteSpace(syncEvent.SenderName) ? "Player" : syncEvent.SenderName;
            var detail = syncEvent.Category == SyncCategory.Items || syncEvent.Category == SyncCategory.Collectibles
                ? (syncEvent.Payload ?? syncEvent.ItemSyncId ?? "Item")
                : FormatRecentEventDetail(syncEvent.StateId, syncEvent.Category);
            var category = syncEvent.Category.ToString();
            if (string.IsNullOrWhiteSpace(detail) || detail == category) detail = string.Empty;
            if (detail.Length > 160) detail = detail.Substring(0, 159) + "…";
            if (category == "WorldProgress") category = "World events";
            if (category == "ItemChangerVisit") category = "Item locations";
            _recentEvents.Insert(0, sender + " · " + category + (detail.Length > 0 ? " · " + detail : ""));
            if (_recentEvents.Count > 20) _recentEvents.RemoveRange(20, _recentEvents.Count - 20);
        }

        private static string FormatRecentEventDetail(string stateId, SyncCategory category)
        {
            if (string.IsNullOrWhiteSpace(stateId)) return category.ToString();
            if (!stateId.StartsWith("fsm/", StringComparison.Ordinal) &&
                !stateId.StartsWith("fsmstate/", StringComparison.Ordinal))
                return stateId;

            var segments = stateId.Split('/');
            if (segments.Length < 5) return category.ToString();

            try
            {
                var objectPath = Uri.UnescapeDataString(segments[2]);
                var objectSegments = objectPath.Split('/');
                var objectName = objectSegments.Length == 0 ? string.Empty : objectSegments[objectSegments.Length - 1];
                var fsmName = Uri.UnescapeDataString(segments[3]);
                var stateName = Uri.UnescapeDataString(segments[4]);
                var context = string.IsNullOrWhiteSpace(objectName) ? fsmName : objectName;
                if (!string.IsNullOrWhiteSpace(fsmName) &&
                    !string.Equals(context, fsmName, StringComparison.OrdinalIgnoreCase))
                    context += " / " + fsmName;
                if (!string.IsNullOrWhiteSpace(stateName)) context += ": " + stateName;
                return string.IsNullOrWhiteSpace(context) ? category.ToString() : context;
            }
            catch
            {
                return category.ToString();
            }
        }

        private string CheckpointKey()
        {
            return CheckpointKeyFor(CurrentRoom);
        }

        private RoomMemberDto FindLocalMember(RoomInfoDto room)
        {
            var member = room.Members.FirstOrDefault(candidate => candidate.IsSelf);
            if (member != null) return member;
            var username = Username;
            return room.Members.FirstOrDefault(candidate => string.Equals(candidate.Username, username, StringComparison.OrdinalIgnoreCase));
        }

        private string CheckpointKeyFor(RoomInfoDto room)
        {
            if (room == null || !room.IsInRoom || string.IsNullOrEmpty(room.RoomId) || string.IsNullOrEmpty(room.SessionId)) return string.Empty;
            var teamId = 0;
            if (room.Settings != null && room.Settings.Scope == RoomSyncScope.TeamWithinRoom)
            {
                var member = FindLocalMember(room);
                teamId = member == null ? CurrentTeamId : member.TeamId;
            }
            var profileId = ResolveRoomProfile(room);
            return "HKMP.ItemSync.Sequence." + room.RoomId + "." + room.SessionId + "." + teamId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." + profileId.ToString(System.Globalization.CultureInfo.InvariantCulture) + SessionRecoveryStore.InstanceSuffix;
        }

        private int _loadedProfileId = int.MinValue;

        private void LoadCheckpoint()
        {
            FlushPendingLocalPersistence(true);
            var key = CheckpointKey();
            if (key.Length == 0) return;
            long value;
            _lastAppliedSequence = long.TryParse(UnityEngine.PlayerPrefs.GetString(key, "0"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value)
                ? Math.Max(0, value)
                : 0;
            _loadedProfileId = ResolveRoomProfile(CurrentRoom);
            _outgoingEventsDirty = false;
            _outgoingEventStorageKey = key + PendingEventsSuffix;
            _outgoingEvents.Clear();
            try
            {
                var pending = JsonConvert.DeserializeObject<List<SyncEventDto>>(UnityEngine.PlayerPrefs.GetString(_outgoingEventStorageKey, string.Empty)) ?? new List<SyncEventDto>();
                foreach (var syncEvent in pending.Where(IsValidPendingEvent).Take(MaximumPendingEvents))
                {
                    if (!string.Equals(syncEvent.RoomId, CurrentRoom.RoomId, StringComparison.Ordinal) ||
                        !string.Equals(syncEvent.SessionId, CurrentRoom.SessionId, StringComparison.Ordinal)) continue;
                    _outgoingEvents[syncEvent.EventId] = CloneEvent(syncEvent);
                }
            }
            catch
            {
                _outgoingEvents.Clear();
            }
        }

        private void SaveOutgoingEvents()
        {
            if (string.IsNullOrEmpty(_outgoingEventStorageKey)) return;
            _outgoingEventsDirty = true;
            FlushPendingLocalPersistence(false);
        }

        private void FlushPendingLocalPersistence(bool force)
        {
            if (!_outgoingEventsDirty && !_checkpointDirty) return;
            var nowTicks = DateTime.UtcNow.Ticks;
            if (!force && nowTicks < _nextLocalStoreFlushUtcTicks) return;

            _nextLocalStoreFlushUtcTicks = nowTicks + TimeSpan.FromSeconds(1).Ticks;
            try
            {
                if (_outgoingEventsDirty && !string.IsNullOrEmpty(_outgoingEventStorageKey))
                    UnityEngine.PlayerPrefs.SetString(_outgoingEventStorageKey, JsonConvert.SerializeObject(_outgoingEvents.Values));
                UnityEngine.PlayerPrefs.Save();
                _outgoingEventsDirty = false;
                _checkpointDirty = false;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not save ItemSync checkpoint: " + exception.GetBaseException().Message);
            }
        }

        private bool RemoveOutgoingEvent(string eventId)
        {
            if (string.IsNullOrEmpty(eventId)) return false;
            return _outgoingEvents.Remove(eventId);
        }

        private void ResendPendingOutgoingEvents()
        {
            if (!_api.NetClient.IsConnected || CurrentRoom == null || !CurrentRoom.IsInRoom || CurrentRoom.Status != RoomStatus.Running) return;
            if (CurrentRoom.Settings.Scope == RoomSyncScope.TeamWithinRoom && CurrentTeamId == 0) return;
            if (_outgoingEvents.Count == 0 || _snapshotPending || !ReadyForRoomProgress()) return;
            var changed = false;
            foreach (var syncEvent in _outgoingEvents.Values.ToList())
            {
                if (!string.Equals(syncEvent.RoomId, CurrentRoom.RoomId, StringComparison.Ordinal) ||
                    !string.Equals(syncEvent.SessionId, CurrentRoom.SessionId, StringComparison.Ordinal) ||
                    !CurrentRoom.Settings.CanReport(syncEvent.Category, syncEvent.Subcategory, syncEvent.ItemSyncId, syncEvent.StateId))
                {
                    changed |= RemoveOutgoingEvent(syncEvent.EventId);
                    continue;
                }
                TrySendCollection(SyncServerPacketId.Event, new SyncEventPacket(CloneEvent(syncEvent)));
            }
            if (changed) SaveOutgoingEvents();
        }

        private static bool IsValidPendingEvent(SyncEventDto syncEvent)
        {
            return syncEvent != null && Guid.TryParseExact(syncEvent.EventId, "N", out _) &&
                   !string.IsNullOrWhiteSpace(syncEvent.RoomId) && !string.IsNullOrWhiteSpace(syncEvent.SessionId) &&
                   syncEvent.Payload != null && syncEvent.Payload.Length <= 1200 &&
                   !string.IsNullOrWhiteSpace(syncEvent.StateId) && syncEvent.StateId.Length <= 256 &&
                   (syncEvent.ItemSyncId == null || syncEvent.ItemSyncId.Length <= 256) &&
                   syncEvent.SchemaVersion == Identifier.ProtocolVersion &&
                   Enum.IsDefined(typeof(SyncCategory), syncEvent.Category) &&
                   Enum.IsDefined(typeof(SyncSubcategory), syncEvent.Subcategory) &&
                   Enum.IsDefined(typeof(SyncOperation), syncEvent.Operation);
        }

        private static SyncEventDto CloneEvent(SyncEventDto source)
        {
            return new SyncEventDto
            {
                EventId = source.EventId,
                RoomId = source.RoomId,
                SessionId = source.SessionId,
                SenderId = source.SenderId,
                SenderName = source.SenderName,
                SenderTeamId = source.SenderTeamId,
                Sequence = source.Sequence,
                SchemaVersion = source.SchemaVersion,
                Category = source.Category,
                Subcategory = source.Subcategory,
                Operation = source.Operation,
                StateId = source.StateId,
                ItemSyncId = source.ItemSyncId,
                Persistence = source.Persistence,
                Payload = source.Payload,
                CreatedUtcTicks = source.CreatedUtcTicks
            };
        }

        private static bool TrySelectGameManagerProfileId(int profileId)
        {
            if (profileId < 0 || profileId > Identifier.MaximumProfileIndex) return false;
            if (GetGameManagerProfileId() == profileId) return true;
            return TrySetGameManagerProfileId(profileId);
        }

        private static bool TrySetGameManagerProfileId(int profileId)
        {
            var manager = global::GameManager.instance;
            if (manager == null || profileId < 0 || profileId > Identifier.MaximumProfileIndex) return false;
            manager.profileID = profileId + 1;
            return manager.profileID == profileId + 1;
        }

        private static int GetCurrentProfileId()
        {
            var profile = GetGameManagerProfileId();
            if (profile >= 0 || SaveProfileService.IsAtTitleScreen) return profile;
            var player = PlayerDataReflection.GetInstance() as PlayerData;
            return player == null ? -1 : ProfileIndex(player.profileID);
        }

        private static int GetGameManagerProfileId()
        {
            var manager = global::GameManager.instance;
            return manager == null ? -1 : ProfileIndex(manager.profileID);
        }

        private static int ProfileIndex(int gameSlot) => gameSlot >= 1 && gameSlot <= Identifier.MaximumProfileIndex + 1 ? gameSlot - 1 : -1;

        private int ResolveRoomProfile(RoomInfoDto room)
        {
            if (room?.Settings == null || room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave)
                return GetCurrentProfileId();
            if (CurrentRoom?.RoomId == room.RoomId && _roomProfileId >= 0) return _roomProfileId;
            if (_recoverySnapshot != null && _recoverySnapshot.RoomId == room.RoomId &&
                _recoverySnapshot.ProfileId >= 0 && _recoverySnapshot.ProfileId <= Identifier.MaximumProfileIndex)
                return _recoverySnapshot.ProfileId;
            return GetCurrentProfileId();
        }

        private void OnItemChangerHooked()
        {
            var request = _pendingBaselineRequest;
            StateChanged?.Invoke();
            if (request == null || !ItemChangerReady || !ReadyForRoomProgress() || SaveProfileService.IsOnTitleScene ||
                CurrentRoom.Status != RoomStatus.Starting || request.SessionId != CurrentRoom.SessionId) return;
            _pendingBaselineRequest = null;
            _pendingBaselineDeadline = 0f;
            SendBaseline(request);
        }

        private void SaveCheckpoint()
        {
            var key = CheckpointKey();
            if (key.Length == 0) return;
            UnityEngine.PlayerPrefs.SetString(key, _lastAppliedSequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _checkpointDirty = true;
            FlushPendingLocalPersistence(false);
        }

        private void PersistRecoverySnapshot(bool force = false)
        {
            var room = CurrentRoom;
            if (room == null || string.IsNullOrWhiteSpace(room.RoomCode) || string.IsNullOrWhiteSpace(room.RoomId)) return;
            var nowTicks = DateTime.UtcNow.Ticks;
            if (!force && nowTicks < _nextRecoveryPersistUtcTicks) return;
            try
            {
                var profileId = ResolveRoomProfile(room);
                if (profileId < 0 || profileId > Identifier.MaximumProfileIndex) return;
                var saveSyncMode = room.Settings == null ? SaveSyncMode.PersonalSave : room.Settings.SaveSyncMode;
                var personalSaveFingerprint = string.Empty;
                if (saveSyncMode == SaveSyncMode.PersonalSave)
                {
                    if (_recoverySnapshot?.RoomId == room.RoomId && _recoverySnapshot.PersonalProfileId == profileId)
                        personalSaveFingerprint = _recoverySnapshot.PersonalSaveFingerprint ?? string.Empty;
                    if (!SaveFingerprintService.IsValidFingerprint(personalSaveFingerprint) &&
                        SaveProfileService.TryComputeActiveProfileFingerprint(profileId, out var activeFingerprint, out _))
                        personalSaveFingerprint = activeFingerprint;
                }
                var snapshot = new SessionRecoverySnapshot
                {
                    Version = 2,
                    RoomId = room.RoomId,
                    RoomCode = room.RoomCode,
                    SessionId = room.SessionId ?? string.Empty,
                    ProfileId = profileId,
                    PersonalProfileId = profileId,
                    PersonalSaveFingerprint = personalSaveFingerprint,
                    RoomPassword = _lastRoomPassword ?? string.Empty,
                    LastSequence = _lastAppliedSequence,
                    SaveSyncMode = saveSyncMode,
                    UpdatedUtcTicks = nowTicks
                };
                SessionRecoveryStore.Save(snapshot);
                _recoverySnapshot = snapshot;
                var wasAvailable = _hasSessionRecoverySnapshot;
                _hasSessionRecoverySnapshot = true;
                _nextRecoveryPersistUtcTicks = nowTicks + TimeSpan.FromSeconds(5).Ticks;
                if (!wasAvailable) StateChanged?.Invoke();
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not persist the ItemSync session recovery snapshot: " + exception.GetBaseException().Message);
            }
        }

        private void OnBaselineRequest(BaselineRequestDto request)
        {
            ItemSyncDiagnostics.Record("SNAPSHOT.CLIENT", "BASELINE_REQUEST_RECEIVED", request == null ? "<null>" : "room=" + request.RoomId + "; session=" + request.SessionId + "; policy=" + request.Policy);
            if (request == null || !_api.NetClient.IsConnected || CurrentRoom == null || !CurrentRoom.IsInRoom ||
                CurrentRoom.Status != RoomStatus.Starting ||
                !string.Equals(CurrentRoom.RoomId, request.RoomId, StringComparison.Ordinal) ||
                !string.Equals(CurrentRoom.SessionId, request.SessionId, StringComparison.Ordinal)) return;
            if (!ItemChangerReady || !ReadyForRoomProgress() || SaveProfileService.IsOnTitleScene)
            {
                _pendingBaselineRequest = new BaselineRequestDto
                {
                    RoomId = request.RoomId,
                    SessionId = request.SessionId,
                    Policy = request.Policy,
                };
                _pendingBaselineDeadline = Time.unscaledTime + 45f;
                LastResult = "Waiting for ItemChanger to load the save…";
                ItemSyncDiagnostics.Record("SNAPSHOT.CLIENT", "BASELINE_REQUEST_DEFERRED", "reason=save-profile-not-loaded; timeout=45s");
                return;
            }
            _pendingBaselineRequest = null;
            _pendingBaselineDeadline = 0f;
            SendBaseline(request);
        }

        private void SendBaseline(BaselineRequestDto request)
        {
            if (request == null || !_api.NetClient.IsConnected || CurrentRoom == null || !CurrentRoom.IsInRoom ||
                CurrentRoom.Status != RoomStatus.Starting ||
                !string.Equals(CurrentRoom.RoomId, request.RoomId, StringComparison.Ordinal) ||
                !string.Equals(CurrentRoom.SessionId, request.SessionId, StringComparison.Ordinal)) return;
            try
            {
                var snapshot = _itemChanger.CaptureBaseline(request.RoomId, request.SessionId);
                snapshot.WorldStates.AddRange(WorldStates.CaptureSnapshot());
                snapshot.SchemaVersion = Identifier.ProtocolVersion;
                var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(snapshot));
                if (bytes.Length > MaximumSnapshotBytes) throw new InvalidOperationException("Local baseline exceeds the transfer size limit.");
                var transfer = new SnapshotSend(bytes, request.RoomId, request.SessionId);
                if (!TrySend(SyncServerPacketId.BaselineHeader, new BaselineHeaderPacket
                {
                    TransferId = transfer.TransferId,
                    RoomId = request.RoomId,
                    SessionId = request.SessionId,
                    ChunkCount = transfer.ChunkCount,
                    ByteCount = bytes.Length
                })) throw new InvalidOperationException("The initial progress snapshot header could not be sent.");
                _baselineSend = transfer;
                _nextBaselineChunk = Time.unscaledTime + Identifier.TransferIntervalMilliseconds / 1000f;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Record("SNAPSHOT.CLIENT", "BASELINE_TRANSFER_FAILED", exception.ToString());
                FailBaselineRequest(request, "Local baseline could not be sent: " + exception.Message);
            }
        }

        private void FailBaselineRequest(BaselineRequestDto request, string message)
        {
            if (request == null) return;
            LastResult = message ?? "The initial progress snapshot could not be captured.";
            ItemSyncDiagnostics.Warn(LastResult);
            TrySend(SyncServerPacketId.BaselineFailure, new BaselineFailurePacket(new BaselineFailureDto
            {
                RoomId = request.RoomId,
                SessionId = request.SessionId,
                Message = LastResult
            }));
        }

        private bool TrySend<TPacket>(SyncServerPacketId packetId, TPacket packet) where TPacket : IPacketData
        {
            try
            {
                _sender.SendSingleData(packetId, packet);
                ItemSyncDiagnostics.Record("NETWORK.CLIENT", "PACKET_SENT", "kind=single; packet=" + packetId);
                return true;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Record("NETWORK.CLIENT", "PACKET_SEND_FAILED", "kind=single; packet=" + packetId + "; exception=" + exception);
                ItemSyncDiagnostics.Warn("Could not send ItemSync packet: " + exception.Message);
                return false;
            }
        }

        private bool TrySendCollection<TPacket>(SyncServerPacketId packetId, TPacket packet) where TPacket : IPacketData, new()
        {
            try
            {
                _sender.SendCollectionData(packetId, packet);
                ItemSyncDiagnostics.Record("NETWORK.CLIENT", "PACKET_SENT", "kind=collection; packet=" + packetId);
                return true;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Record("NETWORK.CLIENT", "PACKET_SEND_FAILED", "kind=collection; packet=" + packetId + "; exception=" + exception);
                ItemSyncDiagnostics.Warn("Could not send ItemSync transfer chunk: " + exception.Message);
                return false;
            }
        }

        private static List<string> Split(string value, int chunkLength)
        {
            var chunks = new List<string>();
            for (var offset = 0; offset < value.Length; offset += chunkLength)
                chunks.Add(value.Substring(offset, Math.Min(chunkLength, value.Length - offset)));
            return chunks;
        }

        private void OnSaveTransferRequest(SaveTransferRequestDto request)
        {
            if (request == null || CurrentRoom == null || !CurrentRoom.IsInRoom ||
                !string.Equals(request.RoomId, CurrentRoom.RoomId, StringComparison.Ordinal) ||
                !string.Equals(request.SessionId ?? string.Empty, CurrentRoom.SessionId ?? string.Empty, StringComparison.Ordinal) ||
                !Enum.IsDefined(typeof(SaveTransferPurpose), request.Purpose)) return;
            if (request.Purpose == SaveTransferPurpose.MemberSession)
            {
                SendMemberSaveArchive(true);
                return;
            }
            if (!CurrentRoom.CanManage) return;
            var profileId = GetGameManagerProfileId();
            if (!SaveProfileService.TryCaptureActiveArchive(profileId, out var archive, out var captureMessage))
            {
                LastResult = captureMessage;
                ItemSyncDiagnostics.Warn(captureMessage);
                StateChanged?.Invoke();
                return;
            }
            BeginHostSaveArchiveUpload(request.RoomId, request.SessionId, archive, false);
        }

        private bool SendMemberSaveArchive(bool force, bool captureForResume = false)
        {
            if (!_api.NetClient.IsConnected || CurrentRoom == null || !CurrentRoom.IsInRoom || CurrentRoom.Settings == null ||
                HasPendingSaveImport || _sharedSaveLoad != null || _sharedSaveRetryNeeded && !_sharedSaveLoaded ||
                _personalSaveRestoredWhileInRoom) return false;
            if (!force && _memberTransferId != null) return false;
            if (CurrentRoom.Settings.SaveSyncMode == SaveSyncMode.PersonalSave) return false;
            var profileId = SessionSaveSlotService.GetActiveRoomProfileId(CurrentRoom.RoomId);
            if (_saveArchiveTransfer != null || profileId < 0)
            {
                if (force)
                {
                    LastResult = "Your room save must finish loading before it can be checkpointed.";
                    StateChanged?.Invoke();
                }
                return false;
            }
            if (!SaveProfileService.TryCaptureActiveArchive(profileId, out var archive, out var captureMessage))
            {
                if (force)
                {
                    LastResult = captureMessage;
                    StateChanged?.Invoke();
                }
                return false;
            }
            var archiveHash = ComputeArchiveSha256(archive);
            if (captureForResume)
            {
                _titleCheckpoint = new TitleCheckpoint
                {
                    RoomId = CurrentRoom.RoomId,
                    SessionId = CurrentRoom.SessionId,
                    ProfileId = profileId,
                    Archive = archive
                };
            }
            if (!force && string.Equals(archiveHash, _lastUploadedSaveArchiveHash, StringComparison.OrdinalIgnoreCase)) return false;
            if (_memberTransferId != null)
            {
                _repeatMemberUpload = !string.Equals(archiveHash, _pendingSaveArchiveHash, StringComparison.OrdinalIgnoreCase);
                return true;
            }
            return SendMemberArchiveChunks(CurrentRoom.RoomId, CurrentRoom.SessionId, archive, force, archiveHash);
        }

        private static void RequestRoomPersonalRestore(string roomId)
        {
            var profileId = SessionSaveSlotService.GetActiveRoomProfileId(roomId);
            if (profileId >= 0) SaveProfileService.RequestPersonalRestore(roomId, profileId);
        }

        private bool BeginHostSaveArchiveUpload(string roomId, string sessionId, byte[] archive, bool installAfterPublish)
        {
            if (archive == null || archive.Length == 0 || archive.Length > Identifier.MaximumSaveArchiveBytes ||
                _pendingHostSaveUpload != null)
                return false;

            if (!SaveProfileService.TryComputeArchiveFingerprint(archive, out var fingerprint, out var fingerprintMessage))
            {
                LastResult = fingerprintMessage;
                return false;
            }

            var encoded = Convert.ToBase64String(archive);
            var chunks = Split(encoded, Identifier.SaveTransferChunkLength);
            if (chunks.Count < 1 || chunks.Count > Identifier.MaximumSaveTransferChunks ||
                !Identifier.IsValidSaveTransferChunkCount(archive.Length, chunks.Count)) return false;

            var upload = new PendingHostSaveUpload
            {
                TransferId = Guid.NewGuid().ToString("N"),
                RoomId = roomId ?? string.Empty,
                SessionId = sessionId ?? string.Empty,
                ByteCount = archive.Length,
                SaveFingerprint = fingerprint,
                ArchiveSha256 = ComputeArchiveSha256(archive),
                Chunks = chunks,
                StartedAt = Time.unscaledTime,
                AwaitingHeaderAcknowledgement = true,
                AwaitingPublicationAcknowledgement = false
            };

            _pendingHostSaveUpload = upload;
            _pendingHostSaveArchive = installAfterPublish ? (byte[])archive.Clone() : null;
            if (SendHostSaveArchiveHeader(upload)) return true;

            _pendingHostSaveUpload = null;
            _pendingHostSaveArchive = null;
            return false;
        }

        private bool SendHostSaveArchiveHeader(PendingHostSaveUpload upload)
        {
            if (upload == null) return false;
            RemoveQueuedSaveTransferChunks(upload.TransferId);
            upload.SentChunkCount = 0;
            upload.AwaitingHeaderAcknowledgement = true;
            upload.AwaitingPublicationAcknowledgement = false;
            upload.StartedAt = Time.unscaledTime;
            var sent = TrySend(SyncServerPacketId.SaveTransferHeader, new SaveTransferHeaderPacket
            {
                TransferId = upload.TransferId,
                RoomId = upload.RoomId,
                SessionId = upload.SessionId,
                Purpose = (int)SaveTransferPurpose.HostReference,
                ChunkCount = upload.Chunks.Count,
                ByteCount = upload.ByteCount,
                SaveFingerprint = upload.SaveFingerprint,
                ArchiveSha256 = upload.ArchiveSha256
            });
            if (sent)
            {
                ItemSyncDiagnostics.Record("SAVE.CLIENT", "HOST_SAVE_HEADER_SENT",
                    "transfer=" + upload.TransferId + "; chunks=" + upload.Chunks.Count + "; attempt=" + (upload.RetryCount + 1));
                return true;
            }

            upload.AwaitingHeaderAcknowledgement = false;
            return false;
        }

        private void HandleHostSaveUploadReady(string transferId)
        {
            var upload = _pendingHostSaveUpload;
            if (upload == null || !upload.AwaitingHeaderAcknowledgement ||
                !string.Equals(upload.TransferId, transferId, StringComparison.Ordinal))
            {
                ItemSyncDiagnostics.Record("SAVE.CLIENT", "HOST_SAVE_HEADER_ACK_IGNORED",
                    "transfer=" + (transferId ?? string.Empty) + "; pending=" + (upload == null ? string.Empty : upload.TransferId));
                return;
            }

            upload.AwaitingHeaderAcknowledgement = false;
            upload.AwaitingPublicationAcknowledgement = true;
            upload.RetryCount = 0;
            upload.StartedAt = Time.unscaledTime;
            ItemSyncDiagnostics.Record("SAVE.CLIENT", "HOST_SAVE_HEADER_ACKNOWLEDGED",
                "transfer=" + upload.TransferId + "; chunks=" + upload.Chunks.Count);

            QueueSaveTransferChunks(upload.TransferId, upload.Chunks, true);
            LastResult = "Uploading shared save…";
            StateChanged?.Invoke();
        }

        private bool SendMemberArchiveChunks(string roomId, string sessionId, byte[] archive, bool reportStatus, string archiveHash)
        {
            if (archive == null || archive.Length == 0 || archive.Length > Identifier.MaximumSaveArchiveBytes) return false;
            if (!SaveProfileService.TryComputeArchiveFingerprint(archive, out var fingerprint, out var fingerprintMessage))
            {
                LastResult = fingerprintMessage;
                if (reportStatus) StateChanged?.Invoke();
                return false;
            }
            var encoded = Convert.ToBase64String(archive);
            var chunks = Split(encoded, Identifier.SaveTransferChunkLength);
            if (chunks.Count < 1 || chunks.Count > Identifier.MaximumSaveTransferChunks ||
                !Identifier.IsValidSaveTransferChunkCount(archive.Length, chunks.Count)) return false;
            var transferId = Guid.NewGuid().ToString("N");
            var headerSent = TrySend(SyncServerPacketId.SaveTransferHeader, new SaveTransferHeaderPacket
            {
                TransferId = transferId,
                RoomId = roomId ?? string.Empty,
                SessionId = sessionId ?? string.Empty,
                Purpose = (int)SaveTransferPurpose.MemberSession,
                ChunkCount = chunks.Count,
                ByteCount = archive.Length,
                SaveFingerprint = fingerprint,
                ArchiveSha256 = archiveHash
            });
            if (!headerSent) return false;
            _memberTransferId = transferId;
            _pendingSaveArchiveHash = archiveHash;
            _memberUploadDeadline = Time.unscaledTime + 20f;
            QueueSaveTransferChunks(transferId, chunks, false);
            ItemSyncDiagnostics.Record("SAVE.CLIENT", "SAVE_ARCHIVE_UPLOAD_QUEUED",
                "transfer=" + transferId + "; purpose=MemberSession; chunks=" + chunks.Count + "; bytes=" + archive.Length);
            if (reportStatus)
            {
                LastResult = "Saving room progress…";
                StateChanged?.Invoke();
            }
            return true;
        }

        private void ResetMemberUpload()
        {
            _titleCheckpoint = null;
            _resumingLocalCheckpoint = false;
            RemoveQueuedSaveTransferChunks(_memberTransferId);
            _memberTransferId = null;
            _pendingSaveArchiveHash = string.Empty;
            _repeatMemberUpload = false;
            _memberUploadDeadline = 0f;
            _leaveAfterSaveUpload = false;
            _restorePersonalAfterCheckpointAck = false;
            _resumeAfterCheckpoint = false;
        }

        private void CheckTransferTimeouts()
        {
            if (_hostLookupDeadline > Time.unscaledTime && !_waitingForHostArchive && IsConnected &&
                Time.unscaledTime >= _nextHostLookup)
            {
                _nextHostLookup = Time.unscaledTime + 1f;
                RequestRoomDirectory();
            }
            if (_hostLookupDeadline > 0f && Time.unscaledTime >= _hostLookupDeadline)
            {
                CancelHostLookup();
                LastResult = "The host did not reply. Choose a room in ItemSync to reconnect.";
                StateChanged?.Invoke();
            }
            if (_recoveryRetryAt > 0f && Time.unscaledTime >= _recoveryRetryAt)
            {
                _recoveryRetryAt = 0f;
                SendRefresh(_pendingRecoveryRoomCode);
                if (_roomEntryDeadline <= 0f) ClearPendingRecoveryTarget();
            }
            if (_roomEntryDeadline > 0f && Time.unscaledTime >= _roomEntryDeadline)
            {
                _roomEntryDeadline = 0f;
                ClearPendingRecoveryTarget();
                if (_directoryAfterRefresh) RequestRoomDirectory();
                LastResult = _itemSyncServerResponded
                    ? "The ItemSync server did not confirm room entry. Check the room list and try again."
                    : "HKMP is connected, but the ItemSync server add-on has not responded. Check that the add-on is loaded on the server.";
                StateChanged?.Invoke();
            }
            if (_saveArchiveTransfer != null && Time.unscaledTime - _saveArchiveTransfer.StartedAt >= 15f)
            {
                var transfer = _saveArchiveTransfer;
                _saveArchiveTransfer = null;
                ItemSyncDiagnostics.Warn("Shared save transfer expired; transfer=" + transfer.TransferId + "; chunks=" + transfer.Chunks.Count + "/" + transfer.ChunkCount);
                FailSharedSaveLoad(transfer.CompletedArchive == null
                    ? "The shared save transfer stopped responding."
                    : "The shared save arrived, but the server did not confirm its room and session.");
            }
            if (_memberUploadDeadline > 0f && Time.unscaledTime >= _memberUploadDeadline)
            {
                var waitingToLeave = _leaveAfterSaveUpload || _restorePersonalAfterCheckpointAck;
                ResetMemberUpload();
                _nextSaveArchiveUploadTime = Time.unscaledTime + 2f;
                if (waitingToLeave)
                {
                    LastResult = "Save confirmation timed out. Check the connection before leaving.";
                    StateChanged?.Invoke();
                }
            }
        }

        private void PumpBaseline()
        {
            var transfer = _baselineSend;
            if (transfer == null || Time.unscaledTime < _nextBaselineChunk) return;
            if (CurrentRoom?.Status != RoomStatus.Starting || CurrentRoom.SessionId != transfer.SessionId ||
                CurrentRoom.RoomId != transfer.RoomId)
            {
                _baselineSend = null;
                return;
            }
            _nextBaselineChunk = Time.unscaledTime + Identifier.TransferIntervalMilliseconds / 1000f;
            if (!TrySendCollection(SyncServerPacketId.BaselineChunk, new BaselineChunkPacket
            {
                TransferId = transfer.TransferId,
                Index = transfer.Index,
                Data = transfer.CurrentChunk()
            }))
            {
                _baselineSend = null;
                FailBaselineRequest(new BaselineRequestDto { RoomId = transfer.RoomId, SessionId = transfer.SessionId },
                    "Could not send initial progress.");
            }
            else if (!transfer.Advance()) _baselineSend = null;
        }

        internal void TickSaveTransfers()
        {
            if (_disposed || _lastTransferFrame == Time.frameCount) return;
            _lastTransferFrame = Time.frameCount;
            TickPendingSaveTransitions();
            if (!_api.NetClient.IsConnected) return;
            ObserveRoomTeam();
            CheckTransferTimeouts();
            PumpBaseline();
            ProcessHostSaveUploadTimeout();
            if (_pendingSaveTransferChunks.Count == 0 || Time.unscaledTime < _nextSaveTransferChunkSendTime) return;

            _nextSaveTransferChunkSendTime = Time.unscaledTime + Identifier.TransferIntervalMilliseconds / 1000f;
            var queued = _pendingSaveTransferChunks.Dequeue();
            if (!TrySendCollection(SyncServerPacketId.SaveTransferChunk, queued.Packet))
            {
                queued.FailedAttempts++;
                if (queued.FailedAttempts < 4)
                {
                    _pendingSaveTransferChunks.Enqueue(queued);
                    ItemSyncDiagnostics.Record("SAVE.CLIENT", "SAVE_ARCHIVE_CHUNK_RETRY_QUEUED",
                        "transfer=" + queued.TransferId + "; index=" + queued.Packet.Index + "; attempt=" + queued.FailedAttempts);
                    return;
                }

                RemoveQueuedSaveTransferChunks(queued.TransferId);
                if (queued.IsHostUpload && _pendingHostSaveUpload != null &&
                    string.Equals(_pendingHostSaveUpload.TransferId, queued.TransferId, StringComparison.Ordinal))
                {
                    _pendingHostSaveUpload = null;
                    _pendingHostSaveArchive = null;
                }
                else
                {
                    ResetMemberUpload();
                    _nextSaveArchiveUploadTime = Time.unscaledTime + 2f;
                }
                LastResult = "Save upload stopped after four failed attempts.";
                ItemSyncDiagnostics.Warn(LastResult + " transfer=" + queued.TransferId + "; chunk=" + queued.Packet.Index);
                StateChanged?.Invoke();
                return;
            }

            if (queued.IsHostUpload && _pendingHostSaveUpload != null &&
                string.Equals(_pendingHostSaveUpload.TransferId, queued.TransferId, StringComparison.Ordinal))
            {
                var upload = _pendingHostSaveUpload;
                upload.SentChunkCount++;
                upload.StartedAt = Time.unscaledTime;
                if (upload.SentChunkCount == upload.Chunks.Count || upload.SentChunkCount % 32 == 0)
                {
                    ItemSyncDiagnostics.Record("SAVE.CLIENT", upload.SentChunkCount == upload.Chunks.Count
                            ? "HOST_SAVE_CHUNKS_SENT" : "HOST_SAVE_CHUNK_PROGRESS",
                        "transfer=" + upload.TransferId + "; sent=" + upload.SentChunkCount + "; total=" + upload.Chunks.Count +
                        "; bytes=" + upload.ByteCount);
                }
                if (upload.SentChunkCount == upload.Chunks.Count)
                {
                    LastResult = "Waiting for the server to verify the save…";
                    StateChanged?.Invoke();
                }
            }
            else if (queued.TransferId == _memberTransferId)
            {
                _memberUploadDeadline = Time.unscaledTime + 20f;
                if (_pendingSaveTransferChunks.Count != 0) return;
                ItemSyncDiagnostics.Record("SAVE.CLIENT", "SAVE_ARCHIVE_CHUNKS_SENT",
                    "transfer=" + queued.TransferId + "; lastChunk=" + queued.Packet.Index);
            }
        }

        private void QueueSaveTransferChunks(string transferId, IList<string> chunks, bool isHostUpload)
        {
            RemoveQueuedSaveTransferChunks(transferId);
            for (var index = 0; index < chunks.Count; index++)
            {
                _pendingSaveTransferChunks.Enqueue(new QueuedSaveTransferChunk
                {
                    TransferId = transferId,
                    Packet = new SaveTransferChunkPacket
                    {
                        TransferId = transferId,
                        Index = index,
                        Data = chunks[index]
                    },
                    IsHostUpload = isHostUpload
                });
            }
        }

        private void RemoveQueuedSaveTransferChunks(string transferId)
        {
            if (string.IsNullOrEmpty(transferId) || _pendingSaveTransferChunks.Count == 0) return;
            var retained = _pendingSaveTransferChunks
                .Where(value => !string.Equals(value.TransferId, transferId, StringComparison.Ordinal))
                .ToList();
            _pendingSaveTransferChunks.Clear();
            foreach (var value in retained) _pendingSaveTransferChunks.Enqueue(value);
        }

        private bool HasQueuedSaveTransferChunks(string transferId)
        {
            return !string.IsNullOrEmpty(transferId) &&
                _pendingSaveTransferChunks.Any(value => string.Equals(value.TransferId, transferId, StringComparison.Ordinal));
        }

        private void ProcessHostSaveUploadTimeout()
        {
            if (_pendingHostSaveUpload != null &&
                !(_pendingHostSaveUpload.AwaitingPublicationAcknowledgement &&
                  HasQueuedSaveTransferChunks(_pendingHostSaveUpload.TransferId)) &&
                Time.unscaledTime - _pendingHostSaveUpload.StartedAt >= 8f)
            {
                var upload = _pendingHostSaveUpload;
                if (upload.AwaitingHeaderAcknowledgement)
                {
                    if (upload.RetryCount < 3)
                    {
                        upload.RetryCount++;
                        LastResult = "Retrying save upload (" +
                            upload.RetryCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/3)…";
                        ItemSyncDiagnostics.Warn("Retrying host save upload header; attempt=" +
                            (upload.RetryCount + 1) + "; transfer=" + upload.TransferId);
                        if (!SendHostSaveArchiveHeader(upload))
                        {
                            upload.AwaitingHeaderAcknowledgement = true;
                            upload.StartedAt = Time.unscaledTime;
                        }
                    }
                    else
                    {
                        RemoveQueuedSaveTransferChunks(upload.TransferId);
                        ItemSyncDiagnostics.Record("SAVE.CLIENT", "HOST_SAVE_HEADER_ACK_TIMEOUT",
                            "transfer=" + upload.TransferId + "; attempts=4; clientVersion=" + Identifier.Version);
                        ItemSyncDiagnostics.Warn("Host save header was not acknowledged after four attempts; transfer=" +
                            upload.TransferId + "; clientVersion=" + Identifier.Version);
                        _pendingHostSaveArchive = null;
                        _pendingHostSaveUpload = null;
                        LastResult = "The server did not respond to the save upload. Check your connection.";
                    }
                }
                else if (upload.AwaitingPublicationAcknowledgement)
                {
                    if (upload.PublicationRetryCount < 3)
                    {
                        upload.PublicationRetryCount++;
                        LastResult = "Retrying save publication (" +
                            upload.PublicationRetryCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/3)…";
                        ItemSyncDiagnostics.Warn("Retrying host save archive after header acknowledgement; attempt=" +
                            (upload.PublicationRetryCount + 1) + "; transfer=" + upload.TransferId);
                        if (!SendHostSaveArchiveHeader(upload))
                        {
                            upload.AwaitingHeaderAcknowledgement = true;
                            upload.StartedAt = Time.unscaledTime;
                        }
                    }
                    else
                    {
                        RemoveQueuedSaveTransferChunks(upload.TransferId);
                        ItemSyncDiagnostics.Record("SAVE.CLIENT", "HOST_SAVE_PUBLICATION_ACK_TIMEOUT",
                            "transfer=" + upload.TransferId + "; attempts=4; clientVersion=" + Identifier.Version);
                        ItemSyncDiagnostics.Warn("Host save header was acknowledged but publication was not confirmed after four archive attempts; transfer=" +
                            upload.TransferId);
                        _pendingHostSaveArchive = null;
                        _pendingHostSaveUpload = null;
                        LastResult = "The server did not confirm the save after four attempts.";
                    }
                }
                else
                {
                    RemoveQueuedSaveTransferChunks(upload.TransferId);
                    ItemSyncDiagnostics.Warn("Host save upload entered an invalid acknowledgement state; transfer=" + upload.TransferId);
                    _pendingHostSaveArchive = null;
                    _pendingHostSaveUpload = null;
                    LastResult = "Upload interrupted. Share the save again.";
                }
                StateChanged?.Invoke();
            }
        }

        private void TickPendingSaveTransitions()
        {
            var load = _sharedSaveLoad;
            if (load != null)
            {
                if (SessionSaveSlotService.IsRoomSaveLoaded(load.RoomId, load.ProfileId))
                {
                    _sharedSaveLoad = null;
                    _sharedSaveLoaded = true;
                    _resumingLocalCheckpoint = false;
                    if (CurrentRoom?.RoomId == load.RoomId && CurrentRoom.Status == RoomStatus.Running)
                    {
                        _snapshotPending = true;
                        _nextSnapshotRequestTime = 0f;
                        _nextProfileAttempt = 0f;
                    }
                    StateChanged?.Invoke();
                }
                else if (Time.unscaledTime >= load.Deadline)
                {
                    FailSharedSaveLoad("Hollow Knight did not confirm loading the shared save.");
                }
                return;
            }

            if (!SaveProfileService.IsOnTitleScene)
            {
                if (HasPendingSaveImport && !_returningForImport && global::GameManager.instance != null &&
                    global::GameManager.instance.IsGameplayScene() && HeroController.instance != null)
                    RequestTitleScreenForSaveImport("Saving progress before loading the shared save…");
                _waitingForTitleSceneReady = false;
                _nextPendingSaveTransitionAttemptTime = 0f;
                _pendingSaveTransitionRetryDelay = 0.5f;
                return;
            }

            var hasPendingRestore = SaveProfileService.HasPendingPersonalRestoreRequest;
            if (!SaveProfileService.IsAtTitleScreen)
            {
                if ((HasPendingSaveImport || hasPendingRestore) && Time.unscaledTime >= _nextPendingSaveTransitionAttemptTime)
                {
                    _waitingForTitleSceneReady = true;
                    _nextPendingSaveTransitionAttemptTime = Time.unscaledTime + 2f;
                    ItemSyncDiagnostics.Record("SAVE.CLIENT", "TITLE_SCENE_WAITING_FOR_READY",
                        "heroControllerPresent=" + (HeroController.instance != null) +
                        "; gameManagerPresent=" + (global::GameManager.instance != null) +
                        "; pendingImport=" + HasPendingSaveImport + "; pendingPersonalRestore=" + hasPendingRestore);
                }
                return;
            }

            if (_waitingForTitleSceneReady)
            {
                _waitingForTitleSceneReady = false;
                ItemSyncDiagnostics.Record("SAVE.CLIENT", "TITLE_SCENE_READY_FOR_SAVE_OPERATION",
                    "pendingImport=" + HasPendingSaveImport + "; pendingPersonalRestore=" + hasPendingRestore);
            }

            var hasGlobalSaveImport = HasPendingSaveImport &&
                string.Equals(_activeSaveRoomId, SaveProfileService.GlobalHostSaveRoomId, StringComparison.Ordinal);
            var currentRoom = CurrentRoom;
            var hasMatchingRoomSaveImport = HasPendingSaveImport && !hasGlobalSaveImport &&
                currentRoom != null && currentRoom.IsInRoom && currentRoom.Settings != null &&
                string.Equals(_activeSaveRoomId, currentRoom.RoomId, StringComparison.Ordinal) &&
                string.Equals(_pendingSaveImportSessionId, currentRoom.SessionId ?? string.Empty, StringComparison.Ordinal);
            var canRestorePersonalSave = !HasPendingSaveImport && hasPendingRestore &&
                !_deferPersonalRestoreUntilNextTitleEntry && (currentRoom == null || !currentRoom.IsInRoom);

            if (!hasGlobalSaveImport && !hasMatchingRoomSaveImport && !canRestorePersonalSave) return;
            if (_applyingPendingSaveTransition || Time.unscaledTime < _nextPendingSaveTransitionAttemptTime) return;

            _applyingPendingSaveTransition = true;
            _nextPendingSaveTransitionAttemptTime = Time.unscaledTime + _pendingSaveTransitionRetryDelay;
            _pendingSaveTransitionRetryDelay = Mathf.Min(_pendingSaveTransitionRetryDelay * 2f, 5f);
            try
            {
                if (hasGlobalSaveImport)
                    ApplyPendingGlobalHostSave();
                else if (hasMatchingRoomSaveImport)
                    ApplyPendingSharedSave();
                else if (canRestorePersonalSave)
                    RestorePersonalProfileAtTitle();
            }
            finally
            {
                _applyingPendingSaveTransition = false;
            }

            if (!HasPendingSaveImport && !SaveProfileService.HasPendingPersonalRestoreRequest)
            {
                _nextPendingSaveTransitionAttemptTime = 0f;
                _pendingSaveTransitionRetryDelay = 0.5f;
            }
        }

        private bool ApplyPendingGlobalHostSave()
        {
            if (!HasPendingSaveImport || !string.Equals(_activeSaveRoomId, SaveProfileService.GlobalHostSaveRoomId, StringComparison.Ordinal))
                return false;

            if (!SaveProfileService.IsAtTitleScreen)
            {
                return RequestTitleScreenForSaveImport(
                    "Returning to the title screen to load the shared save…");
            }

            var profileId = GetCurrentProfileId();
            if (profileId < 0) profileId = 0;
            ItemSyncDiagnostics.Record("SAVE.CLIENT", "GLOBAL_HOST_SAVE_APPLY_ATTEMPT",
                "scene=" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "; profile=" + profileId +
                "; gameManagerPresent=" + (global::GameManager.instance != null) +
                "; heroControllerPresent=" + (HeroController.instance != null));
            if (!TrySelectGameManagerProfileId(profileId))
            {
                FailSharedSaveLoad("Hollow Knight could not select save slot " + (profileId + 1) + ".");
                return false;
            }
            if (!SaveProfileService.TryInstallRoomCheckpoint(SaveProfileService.GlobalHostSaveRoomId, profileId, _pendingImportArchive, out var installMessage))
            {
                FailSharedSaveLoad(installMessage);
                return false;
            }

            return StartSharedProfile(SaveProfileService.GlobalHostSaveRoomId, profileId);
        }

        private bool RequestTitleScreenForSaveImport(string statusMessage)
        {
            if (SaveProfileService.IsAtTitleScreen) return true;
            if (SaveProfileService.IsOnTitleScene)
            {
                if (!_waitingForTitleSceneReady)
                {
                    _waitingForTitleSceneReady = true;
                    ItemSyncDiagnostics.Record("SAVE.CLIENT", "TITLE_SCENE_WAITING_FOR_READY",
                        "heroControllerPresent=" + (HeroController.instance != null) + "; reason=sceneAlreadyLoaded");
                }
                LastResult = statusMessage;
                StateChanged?.Invoke();
                return true;
            }

            var manager = global::GameManager.instance;
            if (_returningForImport || manager == null || !manager.IsGameplayScene() || HeroController.instance == null)
                return true;

            try
            {
                _returningForImport = true;
                LastResult = statusMessage;
                RoundsCharmCompatibility.RestoreBeforePersonalSave();
                manager.StartCoroutine(manager.ReturnToMainMenu(GameManager.ReturnToMainMenuSaveModes.SaveAndCancelOnFail,
                    saved =>
                    {
                        if (!saved && !_disposed) CancelSaveTransition("Could not save your progress. The shared save was not loaded.");
                    }));
                StateChanged?.Invoke();
                return _returningForImport;
            }
            catch (Exception exception)
            {
                CancelSaveTransition("Could not return to the title screen: " + exception.GetBaseException().Message);
                return false;
            }
        }

        private void CancelSaveTransition(string message)
        {
            _returningForImport = false;
            _pendingImportArchive = null;
            _incomingSaveProfileId = -1;
            _pendingSaveImportSessionId = string.Empty;
            LastResult = message;
            StateChanged?.Invoke();
        }

        private void OnSaveTransferHeader(SaveTransferHeaderPacket header)
        {
            if (header == null || !Guid.TryParseExact(header.TransferId, "N", out _) ||
                !Guid.TryParseExact(header.RoomId, "N", out _) ||
                header.Purpose < (int)SaveTransferPurpose.HostReference || header.Purpose > (int)SaveTransferPurpose.MemberSession ||
                header.ByteCount < 1 || header.ByteCount > Identifier.MaximumSaveArchiveBytes ||
                header.ChunkCount > Identifier.MaximumSaveTransferChunks ||
                !Identifier.IsValidSaveTransferChunkCount(header.ByteCount, header.ChunkCount) ||
                !SaveFingerprintService.IsValidFingerprint(header.SaveFingerprint) ||
                !SaveFingerprintService.IsValidFingerprint(header.ArchiveSha256)) return;

            var currentRoom = CurrentRoom;
            if (header.RoomId == SaveProfileService.GlobalHostSaveRoomId)
            {
                if (!_waitingForHostArchive || currentRoom?.IsInRoom == true ||
                    header.Purpose != (int)SaveTransferPurpose.HostReference || !string.IsNullOrEmpty(header.SessionId)) return;
                CancelHostLookup();
            }
            else if (currentRoom != null && currentRoom.IsInRoom)
            {
                if (!string.Equals(header.RoomId, currentRoom.RoomId, StringComparison.Ordinal) ||
                    !string.Equals(header.SessionId ?? string.Empty, currentRoom.SessionId ?? string.Empty, StringComparison.Ordinal))
                    return;
            }
            else if (_roomEntryDeadline <= 0f && (_recoverySnapshot == null ||
                !string.Equals(header.RoomId, _recoverySnapshot.RoomId, StringComparison.Ordinal) ||
                !string.Equals(header.SessionId ?? string.Empty, _recoverySnapshot.SessionId ?? string.Empty, StringComparison.Ordinal)))
            {
                return;
            }
            if (_saveArchiveTransfer?.TransferId == header.TransferId) return;
            if (_sharedSaveLoaded && !_sharedSaveRetryNeeded && !HasPendingSaveImport && _saveArchiveTransfer == null &&
                currentRoom?.IsInRoom == true && string.Equals(_importFingerprint, header.SaveFingerprint, StringComparison.OrdinalIgnoreCase) &&
                SessionSaveSlotService.IsRoomSaveLoaded(header.RoomId, GetGameManagerProfileId()))
                return;
            if (_resumingLocalCheckpoint && header.Purpose == (int)SaveTransferPurpose.MemberSession &&
                currentRoom?.IsInRoom == true && !_sharedSaveRetryNeeded) return;
            if (_sharedSaveLoad != null && _sharedSaveLoad.RoomId == header.RoomId) return;
            _titleCheckpoint = null;
            _resumingLocalCheckpoint = false;
            LastResult = "Receiving the shared save…";

            _saveArchiveTransfer = new SaveArchiveTransfer
            {
                TransferId = header.TransferId,
                RoomId = header.RoomId,
                SessionId = header.SessionId ?? string.Empty,
                Purpose = header.Purpose,
                ChunkCount = header.ChunkCount,
                ByteCount = header.ByteCount,
                SaveFingerprint = header.SaveFingerprint ?? string.Empty,
                ArchiveSha256 = header.ArchiveSha256,
                StartedAt = Time.unscaledTime
            };
            StateChanged?.Invoke();
        }

        private void OnSaveTransferChunk(SaveTransferChunkPacket chunk)
        {
            var transfer = _saveArchiveTransfer;
            if (transfer == null || transfer.CompletedArchive != null || chunk == null || !string.Equals(transfer.TransferId, chunk.TransferId, StringComparison.Ordinal) ||
                chunk.Index < 0 || chunk.Index >= transfer.ChunkCount || chunk.Data == null || chunk.Data.Length > Identifier.SnapshotChunkLength) return;
            if (transfer.Chunks.TryGetValue(chunk.Index, out var oldChunk))
            {
                if (!string.Equals(oldChunk, chunk.Data, StringComparison.Ordinal))
                    FailSharedSaveLoad("The server sent conflicting chunks for the shared save.");
                return;
            }
            var expectedLength = ((transfer.ByteCount + 2) / 3) * 4;
            if (transfer.EncodedLength + chunk.Data.Length > expectedLength)
            {
                FailSharedSaveLoad("The shared save exceeded its declared transfer length.");
                return;
            }
            transfer.Chunks.Add(chunk.Index, chunk.Data);
            transfer.EncodedLength += chunk.Data.Length;
            transfer.StartedAt = Time.unscaledTime;
            if (transfer.Chunks.Count != transfer.ChunkCount)
            {
                var progress = transfer.EncodedLength * 10 / expectedLength * 10;
                if (progress > transfer.ReportedProgress && progress < 100)
                {
                    transfer.ReportedProgress = progress;
                    LastResult = "Receiving the shared save… " + progress + "%";
                    StateChanged?.Invoke();
                }
                return;
            }
            ItemSyncDiagnostics.Record("SAVE.CLIENT", "SAVE_ARCHIVE_CHUNKS_RECEIVED",
                "transfer=" + transfer.TransferId + "; chunks=" + transfer.ChunkCount + "; encodedBytes=" + transfer.EncodedLength);
            _saveArchiveTransfer = null;
            try
            {
                var encoded = new StringBuilder(expectedLength);
                for (var index = 0; index < transfer.ChunkCount; index++)
                {
                    if (!transfer.Chunks.TryGetValue(index, out var part)) throw new InvalidDataException("A save-profile chunk was missing.");
                    encoded.Append(part);
                }
                if (encoded.Length != expectedLength) throw new InvalidDataException("The save-profile transfer length did not match its header.");
                var payload = Convert.FromBase64String(encoded.ToString());
                if (payload.Length != transfer.ByteCount ||
                    !string.Equals(ComputeArchiveSha256(payload), transfer.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The received save-profile archive failed its SHA-256 integrity check.");
                var archive = SaveArchiveTransport.DecodeDownload(payload);
                if (!SaveProfileService.TryComputeArchiveFingerprint(archive, out var archiveFingerprint, out var fingerprintMessage) ||
                    !string.Equals(archiveFingerprint, transfer.SaveFingerprint, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(string.IsNullOrEmpty(fingerprintMessage)
                        ? "The received save-profile fingerprint does not match the transferred files."
                        : fingerprintMessage);
                transfer.Chunks.Clear();
                transfer.CompletedArchive = archive;
                _saveArchiveTransfer = transfer;
                AcceptCompletedRoomSave();
            }
            catch (Exception exception)
            {
                FailSharedSaveLoad("Could not import the shared save: " + exception.GetBaseException().Message);
            }
        }

        private void AcceptCompletedRoomSave()
        {
            var transfer = _saveArchiveTransfer;
            var room = CurrentRoom;
            if (transfer?.CompletedArchive == null) return;
            var global = transfer.RoomId == SaveProfileService.GlobalHostSaveRoomId;
            if (global ? room?.IsInRoom == true :
                room?.IsInRoom != true || room.Settings == null || room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave ||
                room.RoomId != transfer.RoomId || (room.SessionId ?? string.Empty) != transfer.SessionId)
                return;

            _saveArchiveTransfer = null;
            _sharedSaveRetryNeeded = false;
            _importFingerprint = transfer.SaveFingerprint;
            _pendingImportArchive = transfer.CompletedArchive;
            _activeSaveRoomId = transfer.RoomId;
            _pendingSaveImportSessionId = transfer.SessionId;
            _incomingSaveProfileId = global ? -1 : ResolveRoomProfile(room);
            ApplyPendingSharedSave();
        }

        private static string ComputeArchiveSha256(byte[] archive)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(archive).Select(value => value.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
        }

        private static IPacketData Instantiate(SyncClientPacketId packetId)
        {
            switch (packetId)
            {
                case SyncClientPacketId.RoomState: return new RoomStatePacket();
                case SyncClientPacketId.SnapshotHeader: return new SnapshotHeaderPacket();
                case SyncClientPacketId.SnapshotChunk: return new PacketDataCollection<SnapshotChunkPacket>();
                case SyncClientPacketId.SyncEvent: return new PacketDataCollection<SyncEventPacket>();
                case SyncClientPacketId.OperationResult: return new OperationResultPacket();
                case SyncClientPacketId.BaselineRequest: return new BaselineRequestPacket();
                case SyncClientPacketId.RoomDirectory: return new RoomDirectoryPacket();
                case SyncClientPacketId.SaveTransferRequest: return new SaveTransferRequestPacket();
                case SyncClientPacketId.SaveTransferHeader: return new SaveTransferHeaderPacket();
                case SyncClientPacketId.SaveTransferChunk: return new PacketDataCollection<SaveTransferChunkPacket>();
                default: return null;
            }
        }
    }
}
