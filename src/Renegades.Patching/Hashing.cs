using System.IO;

using Renegades.Update;

namespace Renegades.Patching
{
    /// <summary>
    /// The hash names the manifest code uses. The work is done by <see cref="Renegades.Update.Hashing"/>,
    /// which is the one definition: the updater hashes downloaded files too and cannot reference this
    /// assembly. What stays here is the patch engine's stricter spelling - the digest length the manifest
    /// declares, and lower case only.
    /// </summary>
    public static class Hashing
    {
        public static string ToHex(byte[] bytes) => Update.Hashing.ToHex(bytes);

        public static string Sha256Stream(Stream input) => Update.Hashing.Sha256Stream(input);

        public static string Sha256File(string fullPath) => Update.Hashing.Sha256File(fullPath);

        public static string Sha256Bytes(byte[] data) => Update.Hashing.Sha256Bytes(data);

        public static bool IsSha256Hex(string? value)
            => Update.Hashing.IsLowercaseHexOfLength(value, ManifestConstants.Sha256HexLength);
    }
}
