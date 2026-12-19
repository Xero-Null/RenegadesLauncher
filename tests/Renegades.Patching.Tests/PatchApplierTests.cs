using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

using Renegades.Update;

namespace Renegades.Patching.Tests
{
    /// <summary>
    /// The apply pass over a real folder on a real disk, with a fake CDN. The point of running it against
    /// the filesystem rather than mocks is that the guarantees are about files: what exists afterwards,
    /// what number the install believes it is on, and what a half-finished run leaves behind.
    ///
    /// The bug this exists to prevent is in the launcher being replaced: it stamped its version per file
    /// and then skipped every file after the first one already current (LauncherWindow.h:923/939), so a
    /// client could end up permanently half-patched with nothing it would ever retry.
    /// </summary>
    public sealed class PatchApplierTests : IDisposable
    {
        // The placeholder sits at column 0 here exactly as it does in the published
        // content/cfg/swgemu_live.template.txt, because that is what makes the rendered block and a
        // re-merge of it byte-identical. A tab in front of it gives our lines two tabs and the base
        // client's one, and the merge then "changes" a file it had already written - an install that is
        // genuinely current reading, every run, as though it had just been patched.
        private const string TemplateText =
            "[SharedFile]\r\n" +
            "\tmaxSearchPriority={{MAX_SEARCH_PRIORITY}}\r\n" +
            "{{SEARCH_TREE_LINES}}\r\n" +
            "\tsearchTree_00_25=default_patch.tre\r\n" +
            "\tsearchTree_00_24=patch_20130101-01.tre\r\n" +
            "\r\n" +
            "[SharedNetwork]\r\n" +
            "\tnetworkHandlerDispatchThrottle=true\r\n" +
            "\r\n" +
            "[ClientUserInterface]\r\n" +
            "\tmessageOfTheDayTable=live_motd\r\n";

        private readonly string _root = MakeTempDir();

