using System;
using System.IO;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Hkmp.Api.Client;
using Hkmp.Api.Server;

namespace HkmpItemSync.Diagnostics
{
    internal static class ItemSyncDiagnostics
    {
        private const long MaximumLogBytes = 8L * 1024L * 1024L;
        private const int MaximumQueuedLines = 8192;
        private const int MaximumBatchSize = 512;
        private static readonly object Gate = new object();
        private static readonly ConcurrentQueue<LogEntry> Queue = new ConcurrentQueue<LogEntry>();
        private static readonly object WarningGate = new object();
        private static readonly Dictionary<string, long> WarningLastWritten = new Dictionary<string, long>(StringComparer.Ordinal);
        private static readonly AutoResetEvent WakeWriter = new AutoResetEvent(false);
        private static long _sequence;
        private static string _logPath;
        private static Hkmp.Logging.ILogger _logger;
        private static Thread _writerThread;
        private static int _queuedLines;
        private static int _shutdownRequested;

        private sealed class LogEntry
        {
            public string Level;
            public string Line;
            public Hkmp.Logging.ILogger Logger;
        }

        internal static void InitializeClient(IClientApi api, Hkmp.Logging.ILogger logger)
        {
            if (api == null) throw new ArgumentNullException(nameof(api));
            Initialize(logger);
        }

        internal static void InitializeServer(IServerApi api, Hkmp.Logging.ILogger logger)
        {
            if (api == null) throw new ArgumentNullException(nameof(api));
            Initialize(logger);
        }

        private static void Initialize(Hkmp.Logging.ILogger logger)
        {
            if (logger != null) Volatile.Write(ref _logger, logger);
            EnsureWriterStarted();
        }

        internal static void Warn(string message)
        {
            var value = Sanitize(message ?? string.Empty);
            var now = DateTime.UtcNow.Ticks;
            lock (WarningGate)
            {
                if (WarningLastWritten.TryGetValue(value, out var previous) && now - previous < TimeSpan.FromSeconds(30).Ticks) return;
                if (WarningLastWritten.Count >= 1024 && !WarningLastWritten.ContainsKey(value))
                    WarningLastWritten.Clear();
                WarningLastWritten[value] = now;
            }
            Write("WARN", "GENERAL", value);
        }

        internal static void Error(string message)
        {
            Write("ERROR", "GENERAL", message);
        }

        [System.Diagnostics.Conditional("ITEMSYNC_TRACE")]
        internal static void Record(string area, string action, string details = null)
        {
            Write("TRACE", area, action + (string.IsNullOrWhiteSpace(details) ? string.Empty : " | " + details));
        }

        private static void Write(string level, string area, string message)
        {
            if (Volatile.Read(ref _shutdownRequested) != 0) return;
            EnsureWriterStarted();
            var sequence = Interlocked.Increment(ref _sequence);
            var line = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") +
                " | " + sequence.ToString("D8") +
                " | " + level +
                " | " + Sanitize(area) +
                " | " + Sanitize(message);
            var entry = new LogEntry { Level = level, Line = line, Logger = Volatile.Read(ref _logger) };
            var count = Interlocked.Increment(ref _queuedLines);
            if (count > MaximumQueuedLines)
            {
                Interlocked.Decrement(ref _queuedLines);
                if (string.Equals(level, "TRACE", StringComparison.Ordinal)) return;
                if (Queue.TryDequeue(out _))
                {
                    Queue.Enqueue(entry);
                    WakeWriter.Set();
                }
                return;
            }

            Queue.Enqueue(entry);
            WakeWriter.Set();
        }

        private static void EnsureWriterStarted()
        {
            if (Volatile.Read(ref _writerThread) != null) return;
            lock (Gate)
            {
                if (_writerThread == null)
                {
                    _writerThread = new Thread(WriterLoop)
                    {
                        IsBackground = true,
                        Name = "HKMP.ItemSync.Diagnostics"
                    };
                    _writerThread.Start();
                }
            }
        }

