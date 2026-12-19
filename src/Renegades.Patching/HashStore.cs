using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Renegades.Patching
{
    public sealed class LocalEntry
    {
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
        public long MtimeUtcTicks { get; set; }
    }

    /// <summary>
    /// launcher-state.json: what the launcher believes is on disk, plus the build it last applied.
    /// Hashing 3.1 GB on every launch is wasteful, so a file whose size and mtime match a cached
    /// entry is trusted; anything else is rehashed. Verify bypasses the cache entirely.
    /// </summary>
    public sealed class LocalState
    {
        public int AppliedBuild { get; set; } = -1;
        public string Channel { get; set; } = "live";
        public string Updated { get; set; } = string.Empty;

        /// <summary>
        /// Windows paths are case-insensitive, and System.Text.Json replaces this property with a plain
        /// case-sensitive Dictionary when it deserializes - which silently duplicated entries whenever a
        /// manifest spelled a path differently than the state file did, so the file re-hashed on every
        /// launch and orphan tracking lost track of it. The setter rebuilds with the right comparer, so
        /// the invariant holds no matter who constructs the dictionary.
        /// </summary>
        private Dictionary<string, LocalEntry> _files = NewMap();

        public Dictionary<string, LocalEntry> Files
        {
            get => _files;
            set => _files = value == null ? NewMap() : new Dictionary<string, LocalEntry>(value, StringComparer.OrdinalIgnoreCase);
        }

        private static Dictionary<string, LocalEntry> NewMap() => new Dictionary<string, LocalEntry>(StringComparer.OrdinalIgnoreCase);

        public static LocalState Load(string path)
        {
            if (!File.Exists(path)) return new LocalState();
            try
            {
                LocalState? s = JsonSerializer.Deserialize<LocalState>(File.ReadAllText(path, Encoding.UTF8), ManifestIo.JsonOptions);
                if (s == null) return new LocalState();
                if (s.Files == null) s.Files = new Dictionary<string, LocalEntry>(StringComparer.OrdinalIgnoreCase);
                return s;
            }
            catch (JsonException)
            {
                // Corrupt state must degrade to "rehash everything", never to "assume current".
                return new LocalState();
            }
        }

        public void Save(string path)
        {
            Updated = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(this, ManifestIo.JsonOptions), new UTF8Encoding(false));
        }

        public bool TryGet(string normalizedPath, out LocalEntry entry)
        {
            return Files.TryGetValue(normalizedPath, out entry!);
        }

        public void Put(string normalizedPath, string sha256, long size, long mtimeUtcTicks)
        {
            Files[normalizedPath] = new LocalEntry { Sha256 = sha256, Size = size, MtimeUtcTicks = mtimeUtcTicks };
        }

        public void Remove(string normalizedPath) => Files.Remove(normalizedPath);
    }
}
