using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Renegades.Patching
{
    public sealed class CfgRenderException : Exception
    {
        public CfgRenderException(string message) : base(message) { }
    }

    public sealed class CfgRenderResult
    {
        public string Text { get; set; } = string.Empty;

        /// <summary>searchTree keys claimed by more than one tree. Reported, never auto-renumbered.</summary>
        public List<string> DuplicateTreeKeys { get; } = new List<string>();

        /// <summary>The number written into maxSearchPriority: one past the highest priority mounted. If it
        /// is not greater than every mount, the client stops reading the list early and the top trees - ours -
        /// simply never load.</summary>
        public int MaxSearchPriority { get; set; }

        public bool HasWarnings => DuplicateTreeKeys.Count > 0;
    }

    /// <summary>What a <see cref="CfgRenderer.MergeSharedFileSection"/> did, or why it refused.</summary>
    public sealed class CfgMergeResult
    {
        public string Text { get; set; } = string.Empty;

        /// <summary>Non-null when the file was NOT merged. Nothing is written on a refusal.</summary>
        public string? Problem { get; set; }

        public bool HasProblem => Problem != null;

        public bool Changed { get; set; }

        /// <summary>searchTree_ lines that were in the install's [SharedFile] and are gone now.</summary>
        public int MountLinesReplaced { get; set; }

        /// <summary>searchTree_ lines the merge wrote: our trees, then the base-client block.</summary>
        public int MountLinesWritten { get; set; }

        /// <summary>Section headers outside [SharedFile], copied through byte for byte.</summary>
        public int SectionsPreserved { get; set; }

        /// <summary>
        /// Extra maxSearchPriority lines found inside [SharedFile] and dropped. The ceiling is one number
        /// and a file that states it twice has one line that wins by position - which is exactly the kind
        /// of ambiguity that gets fixed by saying so out loud instead of leaving it in the file.
        /// </summary>
        public int DuplicatePriorityLines { get; set; }
    }

    /// <summary>
    /// Renders the two cfg files the launcher owns, from a template that ships as content.
    ///
    /// This is the fix for the drift problem: Updater.cpp hard-coded the whole tree list, spelled
    /// subscriptionFeatures wrong, and dropped messageOfTheDayTable - so patching quietly removed
    /// hand-installed trees like dungeons.tre and made the MOTD file it downloaded unused. Now the
    /// mount list is data in the manifest, the base-client block is a template nobody retypes, and
    /// every section outside [SharedFile] is the install's own - merged through byte for byte, never
    /// authored by us. user.cfg / options.cfg / swgemu.cfg are never written at all.
    ///
    /// WHOSE FILES THESE ARE. The template carries the base-client mount lines (bottom.tre, the
    /// data_*.tre and patch_*.tre trees, default_patch.tre) verbatim, and the manifest supplies only
    /// the lines WE add, spliced in at {{SEARCH_TREE_LINES}} - above the stock block, highest slot
    /// first, which is how a working install lists them (dungeons.tre at 27, renegades.tre at 26,
    /// then default_patch.tre at 25 downwards). We publish cfg text naming those files; we never publish the files
    /// themselves. They are the player's own copy of the game, they are copyrighted, and every
    /// client already has them. `patchtool scan` refuses a manifest that tries to ship one.
    ///
    /// That order IS the patching mechanism of the game itself: the client mounts .tre files in a
    /// specific sequence, and two trees may hold the same data with modifications, so a newer publish
    /// replaces an older one purely by where it sits in this list. Nothing else decides it - not the
    /// file name, not the timestamp, not the hash. So the list is copied verbatim, in order, and never
    /// renumbered or de-duplicated. The stock list carries repeated keys (searchTree_00_1 ~20 times,
    /// searchTree_01_13 six times, searchTree_00_14 twice) and still mounts every tree, and within a
    /// shared key it lists the publish that must win first: patch_11_01 above patch_11_00,
    /// data_sku1_05 above 04...00. The loader walks the section in order, it does not do one map
    /// lookup per key.
    ///
    /// Renumbering the keys to make them "unique" would reorder the mounts and could therefore pick
    /// the older publish as the winner - a content bug that no hash check in this pipeline can detect,
    /// because every file would be bit-for-bit correct. A key collision that involves one of OUR trees
    /// is consequently reported, and a human decides.
    /// </summary>
    public static class CfgRenderer
    {
        public const string TreeLinesPlaceholder = "{{SEARCH_TREE_LINES}}";
        public const string MaxSearchPriorityPlaceholder = "{{MAX_SEARCH_PRIORITY}}";

        /// <summary>
        /// The mount lines that are already written literally in the template - the base-client trees.
        /// The launcher never installs those files (they are the player's own copy of the game, and
        /// copyrighted), but the cfg it writes has to name them, because that list is where our trees
        /// attach. The template is the single source for it; there is no second copy to drift.
        /// </summary>
        public static List<TreeEntry> TemplateMounts(string template)
            => TreeTable.ParseFromCfg(template ?? string.Empty).Entries;

        public static CfgRenderResult Render(string template, IList<ManifestFile> files)
        {
            if (template == null) throw new CfgRenderException("cfg template is null");
            if (template.IndexOf(TreeLinesPlaceholder, StringComparison.Ordinal) < 0)
                throw new CfgRenderException("cfg template is missing " + TreeLinesPlaceholder);
            if (template.IndexOf(MaxSearchPriorityPlaceholder, StringComparison.Ordinal) < 0)
                throw new CfgRenderException("cfg template is missing " + MaxSearchPriorityPlaceholder);

            var sb = new StringBuilder();
            var total = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var ours = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var dupes = new List<string>();
            int maxPriority = -1;

            // The base-client lines count towards maxSearchPriority and towards key collisions even
            // though nothing here emitted them.
            foreach (TreeEntry e in TemplateMounts(template))
            {
                string key = Key(e.Flags, e.Priority);
                Bump(total, key);
                if (e.Priority > maxPriority) maxPriority = e.Priority;
            }

            // Collected first, then emitted, because the order our lines appear in carries meaning and
            // the order the manifest lists files in does not (it comes out of a directory walk). Every
            // install this repo has looked at lists our block highest-slot-first, above the base client's
            // own top line: searchTree_00_27, then 00_26, then the stock 00_25=default_patch.tre. So the
            // block is rendered in that shape whatever the manifest's order happens to be.
            //
            // OrderByDescending is a stable sort, which is what makes this safe: two trees sharing one
            // key keep the relative order they were listed in, and within a shared key the first line is
            // the one the client reads first. Reordering those two would silently crown the older publish.
            var ourLines = new List<ManifestFile>();

            foreach (ManifestFile f in files)
            {
                if (!f.TreePriority.HasValue) continue;

                int priority = f.TreePriority.Value;
                string flags = string.IsNullOrEmpty(f.TreeFlags) ? "00" : f.TreeFlags!;
                string key = Key(flags, priority);

                Bump(total, key);
                Bump(ours, key);

                ourLines.Add(f);
                if (priority > maxPriority) maxPriority = priority;
            }

            foreach (ManifestFile f in ourLines.OrderByDescending(f => f.TreePriority!.Value))
                sb.Append("\tsearchTree_").Append(Key(f.TreeFlags ?? "00", f.TreePriority!.Value))
                  .Append('=').Append(f.Path.Replace('\\', '/')).Append("\r\n");

            // The stock list repeats keys by design (searchTree_00_1 ~20 times, 01_13 six times,
            // 00_14 twice) and still mounts every tree, so a collision inside the stock block is
            // normal and reporting it every run would bury the real signal. What is worth a maintainer's
            // attention is a collision involving one of OUR trees: it means our tree is competing for
            // the same slot as something else, and which one wins is decided purely by list order.
            foreach (string key in ours.Keys)
                if (total[key] > 1) dupes.Add(key);
            dupes.Sort(StringComparer.OrdinalIgnoreCase);

            var res = new CfgRenderResult();
            foreach (string d in dupes) res.DuplicateTreeKeys.Add(d);

            string lines = sb.ToString().TrimEnd('\r', '\n');
            string text = template;
            if (lines.Length == 0)
                text = DropPlaceholderLine(text);
            else
                text = text.Replace(TreeLinesPlaceholder, lines);

            res.MaxSearchPriority = maxPriority + 1;
            res.Text = text.Replace(MaxSearchPriorityPlaceholder, res.MaxSearchPriority.ToString(CultureInfo.InvariantCulture));
            return res;
        }

        private static string Key(string flags, int priority)
            => (string.IsNullOrEmpty(flags) ? "00" : flags) + "_" + priority.ToString(CultureInfo.InvariantCulture);

        private static void Bump(Dictionary<string, int> map, string key)
        {
            map.TryGetValue(key, out int n);
            map[key] = n + 1;
        }

        /// <summary>
        /// No custom trees yet: take the placeholder and its own line out, so the generated cfg is not
        /// left with a stray blank line in the middle of [SharedFile].
        /// </summary>
        private static string DropPlaceholderLine(string text)
        {
            int at = text.IndexOf(TreeLinesPlaceholder, StringComparison.Ordinal);
            int end = at + TreeLinesPlaceholder.Length;
            if (end < text.Length && text[end] == '\r') end++;
            if (end < text.Length && text[end] == '\n') end++;
            return text.Substring(0, at) + text.Substring(end);
        }

        public static string RenderLiveCfg(string template, IList<ManifestFile> files)
        {
            return Render(template, files).Text;
        }

        /// <summary>The one section of swgemu_live.cfg that is ours to write.</summary>
        public const string SharedFileSectionHeader = "[SharedFile]";

        /// <summary>
        /// Writes the rendered mount block into a cfg an install ALREADY has, changing nothing outside
        /// the [SharedFile] section.
        ///
        /// WHY THIS EXISTS. The first write path put the whole rendered template over the player's
        /// swgemu_live.cfg - a wholesale rewrite of a file we do not own. The rule is "only work within
        /// the [SharedFile] settings... the client may have special regions in it for admins or other
        /// client settings that we do not want to change". A section this repo has never heard of would
        /// simply vanish, and nothing downstream would see it: the patch data would still hash clean, the
        /// manifest would still verify, and the player's client would come up configured differently.
        ///
        /// Exactly what a merge does:
        ///  - every line outside [SharedFile] is copied through untouched, in the file's own line endings;
        ///  - inside it, the maxSearchPriority line is updated in place and the searchTree_ lines are
        ///    replaced by the rendered block - our trees at 26 and up, then the base-client lines in the
        ///    order the template states them. The block goes in as one list rather than being spliced into
        ///    the old one, because that list order IS the game's override mechanism;
        ///  - every other line inside [SharedFile] - a setting, a comment, a blank - stays where it was;
        ///  - a file with no [SharedFile] header, or with more than one, is refused with Problem set and
        ///    nothing written. The whole rule rests on there being exactly one section to own.
        ///
        /// Phase 2 of the launcher (the client side, not yet built) must merge through here too: a patcher
        /// that respects the install and a launcher that overwrites it is two answers to one question.
        /// </summary>
        public static CfgMergeResult MergeSharedFileSection(string existing, string rendered)
        {
            if (existing == null) throw new CfgRenderException("existing cfg is null");
            if (rendered == null) throw new CfgRenderException("rendered cfg is null");

            var res = new CfgMergeResult { Text = existing };

            // The rendered text is machine-generated from the template, so every mount line in it is part of
            // the block we are writing - ours on top, the base client below, in that order already.
            List<string> wantTrees = new List<string>();
            string? wantPriority = null;
            foreach (string l in rendered.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                if (IsTreeLine(l)) { wantTrees.Add(l.TrimEnd()); continue; }
                if (IsPriorityLine(l) && wantPriority == null) wantPriority = l.Trim();
            }

            List<CfgLine> lines = ScanLines(existing);
            string nl = DominantEnding(lines);

            int headerAt = -1, headerCount = 0, sections = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                if (!IsSectionHeader(lines[i].Text)) continue;
                sections++;
                if (string.Equals(lines[i].Text.Trim(), SharedFileSectionHeader, StringComparison.OrdinalIgnoreCase))
                { headerCount++; headerAt = i; }
            }
            res.SectionsPreserved = sections - (headerCount > 0 ? 1 : 0);

            if (headerCount == 0)
            {
                res.Problem = "this " + SharedFileSectionHeader + " merge refused: the file has no " + SharedFileSectionHeader
                    + " section at all, so there is nothing here we are allowed to rewrite. Refusing rather than"
                    + " appending one, because a mount block written into the wrong place in a cfg is a cfg the"
                    + " client reads differently - and every hash would still pass.";
                return res;
            }
            if (headerCount > 1)
            {
                res.Problem = "this " + SharedFileSectionHeader + " merge refused: the file has " + headerCount
                    + " " + SharedFileSectionHeader + " sections. Which one the client reads is a guess, and a"
                    + " guess here decides which .tre wins - fix the file by hand first.";
                return res;
            }

            int bodyEnd = lines.Count;
            for (int i = headerAt + 1; i < lines.Count; i++)
                if (IsSectionHeader(lines[i].Text)) { bodyEnd = i; break; }

            var body = new List<CfgLine>(bodyEnd - headerAt - 1 + wantTrees.Count);
            int priorityOut = -1;
            bool blockWritten = wantTrees.Count == 0;

            for (int i = headerAt + 1; i < bodyEnd; i++)
            {
                CfgLine l = lines[i];

                if (IsPriorityLine(l.Text))
                {
                    // Nothing to write it with - the rendered block carries no ceiling, which only happens
                    // for a template with no placeholder. Keep the install's own line rather than delete it.
                    if (wantPriority == null) { body.Add(l); continue; }

                    if (priorityOut < 0)
                    {
                        priorityOut = body.Count;
                        body.Add(new CfgLine(Leading(l.Text) + wantPriority, l.Ending.Length > 0 ? l.Ending : nl));
                    }
                    else
                    {
                        res.DuplicatePriorityLines++;
                    }
                    continue;
                }

                if (IsTreeLine(l.Text))
                {
                    res.MountLinesReplaced++;
                    if (blockWritten) continue;

                    // Written at the position the install's own first mount line had, in that file's own
                    // indentation, so the section keeps the shape the maintainer sees when they open it.
                    blockWritten = true;
                    string indent = Leading(l.Text);
                    foreach (string t in wantTrees)
                        body.Add(new CfgLine(indent + t.TrimStart(), l.Ending.Length > 0 ? l.Ending : nl));
                    continue;
                }

                body.Add(l);
            }

            if (!blockWritten && wantTrees.Count > 0)
            {
                // No mount lines here yet: put the block under the ceiling, which is where the template
                // keeps it, rather than at the end of the section where it would sit after unrelated
                // settings and read like an afterthought.
                int at = priorityOut >= 0 ? priorityOut + 1 : 0;
                for (int n = 0; n < wantTrees.Count; n++)
                    body.Insert(at + n, new CfgLine("\t" + wantTrees[n].TrimStart(), nl));
            }

            if (priorityOut < 0 && wantPriority != null)
                body.Insert(0, new CfgLine("\t" + wantPriority, nl));

            res.MountLinesWritten = wantTrees.Count;

            var sb = new StringBuilder(existing.Length + 1024);
            for (int i = 0; i <= headerAt; i++) sb.Append(lines[i].Text).Append(lines[i].Ending);
            foreach (CfgLine l in body) sb.Append(l.Text).Append(l.Ending);
            for (int i = bodyEnd; i < lines.Count; i++) sb.Append(lines[i].Text).Append(lines[i].Ending);

            res.Text = sb.ToString();
            res.Changed = !string.Equals(res.Text, existing, StringComparison.Ordinal);
            return res;
        }

        private struct CfgLine
        {
            public string Text;
            public string Ending;
            public CfgLine(string text, string ending) { Text = text; Ending = ending; }
        }

        /// <summary>
        /// Lines with their endings kept. Splitting and re-joining with one newline style would rewrite
        /// every line of a file whose endings differ from ours, and "do not edit any other section" has to
        /// mean the bytes, not just the text.
        /// </summary>
        private static List<CfgLine> ScanLines(string text)
        {
            var list = new List<CfgLine>();
            int i = 0;
            while (true)
            {
                int start = i;
                while (i < text.Length && text[i] != '\r' && text[i] != '\n') i++;
                string body = text.Substring(start, i - start);
                string end = string.Empty;
                if (i < text.Length)
                {
                    if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') { end = "\r\n"; i += 2; }
                    else { end = text[i] == '\n' ? "\n" : "\r"; i++; }
                }
                list.Add(new CfgLine(body, end));
                if (end.Length == 0) break;
            }
            return list;
        }

        private static string DominantEnding(List<CfgLine> lines)
        {
            int crlf = 0, lf = 0;
            foreach (CfgLine l in lines)
            {
                if (l.Ending == "\r\n") crlf++;
                else if (l.Ending == "\n") lf++;
            }
            return lf > crlf ? "\n" : "\r\n";
        }

        private static string Leading(string line)
        {
            int n = 0;
            while (n < line.Length && (line[n] == ' ' || line[n] == '\t')) n++;
            return line.Substring(0, n);
        }

        private static bool IsSectionHeader(string line)
        {
            string t = line.Trim();
            return t.Length > 1 && t[0] == '[' && t[t.Length - 1] == ']';
        }

        /// <summary>
        /// How many <see cref="SharedFileSectionHeader"/> headers a cfg carries. A caller deciding whether a
        /// file still needs writing asks the same question the merge asks, because the merge refuses anything
        /// else: one section is the whole basis of "we own this part and nothing outside it".
        /// </summary>
        public static int CountSharedFileSections(string cfgText)
        {
            int n = 0;
            foreach (string raw in (cfgText ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                if (IsSectionHeader(raw) && string.Equals(raw.Trim(), SharedFileSectionHeader, StringComparison.OrdinalIgnoreCase))
                    n++;
            return n;
        }

        /// <summary>
        /// The maxSearchPriority a cfg states, or false when it states none. The first one wins, matching
        /// what <see cref="MergeSharedFileSection"/> does with a file that repeats the key.
        /// </summary>
        public static bool TryReadMaxSearchPriority(string cfgText, out int value)
        {
            value = 0;
            foreach (string raw in (cfgText ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                if (!IsPriorityLine(raw)) continue;
                int eq = raw.IndexOf('=');
                if (eq <= 0) continue;
                if (int.TryParse(raw.Substring(eq + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p))
                {
                    value = p;
                    return true;
                }
            }
            return false;
        }

        private static bool IsTreeLine(string line)
        {
            string t = line.TrimStart();
            return t.StartsWith("searchTree_", StringComparison.OrdinalIgnoreCase) && t.IndexOf('=') > 0;
        }

        private static bool IsPriorityLine(string line)
        {
            string t = line.TrimStart();
            return t.StartsWith("maxSearchPriority", StringComparison.OrdinalIgnoreCase) && t.IndexOf('=') > 0;
        }

        public static string RenderLoginCfg(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host)) throw new CfgRenderException("login host is empty");
            if (port <= 0 || port > 65535) throw new CfgRenderException("login port out of range: " + port);

            var sb = new StringBuilder();
            sb.Append("[ClientGame]\r\n");
            sb.Append("loginServerAddress0=").Append(host).Append("\r\n");
            sb.Append("loginServerPort0=").Append(port.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            return sb.ToString();
        }
    }
}
