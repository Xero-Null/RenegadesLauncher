using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Renegades.Patching
{
    /// <summary>
    /// Detached RSA-SHA256 signature over the exact bytes of manifest.json.
    ///
    /// RSA (not Ed25519) because the launcher must run on Win7 SP1 / .NET Framework 4.8, where
    /// RSA and SHA-256 are in-box and need no native dependency. The public key is pinned in the
    /// launcher executable; the private key never ships and never gets committed.
    ///
    /// This replaces the old behaviour of downloading an unsigned .exe over plain HTTP and running
    /// it as Administrator.
    /// </summary>
    public static class ManifestSigner
    {
        private const int DefaultKeyBits = 3072;

        private sealed class KeyFile
        {
            public string Kind { get; set; } = "";      // "public" | "private"
            public string N { get; set; } = "";
            public string E { get; set; } = "";
            public string? D { get; set; }
            public string? P { get; set; }
            public string? Q { get; set; }
            public string? DP { get; set; }
            public string? DQ { get; set; }
            public string? IQ { get; set; }
        }

        public static void GenerateKeyPair(string privatePath, string publicPath)
        {
            using (var rsa = RSA.Create())
            {
                rsa.KeySize = DefaultKeyBits;
                RSAParameters p = rsa.ExportParameters(true);

                var pub = new KeyFile
                {
                    Kind = "public",
                    N = Convert.ToBase64String(p.Modulus!),
                    E = Convert.ToBase64String(p.Exponent!)
                };
                var pri = new KeyFile
                {
                    Kind = "private",
                    N = Convert.ToBase64String(p.Modulus!),
                    E = Convert.ToBase64String(p.Exponent!),
                    D = Convert.ToBase64String(p.D!),
                    P = Convert.ToBase64String(p.P!),
                    Q = Convert.ToBase64String(p.Q!),
                    DP = Convert.ToBase64String(p.DP!),
                    DQ = Convert.ToBase64String(p.DQ!),
                    IQ = Convert.ToBase64String(p.InverseQ!)
                };

                WriteKey(privatePath, pri);
                WriteKey(publicPath, pub);
            }
        }

        private static void WriteKey(string path, KeyFile key)
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(key, ManifestIo.JsonOptions), new UTF8Encoding(false));
        }

        public static RSA LoadPublicKey(string publicPath) => LoadPublicKeyJson(File.ReadAllText(publicPath, Encoding.UTF8));

        /// <summary>
        /// The launcher's copy of this JSON is an embedded resource, not a file: a key sitting in the game
        /// folder can be swapped alongside a forged manifest, which would make the signature check verify
        /// the attacker's own key. This overload is what lets the launcher keep its key inside its own exe.
        /// </summary>
        public static RSA LoadPublicKeyJson(string json)
        {
            KeyFile k = JsonSerializer.Deserialize<KeyFile>(json, ManifestIo.JsonOptions)
                        ?? throw new InvalidDataException("could not read the public key");
            if (k.Kind != "public") throw new InvalidDataException("the key is not a public key");
            if (string.IsNullOrEmpty(k.N) || string.IsNullOrEmpty(k.E))
                throw new InvalidDataException("the public key has no modulus or exponent");

            var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters
            {
                Modulus = Convert.FromBase64String(k.N),
                Exponent = Convert.FromBase64String(k.E)
            });
            return rsa;
        }

        public static RSA LoadPrivateKey(string privatePath)
        {
            KeyFile k = JsonSerializer.Deserialize<KeyFile>(File.ReadAllText(privatePath, Encoding.UTF8), ManifestIo.JsonOptions)
                        ?? throw new InvalidDataException("could not read private key: " + privatePath);
            if (k.Kind != "private") throw new InvalidDataException("key file is not a private key: " + privatePath);

            var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters
            {
                Modulus = Convert.FromBase64String(k.N),
                Exponent = Convert.FromBase64String(k.E),
                D = Decode(k.D),
                P = Decode(k.P),
                Q = Decode(k.Q),
                DP = Decode(k.DP),
                DQ = Decode(k.DQ),
                InverseQ = Decode(k.IQ)
            });
            return rsa;
        }

        private static byte[]? Decode(string? s) => string.IsNullOrEmpty(s) ? null : Convert.FromBase64String(s!);

        public static string SignFile(string dataPath, RSA privateKey)
            => SignBytes(File.ReadAllBytes(dataPath), privateKey);

        /// <summary>The signature over bytes in memory - what a test, or a CI job, needs.</summary>
        public static string SignBytes(byte[] data, RSA privateKey)
        {
            byte[] sig = privateKey.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return Convert.ToBase64String(sig);
        }

        public static void SignAndWrite(string dataPath, string signaturePath, RSA privateKey)
        {
            File.WriteAllText(signaturePath, SignFile(dataPath, privateKey), new UTF8Encoding(false));
        }

        /// <summary>Verifies the signature covers the exact bytes of the manifest file.</summary>
        public static bool VerifyFile(string dataPath, string signaturePath, RSA publicKey)
        {
            if (!File.Exists(dataPath) || !File.Exists(signaturePath)) return false;
            return VerifyBytes(File.ReadAllBytes(dataPath),
                               File.ReadAllText(signaturePath, Encoding.UTF8).Trim(), publicKey);
        }

        /// <summary>
        /// The same check over bytes already in memory, which is how the launcher uses it: the manifest
        /// arrives over HTTP and is never written to disk before it is verified. A manifest that fails
        /// here must not reach the filesystem at all, or a failed patch leaves a lie sitting in the game
        /// folder for the next run to read.
        /// </summary>
        public static bool VerifyBytes(byte[] data, string signatureBase64, RSA publicKey)
        {
            byte[] sig;
            try { sig = Convert.FromBase64String(signatureBase64.Trim()); }
            catch (FormatException) { return false; }

            try { return publicKey.VerifyData(data, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); }
            catch (CryptographicException) { return false; }
        }
    }
}
