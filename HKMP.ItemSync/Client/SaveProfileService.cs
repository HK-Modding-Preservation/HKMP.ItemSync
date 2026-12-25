using System;
using System.IO;
using System.Reflection;
using System.Text;
using HkmpItemSync.Diagnostics;
using HkmpItemSync.Shared;

namespace HkmpItemSync.Client
{
    internal static class SaveProfileService
    {
        public const string GlobalHostSaveRoomId = "00000000000000000000000000000000";
        private const int ArchiveVersion = HkmpItemSync.Shared.Identifier.SaveProfileArchiveVersion;
        private const int MaximumFileBytes = HkmpItemSync.Shared.Identifier.MaximumSaveArchiveFileBytes;
        private static readonly byte[] ArchiveMagic = Encoding.ASCII.GetBytes(HkmpItemSync.Shared.Identifier.SaveProfileArchiveMagic);
        private static readonly byte[] EmptyPersonalBackupMagic = Encoding.ASCII.GetBytes("HKMP_ITEMSYNC_EMPTY_PERSONAL_V1");

        private static readonly MethodInfo IsGameplaySceneMethod = typeof(global::GameManager).GetMethod(
            "IsGameplayScene", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);

        private static string Root => Path.Combine(UnityEngine.Application.persistentDataPath, "HKMP.ItemSync", "SaveSync" + SessionRecoveryStore.InstanceSuffix);

        public static bool IsOnTitleScene => string.Equals(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name, "Menu_Title", StringComparison.Ordinal);

        public static bool IsAtTitleScreen
        {
            get
            {
                if (!IsOnTitleScene) return false;
                var gameManager = global::GameManager.instance;
                if (gameManager == null) return false;
                if (IsGameplaySceneMethod != null && IsGameplaySceneMethod.ReturnType == typeof(bool))
                {
                    try
                    {
                        return !(bool)IsGameplaySceneMethod.Invoke(gameManager, null);
                    }
                    catch
                    {
                    }
                }
                return true;
            }
        }

        public static bool HasPendingPersonalRestoreRequest
        {
            get
            {
                try
                {
                    return File.Exists(RestoreRequestPath);
                }
                catch
                {
                    return false;
                }
            }
        }

        public static bool TryCaptureActiveArchive(int profileId, out byte[] archive, out string message)
        {
            archive = null;
            message = string.Empty;
            if (!TryGetSlotPaths(profileId, out var savePath, out var moddedPath, out message)) return false;
            try
            {
                if (!File.Exists(savePath))
                {
                    message = "The active Hollow Knight save file does not exist.";
                    return false;
                }

                var saveBytes = ReadBoundedFile(savePath, MaximumFileBytes, true);
                var moddedBytes = File.Exists(moddedPath) ? ReadBoundedFile(moddedPath, MaximumFileBytes, false) : new byte[0];
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(ArchiveMagic);
                    writer.Write(ArchiveVersion);
                    writer.Write(profileId);
                    writer.Write(saveBytes.Length);
                    writer.Write(moddedBytes.Length);
                    writer.Write(saveBytes);
                    writer.Write(moddedBytes);
                    writer.Flush();
                    if (stream.Length > HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes)
                    {
                        message = "The complete save profile exceeds the ItemSync transfer limit.";
                        return false;
                    }
                    archive = stream.ToArray();
                }
                return true;
            }
            catch (Exception exception)
            {
                message = "Could not capture the active save profile: " + exception.GetBaseException().Message;
                return false;
            }
        }

