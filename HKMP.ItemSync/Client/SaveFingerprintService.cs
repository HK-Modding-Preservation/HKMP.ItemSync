using System.Linq;

namespace HkmpItemSync.Client
{
    internal static class SaveFingerprintService
    {
        public static bool IsValidFingerprint(string value)
        {
            return value != null && value.Length == 64 && value.All(character =>
                character >= '0' && character <= '9' ||
                character >= 'A' && character <= 'F' ||
                character >= 'a' && character <= 'f');
        }
    }
}
