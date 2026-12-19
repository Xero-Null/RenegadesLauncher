using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Renegades.Patching
{
    public sealed class CfgIntegrityResult
    {
        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();

        /// <summary>Facts about this mount list that are neither a fault nor something to act on - a slot
        /// retired on purpose, for instance. Printed unmarked, and kept out of Warnings so a deliberate
        /// state never arrives in the colour reserved for "do something about this".</summary>
        public List<string> Notes { get; } = new List<string>();

        public int BaseMounts { get; set; }
        public int OurMounts { get; set; }
        public int TotalMounts { get; set; }
        public int MaxSearchPriority { get; set; }

        public bool IsValid => Errors.Count == 0;
    }

    /// <summary>
    /// Proves the cfg a client will receive is complete, before it is signed and uploaded.
    ///
    /// The generated swgemu_live.cfg has to name EVERY tree the client must mount: all 51 of the base
    /// client's own trees, plus every one of ours, in an order that puts our newest patch on top. It is
    /// the one published artifact where a mistake is invisible to every other check in the pipeline. A
    /// missing base line means the player's own content stops loading. A mount naming a file we never
    /// published means the same. A priority above maxSearchPriority means the client reads the list and
    /// stops before reaching our patch. In all three cases every file hash is still correct, every blob
    /// still matches, and the patch "succeeds".
    ///
    /// So completeness is asserted here, in the same library the launcher uses to render the file, and
    /// the tool refuses to publish when it fails.
    /// </summary>
    public static class CfgIntegrity
    {
        /// <summary>Base-client trees come in numbered families (data_sample_00..04, patch_00..10,
        /// patch_11_00..03). A family with a hole in it is a truncated list, and this repo produced exactly
        /// that once by retyping the list by hand - silently dropping data_sample_00.tre.</summary>
        private static readonly Regex NumberedFamily =
            new Regex(@"^(?<family>.+_)(?<index>\d+)\.tre$", RegexOptions.IgnoreCase);

        /// <param name="previouslyPublished">
        /// Paths the manifest already published to clients. A declared tree missing from the new manifest is
        /// silent content loss when it is in this set, and a workspace waiting for its content when it is not -
        /// which is what a setup that has to publish the server address before any tree exists looks like.
        /// Null means nothing has ever been published.
        /// </param>
        public static CfgIntegrityResult Check(string template, TreeTable ourTrees, GameManifest manifest,
            ICollection<string>? previouslyPublished = null)
        {
            var r = new CfgIntegrityResult();

            // ---- the base block: is the player's own game still fully named? -------------------------
            List<TreeEntry> baseClient = CfgRenderer.TemplateMounts(template ?? string.Empty);
            r.BaseMounts = baseClient.Count;
            if (baseClient.Count == 0)
                r.Errors.Add("cfg template names no base-client tree; every client would lose its own game content");

            var baseNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TreeEntry e in baseClient) baseNames.Add(e.Path);

            foreach (string hole in FamilyHoles(baseClient))
                r.Errors.Add("base-client tree family has a hole: " + hole);

            int highestBase = -1;
            foreach (TreeEntry e in baseClient) if (e.Priority > highestBase) highestBase = e.Priority;

            // ---- our trees: named, mounted, and above the base block ---------------------------------
            var ourPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ourSlots = new List<int>();

            foreach (TreeEntry e in ourTrees.Entries)
            {
                string? norm = PathGuard.Normalize(e.Path, out string? err);
                if (norm == null) { r.Errors.Add("trees.json has a refused path: " + e.Path + " (" + err + ")"); continue; }

                if (!ourPaths.Add(norm))
                {
                    r.Errors.Add("trees.json mounts '" + norm + "' twice; the second mount line is dead weight and which copy wins becomes a matter of list order alone");
                    continue;
                }

                if (baseNames.Contains(norm))
                    r.Errors.Add("trees.json mounts '" + norm + "', a base-client tree - we do not publish or remount the player's own game");

                if (!PatchNaming.TryParse(norm, out int claimed))
                {
                    r.Warnings.Add("trees.json mounts '" + norm + "' with no patch number in its name: the cfg no longer says which slot wins over which");
                    continue;
                }

                ourSlots.Add(claimed);

                // A slot that has been retired stays retired. Filling the gap looks like repairing it - the
                // ladder is unbroken again, every name matches its slot, every hash verifies - and it puts a
                // second, different tree into a slot some client's cfg history already names.
                if (ourTrees.IsRetired(claimed))
                    r.Errors.Add("slot " + claimed.ToString(CultureInfo.InvariantCulture) + " is retired and is never issued"
                        + " again: mount this above the highest slot instead of filling the gap it left");

                // The name states a slot and the mount line states a slot. If they disagree, the client is
                // being told which copy of a file wins, and told wrongly - by the one mechanism that
                // decides it. Naming from the slot is what makes this check a tautology rather than a hope.
                if (claimed != e.Priority)
                    r.Errors.Add("mount name and slot disagree: " + norm + " is named for slot " + claimed
                        + " but mounts at searchTree_" + (string.IsNullOrEmpty(e.Flags) ? "00" : e.Flags) + "_"
                        + e.Priority.ToString(CultureInfo.InvariantCulture) + "; the file is named after the slot it has to sit in");
            }

            // Our own ladder has to be unbroken. The range starts at our lowest slot, not at 0: slots
            // 0..25 belong to the base client and are legitimately absent here.
            //
            // The gap that is allowed is a slot recorded as retired. Retiring a tree is a decision
            // with a paper trail (trees.json), so the gap it leaves is stated rather than refused - while an
            // unexplained gap stays an error, because that is a layer of content gone missing with every
            // hash still verifying. The retired slot also stays out of circulation for new trees, which is
            // what makes the gap permanent instead of something a later scan quietly fills in.
            foreach (int hole in PatchNaming.Holes(ourSlots))
            {
                if (ourTrees.IsRetired(hole))
                {
                    r.Notes.Add(RetirementNote(hole, previouslyPublished));
                    continue;
                }
                r.Errors.Add("patch numbering has a hole: nothing mounts at slot " + hole.ToString(CultureInfo.InvariantCulture)
                    + " (" + PatchNaming.Name(hole) + "), so a layer of content is missing between our lowest and highest patches");
            }

            // A retired slot outside the live range leaves no hole to explain - retiring the top tree simply
            // shortens the ladder - so it is stated here instead, and the record stays visible either way.
            var live = new HashSet<int>(ourSlots);
            foreach (int s in ourTrees.RetiredSlots)
            {
                if (live.Contains(s)) continue;
                string note = RetirementNote(s, previouslyPublished);
                if (!r.Notes.Contains(note)) r.Notes.Add(note);
            }

            // ---- a patch clients already have, disappearing -------------------------------------------
            //
            // A path the published manifest ships, absent from the new one with no retirement on the record,
            // is the silent version of the same event: the file drops out of the cfg, the launcher deletes it
            // from every install, and every remaining hash still verifies. Declaring it retired is one flag on
            // the command line, so a run that cannot say why the file is gone is refused rather than trusted.
            if (previouslyPublished != null)
            {
                var shipping = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ManifestFile f in manifest.Files) shipping.Add(f.Path);

                foreach (string p in previouslyPublished)
                {
                    if (shipping.Contains(p)) continue;
                    // Still declared in trees.json, just not shipped this time: that is the case the
                    // mount-vs-declaration comparison below already reports. One fact, one line.
                    if (ourPaths.Contains(p)) continue;
                    if (!PatchNaming.TryParse(p, out int slot)) continue;   // not one of our trees
                    if (ourTrees.IsRetired(slot)) continue;
                    r.Errors.Add("'" + p + "' is in the published manifest and gone from this one, with no retirement"
                        + " on the record: clients that installed it would delete it. Put it back, or retire it:"
                        + "   scan --retire " + p);
                }
            }

            // ---- what the client will actually be told -----------------------------------------------
            CfgRenderResult rendered;
            try
            {
                rendered = CfgRenderer.Render(template ?? string.Empty, manifest.Files);
            }
            catch (CfgRenderException ex)
            {
                r.Errors.Add("cfg cannot be rendered: " + ex.Message);
                return r;
            }

            r.MaxSearchPriority = rendered.MaxSearchPriority;
            r.TotalMounts = TreeTable.ParseFromCfg(rendered.Text).Entries.Count;

            int ourMounted = 0, highestOur = highestBase;
            var mountedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ManifestFile f in manifest.Files)
            {
                bool isTree = f.Path.EndsWith(PatchNaming.Extension, StringComparison.OrdinalIgnoreCase);
                if (f.TreePriority.HasValue)
                {
                    ourMounted++;
                    mountedPaths.Add(f.Path);
                    if (f.TreePriority.Value > highestOur) highestOur = f.TreePriority.Value;

                    // Also checked on the manifest side, not only against trees.json: a hand-edited
                    // manifest can mount a correctly named file at a slot its name does not state, and the
                    // cfg clients receive is rendered from the manifest.
                    if (!PatchNaming.MatchesSlot(f.Path, f.TreePriority.Value))
                        r.Errors.Add("published tree " + f.Path + " mounts at slot "
                            + f.TreePriority.Value.ToString(CultureInfo.InvariantCulture)
                            + ", which its name does not state. Name it " + PatchNaming.Name(f.TreePriority.Value)
                            + " in the drop folder (or drop the trees.json entry and let scan mount it).");
                }
                else if (isTree)
                {
                    r.Errors.Add("published .tre '" + f.Path + "' has no mount line; it costs egress and loads for nobody");
                }
            }
            r.OurMounts = ourMounted;

            // Declared mounts and published mounts must be the same set - but the two ways they can disagree are
            // different failures, and only one of them is fatal.
            //
            // A tree clients already have disappearing from the manifest is silent content loss: the cfg is
            // regenerated, the mount line goes away, and every file hash still passes. Error.
            //
            // A tree trees.json reserves whose file has never been published is a workspace waiting for its
            // content - exactly what a setup looks like when the server address is the thing that has to go out
            // first. The declaration stays on purpose, because the slot it names is claimed and slots are never
            // reused, so the run says so and carries on rather than making the maintainer delete the record.
            if (mountedPaths.Count != ourPaths.Count)
            {
                foreach (string p in ourPaths)
                {
                    if (mountedPaths.Contains(p)) continue;
                    if (WasPublished(previouslyPublished, p))
                        r.Errors.Add("the mount for '" + p + "' is being dropped: the published manifest ships that file, so"
                            + " clients have it and the regenerated cfg would stop mounting it. Put the file back in the"
                            + " drop folder, or say the withdrawal is intended:   scan --retire " + p);
                    else
                        r.Warnings.Add("not published yet: trees.json declares '" + p + "' but its content is not in the drop"
                            + " folder, so no client mounts it until scan publishes it. The declaration stays - that slot is taken.");
                }
                foreach (string p in mountedPaths)
                    if (!ourPaths.Contains(p))
                        r.Errors.Add("the manifest mounts '" + p + "' but trees.json does not declare it; add the entry or unmount the file");
            }

            if (r.TotalMounts != r.BaseMounts + ourMounted)
                r.Errors.Add("rendered cfg has " + r.TotalMounts + " mount lines, expected " + r.BaseMounts
                    + " base + " + ourMounted + " ours; something dropped out of the list");

            if (r.MaxSearchPriority <= highestOur)
                r.Errors.Add("maxSearchPriority " + r.MaxSearchPriority.ToString(CultureInfo.InvariantCulture)
                    + " does not reach the highest mount (" + highestOur.ToString(CultureInfo.InvariantCulture)
                    + "); the client stops reading the list before our patch loads");

            foreach (string key in rendered.DuplicateTreeKeys)
                r.Errors.Add("searchTree_" + key + " is claimed by more than one of our mounts; which one wins is decided by list order alone");

            // A state, not something to act on: a workspace that ships only the server address stays like this
            // for as long as the owner wants, and an orange line that never goes away is an orange line that
            // gets ignored. Notes are printed unmarked, which is what a fact about the current mount list needs.
            if (ourPaths.Count == 0)
                r.Notes.Add("no custom trees mounted yet: clients get the base client's own list and nothing of ours");

            // ---- the server the client is told to contact ---------------------------------------------
            if (manifest.Login == null || string.IsNullOrWhiteSpace(manifest.Login.Host))
                r.Errors.Add("manifest names no login server; every client would fail at login");
            else
            {
                if (LoginCfg.IsPrivateHost(manifest.Login.Host))
                    r.Errors.Add("login host " + manifest.Login.Host + " is a private/loopback address; players outside your network cannot reach it. "
                        + "Put the public IPv4 in settings.cfg.");
                if (manifest.Login.Port <= 0 || manifest.Login.Port > 65535)
                    r.Errors.Add("login port out of range: " + manifest.Login.Port.ToString(CultureInfo.InvariantCulture));
            }

            return r;
        }

        /// <summary>Families whose numbered members do not run contiguously from 0.</summary>
        private static List<string> FamilyHoles(IList<TreeEntry> entries)
        {
            var families = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase);
            foreach (TreeEntry e in entries)
            {
                Match m = NumberedFamily.Match(e.Path);
                if (!m.Success) continue;
                if (!int.TryParse(m.Groups["index"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)) continue;

                string family = m.Groups["family"].Value.ToLowerInvariant();
                if (!families.TryGetValue(family, out SortedSet<int>? set)) families[family] = set = new SortedSet<int>();
                set.Add(i);
            }

            var bad = new List<string>();
            foreach (KeyValuePair<string, SortedSet<int>> kv in families)
            {
                for (int i = 0; i <= kv.Value.Max; i++)
                {
                    if (!kv.Value.Contains(i))
                    {
                        bad.Add(kv.Key + i.ToString("00", CultureInfo.InvariantCulture) + ".tre missing from a family that runs to "
                            + kv.Value.Max.ToString("00", CultureInfo.InvariantCulture));
                        break;
                    }
                }
            }
            return bad;
        }

        /// <summary>Case-insensitive membership, for a caller that handed us a plain list of paths.</summary>
        private static bool WasPublished(ICollection<string>? previouslyPublished, string path)
        {
            if (previouslyPublished == null) return false;
            foreach (string p in previouslyPublished)
                if (string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// A retired slot is stated as a note, not warned about: it is a decision with a paper trail, and orange
        /// that can never clear is orange that gets ignored. The two kinds of retirement read differently, though.
        /// A tree clients actually received means files leaving installs and a mount line going away; a declaration
        /// retired before its content was ever published changes nothing on any install - it only claims the slot.
        /// Saying "clients that installed it delete it" about the second kind states an event that will never
        /// happen, and a log line that lies once trains a maintainer to distrust the ones that are true.
        /// </summary>
        private static string RetirementNote(int slot, ICollection<string>? previouslyPublished)
        {
            string name = PatchNaming.Name(slot);
            string slotText = slot.ToString(CultureInfo.InvariantCulture);
            string tail = " and no future patch takes this slot";
            if (WasPublished(previouslyPublished, name))
                return "slot " + slotText + " (" + name + ") is retired: its content was withdrawn, clients that"
                       + " installed it delete it," + tail;
            return "slot " + slotText + " (" + name + ") is retired: it was never published, so nothing on any"
                   + " install changes," + tail;
        }
    }
}
