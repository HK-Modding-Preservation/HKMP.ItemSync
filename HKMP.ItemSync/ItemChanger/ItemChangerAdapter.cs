using System;
using System.Collections.Generic;
using System.Linq;
using HkmpItemSync.Diagnostics;
using HkmpItemSync.Extensions;
using HkmpItemSync.Client;
using HkmpItemSync.Sync;
using HkmpItemSync.World;
using ItemChanger;
using ItemChanger.Items;
using ItemChanger.Tags;
using Newtonsoft.Json;
using UnityEngine.SceneManagement;
using HkmpItemSync.Shared;

namespace HkmpItemSync.ItemChangerIntegration
{
    internal sealed class ItemChangerAdapter : IItemSyncRegistry, IDisposable
    {
        private readonly ItemRegistry _registry = new ItemRegistry();
        private readonly Func<SyncEventDto, bool> _sendEvent;
        private readonly Dictionary<string, AbstractPlacement> _placements = new Dictionary<string, AbstractPlacement>(StringComparer.Ordinal);
        private readonly Dictionary<string, WorldStateDto> _visitStates = new Dictionary<string, WorldStateDto>(StringComparer.Ordinal);
        private readonly Dictionary<string, WorldStateDto> _pendingVisitStates = new Dictionary<string, WorldStateDto>(StringComparer.Ordinal);
        private readonly HashSet<AbstractItem> _remoteItems = new HashSet<AbstractItem>();
        private readonly HashSet<string> _appliedEvents = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, SyncEventDto> _pendingRemoteItems = new Dictionary<string, SyncEventDto>(StringComparer.Ordinal);
        private readonly Dictionary<string, SyncEventDto> _pendingLocalEvents = new Dictionary<string, SyncEventDto>(StringComparer.Ordinal);
        private const int MaximumPendingLocalEvents = 128;
        private const int MaximumPendingRemoteItems = 512;
        private readonly HashSet<string> _applyingVisitStates = new HashSet<string>(StringComparer.Ordinal);
        private object _profile;
        private bool _hooked;
        private bool _saveLoaded;
        private bool _disposed;

        public event Action Hooked;
        public bool IsSaveLoaded => _hooked && _saveLoaded;
        public int RegisteredItemCount => _registry.Items.Count();

        public ItemChangerAdapter(Func<SyncEventDto, bool> sendEvent)
        {
            _sendEvent = sendEvent;
            Events.OnItemChangerHook += OnItemChangerHook;
            Events.OnItemChangerUnhook += OnItemChangerUnhook;
            Events.OnEnterGame += OnEnterGame;
            ItemSyncApi.ProviderRegistered += OnProviderRegistered;
            ItemSyncDiagnostics.Record("ITEMCHANGER", "ADAPTER_INITIALIZED", "lifecycle=public-events");
        }

        public void RegisterPlacement(string placementId, AbstractPlacement placement)
        {
            if (placement == null || string.IsNullOrWhiteSpace(placement.Name)) return;
            _placements[placement.Name] = placement;
            if (!string.IsNullOrWhiteSpace(placementId) && placementId.Length <= 256) _placements[placementId] = placement;
        }

        public void RegisterItem(string itemSyncId, string placementId, SyncCategory category, AbstractPlacement placement, AbstractItem item)
        {
            if (!_registry.Register(itemSyncId, placementId, category, placement, item)) return;
            RegisterPlacement(placementId, placement);
        }

        public void RegisterWorldState(WorldStateBinding binding)
        {
            SyncClient.Instance?.WorldStates.RegisterBinding(binding);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Events.OnItemChangerHook -= OnItemChangerHook;
            Events.OnItemChangerUnhook -= OnItemChangerUnhook;
            Events.OnEnterGame -= OnEnterGame;
            ItemSyncApi.ProviderRegistered -= OnProviderRegistered;
            UnsubscribeItemChangerEvents();
            _registry.Clear();
            _placements.Clear();
            _visitStates.Clear();
            _pendingVisitStates.Clear();
            _remoteItems.Clear();
            _saveLoaded = false;
            _pendingRemoteItems.Clear();
            _pendingLocalEvents.Clear();
            _applyingVisitStates.Clear();
        }

