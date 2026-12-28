// The PX86 installer. release.ps1 compiles it with the C# compiler of Windows (C# 5), for the .NET
// Framework that every Windows 10 and 11 has: it needs nothing else, and has no software by others.
//
// The same source makes two programs. Setup has the release's ZIP file in it and installs; Uninstall
// has none and removes. PX86 is installed for the current user, without administrator rights: it saves
// beside PX86.exe and must be able to write there.
//
//   setup.exe [/silent] [/dir=folder] [/consoles=ps1,ps2,...] [/desktop=0]
//   Uninstall.exe [/silent]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("PX86 Setup")]
[assembly: AssemblyProduct("PX86 Emulator")]
[assembly: AssemblyCompany("PX86")]

namespace PX86.Setup
{
    public sealed class ConsoleChoice
    {
        public readonly string Id, Name, File, Icon;
        public ConsoleChoice(string id, string name, string file) { Id = id; Name = name; File = "PX86." + file + "Emulator.dll"; Icon = id + ".png"; }

        public static readonly ConsoleChoice[] All =
        {
            new ConsoleChoice("ps1", "PlayStation", "PS1"), new ConsoleChoice("ps2", "PlayStation 2", "PS2"),
            new ConsoleChoice("xbox", "Xbox", "XBOX"), new ConsoleChoice("nes", "Nintendo (NES)", "NES"),
            new ConsoleChoice("snes", "Super Nintendo", "SNES"), new ConsoleChoice("n64", "Nintendo 64", "N64"),
            new ConsoleChoice("gc", "GameCube", "GC"), new ConsoleChoice("gb", "Game Boy", "GB"),
            new ConsoleChoice("gbc", "Game Boy Color", "GBC"), new ConsoleChoice("gba", "Game Boy Advance", "GBA"),
            new ConsoleChoice("nds", "Nintendo DS", "NDS"), new ConsoleChoice("genesis", "Genesis", "SEGAGenesis"),
            new ConsoleChoice("saturn", "Saturn", "SEGASaturn"), new ConsoleChoice("dreamcast", "Dreamcast", "SEGADreamcast")
        };
    }

    // An installation: its folder, its entry in the Windows list of apps, and its shortcuts.
    public static class Installation
    {
        private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PX86";
        private const string Root = "PX86/"; // the top folder of the ZIP file
        private static readonly string[] TopFiles = { "PX86.exe", "README.txt", "ChangeLog.txt", "LICENSE.txt", OldChangeLog };
        private const string OldChangeLog = "PatchNotes.txt"; // its name in 1.0.1a

        public static string Version { get { return Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion; } }
        public static Stream Payload { get { return Assembly.GetExecutingAssembly().GetManifestResourceStream("PX86.zip"); } }

