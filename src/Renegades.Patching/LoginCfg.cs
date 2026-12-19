using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;

namespace Renegades.Patching
{
    /// <summary>
    /// The two lines that say which server a client knocks on:
    ///
    ///     [ClientGame]
    ///     loginServerAddress0=216.59.129.66
    ///     loginServerPort0=44453
    ///
    /// The patcher keeps them in settings.cfg, in exactly this shape, because that is the shape the
    /// launcher writes into the install as swgemu_login.cfg. One file, edited by hand, in the format the
    /// game consumes - rather than an address written in three places that can disagree.
    ///
    /// Comments (# or ;) are skipped, as in a real cfg: an install's file carries
    /// "#loginServerAddress0=127.0.0.1" left above the live line. The last uncommented occurrence wins,
    /// matching how the client reads the section.
    /// </summary>
    public sealed class LoginCfg
    {
        public string Host { get; private set; } = string.Empty;
        public int Port { get; private set; }
        public bool Found { get; private set; }

        /// <summary>Set when the text held more than one uncommented address line, so a stale duplicate
        /// above or below the live one becomes visible instead of silently deciding the server.</summary>
        public int AddressLines { get; private set; }

        /// <summary>
        /// The text a settings.cfg starts life with: the two keys the game reads, uncommented, under a
        /// header that says what the file is and who consumes it. Comment lines are deliberate - a real
        /// install's cfg carries commented-out old addresses, and the file should read the same way.
        /// </summary>
        public static string DefaultText(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("default login host is empty", nameof(host));
            if (port <= 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port), port, "login port out of range");

            return
                "# Which server every client knocks on. This file is the one place that is written down;\r\n" +
                "# patchtool reads it on every run, publishes it in the manifest, and the launcher writes\r\n" +
                "# it into each install as swgemu_login.cfg.\r\n" +
                "#\r\n" +
                "# Change the address or the port here, then run 'patchtool scan' so the patch number moves\r\n" +
                "# - clients short-circuit on a patch they already have and would never rewrite their cfg.\r\n" +
                "# Comments (# or ;) are skipped exactly as the game skips them; the last uncommented\r\n" +
                "# address wins.\r\n" +
                "\r\n" +
                "[ClientGame]\r\n" +
                "loginServerAddress0=" + host + "\r\n" +
                "loginServerPort0=" + port.ToString(CultureInfo.InvariantCulture) + "\r\n";
        }

        /// <summary>
        /// Read settings.cfg, writing it from these defaults first if it is not there. <paramref name="created"/>
        /// says whether the file was just made, so the caller can say so out loud: a file appearing in the
        /// folder someone is standing in should never be silent.
        /// </summary>
        public static LoginCfg LoadOrCreate(string path, string defaultHost, int defaultPort, out bool created)
        {
            created = false;
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("settings file path is empty", nameof(path));

            if (!File.Exists(path))
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);

                // No BOM: this file is read by the game as well as by us, and it is hand-edited.
                File.WriteAllText(path, DefaultText(defaultHost, defaultPort), new UTF8Encoding(false));
                created = true;
            }

            return Parse(File.ReadAllText(path, Encoding.UTF8));
        }

        public static LoginCfg Parse(string text)
        {
            var r = new LoginCfg();
            foreach (string raw in (text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";") || line.StartsWith("[")) continue;

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();

                if (key.Equals("loginServerAddress0", StringComparison.OrdinalIgnoreCase))
                {
                    r.AddressLines++;
                    r.Host = value;
                    r.Found = true;
                }
                else if (key.Equals("loginServerPort0", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p)) r.Port = p;
                }
            }
            return r;
        }

        public bool IsIpv4 => IPAddress.TryParse(Host, out IPAddress? a) && a!.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

        /// <summary>
        /// True for the ranges that only mean something on someone's own network: 10/8, 172.16/12,
        /// 192.168/16, 127/8, 169.254/16, and ::1. Publishing one of these is not a typo the client can
        /// work around - every player outside the LAN fails at login with no useful error, which is
        /// precisely the class of bug this pipeline was rebuilt to end.
        /// </summary>
        public bool IsPrivateAddress => IsPrivateHost(Host);

        /// <summary>Static form, so the same rule can be applied to manifest.Login.Host without first
        /// building this object from cfg text.</summary>
        public static bool IsPrivateHost(string? host)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            if (!IPAddress.TryParse(host, out IPAddress? a)) return false;
            if (a!.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return IPAddress.IsLoopback(a);

            byte[] b = a.GetAddressBytes();
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 127) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 0) return true;
            return false;
        }

        public string Describe() => Found ? (Host + ":" + Port.ToString(CultureInfo.InvariantCulture)) : "(no login server set)";
    }
}
