using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Renegades.Patching;
using Renegades.Update;

namespace Renegades.Launcher
{
    /// <summary>
    /// The player's whole interface: what folder this is, what patch it is on, what the server has, and
    /// the one button that acts on all of it. The window decides nothing on its own - it calls into
    /// Renegades.Patching, which is the same code the tests exercise.
    ///
    /// The skin is the SWGEmu multi-launcher's: a borderless black-and-red window whose background is
    /// transparent, the console where the log goes, and along the bottom the download bar beside a single
    /// button that says Update, Play or Cancel depending on what this install actually needs. There are
    /// no tabs - the console is the whole middle of the window, which is where the old launcher's Debug
    /// tab lived.
    ///
    /// The canvas is always exactly 900x500 and never changes - the application's size has nothing to
    /// do with the background picture. The picture is scaled onto that canvas at its own proportions:
    /// one scale factor for both axes, whole picture (not just its opaque panel), centered, and never
    /// cropped - whatever the source picture's resolution or internal margins are. Drop a
    /// launcher_background.png (or background.png) next to the exe to swap the art
    /// without rebuilding. The picture's transparent regions are keyed out of the window - the same
    /// trick the SWGEmu launcher uses - and the alpha is thresholded to 0/255 (see BackgroundFrom),
    /// because a keyed window can only see through pixels that key out exactly; soft half-transparent
    /// fades would otherwise come back as a haze over the art.
    /// </summary>
    internal sealed class LauncherForm : Form
    {
        private const string GameExeName = "SWGEmu.exe";

        // The one sentence shown when the patch bucket cannot be read. It names no URL and no status
        // code, because "manifest.json answered 404 Not Found" is not something a player can act on and
        // it reads like their own install is broken. What it does say is the consequence: nobody could
        // confirm this install is current, and continuing is allowed.
        private const string ServiceDownMessage =
            "Unable to reach patching service. You may encounter issues if you continue.";

        // The canvas is always exactly this size. The window is 900x500 whether the picture is or
        // not; a picture of any other resolution is scaled onto it at its own proportions, never the
        // other way round.
        private const int CanvasWidth = 900;
        private const int CanvasHeight = 500;

        // The layout is written in canvas pixels, measured off the window the same way the art is drawn,
        // because the art and the window are both 900x500 and the picture lands on the canvas 1:1. The
        // console occupies the middle of the art; the download bar and the one action button share the
        // row under it, both RowHeight tall with their top and bottom edges on the same line - the bar
        // from the console's left edge to the button's left edge, the button up to the console's right.
        // Nothing overlaps: the row starts exactly where the console ends, and RowBottom 445 is inside
        // the art's black panel, which stops at 449, so the whole row sits on artwork.
        //
        // LogTop is far enough down to clear the RENEGADES logo, which overhangs the top-left of the
        // art's panel and reaches 33px inside it; 90px leaves 1px of black between them.
        private const int LogLeft = 60;
        private const int LogRight = 840;
        private const int LogTop = 90;
        private const int LogBottom = 400;
        private const int RowTop = LogBottom;
        private const int RowBottom = 445;
        private const int RowHeight = RowBottom - RowTop;          // 45
        private const int ButtonWidth = 200;                       // ButtonLeft = 640
        private const int ButtonLeft = LogRight - ButtonWidth;
        // The status line reads out in the strip along the top of the art, between the logo and the
        // window's own close/minimize squares, so it never sits over the console or the button.
        private const int StatusLeft = 300;
        private const int StatusTop = 52;
        private const int StatusRight = 780;
        private const int StatusHeight = 30;
        // The window's own chrome: 21x19 red squares, flush with the art's top-right corner.
        private const int ChromeTop = 58;
        private const int ChromeCloseLeft = 823;
        private const int ChromeMinimizeLeft = 798;

        // The SWGEmu launcher's own key color: the picture's transparent regions blend into the back
        // color, and the TransparencyKey then keys that color out of the window, so the picture alone
        // carries the visual and the window takes the shape of the art.
        private static readonly Color KeyColor = Color.DarkCyan;

        private static readonly Color Red = Color.Red;
        private static readonly Color DarkRed = Color.FromArgb(110, 0, 0);

        private readonly string _gameRoot;
        // The artwork, already fitted to the canvas, blitted 1:1 by OnPaint. Null when there is no art.
        private readonly Image? _skin;
        private readonly Label _statusLabel = new Label
        {
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.Black,
            ForeColor = Red,
            Font = new Font("Arial", 20f, FontStyle.Regular, GraphicsUnit.Pixel),
            Cursor = Cursors.Default,
        };

        // One button, not a row of them: it says Play when there is nothing left to fetch and this folder
        // holds a client to launch - which covers being current and covers the patch service being
        // unreachable, because nobody can say this install is not current - Update when there is still
        // patching to do or the feed was refused, N/A when there is nothing left to fetch AND no client
        // here to launch, and Cancel while a patch is running. The player should not have to work out
        // which of four buttons is the one they want; the launcher knows what this folder can do.
        private readonly Button _actionButton = new Button { Text = "Update" };

        private readonly ProgressBar _progress = new ProgressBar { Style = ProgressBarStyle.Continuous };
        private readonly RichTextBox _log = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            HideSelection = false,
            DetectUrls = false,
            BorderStyle = BorderStyle.None,
            BackColor = Color.Black,
            ForeColor = Color.Gray,
            Font = new Font("Consolas", 9.75f),
        };

        // Which launcher this actually is, read off the file on disk rather than from a compiled-in
        // constant or from launcher-state.json. A constant cannot be trusted after a half-finished
        // self-update, and a state file records an intention rather than a fact; the exe sitting in this
        // folder is the fact. It is also the only number a support thread can act on when a player says
        // "I have the latest one", and it is the number the update check compares against later.
        // Read once: the file cannot change underneath a running process except by the updater, and the
        // updater ends this process before it does.
        private readonly VersionRead _selfVersion = InstalledVersion.ReadSelf();

        private readonly PictureBox _closeButton;
        private readonly PictureBox _minimizeButton;

