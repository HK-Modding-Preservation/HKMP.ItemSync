using System;
using HkmpItemSync.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using HkmpItemSync.Extensions;
using HkmpItemSync.Shared;

namespace HkmpItemSync.World
{
    internal sealed class WorldStateEngine
    {
        private readonly Func<SyncEventDto, bool> _sendEvent;
        private readonly Dictionary<string, WorldStateBinding> _bindings = new Dictionary<string, WorldStateBinding>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _lastValues = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, WorldStateDto> _knownStates = new Dictionary<string, WorldStateDto>(StringComparer.Ordinal);
        private readonly Dictionary<string, WorldStateDto> _pendingStates = new Dictionary<string, WorldStateDto>(StringComparer.Ordinal);
        private readonly Dictionary<string, WorldStateDto> _pendingLocalStates = new Dictionary<string, WorldStateDto>(StringComparer.Ordinal);
        private readonly PlayerDataWorldProvider _playerData;
        private readonly FsmStateAdapter _fsmAdapter;
        private readonly SceneDataWorldProvider _sceneDataProvider;
        private readonly TransitionStateAdapter _transitionAdapter;
        private bool _sceneBaselineCaptured;
        private int _lastPollFrame = -1;
        private WorldStateBinding[] _bindingSnapshot;
        private WorldStateBinding[] Bindings => _bindingSnapshot ?? (_bindingSnapshot = _bindings.Values.ToArray());

        public WorldStateEngine(Func<SyncEventDto, bool> sendEvent)
        {
            _sendEvent = sendEvent;
            _playerData = new PlayerDataWorldProvider();
            foreach (var binding in _playerData.Bindings) RegisterBinding(binding);
            _fsmAdapter = new FsmStateAdapter(this);
            _sceneDataProvider = new SceneDataWorldProvider(RegisterBinding)
            {
                Unregister = binding =>
                {
                    if (_bindings.TryGetValue(binding.StateId, out var current) && ReferenceEquals(current, binding))
                    {
                        _bindings.Remove(binding.StateId);
                        _bindingSnapshot = null;
                    }
                }
            };
            new ElevatorWorldProvider(RegisterBinding);
            _transitionAdapter = new TransitionStateAdapter(this);
            ItemSyncDiagnostics.Record("WORLD", "WORLD_STATE_ENGINE_READY", "bindings=" + _bindings.Count + "; pending=" + _pendingStates.Count);
        }

        public void RegisterBinding(WorldStateBinding binding)
        {
            if (binding == null || string.IsNullOrWhiteSpace(binding.StateId) || binding.StateId.Length > 256 || binding.Capture == null || binding.Apply == null) return;
            if (!Enum.IsDefined(typeof(SyncCategory), binding.Category) || binding.Category == SyncCategory.Items || binding.Category == SyncCategory.Collectibles || binding.Category == SyncCategory.ItemChangerVisit || binding.Category == SyncCategory.Transitions) return;
            if (!Enum.IsDefined(typeof(SyncSubcategory), binding.Subcategory)) binding.Subcategory = SyncSubcategory.None;
            if (_bindings.ContainsKey(binding.StateId))
            {
                ItemSyncDiagnostics.Warn("Duplicate world state registration ignored: " + binding.StateId);
                return;
            }
            _bindings.Add(binding.StateId, binding);
            _bindingSnapshot = null;
            if (_pendingStates.TryGetValue(binding.StateId, out var pending) && ApplyBinding(binding, pending.Payload))
                _pendingStates.Remove(binding.StateId);
        }

