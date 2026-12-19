using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using Renegades.Patching;

namespace Renegades.Patching.Tests
{
    /// <summary>
    /// Updater.cpp:77-176 wrote swgemu_live.cfg from a hard-coded string. Every edit to game config
    /// meant a launcher rebuild, and the generator itself dropped settings the install relied on
    /// (messageOfTheDayTable, networkHandlerDispatchThrottle), misspelled subscriptionFeaturs, and
    /// silently removed hand-installed trees such as dungeons.tre.
    /// </summary>
    public class CfgRendererTests
    {
        private const string Template = "\n[SharedFile]\n\tmaxSearchPriority={{MAX_SEARCH_PRIORITY}}\n{{SEARCH_TREE_LINES}}\n\n[SharedNetwork]\n\tnetworkHandlerDispatchThrottle=true\n\n[ClientUserInterface]\n\tmessageOfTheDayTable=live_motd\n\n[Station]\n\tsubscriptionFeatures=1\n";

        private static ManifestFile Tree(string path, int priority, string flags = "00")
            => new ManifestFile { Path = path, Sha256 = new string('a', 64), Size = 1, Url = "https://cdn.example/blobs/aa/" + new string('a', 64) + ".tre", TreePriority = priority, TreeFlags = flags };

        [Fact]
        public void Refuses_a_template_that_cannot_be_filled_in()
        {
            Assert.Throws<CfgRenderException>(() => CfgRenderer.Render("[SharedFile]\n", Array.Empty<ManifestFile>()));
            Assert.Throws<CfgRenderException>(() => CfgRenderer.Render("[SharedFile]\n{{SEARCH_TREE_LINES}}\n", Array.Empty<ManifestFile>()));
        }

        [Fact]
        public void Our_block_comes_out_highest_slot_first()
        {
            // The shipped cfg puts dungeons.tre (27) above renegades.tre (26) above the base patches,
            // so that is the shape the generated cfg has to have whatever order the manifest happens to
            // list files in - that order falls out of a directory walk and carries no meaning.
            CfgRenderResult r = CfgRenderer.Render(Template, new List<ManifestFile>
            {
                Tree("rg_patch_0026.tre", 26),
                Tree("rg_patch_0027.tre", 27),
                Tree("bottom.tre", 0)
            });

            string[] lines = r.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int top = Array.FindIndex(lines, l => l.Contains("rg_patch_0027.tre"));
            int below = Array.FindIndex(lines, l => l.Contains("rg_patch_0026.tre"));
            int stock = Array.FindIndex(lines, l => l.Contains("bottom.tre"));
            Assert.True(top >= 0 && below > top && stock > below);
            Assert.Contains("\tsearchTree_00_27=rg_patch_0027.tre", r.Text);
        }

        [Fact]
        public void The_rendered_cfg_does_not_depend_on_the_order_the_manifest_lists_files_in()
        {
            // A manifest is generated, not hand-written, and a later scan can walk the content folder in
            // a different order. If the cfg text moved with it, two manifests that describe the same patch
            // would write different files onto every client, and which tree wins at a shared key would
            // ride on that. The only input to precedence is the slot.
            List<ManifestFile> forward = new List<ManifestFile>
            {
                Tree("rg_patch_0026.tre", 26),
                Tree("rg_patch_0027.tre", 27),
                Tree("rg_patch_0028.tre", 28),
            };
            List<ManifestFile> backward = new List<ManifestFile>(forward);
            backward.Reverse();

            Assert.Equal(
                CfgRenderer.Render(Template, forward).Text,
                CfgRenderer.Render(Template, backward).Text);
        }

        [Fact]
        public void Newer_publish_stays_above_the_one_it_replaces_at_a_shared_key()
        {
            // .tre patching works by mount order: two trees can hold the same object with
            // modifications, and where they sit in this list is the only thing that decides which one
            // the client ends up using. The shipped cfg lists the newer publish first inside a shared
            // key (patch_11_01 above patch_11_00 at 00_14, data_sku1_05 above 00 at 01_13).
            // Preserving that sequence is not cosmetic - renumbering to "unique" keys reorders the
            // mounts and can crown the older publish, and every file would still hash correct.
            var pair = new List<ManifestFile>
            {
                Tree("patch_11_01.tre", 14),
                Tree("patch_11_00.tre", 14)
            };

            CfgRenderResult r = CfgRenderer.Render(Template, pair);

            string[] lines = r.Text.Split('\n').Select(l => l.Trim()).ToArray();
            int newer = Array.FindIndex(lines, l => l == "searchTree_00_14=patch_11_01.tre");
            int older = Array.FindIndex(lines, l => l == "searchTree_00_14=patch_11_00.tre");
            Assert.True(newer >= 0 && older > newer, "newer publish must stay listed first at a shared key");
            Assert.Single(r.DuplicateTreeKeys);
            Assert.Equal(2, lines.Count(l => l.StartsWith("searchTree_00_14=")));   // nothing was deduped away
        }

