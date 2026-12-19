using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using Renegades.Patching;

namespace Renegades.Patching.Tests
{
    /// <summary>
    /// The single worst bug in the old launcher, and the reason players got permanently stuck:
    ///
    ///   bool needFile = true;              // LauncherWindow.h:923 - declared OUTSIDE the loop
    ///   ...
    ///       needFile = false;              // :939 - set when one file is already current
    ///
    /// It was never reset, so once any file was up to date, every file after it in the listing was
    /// skipped - including files the client did not have at all. Everything below asserts that each
    /// file is decided on its own merits.
    /// </summary>
    public class PatchPlannerTests
    {
        private sealed class FakeProbe : IInstallProbe
        {
            public Dictionary<string, (long size, string sha, long mtime)> Files =
                new Dictionary<string, (long, string, long)>(StringComparer.OrdinalIgnoreCase);

            public FileStamp? Stamp(string p)
            {
                if (!Files.TryGetValue(p, out var v)) return null;
                return new FileStamp { Size = v.size, MtimeUtcTicks = v.mtime };
            }

            public string? Hash(string p) => Files.TryGetValue(p, out var v) ? v.sha : null;

            public void Put(string p, long size, string sha, long mtime = 1000) => Files[p] = (size, sha, mtime);
        }

        private static ManifestFile File(string path, string sha, long size, int? priority = null)
            => new ManifestFile
            {
                Path = path,
                Sha256 = sha,
                Size = size,
                Url = "https://cdn.example/blobs/" + sha.Substring(0, 2) + "/" + sha + ".tre",
                TreePriority = priority
            };

        private static GameManifest Manifest(params ManifestFile[] files)
            => new GameManifest { Build = 7, RequiredClientVersion = "20050408-18:00", Files = files.ToList() };

        [Fact]
        public void One_current_file_does_not_suppress_the_files_after_it()
        {
            var probe = new FakeProbe();
            probe.Put("renegades.tre", 100, "a" + new string('1', 63));   // already current

            GameManifest m = Manifest(
                File("renegades.tre", "a" + new string('1', 63), 100, 26),
                File("dungeons.tre", "b" + new string('2', 63), 200, 27),   // missing entirely
                File("bottom.tre", "c" + new string('3', 63), 300, 0));     // missing entirely

            PatchPlan plan = PatchPlanner.Create(m, new LocalState(), probe, ContentFilter.CreateDefault(), false);

            Assert.Equal(1, plan.UpToDateCount);
            Assert.Equal(2, plan.Downloads.Count);
            Assert.Equal(new[] { "dungeons.tre", "bottom.tre" }, plan.Downloads.Select(d => d.Path).ToArray());
            Assert.All(plan.Downloads, d => Assert.Equal(DownloadReason.NotInstalled, d.Reason));
        }

        [Fact]
        public void Every_reason_is_reported_per_file()
        {
            var probe = new FakeProbe();
            probe.Put("same_size_wrong_bytes.tre", 100, "f" + new string('9', 63));
            probe.Put("wrong_size.tre", 55, "a" + new string('4', 63));

            GameManifest m = Manifest(
                File("missing.tre", "a" + new string('0', 63), 10),
                File("wrong_size.tre", "a" + new string('4', 63), 100),
                File("same_size_wrong_bytes.tre", "a" + new string('5', 63), 100));

            PatchPlan plan = PatchPlanner.Create(m, new LocalState(), probe, ContentFilter.CreateDefault(), false);

            Assert.Equal(3, plan.Downloads.Count);
            Assert.Equal(DownloadReason.NotInstalled, plan.Downloads.Single(d => d.Path == "missing.tre").Reason);
            Assert.Equal(DownloadReason.SizeChanged, plan.Downloads.Single(d => d.Path == "wrong_size.tre").Reason);
            Assert.Equal(DownloadReason.HashMismatch, plan.Downloads.Single(d => d.Path == "same_size_wrong_bytes.tre").Reason);
        }

        [Fact]
        public void A_size_match_alone_is_never_trusted()
        {
            // CurlHelper.cpp:82 opened the destination with "wb" (truncating a good file) and :88
            // ignored curl's return code, so a zero-byte or partial file routinely sat on disk.
            // Truncation changes the size, which catches it; a flipped byte does not, which is why
            // the hash is the actual authority.
            var probe = new FakeProbe();
            probe.Put("renegades.tre", 100, "e" + new string('7', 63));

            PatchPlan plan = PatchPlanner.Create(
                Manifest(File("renegades.tre", "a" + new string('7', 63), 100, 26)),
                new LocalState(), probe, ContentFilter.CreateDefault(), false);

            Assert.Single(plan.Downloads);
            Assert.Equal(DownloadReason.HashMismatch, plan.Downloads[0].Reason);
        }

