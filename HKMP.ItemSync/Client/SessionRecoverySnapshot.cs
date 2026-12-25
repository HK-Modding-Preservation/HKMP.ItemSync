using System.IO;
using Newtonsoft.Json;
using HkmpItemSync.Shared;

namespace HkmpItemSync.Client
{
    internal sealed class SessionRecoverySnapshot
    {
        public int Version { get; set; } = 1;
        public string RoomId { get; set; } = string.Empty;
        public string RoomCode { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public int ProfileId { get; set; } = -1;
        public long LastSequence { get; set; }
        public string PersonalSaveFingerprint { get; set; } = string.Empty;
        public int PersonalProfileId { get; set; } = -1;
        public string RoomPassword { get; set; } = string.Empty;
        public SaveSyncMode SaveSyncMode { get; set; } = global::HkmpItemSync.Shared.SaveSyncMode.PersonalSave;
        public long UpdatedUtcTicks { get; set; }
    }

    internal static class SessionRecoveryStore
    {
        internal static string InstanceSuffix { get; private set; } = string.Empty;

        internal static void ConfigureInstance(string dataPath)
        {
            var folder = Path.GetFileName(dataPath.TrimEnd('/', '\\'));
            InstanceSuffix = string.Equals(folder, "hollow_knight_Data", System.StringComparison.OrdinalIgnoreCase)
                ? string.Empty : "-" + folder.ToLowerInvariant();
        }

        private static string SnapshotPath => Path.Combine(UnityEngine.Application.persistentDataPath, "HKMP.ItemSync", "session-recovery" + InstanceSuffix + ".json");

        public static SessionRecoverySnapshot Load()
        {
            try
            {
                var path = SnapshotPath;
                if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024) return null;
                var value = JsonConvert.DeserializeObject<SessionRecoverySnapshot>(File.ReadAllText(path));
                if (value == null || (value.Version != 1 && value.Version != 2) || string.IsNullOrWhiteSpace(value.RoomCode) || string.IsNullOrWhiteSpace(value.RoomId)) return null;
                if (value.Version == 1 && value.SaveSyncMode == SaveSyncMode.PersonalSave)
                {
                    if (value.ProfileId < 1 || value.ProfileId > 4) return null;
                    value.ProfileId--;
                    value.PersonalProfileId = value.ProfileId;
                    value.PersonalSaveFingerprint = string.Empty;
                }
                value.Version = 2;
                return value;
            }
            catch
            {
                return null;
            }
        }

        public static void Save(SessionRecoverySnapshot snapshot)
        {
            if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.RoomId) || string.IsNullOrWhiteSpace(snapshot.RoomCode)) return;
            var path = SnapshotPath;
            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory)) return;
            Directory.CreateDirectory(directory);
            var json = JsonConvert.SerializeObject(snapshot, Formatting.Indented);
            AtomicFile.Write(path, System.Text.Encoding.UTF8.GetBytes(json), keepBackup: true);
        }
    }
}
