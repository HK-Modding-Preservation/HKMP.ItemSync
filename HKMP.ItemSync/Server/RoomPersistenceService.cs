using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HkmpItemSync.Shared;
using HkmpItemSync.Diagnostics;
using Newtonsoft.Json;

namespace HkmpItemSync.Server
{
    internal sealed class PersistedRoomDto
    {
        public int DataVersion { get; set; } = Identifier.ProtocolVersion;
        public string RoomId { get; set; }
        public string RoomCode { get; set; }
        public string RoomName { get; set; }
        public string OwnerName { get; set; }
        public RoomStatus Status { get; set; }
        public string SessionId { get; set; }
        public ushort HostProgressSourcePlayerId { get; set; } = ushort.MaxValue;
        public string HostProgressSourceName { get; set; }
        public string HostSaveFingerprint { get; set; } = string.Empty;
        public Dictionary<string, string> MemberSaveFingerprints { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> MemberOriginalSaveFingerprints { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> MemberOriginalProfileIds { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public long EventSequence { get; set; }
        public long EmptySinceUtcTicks { get; set; }
        public RoomSettingsDto Settings { get; set; }
        public List<SyncEventDto> ItemHistory { get; set; }
        public List<WorldStateDto> WorldStates { get; set; }
        public List<string> SeenEventIds { get; set; }
        public List<string> SeenSingleItemIds { get; set; }
    }

    internal sealed class RoomPersistenceService
    {
        private readonly string _directory;
        public bool IsAvailable => !string.IsNullOrWhiteSpace(_directory);
        public string StorageWarning { get; private set; }
        private readonly JsonSerializerSettings _settings = new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.None,
            MissingMemberHandling = MissingMemberHandling.Ignore,
            ObjectCreationHandling = ObjectCreationHandling.Replace
        };

        public RoomPersistenceService(string directory)
        {
            var candidates = new List<string>();
            AddCandidate(candidates, directory);
            try
            {
                var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(localData))
                    AddCandidate(candidates, Path.Combine(localData, "HKMP.ItemSync", "Rooms"));
            }
            catch
            {
            }
            try
            {
                AddCandidate(candidates, Path.Combine(Path.GetTempPath(), "HKMP.ItemSync", "Rooms"));
            }
            catch
            {
            }

            var failures = new List<string>();
            foreach (var candidate in candidates)
            {
                try
                {
                    Directory.CreateDirectory(candidate);
                    _directory = candidate;
                    ItemSyncDiagnostics.Record("ROOM.PERSISTENCE", "STORAGE_DIRECTORY_SELECTED", "path=" + candidate);
                    if (!string.Equals(candidate, directory, StringComparison.OrdinalIgnoreCase))
                        StorageWarning = "The preferred ItemSync room storage folder was unavailable. Using " + candidate + ".";
                    return;
                }
                catch (Exception exception)
                {
                    failures.Add(candidate + ": " + exception.Message);
                    ItemSyncDiagnostics.Record("ROOM.PERSISTENCE", "STORAGE_DIRECTORY_REJECTED", "path=" + candidate + "; exception=" + exception.Message);
                }
            }

            _directory = null;
            StorageWarning = "Room persistence is disabled because no writable storage folder could be created. " + string.Join(" | ", failures);
            ItemSyncDiagnostics.Error(StorageWarning);
        }

        private static void AddCandidate(ICollection<string> candidates, string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try
            {
                var fullPath = Path.GetFullPath(candidate);
                if (!candidates.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(fullPath);
            }
            catch
            {
            }
        }

        public IEnumerable<PersistedRoomDto> LoadAll(Action<string> warning)
        {
            if (!IsAvailable)
            {
                var message = StorageWarning ?? "Room persistence is unavailable.";
                ItemSyncDiagnostics.Record("ROOM.PERSISTENCE", "ROOM_LOAD_UNAVAILABLE", message);
                warning?.Invoke(message);
                yield break;
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(_directory, "*.json");
                ItemSyncDiagnostics.Record("ROOM.PERSISTENCE", "ROOM_FILES_ENUMERATED", "count=" + files.Length + "; path=" + _directory);
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Error("Could not enumerate saved ItemSync rooms: " + exception);
                warning?.Invoke("Could not enumerate saved ItemSync rooms: " + exception.Message);
                yield break;
            }

            foreach (var path in files)
            {
                PersistedRoomDto room = null;
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length > Identifier.MaximumSnapshotBytes * 2L)
                    {
                        ItemSyncDiagnostics.Record("ROOM.PERSISTENCE", "ROOM_FILE_SKIPPED", "file=" + Path.GetFileName(path) + "; reason=oversized; bytes=" + info.Length);
                        warning?.Invoke("Skipped an oversized saved room: " + Path.GetFileName(path));
                        continue;
                    }
                    var content = File.ReadAllText(path);
                    room = JsonConvert.DeserializeObject<PersistedRoomDto>(content, _settings);
                    if (room == null || !Guid.TryParseExact(room.RoomId, "N", out _) || string.IsNullOrWhiteSpace(room.RoomCode) ||
                        (room.DataVersion != 0 && room.DataVersion != 2 && room.DataVersion != 3 && room.DataVersion != 4 && room.DataVersion != 5 && room.DataVersion != 6 && room.DataVersion != Identifier.ProtocolVersion))
                    {
                        ItemSyncDiagnostics.Record("ROOM.PERSISTENCE", "ROOM_FILE_SKIPPED", "file=" + Path.GetFileName(path) + "; reason=invalid-data");
                        warning?.Invoke("Skipped an invalid saved room: " + Path.GetFileName(path));
                        continue;
                    }
                }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Warn("Could not load room file " + Path.GetFileName(path) + ": " + exception);
                    warning?.Invoke("Could not load room file " + Path.GetFileName(path) + ": " + exception.Message);
                }

                if (room != null)
                {
                    ItemSyncDiagnostics.Record("ROOM.PERSISTENCE", "ROOM_FILE_LOADED", "file=" + Path.GetFileName(path) + "; code=" + room.RoomCode);
                    yield return room;
                }
            }
        }