        [Fact]
        public void Cache_avoids_rehashing_only_when_size_and_mtime_are_unchanged()
        {
            string sha = "a1" + new string('a', 62);
            var probe = new FakeProbe();
            probe.Put("renegades.tre", 100, sha, mtime: 5000);

            var state = new LocalState();
            state.Put("renegades.tre", sha, 100, 5000);

            var hashing = new CountingProbe(probe);
            PatchPlan plan = PatchPlanner.Create(
                Manifest(File("renegades.tre", sha, 100, 26)),
                state, hashing, ContentFilter.CreateDefault(), forceHash: false);

            Assert.Equal(1, plan.UpToDateCount);
            Assert.Equal(0, hashing.HashCalls);

            // Touch the file: same size, new mtime, but the bytes really are the same.
            probe.Files["renegades.tre"] = (100, sha, 9999);
            PatchPlan rehash = PatchPlanner.Create(
                Manifest(File("renegades.tre", sha, 100, 26)),
                state, hashing, ContentFilter.CreateDefault(), forceHash: false);

            Assert.Equal(1, rehash.UpToDateCount);
            Assert.Equal(1, hashing.HashCalls);
        }

        private sealed class CountingProbe : IInstallProbe
        {
            private readonly IInstallProbe _inner;
            public int HashCalls;
            public CountingProbe(IInstallProbe inner) { _inner = inner; }
            public FileStamp? Stamp(string p) => _inner.Stamp(p);
            public string? Hash(string p) { HashCalls++; return _inner.Hash(p); }
        }

        [Fact]
        public void Verify_rehashes_even_when_the_cache_says_current()
        {
            string sha = "ab" + new string('c', 62);
            var probe = new FakeProbe();
            probe.Put("renegades.tre", 100, "00" + new string('0', 62));   // silently corrupted

            var state = new LocalState();
            state.Put("renegades.tre", sha, 100, 1000);

            PatchPlan cached = PatchPlanner.Create(
                Manifest(File("renegades.tre", sha, 100, 26)), state, probe, ContentFilter.CreateDefault(), false);
            Assert.Equal(1, cached.UpToDateCount);

            PatchPlan verified = PatchPlanner.Create(
                Manifest(File("renegades.tre", sha, 100, 26)), state, probe, ContentFilter.CreateDefault(), true);
            Assert.Single(verified.Downloads);
            Assert.Equal(DownloadReason.VerificationRequested, verified.Downloads[0].Reason);
        }

        [Fact]
        public void A_player_owned_path_in_the_manifest_is_blocked_however_the_install_looks()
        {
            // This test used to prove the opposite: a createOnly entry was downloaded when absent and reported
            // as user-modified when present. swgemu.cfg was the only such entry, and it is a retail client file
            // (133 bytes, dated 2013-04-12 beside SWGEmu.exe), so the download half was us distributing the
            // player's own game. The flag is gone. What the planner guarantees now is the refusal: a manifest -
            // even one that passed validation, even a forged one - cannot make us write or delete a file the
            // install owns. Absent, present, or present-and-edited, all three land in Blocked.
            string sha = "cd" + new string('d', 62);
            ManifestFile playersFile = File("swgemu.cfg", sha, 40);

            PatchPlan fresh = PatchPlanner.Create(Manifest(playersFile), new LocalState(), new FakeProbe(),
                ContentFilter.CreateDefault(), false);
            Assert.Empty(fresh.Downloads);
            Assert.Contains("swgemu.cfg", fresh.Blocked);

            var edited = new FakeProbe();
            edited.Put("swgemu.cfg", 999, "ff" + new string('f', 62));
            PatchPlan existing = PatchPlanner.Create(Manifest(playersFile), new LocalState(), edited,
                ContentFilter.CreateDefault(), false);
            Assert.Empty(existing.Downloads);
            Assert.Contains("swgemu.cfg", existing.Blocked);

            // Verify mode, which re-fetches anything it cannot trust, is still not licence to overwrite it.
            PatchPlan verified = PatchPlanner.Create(Manifest(playersFile), new LocalState(), edited,
                ContentFilter.CreateDefault(), true);
            Assert.Empty(verified.Downloads);
            Assert.Contains("swgemu.cfg", verified.Blocked);
        }

        [Fact]
        public void Orphans_are_only_ever_the_paths_the_launcher_installed()
        {
            var probe = new FakeProbe();
            probe.Put("renegades.tre", 100, "a" + new string('1', 63));

            var state = new LocalState();
            state.Put("renegades.tre", "a" + new string('1', 63), 100, 1000);
            state.Put("old_server_overlay.tre", "b" + new string('2', 63), 50, 1000);
            state.Put("user.cfg", "c" + new string('3', 63), 10, 1000);   // protected: never a candidate

            PatchPlan plan = PatchPlanner.Create(
                Manifest(File("renegades.tre", "a" + new string('1', 63), 100, 26)),
                state, probe, ContentFilter.CreateDefault(), false);

            Assert.Equal(new[] { "old_server_overlay.tre" }, plan.DeleteCandidates.ToArray());
            Assert.DoesNotContain("user.cfg", plan.DeleteCandidates);
        }

