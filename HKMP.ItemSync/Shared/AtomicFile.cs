using System;
using System.IO;
using HkmpItemSync.Diagnostics;

namespace HkmpItemSync.Shared
{
    internal static class AtomicFile
    {
        internal static void Write(string path, byte[] contents, bool keepBackup = false)
        {
            var temporary = path + ".tmp";
            var backup = path + ".bak";
            if (!File.Exists(path) && File.Exists(backup)) File.Move(backup, path);
            try
            {
                File.WriteAllBytes(temporary, contents);
                if (File.Exists(path))
                {
                    File.Replace(temporary, path, backup, true);
                    if (!keepBackup) TryDelete(backup);
                }
                else File.Move(temporary, path);
            }
            finally
            {
                TryDelete(temporary);
            }
        }

        internal static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                ItemSyncDiagnostics.Warn("Could not remove temporary file " + Path.GetFileName(path) + ": " + exception.Message);
            }
        }
    }
}
