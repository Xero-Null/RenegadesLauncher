using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using Renegades.Patching;

namespace Renegades.Launcher
{
    /// <summary>
    /// Where this launcher gets its orders, and the key it checks them against.
    ///
    /// Two facts live here and nothing else in the program repeats them. The URL is the bucket that
    /// `patchtool publish` uploads to; the key is the one `patchtool keygen` made and `sign` uses. If
    /// either drifts from the patcher side, the launcher's answer is a refusal, not a wrong install -
    /// which is the whole point of pinning a public key inside the exe.
    /// </summary>
    internal static class Feed
    {
        // This must equal "baseUrl" in the patcher's patchtool.config.json; the guard test
        // FeedConsistencyTests.The_launcher_feed_and_the_patcher_baseUrl_are_the_same_host fails the build
        // when they drift. The blob URLs inside the manifest are built from that same base, so a launcher
        // pointing somewhere else cannot fetch anything the manifest describes anyway - but the first error
        // a player would see is "could not reach the patch server", which is a confusing way to say "this
        // launcher was built for a different feed".
        //
        // This one is permanent for every launcher already handed out: a compiled-in constant cannot be
        // patched by the feed it points at. That is why the feed is a custom hostname on the domain we
        // control, so moving the bytes later is a DNS change and not a new launcher download.
        public const string BaseUrl = "https://patches.swgrenegades.com";

        public static string ManifestUrl => ManifestFeed.ManifestUrlFor(BaseUrl);

        /// <summary>
        /// The public key is an embedded resource, not a file next to the exe. A key sitting in the game
        /// folder can be replaced by whoever replaced the manifest, which would make the signature check
        /// verify the attacker's own key - the one check this whole design exists to have.
        /// </summary>
        private const string KeyResourceSuffix = "keys.manifest.public.json";

        public static RSA PublicKey()
        {
            Assembly self = Assembly.GetExecutingAssembly();

            string? name = null;
            foreach (string candidate in self.GetManifestResourceNames())
                if (candidate.EndsWith(KeyResourceSuffix, StringComparison.OrdinalIgnoreCase)) { name = candidate; break; }

            if (name == null)
                throw new InvalidOperationException(
                    "this launcher was built without a signing key embedded, so it cannot check the patch feed. "
                    + "Rename the resource " + KeyResourceSuffix + " into the exe, or rebuild from the "
                    + "RenegadesLauncher solution, which embeds src/Renegades.Launcher/keys/manifest.public.json.");

            using (Stream? s = self.GetManifestResourceStream(name))
            {
                if (s == null) throw new InvalidOperationException("the embedded public key could not be read: " + name);
                using (var reader = new StreamReader(s))
                    return ManifestSigner.LoadPublicKeyJson(reader.ReadToEnd());
            }
        }
    }
}
