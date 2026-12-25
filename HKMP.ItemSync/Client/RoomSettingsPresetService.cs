using System;
using System.IO;
using System.Linq;
using HkmpItemSync.Shared;
using Newtonsoft.Json;

namespace HkmpItemSync.Client
{
    internal sealed class RoomSettingsPresetSettings
    {
        public InitialProgressPolicy InitialProgress { get; set; }
        public bool Items { get; set; } = true;
        public bool Collectibles { get; set; } = true;
        public bool Switches { get; set; } = true;
        public bool Breakables { get; set; } = true;
        public bool Doors { get; set; } = true;
        public bool Bosses { get; set; } = true;
        public bool Transitions { get; set; } = true;
        public bool WorldProgress { get; set; } = true;
        public bool ItemChangerVisit { get; set; } = true;
        public int MaxPlayers { get; set; } = 8;
        public bool TeamLockEnabled { get; set; }
        public byte LockedTeamId { get; set; }
        public bool ItemsDetail { get; set; } = true;
        public bool Charms { get; set; } = true;
        public bool Skills { get; set; } = true;
        public bool KeysAndRelics { get; set; } = true;
        public bool Geo { get; set; } = true;
        public bool GrubsAndEssence { get; set; } = true;
        public bool GrubRewards { get; set; } = true;
        public bool BreakableWalls { get; set; } = true;
        public bool LeversAndSwitches { get; set; } = true;
        public bool DoorsAndGates { get; set; } = true;
        public bool DreamersAndWorldEvents { get; set; } = true;
        public bool MapVisits { get; set; } = true;
    }

    internal sealed class RoomSettingsPresetDocument
    {
        public int Version { get; set; }
        public SaveSyncMode? SaveMode { get; set; }
        public byte[] HostSave { get; set; }
        public string Name { get; set; } = string.Empty;
        public RoomSettingsPresetSettings Settings { get; set; }
    }

    internal sealed class RoomSettingsPresetService
    {
        private const int MaximumPresetCount = 50;
        private const int MaximumPresetBytes = 12 * 1024 * 1024;
        private readonly string _directory;
        private readonly JsonSerializerSettings _jsonSettings = new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.None,
            MissingMemberHandling = MissingMemberHandling.Ignore,
            ObjectCreationHandling = ObjectCreationHandling.Replace
        };

