using System;
using System.Collections.Generic;

namespace Renegades.Patching
{
    /// <summary>
    /// Says whether a content set that has gone EMPTY is a withdrawal or an accident.
    ///
    /// A client acts on the manifest's file list, so a manifest with no content in it is an instruction to
    /// delete everything the launcher installed. That makes an empty content set the single most destructive
    /// thing this pipeline can publish, and the whole job of this class is to tell apart its two causes:
    ///
    ///   The maintainer took the content out on purpose. Trees have a record of that: <c>--retire</c> leaves the
    ///   slot in trees.json and removes the declaration. Slots are never reissued, so the record is durable and
    ///   reviewable, and an empty file list is then the withdrawal itself - the only way published content ever
    ///   stops being published.
    ///
    ///   The drop folder was emptied, or the tool was run from the wrong folder. Nothing on the record explains
    ///   the missing files, so publishing would delete player content that nobody decided to remove.
    ///
    /// Loose files (a .stf, a folder of clientdata) have no equivalent record - there is no slot to retire - so
    /// their disappearance is never assumed intentional. They are withdrawn by shipping their replacement in the
    /// same scan, which keeps the file list non-empty and the diff reviewable.
    /// </summary>
    public static class ContentWithdrawal
    {
        public sealed class Result
        {
            /// <summary>Published files this run has accounted for: retired on the record, so deleting them client-side is the intent.</summary>
            public List<string> AccountedFor { get; } = new List<string>();

            /// <summary>Published files nothing explains. Any one of these makes an empty content set unpublishable.</summary>
            public List<string> Unaccounted { get; } = new List<string>();

            /// <summary>True when an empty content set can be published: nothing live is left unexplained.</summary>
            public bool IsClean => Unaccounted.Count == 0;

            /// <summary>True when at least one published file is being withdrawn on the record.</summary>
            public bool AnyWithdrawal => AccountedFor.Count > 0;
        }

        public static Result Classify(TreeTable trees, GameManifest? previous)
        {
            var r = new Result();
            if (previous?.Files == null) return r;

            foreach (ManifestFile f in previous.Files)
            {
                if (Declared(trees, f.Path))
                {
                    r.Unaccounted.Add(f.Path + "   still declared in trees.json, only missing from the drop folder");
                    continue;
                }

                // Our trees are named for their slot, so the published path states which slot to look up on the
                // retirement record. No slot, no record: nothing says this was decided rather than lost.
                if (PatchNaming.TryParse(f.Path, out int slot) && trees.IsRetired(slot))
                {
                    r.AccountedFor.Add(f.Path);
                    continue;
                }

                r.Unaccounted.Add(f.Path + (PatchNaming.IsPatchName(f.Path)
                    ? "   no retirement on the record"
                    : "   a loose file, which has no retirement record to point at"));
            }

            return r;
        }

        private static bool Declared(TreeTable trees, string path)
        {
            if (trees?.Entries == null) return false;
            foreach (TreeEntry e in trees.Entries)
                if (string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