        public void Save(PersistedRoomDto room)
        {
            if (!IsAvailable) return;
            if (room == null || !Guid.TryParseExact(room.RoomId, "N", out _))
                throw new ArgumentException("A room with a valid identifier is required.", nameof(room));

            Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, room.RoomId + ".json");
            var json = JsonConvert.SerializeObject(room, Formatting.Indented, _settings);
            AtomicFile.Write(path, Encoding.UTF8.GetBytes(json));
            ItemSyncDiagnostics.Record("ROOM.PERSISTENCE", "ROOM_FILE_SAVED", "room=" + room.RoomCode);
        }

        public bool HasSaveArchive(string roomId, string memberKey)
        {
            if (!IsAvailable || !Guid.TryParseExact(roomId, "N", out _) || (!string.IsNullOrEmpty(memberKey) && !IsValidMemberKey(memberKey))) return false;
            return File.Exists(GetSaveArchivePath(roomId, memberKey));
        }

        public byte[] LoadSaveArchive(string roomId, string memberKey)
        {
            if (!HasSaveArchive(roomId, memberKey)) return null;
            var path = GetSaveArchivePath(roomId, memberKey);
            try
            {
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > Identifier.MaximumSaveArchiveBytes)
                {
                    ItemSyncDiagnostics.Warn("Skipped an invalid persisted save archive for room " + roomId + ".");
                    return null;
                }
                return File.ReadAllBytes(path);
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not read the persisted save archive for room " + roomId + ": " + exception.GetBaseException().Message);
                return null;
            }
        }

        public void SaveSaveArchive(string roomId, string memberKey, byte[] archive)
        {
            if (!IsAvailable || !Guid.TryParseExact(roomId, "N", out _) ||
                (!string.IsNullOrEmpty(memberKey) && !IsValidMemberKey(memberKey)))
                throw new ArgumentException("A valid room and member key are required for a save archive.");
            if (archive == null || archive.Length == 0 || archive.Length > Identifier.MaximumSaveArchiveBytes)
                throw new ArgumentException("The save archive has an invalid size.", nameof(archive));

            var path = GetSaveArchivePath(roomId, memberKey);
            Directory.CreateDirectory(_directory);
            AtomicFile.Write(path, archive);
        }

        private string GetSaveArchivePath(string roomId, string memberKey)
        {
            var suffix = string.IsNullOrEmpty(memberKey) ? "host" : "member-" + memberKey;
            return Path.Combine(_directory, roomId + "." + suffix + ".save");
        }

        private static bool IsValidMemberKey(string value)
        {
            return value != null && value.Length == 64 && value.All(character =>
                character >= '0' && character <= '9' || character >= 'a' && character <= 'f' || character >= 'A' && character <= 'F');
        }

        private static bool IsRoomFile(string name)
        {
            if (name.Length < 37 || name[32] != '.' || !Guid.TryParseExact(name.Substring(0, 32), "N", out _)) return false;
            var suffix = name.Substring(33);
            if (suffix.EndsWith(".tmp", StringComparison.Ordinal) || suffix.EndsWith(".bak", StringComparison.Ordinal))
                suffix = suffix.Substring(0, suffix.Length - 4);
            return suffix == "json" || suffix == "host.save" ||
                suffix.StartsWith("member-", StringComparison.Ordinal) && suffix.EndsWith(".save", StringComparison.Ordinal) &&
                IsValidMemberKey(suffix.Substring(7, suffix.Length - 12));
        }

        public void ClearAll()
        {
            if (!IsAvailable) return;
            try
            {
                foreach (var path in Directory.GetFiles(_directory))
                    if (IsRoomFile(Path.GetFileName(path))) File.Delete(path);
                ItemSyncDiagnostics.Record("ROOM.PERSISTENCE", "RUNTIME_ROOM_STORAGE_CLEARED", "files removed for new host session");
            }
            catch (Exception exception)
            {
                StorageWarning = "Previous ItemSync room data could not be cleared: " + exception.GetBaseException().Message;
                ItemSyncDiagnostics.Error(StorageWarning);
            }
        }

        public void Delete(string roomId)
        {
            if (!IsAvailable || !Guid.TryParseExact(roomId, "N", out _)) return;
            try
            {
                foreach (var path in Directory.GetFiles(_directory, roomId + ".*"))
                    if (IsRoomFile(Path.GetFileName(path))) File.Delete(path);
                ItemSyncDiagnostics.Record("ROOM.PERSISTENCE", "ROOM_FILE_DELETED", "room=" + roomId);
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not delete persisted ItemSync room " + roomId + ": " + exception);
            }
        }
    }
}