        [Fact]
        public void Max_search_priority_is_derived_not_copied()
        {
            CfgRenderResult r = CfgRenderer.Render(Template, new List<ManifestFile>
            {
                Tree("dungeons.tre", 27),
                Tree("renegades.tre", 26)
            });
            Assert.Contains("maxSearchPriority=28", r.Text);
        }

        [Fact]
        public void Duplicate_tree_keys_are_reported_but_never_silently_rewritten()
        {
            // The working install really does contain repeated keys (searchTree_00_1 ~20 times,
            // searchTree_01_13 six times) and still loads every tree, so the loader walks the section
            // rather than doing one map lookup per key. Renumbering to "unique" keys would change what
            // loads on an untested guess; a maintainer has to decide, so the renderer only warns.
            CfgRenderResult r = CfgRenderer.Render(Template, new List<ManifestFile>
            {
                Tree("data_other_00.tre", 1),
                Tree("data_music_00.tre", 1),
                Tree("bottom.tre", 0)
            });

            Assert.Single(r.DuplicateTreeKeys);
            Assert.Contains("00_1", r.DuplicateTreeKeys[0]);
            Assert.Contains("searchTree_00_1=data_other_00.tre", r.Text);
            Assert.Contains("searchTree_00_1=data_music_00.tre", r.Text);
        }

        [Fact]
        public void Settings_the_old_generator_destroyed_survive_the_render()
        {
            CfgRenderResult r = CfgRenderer.Render(Template, new List<ManifestFile> { Tree("renegades.tre", 26) });

            Assert.Contains("messageOfTheDayTable=live_motd", r.Text);
            Assert.Contains("networkHandlerDispatchThrottle=true", r.Text);
            Assert.Contains("subscriptionFeatures=1", r.Text);
            Assert.DoesNotContain("subscriptionFeaturs", r.Text);   // Updater.cpp:167 typo
        }

        [Fact]
        public void Login_cfg_is_rendered_from_the_manifest_not_hard_coded()
        {
            string cfg = CfgRenderer.RenderLoginCfg("play.renegades.example", 44453);
            Assert.Equal("[ClientGame]\r\nloginServerAddress0=play.renegades.example\r\nloginServerPort0=44453\r\n", cfg);

            Assert.Throws<CfgRenderException>(() => CfgRenderer.RenderLoginCfg("", 44453));
            Assert.Throws<CfgRenderException>(() => CfgRenderer.RenderLoginCfg("host", 0));
            Assert.Throws<CfgRenderException>(() => CfgRenderer.RenderLoginCfg("host", 99999));
        }

        [Fact]
        public void An_existing_install_round_trips_through_the_tree_table_unchanged()
        {
            // Migration proof: import a real cfg, render it back out, and nothing may be lost.
            // This is the exact shape of the shipped file, duplicates and all.
            string source = string.Join("\r\n", new[]
            {
                "",
                "[SharedFile]",
                "\tmaxSearchPriority=28",
                "\tsearchTree_00_27=dungeons.tre",
                "\tsearchTree_00_26=renegades.tre",
                "\tsearchTree_00_25=default_patch.tre",
                "\tsearchTree_01_24=patch_sku1_14_00.tre",
                "\tsearchTree_00_14=patch_11_01.tre",
                "\tsearchTree_00_14=patch_11_00.tre",
                "\tsearchTree_01_13=data_sku1_05.tre",
                "\tsearchTree_01_13=data_sku1_04.tre",
                "\tsearchTree_00_1=data_other_00.tre",
                "\tsearchTree_00_1=data_texture_07.tre",
                "\tsearchTree_00_0=bottom.tre",
                "",
                "[SharedNetwork]",
                "\tnetworkHandlerDispatchThrottle=true"
            });

            TreeTable imported = TreeTable.ParseFromCfg(source);
            Assert.Equal(11, imported.Entries.Count);
            Assert.Equal(new[] { "00_14", "01_13", "00_1" }, imported.DuplicateKeys().ToArray());

            var files = imported.Entries.Select(e => new ManifestFile
            {
                Path = e.Path,
                Sha256 = new string('b', 64),
                Size = 1,
                Url = "https://cdn.example/blobs/bb/" + new string('b', 64) + ".tre",
                TreePriority = e.Priority,
                TreeFlags = e.Flags
            }).ToList();

            // The template is that same cfg with its generated region opened up: the tree lines
            // removed and the two placeholders put where the renderer will refill them.
            string template = string.Join("\r\n", source.Replace("\r\n", "\n").Split('\n')
                .Where(l => !l.TrimStart().StartsWith("searchTree_"))
                .Select(l => l.TrimStart().StartsWith("maxSearchPriority=")
                    ? "\tmaxSearchPriority={{MAX_SEARCH_PRIORITY}}\n{{SEARCH_TREE_LINES}}"
                    : l));

            string rendered = CfgRenderer.RenderLiveCfg(template, files);
            Assert.Equal(TreeTable.ParseFromCfg(source).Entries.Count, TreeTable.ParseFromCfg(rendered).Entries.Count);

            var beforePairs = TreeTable.ParseFromCfg(source).Entries.Select(e => e.Flags + "_" + e.Priority + "=" + e.Path);
            var afterPairs = TreeTable.ParseFromCfg(rendered).Entries.Select(e => e.Flags + "_" + e.Priority + "=" + e.Path);
            Assert.Equal(beforePairs.ToArray(), afterPairs.ToArray());
        }