        public static bool TryCaptureExternalArchive(string datPath, int profileId, out byte[] archive, out string message)
        {
            archive = null;
            message = string.Empty;
            if (profileId < 0 || profileId > Identifier.MaximumProfileIndex)
            {
                message = "Select a valid Hollow Knight save slot before importing the host profile.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(datPath) || !string.Equals(Path.GetExtension(datPath), ".dat", StringComparison.OrdinalIgnoreCase))
            {
                message = "Select a Hollow Knight .dat save file.";
                return false;
            }

            try
            {
                var fullPath = Path.GetFullPath(datPath);
                if (!File.Exists(fullPath))
                {
                    message = "The selected .dat save file no longer exists.";
                    return false;
                }
                var saveBytes = ReadBoundedFile(fullPath, MaximumFileBytes, true);
                var moddedPath = Path.ChangeExtension(fullPath, ".modded.json");
                var moddedBytes = File.Exists(moddedPath) ? ReadBoundedFile(moddedPath, MaximumFileBytes, false) : new byte[0];
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(ArchiveMagic);
                    writer.Write(ArchiveVersion);
                    writer.Write(profileId);
                    writer.Write(saveBytes.Length);
                    writer.Write(moddedBytes.Length);
                    writer.Write(saveBytes);
                    writer.Write(moddedBytes);
                    writer.Flush();
                    if (stream.Length > HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes)
                    {
                        message = "The selected save profile exceeds the ItemSync transfer limit.";
                        return false;
                    }
                    archive = stream.ToArray();
                }
                ItemSyncDiagnostics.Record("SAVE.CLIENT", "EXTERNAL_SAVE_CAPTURED", "file=" + Path.GetFileName(fullPath) + "; bytes=" + saveBytes.Length + "; sidecarBytes=" + moddedBytes.Length);
                return true;
            }
            catch (Exception exception)
            {
                message = "Could not read the selected .dat save: " + exception.GetBaseException().Message;
                return false;
            }
        }

        public static bool TryComputePersonalBackupFingerprint(string roomId, int profileId, out string fingerprint, out string message)
        {
            fingerprint = string.Empty;
            message = string.Empty;
            if (!IsValidRoomId(roomId) || profileId < 0 || profileId > Identifier.MaximumProfileIndex)
            {
                message = "The personal save backup reference is invalid.";
                return false;
            }
            try
            {
                var path = PersonalBackupPath(roomId, profileId);
                if (!File.Exists(path))
                {
                    message = "The personal save backup does not exist.";
                    return false;
                }
                var archive = ReadBoundedFile(path, HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes, true);
                if (TryReadArchive(archive, out _, out _, out _))
                    return TryComputeArchiveFingerprint(archive, out fingerprint, out message);
                if (!TryReadEmptyPersonalBackup(archive, out _, out message)) return false;
                return TryComputeRawFingerprint(archive, out fingerprint, out message);
            }
            catch (Exception exception)
            {
                message = "Could not fingerprint the personal save backup: " + exception.GetBaseException().Message;
                return false;
            }
        }

        public static bool TryComputeActiveProfileFingerprint(int profileId, out string fingerprint, out string message)
        {
            fingerprint = string.Empty;
            message = string.Empty;
            if (!TryGetSlotPaths(profileId, out var savePath, out var moddedPath, out message)) return false;
            if (File.Exists(savePath))
            {
                if (!TryCaptureActiveArchive(profileId, out var archive, out message)) return false;
                return TryComputeArchiveFingerprint(archive, out fingerprint, out message);
            }

            try
            {
                var moddedBytes = File.Exists(moddedPath) ? ReadBoundedFile(moddedPath, MaximumFileBytes, false) : new byte[0];
                var emptyBackup = CreateEmptyPersonalBackup(moddedBytes);
                return TryComputeRawFingerprint(emptyBackup, out fingerprint, out message);
            }
            catch (Exception exception)
            {
                message = "Could not calculate the empty personal-profile fingerprint: " + exception.GetBaseException().Message;
                return false;
            }
        }

        public static bool TryComputeArchiveFingerprint(byte[] archive, out string fingerprint, out string message)
        {
            fingerprint = string.Empty;
            if (!TryReadArchive(archive, out var saveBytes, out var moddedBytes, out message)) return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(saveBytes.Length);
                    writer.Write(moddedBytes.Length);
                    writer.Write(saveBytes);
                    writer.Write(moddedBytes);
                    writer.Flush();
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                    {
                        var hash = sha.ComputeHash(stream.ToArray());
                        fingerprint = string.Concat(Array.ConvertAll(hash, value => value.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
                    }
                }
                return true;
            }
            catch (Exception exception)
            {
                message = "Could not calculate the save-profile fingerprint: " + exception.GetBaseException().Message;
                return false;
            }
        }

        public static bool TryStageIncomingArchive(string roomId, byte[] archive, out string message)
        {
            message = string.Empty;
            if (!IsValidRoomId(roomId) || !TryReadArchive(archive, out _, out _, out message)) return false;
            try
            {
                Directory.CreateDirectory(Root);
                AtomicFile.Write(PendingArchivePath(roomId), archive);
                return true;
            }
            catch (Exception exception)
            {
                message = "Could not stage the shared save profile: " + exception.GetBaseException().Message;
                return false;
            }
        }

