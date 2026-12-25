using System;

namespace HkmpItemSync.Shared
{
    internal sealed class SnapshotSend
    {
        private readonly string _encoded;
        private readonly int _chunkLength;
        public string TransferId { get; } = Guid.NewGuid().ToString("N");
        public string RoomId { get; }
        public string SessionId { get; }
        public int ChunkCount { get; }
        public int Index { get; private set; }

        public SnapshotSend(byte[] bytes, string roomId, string sessionId)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > Identifier.MaximumSnapshotBytes)
                throw new ArgumentOutOfRangeException(nameof(bytes));
            RoomId = roomId;
            SessionId = sessionId;
            _encoded = Convert.ToBase64String(bytes);
            var minimum = (_encoded.Length + Identifier.MaximumSnapshotChunks - 1) / Identifier.MaximumSnapshotChunks;
            _chunkLength = Math.Max(960, minimum);
            if (_chunkLength > Identifier.SnapshotChunkLength) throw new InvalidOperationException("Snapshot exceeds the chunk limit.");
            ChunkCount = (_encoded.Length + _chunkLength - 1) / _chunkLength;
        }

        public string CurrentChunk()
        {
            var offset = Index * _chunkLength;
            return _encoded.Substring(offset, Math.Min(_chunkLength, _encoded.Length - offset));
        }

        public bool Advance()
        {
            return ++Index < ChunkCount;
        }
    }
}