        public void Poll(RoomInfoDto room, ushort localPlayerId, string username)
        {
            if (room?.Settings == null || !room.IsInRoom || room.Status != RoomStatus.Running) return;
            if (UnityEngine.Time.frameCount - _lastPollFrame < 12) return;
            _lastPollFrame = UnityEngine.Time.frameCount;
            PlayerDataWorldProvider.ReconcileSlyProgress();
            _fsmAdapter.Poll();
            _sceneDataProvider.Poll();
            ApplyPendingStates();
            foreach (var binding in Bindings)
            {
                if (!room.Settings.CanReport(binding.Category, binding.Subcategory, null, binding.StateId)) continue;
                string value;
                try
                {
                    value = binding.Capture();
                }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Warn("World state capture failed for '" + binding.StateId + "': " + exception.Message);
                    continue;
                }
                if (value == null) continue;
                string previous;
                var hasPrevious = _lastValues.TryGetValue(binding.StateId, out previous);
                var hasPending = _pendingLocalStates.ContainsKey(binding.StateId);
                var newlyActivated = _sceneBaselineCaptured && value == "true" && (binding.Category == SyncCategory.Switches ||
                    binding.Category == SyncCategory.Breakables || binding.Category == SyncCategory.Doors) &&
                    binding.StateId.StartsWith("scenedata/", StringComparison.Ordinal);
                if (!hasPrevious && !hasPending && !newlyActivated)
                {
                    _lastValues[binding.StateId] = value;
                    _knownStates[binding.StateId] = BuildState(binding, value);
                    continue;
                }
                if (hasPrevious && string.Equals(previous, value, StringComparison.Ordinal) && !hasPending) continue;
                if (hasPrevious && binding.Monotonic && string.Equals(previous, "true", StringComparison.OrdinalIgnoreCase) && string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
                {
                    if (!hasPending)
                    {
                        _lastValues[binding.StateId] = previous;
                        continue;
                    }
                    value = previous;
                }

                var state = BuildState(binding, value);
                if (hasPending && _pendingLocalStates.TryGetValue(binding.StateId, out var pendingState) &&
                    pendingState.Category == state.Category && pendingState.Operation == state.Operation &&
                    string.Equals(pendingState.Payload, state.Payload, StringComparison.Ordinal))
                    state.EventId = pendingState.EventId;
                if (Publish(state, room, localPlayerId, username))
                {
                    _lastValues[binding.StateId] = value;
                    _knownStates[binding.StateId] = state;
                    _pendingLocalStates.Remove(binding.StateId);
                }
                else
                {
                    QueueLocalState(state);
                }
            }
            _sceneBaselineCaptured = true;
            PublishPendingUnboundStates(room, localPlayerId, username);
            _playerData.Poll();
        }

        public void Apply(WorldStateDto state)
        {
            if (state == null || string.IsNullOrWhiteSpace(state.StateId) ||
                state.StateId == "playerdata/liftArrival" ||
                RoomSettingsDto.IsLocalEquipment(state.StateId) ||
                PlayerDataWorldProvider.IsDerivedSlyState(state.StateId)) return;
            if (RoomSettingsDto.IsLogOnly(state.Category, state.Subcategory)) return;
            if (state.StateId == "playerdata/geo") _pendingLocalStates.Remove(state.StateId);
            HkmpItemSync.Extensions.ItemSyncApi.NotifyWorldStateReceived(CloneState(state));
            _knownStates[state.StateId] = CloneState(state);
            if (state.Category == SyncCategory.Switches)
            {
                try { SceneDataWorldProvider.ApplySwitch(state); }
                catch (Exception error) { ItemSyncDiagnostics.Warn("Could not update a saved switch: " + error.Message); }
            }
            if (_bindings.TryGetValue(state.StateId, out var binding))
            {
                if (!ApplyBinding(binding, state.Payload))
                {
                    _pendingStates[state.StateId] = CloneState(state);
                    ItemSyncDiagnostics.Record("WORLD", "WORLD_STATE_QUEUED", "id=" + state.StateId + "; reason=apply-failed");
                }
            }
            else
            {
                _pendingStates[state.StateId] = CloneState(state);
                ItemSyncDiagnostics.Record("WORLD", "WORLD_STATE_QUEUED", "id=" + state.StateId + "; reason=no-binding-yet");
            }
        }

        public void PublishLocalState(SyncCategory category, string stateId, string payload, SyncOperation operation, RoomInfoDto room, ushort playerId, string username)
        {
            if (string.IsNullOrWhiteSpace(stateId) || stateId.Length > 256 || payload == null || payload.Length > 1200 || !Enum.IsDefined(typeof(SyncCategory), category) || category == SyncCategory.Items || category == SyncCategory.Collectibles || category == SyncCategory.ItemChangerVisit) return;
            var state = new WorldStateDto
            {
                Category = category,
                Subcategory = category == SyncCategory.Transitions
                    ? SyncSubcategory.Transitions
                    : RoomSettingsDto.InferSubcategory(category, null, stateId),
                StateId = stateId,
                Payload = payload,
                Operation = operation
            };
            if (category == SyncCategory.Transitions)
            {
                Publish(state, room, playerId, username);
                return;
            }
            if (_pendingLocalStates.TryGetValue(stateId, out var pendingState) &&
                pendingState.Category == category && pendingState.Operation == operation &&
                string.Equals(pendingState.Payload, payload, StringComparison.Ordinal))
                state.EventId = pendingState.EventId;
            if (Publish(state, room, playerId, username))
            {
                _knownStates[stateId] = CloneState(state);
                _pendingLocalStates.Remove(stateId);
            }
            else
            {
                QueueLocalState(state);
            }
        }

        public List<WorldStateDto> CaptureSnapshot()
        {
            PlayerDataWorldProvider.ReconcileSlyProgress();
            _sceneDataProvider.Poll();
            foreach (var binding in Bindings)
            {
                try
                {
                    var value = binding.Capture();
                    if (value != null)
                    {
                        _lastValues[binding.StateId] = value;
                        _knownStates[binding.StateId] = BuildState(binding, value);
                    }
                }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Warn("Could not capture baseline state '" + binding.StateId + "': " + exception.Message);
                }
            }
            var result = _knownStates.Values.Select(CloneState).ToList();
            result.RemoveAll(state => RoomSettingsDto.IsLogOnly(state.Category, state.Subcategory));
            return result.GroupBy(state => state.StateId, StringComparer.Ordinal).Select(group => group.Last()).ToList();
        }

