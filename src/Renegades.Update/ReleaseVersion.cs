using System;
using System.Collections.Generic;

namespace Renegades.Update
{
    /// <summary>
    /// A release version, compared NUMERICALLY, part by part.
    ///
    /// The same rule the manifest applies to its build integer ("Comparison is numeric, never
    /// substring") and for the same reason: a string compare is confidently wrong on the one case
    /// that matters. "1.10.0" is older than "1.9.0" to strcmp, so a player on 1.9.0 is told they are
    /// current forever, and the update that fixes them is never offered.
    ///
    /// Accepted spellings, because four different places name a version and none of them agree:
    /// a release tag ("v1.4.0"), a file version read off disk ("1.4.0.0"), and an SDK build stamped
    /// with source revision metadata ("1.4.0+abc123"). All three parse to one comparable value.
    /// </summary>
    public sealed class ReleaseVersion : IComparable<ReleaseVersion>, IEquatable<ReleaseVersion>
    {
        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }

        /// <summary>The fourth part a .NET file version carries ("1.4.0.0"). Zero when the tag omits it.</summary>
        public int Revision { get; }

        /// <summary>
        /// Text after the first '-', empty for a final release. "rc.1", "beta-2".
        /// Kept as opaque text and compared by name: prereleases are rare here, and a full SemVer
        /// identifier comparison (numeric-aware, per dot-separated identifier) would be more code
        /// than the case deserves.
        /// </summary>
        public string PreRelease { get; } = string.Empty;

        public ReleaseVersion(int major, int minor, int patch, int revision, string preRelease)
        {
            Major = major; Minor = minor; Patch = patch; Revision = revision;
            PreRelease = preRelease ?? string.Empty;
        }

        /// <summary>True when this is a final release rather than a prerelease of one.</summary>
        public bool IsFinal => PreRelease.Length == 0;

        public static ReleaseVersion Parse(string text)
        {
            if (!TryParse(text, out ReleaseVersion? v) || v == null)
                throw new FormatException("not a release version: \"" + text + "\"");
            return v;
        }

        /// <summary>
        /// Parses leniently on shape (a leading 'v' and '+' metadata are decoration, not identity) and
        /// strictly on content: digits and dots only in the numeric part, so "latest", "v1.x", or a
        /// half-written tag is a refusal rather than a zero that quietly means "up to date".
        /// </summary>
        public static bool TryParse(string? text, out ReleaseVersion? version)
        {
            version = null;
            if (text == null) return false;

            // Explicit null test rather than IsNullOrWhiteSpace: the older reference assemblies this
            // library targets do not annotate that method, so the compiler cannot use it for flow
            // analysis and warns about the dereference below it.
            string s = text.Trim();
            if (s.Length == 0) return false;
            if (s[0] == 'v' || s[0] == 'V') s = s.Substring(1);

            // Build metadata: InformationalVersion writes "1.4.0+<commit>", which must not make the
            // same release compare unequal to itself across two builds.
            int plus = s.IndexOf('+');
            if (plus >= 0) s = s.Substring(0, plus);

            string pre = string.Empty;
            int dash = s.IndexOf('-');
            if (dash >= 0)
            {
                pre = s.Substring(dash + 1);
                s = s.Substring(0, dash);
            }

            if (!IsSafePreRelease(pre)) return false;

            string[] parts = s.Split('.');
            if (parts.Length == 0 || parts.Length > 4) return false;

            int[] num = new int[4];
            for (int i = 0; i < parts.Length; i++)
            {
                // Cap the digit count so "99999999999999" cannot silently wrap into a small number,
                // and require every character to be a digit: "1.4.x" must not parse as 1.4.0.
                string p = parts[i];
                if (p.Length == 0 || p.Length > 9) return false;

                int acc = 0;
                for (int c = 0; c < p.Length; c++)
                {
                    if (p[c] < '0' || p[c] > '9') return false;
                    acc = acc * 10 + (p[c] - '0');
                }
                num[i] = acc;
            }

            version = new ReleaseVersion(num[0], num[1], num[2], num[3], pre);
            return true;
        }

