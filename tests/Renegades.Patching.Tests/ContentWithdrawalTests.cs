using System;
using System.Collections.Generic;
using Xunit;
using Renegades.Patching;

namespace Renegades.Patching.Tests
{
    /// <summary>
    /// A manifest with no files in it tells every client to delete what the launcher installed. That one fact
    /// makes an empty content set the most destructive thing the pipeline can publish, and it has two causes
    /// that look identical from the file list alone: the maintainer withdrew their content on purpose, or the
    /// drop folder was emptied by accident / the tool was run in the wrong folder. These tests pin which of the
    /// two the retirement record in trees.json distinguishes, because getting it backwards either strands
    /// content on every client forever (no way to take it back out) or deletes content nobody decided to remove.
    /// </summary>
    public class ContentWithdrawalTests
    {
        private static GameManifest Published(params ManifestFile[] files)
            => new GameManifest { SchemaVersion = 1, Build = 3, Channel = "live", Files = new List<ManifestFile>(files) };

        private static ManifestFile Tree(string path)
            => new ManifestFile { Path = path, Sha256 = new string('a', 64), Size = 1024 };

        /// <summary>
        /// The owner's restructure case: two trees combined into one, the old one withdrawn. Once its slot is on
        /// the retirement record and its declaration is gone, an empty content set IS the withdrawal - refusing
        /// it would leave published content impossible to remove from clients, permanently.
        /// </summary>
        [Fact]
        public static void Retiring_the_last_published_tree_is_a_withdrawal_and_not_an_accident()
        {
            var trees = new TreeTable();
            trees.Retire(26);

            ContentWithdrawal.Result r = ContentWithdrawal.Classify(trees, Published(Tree("rg_patch_0026.tre")));

            Assert.True(r.IsClean);
            Assert.True(r.AnyWithdrawal);
            Assert.Equal(new[] { "rg_patch_0026.tre" }, r.AccountedFor);
            Assert.Empty(r.Unaccounted);
        }

        /// <summary>
        /// A declaration still in trees.json means the slot is claimed and the content is expected: the file is
        /// simply missing. That is the emptied-or-mistargeted drop folder, and publishing an empty manifest off it
        /// would delete the tree from every install while the mount list still asks for it.
        /// </summary>
        [Fact]
        public static void A_declaration_still_in_trees_json_explains_nothing()
        {
            var trees = new TreeTable();
            trees.Entries.Add(new TreeEntry { Path = "rg_patch_0026.tre", Flags = "00", Priority = 26, Source = "huttan_zone.tre" });

            ContentWithdrawal.Result r = ContentWithdrawal.Classify(trees, Published(Tree("rg_patch_0026.tre")));

            Assert.False(r.IsClean);
            Assert.Single(r.Unaccounted);
            Assert.Contains("still declared in trees.json", r.Unaccounted[0]);
        }

        /// <summary>
        /// Entry deleted and nothing retired: either a hand-edit that burned a slot or a folder that went empty.
        /// Either way no client should be told to delete the file on this evidence.
        /// </summary>
        [Fact]
        public static void A_published_tree_that_vanished_with_no_record_is_refused()
        {
            var trees = new TreeTable();

            ContentWithdrawal.Result r = ContentWithdrawal.Classify(trees, Published(Tree("rg_patch_0026.tre")));

            Assert.False(r.IsClean);
            Assert.Contains("no retirement on the record", r.Unaccounted[0]);
        }

        /// <summary>
        /// Slots are the record trees have, and a loose file has no slot. Its disappearance can never be assumed
        /// deliberate, so withdrawing the last loose file means shipping its replacement in the same scan - which
        /// keeps the file list non-empty and the diff reviewable.
        /// </summary>
        [Fact]
        public static void A_loose_file_has_no_retirement_record_to_point_at()
        {
            var trees = new TreeTable();
            trees.Retire(26);

            ContentWithdrawal.Result r = ContentWithdrawal.Classify(trees, Published(Tree("string/en/live_motd.stf")));

            Assert.False(r.IsClean);
            Assert.Contains("loose file", r.Unaccounted[0]);
        }

        /// <summary>
        /// Nothing has ever shipped, so no client holds a file of ours and there is nothing to explain. This is
        /// the first address-only patch, and refusing it would mean the server could not move until some content
        /// existed. A manifest used to carry one create-only entry here (our copy of swgemu.cfg, which turned out
        /// to be the retail client's own file); with that entry and its flag gone, the case is simply empty.
        /// No previous manifest at all is the same state, and Classify is called with null for it.
        /// </summary>
        [Fact]
        public static void A_manifest_that_has_never_shipped_a_file_needs_no_explanation()
        {
            var trees = new TreeTable();

            ContentWithdrawal.Result first = ContentWithdrawal.Classify(trees, Published());
            Assert.True(first.IsClean);
            Assert.False(first.AnyWithdrawal);
            Assert.Empty(first.AccountedFor);
            Assert.Empty(first.Unaccounted);

            ContentWithdrawal.Result none = ContentWithdrawal.Classify(trees, null);
            Assert.True(none.IsClean);
            Assert.False(none.AnyWithdrawal);
        }

        /// <summary>
        /// Mixed withdrawal: the tree is retired, but a second file went missing with no record. One unexplained
        /// file is enough to refuse the run - the clean half does not license publishing the unclear half.
        /// </summary>
        [Fact]
        public static void One_unexplained_file_refuses_the_whole_empty_content_set()
        {
            var trees = new TreeTable();
            trees.Retire(26);

            ContentWithdrawal.Result r = ContentWithdrawal.Classify(
                trees,
                Published(Tree("rg_patch_0026.tre"), Tree("clientdata/notes.txt")));

            Assert.False(r.IsClean);
            Assert.Single(r.AccountedFor);
            Assert.Single(r.Unaccounted);
        }
    }
}