        private static string Read(string name)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(UninstallKey))
                return key == null ? null : key.GetValue(name) as string;
        }

        public static bool IsAt(string folder)
        {
            return File.Exists(Path.Combine(folder, "PX86.exe")) && File.Exists(Path.Combine(folder, "app", "PX86.dll"));
        }

        // What PX86 takes on the drive, in bytes
        public static long Size()
        {
            using (var zip = new ZipArchive(Payload, ZipArchiveMode.Read)) return zip.Entries.Sum(entry => entry.Length);
        }

        public static string DefaultFolder()
        {
            string last = Read("InstallLocation");
            return !string.IsNullOrEmpty(last) && IsAt(last) ? last : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PX86");
        }

        // All for a new installation. Otherwise those it has, and those its version did not know yet.
        public static bool Chosen(string folder, ConsoleChoice console)
        {
            if (!IsAt(folder) || File.Exists(Path.Combine(folder, "app", console.File))) return true;
            string known = Read("KnownConsoles");
            return known != null && !known.Split(',').Contains(console.Id);
        }

        // The folder that is used for the one entered. PX86 gets one of its own in a folder with other things.
        public static string Resolve(string folder)
        {
            folder = Path.GetFullPath(folder.Trim().Trim('"'));
            if (Directory.Exists(folder) && !IsAt(folder) && Directory.EnumerateFileSystemEntries(folder).Any(
                entry => Path.GetFileName(entry) != "Devices")) folder = Path.Combine(folder, "PX86");
            return folder;
        }

        // Started from this folder, and still running.
        public static bool IsRunning(string folder)
        {
            string file = Path.Combine(folder, "PX86.exe");
            foreach (Process process in Process.GetProcessesByName("PX86"))
                using (process)
                    try { if (string.Equals(process.MainModule.FileName, file, StringComparison.OrdinalIgnoreCase)) return true; }
                    catch (Exception e) { if (!(e is System.ComponentModel.Win32Exception || e is InvalidOperationException)) throw; }
            return false;
        }

        public static void Install(string folder, ICollection<string> consoles, bool desktop, Action<int, string> progress)
        {
            if (IsRunning(folder)) throw new IOException("PX86 is running. Close it and try again.");
            Directory.CreateDirectory(folder);
            string app = Path.Combine(folder, "app"), fresh = app + ".new", old = app + ".old";
            Remove(fresh);
            // A setup that was cut off between the two moves below
            if (Directory.Exists(old) && !Directory.Exists(app)) Directory.Move(old, app);
            Remove(old);

            // The program files are complete in a folder beside the present ones before those go.
            // The consoles that were not chosen wait in "removed": PX86's System Settings can install them.
            var aside = new HashSet<string>(ConsoleChoice.All.Where(c => !consoles.Contains(c.Id)).Select(c => "app/" + c.File), StringComparer.OrdinalIgnoreCase);
            var last = new List<KeyValuePair<string, string>>(); // new file, its place
            try
            {
                using (var zip = new ZipArchive(Payload, ZipArchiveMode.Read))
                {
                    long total = Math.Max(1, zip.Entries.Sum(entry => entry.Length)), done = 0;
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        if (!entry.FullName.StartsWith(Root, StringComparison.Ordinal)) throw new InvalidDataException("The setup file is damaged.");
                        string name = entry.FullName.Substring(Root.Length);
                        if (name.Length != 0 && !name.EndsWith("/"))
                        {
                            bool program = name.StartsWith("app/", StringComparison.Ordinal);
                            string target = Path.Combine(program ? fresh : folder, (!program ? name : (aside.Contains(name) ? "removed/" : "") + name.Substring(4)).Replace('/', '\\'));
                            Directory.CreateDirectory(Path.GetDirectoryName(target));
                            if (!program) { last.Add(new KeyValuePair<string, string>(target + ".new", target)); target += ".new"; }
                            entry.ExtractToFile(target, true);
                        }
                        done += entry.Length;
                        ConsoleChoice console = ConsoleChoice.All.FirstOrDefault(c => name.Equals("app/" + c.File, StringComparison.OrdinalIgnoreCase));
                        progress((int)(done * 100 / total), console != null ? aside.Contains(name) ? null : console.Name
                            : name.StartsWith("app/dotnet/", StringComparison.Ordinal) ? ".NET" : name.StartsWith("Devices/Consoles/Xbox/", StringComparison.Ordinal) ? "Xbox BIOS" : name.StartsWith("Devices/", StringComparison.Ordinal) ? "PlayStation 2 BIOS" : "PX86");
                    }
                }
                using (Stream from = Assembly.GetExecutingAssembly().GetManifestResourceStream("Uninstall.exe"))
                using (Stream to = File.Create(Path.Combine(fresh, "Uninstall.exe")))
                    from.CopyTo(to);

                bool replaced = Directory.Exists(app);
                if (replaced) Directory.Move(app, old);
                try { Directory.Move(fresh, app); }
                catch { if (replaced) Directory.Move(old, app); throw; }
            }
            catch
            {
                foreach (var file in last) TryDelete(file.Key);
                TryRemove(fresh);
                throw;
            }
            foreach (var file in last)
            {
                File.Copy(file.Key, file.Value, true);
                TryDelete(file.Key);
            }
            TryDelete(Path.Combine(folder, OldChangeLog));
            // Shaders that are compiled already
            string cache = Path.Combine(old, "vk_shader_cache");
            if (Directory.Exists(cache)) Directory.Move(cache, Path.Combine(app, "vk_shader_cache"));
            TryRemove(old);

            Shortcut(StartMenu, folder);
            if (desktop) Shortcut(Desktop, folder);
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                string uninstall = "\"" + Path.Combine(app, "Uninstall.exe") + "\"";
                key.SetValue("DisplayName", "PX86");
                key.SetValue("DisplayVersion", Version);
                key.SetValue("Publisher", "FatalityDevelopment");
                key.SetValue("URLInfoAbout", "https://px86.net/");
                key.SetValue("DisplayIcon", Path.Combine(folder, "PX86.exe"));
                key.SetValue("InstallLocation", folder);
                key.SetValue("UninstallString", uninstall);
                key.SetValue("QuietUninstallString", uninstall + " /silent");
                key.SetValue("KnownConsoles", string.Join(",", ConsoleChoice.All.Select(c => c.Id)));
                key.SetValue("EstimatedSize", (int)(new DirectoryInfo(app).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) >> 10));
                key.SetValue("NoModify", 1);
                key.SetValue("NoRepair", 1);
            }
        }

        // The user's files stay: Devices, screenshots and recordings.
        public static void Uninstall(string folder)
        {
            if (!IsAt(folder)) throw new IOException("PX86 was not found in " + folder + ".");
            if (IsRunning(folder)) throw new IOException("PX86 is running. Close it and try again.");
            Directory.Delete(Path.Combine(folder, "app"), true);
            foreach (string file in TopFiles) File.Delete(Path.Combine(folder, file));
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            // Another installation may have taken these over.
            string registered = Read("InstallLocation");
            if (!string.Equals(registered, folder, StringComparison.OrdinalIgnoreCase)) return;
            File.Delete(StartMenu);
            File.Delete(Desktop);
            Registry.CurrentUser.DeleteSubKey(UninstallKey, false);
        }

        private static string StartMenu { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PX86.lnk"); } }
        private static string Desktop { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PX86.lnk"); } }

        private static void Shortcut(string file, string folder)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic link = shell.CreateShortcut(file);
            link.TargetPath = Path.Combine(folder, "PX86.exe");
            link.WorkingDirectory = folder;
            link.Save();
        }

        private static void Remove(string folder) { if (Directory.Exists(folder)) Directory.Delete(folder, true); }

        private static void TryRemove(string folder)
        {
            try { Remove(folder); }
            catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; }
        }

        private static void TryDelete(string file)
        {
            try { File.Delete(file); }
            catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; }
        }
    }

    // The look of PX86's own setup pages. All sizes are for 96 dots per inch and grow with the screen's.
    public static class Look
    {
        public static readonly Color Ink = Color.FromArgb(236, 242, 247), Soft = Color.FromArgb(174, 190, 206), Muted = Color.FromArgb(118, 131, 147),
            Accent = Color.FromArgb(106, 176, 239), Line = Color.FromArgb(50, 59, 72), Field = Color.FromArgb(32, 37, 48), Face = Color.FromArgb(28, 47, 76);
        public const int Width = 760, Height = 540;
        public static readonly float Scale = ScreenScale();
        private static readonly Bitmap back = Fog();

        private static float ScreenScale() { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f; }
        public static int S(float value) { return (int)Math.Round(value * Scale); }
        public static Font Letters(float size, FontStyle style = FontStyle.Regular) { return new Font("Segoe UI", size * Scale, style, GraphicsUnit.Pixel); }
        public static void Place(Control control, float x, float y, float width, float height) { control.SetBounds(S(x), S(y), S(width), S(height)); }

        // Dark blue with soft lights
        private static Bitmap Fog()
        {
            var picture = new Bitmap(S(Width), S(Height));
            using (Graphics g = Graphics.FromImage(picture))
            {
                g.Clear(Color.FromArgb(11, 17, 30));
                foreach (float[] light in new[] { new[] { 640f, 40f, 420f, 110f }, new[] { 420f, 420f, 380f, 90f }, new[] { 40f, 330f, 280f, 70f } })
                    using (var shape = new GraphicsPath())
                    {
                        shape.AddEllipse(S(light[0] - light[2]), S(light[1] - light[2]), S(light[2] * 2), S(light[2] * 2));
                        using (var brush = new PathGradientBrush(shape) { CenterColor = Color.FromArgb((int)light[3], 38, 70, 128), SurroundColors = new[] { Color.FromArgb(0, 38, 70, 128) } })
                            g.FillPath(brush, shape);
                    }
            }
            return picture;
        }

        // The part of the background that is behind a control
        public static void PaintBack(Graphics g, Control control)
        {
            Point at = Point.Empty;
            for (Control c = control; c != null && !(c is Form); c = c.Parent) at.Offset(c.Left, c.Top);
            g.DrawImage(back, control.ClientRectangle, new Rectangle(at, control.ClientSize), GraphicsUnit.Pixel);
        }

        public static void Smooth(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        }

        public static Bitmap Picture(string resource)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
            using (var picture = new Bitmap(stream)) return new Bitmap(picture);
        }

        public static void Draw(Graphics g, Image image, RectangleF area, float strength)
        {
            float factor = Math.Min(area.Width / image.Width, area.Height / image.Height), w = image.Width * factor, h = image.Height * factor;
            using (var attributes = new System.Drawing.Imaging.ImageAttributes())
            {
                attributes.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = strength });
                PointF[] corners = { new PointF(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2), new PointF(area.X + (area.Width + w) / 2, area.Y + (area.Height - h) / 2), new PointF(area.X + (area.Width - w) / 2, area.Y + (area.Height + h) / 2) };
                g.DrawImage(image, corners, new RectangleF(0, 0, image.Width, image.Height), GraphicsUnit.Pixel, attributes);
            }
        }
    }

    public sealed class Sheet : Panel
    {
        public Sheet() { DoubleBuffered = true; }
        protected override void OnPaintBackground(PaintEventArgs e) { Look.PaintBack(e.Graphics, this); }
    }

    public sealed class FlatButton : Button
    {
        private readonly bool face;
        private bool over;
        public FlatButton(string text, bool face)
        {
            Text = text; this.face = face;
            Font = Look.Letters(15); Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnMouseEnter(EventArgs e) { over = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { over = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Look.PaintBack(e.Graphics, this);
            bool lit = Enabled && (over || Focused && ShowFocusCues);
            if (face || lit)
                using (var brush = new SolidBrush(Color.FromArgb(!Enabled ? 90 : lit ? 255 : 190, lit ? Color.FromArgb(38, 68, 110) : Look.Face))) e.Graphics.FillRectangle(brush, ClientRectangle);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Enabled ? Look.Ink : Look.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    // A check box, with the picture of a console or without
    public sealed class Tick : CheckBox
    {
        private readonly Image picture;
        private bool over;
        public Tick(string text, Image picture = null)
        {
            Text = text; this.picture = picture;
            Font = Look.Letters(picture == null ? 14 : 12.5f); Cursor = Cursors.Hand; AutoSize = false;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnMouseEnter(EventArgs e) { over = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { over = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Look.PaintBack(g, this);
            Look.Smooth(g);
            bool lit = over || Focused && ShowFocusCues;
            int box = Look.S(15), x = picture == null ? 1 : Width - box - Look.S(6), y = picture == null ? (Height - box) / 2 : Look.S(6);
            if (picture != null)
            {
                using (var brush = new SolidBrush(Color.FromArgb(Checked ? lit ? 210 : 160 : lit ? 110 : 45, Look.Face))) g.FillRectangle(brush, ClientRectangle);
                Look.Draw(g, picture, new RectangleF(Look.S(8), Look.S(8), Width - Look.S(16), Height - Look.S(36)), Checked ? 1f : 0.35f);
            }
            var square = new Rectangle(x, y, box, box);
            using (var brush = new SolidBrush(Checked ? Look.Accent : Look.Field)) g.FillRectangle(brush, square);
            using (var pen = new Pen(Checked || lit ? Look.Accent : Look.Muted, Math.Max(1, Look.Scale))) g.DrawRectangle(pen, square);
            if (Checked)
                using (var pen = new Pen(Color.FromArgb(11, 17, 30), 2 * Look.Scale))
                    g.DrawLines(pen, new[] { new PointF(x + box * 0.22f, y + box * 0.52f), new PointF(x + box * 0.42f, y + box * 0.72f), new PointF(x + box * 0.8f, y + box * 0.28f) });
            Rectangle words = picture == null ? new Rectangle(box + Look.S(9), 0, Width - box - Look.S(9), Height) : new Rectangle(0, Height - Look.S(26), Width, Look.S(22));
            TextRenderer.DrawText(g, Text, Font, words, Checked || picture == null ? Look.Ink : Look.Muted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | (picture == null ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter));
        }
    }

    public sealed class Bar : Control
    {
        private int percent;
        public int Percent { get { return percent; } set { percent = value; Invalidate(); } }
        public Bar() { DoubleBuffered = true; }
        protected override void OnPaintBackground(PaintEventArgs e) { Look.PaintBack(e.Graphics, this); }
        protected override void OnPaint(PaintEventArgs e)
        {
            using (var brush = new SolidBrush(Look.Line)) e.Graphics.FillRectangle(brush, ClientRectangle);
            using (var brush = new SolidBrush(Look.Accent)) e.Graphics.FillRectangle(brush, 0, 0, Width * percent / 100, Height);
        }
    }

    // The steps at the left, the open page at the right, the buttons below. Pages fade into one another.
    public abstract class StepWindow : Form
    {
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] private static extern int SetWindowTheme(IntPtr window, string application, string list);

        private readonly List<string> names = new List<string>();
        private readonly List<Sheet> pages = new List<Sheet>();
        private readonly Label[] marks;
        protected readonly FlatButton Cancel = new FlatButton("Cancel", false), Previous = new FlatButton("Back", false), Next = new FlatButton("Next", true);
        protected int Current;
        // The fade: the page's picture over it, until it is as clear as the page
        private readonly System.Windows.Forms.Timer fade = new System.Windows.Forms.Timer { Interval = 15 };
        private readonly Fader veil = new Fader();
        private readonly Stopwatch faded = new Stopwatch();

        private sealed class Fader : Control
        {
            public Bitmap From, To;
            public float Part;
            public Fader() { DoubleBuffered = true; Visible = false; }
            protected override void OnPaintBackground(PaintEventArgs e) { }
            protected override void OnPaint(PaintEventArgs e)
            {
                Look.PaintBack(e.Graphics, this);
                Bitmap picture = Part < 0.5f ? From : To;
                if (picture != null) Look.Draw(e.Graphics, picture, ClientRectangle, Math.Abs(Part * 2 - 1));
            }
        }

        protected StepWindow(string title, params string[] steps)
        {
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(Look.S(Look.Width), Look.S(Look.Height));
            Text = title;
            Font = Look.Letters(14);
            BackColor = Color.FromArgb(11, 17, 30); ForeColor = Look.Ink;
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);

            var logo = new PictureBox { Image = Look.Picture("Logo.png"), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
            Look.Place(logo, 4, 4, 196, 100);
            Controls.Add(logo);
            Controls.Add(veil);
            marks = new Label[steps.Length];
            for (int i = 0; i < steps.Length; i++)
            {
                names.Add(steps[i]);
                marks[i] = new Label { Text = steps[i], BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleLeft };
                Look.Place(marks[i], 38, 112 + i * 34, 146, 28);
                Controls.Add(marks[i]);
                var page = new Sheet { Visible = false };
                Look.Place(page, 226, 22, 508, 436);
                pages.Add(page);
                Controls.Add(page);
            }
            veil.Bounds = pages[0].Bounds;
            Look.Place(Cancel, 26, 487, 110, 34);
            Look.Place(Previous, 500, 487, 110, 34);
            Look.Place(Next, 624, 487, 110, 34);
            Next.TabIndex = 90; Previous.TabIndex = 91; Cancel.TabIndex = 92;
            Controls.AddRange(new Control[] { Next, Previous, Cancel });
            Cancel.Click += (s, e) => Close();
            fade.Tick += (s, e) =>
            {
                veil.Part = Math.Min(1, faded.ElapsedMilliseconds / 260f);
                if (veil.Part >= 1) EndFade(); else veil.Invalidate();
            };
        }

        protected Sheet Page(int index) { return pages[index]; }

        protected Label Words(int page, string text, float x, float y, float width, float height, float size, Color color, FontStyle style = FontStyle.Regular)
        {
            var label = new Label { Text = text, BackColor = Color.Transparent, ForeColor = color, Font = Look.Letters(size, style), UseMnemonic = false };
            Look.Place(label, x, y, width, height);
            pages[page].Controls.Add(label);
            return label;
        }

        protected Label Heading(int page, string title, string text)
        {
            Words(page, title, -3, 0, 508, 42, 27, Look.Ink);
            return Words(page, text, 0, 48, 508, 46, 15, Look.Soft);
        }

        protected T Add<T>(int page, T control, float x, float y, float width, float height) where T : Control
        {
            Look.Place(control, x, y, width, height);
            pages[page].Controls.Add(control);
            return control;
        }

        protected virtual void Opened() { }

        protected void Open(int index)
        {
            Bitmap before = IsHandleCreated && Visible ? Snapshot(pages[Current]) : null;
            EndFade();
            int old = Current;
            Current = index;
            Opened();
            for (int i = 0; i < marks.Length; i++)
                marks[i].ForeColor = i == Current ? Look.Ink : i < Current ? Look.Soft : Look.Muted;
            if (before != null && old != index)
            {
                // The new page is laid out behind the picture of the old one.
                veil.From = before; veil.Part = 0; veil.Visible = true; veil.BringToFront(); veil.Refresh();
                pages[index].Visible = true;
                veil.To = Snapshot(pages[index]);
                faded.Restart(); fade.Start();
            }
            for (int i = 0; i < pages.Count; i++) pages[i].Visible = i == Current;
            Invalidate();
        }

        private static Bitmap Snapshot(Control page)
        {
            var picture = new Bitmap(page.Width, page.Height);
            page.DrawToBitmap(picture, page.ClientRectangle);
            return picture;
        }

        private void EndFade()
        {
            fade.Stop();
            veil.Visible = false;
            if (veil.From != null) veil.From.Dispose();
            if (veil.To != null) veil.To.Dispose();
            veil.From = veil.To = null;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = 1;
            DwmSetWindowAttribute(Handle, 20, ref dark, 4); // a dark title bar, where Windows has one
        }

        protected static void DarkScrollBar(Control control)
        {
            control.HandleCreated += (s, e) => SetWindowTheme(control.Handle, "DarkMode_Explorer", null);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Look.PaintBack(e.Graphics, this);
            using (var pen = new Pen(Look.Line, Math.Max(1, Look.Scale)))
            {
                e.Graphics.DrawLine(pen, Look.S(204), Look.S(26), Look.S(204), Look.S(458));
                e.Graphics.DrawLine(pen, Look.S(26), Look.S(474), Look.S(734), Look.S(474));
            }
            using (var brush = new SolidBrush(Color.FromArgb(150, Look.Face))) e.Graphics.FillRectangle(brush, Look.S(26), Look.S(112 + Current * 34), Look.S(162), Look.S(28));
            using (var brush = new SolidBrush(Look.Accent)) e.Graphics.FillRectangle(brush, Look.S(28), Look.S(118 + Current * 34), Look.S(2), Look.S(16));
        }
    }

    public sealed class SetupWindow : StepWindow
    {
        private const int Welcome = 0, License = 1, Consoles = 2, Folder = 3, Work = 4, Finished = 5;
        private readonly TextBox path = new TextBox { BackColor = Look.Field, ForeColor = Look.Ink, BorderStyle = BorderStyle.FixedSingle, Font = Look.Letters(14) };
        private readonly Tick[] consoles = new Tick[ConsoleChoice.All.Length];
        private readonly Tick accept = new Tick("I accept the license"), desktop = new Tick("Put a PX86 shortcut on the desktop"), start = new Tick("Start PX86 now");
        private readonly Label count, space, folderProblem, workTitle, workText, percent, finishedFolder;
        private readonly Bar bar = new Bar();
        private readonly bool update;
        private bool working, failed;
        private string folder;

        public SetupWindow() : base("PX86 " + Installation.Version + " Setup", "Welcome", "License", "Consoles", "Folder", "Install", "Finished")
        {
            folder = Installation.DefaultFolder();
            update = Installation.IsAt(folder);

            Heading(Welcome, update ? "Update PX86" : "Welcome to PX86", update
                ? "PX86 is on this computer already. This setup brings it to version " + Installation.Version + ", and can add or remove consoles."
                : "PX86 plays the games of multiple consoles, all in one place. This setup puts it on your computer in a few steps.");
            string[] facts = update
                ? new[] { "What stays", "Your settings and game library", "Your save states and memory cards", "Your screenshots and recordings" }
                : new[] { "What you need", "Windows 10 or 11, 64-bit", "A graphics card with current Vulkan drivers", "Your own games" };
            Words(Welcome, facts[0], 0, 124, 508, 24, 16, Look.Ink, FontStyle.Bold);
            for (int i = 1; i < facts.Length; i++) Words(Welcome, facts[i], 0, 126 + i * 28, 508, 24, 14, Look.Soft);
            Words(Welcome, "Everything else comes with PX86. It is installed for you only, so Windows does not ask for an administrator.", 0, 262, 508, 44, 14, Look.Soft);
            Words(Welcome, "Choose Next to continue.", 0, 410, 508, 24, 14, Look.Muted);

            Heading(License, "License", "Please read the license of PX86. You have to accept it to install PX86.");
            var text = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Look.Field, ForeColor = Look.Soft, BorderStyle = BorderStyle.None, Font = Look.Letters(12.5f), Text = LicenseText() };
            DarkScrollBar(text);
            Add(License, text, 0, 98, 508, 292).Select(0, 0);
            Add(License, accept, 0, 402, 300, 28).Checked = update;
            accept.CheckedChanged += (s, e) => Buttons();

            Heading(Consoles, "Consoles", "Which consoles would you like to have? You can add or remove some later in PX86 itself, under System Settings. Your games and saves are kept.");
            for (int i = 0; i < consoles.Length; i++)
            {
                consoles[i] = new Tick(ConsoleChoice.All[i].Name, Look.Picture(ConsoleChoice.All[i].Icon)) { Checked = Installation.Chosen(folder, ConsoleChoice.All[i]) };
                Add(Consoles, consoles[i], i % 4 * 128.5f, 104 + i / 4 * 74, 122.5f, 68);
                consoles[i].CheckedChanged += (s, e) => Buttons();
            }
            count = Words(Consoles, "", 0, 409, 260, 24, 14, Look.Soft);
            Button(Consoles, "All", 324, 404, 88, 30).Click += (s, e) => { foreach (Tick tick in consoles) tick.Checked = true; };
            Button(Consoles, "None", 420, 404, 88, 30).Click += (s, e) => { foreach (Tick tick in consoles) tick.Checked = false; };

            Heading(Folder, "Folder", "Where should PX86 go? Your settings, save states and memory cards are kept in this folder too.");
            path.Text = folder;
            Add(Folder, path, 0, 124, 400, 28);
            path.TextChanged += (s, e) => { folderProblem.Text = ""; Buttons(); };
            Button(Folder, "Browse", 412, 123, 96, 28).Click += (s, e) => Browse();
            space = Words(Folder, "", 0, 162, 508, 24, 14, Look.Soft);
            Add(Folder, desktop, 0, 212, 400, 28).Checked = true;
            Words(Folder, "PX86 is also in the Start menu.", 24, 240, 480, 24, 13, Look.Muted);
            folderProblem = Words(Folder, "", 0, 372, 508, 62, 14, Look.Accent);

            workTitle = Words(Work, "", -3, 0, 508, 42, 27, Look.Ink);
            workText = Words(Work, "", 0, 48, 508, 90, 15, Look.Soft);
            Add(Work, bar, 0, 180, 508, 6);
            percent = Words(Work, "", 0, 194, 508, 24, 14, Look.Soft);

            Heading(Finished, "PX86 is ready", "PX86 " + Installation.Version + " is installed." + (update ? " Everything of yours is where it was."
                : " When it starts for the first time, it helps you set up the screen, your games and the controls."));
            finishedFolder = Words(Finished, "", 0, 124, 508, 44, 14, Look.Soft);
            Add(Finished, start, 0, 184, 400, 28).Checked = true;
            Words(Finished, "To remove PX86, open Installed apps in the Windows settings.", 0, 410, 508, 24, 14, Look.Muted);

            Next.Click += (s, e) => Forward();
            Previous.Click += (s, e) => { failed = false; Open(Current == Work ? Folder : Current - 1); };
            AcceptButton = Next;
            Open(Welcome);
        }

        private FlatButton Button(int page, string text, float x, float y, float width, float height)
        {
            return Add(page, new FlatButton(text, true) { Font = Look.Letters(14) }, x, y, width, height);
        }

        private static string LicenseText()
        {
            using (var zip = new ZipArchive(Installation.Payload, ZipArchiveMode.Read))
            using (var reader = new StreamReader(zip.GetEntry("PX86/LICENSE.txt").Open()))
                return reader.ReadToEnd().Replace("\r\n", "\n").Replace("\n", "\r\n");
        }

        private string[] ChosenConsoles { get { return ConsoleChoice.All.Where((c, i) => consoles[i].Checked).Select(c => c.Id).ToArray(); } }

        protected override void Opened()
        {
            if (Current == Folder) ShowSpace();
            Buttons();
        }

        private void Buttons()
        {
            int chosen = consoles.Count(tick => tick != null && tick.Checked);
            count.Text = chosen == 0 ? "Choose at least one console." : chosen + " of " + consoles.Length + " consoles chosen";
            Next.Text = Current == Folder ? update ? "Update" : "Install" : Current == Work ? "Try Again" : Current == Finished ? "Finish" : "Next";
            Next.Enabled = !(Current == License && !accept.Checked || Current == Consoles && chosen == 0 || Current == Folder && path.Text.Trim().Length == 0);
            Next.Visible = Current != Work || failed;
            Previous.Visible = Current > Welcome && Current < Work || failed;
            Cancel.Visible = Current < Work || failed;
        }

        private void ShowSpace()
        {
            string free = "";
            try { free = ". Drive " + Path.GetPathRoot(Path.GetFullPath(path.Text)).TrimEnd('\\') + " has " + (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path.Text))).AvailableFreeSpace / 1e9).ToString("0") + " GB free"; }
            catch (Exception e) { if (!Expected(e)) throw; }
            space.Text = "PX86 takes " + (Installation.Size() >> 20) + " MB" + free + ".";
        }

        private static bool Expected(Exception e) { return e is ArgumentException || e is NotSupportedException || e is IOException || e is UnauthorizedAccessException; }

        private void Browse()
        {
            using (var dialog = new FolderBrowserDialog { Description = "Choose the folder for PX86", SelectedPath = path.Text })
                if (dialog.ShowDialog(this) == DialogResult.OK) { path.Text = Installation.Resolve(dialog.SelectedPath); ShowSpace(); }
        }

        private void Forward()
        {
            if (Current == Finished)
            {
                if (start.Checked) Process.Start(new ProcessStartInfo(Path.Combine(folder, "PX86.exe")) { WorkingDirectory = folder, UseShellExecute = true }).Dispose();
                Close();
            }
            else if (Current == Folder || Current == Work) Install();
            else Open(Current + 1);
        }

        private void Install()
        {
            try { folder = Installation.Resolve(path.Text); }
            catch (Exception e)
            {
                if (!Expected(e)) throw;
                folderProblem.Text = "PX86 cannot use this folder. " + e.Message;
                return;
            }
            path.Text = folder;
            string[] chosen = ChosenConsoles;
            bool shortcut = desktop.Checked;
            failed = false; working = true;
            workTitle.Text = update ? "Updating PX86" : "Installing PX86";
            workText.Text = "This takes a moment.";
            percent.Text = ""; bar.Percent = 0; bar.Visible = percent.Visible = true;
            Open(Work);
            new Thread(() =>
            {
                string error = null, name = "PX86";
                int shown = -1;
                try
                {
                    Installation.Install(folder, chosen, shortcut, (value, what) =>
                    {
                        if (value == shown && (what ?? name) == name) return;
                        shown = value; name = what ?? name;
                        string line = value + "%   " + name;
                        BeginInvoke((Action)(() => { bar.Percent = value; percent.Text = line; }));
                    });
                }
                catch (Exception e) { error = e.Message; }
                BeginInvoke((Action)(() => Done(error)));
            }) { IsBackground = true }.Start();
        }

        private void Done(string error)
        {
            working = false;
            failed = error != null;
            if (!failed) { finishedFolder.Text = "It is in " + folder; Open(Finished); Next.Focus(); return; }
            workTitle.Text = "PX86 was not " + (update ? "updated" : "installed");
            workText.Text = error;
            bar.Visible = percent.Visible = false;
            Buttons();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (working) e.Cancel = true; // until the files are in place
            base.OnFormClosing(e);
        }
    }

    public sealed class UninstallWindow : StepWindow
    {
        private readonly string folder;
        private readonly Label title, text, kept, place;
        private bool done;

        public UninstallWindow(string folder) : base("Remove PX86", "Remove PX86", "Finished")
        {
            this.folder = folder;
            title = Words(0, "Remove PX86", -3, 0, 508, 42, 27, Look.Ink);
            text = Words(0, "This removes PX86 and its shortcuts from your computer.", 0, 48, 508, 90, 15, Look.Soft);
            Words(0, "What stays", 0, 144, 508, 24, 16, Look.Ink, FontStyle.Bold);
            Words(0, "Your settings, save states, memory cards, screenshots and recordings. They are in", 0, 174, 508, 24, 13, Look.Soft);
            Words(0, folder, 0, 198, 508, 44, 13, Look.Soft);
            kept = Heading(1, "PX86 was removed", "");
            place = Words(1, folder, 0, 108, 508, 44, 13, Look.Soft);
            Next.Click += (s, e) => { if (done) Close(); else Remove(); };
            AcceptButton = Next;
            Open(0);
        }

        protected override void Opened()
        {
            Next.Text = done ? "Close" : "Remove";
            Previous.Visible = false;
            Cancel.Visible = !done;
        }

        private void Remove()
        {
            Cursor = Cursors.WaitCursor;
            try { Installation.Uninstall(folder); done = true; }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                title.Text = "PX86 was not removed";
                text.Text = e.Message;
            }
            Cursor = Cursors.Default;
            if (!done) return;
            bool left = Directory.Exists(folder);
            place.Visible = left;
            kept.Text = left ? "Your own files are still there. Install PX86 in the same folder to use them again." : "Nothing of it is left on this computer.";
            Open(1);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            bool silent = args.Any(a => a.Equals("/silent", StringComparison.OrdinalIgnoreCase));
            string dir = Option(args, "/dir="), chosen = Option(args, "/consoles=");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                using (Stream payload = Installation.Payload)
                    if (payload == null) return Uninstall(silent, Option(args, "/remove="));
                if (!silent) { Application.Run(new SetupWindow()); return 0; }
                string folder = Installation.Resolve(dir ?? Installation.DefaultFolder());
                string[] consoles = chosen != null ? chosen.ToLowerInvariant().Split(',')
                    : ConsoleChoice.All.Where(c => Installation.Chosen(folder, c)).Select(c => c.Id).ToArray();
                Installation.Install(folder, consoles, Option(args, "/desktop=") != "0", (value, what) => { });
                return 0;
            }
            catch (Exception e)
            {
                if (silent) Console.Error.WriteLine(e.Message);
                else MessageBox.Show(e.Message, "PX86", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        private static string Option(string[] args, string name)
        {
            string found = args.FirstOrDefault(a => a.StartsWith(name, StringComparison.OrdinalIgnoreCase));
            return found == null ? null : found.Substring(name.Length);
        }

        // Uninstall.exe is in the folder that it removes, so a copy in the temporary folder does the work.
        private static int Uninstall(bool silent, string folder)
        {
            string self = Assembly.GetExecutingAssembly().Location;
            if (folder == null)
            {
                folder = Path.GetDirectoryName(Path.GetDirectoryName(self));
                string copy = Path.Combine(Path.GetTempPath(), "PX86-Uninstall.exe");
                File.Copy(self, copy, true);
                using (Process process = Process.Start(new ProcessStartInfo(copy, "\"/remove=" + folder + "\"" + (silent ? " /silent" : "")) { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() }))
                    return 0;
            }
            // The first one ends now; its file is free a moment later.
            foreach (Process process in Process.GetProcessesByName("Uninstall"))
                using (process) process.WaitForExit(5000);
            if (silent) Installation.Uninstall(folder);
            else Application.Run(new UninstallWindow(folder));
            return 0;
        }
    }
}