        private static bool IsSafePreRelease(string pre)
        {
            if (pre.Length == 0) return true;
            if (pre.Length > 32) return false;
            for (int i = 0; i < pre.Length; i++)
            {
                char c = pre[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '.' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        public int CompareTo(ReleaseVersion? other)
        {
            // "is null", never "== null": this type overloads ==, and an overloaded == would route
            // straight back into Compare below. That is not a style preference - the first version of
            // this file recursed infinitely and the test host died with a stack overflow.
            if (other is null) return 1;   // a real version is always newer than "no version"

            if (Major != other.Major) return Major < other.Major ? -1 : 1;
            if (Minor != other.Minor) return Minor < other.Minor ? -1 : 1;
            if (Patch != other.Patch) return Patch < other.Patch ? -1 : 1;
            if (Revision != other.Revision) return Revision < other.Revision ? -1 : 1;

            // A prerelease is EARLIER than the final release it leads to, so 1.5.0 is still offered
            // to a player sitting on 1.5.0-rc.2. Reversing this strands them on the rc forever.
            if (PreRelease.Length == 0 && other.PreRelease.Length == 0) return 0;
            if (PreRelease.Length == 0) return 1;
            if (other.PreRelease.Length == 0) return -1;

            return string.CompareOrdinal(PreRelease, other.PreRelease);
        }

        public bool Equals(ReleaseVersion? other) => other is not null && CompareTo(other) == 0;
        public override bool Equals(object? obj) => obj is ReleaseVersion v && Equals(v);
        public override int GetHashCode()
        {
            unchecked
            {
                int h = 17;
                h = h * 31 + Major; h = h * 31 + Minor; h = h * 31 + Patch;
                h = h * 31 + Revision; h = h * 31 + StringComparer.Ordinal.GetHashCode(PreRelease);
                return h;
            }
        }

        public override string ToString()
        {
            string s = Major + "." + Minor + "." + Patch;
            if (Revision != 0) s += "." + Revision;
            if (PreRelease.Length > 0) s += "-" + PreRelease;
            return s;
        }

        public static bool operator >(ReleaseVersion? a, ReleaseVersion? b) => Compare(a, b) > 0;
        public static bool operator <(ReleaseVersion? a, ReleaseVersion? b) => Compare(a, b) < 0;
        public static bool operator >=(ReleaseVersion? a, ReleaseVersion? b) => Compare(a, b) >= 0;
        public static bool operator <=(ReleaseVersion? a, ReleaseVersion? b) => Compare(a, b) <= 0;
        public static bool operator ==(ReleaseVersion? a, ReleaseVersion? b) => Compare(a, b) == 0;
        public static bool operator !=(ReleaseVersion? a, ReleaseVersion? b) => Compare(a, b) != 0;

        private static int Compare(ReleaseVersion? a, ReleaseVersion? b)
        {
            // Every null test here is "is null", not "== null". Using == would call this operator's own
            // family of operators, which land back here, and the process dies in the stack overflow
            // before anything reports it. CompareTo(null) is defined to be 1, so a null installed
            // version compares as older rather than throwing.
            if (ReferenceEquals(a, b)) return 0;
            if (a is null) return b is null ? 0 : -1;
            if (b is null) return 1;
            return a.CompareTo(b);
        }

        /// <summary>
        /// The one decision the launcher and the updater must agree on: is the candidate newer than
        /// what is installed. Everything else is presentation.
        /// </summary>
        public static bool IsNewerThan(ReleaseVersion? candidate, ReleaseVersion? installed)
        {
            if (candidate is null) return false;         // nothing to offer is not an update
            if (installed is null) return true;          // an install that reports no version is not current
            return candidate > installed;
        }

        /// <summary>Sorts oldest first. Handy for listing available versions without re-deriving the rules.</summary>
        public static List<ReleaseVersion> SortAsc(IEnumerable<ReleaseVersion> versions)
        {
            var list = new List<ReleaseVersion>(versions);
            list.Sort((a, b) => a.CompareTo(b));
            return list;
        }
    }
}