        private CancellationTokenSource? _cts;
        private bool _busy;
        // A cancel press has already been taken. The apply loop only notices between files, so without
        // this the button would keep inviting the same press over again, each one logging the same line.
        private bool _cancelling;
        // What the one button is offering right now. One value, not two booleans: Play and N/A are the
        // same finding - there is nothing left to fetch - and differ only in whether this folder has a
        // client to launch, so they belong in one decision that cannot drift out of step with itself.
        private Offer _offer = Offer.Update;
        // The launcher-update question is asked once per window. A player who says "no" and then meets the
        // same dialog again because something else re-ran the boot checks has been asked twice for the same
        // decision, which is how people start clicking Yes without reading.
        private bool _launcherUpdateAsked;
        // Set on the way out of a handoff, when the updater is already running and waiting for this window to
        // let go of the folder. Nothing here may cancel that close: a player who answered Yes to the handoff and
        // then met a second question about a half-finished patch would most likely answer it the way the first
        // one did not mean, and the update would fail against a folder still in use.
        private bool _handingOff;

        private enum Offer { Update, Play, NotAvailable }
        private long _planBytes, _doneBytes;
        private bool _canPatch;
        private bool _dragging;
        private Point _dragLast;

        public LauncherForm()
        {
            // The install is the folder this exe lives in. A launcher that patches some folder it found by
            // asking is a launcher that patches the wrong folder when the question is misread, and it makes
            // "which copy am I patching" a thing a player has to keep in their head.
            _gameRoot = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));

            Text = "Renegades";
            // The taskbar and Alt-Tab wear the same picture as the exe's own icon, since this
            // borderless window has no title bar of its own to show one on.
            Icon = LoadAppIcon();
            Font = new Font("Segoe UI", 9f);
            AutoScaleMode = AutoScaleMode.None;      // every size here is chosen in pixels, once
            FormBorderStyle = FormBorderStyle.None; // borderless, like the SWGEmu launcher it wears
            ControlBox = false;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            // The canvas is always exactly 900x500. It never changes, whatever picture is loaded.
            ClientSize = new Size(CanvasWidth, CanvasHeight);

            // The background is transparent, the way the SWGEmu launcher makes it: the picture's own
            // transparent regions blend into the back color, and the TransparencyKey then keys that
            // color out of the window entirely. What stays visible is the picture alone - it carries
            // the whole visual, and the window takes the shape of the art. With no picture there is
            // nothing to shape the window by, so it falls back to a plain black box.
            Image? background = LoadBackground();
            _skin = background;
            if (background != null)
            {
                // The picture is painted by OnPaint, not put in BackgroundImage. BackgroundImage goes
                // through GDI+'s DPI-aware DrawImage, which resizes the picture by its own resolution
                // metadata: this art says 72 dpi, the display runs at 144, so the whole skin came up
                // twice the size and its panel stopped lining up with anything. Drawing it unscaled
                // pins it to the canvas one art pixel per screen pixel, at any display setting.
                BackColor = KeyColor;
                TransparencyKey = KeyColor;
            }
            else
            {
                BackColor = Color.Black;
            }

            // The skin is a 900x500 blit on every repaint; without this the window flashes on resize.
            DoubleBuffered = true;

            var logHost = new Panel
            {
                Location = new Point(LogLeft, LogTop),
                Size = new Size(LogRight - LogLeft, LogBottom - LogTop),
                BackColor = DarkRed,
                Padding = new Padding(1),
            };
            logHost.Controls.Add(_log);
            Controls.Add(logHost);

            _statusLabel.Location = new Point(StatusLeft, StatusTop);
            _statusLabel.Size = new Size(StatusRight - StatusLeft, StatusHeight);
            _statusLabel.MouseDown += OnDragStart;
            _statusLabel.MouseMove += OnDragMove;
            _statusLabel.MouseUp += OnDragEnd;
            Controls.Add(_statusLabel);

            // The bar runs from the console's left edge up to the button's left edge; the button takes
            // the rest of the row, its right edge under the console's right edge.
            _progress.Location = new Point(LogLeft, RowTop);
            _progress.Size = new Size(ButtonLeft - LogLeft, RowHeight);
            Controls.Add(_progress);

            StyleButton(_actionButton, ButtonWidth, RowHeight);
            _actionButton.Location = new Point(ButtonLeft, RowTop);
            _actionButton.Click += OnActionClick;
            Controls.Add(_actionButton);

            // Borderless means no system chrome, so the window brings its own: the same red squares the
            // SWGEmu launcher uses, top-right.
            _minimizeButton = MakeChromeButton("button_minimize.png", "-");
            _minimizeButton.Location = new Point(ChromeMinimizeLeft, ChromeTop);
            _minimizeButton.Click += (s, e) => WindowState = FormWindowState.Minimized;
            Controls.Add(_minimizeButton);

            _closeButton = MakeChromeButton("button_close.png", "x");
            _closeButton.Location = new Point(ChromeCloseLeft, ChromeTop);
            _closeButton.Click += (s, e) => Close();
            Controls.Add(_closeButton);

            // Dragging the borderless window by its background, the way the SWGEmu launcher does it.
            MouseDown += OnDragStart;
            MouseMove += OnDragMove;
            MouseUp += OnDragEnd;

            Load += OnLoadChecks;
        }

        // ------------------------------------------------------------------------------ the picture

        /// <summary>
        /// The art goes down first, at exactly the canvas size, and everything else sits on top of it.
        /// DrawImageUnscaled is deliberate: the ordinary DrawImage overloads ask GDI+ to resize the
        /// picture by the resolution written in the file, which is how a 900x500 PNG ended up a
        /// 1350x750 picture on a 150% display. Unscaled means the file's pixels are the window's pixels.
        /// Where the art is transparent the back color shows through instead, and TransparencyKey cuts
        /// that color out of the window, which is what gives the window its shape.
        /// </summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (_skin != null) e.Graphics.DrawImageUnscaled(_skin, 0, 0);
        }

        /// <summary>
        /// The window's art: a file named launcher_background.png (or background.png) next to the exe
        /// wins, so the picture can be changed without rebuilding; otherwise the embedded default.
        /// Loaded through a stream so a file left on disk is not locked open for the life of the window.
        /// </summary>
        private static Image? LoadBackground()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (string name in new[] { "launcher_background.png", "background.png" })
            {
                string path = Path.Combine(dir, name);
                if (!File.Exists(path)) continue;
                try
                {
                    using (FileStream fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        return BackgroundFrom(fs);
                }
                catch (Exception)
                {
                    // A picture that will not load is no reason to refuse to start, and no reason to tell
                    // the player about either: the embedded default is behind it and the window still looks
                    // the way the launcher is meant to look.
                }
            }

            foreach (string res in Assembly.GetExecutingAssembly().GetManifestResourceNames())
            {
                if (!res.EndsWith("launcher_background_default.png", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(res)!)
                        return BackgroundFrom(s);
                }
                catch (Exception)
                {
                    // Same reasoning: a window with no picture is a plain black window, not a failure that
                    // stops anyone playing.
                }
            }
            return null;
        }

        /// <summary>
        /// The window's icon: the same artwork as the exe's icon (the ApplicationIcon in the csproj),
        /// read out of the embedded .ico so the picture ships inside the assembly like the rest of the
        /// skin. A borderless window still shows this in the taskbar and Alt-Tab.
        /// </summary>
        private static Icon? LoadAppIcon()
        {
            foreach (string res in Assembly.GetExecutingAssembly().GetManifestResourceNames())
            {
                if (!res.EndsWith("Renegades.ico", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(res)!)
                        return new Icon(s);
                }
                catch (Exception)
                {
                    // Same reasoning as the background: a window that falls back to the default icon
                    // is not a failure that stops anyone playing.
                }
            }
            return null;
        }

        /// <summary>
        /// The background, ready to be the window's picture: decoded, fitted to the canvas, then had its
        /// alpha thresholded to clean 0/255. The transparency trick (a TransparencyKey over the
        /// back color) only keys out pixels that match the key color exactly; a picture with soft,
        /// half-transparent edges blends into the key color instead of matching it, and those edges
        /// come back as a colored haze over the art - which is what happened to pictures with
        /// feathered fades. Thresholding at half alpha trades the soft fade for a clean see-through
        /// edge; that trade is inherent to a keyed window, which has no way to show per-pixel alpha
        /// over the desktop.
        /// </summary>
        private static Image BackgroundFrom(Stream source) => NormalizeAlpha(FitToCanvas(Decode(source)));

        /// <summary>
        /// The picture fitted to the canvas: the canvas is always 900x500 and never changes, and the
        /// picture is scaled down to it - the window never bends to the picture, the picture bends to the
        /// window. The whole picture is scaled by one factor used on both axes and centered, so nothing
        /// is stretched out of proportion and nothing is cropped: the transparent margins, and the art
        /// that hangs out into them - the logo reaches up past the top edge of the panel - keep their
        /// shape. The margins stay transparent, which is what makes the keyed window take the shape of
        /// the art. The default art is already 900x500, so it lands 1:1 and the layout constants above
        /// measure off it exactly. Scaling happens before the alpha is thresholded, so whatever soft
        /// edges the scaling introduces get cleaned up with the rest of them.
        /// </summary>
        private static Image FitToCanvas(Image source)
        {
            float scale = Math.Min((float)CanvasWidth / source.Width, (float)CanvasHeight / source.Height);
            float offsetX = (CanvasWidth - source.Width * scale) / 2f;
            float offsetY = (CanvasHeight - source.Height * scale) / 2f;

            var b = new Bitmap(CanvasWidth, CanvasHeight, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                // Destination rectangle, not a transform plus DrawImageUnscaled: this overload stretches
                // the picture into exactly these pixels and never consults the picture's resolution
                // metadata. (Decode pins that anyway; keeping the geometry explicit here means the fit
                // is right even if someone later hands it an image from somewhere else.)
                g.DrawImage(source, new RectangleF(offsetX, offsetY, source.Width * scale, source.Height * scale));
            }
            source.Dispose();
            return b;
        }

        private static Image NormalizeAlpha(Image source)
        {
            using (source)
            {
                var b = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(b)) g.DrawImageUnscaled(source, 0, 0);

                BitmapData data = b.LockBits(new Rectangle(0, 0, b.Width, b.Height),
                                             ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
                try
                {
                    byte[] px = new byte[checked(data.Stride * b.Height)];
                    Marshal.Copy(data.Scan0, px, 0, px.Length);
                    for (int i = 3; i < px.Length; i += 4)
                        px[i] = (byte)(px[i] >= 128 ? 255 : 0);
                    Marshal.Copy(px, 0, data.Scan0, px.Length);
                }
                finally
                {
                    b.UnlockBits(data);
                }
                return b;
            }
        }

        /// <summary>
        /// Decodes a picture. GDI+ wants the stream the image was created from to stay alive for the
        /// life of the image (net48 is strict about this), so the in-memory copy is deliberately left
        /// undisposed - three small pictures per window is not a leak worth managing.
        /// </summary>
        /// <summary>
        /// Decodes a picture and pins its resolution to 96 dpi. The resolution written inside a PNG is
        /// the one thing that can silently resize the art: GDI+ overloads that take only x and y work out
        /// the "natural size" from it, so this art - saved at 72 dpi - came out 96/72 = 1.33 times bigger
        /// than its own pixels, with the right and bottom of the panel hanging off the canvas and the logo
        /// twice the size it was drawn at. The picture is skin for a fixed 900x500 canvas, so the file's
        /// dpi number is meaningless here and the pixels are the truth. Pinning it once, at the door,
        /// means every GDI+ call downstream sees one art pixel per canvas pixel; the chrome glyphs,
        /// which go through PictureBox, are protected by the same line.
        /// </summary>
        private static Image Decode(Stream source)
        {
            var copy = new MemoryStream();
            source.CopyTo(copy);
            copy.Position = 0;
            var bmp = new Bitmap(copy);
            bmp.SetResolution(96f, 96f);
            return bmp;
        }

        /// <summary>
        /// A red square button from the embedded glyph, falling back to a drawn one when the glyph is
        /// missing. The decoded image keeps its stream alive for the life of the button (see Decode).
        /// </summary>
        private static PictureBox MakeChromeButton(string assetName, string glyph)
        {
            var box = new PictureBox
            {
                Size = new Size(21, 19),
                BackColor = Red,
                Cursor = Cursors.Hand,
                SizeMode = PictureBoxSizeMode.CenterImage,
            };
            try
            {
                foreach (string res in Assembly.GetExecutingAssembly().GetManifestResourceNames())
                {
                    if (!res.EndsWith(assetName, StringComparison.OrdinalIgnoreCase)) continue;
                    using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(res)!)
                        box.Image = Decode(s);
                    break;
                }
            }
            catch (Exception)
            {
            }
            if (box.Image == null) box.Paint += (s, e) =>
            {
                using (var f = new Font("Marlett", 10f))
                    TextRenderer.DrawText(e.Graphics, glyph, f, box.ClientRectangle, Color.White,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            };
            return box;
        }

        // ------------------------------------------------------------------------------ the buttons

        private void StyleButton(Button b, int width, int height)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = DarkRed;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(45, 0, 0);
            b.BackColor = Color.Black;
            b.ForeColor = Red;
            // Sized in pixels, like everything else on this window: a point-sized face at the art's
            // scale leaves a 50px button looking empty.
            b.Font = new Font("Microsoft Sans Serif", 22f, FontStyle.Bold, GraphicsUnit.Pixel);
            b.Size = new Size(width, height);
            b.TabStop = false;
        }

        /// <summary>
        /// The one button says what pressing it would do: Cancel while a patch is running, Play when this
        /// install is already on the patch the server is offering - or when the patch service could not be
        /// reached and nobody can say it isn't - and there is a client here to launch, N/A when there is
        /// nothing left to fetch and no client here to launch, Update otherwise.
        ///
        /// The label is the answer, so the button stays enabled in every state and its click handler is
        /// where a state with nothing behind it refuses. Disabling it does not work on this skin: a
        /// flat-style disabled button draws no readable label, so "nothing to do" came out as an empty
        /// black square where N/A should have been, which looks like a broken window rather than like a
        /// decision the launcher has already explained in the log.
        /// </summary>
        private void UpdateActionText()
        {
            if (_busy) _actionButton.Text = "Cancel";
            else if (_offer == Offer.Play) _actionButton.Text = "Play";
            else if (_offer == Offer.NotAvailable) _actionButton.Text = "N/A";
            else _actionButton.Text = "Update";

            _actionButton.Enabled = true;
        }

        private async void OnActionClick(object? sender, EventArgs e)
        {
            if (_busy) { if (!_cancelling) Cancel(); return; }
            if (_offer == Offer.Play) { Play(); return; }
            // Nothing this folder can do. The button is disabled in this state, so reaching here means a
            // press raced a state change; either way there is no action to start.
            if (_offer == Offer.NotAvailable) return;
            await RunAsync(false);
        }

        // ------------------------------------------------------------------------------ window drag

        private void OnDragStart(object? sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            _dragging = true;
            _dragLast = e.Location;
        }

        private void OnDragMove(object? sender, MouseEventArgs e)
        {
            if (!_dragging) return;
            Location = new Point(Location.X + e.X - _dragLast.X, Location.Y + e.Y - _dragLast.Y);
        }

        private void OnDragEnd(object? sender, MouseEventArgs e)
        {
            _dragging = false;
        }

        // ---------------------------------------------------------------- the two questions asked first

        private void OnLoadChecks(object? sender, EventArgs e)
        {
            // Nothing is announced at boot. Which feed this build points at, which folder is being
            // patched and which picture the window is wearing are facts about the program, not things
            // the player asked about, and the folder is the one the launcher's own .exe sits in, so
            // there is no ambiguity for a banner to resolve. The console starts at what this install
            // actually is and what the server has for it.
            if (!InstallGuard.TryTakeInstanceLock(_gameRoot))
            {
                LogError("another launcher is already patching this folder. Close it and open this one again - "
                    + "two of them would fight over the same half-finished files.");
                SetStatus("another launcher is running");
                return;
            }
            if (InstallGuard.LastError != null) LogWarn(InstallGuard.LastError);

            if (!InstallGuard.IsWritable(_gameRoot, out string? why))
            {
                LogError(why ?? "this folder cannot be written to.");
                SetStatus("this folder is not writable");
                return;
            }

            if (!File.Exists(Path.Combine(_gameRoot, GameExeName)))
            {
                LogWarn(GameExeName + " can not be located inside this directory. The Renegades Launcher is "
                    + "designed to work inside of the root directory for " + GameExeName + " and will not be able "
                    + "to launch the game. You must install a SWGEmu-patched legal copy of Star Wars Galaxies "
                    + "prior to being able to utilize this launcher.");
            }

            ShowLocalState();
            _canPatch = true;
            // The status row stays blank until there is something in it. "ready" said nothing the
            // console did not already say, and a strip that only ever carries real news - what is
            // downloading now, what stopped - is worth more than a permanent greeting.
            UpdateActionText();

            // One button can only offer one thing, so the launcher has to know which thing this install
            // needs before the player looks at it. That is a feed question, so it is asked on its own as
            // soon as the window is up: the answer becomes "Play" or "Update", and it also puts the
            // server's patch number in the log without the player clicking anything. A feed that cannot
            // be reached says so once, in red, and still offers Play - the install here may well already
            // be current, and whether it is playable is the player's call, not something a dead bucket
            // gets to decide.
            CheckWhetherCurrent();

            // The other question asked at boot: is this launcher itself the newest one? Asked of the
            // updater rather than of GitHub, so the rules about what "newer" means live in one program
            // (see the self-update guide §13 step 5). It goes off on its own rather than after the feed
            // answer because it is a separate question with a separate answer, and a player kept waiting
            // behind a slow feed before being offered a launcher update is a player who assumes the
            // launcher is fine.
            CheckForLauncherUpdate();
        }

        private async void CheckWhetherCurrent()
        {
            try
            {
                using (var transport = new HttpTransport())
                using (RSA key = Feed.PublicKey())
                {
                    FeedResult feed = await ManifestFeed.FetchAsync(transport, Feed.ManifestUrl, key,
                                                                   ContentFilter.CreateDefault(), CancellationToken.None);
                    if (!feed.IsUsable || feed.Manifest == null)
                    {
                        ReportFeedFailure(feed);
                        return;
                    }
                    GameManifest m = feed.Manifest;
                    LocalState st = LocalState.Load(PatchApplier.StatePath(_gameRoot));
                    PatchPlan plan = PatchApplier.Plan(m, _gameRoot, false);
                    InstallGap gap = PatchApplier.Assess(m, plan, st, _gameRoot);

                    Log("server is on patch " + m.Build + "; this install is on "
                        + (st.AppliedBuild < 0 ? "no recorded patch" : "patch " + st.AppliedBuild)
                        + (gap.Nothing ? " - up to date"
                           : gap.FetchOrRemove ? ""
                           : " - the files here match; what is missing is " + MissingWords(gap)), null);

                    if (gap.Nothing)
                    {
                        // Nothing left to fetch means the game itself is the offer, or N/A when this folder
                        // has no client to launch.
                        OfferWhatIsHere();
                        if (_offer == Offer.Play) SetStatus("up to date at patch " + m.Build);
                        return;
                    }

                    if (gap.OnlyCfgWork)
                    {
                        // For the initial patch this is the whole of the delivery: two cfg files, no bytes to
                        // fetch and nothing to remove. Nobody has to weigh a cost of zero, and leaving it
                        // waiting behind the Update button is what let an install with no swgemu_login.cfg in
                        // it be logged as "up to date" and offered Play. So it is written now, before the
                        // player looks at the button.
                        SetBusy(true, "writing the patch files");
                        _cts = new CancellationTokenSource();
                        try { await WritePatchFilesAsync(m, plan, transport, _cts.Token); }
                        finally
                        {
                            _cts?.Dispose();
                            _cts = null;
                            SetBusy(false, null);
                        }
                        return;
                    }

                    // Behind on files: there is still patching to weigh, so Update stays the offer.
                    _offer = Offer.Update;
                    UpdateActionText();
                }
            }
            catch (Exception ex)
            {
                // Not the feed refusing: this is the launcher failing on itself (no embedded signing key,
                // a URL it cannot build), which is a broken build rather than an outage. Quoting it is the
                // only way it gets reported, and the button stays on Update because patching from this
                // launcher cannot work until it is fixed.
                LogWarn("this launcher could not ask the feed anything (" + ex.Message + ").");
            }
        }

        /// <summary>
        /// What the console says when the feed did not answer with something usable, and what the button
        /// offers afterwards. Both feed questions - the one at boot and the one behind Update - go through
        /// here so the window words the same failure the same way.
        ///
        /// A bucket that is down, or that has nothing published in it yet, is not this install's problem,
        /// and there is nothing in a status code the player can act on: that case gets one red sentence
        /// and keeps Play available, because the files already here may well be current and whether to
        /// launch them is the player's call. A manifest that came back and was REFUSED - a signature that
        /// does not verify, a path that is not ours, a schema this launcher cannot read - is quoted as
        /// written, because that is the sentence support needs, and the install stays on Update instead
        /// of being waved through.
        /// </summary>
        private void ReportFeedFailure(FeedResult feed)
        {
            if (feed.ServiceUnavailable)
            {
                LogError(ServiceDownMessage);
                OfferWhatIsHere();
            }
            else
            {
                LogWarn("the patch feed did not answer with anything this launcher will use:");
                foreach (string err in feed.Errors) LogError(err);
            }
        }

        /// <summary>True when this folder holds the client the launcher would launch.</summary>
        private bool ClientHere() => File.Exists(Path.Combine(_gameRoot, GameExeName));

        /// <summary>
        /// Once there is nothing left to fetch, the offer is the game itself: Play when this folder has a
        /// client to launch, N/A when it does not. Update is not the answer here - with the install current,
        /// or with the patch service unreachable and no way to say otherwise, pressing it would only ask the
        /// same question again - and Play is not the answer either when there is no client to launch.
        /// </summary>
        private void OfferWhatIsHere()
        {
            _offer = ClientHere() ? Offer.Play : Offer.NotAvailable;
            UpdateActionText();
        }

        /// <summary>How the log names what is outstanding when no files are in question.</summary>
        private static string MissingWords(InstallGap gap)
        {
            string cfgs = PatchApplier.LoginCfgName + " and " + PatchApplier.LiveCfgName;
            if (gap.CfgFiles && gap.RecordPatch) return cfgs + " and the recorded patch number";
            if (gap.CfgFiles) return cfgs;
            return "the recorded patch number";
        }

        /// <summary>
        /// The half of an apply that costs the player nothing to agree to: no bytes fetched, nothing deleted
        /// - only the two cfg files the manifest calls for, plus the patch number that records they were
        /// written. Shared by the launch-time check and by Update when the plan came back empty, so both
        /// paths finish with the install genuinely on this patch instead of merely described as current.
        ///
        /// The apply engine is the same one a real patch runs through, which is the point: the cfg rules
        /// (merge inside [SharedFile] only, back up the file being edited, refuse what it cannot explain,
        /// write the number last) exist once, not once per entry point.
        /// </summary>
        private async Task WritePatchFilesAsync(GameManifest m, PatchPlan plan, ITransport transport, CancellationToken ct)
        {
            ApplyReport r = await PatchApplier.ApplyAsync(m, plan, _gameRoot, transport, new UiSink(this), ct);

            foreach (string note in r.Notes) LogWarn(note);
            foreach (string err in r.Errors) LogError(err);

            if (r.Failed > 0 || r.Errors.Count > 0)
            {
                // Something refused to be written - a live cfg with two [SharedFile] sections in it, say.
                // The install is not ready, so the button keeps offering the retry rather than a client
                // that would come up misconfigured.
                _offer = Offer.Update;
                UpdateActionText();
                SetStatus("the patch files were not written - read the log");
                return;
            }

            if (r.CfgFiles.Count > 0)
                Log("wrote " + string.Join(" + ", r.CfgFiles) + "; this install is on patch " + m.Build, null);

            ShowLocalState();
            OfferWhatIsHere();
            if (_offer == Offer.Play) SetStatus("up to date at patch " + m.Build);
            if (_offer == Offer.NotAvailable) LogWarn("there is no " + GameExeName + " in " + _gameRoot
                + " to launch, so the button says N/A.");
        }

        private void ShowLocalState()
        {
            LocalState st = LocalState.Load(PatchApplier.StatePath(_gameRoot));
            string installed = st.Files.Count == 1 ? "1 file" : st.Files.Count + " files";
            Log("this install:   " + (st.AppliedBuild < 0 ? "no patch recorded yet" : "patch " + st.AppliedBuild)
                + "   ·   " + installed + " installed by this launcher"
                + "   ·   launcher " + _selfVersion.Describe(), null);
        }

        // -------------------------------------------------------------------- the launcher's own update

        /// <summary>
        /// The updater's answer, kept as what it is: an exit code plus the sentences it printed. Nothing here
        /// decides anything by reading a sentence — the code decides, and the text is only ever shown.
        /// </summary>
        private sealed class UpdaterAnswer
        {
            // Starts as "there was no answer", not 0. The updater's 0 means "nothing to do", so an answer
            // that was never filled in would read as an all-clear - the one mistake this corner of the window
            // could make quietly.
            public int Code { get; set; } = UpdaterExit.NoAnswer;
            public List<string> Lines { get; } = new List<string>();
        }

        /// <summary>
        /// The outer guard on the ask. The updater's own web timeout is shorter than this, so arriving here
        /// means the process itself wedged — and a launcher that never finishes asking is a launcher that
        /// never offers to play.
        /// </summary>
        private const int UpdaterAskTimeoutMs = 60_000;

        /// <summary>
        /// Ask whether a newer launcher has been published, and offer to hand off if it has.
        ///
        /// The launcher does not ask GitHub itself and does not know how to install a release. It runs the
        /// updater's <c>--check-remote</c> and branches on the exit code, because the updater owns the check,
        /// the download and the install: a launcher carrying its own second copy of the version rules is a
        /// launcher that will one day offer something the updater then refuses.
        ///
        /// Silence is the default, as it is everywhere else on this window. Up to date, nothing published yet,
        /// or no updater in this folder at all, and the log stays as it was.
        /// </summary>
        private async void CheckForLauncherUpdate()
        {
            if (_launcherUpdateAsked) return;
            _launcherUpdateAsked = true;

            string updater = Path.Combine(_gameRoot, PackageLayout.UpdaterExe);
            if (!File.Exists(updater))
            {
                // Quiet on purpose. Until the updater reaches existing installs through the patch feed, not
                // having one is the ordinary state of a player's folder rather than a fault in it, and a
                // warning at every launch would train players to skim past warnings.
                return;
            }

            try
            {
                UpdaterAnswer answer = await AskUpdaterAsync(updater);

                if (answer.Code == UpdaterExit.UpdateAvailable)
                {
                    OfferLauncherUpdate(updater, answer);
                    return;
                }

                if (answer.Code != 0)
                {
                    // 1 it could not tell, 2 an updater too old to understand the question, -1 we had to stop
                    // it, anything else it died on its own. Its own sentences are the useful part of this, so
                    // they are quoted rather than summarised away.
                    LogWarn("could not check for a newer launcher. Nothing was changed, and this launcher goes "
                            + "on answering for the game as usual.");
                    foreach (string line in answer.Lines) LogWarn("  updater: " + line);
                }
            }
            catch (Exception ex)
            {
                // async void, so anything that escapes here is an unhandled exception and a dead launcher.
                // A self-update question that cannot be asked is never worth that.
                LogWarn("this launcher could not ask whether a newer one exists (" + ex.Message + ").");
            }
        }

        /// <summary>
        /// Run the updater hidden and collect what it said. The two pipes are read to the end rather than the
        /// process being waited on, because a process that has closed both pipes has exited, and reading them
        /// at the same time is what stops a chatty stderr from deadlocking the wait.
        /// </summary>
        private async Task<UpdaterAnswer> AskUpdaterAsync(string updater)
        {
            var answer = new UpdaterAnswer();

            var psi = new ProcessStartInfo(updater, "--check-remote" + InstallArg())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            Process? p = Process.Start(psi);
            if (p is null)
            {
                answer.Code = UpdaterExit.NoAnswer;
                return answer;
            }

            using (p)
            {
                Task<string> outp = p.StandardOutput.ReadToEndAsync();
                Task<string> errs = p.StandardError.ReadToEndAsync();
                Task both = Task.WhenAll(outp, errs);

                if (await Task.WhenAny(both, Task.Delay(UpdaterAskTimeoutMs)) != both)
                {
                    try { p.Kill(); } catch (Exception) { }
                    answer.Code = UpdaterExit.NoAnswer;
                    answer.Lines.Add("it did not answer within " + (UpdaterAskTimeoutMs / 1000) + " seconds and was stopped.");
                }
                else
                {
                    try { await both; } catch (Exception) { }
                    // Both pipes reached their end, which means the updater is finished or within a moment of
                    // it. The short wait covers the process that closes its handles and then keeps going; if it
                    // does, the answer is "we could not ask", not a launcher stuck on a dead question.
                    if (!p.WaitForExit(5000))
                    {
                        try { p.Kill(); } catch (Exception) { }
                        answer.Code = UpdaterExit.NoAnswer;
                        answer.Lines.Add("it stopped talking without finishing, and was stopped.");
                    }
                    else answer.Code = p.ExitCode;
                }

                answer.Lines.AddRange(LinesOf(outp));
                answer.Lines.AddRange(LinesOf(errs));
            }

            return answer;
        }

        private static IEnumerable<string> LinesOf(Task<string> t)
        {
            if (t.Status != TaskStatus.RanToCompletion || t.Result is null) yield break;
            foreach (string line in t.Result.Split('\n'))
            {
                string trimmed = line.TrimEnd('\r');
                if (trimmed.Length > 0) yield return trimmed;
            }
        }

        private void OfferLauncherUpdate(string updater, UpdaterAnswer answer)
        {
            if (_busy)
            {
                // A patch is being applied in this folder right now. The updater would wait for the install
                // lock, never get it, and leave the player reading about a folder in use for no reason, so the
                // offer waits too.
                LogWarn("a newer launcher has been published, but this folder is patching right now, so the "
                        + "offer is left for the next start.");
                return;
            }

            // The updater's own lines carry the two versions, which is what makes the decision informed:
            // "installed: 1.0.0" beside "newest release: 1.0.1 (tag v1.0.1)" says more than any sentence this
            // window could write about a check it did not perform.
            foreach (string line in answer.Lines) Log(line, null);

            DialogResult choice = MessageBox.Show(this,
                "A newer launcher has been published.\n\n"
                + "Yes closes this window and lets " + PackageLayout.UpdaterExe + " replace the launcher's own "
                + "files, then starts the new launcher for you. Your game files, your profiles and your settings "
                + "are not part of that, and the game is not started.\n\n"
                + "No changes nothing, and you can play on the launcher you already have.",
                "Renegades", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);

            if (choice != DialogResult.Yes)
            {
                Log("staying on launcher " + _selfVersion.Describe() + ". Nothing was downloaded or changed.", null);
                return;
            }

            HandOff(updater);
        }

        /// <summary>
        /// Start the updater in front of the player and get out of the way.
        ///
        /// Closing rather than waiting is the whole point of the handoff: the files being replaced are the ones
        /// this process has loaded, and this window holding them open is the one thing standing between the
        /// updater and a clean swap. The updater waits a few seconds for the install lock exactly so that a
        /// launcher closing here does not look like a competing program.
        /// </summary>
        private void HandOff(string updater)
        {
            SetStatus("handing off to " + PackageLayout.UpdaterExe);
            Log("starting " + PackageLayout.UpdaterExe + " to fetch and install the new launcher. This window "
                + "closes now; the updater's own console window shows the download and the swap.", null);

            try
            {
                var psi = new ProcessStartInfo(updater, "--update" + InstallArg())
                {
                    UseShellExecute = false,
                    // Left visible deliberately: the updater prints the plan, the progress and the verification,
                    // and a hidden updater is a window that disappeared with nothing said about why.
                    CreateNoWindow = false,
                };
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                LogError("could not start " + PackageLayout.UpdaterExe + ": " + ex.Message);
                SetStatus("the updater did not start");
                return;
            }

            // Started first, then closed: the updater begins waiting for the install lock the moment it is
            // launched, so the gap this window spends holding it is a few seconds of its patience rather than
            // a few seconds of the player watching nothing happen.
            _handingOff = true;
            Close();

            if (Visible)
            {
                // Something refused to close this window, and the updater is already counting down its short
                // patience for the lock. Saying so here is the difference between a player who closes the window
                // themselves and one who reads "another program is patching this folder" with no idea why.
                _handingOff = false;
                LogError(PackageLayout.UpdaterExe + " is running, but this window did not close, so it cannot "
                        + "take over the folder. Close this window by hand and the updater will finish the job.");
                SetStatus("this window has to close for the update to run");
            }
        }

        /// <summary>The folder this launcher sits in, as the updater wants it.</summary>
        private string InstallArg() => " --install \"" + _gameRoot + "\"";

        // ------------------------------------------------------------------------------ update / verify

        private async Task RunAsync(bool verifyAll)
        {
            if (!_canPatch) { LogError("this folder failed the checks at the top of the log; nothing can be patched until it doesn't."); return; }
            if (_busy) return;

            SetBusy(true, verifyAll ? "verifying" : "patching");
            _cts = new CancellationTokenSource();
            CancellationToken ct = _cts.Token;

            try
            {
                string? playing = InstallGuard.RunningGameProcess();
                if (playing != null)
                {
                    LogError("Unable to run patcher because " + GameExeName + " is currently in use. "
                        + "Close the game and then try again.");
                    SetStatus("the game is running");
                    return;
                }

                using (var transport = new HttpTransport())
                using (RSA key = Feed.PublicKey())
                {
                    Log("checking the patch feed ...", null);
                    FeedResult feed = await ManifestFeed.FetchAsync(transport, Feed.ManifestUrl, key,
                                                                   ContentFilter.CreateDefault(), ct);
                    foreach (string w in feed.Warnings) LogWarn(w);

                    if (!feed.IsUsable || feed.Manifest == null)
                    {
                        // Same wording as at boot: a bucket that is down is a red sentence and a Play
                        // button, not a wall of status codes. A refused manifest still prints its reason.
                        ReportFeedFailure(feed);
                        LogError("Nothing was changed on this install.");
                        SetStatus(feed.ServiceUnavailable ? "patching service unavailable"
                                                         : "the patch feed was not accepted");
                        return;
                    }

                    GameManifest m = feed.Manifest;
                    LocalState st = LocalState.Load(PatchApplier.StatePath(_gameRoot));
                    Log("server is on patch " + m.Build + "; this install is on "
                        + (st.AppliedBuild < 0 ? "no recorded patch" : "patch " + st.AppliedBuild), null);
                    if (m.Files.Count == 0)
                        LogWarn("this patch ships no files at all - it only carries the server address and the cfg.");

                    PatchPlan plan = PatchApplier.Plan(m, _gameRoot, verifyAll);
                    InstallGap gap = PatchApplier.Assess(m, plan, st, _gameRoot);

                    if (plan.Blocked.Count > 0)
                    {
                        // One line per file, sentence intact: the loop and the sentence after it were
                        // split across calls, which broke "Refusing this manifest." in half.
                        foreach (string p in plan.Blocked)
                            LogError("'" + p + "' is in the patch list but belongs to the game or to you. "
                                + "Refusing this manifest.");
                        LogError("Nothing was changed.");
                        SetStatus("the patch feed named a file that is not ours");
                        return;
                    }

                    if (gap.Nothing)
                    {
                        Log("nothing to do: every file here already matches the manifest"
                            + (verifyAll ? " (re-hashed, not trusted from the cache)" : " (from the recorded hashes)"), null);
                        ShowLocalState();
                        SetStatus("up to date at patch " + m.Build);
                        // Nothing left to fetch, so the button's next offer is the game itself.
                        OfferWhatIsHere();
                        if (_offer == Offer.NotAvailable) LogWarn("there is no " + GameExeName + " in " + _gameRoot
                            + " to launch, so the button says N/A.");
                        return;
                    }

                    if (gap.OnlyCfgWork)
                    {
                        // No files to fetch and none to remove, so the "N file(s), X bytes - go?" dialog has
                        // no numbers to offer. What is still owed is the two cfg files and the patch number,
                        // which is the whole content of a file-less patch: run it, say what it wrote.
                        await WritePatchFilesAsync(m, plan, transport, ct);
                        return;
                    }

                    string what = plan.Downloads.Count + " file(s), " + PatchApplier.SizeText(plan.TotalBytes);
                    string removal = plan.DeleteCandidates.Count > 0
                        ? " and remove " + plan.DeleteCandidates.Count + " file(s) this launcher installed earlier"
                        : "";
                    if (verifyAll) what = "re-check every file, then fetch " + what;

                    if (MessageBox.Show(this,
                            "This install needs " + what + removal + ".\n\nContinue?",
                            "Renegades", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    {
                        Log("you said no. Nothing was downloaded and nothing was deleted.", null);
                        SetStatus("cancelled");
                        return;
                    }

                    _planBytes = plan.TotalBytes;
                    _doneBytes = 0;
                    // Per-mille, not bytes: a patch is over 300 MB today and a fresh install is over 3 GB,
                    // which does not fit an int-valued byte scale. The text next to the bar says the real
                    // numbers; the bar only has to be honest about the fraction.
                    _progress.Maximum = 1000;
                    _progress.Value = 0;

                    ApplyReport r = await PatchApplier.ApplyAsync(m, plan, _gameRoot, transport, new UiSink(this), ct);

                    foreach (string note in r.Notes) LogWarn(note);
                    foreach (string err in r.Errors) LogError(err);

                    if (r.Failed > 0)
                    {
                        // Files are missing, so the install is not playable yet and the button keeps
                        // offering the retry rather than a game that would crash on a bad file.
                        _offer = Offer.Update;
                        SetStatus(r.Failed + " file(s) could not be fetched");
                    }
                    else if (r.Errors.Count > 0)
                    {
                        _offer = Offer.Update;
                        SetStatus("finished with problems - read the log");
                    }
                    else
                    {
                        // The cfg files are named on their own line of the sentence: a run that fetched
                        // nothing but wrote the server address is not "0 files, 0 B", and a player reading
                        // that would conclude the launcher did nothing - which is how an install with no
                        // swgemu_login.cfg ever got called current.
                        string cfgs = r.CfgFiles.Count > 0
                            ? ", and wrote " + string.Join(" + ", r.CfgFiles)
                            : "";
                        Log("patch " + m.Build + " is installed: " + r.Downloaded + " fetched, "
                            + r.UpToDate + " already current, " + r.Deleted + " removed, "
                            + PatchApplier.SizeText(r.Bytes) + " transferred" + cfgs + ".", null);
                        SetStatus("up to date at patch " + m.Build);
                        OfferWhatIsHere();
                        if (_offer == Offer.NotAvailable) LogWarn(GameExeName + " is not in " + _gameRoot
                            + " even though the patch installed, so there is nothing to launch and the button says N/A.");
                    }

                    ShowLocalState();
                }
            }
            catch (OperationCanceledException)
            {
                Log("cancelled. Whatever already downloaded is installed and remembered; this install is still on "
                    + "the patch number shown above.", null);
                SetStatus("cancelled");
            }
            catch (Exception ex)
            {
                LogError("something unexpected: " + ex.Message);
                LogError("Nothing further was changed. The log above says how far it got.");
                SetStatus("stopped");
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                _cancelling = false;
                SetBusy(false, null);
            }
        }

        private void Cancel()
        {
            Log("cancelling after the current file ...", null);
            // The apply loop only notices the cancellation between files, so the button would otherwise
            // sit there inviting the same press over and over. It stays readable - SetBusy(false, ..) at
            // the end of the run hands it back to whatever this install needs next.
            _cancelling = true;
            _cts?.Cancel();
        }

        // --------------------------------------------------------------------------------------- play

        private void Play()
        {
            string exe = Path.Combine(_gameRoot, GameExeName);
            if (!File.Exists(exe))
            {
                LogError("no " + GameExeName + " in " + _gameRoot + ". Nothing was launched.");
                return;
            }

            string? playing = InstallGuard.RunningGameProcess();
            if (playing != null) { LogWarn(playing + " is already running."); return; }

            try
            {
                Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = _gameRoot, UseShellExecute = true });
                Log("launched " + GameExeName, null);
            }
            catch (Exception ex)
            {
                LogError("could not start " + GameExeName + ": " + ex.Message);
            }
        }

        // -------------------------------------------------------------------------------------- output

        public void Log(string message, Color? color)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action<string, Color?>(Log), message, color); return; }

            // Kept as one marker plus colour pair so a multi-line warning colours every line of itself, not
            // just the first - the same rule the patcher tool's log follows. The colours are the SWGEmu
            // launcher's console colours: grey for the run of it, dark orange for warnings, red for errors.
            _log.SelectionStart = _log.TextLength;
            _log.SelectionLength = 0;
            _log.SelectionColor = color ?? Color.Gray;
            _log.AppendText(message + "\r\n");
            _log.SelectionColor = _log.ForeColor;
            _log.ScrollToCaret();
        }

        private void LogError(string m) => Log(m, Color.Red);
        private void LogWarn(string m) => Log(m, Color.DarkOrange);

        public void SetStatus(string text)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action<string>(SetStatus), text); return; }
            _statusLabel.Text = text;
        }

        private void SetBusy(bool busy, string? doing)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action<bool, string?>(SetBusy), busy, doing); return; }

            // One button carries all three states, so going busy only changes what it says and whether
            // it can be clicked. Nothing moves: the row it sits in is fixed pixel geometry.
            // Whoever started the run decides afterwards whether the install is current enough to offer
            // Play; SetBusy only re-labels.
            _busy = busy;
            UpdateActionText();
            if (doing != null) SetStatus(doing + " ...");
        }

        public void ReportBytes(string path, long delta)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action<string, long>(ReportBytes), path, delta); return; }

            _doneBytes += delta;
            _progress.Value = _planBytes <= 0 ? 0
                : (int)Math.Max(0, Math.Min(_progress.Maximum, _doneBytes * _progress.Maximum / _planBytes));
            SetStatus(Path.GetFileName(path) + "   " + PatchApplier.SizeText(_doneBytes) + " of "
                      + PatchApplier.SizeText(_planBytes));
        }

        public void FileStarted(string path, long size)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action<string, long>(FileStarted), path, size); return; }
            SetStatus(path + "  (" + PatchApplier.SizeText(size) + ")");
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // A patch that has not finished is not a reason to trap the player here: the engine keeps the
            // half-fetched bytes in .part files and does not move the patch number, so closing and coming
            // back is a resume, not a repair job. A modal dialog pumps messages while it is open, so a patch can
            // start under the handoff prompt; the handoff's own Yes already answered "close this window", and a
            // second question here would be answered without being read, stranding an update against a folder
            // this process still has locked.
            if (_busy && !_handingOff && MessageBox.Show(this,
                    "A patch is still downloading. Closing now keeps what has already arrived and this install "
                    + "stays on its current patch; opening the launcher again picks up where it stopped.\n\nClose anyway?",
                    "Renegades", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _cts?.Cancel();
            base.OnFormClosing(e);
        }

        // The art is no longer in BackgroundImage, which is what Form.Dispose used to release it, so
        // the field has to be released here instead.
        protected override void Dispose(bool disposing)
        {
            if (disposing) _skin?.Dispose();
            base.Dispose(disposing);
        }

        /// <summary>The engine's progress, pointed at this window. The sink is called on the download threads.</summary>
        private sealed class UiSink : IApplySink
        {
            private readonly LauncherForm _form;
            public UiSink(LauncherForm form) { _form = form; }
            public void Status(string message) => _form.Log(message, null);
            public void FileStarted(string path, long size) => _form.FileStarted(path, size);
            public void Bytes(string path, long delta) => _form.ReportBytes(path, delta);
        }
    }
}
