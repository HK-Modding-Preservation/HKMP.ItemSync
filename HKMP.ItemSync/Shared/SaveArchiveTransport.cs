using System.IO;
using System.IO.Compression;

namespace HkmpItemSync.Shared
{
    internal static class SaveArchiveTransport
    {
        internal static byte[] EncodeDownload(byte[] archive, bool acceptsCompression)
        {
            if (!acceptsCompression || archive.Length < 32 * 1024) return archive;

            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionLevel.Fastest, true))
                    gzip.Write(archive, 0, archive.Length);

                return output.Length < archive.Length ? output.ToArray() : archive;
            }
        }

        internal static byte[] DecodeDownload(byte[] payload)
        {
            if (payload.Length < 2 || payload[0] != 0x1f || payload[1] != 0x8b) return payload;

            using (var input = new MemoryStream(payload, false))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                var buffer = new byte[8192];
                int count;
                while ((count = gzip.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + count > Identifier.MaximumSaveArchiveBytes)
                        throw new InvalidDataException("The decompressed shared save exceeds the archive size limit.");
                    output.Write(buffer, 0, count);
                }
                return output.ToArray();
            }
        }
    }
}
