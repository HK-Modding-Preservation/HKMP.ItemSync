namespace HkmpItemSync.Shared
{
    public static class Identifier
    {
        public const string Name = "ItemSync";
        public const string Version = "1.0.1.1";
        public const int ProtocolVersion = 6;
        public const int MaxPacketTextLength = 60000;
        public const int SnapshotChunkLength = 3000;
        public const int MaximumSnapshotBytes = 8 * 1024 * 1024;
        public const int MaximumSnapshotChunks = 4096;
        public const int MaximumSaveArchiveBytes = 8 * 1024 * 1024;
        private const int MinimumSaveChunkLength = 512;
        public const int SaveTransferChunkLength = 960;
        internal const string SavedRoomStarting = "The saved room is starting. Open the room browser and rejoin when it is ready.";
        internal const int MaximumProfileIndex = 99;
        internal const int TransferIntervalMilliseconds = 16;
        public const int MaximumSaveTransferChunks =
            ((((MaximumSaveArchiveBytes + 2) / 3) * 4) + MinimumSaveChunkLength - 1) / MinimumSaveChunkLength;
        public const int MaximumSaveArchiveFileBytes = 7 * 1024 * 1024;
        public const int SaveProfileArchiveVersion = 1;
        public const string SaveProfileArchiveMagic = "HKMPISV1";

        public static bool IsValidSaveTransferChunkCount(int byteCount, int chunkCount)
        {
            if (byteCount < 1 || byteCount > MaximumSaveArchiveBytes || chunkCount < 1) return false;
            var encodedLength = ((byteCount + 2) / 3) * 4;
            var minimumChunks = (encodedLength + SnapshotChunkLength - 1) / SnapshotChunkLength;
            var maximumChunks = (encodedLength + MinimumSaveChunkLength - 1) / MinimumSaveChunkLength;
            return chunkCount >= minimumChunks && chunkCount <= maximumChunks;
        }

        public static string CreateItemSyncId(string placementName, int itemIndex, string itemName)
        {
            return (placementName ?? string.Empty) + "/" + itemIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + (itemName ?? string.Empty);
        }
    }
}