        internal void PrepareProfile(bool playing)
        {
            if (_disposed) return;
            ItemChangerMod.CreateSettingsProfile(false);
            OnItemChangerHook();
            if (!playing || !_hooked || _saveLoaded) return;
            var type = _profile.GetType();
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            var loaded = type.GetField("loaded", flags | System.Reflection.BindingFlags.Static);
            if (loaded == null) throw new MissingFieldException(type.FullName, "loaded");
            if (!(bool)loaded.GetValue(null))
            {
                var load = type.GetMethod("Load", flags | System.Reflection.BindingFlags.Instance);
                if (load == null) throw new MissingMethodException(type.FullName, "Load");
                load.Invoke(_profile, null);
            }
            if (!_saveLoaded) OnEnterGame();
        }

        public void OnItemChangerHook()
        {
            var profile = ItemChanger.Internal.Ref.Settings;
            if (_disposed || profile == null || (_hooked && ReferenceEquals(profile, _profile))) return;
            if (_hooked) OnItemChangerUnhook();
            _profile = profile;
            _hooked = true;
            _saveLoaded = false;
            _registry.Clear();
            _placements.Clear();
            _visitStates.Clear();

            try
            {
                AbstractItem.ModifyItemGlobal += OnModifyItemGive;
                AbstractItem.AfterGiveGlobal += OnAfterGive;
                AbstractPlacement.OnVisitStateChangedGlobal += OnVisitStateChanged;
                Events.OnSceneChange += OnSceneChanged;
                var vanillaCatalog = VanillaData.Load();
                int unresolvedLocations;
                int unresolvedItems;
                var vanillaPlacements = VanillaItems.BuildVanillaPlacements(vanillaCatalog, out unresolvedLocations, out unresolvedItems);
                ItemSyncDiagnostics.Record("ITEMCHANGER", "VANILLA_CATALOG_RESOLVED",
                    "entries=" + vanillaCatalog.Count + "; placements=" + vanillaPlacements.Count +
                    "; unresolvedLocations=" + unresolvedLocations + "; unresolvedItems=" + unresolvedItems);
                if (unresolvedLocations > 0 || unresolvedItems > 0)
                    ItemSyncDiagnostics.Warn("The vanilla ItemChanger catalog contains unresolved references: " +
                        unresolvedLocations + " locations and " + unresolvedItems + " items.");

                var generatedItems = new Dictionary<string, List<AbstractItem>>(StringComparer.Ordinal);
                foreach (var placement in vanillaPlacements)
                {
                    var identities = new List<AbstractItem>(placement.Items.Count);
                    var indexes = 0;
                    foreach (var item in placement.Items)
                    {
                        var category = ClassifyItem(item.name);
                        var id = BuildVanillaItemId(placement.Name, indexes++, item.name);
                        var identity = GetIdentityTag(item);
                        identity.ItemSyncId = id;
                        identity.PlacementId = placement.Name;
                        identity.Category = (int)category;
                        identities.Add(item);
                    }
                    generatedItems[placement.Name] = identities;
                }
                ItemChangerMod.AddPlacements(vanillaPlacements, PlacementConflictResolution.MergeKeepingNew);
                foreach (var placement in vanillaPlacements) CanonicalizeVanillaPlacement(placement, generatedItems[placement.Name]);
                foreach (var provider in ItemSyncApi.GetProviders()) RegisterProvider(provider);
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "HOOK_FAILED", exception.ToString());
                ItemSyncDiagnostics.Error("ItemChanger integration failed: " + exception);
                UnsubscribeItemChangerEvents();
                _registry.Clear();
                _placements.Clear();
                _visitStates.Clear();
                _hooked = false;
            }
        }

        private void OnEnterGame()
        {
            if (_disposed) return;
            OnItemChangerHook();
            if (!_hooked) return;
            _saveLoaded = true;
            if (SyncClient.Instance?.IsRoomSaveReady == true)
                PlayerDataWorldProvider.ReconcileSlyProgress();
            ApplyPendingVisitStates();
            ApplyPendingRemoteItems();
            Hooked?.Invoke();
            ItemSyncDiagnostics.Record("ITEMCHANGER", "SAVE_PROFILE_READY", "registeredItems=" + RegisteredItemCount);
        }

        private void OnSceneChanged(Scene scene)
        {
            if (!IsSaveLoaded || _disposed) return;
            ApplyPendingVisitStates();
            ApplyPendingRemoteItems();
            FlushPendingLocalEvents();
        }

