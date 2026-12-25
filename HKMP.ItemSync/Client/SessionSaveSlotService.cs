using System;
using System.IO;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using HkmpItemSync.Diagnostics;
using HkmpItemSync.Shared;
using Modding;
using System.Collections.Generic;
using UnityEngine.SceneManagement;
namespace HkmpItemSync.Client
{
    internal static class SessionSaveSlotService
    {
        private const int RecordVersion = 1;
        private const int FirstSessionSlot = 5;
        private const int MaximumPhysicalSlot = 1000000;
        private const int MaximumRecordBytes = 16 * 1024;
        private const int MoreSavesSlotsPerPage = 4;
        private const int DefaultMoreSavesMaximumPages = 25;
        private const int CharmRefreshDelayFrames = 2;
        private const string MoreSavesComponentTypeName = "MoreSaves.MoreSavesComponent";
        private const string MoreSavesPageFieldName = "_currentPage";
        private const string MoreSavesMaximumPagesFieldName = "MAX_PAGE_LIMIT";

        private static readonly object Gate = new object();
        private static SessionSaveSlotRecord _activeRecord;
        private static bool _captureActive;
        private static bool _fileNameHookInstalled;
        private static bool _savegameLoadHookInstalled;
        private static bool _redirectObservedForCurrentActivation;
        private static bool _sessionLoaded;
        private static IDisposable _moddedPathHook;

        internal static bool IsRoomSaveLoaded(string roomId, int profileId)
        {
            lock (Gate)
            {
                return _sessionLoaded && _captureActive && _fileNameHookInstalled && _activeRecord != null &&
                    _activeRecord.RoomId == roomId && _activeRecord.ProfileId == profileId;
            }
        }
        private static object _moreSavesComponent;
        private static FieldInfo _moreSavesPageField;
        private static int _previousMoreSavesPage;
        private static bool _restoreMoreSavesPagePending;
        private static volatile PlayerData _loadedCharmData;
        internal static bool WaitingForInventory => _loadedCharmData != null;
        private static bool _refreshPersonalInventory;
        private static List<int> _loadedEquippedCharms;
        private static int _pendingCharmRefreshFrames;
        private static PlayerData _pendingGeoRefresh;

