using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Renegades.Patching
{
    public sealed class TreeEntry
    {
        /// <summary>The name the INSTALL sees, and the name the mount line names. For our patches this is
        /// rg_patch_&lt;slot&gt;.tre - rg_patch_0026.tre and up, above the base client's own block - see
        /// <see cref="PatchNaming"/>.</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>The "%s" half of searchTree%s%d, exactly as the shipped cfg spells it.</summary>
        public string Flags { get; set; } = "00";

        /// <summary>The "%d" half, exactly as the shipped cfg spells it. Order in the file is load precedence.</summary>
        public int Priority { get; set; }

        /// <summary>
        /// The name the file sits under in the drop folder, when that differs from <see cref="Path"/>.
        /// Your .tre tool names a tree after what it contains (renegades.tre, a zone, a texture pass);
        /// the install and the cfg only ever see the slot-named patch file. Keeping both here means the
        /// mapping is committed and reviewable instead of living in whoever renamed the file that week.
        /// </summary>
        public string? Source { get; set; }
    }

    /// <summary>
    /// content/trees.json: which .tre files mount where, in the order the shipped client cfg had them.
    ///
    /// This exists because Updater.cpp hard-coded the whole mount list in C++, which is how
    /// hand-installed trees (dungeons.tre) silently vanished on the next patch. Mount order is
    /// content data now: it is diffable, reviewable, and needs no recompile.
    /// </summary>
    public sealed class TreeTable
    {
        public List<TreeEntry> Entries { get; set; } = new List<TreeEntry>();

        /// <summary>
        /// Slots a patch used to occupy, retired on purpose with <c>scan --retire</c> - a tree whose content
        /// was withdrawn, most often because two trees were combined into one.
        ///
        /// They are recorded rather than forgotten for one reason: the number in <c>rg_patch_0026.tre</c> is
        /// the slot, and a slot is never issued twice. If a retirement left no trace, the next new tree would
        /// be handed slot 26 and a reader comparing two published cfgs could not tell that a layer of content
        /// had come and gone - the gap would look like a mistake, which is how a mistake gets "fixed" by
        /// filling it in. It also tells <see cref="CfgIntegrity"/> that the gap in the ladder is deliberate,
        /// so the hole check stays a refusal for every other gap.
        /// </summary>
        public List<int> RetiredSlots { get; set; } = new List<int>();

        public static TreeTable Load(string path)
        {
            if (!File.Exists(path)) return new TreeTable();
            TreeTable? t = JsonSerializer.Deserialize<TreeTable>(File.ReadAllText(path, Encoding.UTF8), ManifestIo.JsonOptions);
            if (t == null) throw new InvalidDataException("tree table deserialized to null: " + path);
            if (t.Entries == null) t.Entries = new List<TreeEntry>();
            if (t.RetiredSlots == null) t.RetiredSlots = new List<int>();
            return t;
        }

        /// <summary>Mark a slot retired. Idempotent, and sorted so the file stays diffable however the
        /// retirements are ordered on the command line.</summary>
        public void Retire(int slot)
        {
            if (!RetiredSlots.Contains(slot))
            {
                RetiredSlots.Add(slot);
                RetiredSlots.Sort();
            }
        }

        public bool IsRetired(int slot) => RetiredSlots.Contains(slot);

        /// <summary>
        /// The highest slot this workspace has ever handed out - mounted now or retired - or -1 if it never
        /// handed out one. Numbering a new tree from this and not from the live entries is what keeps a
        /// retired slot out of circulation: after retiring the top tree, the entries' highest slot is below
        /// the one that was just withdrawn.
        /// </summary>
        public int HighestSlotIssued()
        {
            int highest = -1;
            foreach (TreeEntry e in Entries) if (e.Priority > highest) highest = e.Priority;
            foreach (int s in RetiredSlots) if (s > highest) highest = s;
            return highest;
        }

        public void Save(string path)
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(this, ManifestIo.JsonOptions), new UTF8Encoding(false));
        }

        public void ApplyTo(GameManifest manifest)
        {
            var byPath = new Dictionary<string, TreeEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (TreeEntry e in Entries)
            {
                string? norm = PathGuard.Normalize(e.Path, out string? _);
                if (norm == null) continue;
                byPath[norm] = e;
            }

            foreach (ManifestFile f in manifest.Files)
            {
                if (byPath.TryGetValue(f.Path, out TreeEntry e))
                {
                    f.TreePriority = e.Priority;
                    f.TreeFlags = e.Flags;
                }
                else
                {
                    f.TreePriority = null;
                    f.TreeFlags = null;
                }
            }

            // The renderer walks manifest order, so put declared trees first, in table order.
            manifest.Files.Sort((a, b) =>
            {
                int ai = IndexOf(a), bi = IndexOf(b);
                if (ai != bi) return ai.CompareTo(bi);
                return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
        }

        private int IndexOf(ManifestFile f)
        {
            for (int i = 0; i < Entries.Count; i++)
                if (string.Equals(Entries[i].Path, f.Path, StringComparison.OrdinalIgnoreCase)) return i;
            return Entries.Count;
        }

        /// <summary>
        /// One-time migration: read the mount list out of an existing, working swgemu_live.cfg so a
        /// hand-tuned install is reproduced exactly instead of re-derived from a rule that might be wrong.
        /// </summary>
        public static TreeTable ParseFromCfg(string cfgText)
        {
            var table = new TreeTable();
            foreach (string rawLine in (cfgText ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";") || line.StartsWith("[")) continue;

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();

                if (!key.StartsWith("searchTree_", StringComparison.OrdinalIgnoreCase)) continue;
                if (value.Length == 0) continue;

                // searchTree_<flags>_<priority>
                string[] parts = key.Split('_');
                if (parts.Length != 3) continue;
                if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int priority)) continue;

                string? norm = PathGuard.Normalize(value, out string? _);
                if (norm == null) continue;

                table.Entries.Add(new TreeEntry { Path = norm, Flags = parts[1], Priority = priority });
            }
            return table;
        }

        /// <summary>Duplicate keys are reported, never silently rewritten; see CfgRenderer.</summary>
        public List<string> DuplicateKeys()
        {
            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var dupes = new List<string>();
            foreach (TreeEntry e in Entries)
            {
                string key = e.Flags + "_" + e.Priority.ToString(CultureInfo.InvariantCulture);
                if (seen.ContainsKey(key))
                {
                    if (seen[key] == 1) dupes.Add(key);
                    seen[key]++;
                }
                else seen[key] = 1;
            }
            return dupes;
        }
    }
}
