using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Renegades.Patching
{
    public static class Hashing
    {
        private const int BufferSize = 128 * 1024;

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

        public static string Sha256File(string fullPath)
        {
            // Sequential read with FileOptions.SequentialScan; a 162 MB .tre should hash in well
            // under a second, and we never load one whole into memory.
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan))
            {
                return Sha256Stream(fs);
            }
        }

        public static string Sha256Bytes(byte[] data)
        {
            using (var sha = SHA256.Create())
                return ToHex(sha.ComputeHash(data));
        }

        public static bool IsSha256Hex(string? value)
        {
            if (value == null || value.Length != ManifestConstants.Sha256HexLength) return false;
            foreach (char c in value)
            {
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!ok) return false;
            }
            return true;
        }
    }
}
