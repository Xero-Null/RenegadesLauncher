using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Renegades.Update
{
    /// <summary>
    /// SHA-256, in one place.
    ///
    /// This lives in <c>Renegades.Update</c> rather than <c>Renegades.Patching</c> for the same reason
    /// the transport does: the updater hashes too, and the updater cannot reference the patch engine. Two
    /// hash helpers is how a verification pass ends up comparing hashes computed slightly differently -
    /// which never shows up until a file that should match does not.
    ///
    /// <see cref="Renegades.Patching.Hashing"/> still exists and is what the manifest code calls; it is a
    /// thin cover over this, keeping the patch engine's stricter spelling checks.
    /// </summary>
    public static class Hashing
    {
        private const int BufferSize = 128 * 1024;

        /// <summary>Length of a SHA-256 digest written as hex.</summary>
        public const int Sha256HexLength = 64;

        public static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public static string Sha256Stream(Stream input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(input);
                return ToHex(hash);
            }
        }

        /// <summary>
        /// Hash a file. Sequential read with SequentialScan: a 163 MB .tre hashes in well under a second
        /// and never gets loaded whole into memory.
        ///
        /// <c>FileShare.ReadWrite</c> deliberately. The engine hashes a <c>.part</c> nobody else has open,
        /// but the updater also hashes files sitting in a game folder that an antivirus scanner may be
        /// reading at the same instant. Asking for a share mode that conflicts turns "verify what we just
        /// installed" into a failure that looks like a bad install.
        /// </summary>
        public static string Sha256File(string fullPath)
        {
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                                           BufferSize, FileOptions.SequentialScan))
            {
                return Sha256Stream(fs);
            }
        }

        /// <summary>
        /// <see cref="Sha256File"/> for callers that must not throw: a missing, locked or unreadable file
        /// answers null. A null here means "we could not tell", which is a different fact from "it hashed
        /// to something wrong", and callers that compare two hashes have to fail on the null rather than
        /// treat it as a mismatch.
        /// </summary>
        public static string? TrySha256File(string fullPath)
        {
            try { return Sha256File(fullPath); }
            catch (Exception) { return null; }
        }

        public static string Sha256Bytes(byte[] data)
        {
            using (var sha = SHA256.Create())
                return ToHex(sha.ComputeHash(data));
        }

        /// <summary>
        /// True when both paths name files we could read and those files are byte-identical.
        ///
        /// This is what the updater proves after a swap: that the file on disk IS the file it staged. It
        /// replaced reading the version back out of the file, because <c>FileVersionInfo</c> is cached per
        /// path inside a process, so a process that swaps a file can be served the version the OLD file
        /// reported and then report a successful swap as a failure. Two hashes have no such cache.
        /// </summary>
        public static bool FilesMatch(string? pathA, string? pathB)
        {
            if (string.IsNullOrEmpty(pathA) || string.IsNullOrEmpty(pathB)) return false;

            string? a = TrySha256File(pathA!);
            if (a == null) return false;
            string? b = TrySha256File(pathB!);
            if (b == null) return false;

            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>A SHA-256 digest in hex. Case-insensitive, because tools disagree: sha256sum prints
        /// lower case, PowerShell's Get-FileHash prints upper case, and a checksum file a human generated
        /// is worth accepting from either.</summary>
        public static bool IsSha256Hex(string? value) => IsHexOfLength(value, Sha256HexLength);

        public static bool IsHexOfLength(string? value, int length)
        {
            if (value == null || value.Length != length) return false;
            for (int i = 0; i < value.Length; i++)
                if (!IsHexChar(value[i])) return false;
            return true;
        }

        /// <summary>Hex of a given length, lower case only. The manifest's spelling: a digest that arrives
        /// in capitals is not something the signing tool wrote, so the manifest reader refuses it.</summary>
        public static bool IsLowercaseHexOfLength(string? value, int length)
        {
            if (value == null || value.Length != length) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!ok) return false;
            }
            return true;
        }

        private static bool IsHexChar(char c)
            => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
    }
}