        private static string MakeTempDir()
        {
            string path = Path.Combine(Path.GetTempPath(), "rg-apply-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch (IOException) { }
        }

        private static string BlobUrl(byte[] data, string ext)
        {
            string sha = Hashing.Sha256Bytes(data);
            return "https://patch.renegades.example/blobs/" + sha.Substring(0, 2) + "/" + sha + ext;
        }

        private static ManifestFile MakeEntry(string path, byte[] content, int? slot)
        {
            return new ManifestFile
            {
                Path = path,
                Sha256 = Hashing.Sha256Bytes(content),
                Size = content.Length,
                Url = BlobUrl(content, Path.GetExtension(path)),
                TreePriority = slot,
                TreeFlags = slot.HasValue ? "00" : null,
            };
        }

        /// <summary>Builds a manifest for the given install-relative paths and puts every blob in the fake CDN.</summary>
        private GameManifest Manifest(int build, FakeTransport t, params (string path, byte[] content, int? slot)[] files)
        {
            byte[] template = Encoding.UTF8.GetBytes(TemplateText);

            var m = new GameManifest
            {
                Build = build,
                Generated = "2026-12-18T12:00:00Z",
                RequiredClientVersion = "20050408-18:00",
                Login = new LoginEndpoint { Host = "203.0.113.9", Port = 44453 },
                CfgTemplate = new BlobRef { Url = BlobUrl(template, ".txt"), Sha256 = Hashing.Sha256Bytes(template) },
            };

            t.Files[m.CfgTemplate.Url] = template;

            foreach ((string path, byte[] content, int? slot) in files)
            {
                ManifestFile e = MakeEntry(path, content, slot);
                m.Files.Add(e);
                t.Files[e.Url] = content;
            }

            return m;
        }

        private static async Task<ApplyReport> RunAsync(GameManifest m, string root, ITransport t)
        {
            PatchPlan plan = PatchApplier.Plan(m, root, false);
            return await PatchApplier.ApplyAsync(m, plan, root, t, null, CancellationToken.None);
        }

        private static LocalState State(string root) => LocalState.Load(PatchApplier.StatePath(root));

        [Fact]
        public async Task A_clean_run_installs_every_file_and_records_the_patch_number_at_the_end()
        {
            FakeTransport t = new FakeTransport();
            byte[] tree = Encoding.UTF8.GetBytes("the custom tree's bytes");
            byte[] stf = Encoding.UTF8.GetBytes("motd text");
            GameManifest m = Manifest(4, t, ("rg_patch_0026.tre", tree, 26), ("string/en/live_motd.stf", stf, null));

            ApplyReport r = await RunAsync(m, _root, t);

            Assert.True(r.Errors.Count == 0, string.Join(" | ", r.Errors));
            Assert.Equal(2, r.Downloaded);
            Assert.True(r.Applied);
            Assert.Equal(tree, File.ReadAllBytes(Path.Combine(_root, "rg_patch_0026.tre")));
            Assert.Equal(stf, File.ReadAllBytes(Path.Combine(_root, "string", "en", "live_motd.stf")));

            LocalState s = State(_root);
            Assert.Equal(4, s.AppliedBuild);
            Assert.True(s.Files.ContainsKey("rg_patch_0026.tre"));
            Assert.True(s.Files.ContainsKey("string/en/live_motd.stf"));
        }

        [Fact]
        public async Task Nothing_on_a_current_install_is_fetched_again()
        {
            FakeTransport t = new FakeTransport();
            byte[] tree = Encoding.UTF8.GetBytes("a tree");
            GameManifest m = Manifest(1, t, ("rg_patch_0026.tre", tree, 26));

            await RunAsync(m, _root, t);
            string liveAfterFirstRun = File.ReadAllText(Path.Combine(_root, PatchApplier.LiveCfgName));

            ApplyReport again = await RunAsync(m, _root, t);

            Assert.Equal(0, again.Downloaded);
            Assert.Equal(1, again.UpToDate);
            Assert.False(again.Applied);
            Assert.Empty(again.CfgFiles);
            Assert.Contains(again.Notes, n => n.Contains("already current at patch 1"));

            // The cfg files are re-checked every run - that is what notices a hand edit - but a file that
            // already says the right thing is not rewritten, so a current install does not accumulate
            // .before-patch backups and a run that changed nothing is reported as changing nothing.
            Assert.Equal(liveAfterFirstRun, File.ReadAllText(Path.Combine(_root, PatchApplier.LiveCfgName)));
            Assert.False(File.Exists(Path.Combine(_root, PatchApplier.LiveCfgName + ".before-patch")));

            // The blob is not asked for again - that is what launcher-state.json is for. The few-KB cfg
            // template IS re-read every run, deliberately: it is what keeps swgemu_live.cfg honest if the
            // player edited it by hand.
            string treeUrl = m.Files[0].Url;
            Assert.Equal(1, t.Requests.Count(r => r.StartsWith(treeUrl, StringComparison.Ordinal)));
        }

        [Fact]
        public async Task A_bad_blob_keeps_the_install_on_the_patch_it_was_and_the_good_files_stay_installed()
        {
            FakeTransport t = new FakeTransport();
            byte[] good = Encoding.UTF8.GetBytes("this one is fine");
            GameManifest patch1 = Manifest(1, t, ("rg_patch_0026.tre", good, 26));
            await RunAsync(patch1, _root, t);

            // Patch 2 ships a second tree. The URL claims one hash; the bucket holds same-length,
            // different bytes - a wrong file published under the right name, or a corrupt object. Same
            // length on purpose: the size check passes, so this is the hash check doing the work.
            byte[] claimed = Encoding.UTF8.GetBytes("a tree published at slot 27");
            byte[] wrong = (byte[])claimed.Clone();
            wrong[3] ^= 0x20;
            var bad = MakeEntry("rg_patch_0027.tre", claimed, 27);
            t.Files[bad.Url] = wrong;

            GameManifest patch2 = Manifest(2, t, ("rg_patch_0026.tre", good, 26));
            patch2.Files.Add(bad);

            ApplyReport r = await RunAsync(patch2, _root, t);

            Assert.Equal(1, r.Failed);
            Assert.False(r.Applied);
            Assert.Contains(r.Errors, e => e.Contains("do not match the manifest"));
            Assert.Contains(r.Errors, e => e.Contains("still on patch 1"));

            // The install is not half-applied: the file from patch 1 is untouched, and the bad one is absent.
            Assert.Equal(good, File.ReadAllBytes(Path.Combine(_root, "rg_patch_0026.tre")));
            Assert.False(File.Exists(Path.Combine(_root, "rg_patch_0027.tre")));

            // The number did not move, so the next launch re-plans and this file gets fetched again.
            Assert.Equal(1, State(_root).AppliedBuild);
        }

        [Fact]
        public async Task A_file_the_launcher_installed_is_removed_when_the_feed_withdraws_it()
        {
            FakeTransport t = new FakeTransport();
            byte[] tree = Encoding.UTF8.GetBytes("a tree");
            byte[] stf = Encoding.UTF8.GetBytes("content being taken back out");
            GameManifest with = Manifest(1, t, ("rg_patch_0026.tre", tree, 26), ("string/en/gone.stf", stf, null));
            await RunAsync(with, _root, t);

            Assert.True(File.Exists(Path.Combine(_root, "string", "en", "gone.stf")));

            GameManifest without = Manifest(2, t, ("rg_patch_0026.tre", tree, 26));
            ApplyReport r = await RunAsync(without, _root, t);

            Assert.True(r.Errors.Count == 0, string.Join(" | ", r.Errors));
            Assert.Equal(1, r.Deleted);
            Assert.False(File.Exists(Path.Combine(_root, "string", "en", "gone.stf")));
            Assert.False(State(_root).Files.ContainsKey("string/en/gone.stf"));
            Assert.Equal(2, State(_root).AppliedBuild);
        }

        [Fact]
        public async Task A_file_the_launcher_did_not_install_is_left_alone_however_the_feed_looks()
        {
            string playerFile = Path.Combine(_root, "dungeons.tre");
            File.WriteAllBytes(playerFile, Encoding.UTF8.GetBytes("hand-installed on this machine, never ours"));

            FakeTransport t = new FakeTransport();
            byte[] tree = Encoding.UTF8.GetBytes("a tree");
            ApplyReport r = await RunAsync(Manifest(1, t, ("rg_patch_0026.tre", tree, 26)), _root, t);

            Assert.True(r.Errors.Count == 0, string.Join(" | ", r.Errors));
            Assert.Equal(0, r.Deleted);
            Assert.True(File.Exists(playerFile), "deletion is driven by what the launcher recorded installing, never by a directory scan");
        }

        [Fact]
        public async Task A_manifest_naming_a_players_own_file_is_refused_without_touching_anything()
        {
            FakeTransport t = new FakeTransport();
            byte[] tree = Encoding.UTF8.GetBytes("a tree");
            GameManifest m = Manifest(3, t, ("rg_patch_0026.tre", tree, 26));

            byte[] playerBytes = Encoding.UTF8.GetBytes("the player's own settings");
            var intrusion = MakeEntry("user.cfg", playerBytes, null);
            m.Files.Add(intrusion);
            t.Files[intrusion.Url] = playerBytes;

            PatchPlan plan = PatchApplier.Plan(m, _root, false);
            Assert.Contains("user.cfg", plan.Blocked);

            ApplyReport r = await PatchApplier.ApplyAsync(m, plan, _root, t, null, CancellationToken.None);

            Assert.Contains("user.cfg", r.Blocked);
            Assert.Contains(r.Errors, e => e.Contains("Nothing was changed."));
            Assert.Empty(t.Requests);
            Assert.False(File.Exists(Path.Combine(_root, "user.cfg")));
            Assert.False(File.Exists(PatchApplier.StatePath(_root)));
        }

        [Fact]
        public async Task A_manifest_with_no_files_refuses_to_delete_what_a_previous_manifest_installed()
        {
            FakeTransport t = new FakeTransport();
            byte[] tree = Encoding.UTF8.GetBytes("a tree");
            await RunAsync(Manifest(1, t, ("rg_patch_0026.tre", tree, 26)), _root, t);

            // An empty file list is a legal manifest (patch 0, address only) and a catastrophic one for an
            // install that already has our content: every recorded file becomes an orphan. The planner says
            // so and the applier refuses to act on it.
            GameManifest empty = Manifest(2, t);
            PatchPlan plan = PatchApplier.Plan(empty, _root, false);
            Assert.True(plan.EmptyManifestAgainstInstalledFiles);

            ApplyReport r = await PatchApplier.ApplyAsync(empty, plan, _root, t, null, CancellationToken.None);

            Assert.Contains(r.Errors, e => e.Contains("the patch feed is wrong"));
            Assert.Equal(tree, File.ReadAllBytes(Path.Combine(_root, "rg_patch_0026.tre")));
            Assert.Equal(1, State(_root).AppliedBuild);
        }

        [Fact]
        public async Task Both_cfgs_a_player_needs_are_written_from_the_manifest()
        {
            FakeTransport t = new FakeTransport();
            byte[] tree = Encoding.UTF8.GetBytes("a tree");
            ApplyReport r = await RunAsync(Manifest(1, t, ("rg_patch_0026.tre", tree, 26)), _root, t);

            Assert.True(r.Errors.Count == 0, string.Join(" | ", r.Errors));

            string login = File.ReadAllText(Path.Combine(_root, PatchApplier.LoginCfgName));
            Assert.Contains("loginServerAddress0=203.0.113.9", login);
            Assert.Contains("loginServerPort0=44453", login);

            string live = File.ReadAllText(Path.Combine(_root, PatchApplier.LiveCfgName));
            Assert.Contains("searchTree_00_26=rg_patch_0026.tre", live);
            Assert.Contains("searchTree_00_25=default_patch.tre", live);
            Assert.Contains("maxSearchPriority=27", live);
        }

        [Fact]
        public async Task An_existing_live_cfg_keeps_every_section_that_is_not_SharedFile()
        {
            // A working install with a section the launcher has no business rewriting. The owner's rule:
            // only [SharedFile] is ours; the rest of the file, including anything added by hand for staff
            // or for the player's own machine, is copied through byte for byte.
            const string existing =
                "[SharedFile]\r\n" +
                "\tmaxSearchPriority=26\r\n" +
                "\tfileCacheSize=300\r\n" +
                "\tsearchTree_00_25=default_patch.tre\r\n" +
                "\tsearchTree_00_24=patch_20130101-01.tre\r\n" +
                "\r\n" +
                "[SharedNetwork]\r\n" +
                "\tnetworkHandlerDispatchThrottle=true\r\n" +
                "\t# kept by hand for the LAN test box\r\n" +
                "\tnetworkVerboseLogging=false\r\n" +
                "\r\n" +
                "[ClientGame]\r\n" +
                "\tstaffHud=true\r\n";

            string livePath = Path.Combine(_root, PatchApplier.LiveCfgName);
            File.WriteAllText(livePath, existing, new UTF8Encoding(false));

            FakeTransport t = new FakeTransport();
            byte[] tree = Encoding.UTF8.GetBytes("a tree");
            ApplyReport r = await RunAsync(Manifest(1, t, ("rg_patch_0026.tre", tree, 26)), _root, t);

            Assert.True(r.Errors.Count == 0, string.Join(" | ", r.Errors));

            string merged = File.ReadAllText(livePath);
            Assert.Contains("searchTree_00_26=rg_patch_0026.tre", merged);
            Assert.Contains("maxSearchPriority=27", merged);
            Assert.Contains("fileCacheSize=300", merged);                       // a setting inside our section, kept
            Assert.Contains("\tnetworkVerboseLogging=false\r\n", merged);        // and everything outside it, verbatim
            Assert.Contains("[ClientGame]\r\n\tstaffHud=true\r\n", merged);

            string TailOf(string s) => s.Substring(s.IndexOf("[SharedNetwork]", StringComparison.Ordinal));
            Assert.Equal(TailOf(existing), TailOf(merged));

            Assert.True(File.Exists(livePath + ".before-patch"), "the file being edited is kept");
        }

        [Fact]
        public async Task A_patch_with_no_files_in_it_still_delivers_both_cfgs_and_records_the_number()
        {
            // The initial patch is this shape: no content at all, only the server address and the cfg
            // template. Treating "no files to fetch" as "nothing to do" left a fresh install with no
            // swgemu_login.cfg and no swgemu_live.cfg while the log called it up to date - a client that
            // cannot log in, reported as finished.
            FakeTransport t = new FakeTransport();
            ApplyReport r = await RunAsync(Manifest(0, t), _root, t);

            Assert.True(r.Errors.Count == 0, string.Join(" | ", r.Errors));
            Assert.Equal(0, r.Downloaded);
            Assert.True(r.Applied, "writing the two cfg files IS applying this patch");
            Assert.Contains(PatchApplier.LoginCfgName, r.CfgFiles);
            Assert.Contains(PatchApplier.LiveCfgName, r.CfgFiles);

            string login = File.ReadAllText(Path.Combine(_root, PatchApplier.LoginCfgName));
            Assert.Contains("loginServerAddress0=203.0.113.9", login);
            Assert.Contains("loginServerPort0=44453", login);

            string live = File.ReadAllText(Path.Combine(_root, PatchApplier.LiveCfgName));
            Assert.Contains("[SharedFile]", live);
            Assert.Contains("searchTree_00_25=default_patch.tre", live);

            // The number moved, so the next launch does not call this a run that never happened.
            Assert.Equal(0, State(_root).AppliedBuild);
        }

        [Fact]
        public void A_fresh_install_facing_a_file_less_patch_is_a_gap_not_a_current_install()
        {
            // The plan is a file-by-file diff and sees nothing to do here. That is exactly the hole: the UI
            // asking only the plan was the code path that offered Play on an unconfigured install.
            FakeTransport t = new FakeTransport();
            GameManifest m = Manifest(0, t);

            PatchPlan plan = PatchApplier.Plan(m, _root, false);
            InstallGap gap = PatchApplier.Assess(m, plan, LocalState.Load(PatchApplier.StatePath(_root)), _root);

            Assert.True(plan.IsCurrent, "the plan alone still says nothing to do - the gap is what notices");
            Assert.False(gap.FetchOrRemove);
            Assert.True(gap.CfgFiles);
            Assert.True(gap.RecordPatch);
            Assert.True(gap.OnlyCfgWork, "nothing to download and nothing to delete, so nothing to consent to");
            Assert.False(gap.Nothing);
        }

        [Fact]
        public async Task Once_the_cfgs_and_the_number_are_in_place_the_install_is_current()
        {
            FakeTransport t = new FakeTransport();
            byte[] tree = Encoding.UTF8.GetBytes("a tree");
            GameManifest m = Manifest(1, t, ("rg_patch_0026.tre", tree, 26));

            await RunAsync(m, _root, t);
            InstallGap gap = PatchApplier.Assess(m, PatchApplier.Plan(m, _root, false), State(_root), _root);

            Assert.True(gap.Nothing, "fetch=" + gap.FetchOrRemove + " cfg=" + gap.CfgFiles + " number=" + gap.RecordPatch);
        }

        [Fact]
        public async Task A_login_address_the_install_does_not_point_at_is_a_gap_even_at_the_same_patch()
        {
            FakeTransport t = new FakeTransport();
            GameManifest m = Manifest(0, t);
            await RunAsync(m, _root, t);

            GameManifest moved = Manifest(0, t);
            moved.Login = new LoginEndpoint { Host = "203.0.113.10", Port = 44453 };

            InstallGap gap = PatchApplier.Assess(moved, PatchApplier.Plan(moved, _root, false), State(_root), _root);
            Assert.True(gap.CfgFiles, "the file on disk still names the old server");

            ApplyReport r = await PatchApplier.ApplyAsync(moved, PatchApplier.Plan(moved, _root, false),
                                                          _root, t, null, CancellationToken.None);
            Assert.True(r.Errors.Count == 0, string.Join(" | ", r.Errors));
            Assert.Contains(PatchApplier.LoginCfgName, r.CfgFiles);
            Assert.Contains("loginServerAddress0=203.0.113.10", File.ReadAllText(Path.Combine(_root, PatchApplier.LoginCfgName)));
        }

        [Fact]
        public void A_live_cfg_that_does_not_name_our_tree_or_reach_its_slot_is_a_gap()
        {
            byte[] tree = Encoding.UTF8.GetBytes("a tree");
            FakeTransport t = new FakeTransport();
            GameManifest m = Manifest(1, t, ("rg_patch_0026.tre", tree, 26));

            // Two ways a hand-edited install stops mounting our content while every file on disk is
            // bit-for-bit correct: the line is gone, or the ceiling cuts the list short before it.
            string missingMount =
                "[SharedFile]\r\n\tmaxSearchPriority=27\r\n\tsearchTree_00_25=default_patch.tre\r\n";
            string cutShort =
                "[SharedFile]\r\n\tmaxSearchPriority=26\r\n\tsearchTree_00_26=rg_patch_0026.tre\r\n";
            // Headers the merge cannot place a block into: not current, and reported rather than guessed at.
            string twoSections =
                "[SharedFile]\r\n\tmaxSearchPriority=27\r\n\tsearchTree_00_26=rg_patch_0026.tre\r\n" +
                "[SharedFile]\r\n\tmaxSearchPriority=27\r\n\tsearchTree_00_26=rg_patch_0026.tre\r\n";

            foreach (string name in new[] { "missing mount", "cut short", "two sections", "no file" })
            {
                string root = MakeTempDir();
                try
                {
                    if (name == "missing mount") File.WriteAllText(Path.Combine(root, PatchApplier.LiveCfgName), missingMount);
                    else if (name == "cut short") File.WriteAllText(Path.Combine(root, PatchApplier.LiveCfgName), cutShort);
                    else if (name == "two sections") File.WriteAllText(Path.Combine(root, PatchApplier.LiveCfgName), twoSections);

                    // The login cfg is in place in every case, so what the gap reports is the live cfg alone.
                    File.WriteAllText(Path.Combine(root, PatchApplier.LoginCfgName),
                        CfgRenderer.RenderLoginCfg("203.0.113.9", 44453));

                    Assert.True(PatchApplier.Assess(m, PatchApplier.Plan(m, root, false),
                                                    LocalState.Load(PatchApplier.StatePath(root)), root).CfgFiles,
                        "'" + name + "' has to read as work outstanding, not as up to date");
                }
                finally { try { Directory.Delete(root, true); } catch (IOException) { } }
            }
        }

        [Fact]
        public async Task A_live_cfg_this_program_cannot_explain_is_left_exactly_as_it_is()
        {
            // No [SharedFile] header at all. Writing our mounts into a file we cannot parse would be
            // guessing at the shape of someone's install, so the run says so instead.
            string livePath = Path.Combine(_root, PatchApplier.LiveCfgName);
            File.WriteAllText(livePath, "[SomethingElse]\r\n\tvalue=1\r\n", new UTF8Encoding(false));

            FakeTransport t = new FakeTransport();
            byte[] tree = Encoding.UTF8.GetBytes("a tree");
            ApplyReport r = await RunAsync(Manifest(1, t, ("rg_patch_0026.tre", tree, 26)), _root, t);

            Assert.Contains(r.Errors, e => e.Contains("was left exactly as it is"));
            Assert.Equal("[SomethingElse]\r\n\tvalue=1\r\n", File.ReadAllText(livePath));
        }
    }
}