        // ---- writing into an install that already has a swgemu_live.cfg -----------------------------
        //
        // [SharedFile] is ours. Everything else in that file belongs to the install, including regions
        // this repo has never seen: "the client may have special regions in it for admins or other client
        // settings that we do not want to change". A wholesale write deletes those silently - no hash in
        // this pipeline covers a section we never published, so the patch would still verify.

        /// <summary>
        /// A template with the shape the committed one has: the base-client lines spelled out literally,
        /// our block spliced in above them at the placeholder. Merge tests need real base lines in the
        /// rendered text, because what a merge writes is the WHOLE mount block, base included.
        /// </summary>
        private const string FullTemplate =
            "\n" +
            "[SharedFile]\n" +
            "\n" +
            "\tmaxSearchPriority={{MAX_SEARCH_PRIORITY}}\n" +
            "\n" +
            "{{SEARCH_TREE_LINES}}\n" +
            "\tsearchTree_00_25=default_patch.tre\n" +
            "\tsearchTree_00_14=patch_11_01.tre\n" +
            "\tsearchTree_00_14=patch_11_00.tre\n" +
            "\tsearchTree_00_0=bottom.tre\n" +
            "\n" +
            "[SharedNetwork]\n" +
            "\tnetworkHandlerDispatchThrottle=true\n" +
            "\n" +
            "[Station]\n" +
            "\tsubscriptionFeatures=1\n";

        private const string InstallCfg =
            "\n" +
            "[SharedFile]\n" +
            "\n" +
            "\tmaxSearchPriority=26\n" +
            "\n" +
            "\tsearchTree_00_25=default_patch.tre\n" +
            "\tsearchTree_00_14=patch_11_01.tre\n" +
            "\tsearchTree_00_14=patch_11_00.tre\n" +
            "\tsearchTree_00_0=bottom.tre\n" +
            "\n" +
            "\tfileCacheSize=300\n" +
            "\n" +
            "[SharedNetwork]\n" +
            "\tnetworkHandlerDispatchThrottle=true\n" +
            "\n" +
            "[AdminRegions]\n" +
            "\tstaffHud=true\n" +
            "\thostBypass=1\n" +
            "\n";

        [Fact]
        public void A_merge_writes_only_the_SharedFile_section()
        {
            string rendered = CfgRenderer.RenderLiveCfg(FullTemplate, new List<ManifestFile> { Tree("rg_patch_0026.tre", 26) });

            CfgMergeResult mg = CfgRenderer.MergeSharedFileSection(InstallCfg, rendered);

            Assert.Null(mg.Problem);
            Assert.True(mg.Changed);

            // Our tree is in, above the stock block, and the ceiling moved with it.
            Assert.Contains("\tsearchTree_00_26=rg_patch_0026.tre", mg.Text);
            Assert.Contains("\tmaxSearchPriority=27", mg.Text);
            Assert.True(mg.Text.IndexOf("rg_patch_0026.tre", StringComparison.Ordinal)
                        < mg.Text.IndexOf("default_patch.tre", StringComparison.Ordinal),
                "our mount has to sit above default_patch.tre - list order is what decides which tree wins");

            // Everything from the next section header onward is byte-identical to the install's own text.
            int at = InstallCfg.IndexOf("[SharedNetwork]", StringComparison.Ordinal);
            Assert.Equal(InstallCfg.Substring(at), mg.Text.Substring(mg.Text.IndexOf("[SharedNetwork]", StringComparison.Ordinal)));

            Assert.Equal(2, mg.SectionsPreserved);
            Assert.Equal(4, mg.MountLinesReplaced);
            Assert.Equal(TemplateMountCount() + 1, mg.MountLinesWritten);
        }