        public void ResetSession()
        {
            _lastValues.Clear();
            _knownStates.Clear();
            _pendingStates.Clear();
            _pendingLocalStates.Clear();
            _playerData.ResetSession();
            _sceneBaselineCaptured = false;
            _sceneDataProvider.ResetSession();
            _fsmAdapter.ResetSession();
            _transitionAdapter.ResetSession();
            _lastPollFrame = UnityEngine.Time.frameCount - 12;
        }

        public void Dispose()
        {
            _fsmAdapter.Dispose();
            _transitionAdapter.Dispose();
            _bindings.Clear();
            _bindingSnapshot = null;
            _lastValues.Clear();
            _knownStates.Clear();
            _pendingStates.Clear();
            _pendingLocalStates.Clear();
        }

        private bool Publish(WorldStateDto state, RoomInfoDto room, ushort playerId, string username)
        {
            if (!CanPublish(state, room) || _sendEvent == null) return false;
            try
            {
                if (string.IsNullOrWhiteSpace(state.EventId))
                    state.EventId = Guid.NewGuid().ToString("N");

                return _sendEvent(new SyncEventDto
                {
                    EventId = state.EventId,
                    Category = state.Category,
                    Subcategory = state.Subcategory == SyncSubcategory.None ? RoomSettingsDto.InferSubcategory(state.Category, null, state.StateId) : state.Subcategory,
                    Operation = state.Operation,
                    StateId = state.StateId,
                    Payload = state.Payload,
                    SenderId = playerId,
                    SenderName = username ?? string.Empty
                });
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("World state publish failed for '" + state.StateId + "': " + exception.Message);
                return false;
            }
        }

        private static bool CanPublish(WorldStateDto state, RoomInfoDto room)
        {
            return state != null && room != null && room.Status == RoomStatus.Running && room.Settings != null &&
                room.Settings.CanReport(state.Category, state.Subcategory, null, state.StateId) && !string.IsNullOrWhiteSpace(state.StateId) &&
                state.StateId.Length <= 256 && state.Payload != null && state.Payload.Length <= 1200;
        }

        private void QueueLocalState(WorldStateDto state)
        {
            if (state == null) return;
            var changed = !_pendingLocalStates.TryGetValue(state.StateId, out var pending) ||
                pending.Category != state.Category || pending.Operation != state.Operation ||
                !string.Equals(pending.Payload, state.Payload, StringComparison.Ordinal);
            if (!changed) state.EventId = pending.EventId;
            else if (string.IsNullOrWhiteSpace(state.EventId)) state.EventId = Guid.NewGuid().ToString("N");
            _pendingLocalStates[state.StateId] = CloneState(state);
            if (changed)
            {
                ItemSyncDiagnostics.Record("WORLD", "LOCAL_WORLD_STATE_QUEUED", "id=" + state.StateId + "; category=" + state.Category + "; payload=" + state.Payload);
            }
        }

        private void PublishPendingUnboundStates(RoomInfoDto room, ushort playerId, string username)
        {
            if (_pendingLocalStates.Count == 0) return;
            foreach (var entry in _pendingLocalStates.ToList())
            {
                if (_bindings.ContainsKey(entry.Key)) continue;
                if (!Publish(entry.Value, room, playerId, username)) continue;
                _knownStates[entry.Key] = CloneState(entry.Value);
                _pendingLocalStates.Remove(entry.Key);
            }
        }

        private bool ApplyBinding(WorldStateBinding binding, string payload)
        {
            try
            {
                binding.Apply(payload);
                _lastValues[binding.StateId] = payload;
                _pendingStates.Remove(binding.StateId);
                return true;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("World state apply failed for '" + binding.StateId + "': " + exception.Message);
                return false;
            }
        }

        private void ApplyPendingStates()
        {
            if (_pendingStates.Count == 0) return;
            foreach (var entry in _pendingStates.ToList())
            {
                if (_bindings.TryGetValue(entry.Key, out var binding)) ApplyBinding(binding, entry.Value.Payload);
            }
        }

        private static WorldStateDto BuildState(WorldStateBinding binding, string value)
        {
            return new WorldStateDto
            {
                Category = binding.Category,
                Subcategory = binding.Subcategory,
                StateId = binding.StateId,
                Payload = value,
                Operation = binding.Category == SyncCategory.ItemChangerVisit ? SyncOperation.AddVisitFlags : SyncOperation.SetState
            };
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
    }
}