        public RoomSettingsPresetService(string rootDirectory)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory)) throw new ArgumentException("A preset root directory is required.", nameof(rootDirectory));
            _directory = Path.Combine(rootDirectory, "HKMP.ItemSync", "Presets");
        }

        public bool TryExport(string name, RoomSettingsDto settings, out string message)
        {
            return TryExport(name, settings, null, out message);
        }

        internal bool TryExport(string name, RoomSettingsDto settings, byte[] hostSave, out string message)
        {
            message = string.Empty;
            var normalizedName = (name ?? string.Empty).Trim();
            if (!IsValidName(normalizedName))
            {
                message = "Preset name must be 1–32 letters, digits, spaces, hyphens or underscores.";
                return false;
            }
            if (settings == null)
            {
                message = "There are no room settings to export.";
                return false;
            }

            try
            {
                Directory.CreateDirectory(_directory);
                var path = GetPath(normalizedName);
                if (!File.Exists(path) && Directory.GetFiles(_directory, "*.json").Length >= MaximumPresetCount)
                {
                    message = "The preset limit has been reached. Remove an existing preset before exporting another.";
                    return false;
                }

                return TryExportToFile(path, settings, hostSave, out message);
            }
            catch (Exception exception)
            {
                message = "Could not export the preset: " + exception.GetBaseException().Message;
                return false;
            }
        }

        internal bool TryExportToFile(string path, RoomSettingsDto settings, byte[] hostSave, out string message)
        {
            message = "Choose a .json file for the preset.";
            if (settings == null || string.IsNullOrWhiteSpace(path) ||
                !string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)) return false;
            if (!ValidateSave(settings.SaveSyncMode, hostSave, out message)) return false;
            string temporary = null;
            try
            {
                var destination = Path.GetFullPath(path);
                var document = new RoomSettingsPresetDocument
                {
                    Version = 4,
                    SaveMode = settings.SaveSyncMode,
                    HostSave = hostSave,
                    Name = Path.GetFileNameWithoutExtension(destination),
                    Settings = ToPresetSettings(settings)
                };
                var bytes = System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(document, Formatting.Indented, _jsonSettings));
                if (bytes.Length > MaximumPresetBytes)
                {
                    message = "The preset exceeds the allowed file size.";
                    return false;
                }

                var candidate = Path.Combine(Path.GetDirectoryName(destination), Path.GetRandomFileName());
                using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    temporary = candidate;
                    output.Write(bytes, 0, bytes.Length);
                }
                if (File.Exists(destination)) File.Replace(temporary, destination, null, true);
                else File.Move(temporary, destination);
                temporary = null;
                message = "Exported " + Path.GetFileName(destination) + ".";
                return true;
            }
            catch (Exception exception)
            {
                message = "Could not export the preset: " + exception.GetBaseException().Message;
                return false;
            }
            finally
            {
                if (temporary != null) AtomicFile.TryDelete(temporary);
            }
        }

        public bool TryImportFromFile(string presetPath, out RoomSettingsDto settings, out string message)
        {
            return TryImportFromFile(presetPath, out settings, out _, out _, out message);
        }

        internal bool TryImportFromFile(string presetPath, out RoomSettingsDto settings,
            out SaveSyncMode? mode, out byte[] hostSave, out string message)
        {
            settings = null;
            mode = null;
            hostSave = null;
            message = string.Empty;
            if (string.IsNullOrWhiteSpace(presetPath) ||
                !string.Equals(Path.GetExtension(presetPath), ".json", StringComparison.OrdinalIgnoreCase))
            {
                message = "Select an ItemSync room preset file (.json).";
                return false;
            }

            try
            {
                var fullPresetPath = Path.GetFullPath(presetPath);
                if (!File.Exists(fullPresetPath))
                {
                    message = "The selected preset file does not exist.";
                    return false;
                }
                var info = new FileInfo(fullPresetPath);
                if (info.Length <= 0 || info.Length > MaximumPresetBytes)
                {
                    message = "The preset file is empty or exceeds the size limit.";
                    return false;
                }

                var document = JsonConvert.DeserializeObject<RoomSettingsPresetDocument>(File.ReadAllText(fullPresetPath), _jsonSettings);
                if (document == null || document.Version < 1 || document.Version > 4 || document.Settings == null)
                {
                    message = "The preset format is not supported or the file is damaged.";
                    return false;
                }

                if (document.Version == 4)
                {
                    if (!ValidateSave(document.SaveMode, document.HostSave, out message)) return false;
                    mode = document.SaveMode;
                    hostSave = document.HostSave;
                }
                settings = FromPresetSettings(document.Settings);
                if (mode.HasValue) settings.SaveSyncMode = mode.Value;
                message = mode.HasValue ? "Preset loaded." : "Legacy preset loaded. Save settings are unchanged.";
                return true;
            }
            catch (Exception exception)
            {
                settings = null;
                message = "Could not import the preset: " + exception.GetBaseException().Message;
                return false;
            }
        }

        private static bool ValidateSave(SaveSyncMode? mode, byte[] archive, out string message)
        {
            message = string.Empty;
            if (mode == SaveSyncMode.PersonalSave && archive == null) return true;
            if (mode == SaveSyncMode.HostSharedSave && archive != null)
                return SaveProfileService.TryComputeArchiveFingerprint(archive, out _, out message);
            message = "The preset has a missing or incompatible save.";
            return false;
        }

        private string GetPath(string name)
        {
            return Path.Combine(_directory, name + ".json");
        }

        private static bool IsValidName(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 32 || value == "." || value == "..") return false;
            return value.All(character =>
                char.IsLetterOrDigit(character) || character == ' ' || character == '-' || character == '_');
        }

        private static RoomSettingsPresetSettings ToPresetSettings(RoomSettingsDto source)
        {
            var settings = Sanitize(source);
            return new RoomSettingsPresetSettings
            {
                InitialProgress = settings.InitialProgress,
                Items = settings.Items,
                Collectibles = settings.Collectibles,
                Switches = settings.Switches,
                Breakables = settings.Breakables,
                Doors = settings.Doors,
                Bosses = settings.Bosses,
                Transitions = settings.Transitions,
                WorldProgress = settings.WorldProgress,
                ItemChangerVisit = settings.ItemChangerVisit,
                MaxPlayers = settings.MaxPlayers,
                TeamLockEnabled = settings.TeamLockEnabled,
                LockedTeamId = settings.LockedTeamId,
                ItemsDetail = settings.ItemsDetail,
                Charms = settings.Charms,
                Skills = settings.Skills,
                KeysAndRelics = settings.KeysAndRelics,
                Geo = settings.Geo,
                GrubsAndEssence = settings.GrubsAndEssence,
                GrubRewards = settings.GrubRewards,
                BreakableWalls = settings.BreakableWalls,
                LeversAndSwitches = settings.LeversAndSwitches,
                DoorsAndGates = settings.DoorsAndGates,
                DreamersAndWorldEvents = settings.DreamersAndWorldEvents,
                MapVisits = settings.MapVisits
            };
        }

        private static RoomSettingsDto FromPresetSettings(RoomSettingsPresetSettings source)
        {
            return Sanitize(new RoomSettingsDto
            {
                InitialProgress = source.InitialProgress,
                Items = source.Items,
                Collectibles = source.Collectibles,
                Switches = source.Switches,
                Breakables = source.Breakables,
                Doors = source.Doors,
                Bosses = source.Bosses,
                Transitions = source.Transitions,
                WorldProgress = source.WorldProgress,
                ItemChangerVisit = source.ItemChangerVisit,
                MaxPlayers = source.MaxPlayers,
                TeamLockEnabled = source.TeamLockEnabled,
                LockedTeamId = source.LockedTeamId,
                ItemsDetail = source.ItemsDetail,
                Charms = source.Charms,
                Skills = source.Skills,
                KeysAndRelics = source.KeysAndRelics,
                Geo = source.Geo,
                GrubsAndEssence = source.GrubsAndEssence,
                GrubRewards = source.GrubRewards,
                BreakableWalls = source.BreakableWalls,
                LeversAndSwitches = source.LeversAndSwitches,
                DoorsAndGates = source.DoorsAndGates,
                DreamersAndWorldEvents = source.DreamersAndWorldEvents,
                MapVisits = source.MapVisits
            });
        }

        private static RoomSettingsDto Sanitize(RoomSettingsDto source)
        {
            var settings = source.Copy();
            settings.ApplyWorldRules();
            if (!Enum.IsDefined(typeof(InitialProgressPolicy), settings.InitialProgress))
                settings.InitialProgress = InitialProgressPolicy.FreshSession;
            settings.RequiredSaveFingerprint = string.Empty;
            settings.SaveReferenceSetBy = string.Empty;
            settings.SavePolicy = SaveAccessPolicy.AllowAnySave;
            settings.TeamLockAdminLocked = false;
            settings.SavePolicyAdminLocked = false;
            settings.SaveSyncModeAdminLocked = false;
            settings.MaxPlayers = Math.Max(2, Math.Min(16, settings.MaxPlayers));
            if (!settings.TeamLockEnabled) settings.LockedTeamId = 0;
            settings.Scope = settings.TeamLockEnabled ? RoomSyncScope.TeamWithinRoom : RoomSyncScope.RoomWide;
            return settings;
        }
    }
}
