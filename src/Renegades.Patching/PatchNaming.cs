using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Renegades.Patching
{
    /// <summary>
    /// Our patch trees are named after the mount slot they occupy: the tree at searchTree_00_27 is
    /// rg_patch_0027.tre, the one at 28 is rg_patch_0028.tre, and so on. The base client occupies slots
    /// 0..25, so our content starts above it - in a working install the first custom tree on top of the
    /// stock set is rg_patch_0026.tre or rg_patch_0027.tre, never rg_patch_0000.tre.
    ///
    /// The name is not decoration. Mount order is what decides which tree's copy of a file wins, so the
    /// number has to agree with the slot or the cfg lies about what overrides what. Deriving the name
    /// from the slot makes that agreement structural: a name and a slot can no longer disagree, because
    /// there is only one fact being written down twice. A sequence counter, by contrast, has to be kept
    /// in step by hand - and a table seeded from an existing install lists its highest slot first
    /// (dungeons.tre at 27 above renegades.tre at 26), so counting in table order quietly crowns the
    /// older patch while every hash still verifies.
    ///
    /// A slot, once published, is never reused or renumbered. Moving a shipped tree to another slot
    /// renames a file every client already has - orphaning it - and changes which tree wins. Both are
    /// invisible to every hash check in the pipeline, because all the bytes would be correct.
    /// </summary>
    public static class PatchNaming
    {
        public const string Prefix = "rg_patch_";
        public const string Extension = ".tre";

        private static readonly Regex Shape =
            new Regex(@"^rg_patch_(\d{4,})\.tre$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>rg_patch_0026.tre, rg_patch_0027.tre, ... Four-digit padding, so the name lines up in a
        /// listing however many slots we use; a slot above 9999 widens the number on its own, which is a
        /// reason to split a tree long before it is a reason to renumber one.</summary>
        public static string Name(int slot)
        {
            if (slot < 0) throw new ArgumentOutOfRangeException(nameof(slot));
            return Prefix + slot.ToString("0000", CultureInfo.InvariantCulture) + Extension;
        }

        public static bool IsPatchName(string? path) => TryParse(path, out int _);

        /// <summary>The slot a patch name claims, or false if the name is not one of ours.</summary>
        public static bool TryParse(string? path, out int slot)
        {
            slot = -1;
            if (string.IsNullOrEmpty(path)) return false;

            Match m = Shape.Match(path!);
            if (!m.Success) return false;

            return int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot);
        }

        /// <summary>
        /// True when a name states the slot the entry actually mounts at. The one property the whole
        /// naming scheme exists to guarantee, so it is asserted rather than assumed: a tree whose name
        /// and slot disagree tells the client which copy of a file wins, and tells it wrongly.
        /// </summary>
        public static bool MatchesSlot(string? path, int slot) => TryParse(path, out int claimed) && claimed == slot;

        /// <summary>The slot a new tree takes: one above everything in use, base client included.</summary>
        public static int NextSlot(int highestSlotInUse) => highestSlotInUse + 1;

        /// <summary>
        /// Slots between our lowest and our highest that nothing mounts. A gap means a patch was deleted
        /// or its slot was skipped by hand: a whole layer of content gone, with every remaining file hash
        /// still verifying fine. The range starts at our lowest slot, not at 0, because 0..25 belong to
        /// the base client and are legitimately absent from our table.
        /// </summary>
        public static List<int> Holes(IEnumerable<int> slots)
        {
            var have = new SortedSet<int>();
            foreach (int i in slots) if (i >= 0) have.Add(i);

            var holes = new List<int>();
            if (have.Count == 0) return holes;

            for (int i = have.Min; i <= have.Max; i++)
                if (!have.Contains(i)) holes.Add(i);
            return holes;
        }
    }
}
