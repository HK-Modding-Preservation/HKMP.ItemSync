using System;
using System.Globalization;
using System.IO;
using System.Text;
using HkmpItemSync.Diagnostics;
using HkmpItemSync.Shared;
using Newtonsoft.Json;

namespace HkmpItemSync.Server.Rooms
{
    internal sealed class SessionActivityLog
    {
        private string _session;
        private string _file;
        private bool _reportedFailure;

        internal void Append(RoomRecord room, SyncEventDto action, byte team, string previous = null)
        {
            try
            {
                var now = DateTime.UtcNow;
                if (_session != room.SessionId)
                {
                    var directory = Path.Combine(Path.GetDirectoryName(typeof(SessionActivityLog).Assembly.Location), "Sessions");
                    var stamp = now.ToString("yyyy-MM-dd_HH-mm-ss_fff", CultureInfo.InvariantCulture);
                    _file = Path.Combine(directory, stamp + "Z_" + Guid.ParseExact(room.SessionId, "N").ToString("N") + ".jsonl");
                    _session = room.SessionId;
                }
                var entry = new
                {
                    TimeUtc = now,
                    Room = room.Name,
                    room.RoomId,
                    room.SessionId,
                    action.EventId,
                    action.Sequence,
                    Player = action.SenderName,
                    PlayerId = action.SenderId,
                    Team = team,
                    Category = action.Category.ToString(),
                    Detail = action.Subcategory.ToString(),
                    Operation = action.Operation.ToString(),
                    action.ItemSyncId,
                    action.StateId,
                    Previous = previous,
                    Value = action.Payload
                };
                Directory.CreateDirectory(Path.GetDirectoryName(_file));
                File.AppendAllText(_file, JsonConvert.SerializeObject(entry, Formatting.None) + Environment.NewLine, new UTF8Encoding(false));
                _reportedFailure = false;
            }
            catch (Exception error)
            {
                if (!_reportedFailure)
                    ItemSyncDiagnostics.Warn("Could not write the host session log: " + error.GetBaseException().Message);
                _reportedFailure = true;
            }
        }
    }
}
