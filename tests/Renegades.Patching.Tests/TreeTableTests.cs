using System;
using System.Collections.Generic;
using System.IO;
using Xunit;
using Renegades.Patching;

namespace Renegades.Patching.Tests
{
    /// <summary>
    /// trees.json is not only the mount list, it is the record of which slot has ever been handed out. A
    /// retired slot has to survive a round trip through the file, because the alternative is that the next
    /// new tree is issued a slot some client's cfg history already names - and nothing in the pipeline would
    /// notice: the name matches the slot, every hash verifies, and the content underneath it is different.
    /// </summary>
    public class TreeTableTests
    {
        [Fact]
        public static void Retirement_is_recorded_once_and_sorted_so_the_file_stays_diffable()
        {
            var t = new TreeTable();

            t.Retire(28);
            t.Retire(26);
            t.Retire(28);

            Assert.Equal(new[] { 26, 28 }, t.RetiredSlots);
            Assert.True(t.IsRetired(26));
            Assert.False(t.IsRetired(27));
        }

        /// <summary>
        /// Numbering a new tree from the live entries alone would hand a retired slot straight back: after the
        /// top patch is withdrawn, the highest live slot is the one below it. HighestSlotIssued is the difference
        /// between a withdrawal and a re-assignment.
        /// </summary>
        [Fact]
        public static void The_next_slot_clears_every_slot_ever_issued_not_just_the_live_ones()
        {
            var t = new TreeTable
            {
                Entries = new List<TreeEntry>
                {
                    new TreeEntry { Path = PatchNaming.Name(26), Flags = "00", Priority = 26 },
                },
            };
            t.Retire(27);
            t.Retire(28);

            Assert.Equal(28, t.HighestSlotIssued());
            Assert.Equal(29, PatchNaming.NextSlot(t.HighestSlotIssued()));
        }

        [Fact]
        public static void An_empty_table_has_never_issued_a_slot()
        {
            Assert.Equal(-1, new TreeTable().HighestSlotIssued());
        }

        [Fact]
        public static void The_retirement_record_survives_save_and_reload()
        {
            string path = Path.Combine(Path.GetTempPath(), "rg-trees-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var t = new TreeTable
                {
                    Entries = new List<TreeEntry>
                    {
                        new TreeEntry { Path = PatchNaming.Name(27), Flags = "00", Priority = 27, Source = "combined.tre" },
                    },
                };
                t.Retire(26);
                t.Save(path);

                TreeTable again = TreeTable.Load(path);

                Assert.Equal(new[] { 26 }, again.RetiredSlots);
                Assert.Single(again.Entries);
                Assert.Equal("combined.tre", again.Entries[0].Source);
            }
            finally
            {
                File.Delete(path);
            }
        }

        /// <summary>
        /// A trees.json written before retirements existed has no retiredSlots key at all. Loading it must not
        /// hand back a null list, or the first CfgIntegrity check after an upgrade would be a NullReference
        /// instead of a mount list.
        /// </summary>
        [Fact]
        public static void A_mount_list_without_the_key_loads_as_unretired()
        {
            string path = Path.Combine(Path.GetTempPath(), "rg-trees-old-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(path, "{ \"entries\": [ { \"path\": \"rg_patch_0026.tre\", \"flags\": \"00\", \"priority\": 26 } ] }");

                TreeTable t = TreeTable.Load(path);

                Assert.Empty(t.RetiredSlots);
                Assert.Single(t.Entries);
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