        /// <summary>
        /// The one manifest shape that empties an install instead of updating it: no files listed, diffed
        /// against an install that has our content on it. Every tracked file becomes a delete candidate, and
        /// the plan would read as a legitimate cleanup. scan refuses to publish such a manifest once content
        /// is live, so reaching the client at all means a hand-edited or foreign manifest - and the planner
        /// says stop rather than delete.
        /// </summary>
        [Fact]
        public void An_empty_manifest_against_an_install_that_has_our_content_is_flagged()
        {
            var probe = new FakeProbe();
            probe.Put("rg_patch_0026.tre", 100, "a" + new string('1', 63));

            var state = new LocalState();
            state.Put("rg_patch_0026.tre", "a" + new string('1', 63), 100, 1000);

            PatchPlan plan = PatchPlanner.Create(Manifest(), state, probe, ContentFilter.CreateDefault(), false);

            Assert.True(plan.EmptyManifestAgainstInstalledFiles);
            Assert.Equal(new[] { "rg_patch_0026.tre" }, plan.DeleteCandidates.ToArray());
        }

        [Fact]
        public void An_empty_manifest_on_an_install_with_nothing_of_ours_is_just_patch_zero()
        {
            PatchPlan plan = PatchPlanner.Create(Manifest(), new LocalState(), new FakeProbe(),
                ContentFilter.CreateDefault(), false);

            Assert.False(plan.EmptyManifestAgainstInstalledFiles);
            Assert.True(plan.IsCurrent);
        }

        /// <summary>
        /// The base client is the player's own copyrighted game, already installed, and not something we
        /// can hand them back. A manifest naming one is a mistake or a compromised CDN; either way the
        /// launcher must neither overwrite the player's file nor pretend it fetched ours.
        /// </summary>
        [Fact]
        public void A_manifest_naming_a_base_client_tree_is_blocked_and_never_downloaded()
        {
            var baseClient = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bottom.tre", "default_patch.tre" };
            var probe = new FakeProbe();
            probe.Put("bottom.tre", 300, "c" + new string('3', 63));

            PatchPlan plan = PatchPlanner.Create(
                Manifest(File("bottom.tre", "z" + new string('9', 63), 300, 0),      // would look corrupt
                         File("renegades.tre", "a" + new string('1', 63), 100, 26)), // genuinely ours
                new LocalState(), probe, ContentFilter.CreateDefault(), false, baseClient);

            Assert.Equal(new[] { "bottom.tre" }, plan.Blocked.ToArray());
            Assert.DoesNotContain("bottom.tre", plan.Downloads.Select(d => d.Path));
            Assert.Equal(new[] { "renegades.tre" }, plan.Downloads.Select(d => d.Path).ToArray());
        }

        /// <summary>
        /// The destructive half: an earlier bad manifest recorded a base-client file as launcher-owned,
        /// so cleanup would later "remove an orphan" by deleting a game file the player owns and cannot
        /// re-download from us. That path is closed regardless of what the local state claims.
        /// </summary>
        [Fact]
        public void A_base_client_file_is_never_a_delete_candidate_even_if_state_thinks_we_installed_it()
        {
            var baseClient = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bottom.tre" };
            var probe = new FakeProbe();
            probe.Put("bottom.tre", 300, "c" + new string('3', 63));

            var state = new LocalState();
            state.Put("bottom.tre", "c" + new string('3', 63), 300, 1000);
            state.Put("old_custom.tre", "b" + new string('2', 63), 50, 1000);

            PatchPlan plan = PatchPlanner.Create(
                Manifest(File("renegades.tre", "a" + new string('1', 63), 100, 26)),
                state, probe, ContentFilter.CreateDefault(), false, baseClient);

            Assert.Equal(new[] { "old_custom.tre" }, plan.DeleteCandidates.ToArray());
            Assert.DoesNotContain("bottom.tre", plan.DeleteCandidates);
        }

        [Fact]
        public void An_up_to_date_install_produces_no_work()
        {
            var probe = new FakeProbe();
            probe.Put("renegades.tre", 100, "a" + new string('1', 63));
            probe.Put("bottom.tre", 300, "c" + new string('3', 63));

            PatchPlan plan = PatchPlanner.Create(
                Manifest(File("renegades.tre", "a" + new string('1', 63), 100, 26),
                         File("bottom.tre", "c" + new string('3', 63), 300, 0)),
                new LocalState(), probe, ContentFilter.CreateDefault(), false);

            Assert.True(plan.IsCurrent);
            Assert.Equal(0, plan.TotalBytes);
        }

        [Fact]
        public void Total_bytes_is_reported_before_anything_downloads()
        {
            var probe = new FakeProbe();
            PatchPlan plan = PatchPlanner.Create(
                Manifest(File("a.tre", "a" + new string('1', 63), 1_000_000, 1),
                         File("b.tre", "b" + new string('2', 63), 2_500_000, 2)),
                new LocalState(), probe, ContentFilter.CreateDefault(), false);

            Assert.Equal(3_500_000, plan.TotalBytes);
        }
    }
}