        public static bool TryReserveSlot(string roomId, int profileId, out string savePath, out string moddedPath, out string message)
        {
            savePath = string.Empty;
            moddedPath = string.Empty;
            message = string.Empty;
            if (!Guid.TryParseExact(roomId ?? string.Empty, "N", out _) || profileId < 0 || profileId > Identifier.MaximumProfileIndex)
            {
                message = "The room or personal save-profile reference is invalid.";
                return false;
            }

            var dataRoot = UnityEngine.Application.persistentDataPath;
            if (string.IsNullOrWhiteSpace(dataRoot))
            {
                message = "Hollow Knight's persistent save directory is unavailable.";
                return false;
            }

            var acquired = false;
            using var reservation = new System.Threading.Mutex(false, "HKMP.ItemSync.SaveSlotReservation");
            try
            {
                try { acquired = reservation.WaitOne(2000); }
                catch (System.Threading.AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("Another game instance is reserving a save slot. Retry the shared save.");
                lock (Gate)
                {
                    var recordPath = GetRecordPath(dataRoot, roomId, profileId);
                    var moreSavesInstalled = IsMoreSavesInstalled();
                    var visibleSlotLimit = moreSavesInstalled ? GetMoreSavesVisibleSlotLimit() : 0;
                    var record = ReadRecord(recordPath, roomId, profileId);

                    if (record == null)
                    {
                        var physicalSlot = moreSavesInstalled
                            ? FindFreePhysicalSlotFromEnd(dataRoot, visibleSlotLimit + 1)
                            : FindFreePhysicalSlot(dataRoot, FirstSessionSlot);
                        record = new SessionSaveSlotRecord
                        {
                            Version = RecordVersion,
                            RoomId = roomId,
                            ProfileId = profileId,
                            PhysicalSlot = physicalSlot,
                            CreatedUtcTicks = DateTime.UtcNow.Ticks,
                            UpdatedUtcTicks = DateTime.UtcNow.Ticks
                        };
                        WriteRecord(recordPath, record);
                    }
                    else if (moreSavesInstalled && record.PhysicalSlot <= visibleSlotLimit)
                    {
                        var oldSlot = record.PhysicalSlot;
                        var newSlot = FindFreePhysicalSlotFromEnd(dataRoot, visibleSlotLimit + 1);
                        CopyOwnedSlotFiles(dataRoot, oldSlot, newSlot);
                        var migrated = new SessionSaveSlotRecord
                        {
                            Version = RecordVersion,
                            RoomId = roomId,
                            ProfileId = profileId,
                            PhysicalSlot = newSlot,
                            LegacyPhysicalSlot = oldSlot,
                            CreatedUtcTicks = record.CreatedUtcTicks,
                            UpdatedUtcTicks = DateTime.UtcNow.Ticks
                        };
                        try
                        {
                            WriteRecord(recordPath, migrated);
                        }
                        catch
                        {
                            DeleteSlotFiles(dataRoot, newSlot);
                            throw;
                        }
                        record = migrated;
                    }

                    if (record.LegacyPhysicalSlot >= FirstSessionSlot && record.LegacyPhysicalSlot <= MaximumPhysicalSlot)
                    {
                        DeleteSlotFiles(dataRoot, record.LegacyPhysicalSlot);
                        record.LegacyPhysicalSlot = 0;
                    }

                    record.UpdatedUtcTicks = DateTime.UtcNow.Ticks;
                    WriteRecord(recordPath, record);
                    savePath = GetSavePath(dataRoot, record.PhysicalSlot);
                    moddedPath = GetModdedPath(dataRoot, record.PhysicalSlot);
                    ItemSyncDiagnostics.Record("SAVE.SLOT", "SESSION_SLOT_RESERVED",
                        "room=" + roomId + "; profile=" + profileId + "; physicalSlot=" + record.PhysicalSlot + "; moreSaves=" + moreSavesInstalled);
                    return true;
                }
            }
            catch (Exception exception)
            {
                savePath = string.Empty;
                moddedPath = string.Empty;
                message = "Could not reserve a hidden ItemSync session save slot: " + exception.GetBaseException().Message;
                ItemSyncDiagnostics.Warn(message);
                return false;
            }
            finally
            {
                if (acquired) reservation.ReleaseMutex();
            }
        }

        public static bool TryGetActiveSavePaths(int profileId, out string savePath, out string moddedPath)
        {
            savePath = string.Empty;
            moddedPath = string.Empty;
            lock (Gate)
            {
                if (!_captureActive || _activeRecord == null || _activeRecord.ProfileId != profileId || profileId < 0 || profileId > Identifier.MaximumProfileIndex)
                    return false;

                var dataRoot = UnityEngine.Application.persistentDataPath;
                if (string.IsNullOrWhiteSpace(dataRoot)) return false;
                savePath = GetSavePath(dataRoot, _activeRecord.PhysicalSlot);
                moddedPath = GetModdedPath(dataRoot, _activeRecord.PhysicalSlot);
                return true;
            }
        }

        internal static int GetActiveRoomProfileId(string roomId)
        {
            lock (Gate)
            {
                return _captureActive && _activeRecord != null && string.Equals(_activeRecord.RoomId, roomId, StringComparison.Ordinal)
                    ? _activeRecord.ProfileId
                    : -1;
            }
        }

        public static bool TryActivate(string roomId, int profileId, out string message)
        {
            message = string.Empty;
            if (!Guid.TryParseExact(roomId ?? string.Empty, "N", out _) || profileId < 0 || profileId > Identifier.MaximumProfileIndex)
            {
                message = "The shared-save session slot reference is invalid.";
                return false;
            }

            try
            {
                lock (Gate)
                {
                    var dataRoot = UnityEngine.Application.persistentDataPath;
                    if (string.IsNullOrWhiteSpace(dataRoot))
                        throw new InvalidOperationException("Hollow Knight's persistent save directory is unavailable.");

                    var record = ReadRecord(GetRecordPath(dataRoot, roomId, profileId), roomId, profileId);
                    if (record == null)
                        throw new InvalidDataException("The reserved session save-slot record is missing or invalid.");

                    var savePath = GetSavePath(dataRoot, record.PhysicalSlot);
                    if (!File.Exists(savePath) || new FileInfo(savePath).Length <= 0)
                        throw new InvalidDataException("The reserved session save file is missing or empty.");

                    DeactivateFileNameHook();
                    CancelPendingCharmRefresh();
                    RestoreMoreSavesPage();
                    _activeRecord = record;
                    _captureActive = true;
                    RoundsCharmCompatibility.EnterSharedSlot();
                    SetMoreSavesPage(profileId, true);

                    EnsureFileNameHookIsLast();
                    EnsureSavegameLoadHookInstalled();
                    _sessionLoaded = false;
                    _redirectObservedForCurrentActivation = false;
                    ItemSyncDiagnostics.Record("SAVE.SLOT", "SESSION_SLOT_ACTIVATED",
                        "room=" + roomId + "; profile=" + profileId + "; physicalSlot=" + record.PhysicalSlot);
                    return true;
                }
            }
            catch (Exception exception)
            {
                CompletePersonalRestore();
                message = "Could not activate the hidden ItemSync session save slot: " + exception.GetBaseException().Message;
                ItemSyncDiagnostics.Warn(message);
                return false;
            }
        }

        public static bool TryEnsureActiveRedirect(out string message)
        {
            message = string.Empty;
            lock (Gate)
            {
                if (!_captureActive || _activeRecord == null)
                {
                    message = "The ItemSync session save slot is not active.";
                    return false;
                }

                try
                {
                    EnsureFileNameHookIsLast();
                    EnsureSavegameLoadHookInstalled();
                    _sessionLoaded = false;
                    _redirectObservedForCurrentActivation = false;
                    ItemSyncDiagnostics.Record("SAVE.SLOT", "SESSION_SLOT_REDIRECT_REASSERTED",
                        "room=" + _activeRecord.RoomId + "; profile=" + _activeRecord.ProfileId +
                        "; physicalSlot=" + _activeRecord.PhysicalSlot +
                        "; file=" + GetSaveFileName(_activeRecord.PhysicalSlot));
                    return true;
                }
                catch (Exception exception)
                {
                    message = "Could not reassert the hidden ItemSync save-slot redirect: " + exception.GetBaseException().Message;
                    ItemSyncDiagnostics.Warn(message);
                    return false;
                }
            }
        }

        public static void DeactivateForTitle()
        {
            lock (Gate)
            {
                DeactivateFileNameHook();
                DeactivateSavegameLoadHook();
                CancelPendingCharmRefresh();
                RestoreMoreSavesPage();
            }
        }

        public static void CompletePersonalRestore()
        {
            lock (Gate)
            {
                DeactivateFileNameHook();
                DeactivateSavegameLoadHook();
                CancelPendingCharmRefresh();
                RestoreMoreSavesPage();
                _activeRecord = null;
                _captureActive = false;
            }
        }

        private static void OnActiveSceneChanged(Scene from, Scene to)
        {
            if (string.Equals(to.name, "Menu_Title", StringComparison.Ordinal))
                DeactivateForTitle();
        }

        private static string GetRedirectedSaveFileName(int requestedSlot)
        {
            lock (Gate)
            {
                if (_activeRecord != null && _captureActive)
                {
                    var redirectedFileName = GetSaveFileName(_activeRecord.PhysicalSlot);
                    if (!_redirectObservedForCurrentActivation)
                    {
                        _redirectObservedForCurrentActivation = true;
                        ItemSyncDiagnostics.Record("SAVE.SLOT", "SESSION_SLOT_FILE_NAME_REDIRECTED",
                            "requestedSlot=" + requestedSlot + "; room=" + _activeRecord.RoomId +
                            "; profile=" + _activeRecord.ProfileId + "; physicalSlot=" + _activeRecord.PhysicalSlot +
                            "; file=" + redirectedFileName);
                    }
                    return redirectedFileName;
                }

                if (!IsMoreSavesInstalled())
                    return GetSaveFileName(Math.Max(1, requestedSlot));

                var page = GetCurrentMoreSavesPage();
                var slotWithinPage = requestedSlot % MoreSavesSlotsPerPage;
                if (slotWithinPage == 0) slotWithinPage = MoreSavesSlotsPerPage;
                var resolvedSlot = (long)page * MoreSavesSlotsPerPage + slotWithinPage;
                if (resolvedSlot < FirstSessionSlot || resolvedSlot > MaximumPhysicalSlot)
                    resolvedSlot = Math.Max(1, requestedSlot);
                return GetSaveFileName((int)resolvedSlot);
            }
        }

        private static string GetSaveFileName(int physicalSlot)
        {
            return "user" + physicalSlot.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".dat";
        }

        private static int GetCurrentMoreSavesPage()
        {
            try
            {
                var componentType = FindMoreSavesComponentType();
                if (componentType == null) return 0;
                var pageField = FindMoreSavesPageField(componentType);
                if (pageField == null || pageField.FieldType != typeof(int)) return 0;
                var pageOwner = pageField.IsStatic ? null : UnityEngine.Object.FindObjectOfType(componentType);
                if (!pageField.IsStatic && pageOwner == null) return 0;
                return Math.Max(0, (int)pageField.GetValue(pageOwner));
            }
            catch
            {
                return 0;
            }
        }
        private static string SessionModdedPath(Func<int, string> original, int slot)
        {
            lock (Gate)
            {
                if (_fileNameHookInstalled && _captureActive && _activeRecord != null)
                    return GetModdedPath(UnityEngine.Application.persistentDataPath, _activeRecord.PhysicalSlot);
            }
            return original(slot);
        }

        private static void EnsureFileNameHookIsLast()
        {
            if (_moddedPathHook == null)
            {
                var method = typeof(GameManager).GetMethod("ModdedSavePath", BindingFlags.Static | BindingFlags.NonPublic |
                    BindingFlags.Public, null, new[] { typeof(int) }, null);
                if (method == null) throw new MissingMethodException("GameManager.ModdedSavePath");
                var hook = Type.GetType("MonoMod.RuntimeDetour.Hook, MonoMod.RuntimeDetour", true);
                var handler = new Func<Func<int, string>, int, string>(SessionModdedPath);
                _moddedPathHook = (IDisposable)Activator.CreateInstance(hook, method, handler);
            }
            ModHooks.GetSaveFileNameHook -= GetRedirectedSaveFileName;
            ModHooks.GetSaveFileNameHook += GetRedirectedSaveFileName;
            _fileNameHookInstalled = true;
        }

        private static void EnsureSavegameLoadHookInstalled()
        {
            if (_savegameLoadHookInstalled) return;
            On.InvCharmBackboard.OnEnable += OnCharmBackboardEnabled;
            ModHooks.AfterSavegameLoadHook -= OnSavegameLoaded;
            ModHooks.AfterSavegameLoadHook += OnSavegameLoaded;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnActiveSceneChanged;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnActiveSceneChanged;
            _savegameLoadHookInstalled = true;
        }

        private static void OnCharmBackboardEnabled(On.InvCharmBackboard.orig_OnEnable original, InvCharmBackboard board)
        {
            original(board);
            if (_sessionLoaded && PlayerData.instance != null) RefreshCharmIcon(board, PlayerData.instance);
        }

        private static void RefreshCharmIcon(InvCharmBackboard board, PlayerData data)
        {
            if (board == null || board.charmObject == null || board.charmNum < 1 || board.charmNum > 40 ||
                string.IsNullOrEmpty(board.gotCharmString)) return;
            var owned = data.GetBool(board.gotCharmString);
            if (board.charmObject.activeSelf != owned) board.charmObject.SetActive(owned);
            if (!owned && board.newOrb != null) board.newOrb.SetActive(false);
        }

        private static void OnSavegameLoaded(SaveGameData save)
        {
            lock (Gate)
            {
                var loadedData = save?.playerData;
                if (_activeRecord == null || !_captureActive || !_redirectObservedForCurrentActivation || loadedData == null)
                    return;

                _sessionLoaded = true;
                _loadedCharmData = loadedData;
                _refreshPersonalInventory = true;
                _loadedEquippedCharms = new List<int>();
                foreach (var id in loadedData.equippedCharms ?? new List<int>())
                {
                    if (id <= 0 || _loadedEquippedCharms.Contains(id)) continue;
                    if (id > 40 || IsEquipped(loadedData, id)) _loadedEquippedCharms.Add(id);
                }
                for (var id = 1; id <= 40; id++)
                    if (IsEquipped(loadedData, id) && !_loadedEquippedCharms.Contains(id)) _loadedEquippedCharms.Add(id);
                RestoreEquipment(loadedData, _loadedEquippedCharms);
                _pendingCharmRefreshFrames = CharmRefreshDelayFrames;
            }
        }

        private static void CancelPendingCharmRefresh()
        {
            _loadedCharmData = null;
            _loadedEquippedCharms = null;
            _pendingCharmRefreshFrames = 0;
        }

        internal static void QueueGeoRefresh(PlayerData data)
        {
            _pendingGeoRefresh = data;
        }

        internal static void TickCharmRefresh()
        {
            if (_pendingGeoRefresh != null && HeroController.instance != null)
            {
                var data = _pendingGeoRefresh;
                _pendingGeoRefresh = null;
                if (ReferenceEquals(data, PlayerData.instance))
                {
                    var counter = HeroController.instance.geoCounter;
                    if (counter != null && counter.geoTextMesh != null)
                    {
                        counter.playerData = data;
                        counter.NewSceneRefresh();
                    }
                }
            }
            if (_loadedCharmData == null) return;
            HeroController hero;
            PlayerData playerData;
            List<int> equipped;
            lock (Gate)
            {
                if (_loadedCharmData == null || !_captureActive || _activeRecord == null)
                {
                    CancelPendingCharmRefresh();
                    return;
                }

                hero = HeroController.instance;
                playerData = PlayerData.instance;
                if (SaveProfileService.IsOnTitleScene || hero == null || playerData == null) return;
                if (!ReferenceEquals(playerData, _loadedCharmData))
                {
                    CancelPendingCharmRefresh();
                    return;
                }

                if (_pendingCharmRefreshFrames > 0)
                {
                    _pendingCharmRefreshFrames--;
                    return;
                }

                equipped = _loadedEquippedCharms;
                CancelPendingCharmRefresh();
            }
            try
            {
                hero.playerData = playerData;
                RestoreEquipment(playerData, equipped);
                RefreshInventoryData(playerData);
                hero.CharmUpdate();
                PlayMakerFSM.BroadcastEvent("CHARM INDICATOR CHECK");
                PlayMakerFSM.BroadcastEvent("CHARM EQUIP CHECK");
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not refresh equipped charms: " + exception.GetBaseException().Message);
            }
        }

        private static bool IsEquipped(PlayerData data, int id)
        {
            return data.GetBoolInternal("gotCharm_" + id) && data.GetBoolInternal("equippedCharm_" + id);
        }

        private static void RestoreEquipment(PlayerData data, List<int> equipped)
        {
            data.equippedCharms ??= new List<int>();
            data.equippedCharms.Clear();
            data.equippedCharms.AddRange(equipped);
            for (var id = 1; id <= 40; id++) data.SetBoolInternal("equippedCharm_" + id, equipped.Contains(id));
            if (equipped.Exists(id => id > 40)) return;
            var cost = 0;
            foreach (var id in equipped) cost += data.GetIntInternal("charmCost_" + id);
            data.charmSlotsFilled = cost;
            data.overcharmed = cost > data.charmSlots;
        }

        internal static void RefreshPersonalInventory()
        {
            lock (Gate)
            {
                if (!_refreshPersonalInventory || _fileNameHookInstalled || PlayerData.instance == null) return;
                _refreshPersonalInventory = false;
            }
            try
            {
                RefreshInventoryData(PlayerData.instance);
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not rebind the personal inventory: " + exception.GetBaseException().Message);
            }
        }

        private static void RefreshGeo(PlayerData data)
        {
            foreach (var counter in UnityEngine.Resources.FindObjectsOfTypeAll<GeoCounter>())
            {
                if (counter == null || !counter.gameObject.scene.isLoaded) continue;
                counter.playerData = data;
                if (counter.geoTextMesh != null) counter.NewSceneRefresh();
            }
        }

        private static void RefreshInventoryData(PlayerData data)
        {
            RebindInventory<InvItemDisplay>(data, "playerData");
            RebindInventory<DisplayItemAmount>(data, "playerData");
            RebindInventory<InvNailArtBackboard>(data, "playerData");
            RebindInventory<InvNailSprite>(data, "playerData");
            RebindInventory<InvRelicBackboard>(data, "playerData");
            RebindInventory<InvVesselFragments>(data, "playerData");
            RefreshGeo(data);
            RebindInventory<InvCharmBackboard>(data, "playerData");
            RebindInventory<CharmIconList>(data, "playerData");
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var type = typeof(BuildEquippedCharms);
            var rebuild = type.GetMethod("BuildCharmList", flags);
            var owner = type.GetField("pd", flags);
            foreach (var view in UnityEngine.Resources.FindObjectsOfTypeAll<BuildEquippedCharms>())
            {
                if (view == null || !view.gameObject.scene.isLoaded) continue;
                owner?.SetValue(view, data);
                view.equippedCharms = data.equippedCharms;
                view.charmSlots = data.charmSlots;
                view.charmSlotsFilled = data.charmSlotsFilled;
                if (view.charmsFolder != null)
                {
                    foreach (UnityEngine.Transform child in view.charmsFolder.transform)
                    {
                        var icon = child.gameObject;
                        if (icon == view.nextDot || view.gameObjectList?.Contains(icon) == true) continue;
                        if (view.instanceList?.Contains(icon) != true && !int.TryParse(icon.name, out _)) continue;
                        icon.SetActive(false);
                        UnityEngine.Object.Destroy(icon);
                    }
                }
                view.instanceList?.Clear();
                if (view.isActiveAndEnabled) rebuild?.Invoke(view, null);
            }
        }

        private static void RebindInventory<T>(PlayerData data, string fieldName) where T : UnityEngine.Component
        {
            var field = typeof(T).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (field == null) return;
            foreach (var view in UnityEngine.Resources.FindObjectsOfTypeAll<T>())
            {
                if (view == null || !view.gameObject.scene.isLoaded) continue;
                field.SetValue(view, data);
                if (view is InvCharmBackboard board) RefreshCharmIcon(board, data);
                if (view is InvItemDisplay icon && icon.isActiveAndEnabled && !string.IsNullOrEmpty(icon.playerDataBool))
                {
                    var renderer = icon.GetComponent<UnityEngine.SpriteRenderer>();
                    if (renderer != null) renderer.sprite = data.GetBool(icon.playerDataBool) ? icon.activeSprite : icon.inactiveSprite;
                }
            }
        }

        private static void DeactivateSavegameLoadHook()
        {
            if (!_savegameLoadHookInstalled) return;
            try
            {
                UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnActiveSceneChanged;
                ModHooks.AfterSavegameLoadHook -= OnSavegameLoaded;
                On.InvCharmBackboard.OnEnable -= OnCharmBackboardEnabled;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not disable the session save-load diagnostic hook: " + exception.GetBaseException().Message);
            }
            _savegameLoadHookInstalled = false;
        }

        private static void DeactivateFileNameHook()
        {
            RoundsCharmCompatibility.ExitSharedSlot();
            _pendingGeoRefresh = null;
            _sessionLoaded = false;
            _redirectObservedForCurrentActivation = false;
            try
            {
                _moddedPathHook?.Dispose();
                _moddedPathHook = null;
            }
            catch (Exception error)
            {
                ItemSyncDiagnostics.Warn("Could not detach the mod data redirect: " + error.GetBaseException().Message);
            }
            if (!_fileNameHookInstalled) return;
            try
            {
                ModHooks.GetSaveFileNameHook -= GetRedirectedSaveFileName;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not disable the session save-file redirect: " + exception.GetBaseException().Message);
            }
            _fileNameHookInstalled = false;
        }

        internal static void SelectPersonalPage(int profileId)
        {
            SetMoreSavesPage(profileId, false);
        }

        private static void SetMoreSavesPage(int profileId, bool temporary)
        {
            _moreSavesComponent = null;
            _moreSavesPageField = null;
            _restoreMoreSavesPagePending = false;
            try
            {
                var componentType = FindMoreSavesComponentType();
                if (componentType == null)
                {
                    if (profileId >= MoreSavesSlotsPerPage)
                        throw new InvalidOperationException("MoreSaves is required for this slot.");
                    return;
                }
                var pageField = FindMoreSavesPageField(componentType);
                if (pageField == null || pageField.FieldType != typeof(int))
                    throw new MissingFieldException(componentType.FullName, MoreSavesPageFieldName);
                var pageOwner = pageField.IsStatic ? null : UnityEngine.Object.FindObjectOfType(componentType);
                if (!pageField.IsStatic && pageOwner == null)
                    throw new InvalidOperationException("The MoreSaves menu is not ready.");

                _moreSavesComponent = pageOwner;
                _moreSavesPageField = pageField;
                _previousMoreSavesPage = (int)pageField.GetValue(pageOwner);
                _restoreMoreSavesPagePending = temporary;
                pageField.SetValue(pageOwner, profileId / MoreSavesSlotsPerPage);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Could not select the MoreSaves page.", exception);
            }
        }

        private static void RestoreMoreSavesPage()
        {
            if (!_restoreMoreSavesPagePending || _moreSavesPageField == null) return;
            try
            {
                var pageOwner = _moreSavesPageField.IsStatic ? null : _moreSavesComponent;
                if (_moreSavesPageField.IsStatic || pageOwner is UnityEngine.Object unityObject && unityObject != null)
                    _moreSavesPageField.SetValue(pageOwner, _previousMoreSavesPage);
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not restore the MoreSaves page after leaving a shared session: " + exception.GetBaseException().Message);
            }
            finally
            {
                _moreSavesComponent = null;
                _moreSavesPageField = null;
                _restoreMoreSavesPagePending = false;
            }
        }

        private static bool IsMoreSavesInstalled()
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    if (string.Equals(assembly.GetName().Name, "MoreSaves", StringComparison.OrdinalIgnoreCase) ||
                        assembly.GetType("MoreSaves.MoreSaves", false) != null ||
                        assembly.GetType(MoreSavesComponentTypeName, false) != null)
                        return true;
                }
                catch
                {
                }
            }
            return false;
        }

        private static Type FindMoreSavesComponentType()
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var componentType = assembly.GetType(MoreSavesComponentTypeName, false);
                    if (componentType != null) return componentType;
                }
                catch
                {
                }
            }
            return null;
        }

        private static FieldInfo FindMoreSavesPageField(Type componentType)
        {
            return componentType == null
                ? null
                : componentType.GetField(MoreSavesPageFieldName,
                    BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        }

        private static int GetMoreSavesVisibleSlotLimit()
        {
            var maximumPages = DefaultMoreSavesMaximumPages;
            var componentType = FindMoreSavesComponentType();
            if (componentType != null)
            {
                var maximumPagesField = componentType.GetField(MoreSavesMaximumPagesFieldName,
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (maximumPagesField != null && maximumPagesField.FieldType == typeof(int) && maximumPagesField.IsLiteral)
                {
                    try
                    {
                        maximumPages = Convert.ToInt32(maximumPagesField.GetRawConstantValue(),
                            System.Globalization.CultureInfo.InvariantCulture);
                    }
                    catch
                    {
                        maximumPages = DefaultMoreSavesMaximumPages;
                    }
                }
            }

            var visibleSlots = (long)Math.Max(1, maximumPages) * MoreSavesSlotsPerPage;
            return visibleSlots >= MaximumPhysicalSlot ? MaximumPhysicalSlot : (int)visibleSlots;
        }

        private static int FindFreePhysicalSlot(string dataRoot, int firstCandidate)
        {
            var candidate = Math.Max(FirstSessionSlot, firstCandidate);
            var reservedSlots = GetReservedPhysicalSlots(dataRoot);
            while (candidate <= MaximumPhysicalSlot)
            {
                if (!reservedSlots.Contains(candidate) && !HasSlotArtifacts(dataRoot, candidate)) return candidate;
                candidate++;
            }
            throw new IOException("No free hidden Hollow Knight save slot remains in the supported range.");
        }

        private static int FindFreePhysicalSlotFromEnd(string dataRoot, int minimumCandidate)
        {
            var minimum = Math.Max(FirstSessionSlot, minimumCandidate);
            var reservedSlots = GetReservedPhysicalSlots(dataRoot);
            for (var candidate = MaximumPhysicalSlot; candidate >= minimum; candidate--)
            {
                if (!reservedSlots.Contains(candidate) && !HasSlotArtifacts(dataRoot, candidate)) return candidate;
            }
            throw new IOException("No free hidden Hollow Knight save slot remains beyond the visible MoreSaves pages.");
        }

        private static System.Collections.Generic.HashSet<int> GetReservedPhysicalSlots(string dataRoot)
        {
            var reservedSlots = new System.Collections.Generic.HashSet<int>();
            var recordsDirectory = Path.Combine(dataRoot, "HKMP.ItemSync", "SaveSlots");
            if (!Directory.Exists(recordsDirectory)) return reservedSlots;

            foreach (var recordPath in Directory.GetFiles(recordsDirectory, "session-*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(recordPath);
                    if (!info.Exists || info.Length <= 0 || info.Length > MaximumRecordBytes) continue;
                    var record = JsonConvert.DeserializeObject<SessionSaveSlotRecord>(File.ReadAllText(recordPath, Encoding.UTF8));
                    if (record == null || record.Version != RecordVersion ||
                        !Guid.TryParseExact(record.RoomId ?? string.Empty, "N", out _) ||
                        record.ProfileId < 0 || record.ProfileId > Identifier.MaximumProfileIndex ||
                        record.PhysicalSlot < FirstSessionSlot || record.PhysicalSlot > MaximumPhysicalSlot)
                        continue;
                    reservedSlots.Add(record.PhysicalSlot);
                    if (record.LegacyPhysicalSlot >= FirstSessionSlot && record.LegacyPhysicalSlot <= MaximumPhysicalSlot)
                        reservedSlots.Add(record.LegacyPhysicalSlot);
                }
                catch
                {
                }
            }
            return reservedSlots;
        }

        private static bool HasSlotArtifacts(string dataRoot, int physicalSlot)
        {
            var savePath = GetSavePath(dataRoot, physicalSlot);
            var moddedPath = GetModdedPath(dataRoot, physicalSlot);
            return File.Exists(savePath) || File.Exists(moddedPath) ||
                File.Exists(savePath + ".protecc") ||
                File.Exists(savePath + ".itemsync.tmp") ||
                File.Exists(savePath + ".itemsync.rollback") ||
                File.Exists(moddedPath + ".itemsync.tmp") ||
                File.Exists(moddedPath + ".itemsync.rollback") ||
                File.Exists(savePath + ".itemsync-migrate.tmp") ||
                File.Exists(moddedPath + ".itemsync-migrate.tmp");
        }

        private static void CopyOwnedSlotFiles(string dataRoot, int sourceSlot, int destinationSlot)
        {
            if (HasSlotArtifacts(dataRoot, destinationSlot))
                throw new IOException("The destination save slot became occupied during MoreSaves migration.");

            var copied = new System.Collections.Generic.List<string>();
            try
            {
                CopySlotFile(GetSavePath(dataRoot, sourceSlot), GetSavePath(dataRoot, destinationSlot), copied);
                CopySlotFile(GetModdedPath(dataRoot, sourceSlot), GetModdedPath(dataRoot, destinationSlot), copied);
            }
            catch
            {
                foreach (var path in copied)
                {
                    try { if (File.Exists(path)) File.Delete(path); }
                    catch { }
                }
                throw;
            }
        }

        private static void CopySlotFile(string sourcePath, string destinationPath, System.Collections.Generic.ICollection<string> copied)
        {
            if (!File.Exists(sourcePath)) return;
            var temporaryPath = destinationPath + ".itemsync-migrate.tmp";
            try
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                File.Copy(sourcePath, temporaryPath, false);
                File.Move(temporaryPath, destinationPath);
                copied.Add(destinationPath);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
        }

        private static void DeleteSlotFiles(string dataRoot, int physicalSlot)
        {
            var savePath = GetSavePath(dataRoot, physicalSlot);
            var moddedPath = GetModdedPath(dataRoot, physicalSlot);
            if (File.Exists(savePath)) File.Delete(savePath);
            if (File.Exists(moddedPath)) File.Delete(moddedPath);
            var cleanupPaths = new[]
            {
                savePath + ".protecc",
                savePath + ".itemsync.tmp",
                savePath + ".itemsync.rollback",
                moddedPath + ".itemsync.tmp",
                moddedPath + ".itemsync.rollback",
                savePath + ".itemsync-migrate.tmp",
                moddedPath + ".itemsync-migrate.tmp"
            };
            foreach (var path in cleanupPaths)
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        private static SessionSaveSlotRecord ReadRecord(string path, string roomId, int profileId)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0 || info.Length > MaximumRecordBytes) return null;
                var record = JsonConvert.DeserializeObject<SessionSaveSlotRecord>(File.ReadAllText(path, Encoding.UTF8));
                if (record == null || record.Version != RecordVersion ||
                    !string.Equals(record.RoomId, roomId, StringComparison.Ordinal) ||
                    record.ProfileId != profileId || record.PhysicalSlot < FirstSessionSlot ||
                    record.PhysicalSlot > MaximumPhysicalSlot || record.PhysicalSlot == record.LegacyPhysicalSlot)
                    return null;
                return record;
            }
            catch
            {
                return null;
            }
        }

        private static void WriteRecord(string path, SessionSaveSlotRecord record)
        {
            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(directory)) throw new IOException("The save-slot metadata directory is invalid.");
            Directory.CreateDirectory(directory);
            Shared.AtomicFile.Write(path, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(record, Formatting.Indented)));
        }

        private static string GetRecordPath(string dataRoot, string roomId, int profileId)
        {
            return Path.Combine(dataRoot, "HKMP.ItemSync", "SaveSlots",
                "session-" + roomId + "-" + profileId.ToString(System.Globalization.CultureInfo.InvariantCulture) + SessionRecoveryStore.InstanceSuffix + ".json");
        }

        private static string GetSavePath(string dataRoot, int physicalSlot)
        {
            return Path.Combine(dataRoot, "user" + physicalSlot.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".dat");
        }

        private static string GetModdedPath(string dataRoot, int physicalSlot)
        {
            return Path.Combine(dataRoot, "user" + physicalSlot.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".modded.json");
        }

        private sealed class SessionSaveSlotRecord
        {
            public int Version { get; set; }
            public string RoomId { get; set; }
            public int ProfileId { get; set; }
            public int PhysicalSlot { get; set; }
            public int LegacyPhysicalSlot { get; set; }
            public long CreatedUtcTicks { get; set; }
            public long UpdatedUtcTicks { get; set; }
        }
    }
}