        [Fact]
        public void A_setting_the_player_added_inside_SharedFile_survives_the_merge()
        {
            string rendered = CfgRenderer.RenderLiveCfg(FullTemplate, new List<ManifestFile> { Tree("rg_patch_0026.tre", 26) });
            CfgMergeResult mg = CfgRenderer.MergeSharedFileSection(InstallCfg, rendered);

            // The mount block is replaced as one list; a setting that merely happens to sit in the same
            // section is not ours to remove.
            Assert.Contains("\tfileCacheSize=300", mg.Text);
            Assert.Contains("\tstaffHud=true", mg.Text);
            Assert.Contains("\thostBypass=1", mg.Text);
        }

        [Fact]
        public void A_merge_keeps_the_line_endings_of_the_file_it_edited()
        {
            // ScanLines keeps each line's own ending, because re-joining with the endings we happen to
            // prefer would rewrite every line of the file - which is exactly the section we were told not
            // to edit.
            string rendered = CfgRenderer.RenderLiveCfg(FullTemplate, new List<ManifestFile> { Tree("rg_patch_0026.tre", 26) });

            CfgMergeResult lf = CfgRenderer.MergeSharedFileSection(InstallCfg, rendered);
            Assert.DoesNotContain("\r", lf.Text);

            string crlf = InstallCfg.Replace("\n", "\r\n");
            CfgMergeResult win = CfgRenderer.MergeSharedFileSection(crlf, rendered);
            Assert.Contains("\tsearchTree_00_26=rg_patch_0026.tre\r\n", win.Text);

            // The parts we do not own come back identical in BOTH files, which is only true if each kept
            // its own endings rather than being re-joined in the style the renderer happens to write.
            int at = InstallCfg.IndexOf("[SharedNetwork]", StringComparison.Ordinal);
            int atWin = crlf.IndexOf("[SharedNetwork]", StringComparison.Ordinal);
            Assert.Equal(InstallCfg.Substring(at), lf.Text.Substring(lf.Text.IndexOf("[SharedNetwork]", StringComparison.Ordinal)));
            Assert.Equal(crlf.Substring(atWin), win.Text.Substring(win.Text.IndexOf("[SharedNetwork]", StringComparison.Ordinal)));
        }

        [Fact]
        public void A_cfg_that_already_lists_these_mounts_comes_back_unchanged()
        {
            string rendered = CfgRenderer.RenderLiveCfg(FullTemplate, new List<ManifestFile> { Tree("rg_patch_0026.tre", 26) });
            CfgMergeResult first = CfgRenderer.MergeSharedFileSection(InstallCfg, rendered);
            CfgMergeResult again = CfgRenderer.MergeSharedFileSection(first.Text, rendered);

            Assert.False(again.Changed);
            Assert.Equal(first.Text, again.Text);
        }

        [Fact]
        public void A_file_with_no_SharedFile_section_is_refused_and_left_alone()
        {
            const string stranger = "[SomethingElse]\n\tvalue=1\n";
            string rendered = CfgRenderer.RenderLiveCfg(FullTemplate, new List<ManifestFile> { Tree("rg_patch_0026.tre", 26) });

            CfgMergeResult mg = CfgRenderer.MergeSharedFileSection(stranger, rendered);

            Assert.NotNull(mg.Problem);
            Assert.Equal(stranger, mg.Text);
        }

        [Fact]
        public void A_file_with_two_SharedFile_sections_is_refused()
        {
            string twice = InstallCfg + "\n[SharedFile]\n\tsearchTree_00_9=duplicate.tre\n";
            string rendered = CfgRenderer.RenderLiveCfg(FullTemplate, new List<ManifestFile> { Tree("rg_patch_0026.tre", 26) });

            CfgMergeResult mg = CfgRenderer.MergeSharedFileSection(twice, rendered);

            Assert.NotNull(mg.Problem);
            Assert.Contains("2 [SharedFile] sections", mg.Problem);
            Assert.Equal(twice, mg.Text);
        }

        [Fact]
        public void A_repeated_maxSearchPriority_line_inside_SharedFile_is_reported_not_left_to_rival()
        {
            // Two ceilings in one section means the client takes one of them by position. That is the same
            // class of accident this whole pipeline exists to end, so it is fixed and said out loud.
            string rival = InstallCfg.Replace("\tmaxSearchPriority=26\n", "\tmaxSearchPriority=26\n\tmaxSearchPriority=99\n");
            string rendered = CfgRenderer.RenderLiveCfg(FullTemplate, new List<ManifestFile> { Tree("rg_patch_0026.tre", 26) });

            CfgMergeResult mg = CfgRenderer.MergeSharedFileSection(rival, rendered);

            Assert.Equal(1, mg.DuplicatePriorityLines);
            Assert.DoesNotContain("maxSearchPriority=99", mg.Text);
            Assert.Contains("\tmaxSearchPriority=27", mg.Text);
        }

        private static int TemplateMountCount()
            => CfgRenderer.TemplateMounts(FullTemplate).Count;
    }
}