        public static bool TryGetPendingArchiveProfileId(string roomId, out int profileId, out string message)
        {
            profileId = -1;
            message = string.Empty;
            if (!IsValidRoomId(roomId))
            {
                message = "The room identifier for the pending save checkpoint is invalid.";
                return false;
            }

            var pendingPath = PendingArchivePath(roomId);
            if (!File.Exists(pendingPath))
            {
                message = "There is no staged save checkpoint for this room.";
                return false;
            }

            try
            {
                var archive = ReadBoundedFile(pendingPath, HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes, true);
                if (!TryReadArchive(archive, out _, out _, out message)) return false;
                using (var stream = new MemoryStream(archive, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    reader.ReadBytes(ArchiveMagic.Length);
                    if (reader.ReadInt32() != ArchiveVersion)
                    {
                        message = "The staged save checkpoint uses an unsupported format.";
                        return false;
                    }
                    profileId = reader.ReadInt32();
                }
                return profileId >= 0 && profileId <= Identifier.MaximumProfileIndex;
            }
            catch (Exception exception)
            {
                profileId = -1;
                message = "Could not inspect the staged save checkpoint: " + exception.GetBaseException().Message;
                return false;
            }
        }

        public static bool TryApplyPendingArchive(string roomId, int targetProfileId, out string message)
        {
            message = string.Empty;
            if (!IsAtTitleScreen)
            {
                message = "A shared save can only be installed from Hollow Knight's title screen. Return to the save-selection menu and retry.";
                return false;
            }
            if (!IsValidRoomId(roomId)) return false;
            var pendingPath = PendingArchivePath(roomId);
            if (!File.Exists(pendingPath))
            {
                message = "There is no staged shared save for this room.";
                return false;
            }

            try
            {
                var archive = ReadBoundedFile(pendingPath, HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes, true);
                if (!TryInstallRoomCheckpoint(roomId, targetProfileId, archive, out message)) return false;
                File.Delete(pendingPath);
                return true;
            }
            catch (Exception exception)
            {
                message = "Could not apply the staged save: " + exception.GetBaseException().Message;
                return false;
            }
        }

        internal static bool TryInstallRoomCheckpoint(string roomId, int targetProfileId, byte[] archive, out string message)
        {
            message = string.Empty;
            if (!IsAtTitleScreen || !IsValidRoomId(roomId) ||
                !TryGetPersonalSlotPaths(targetProfileId, out var personalSavePath, out var personalModdedPath, out message)) return false;
            try
            {
                if (!TryReadArchive(archive, out var saveBytes, out var moddedBytes, out message)) return false;
                if (!SessionSaveSlotService.TryReserveSlot(roomId, targetProfileId, out var sessionSavePath, out var sessionModdedPath, out message)) return false;
                EnsurePersonalBackup(roomId, targetProfileId, personalSavePath, personalModdedPath);
                ReplaceProfileFiles(sessionSavePath, sessionModdedPath, saveBytes, moddedBytes);
                if (!SessionSaveSlotService.TryActivate(roomId, targetProfileId, out message)) return false;
                ItemSyncDiagnostics.Record("SAVE.CLIENT", "SHARED_SAVE_INSTALLED_IN_HIDDEN_SLOT",
                    "room=" + roomId + "; profile=" + targetProfileId + "; file=" + Path.GetFileName(sessionSavePath));
                return true;
            }
            catch (Exception exception)
            {
                message = "Could not install the shared save profile: " + exception.GetBaseException().Message;
                return false;
            }
        }

        public static bool HasPersonalBackup(string roomId, int profileId)
        {
            if (!IsValidRoomId(roomId) || profileId < 0 || profileId > Identifier.MaximumProfileIndex) return false;
            try
            {
                var path = PersonalBackupPath(roomId, profileId);
                return File.Exists(path) && new FileInfo(path).Length > 0 &&
                    new FileInfo(path).Length <= HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes;
            }
            catch
            {
                return false;
            }
        }

        public static void RequestPersonalRestore(string roomId, int profileId)
        {
            if (!IsValidRoomId(roomId) || profileId < 0 || profileId > Identifier.MaximumProfileIndex) return;
            try
            {
                Directory.CreateDirectory(Root);
                AtomicFile.Write(RestoreRequestPath, Encoding.UTF8.GetBytes(roomId + "\n" + profileId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not queue the personal save restore: " + exception.GetBaseException().Message);
            }
        }

        public static bool TryRestoreRequestedPersonalProfile(out int restoredProfileId, out string message)
        {
            restoredProfileId = -1;
            message = string.Empty;
            if (!IsAtTitleScreen || !File.Exists(RestoreRequestPath)) return false;

            try
            {
                var lines = File.ReadAllLines(RestoreRequestPath);
                if (lines.Length < 2 || !IsValidRoomId(lines[0]) || !int.TryParse(lines[1], out var profileId) || profileId < 0 || profileId > Identifier.MaximumProfileIndex)
                {
                    SessionSaveSlotService.CompletePersonalRestore();
                    File.Delete(RestoreRequestPath);
                    message = "The saved personal-profile restore request was invalid and has been discarded.";
                    return false;
                }

                if (!TryGetPersonalSlotPaths(profileId, out var savePath, out var moddedPath, out message)) return false;
                var backupPath = PersonalBackupPath(lines[0], profileId);
                var pendingPath = PendingArchivePath(lines[0]);

                if (!File.Exists(backupPath))
                {
                    SessionSaveSlotService.CompletePersonalRestore();
                    if (File.Exists(pendingPath)) File.Delete(pendingPath);
                    File.Delete(RestoreRequestPath);
                    message = "No personal save backup exists for the shared session. The current save was left untouched.";
                    return false;
                }

                var archive = ReadBoundedFile(backupPath, HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes, true);
                if (TryReadArchive(archive, out var saveBytes, out var moddedBytes, out _))
                {
                    ReplaceProfileFiles(savePath, moddedPath, saveBytes, moddedBytes);
                }
                else
                {
                    if (!TryReadEmptyPersonalBackup(archive, out var emptyModdedBytes, out message)) return false;
                    ReplaceProfileFiles(savePath, moddedPath, null, emptyModdedBytes);
                }

                SessionSaveSlotService.CompletePersonalRestore();
                File.Delete(backupPath);
                if (File.Exists(pendingPath)) File.Delete(pendingPath);
                File.Delete(RestoreRequestPath);
                restoredProfileId = profileId;
                ItemSyncDiagnostics.Record("SAVE.CLIENT", "PERSONAL_SAVE_RESTORED", "room=" + lines[0] + "; profile=" + profileId);
                return true;
            }
            catch (Exception exception)
            {
                message = "Could not restore the personal save profile: " + exception.GetBaseException().Message;
                return false;
            }
        }

        private static void EnsurePersonalBackup(string roomId, int profileId, string savePath, string moddedPath)
        {
            var backupPath = PersonalBackupPath(roomId, profileId);
            if (File.Exists(backupPath))
            {
                var existingBackup = ReadBoundedFile(backupPath, HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes, true);
                if (!TryReadArchive(existingBackup, out _, out _, out var backupMessage) &&
                    !TryReadEmptyPersonalBackup(existingBackup, out _, out backupMessage))
                    throw new InvalidDataException("An existing personal save backup is invalid: " + backupMessage);
                return;
            }
            if (!File.Exists(savePath))
            {
                var emptyModdedBytes = File.Exists(moddedPath) ? ReadBoundedFile(moddedPath, MaximumFileBytes, false) : new byte[0];
                AtomicFile.Write(backupPath, CreateEmptyPersonalBackup(emptyModdedBytes));
                return;
            }
            var saveBytes = ReadBoundedFile(savePath, MaximumFileBytes, true);
            var moddedBytes = File.Exists(moddedPath) ? ReadBoundedFile(moddedPath, MaximumFileBytes, false) : new byte[0];
            byte[] archive;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(ArchiveMagic);
                writer.Write(ArchiveVersion);
                writer.Write(profileId);
                writer.Write(saveBytes.Length);
                writer.Write(moddedBytes.Length);
                writer.Write(saveBytes);
                writer.Write(moddedBytes);
                writer.Flush();
                if (stream.Length > HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes)
                    throw new InvalidDataException("The personal save backup exceeds the ItemSync transfer limit.");
                archive = stream.ToArray();
            }
            AtomicFile.Write(backupPath, archive);
        }

        private static byte[] CreateEmptyPersonalBackup(byte[] moddedBytes)
        {
            moddedBytes = moddedBytes ?? new byte[0];
            if (moddedBytes.Length > MaximumFileBytes)
                throw new InvalidDataException("The personal .modded.json file exceeds the configured size limit.");

            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(EmptyPersonalBackupMagic);
                writer.Write(1);
                writer.Write(moddedBytes.Length);
                writer.Write(moddedBytes);
                writer.Flush();
                if (stream.Length > HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes)
                    throw new InvalidDataException("The empty personal save backup exceeds the ItemSync storage limit.");
                return stream.ToArray();
            }
        }

        private static bool TryReadEmptyPersonalBackup(byte[] archive, out byte[] moddedBytes, out string message)
        {
            moddedBytes = null;
            message = string.Empty;
            if (archive == null || archive.Length < EmptyPersonalBackupMagic.Length + 8 ||
                archive.Length > HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes)
            {
                message = "The empty personal save backup has an invalid size.";
                return false;
            }

            try
            {
                using (var stream = new MemoryStream(archive, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    var magic = reader.ReadBytes(EmptyPersonalBackupMagic.Length);
                    if (!EqualBytes(magic, EmptyPersonalBackupMagic) || reader.ReadInt32() != 1)
                    {
                        message = "The personal save backup uses an unsupported empty-profile format.";
                        return false;
                    }
                    var length = reader.ReadInt32();
                    if (length < 0 || length > MaximumFileBytes || length != stream.Length - stream.Position)
                    {
                        message = "The empty personal save backup contains an invalid sidecar length.";
                        return false;
                    }
                    moddedBytes = reader.ReadBytes(length);
                    if (moddedBytes.Length != length || stream.Position != stream.Length)
                    {
                        message = "The empty personal save backup is incomplete.";
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception exception)
            {
                message = "Could not decode the empty personal save backup: " + exception.GetBaseException().Message;
                return false;
            }
        }

        private static bool TryComputeRawFingerprint(byte[] data, out string fingerprint, out string message)
        {
            fingerprint = string.Empty;
            message = string.Empty;
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    var hash = sha.ComputeHash(data ?? new byte[0]);
                    fingerprint = string.Concat(Array.ConvertAll(hash,
                        value => value.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
                }
                return true;
            }
            catch (Exception exception)
            {
                message = "Could not calculate the empty personal-profile fingerprint: " + exception.GetBaseException().Message;
                return false;
            }
        }

        private static bool TryReadArchive(byte[] archive, out byte[] saveBytes, out byte[] moddedBytes, out string message)
        {
            saveBytes = null;
            moddedBytes = null;
            message = string.Empty;
            if (archive == null || archive.Length < ArchiveMagic.Length + 16 || archive.Length > HkmpItemSync.Shared.Identifier.MaximumSaveArchiveBytes)
            {
                message = "The transferred save profile has an invalid size.";
                return false;
            }

            try
            {
                using (var stream = new MemoryStream(archive, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    var magic = reader.ReadBytes(ArchiveMagic.Length);
                    if (magic.Length != ArchiveMagic.Length || !EqualBytes(magic, ArchiveMagic) || reader.ReadInt32() != ArchiveVersion)
                    {
                        message = "The transferred save profile uses an unsupported format.";
                        return false;
                    }
                    var sourceProfileId = reader.ReadInt32();
                    var saveLength = reader.ReadInt32();
                    var moddedLength = reader.ReadInt32();
                    if (sourceProfileId < 0 || sourceProfileId > Identifier.MaximumProfileIndex || saveLength <= 0 || saveLength > MaximumFileBytes ||
                        moddedLength < 0 || moddedLength > MaximumFileBytes || saveLength + (long)moddedLength != stream.Length - stream.Position)
                    {
                        message = "The transferred save profile contains invalid file lengths.";
                        return false;
                    }
                    saveBytes = reader.ReadBytes(saveLength);
                    moddedBytes = reader.ReadBytes(moddedLength);
                    if (saveBytes.Length != saveLength || moddedBytes.Length != moddedLength || stream.Position != stream.Length)
                    {
                        message = "The transferred save profile is incomplete.";
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception exception)
            {
                message = "Could not decode the transferred save profile: " + exception.GetBaseException().Message;
                return false;
            }
        }

        private static bool TryGetSlotPaths(int profileId, out string savePath, out string moddedPath, out string message)
        {
            savePath = string.Empty;
            moddedPath = string.Empty;
            message = string.Empty;
            if (SessionSaveSlotService.TryGetActiveSavePaths(profileId, out savePath, out moddedPath)) return true;
            return TryGetPersonalSlotPaths(profileId, out savePath, out moddedPath, out message);
        }

        private static bool TryGetPersonalSlotPaths(int profileId, out string savePath, out string moddedPath, out string message)
        {
            savePath = string.Empty;
            moddedPath = string.Empty;
            message = string.Empty;
            if (profileId < 0 || profileId > Identifier.MaximumProfileIndex)
            {
                message = "The active Hollow Knight save slot is not available.";
                return false;
            }
            var root = UnityEngine.Application.persistentDataPath;
            if (string.IsNullOrWhiteSpace(root))
            {
                message = "Hollow Knight's persistent save directory is unavailable.";
                return false;
            }
            var slot = profileId + 1;
            savePath = Path.Combine(root, "user" + slot.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".dat");
            moddedPath = Path.Combine(root, "user" + slot.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".modded.json");
            return true;
        }

        private static byte[] ReadBoundedFile(string path, int maximumBytes, bool required)
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                if (required) throw new FileNotFoundException("Required save file was not found.", path);
                return new byte[0];
            }
            if (info.Length <= 0 && required) throw new InvalidDataException("Required save file is empty.");
            if (info.Length > maximumBytes) throw new InvalidDataException("Save file exceeds the configured size limit.");
            var initialLength = info.Length;
            var initialWriteTime = info.LastWriteTimeUtc;
            var bytes = File.ReadAllBytes(path);
            info.Refresh();
            if (bytes.LongLength != initialLength || !info.Exists || info.Length != initialLength || info.LastWriteTimeUtc != initialWriteTime)
                throw new IOException("Save file changed while it was being read. Retry the save-profile transfer.");
            return bytes;
        }

        internal static void ReplaceProfileFiles(string savePath, string moddedPath, byte[] saveBytes, byte[] moddedBytes)
        {
            var saveTemp = savePath + ".itemsync.tmp";
            var moddedTemp = moddedPath + ".itemsync.tmp";
            var saveRollback = savePath + ".itemsync.rollback";
            var moddedRollback = moddedPath + ".itemsync.rollback";
            var saveHadOriginal = File.Exists(savePath);
            var hasSidecar = moddedBytes != null && moddedBytes.Length > 0;
            if (File.Exists(saveRollback) || File.Exists(moddedRollback))
                throw new IOException("A previous profile operation left a rollback file. Preserve it before retrying.");
            try
            {
                if (saveBytes != null) File.WriteAllBytes(saveTemp, saveBytes);
                if (hasSidecar) File.WriteAllBytes(moddedTemp, moddedBytes);
                InstallProfileFile(savePath, saveTemp, saveRollback, saveBytes != null);
                try
                {
                    InstallProfileFile(moddedPath, moddedTemp, moddedRollback, hasSidecar);
                }
                catch
                {
                    if (File.Exists(saveRollback))
                    {
                        if (File.Exists(savePath)) File.Replace(saveRollback, savePath, null, true);
                        else File.Move(saveRollback, savePath);
                    }
                    else if (!saveHadOriginal && saveBytes != null) File.Delete(savePath);
                    throw;
                }
            }
            finally
            {
                AtomicFile.TryDelete(saveTemp);
                AtomicFile.TryDelete(moddedTemp);
            }

            AtomicFile.TryDelete(saveRollback);
            AtomicFile.TryDelete(moddedRollback);
        }

        private static void InstallProfileFile(string path, string temporary, string rollback, bool hasReplacement)
        {
            if (!hasReplacement)
            {
                if (File.Exists(path)) File.Move(path, rollback);
            }
            else if (File.Exists(path)) File.Replace(temporary, path, rollback, true);
            else File.Move(temporary, path);
        }

        private static bool EqualBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            var difference = 0;
            for (var index = 0; index < left.Length; index++) difference |= left[index] ^ right[index];
            return difference == 0;
        }

        private static bool IsValidRoomId(string roomId)
        {
            return Guid.TryParseExact(roomId, "N", out _);
        }

        private static string PendingArchivePath(string roomId) => Path.Combine(Root, "pending-" + roomId + ".bin");
        private static string PersonalBackupPath(string roomId, int profileId) => Path.Combine(Root, "personal-" + roomId + "-" + profileId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bin");
        private static string RestoreRequestPath => Path.Combine(Root, "restore-request.txt");
    }
}
