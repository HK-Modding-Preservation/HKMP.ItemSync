using System;
using System.Linq;
using HkmpItemSync.Client;
using HkmpItemSync.Shared;

namespace HkmpItemSync.UI
{
    public sealed partial class ItemSyncMenu
    {
        private SaveSyncMode? _presetMode;
        private byte[] _presetSave;
        private string _presetSource;

        private static string SaveLabel(SaveSyncMode mode) =>
            mode == SaveSyncMode.PersonalSave ? "Personal saves" : "Shared save";

        private void ClearPresetSave()
        {
            _presetMode = null;
            _presetSave = null;
            _presetSource = null;
        }

        private string SaveRestriction()
        {
            if (!_client.CanManageGlobalSaveSettings) return "Only hosts and admins can change saves.";
            if (_client.GlobalSaveSettings.SaveSyncModeAdminLocked && !_client.IsServerAdmin)
                return "The server admin has locked save settings.";
            if (!_client.CanPublishGlobalHostSave) return "Stop sync in all rooms to change saves.";
            return null;
        }

        private bool UsePersonalSaves()
        {
            var settings = _client.GlobalSaveSettings;
            settings.SaveSyncMode = SaveSyncMode.PersonalSave;
            return _client.UpdateGlobalSaveSettings(settings);
        }

        private void BuildGlobalSaveSettings()
        {
            var mode = _client.GlobalSaveSettings.SaveSyncMode;
            var personal = mode == SaveSyncMode.PersonalSave;
            var restriction = SaveRestriction();
            AddSectionHeader(_pauseContent, SaveLabel(mode));
            Hint(personal ? "Each player uses their own save." : "Players use the host’s save and keep individual checkpoints.");
            Rule(_pauseContent);
            Hint("Changes affect all rooms on this server.");
            if (restriction != null) Hint(restriction);
            Primary(_pauseContent, personal ? "Share a .dat file…" : "Replace shared save…", SelectHostSaveFile)
                .interactable = restriction == null;
            if (!personal)
                AddButton(_pauseContent, "Switch to personal saves", () => UsePersonalSaves(), 0f, 34f)
                    .interactable = restriction == null;
        }

        private void BuildPresets()
        {
            var settings = InRoom ? _client.CurrentRoom.Settings : _createSettings;
            var mode = _presetMode ?? (InRoom ? settings.SaveSyncMode : _client.GlobalSaveSettings.SaveSyncMode);
            if (!CanEdit) Hint("Stop sync before importing a preset.");
            Primary(_pauseContent, "Import preset…", ImportPreset).interactable = CanEdit;
            if (_presetMode.HasValue && !InRoom) Hint("Confirm the save after creating your room.");
            BuildPendingSave();
            Rule(_pauseContent);
            AddSectionHeader(_pauseContent, "Export");
            var shared = mode == SaveSyncMode.HostSharedSave;
            Hint(shared
                ? (_presetSave != null ? "Includes the imported save and mod data." :
                    "Includes the room save and mod data. If unavailable, choose a .dat file.")
                : "Personal saves stay private. Attach a .dat file to make a shared preset.");
            var actions = CreateHorizontal(_pauseContent, 36f);
            Primary(actions, shared ? "Export with save…" : "Export…", () => ExportPreset(settings, mode, false));
            AddButton(actions, "Use .dat…", () => ExportPreset(settings, SaveSyncMode.HostSharedSave, true), 106f, 36f);
        }

        private void ExportPreset(RoomSettingsDto settings, SaveSyncMode mode, bool chooseFile)
        {
            var copy = settings.Copy();
            copy.SaveSyncMode = mode;
            var archive = chooseFile ? null : _presetSave;
            if (mode == SaveSyncMode.HostSharedSave && archive == null)
            {
                var roomId = InRoom ? _client.CurrentRoom.RoomId : SaveProfileService.GlobalHostSaveRoomId;
                var slot = SessionSaveSlotService.GetActiveRoomProfileId(roomId);
                if (!chooseFile && slot >= 0 && SessionSaveSlotService.TryGetActiveSavePaths(slot, out var savePath, out _))
                {
                    if (!SaveProfileService.TryCaptureExternalArchive(savePath, slot, out archive, out var error))
                    {
                        SetStatus(error);
                        return;
                    }
                }
                else
                {
                    if (!TryChooseHostSaveFile(out var path)) return;
                    if (!SaveProfileService.TryCaptureExternalArchive(path, 0, out archive, out var error))
                    {
                        SetStatus(error);
                        return;
                    }
                }
            }
            if (!TryChooseFile("ItemSync room presets (*.json)\0*.json\0\0", "Save ItemSync preset",
                ".json", out var destination, _presetName)) return;
            _presetName = System.IO.Path.GetFileName(destination);
            _presetService.TryExportToFile(destination, copy, archive, out var message);
            SetStatus(message);
        }

        private void ImportPreset()
        {
            if (!CanEdit || !TryChoosePresetFile(out var path)) return;
            if (!_presetService.TryImportFromFile(path, out var imported, out var mode, out var archive, out var message))
            {
                SetStatus(message);
                return;
            }
            var current = InRoom ? _client.CurrentRoom.Settings : _client.GlobalSaveSettings;
            if (TeamLocked && (current.TeamLockEnabled != imported.TeamLockEnabled || current.LockedTeamId != imported.LockedTeamId))
            {
                SetStatus("This preset changes the locked team.");
                return;
            }
            if (imported.TeamLockEnabled && !HkmpItemSync.Teams.MoreTeamsCompatibility.GetAvailableTeams().Any(t => t.Id == imported.LockedTeamId))
            {
                SetStatus("The preset requires a team that is unavailable.");
                return;
            }
            imported.SaveSyncMode = current.SaveSyncMode;
            imported.SaveSyncModeAdminLocked = current.SaveSyncModeAdminLocked;
            imported.TeamLockAdminLocked = current.TeamLockAdminLocked;
            if (InRoom) _client.SendAction(RoomActionKind.UpdateSettings, settings: imported);
            else _createSettings = imported;
            ClearPresetSave();
            if (archive != null || mode.HasValue && mode.Value != current.SaveSyncMode)
            {
                _presetSave = archive;
                _presetMode = mode;
                _presetSource = System.IO.Path.GetFileNameWithoutExtension(path);
            }
            if (!InRoom || !_presetMode.HasValue) GoBack();
            SetStatus(message);
            _dirty = true;
        }

        private void BuildPendingSave()
        {
            if (!_presetMode.HasValue || !InRoom || !_client.CurrentRoom.CanManage) return;
            var restriction = SaveRestriction();
            var shared = _presetMode == SaveSyncMode.HostSharedSave;
            AddSectionHeader(_pauseContent, "Preset save");
            Hint(_presetSource + "  ·  " + SaveLabel(_presetMode.Value));
            Hint(restriction ?? (shared ? "Replace the save for all rooms on this server?"
                : "Switch all rooms to personal saves?"));
            var actions = CreateHorizontal(_pauseContent, 36f);
            Primary(actions, "Apply to all rooms", () =>
            {
                if (SaveRestriction() != null) return;
                var started = shared ? _client.PublishPresetSave(_presetSave) : UsePersonalSaves();
                if (started) ClearPresetSave();
                else SetStatus(_client.LastResult);
                _dirty = true;
            }).interactable = restriction == null;
            AddButton(actions, "Skip", () =>
            {
                ClearPresetSave();
                _dirty = true;
            }, 78f, 36f);
        }
    }
}