        private static void WriterLoop()
        {
            StreamWriter writer = null;
            try
            {
                while (true)
                {
                    if (Queue.IsEmpty && Volatile.Read(ref _shutdownRequested) == 0) WakeWriter.WaitOne();
                    var batch = new List<LogEntry>(MaximumBatchSize);
                    while (batch.Count < MaximumBatchSize && Queue.TryDequeue(out var entry))
                    {
                        Interlocked.Decrement(ref _queuedLines);
                        batch.Add(entry);
                    }

                    if (batch.Count > 0)
                    {
                        try
                        {
                            if (writer == null) writer = OpenWriter();
                            if (writer.BaseStream.Length >= MaximumLogBytes)
                            {
                                writer.Dispose();
                                writer = null;
                                lock (Gate) RotateIfNeeded(ResolveLogPath());
                                writer = OpenWriter();
                            }

                            var flush = false;
                            foreach (var entry in batch)
                            {
                                writer.WriteLine(entry.Line);
                                if (!string.Equals(entry.Level, "TRACE", StringComparison.Ordinal))
                                {
                                    flush |= string.Equals(entry.Level, "WARN", StringComparison.Ordinal) ||
                                             string.Equals(entry.Level, "ERROR", StringComparison.Ordinal);
                                    WriteToHkmpLogger(entry);
                                }
                            }
                            if (flush || Queue.IsEmpty) writer.Flush();
                        }
                        catch
                        {
                            if (writer != null)
                            {
                                try { writer.Dispose(); }
                                catch { }
                                writer = null;
                            }
                        }
                    }

                    if (Volatile.Read(ref _shutdownRequested) != 0 && Queue.IsEmpty) break;
                }
            }
            finally
            {
                if (writer != null)
                {
                    try { writer.Flush(); }
                    catch { }
                    try { writer.Dispose(); }
                    catch { }
                }
            }
        }

        private static StreamWriter OpenWriter()
        {
            string primaryPath;
            lock (Gate) primaryPath = ResolveLogPath();
            try
            {
                return OpenWriterAt(primaryPath);
            }
            catch
            {
                var fallbackPath = Path.Combine(Path.GetTempPath(), "HKMP.ItemSync", "Logs", "ItemSync-diagnostics.log");
                var fallbackWriter = OpenWriterAt(fallbackPath);
                lock (Gate) _logPath = fallbackPath;
                return fallbackWriter;
            }
        }

        private static StreamWriter OpenWriterAt(string path)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
            return new StreamWriter(stream, new UTF8Encoding(false), 65536);
        }

        private static void WriteToHkmpLogger(LogEntry entry)
        {
            if (entry == null || entry.Logger == null) return;
            try
            {
                if (string.Equals(entry.Level, "ERROR", StringComparison.Ordinal)) entry.Logger.Error(entry.Line);
                else if (string.Equals(entry.Level, "WARN", StringComparison.Ordinal)) entry.Logger.Warn(entry.Line);
                else if (string.Equals(entry.Level, "INFO", StringComparison.Ordinal)) entry.Logger.Info(entry.Line);
            }
            catch
            {
            }
        }

        internal static void Shutdown()
        {
            Interlocked.Exchange(ref _shutdownRequested, 1);
            WakeWriter.Set();
            Thread thread;
            lock (Gate) thread = _writerThread;
            if (thread != null && thread != Thread.CurrentThread) thread.Join(1500);
        }

        private static string ResolveLogPath()
        {
            if (!string.IsNullOrEmpty(_logPath)) return _logPath;
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile)) profile = Path.GetTempPath();
            _logPath = Path.Combine(profile, "AppData", "LocalLow", "Team Cherry", "Hollow Knight",
                "HKMP.ItemSync", "Logs", "ItemSync-diagnostics.log");
            return _logPath;
        }

        private static void RotateIfNeeded(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaximumLogBytes) return;
            var previous = path + ".1";
            if (File.Exists(previous)) File.Delete(previous);
            File.Move(path, previous);
        }

        private static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var normalized = value.Replace('\r', ' ').Replace('\n', ' ');
            return normalized.Length <= 12000 ? normalized : normalized.Substring(0, 12000);
        }
    }
}