        public void OnItemChangerUnhook()
        {
            ItemSyncDiagnostics.Record("ITEMCHANGER", "UNHOOK_REQUESTED", "hooked=" + _hooked + "; registeredItems=" + _registry.Items.Count() + "; placements=" + _placements.Count);
            if (!_hooked) return;
            UnsubscribeItemChangerEvents();
            _hooked = false;
            _profile = null;
            _saveLoaded = false;
            _registry.Clear();
            _placements.Clear();
            _visitStates.Clear();
            _remoteItems.Clear();
            _pendingLocalEvents.Clear();
            ItemSyncDiagnostics.Record("ITEMCHANGER", "UNHOOK_COMPLETED", "registeredItems=0; placements=0; pendingLocalEvents=0");
        }

        public void ResetSession()
        {
            _appliedEvents.Clear();
            _pendingRemoteItems.Clear();
            _pendingLocalEvents.Clear();
            _pendingVisitStates.Clear();
            _visitStates.Clear();
            _remoteItems.Clear();
            _applyingVisitStates.Clear();
        }

        public void RejectPendingLocalEvent(string eventId)
        {
            if (string.IsNullOrWhiteSpace(eventId)) return;
            _pendingLocalEvents.Remove(eventId);
        }

        public void FlushPendingLocalEvents()
        {
            if (_disposed || !IsSaveLoaded || _pendingLocalEvents.Count == 0 || _sendEvent == null) return;
            var client = SyncClient.Instance;
            if (client == null || !client.TryGetRoom(out var room) || room.Status != RoomStatus.Running || room.Settings == null) return;

            foreach (var entry in _pendingLocalEvents.ToList())
            {
                var syncEvent = entry.Value;
                if (syncEvent == null ||
                    !string.Equals(syncEvent.RoomId, room.RoomId, StringComparison.Ordinal) ||
                    !string.Equals(syncEvent.SessionId, room.SessionId, StringComparison.Ordinal))
                {
                    _pendingLocalEvents.Remove(entry.Key);
                    ItemSyncDiagnostics.Record("ITEMCHANGER", "LOCAL_EVENT_EXPIRED", "event=" + entry.Key + "; reason=room-or-session-changed");
                    continue;
                }
                if (!room.Settings.IsEnabled(syncEvent.Category, syncEvent.Subcategory, syncEvent.ItemSyncId, syncEvent.StateId))
                {
                    _pendingLocalEvents.Remove(entry.Key);
                    ItemSyncDiagnostics.Record("ITEMCHANGER", "LOCAL_EVENT_EXPIRED", "event=" + entry.Key + "; reason=category-disabled");
                    continue;
                }
                try
                {
                    if (!_sendEvent(syncEvent)) continue;
                    _pendingLocalEvents.Remove(entry.Key);
                    ItemSyncDiagnostics.Record("ITEMCHANGER", "LOCAL_EVENT_RETRIED", "event=" + entry.Key + "; category=" + syncEvent.Category);
                }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Warn("Could not retry ItemChanger event '" + entry.Key + "': " + exception.Message);
                }
            }
        }

        public RoomSnapshotDto CaptureBaseline(string roomId, string sessionId)
        {
            var baseline = CaptureCurrentBaseline();
            baseline.RoomId = roomId ?? string.Empty;
            baseline.SessionId = sessionId ?? string.Empty;
            return baseline;
        }

        public void ApplySnapshotItem(SyncEventDto syncEvent)
        {
            GiveRemoteItem(syncEvent);
        }

        public void ApplyVisitState(WorldStateDto state)
        {
            if (state == null || state.Category != SyncCategory.ItemChangerVisit || string.IsNullOrWhiteSpace(state.StateId)) return;
            _pendingVisitStates[state.StateId] = CloneState(state);
            AbstractPlacement placement;
            if (_placements.TryGetValue(state.StateId, out placement)) ApplyVisitStateToPlacement(placement, state);
        }

        private void OnProviderRegistered(IItemSyncProvider provider)
        {
            if (_hooked) RegisterProvider(provider);
        }

        private void RegisterProvider(IItemSyncProvider provider)
        {
            if (provider == null) return;
            try
            {
                provider.Register(this);
                ApplyPendingVisitStates();
                ApplyPendingRemoteItems();
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Error("ItemSync provider '" + provider.ProviderId + "' failed to register: " + exception);
            }
        }

        private void OnModifyItemGive(GiveEventArgs args)
        {
            if (!IsSaveLoaded || !(args?.Item is GeoRockItem || args?.Item is SpawnGeoItem) ||
                !_registry.TryGet(args.Orig, out var tracked) || !IsGeoContainerReward(tracked)) return;

            if (_remoteItems.Contains(args.Orig))
            {
                args.Item = new VoidItem { name = args.Item.name, UIDef = args.Item.UIDef };
                return;
            }

            var client = SyncClient.Instance;
            if (client == null || !client.TryGetRoom(out var room) || room.Status != RoomStatus.Running ||
                room.Settings?.Geo != true || args.Info == null || args.Info.FlingType == FlingType.DirectDeposit) return;

            var info = args.Info.Clone();
            info.FlingType = FlingType.DirectDeposit;
            args.Info = info;
        }

        private static bool IsGeoContainerReward(RegisteredItem tracked)
        {
            var placementName = tracked.Placement.Name;
            return placementName != null &&
                (tracked.Item is GeoRockItem && placementName.StartsWith("Geo_Rock-", StringComparison.Ordinal) ||
                 tracked.Item is SpawnGeoItem && placementName.StartsWith("Geo_Chest-", StringComparison.Ordinal));
        }

        private static SyncSubcategory GetItemSubcategory(RegisteredItem tracked)
        {
            return IsGeoContainerReward(tracked)
                ? SyncSubcategory.Geo
                : RoomSettingsDto.InferSubcategory(tracked.Category, tracked.ItemSyncId, tracked.Item.name);
        }

        private void OnAfterGive(ReadOnlyGiveEventArgs args)
        {
            if (!IsSaveLoaded || args == null) return;
            if (_remoteItems.Contains(args.Orig) || _remoteItems.Contains(args.Item))
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "ITEM_GIVE_IGNORED", "reason=remote-item-echo; original=" + (args.Orig == null ? "<null>" : args.Orig.name) + "; item=" + (args.Item == null ? "<null>" : args.Item.name));
                return;
            }
            RegisteredItem tracked;
            if (!_registry.TryGet(args.Orig, out tracked) && !_registry.TryGet(args.Item, out tracked))
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "ITEM_GIVE_UNTRACKED", "original=" + (args.Orig == null ? "<null>" : args.Orig.name) + "; item=" + (args.Item == null ? "<null>" : args.Item.name));
                return;
            }
            var client = SyncClient.Instance;
            if (tracked == null) return;
            ItemSyncDiagnostics.Record("ITEMCHANGER", "ITEM_PICKUP_DETECTED", "item=" + tracked.ItemSyncId + "; category=" + tracked.Category + "; client=" + (client != null));
            if (client == null)
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "ITEM_PICKUP_SKIPPED", "item=" + tracked.ItemSyncId + "; reason=no-sync-client");
                return;
            }
            if (!client.TryGetRoom(out var room) || room.Status != RoomStatus.Running)
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "ITEM_PICKUP_SKIPPED", "item=" + tracked.ItemSyncId + "; reason=no-running-room");
                return;
            }
            var itemSubcategory = GetItemSubcategory(tracked);
            if (!room.Settings.IsEnabled(tracked.Category, itemSubcategory, tracked.ItemSyncId, tracked.Item == null ? string.Empty : tracked.Item.name))
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "ITEM_PICKUP_SKIPPED", "item=" + tracked.ItemSyncId + "; category=" + tracked.Category + "; reason=category-disabled");
                return;
            }

            var eventId = Guid.NewGuid().ToString("N");
            var payload = new SyncEventDto
            {
                EventId = eventId,
                Category = tracked.Category,
                Subcategory = itemSubcategory,
                Operation = SyncOperation.Grant,
                StateId = tracked.ItemSyncId,
                ItemSyncId = tracked.ItemSyncId,
                Persistence = tracked.Persistence,
                Payload = tracked.Item.name ?? string.Empty
            };
            payload.RoomId = room.RoomId;
            payload.SessionId = room.SessionId;
            ItemSyncDiagnostics.Record("ITEMCHANGER", "ITEM_PICKUP_PUBLISH", "event=" + eventId + "; item=" + tracked.ItemSyncId + "; category=" + tracked.Category + "; persistence=" + tracked.Persistence);
            if (_sendEvent != null && _sendEvent(payload)) return;
            QueueLocalEvent(payload, "sender-not-ready");
        }

        private void OnVisitStateChanged(VisitStateChangedEventArgs args)
        {
            var client = SyncClient.Instance;
            if (!IsSaveLoaded || args == null || args.NoChange || args.Placement == null) return;
            if (client == null)
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "VISIT_STATE_SKIPPED", "reason=no-sync-client");
                return;
            }
            if (!client.TryGetRoom(out var room) || room.Status != RoomStatus.Running)
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "VISIT_STATE_SKIPPED", "reason=no-running-room");
                return;
            }
            if (!room.Settings.IsEnabled(SyncCategory.ItemChangerVisit, SyncSubcategory.MapVisits, null, args.Placement.Name))
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "VISIT_STATE_SKIPPED", "reason=category-disabled");
                return;
            }
            var name = args.Placement.Name;
            if (_applyingVisitStates.Contains(name))
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "VISIT_STATE_IGNORED", "placement=" + name + "; reason=remote-apply-echo");
                return;
            }
            if (!_placements.ContainsKey(name))
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "VISIT_STATE_SKIPPED", "placement=" + name + "; reason=placement-not-registered");
                return;
            }
            _placements[name] = args.Placement;
            var payload = CreateVisitPayload(args.Placement, (int)(args.Placement.Visited | args.NewFlags));
            var state = new WorldStateDto
            {
                Category = SyncCategory.ItemChangerVisit,
                Subcategory = SyncSubcategory.MapVisits,
                StateId = name,
                Operation = SyncOperation.AddVisitFlags,
                Payload = JsonConvert.SerializeObject(payload)
            };
            _visitStates[name] = state;
            PersistPlacementVisitState(args.Placement, payload);
            var eventId = Guid.NewGuid().ToString("N");
            state.EventId = eventId;
            var syncEvent = new SyncEventDto
            {
                EventId = eventId,
                RoomId = room.RoomId,
                SessionId = room.SessionId,
                Category = SyncCategory.ItemChangerVisit,
                Subcategory = SyncSubcategory.MapVisits,
                Operation = SyncOperation.AddVisitFlags,
                StateId = name,
                Payload = state.Payload
            };
            ItemSyncDiagnostics.Record("ITEMCHANGER", "VISIT_STATE_PUBLISH", "event=" + eventId + "; placement=" + name + "; flags=" + payload.Flags);
            if (_sendEvent == null || !_sendEvent(syncEvent))
                QueueLocalEvent(syncEvent, "sender-not-ready");
        }

        private void QueueLocalEvent(SyncEventDto syncEvent, string reason)
        {
            if (syncEvent == null || string.IsNullOrWhiteSpace(syncEvent.EventId)) return;
            if (_pendingLocalEvents.ContainsKey(syncEvent.EventId)) return;
            if (_pendingLocalEvents.Count >= MaximumPendingLocalEvents)
            {
                ItemSyncDiagnostics.Warn("ItemChanger local event queue is full; could not retain event '" + syncEvent.EventId + "'.");
                return;
            }
            _pendingLocalEvents.Add(syncEvent.EventId, CloneSyncEvent(syncEvent));
            ItemSyncDiagnostics.Record("ITEMCHANGER", "LOCAL_EVENT_QUEUED", "event=" + syncEvent.EventId + "; category=" + syncEvent.Category + "; state=" + syncEvent.StateId + "; reason=" + reason);
        }

        private static SyncEventDto CloneSyncEvent(SyncEventDto source)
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

        private void GiveRemoteItem(SyncEventDto syncEvent)
        {
            if (syncEvent == null || string.IsNullOrWhiteSpace(syncEvent.ItemSyncId))
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "REMOTE_ITEM_DROPPED", "reason=invalid-item-event");
                return;
            }
            ItemSyncDiagnostics.Record("ITEMCHANGER", "REMOTE_ITEM_RECEIVED", "event=" + syncEvent.EventId + "; item=" + syncEvent.ItemSyncId + "; sender=" + syncEvent.SenderName);
            var eventId = syncEvent.EventId ?? string.Empty;
            if (_appliedEvents.Contains(eventId))
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "REMOTE_ITEM_DROPPED", "event=" + eventId + "; item=" + syncEvent.ItemSyncId + "; reason=duplicate");
                return;
            }
            if (!IsSaveLoaded)
            {
                QueueRemoteItem(syncEvent, "save-profile-not-loaded");
                return;
            }
            RegisteredItem tracked;
            if (!_registry.TryGet(syncEvent.ItemSyncId, out tracked))
            {
                QueueRemoteItem(syncEvent, "item-not-registered");
                ItemSyncDiagnostics.Warn("Received an item that is not registered yet: " + syncEvent.ItemSyncId);
                return;
            }
            _appliedEvents.Add(eventId);
            if (tracked.Item.IsObtained())
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "REMOTE_ITEM_SKIPPED", "event=" + eventId + "; item=" + syncEvent.ItemSyncId + "; reason=already-obtained");
                return;
            }
            if (string.Equals(tracked.Persistence, "Single", StringComparison.OrdinalIgnoreCase) && tracked.Item.WasEverObtained())
            {
                ItemSyncDiagnostics.Record("ITEMCHANGER", "REMOTE_ITEM_SKIPPED", "event=" + eventId + "; item=" + syncEvent.ItemSyncId + "; reason=single-item-was-obtained");
                return;
            }
            ItemSyncDiagnostics.Record("ITEMCHANGER", "REMOTE_ITEM_GIVE_START", "event=" + eventId + "; item=" + syncEvent.ItemSyncId);

            AbstractItem wrappedItem = null;
            UIDef originalUid = null;
            Action<ReadOnlyGiveEventArgs> wrapUi = args =>
            {
                if (args?.Item == null) return;
                wrappedItem = args.Item;
                originalUid = wrappedItem.UIDef;
                if (SyncClient.Instance == null || SyncClient.Instance.ShowReceivedItemMessages)
                    wrappedItem.UIDef = ReceivedItemUIDef.Convert(originalUid, string.IsNullOrWhiteSpace(syncEvent.SenderName) ? "another player" : syncEvent.SenderName, SyncClient.Instance == null || SyncClient.Instance.ShowReceivedItemSender);
                _remoteItems.Add(wrappedItem);
            };

            _remoteItems.Add(tracked.Item);
            tracked.Item.OnGive += wrapUi;
            try
            {
                tracked.Item.Give(tracked.Placement, new GiveInfo
                {
                    Container = "HKMPItemSync",
                    FlingType = FlingType.DirectDeposit,
                    MessageType = SyncClient.Instance == null || SyncClient.Instance.ShowReceivedItemMessages ? MessageType.Corner : MessageType.None,
                    Transform = null,
                    Callback = null
                });
                ItemSyncDiagnostics.Record("ITEMCHANGER", "REMOTE_ITEM_GIVE_COMPLETED", "event=" + eventId + "; item=" + syncEvent.ItemSyncId);
            }
            catch (Exception exception)
            {
                _appliedEvents.Remove(eventId);
                QueueRemoteItem(syncEvent, "give-failed");
                ItemSyncDiagnostics.Error("Could not apply received item '" + syncEvent.ItemSyncId + "': " + exception);
            }
            finally
            {
                tracked.Item.OnGive -= wrapUi;
                if (wrappedItem != null)
                {
                    wrappedItem.UIDef = originalUid;
                    _remoteItems.Remove(wrappedItem);
                }
                _remoteItems.Remove(tracked.Item);
            }
        }

        private void CanonicalizeVanillaPlacement(AbstractPlacement placement, IList<AbstractItem> generatedItems)
        {
            if (placement == null || generatedItems == null) return;
            var currentItems = placement.Items.ToList();
            var existingItems = currentItems.Skip(generatedItems.Count).ToList();
            var usedExisting = new HashSet<AbstractItem>();
            var canonicalItems = new List<AbstractItem>(generatedItems.Count + existingItems.Count);

            for (var index = 0; index < generatedItems.Count; index++)
            {
                var generated = generatedItems[index];
                var generatedIdentity = GetIdentityTag(generated);
                AbstractItem existing = existingItems.FirstOrDefault(candidate =>
                {
                    ItemSyncIdentityTag identity;
                    return candidate.GetTag(out identity) && string.Equals(identity.ItemSyncId, generatedIdentity.ItemSyncId, StringComparison.Ordinal);
                });

                if (existing == null && index < existingItems.Count && !usedExisting.Contains(existingItems[index]) &&
                    string.Equals(existingItems[index].name, generated.name, StringComparison.Ordinal))
                {
                    existing = existingItems[index];
                }

                if (existing == null)
                {
                    canonicalItems.Add(generated);
                    continue;
                }

                usedExisting.Add(existing);
                var identityTag = GetIdentityTag(existing);
                identityTag.ItemSyncId = generatedIdentity.ItemSyncId;
                identityTag.PlacementId = placement.Name;
                identityTag.Category = generatedIdentity.Category;
                UnloadDiscardedItem(generated);
                canonicalItems.Add(existing);
            }

            foreach (var existing in existingItems)
            {
                if (!usedExisting.Contains(existing)) canonicalItems.Add(existing);
            }

            placement.Items.Clear();
            placement.Items.AddRange(canonicalItems);
            _placements[placement.Name] = placement;

            foreach (var item in canonicalItems)
            {
                ItemSyncIdentityTag identity;
                if (!item.GetTag(out identity) || string.IsNullOrWhiteSpace(identity.ItemSyncId)) continue;
                RegisterItem(identity.ItemSyncId, string.IsNullOrWhiteSpace(identity.PlacementId) ? placement.Name : identity.PlacementId,
                    (SyncCategory)identity.Category, placement, item);
            }

            var savedVisit = canonicalItems.Select(item => item.GetTag<ItemSyncPlacementStateTag>()).FirstOrDefault(tag => tag != null);
            if (savedVisit != null && savedVisit.VisitFlags != 0)
            {
                var payload = new VisitStatePayloadDto
                {
                    Flags = (int)savedVisit.VisitFlags,
                    PreviewType = (byte)savedVisit.PreviewType,
                    PreviewTexts = savedVisit.PreviewTexts
                };
                var state = new WorldStateDto
                {
                    Category = SyncCategory.ItemChangerVisit,
                    Subcategory = SyncSubcategory.MapVisits,
                    StateId = placement.Name,
                    Operation = SyncOperation.AddVisitFlags,
                    Payload = JsonConvert.SerializeObject(payload)
                };
                ApplyVisitStateToPlacement(placement, state);
            }
        }

        private static ItemSyncIdentityTag GetIdentityTag(AbstractItem item)
        {
            var tag = item.GetOrAddTag<ItemSyncIdentityTag>();
            tag.TagHandlingProperties |= TagHandlingFlags.AllowDeserializationFailure;
            return tag;
        }

        private static ItemSyncPlacementStateTag GetPlacementStateTag(AbstractItem item)
        {
            var tag = item.GetOrAddTag<ItemSyncPlacementStateTag>();
            tag.TagHandlingProperties |= TagHandlingFlags.AllowDeserializationFailure;
            return tag;
        }

        private static void UnloadDiscardedItem(AbstractItem item)
        {
            if (item == null || item.tags == null || !item.tags.Any(tag => tag.Loaded)) return;
            item.Unload();
        }

        private static void PersistPlacementVisitState(AbstractPlacement placement, VisitStatePayloadDto payload)
        {
            if (placement == null || payload == null || placement.Items.Count == 0) return;
            var tag = GetPlacementStateTag(placement.Items[0]);
            tag.VisitFlags = payload.Flags;
            tag.PreviewType = payload.PreviewType;
            tag.PreviewTexts = payload.PreviewTexts == null ? null : payload.PreviewTexts.ToArray();
        }

        private void ApplyVisitStateToPlacement(AbstractPlacement placement, WorldStateDto state)
        {
            if (placement == null || state == null) return;
            try
            {
                var payload = JsonConvert.DeserializeObject<VisitStatePayloadDto>(state.Payload ?? string.Empty);
                if (payload == null) return;
                if (payload.PreviewType == 1 && payload.PreviewTexts != null && payload.PreviewTexts.Length > 0)
                    placement.GetOrAddTag<PreviewRecordTag>().previewText = payload.PreviewTexts[0];
                else if (payload.PreviewType == 2 && payload.PreviewTexts != null)
                    placement.GetOrAddTag<MultiPreviewRecordTag>().previewTexts = payload.PreviewTexts;
                var flags = (VisitState)payload.Flags;
                if (!placement.CheckVisitedAll(flags))
                {
                    _applyingVisitStates.Add(placement.Name);
                    try
                    {
                        placement.AddVisitFlag(flags);
                    }
                    finally
                    {
                        _applyingVisitStates.Remove(placement.Name);
                    }
                }
                _visitStates[placement.Name] = CloneState(state);
                PersistPlacementVisitState(placement, payload);
                _pendingVisitStates.Remove(placement.Name);
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not apply ItemChanger visit state for '" + placement.Name + "': " + exception.Message);
            }
        }

        private void ApplyPendingVisitStates()
        {
            if (!IsSaveLoaded) return;
            foreach (var entry in _pendingVisitStates.ToList())
            {
                if (_placements.TryGetValue(entry.Key, out var placement)) ApplyVisitStateToPlacement(placement, entry.Value);
            }
        }

        private void ApplyPendingRemoteItems()
        {
            if (!IsSaveLoaded) return;
            foreach (var entry in _pendingRemoteItems.ToList())
            {
                if (_registry.TryGet(entry.Value.ItemSyncId, out _))
                {
                    _pendingRemoteItems.Remove(entry.Key);
                    GiveRemoteItem(entry.Value);
                }
            }
        }

        private RoomSnapshotDto CaptureCurrentBaseline()
        {
            var snapshot = new RoomSnapshotDto();
            if (_hooked)
            {
                foreach (var item in _registry.Items)
                {
                    if (!item.Item.WasEverObtained()) continue;
                    snapshot.ItemHistory.Add(new SyncEventDto
                    {
                        EventId = StableEventId("item:" + item.ItemSyncId),
                        Category = item.Category,
                        Subcategory = GetItemSubcategory(item),
                        Operation = SyncOperation.Grant,
                        StateId = item.ItemSyncId,
                        ItemSyncId = item.ItemSyncId,
                        Persistence = item.Persistence,
                        Payload = item.Item.name ?? string.Empty,
                        SenderName = "Local save"
                    });
                }
                foreach (var placement in _placements.Values.Distinct())
                {
                    if (placement.Visited == VisitState.None) continue;
                    var state = new WorldStateDto
                    {
                        Category = SyncCategory.ItemChangerVisit,
                        Subcategory = SyncSubcategory.MapVisits,
                        StateId = placement.Name,
                        Operation = SyncOperation.AddVisitFlags,
                        Payload = JsonConvert.SerializeObject(CreateVisitPayload(placement, (int)placement.Visited))
                    };
                    snapshot.WorldStates.Add(state);
                }
                var capturedVisits = new HashSet<string>(snapshot.WorldStates.Select(state => state.StateId), StringComparer.Ordinal);
                foreach (var state in _visitStates.Values)
                    if (capturedVisits.Add(state.StateId)) snapshot.WorldStates.Add(CloneState(state));
            }
            return snapshot;
        }

        private static VisitStatePayloadDto CreateVisitPayload(AbstractPlacement placement, int flags)
        {
            var payload = new VisitStatePayloadDto { Flags = flags };
            if (placement.GetTag(out PreviewRecordTag preview))
            {
                payload.PreviewType = 1;
                payload.PreviewTexts = new[] { preview.previewText ?? string.Empty };
            }
            else if (placement.GetTag(out MultiPreviewRecordTag multiPreview))
            {
                payload.PreviewType = 2;
                payload.PreviewTexts = multiPreview.previewTexts ?? new string[0];
            }
            return payload;
        }

        private void UnsubscribeItemChangerEvents()
        {
            AbstractItem.ModifyItemGlobal -= OnModifyItemGive;
            AbstractItem.AfterGiveGlobal -= OnAfterGive;
            AbstractPlacement.OnVisitStateChangedGlobal -= OnVisitStateChanged;
            Events.OnSceneChange -= OnSceneChanged;
        }

        private void QueueRemoteItem(SyncEventDto syncEvent, string reason)
        {
            if (syncEvent == null || string.IsNullOrWhiteSpace(syncEvent.EventId)) return;
            if (_pendingRemoteItems.ContainsKey(syncEvent.EventId)) return;
            if (_pendingRemoteItems.Count >= MaximumPendingRemoteItems)
            {
                ItemSyncDiagnostics.Warn("ItemChanger remote item queue is full; dropped event '" + syncEvent.EventId + "'.");
                return;
            }
            _pendingRemoteItems.Add(syncEvent.EventId, CloneSyncEvent(syncEvent));
            ItemSyncDiagnostics.Record("ITEMCHANGER", "REMOTE_ITEM_QUEUED", "event=" + syncEvent.EventId + "; item=" + syncEvent.ItemSyncId + "; reason=" + reason);
        }

        private static SyncCategory ClassifyItem(string itemName)
        {
            var normalized = (itemName ?? string.Empty)
                .Replace('_', ' ')
                .Replace('-', ' ')
                .Trim()
                .ToLowerInvariant();

            switch (normalized)
            {
                case "grub":
                case "mimic grub":
                case "rancid egg":
                case "pale ore":
                case "king's idol":
                case "arcane egg":
                case "hallownest seal":
                case "mask shard":
                case "vessel fragment":
                    return SyncCategory.Collectibles;
            }

            if (normalized.StartsWith("whispering root ", StringComparison.Ordinal) || normalized == "whispering root")
                return SyncCategory.Collectibles;

            return SyncCategory.Items;
        }

        private static string BuildVanillaItemId(string placementName, int index, string itemName)
        {
            return "vanilla/" + Uri.EscapeDataString(placementName ?? string.Empty) + "/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + Uri.EscapeDataString(itemName ?? string.Empty);
        }

        private static string StableEventId(string value)
        {
            using (var md5 = System.Security.Cryptography.MD5.Create())
            {
                var bytes = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value ?? string.Empty));
                return new Guid(bytes).ToString("N");
            }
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
