using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PX86
{
    public sealed partial class UserInterface
    {
        private static IntPtr fileDialogOwner;
        private static IntPtr fileDialogOverlay;
        private static int fileDialogOpen;
        private const uint WM_PAINT = 0x000F;
        private const uint WM_ERASEBKGND = 0x0014;
        private const uint WM_SETCURSOR = 0x0020;
        private const uint WM_MOUSEACTIVATE = 0x0021;
        private const uint WM_MOUSEMOVE = 0x0200;
        private const uint WM_MOUSELEAVE = 0x02A3;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_CAPTURECHANGED = 0x0215;
        private const uint WM_MOUSEWHEEL = 0x020A;
        private const uint WM_DESTROY = 0x0002;
        private const uint WM_TIMER = 0x0113;

        private const uint WS_POPUP = 0x80000000;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint WS_EX_NOACTIVATE = 0x08000000;
        private const uint WS_EX_LAYERED = 0x00080000;
        private const uint LWA_COLORKEY = 0x00000001;
        private const uint ULW_COLORKEY = 0x00000001;
        private const uint ULW_ALPHA = 0x00000002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SW_HIDE = 0;
        private const uint SW_SHOWNA = 8;
        private const int MA_NOACTIVATE = 3;
        private const int HTCLIENT = 1;
        private const int IDC_ARROW = 32512;
        private const int IDC_HAND = 32649;
        private const uint TME_LEAVE = 0x00000002;
        private const uint DT_CENTER = 0x00000001;
        private const uint DT_WORDBREAK = 0x00000010;
        private const uint DT_VCENTER = 0x00000004;
        private const uint DT_SINGLELINE = 0x00000020;
        private const uint DT_NOPREFIX = 0x00000800;
        private const uint DT_END_ELLIPSIS = 0x00008000;
        private const int TRANSPARENT = 1;
        private const int NULL_PEN = 8;
        private const uint OFN_FILEMUSTEXIST = 0x00001000;
        private const uint OFN_PATHMUSTEXIST = 0x00000800;
        private const uint OFN_NOCHANGEDIR = 0x00000008;
        private const uint OFN_EXPLORER = 0x00080000;
        private const uint OFN_ALLOWMULTISELECT = 0x00000200;
        private const uint BIF_RETURNONLYFSDIRS = 0x0001;
        private const uint BIF_NEWDIALOGSTYLE = 0x0040;
        private const uint BIF_EDITBOX = 0x0010;
        private const uint CF_UNICODETEXT = 13;

        // An unusual color key makes pixels outside the UI frame transparent.
        private const uint TransparentKey = 0x00FF00FF;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE
        {
            public int cx;
            public int cy;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint Size;
            public int Width;
            public int Height;
            public ushort Planes;
            public ushort BitCount;
            public uint Compression;
            public uint SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public uint ColorsUsed;
            public uint ColorsImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER Header;
            public uint Color;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASS
        {
            public uint style;
            public NativeWindowProc lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PAINTSTRUCT
        {
            public IntPtr hdc;
            public int fErase;
            public RECT rcPaint;
            public int fRestore;
            public int fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] rgbReserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TRACKMOUSEEVENT
        {
            public uint cbSize;
            public uint dwFlags;
            public IntPtr hwndTrack;
            public uint dwHoverTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OPENFILENAME
        {
            public uint lStructSize;
            public IntPtr hwndOwner;
            public IntPtr hInstance;
            public IntPtr lpstrFilter;
            public IntPtr lpstrCustomFilter;
            public uint nMaxCustFilter;
            public uint nFilterIndex;
            public IntPtr lpstrFile;
            public uint nMaxFile;
            public IntPtr lpstrFileTitle;
            public uint nMaxFileTitle;
            public IntPtr lpstrInitialDir;
            [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrTitle;
            public uint Flags;
            public ushort nFileOffset;
            public ushort nFileExtension;
            public IntPtr lpstrDefExt;
            public IntPtr lCustData;
            public IntPtr lpfnHook;
            public IntPtr lpTemplateName;
            public IntPtr pvReserved;
            public uint dwReserved;
            public uint FlagsEx;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BROWSEINFO
        {
            public IntPtr hwndOwner;
            public IntPtr pidlRoot;
            public IntPtr pszDisplayName;
            [MarshalAs(UnmanagedType.LPWStr)] public string? lpszTitle;
            public uint ulFlags;
            public IntPtr lpfn;
            public IntPtr lParam;
            public int iImage;
        }

        private delegate int BrowseCallback(IntPtr window, uint message, IntPtr parameter, IntPtr userData);
        private const uint BFFM_INITIALIZED = 1;
        private const uint BFFM_SETSELECTIONW = 0x0467;

        private static string? ExistingBrowseDirectory(string? requested)
        {
            if (string.IsNullOrWhiteSpace(requested)) return null;
            // Console settings paths are relative to the application, as in Settings.cfg.
            string? directory = Path.GetFullPath(Path.IsPathRooted(requested) ? requested : Path.Combine(AppContext.BaseDirectory, requested));
            while (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                string? parent = Path.GetDirectoryName(directory);
                if (parent == directory) break;
                directory = parent;
            }
            return directory != null && Directory.Exists(directory) ? directory : null;
        }

        internal static string? PickLaunchFile(string patterns) => PickFile("Launch File", "Executables (" + patterns + ")\0" + patterns + "\0All Files (*.*)\0*.*\0\0");

        internal static string? PickSettingsFile(string label, bool expansionPack = false, string? initialDirectory = null) => PickFile("Select " + label,
            expansionPack ? "Expansion Packs (*.epk)\0*.epk\0\0" : "All Files (*.*)\0*.*\0\0", initialDirectory);

        internal static string? PickSettingsFolder(string label, string? initialDirectory = null)
        {
            if (Interlocked.CompareExchange(ref fileDialogOpen, 1, 0) != 0) return null;
            Window.BeginModalDialog();
            IntPtr displayName = IntPtr.Zero;
            IntPtr initialPath = IntPtr.Zero;
            BrowseCallback? callback = null;
            IntPtr overlay = fileDialogOverlay;
            try
            {
                if (overlay != IntPtr.Zero) EnableWindow(overlay, false);
                displayName = Marshal.AllocHGlobal(260 * sizeof(char));
                BROWSEINFO dialog = new BROWSEINFO
                {
                    hwndOwner = fileDialogOwner,
                    pszDisplayName = displayName,
                    lpszTitle = "Select " + label,
                    ulFlags = BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE | BIF_EDITBOX
                };
                string? start = ExistingBrowseDirectory(initialDirectory);
                if (start != null)
                {
                    initialPath = Marshal.StringToHGlobalUni(start);
                    callback = (window, message, _, _) =>
                    {
                        if (message == BFFM_INITIALIZED)
                            SendMessage(window, BFFM_SETSELECTIONW, (IntPtr)1, initialPath);
                        return 0;
                    };
                    dialog.lpfn = Marshal.GetFunctionPointerForDelegate(callback);
                }
                IntPtr selection = SHBrowseForFolder(ref dialog);
                GC.KeepAlive(callback);
                if (selection == IntPtr.Zero) return null;
                try
                {
                    StringBuilder path = new(32768);
                    return SHGetPathFromIDList(selection, path) ? path.ToString() : null;
                }
                finally { Marshal.FreeCoTaskMem(selection); }
            }
            finally
            {
                if (displayName != IntPtr.Zero) Marshal.FreeHGlobal(displayName);
                if (initialPath != IntPtr.Zero) Marshal.FreeHGlobal(initialPath);
                if (overlay != IntPtr.Zero) EnableWindow(overlay, true);
                Interlocked.Decrement(ref Window.ModalDialogDepth);
                Interlocked.Exchange(ref fileDialogOpen, 0);
            }
        }

        internal static string? PickExpansionPackFile() => PickFile("Select Expansion Pack", "Expansion Packs (*.epk)\0*.epk\0\0");

        internal static string? PickCodeListFile() => PickFile("Import Codes",
            "Code Lists (*.clb;*.pcf;*.txt)\0*.clb;*.pcf;*.txt\0All Files (*.*)\0*.*\0\0");

        internal static string? PickArtworkFile() => PickFile("Change Game Artwork", "Image Files (*.png;*.jpg;*.jpeg;*.bmp;*.gif)\0*.png;*.jpg;*.jpeg;*.bmp;*.gif\0All Files (*.*)\0*.*\0\0");

        internal static string? ReadClipboardText()
        {
            if (!OpenClipboard(IntPtr.Zero)) return null;

            try
            {
                IntPtr handle = GetClipboardData(CF_UNICODETEXT);
                if (handle == IntPtr.Zero) return null;

                IntPtr text = GlobalLock(handle);
                if (text == IntPtr.Zero) return null;

                try { return Marshal.PtrToStringUni(text); }
                finally { GlobalUnlock(handle); }
            }
            finally { CloseClipboard(); }
        }

        internal static bool WriteClipboardText(string text)
        {
            const uint GMEM_MOVEABLE = 2;
            // The clipboard needs an owner window to accept new contents.
            if (text.Length == 0 || !OpenClipboard(GetFocus())) return false;
            try
            {
                EmptyClipboard();
                char[] characters = (text + '\0').ToCharArray();
                IntPtr memory = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(uint)(characters.Length * sizeof(char)));
                IntPtr target = memory == IntPtr.Zero ? IntPtr.Zero : GlobalLock(memory);
                if (target != IntPtr.Zero)
                {
                    Marshal.Copy(characters, 0, target, characters.Length);
                    GlobalUnlock(memory);
                    if (SetClipboardData(CF_UNICODETEXT, memory) != IntPtr.Zero) return true;
                }
                if (memory != IntPtr.Zero) GlobalFree(memory);
                return false;
            }
            finally { CloseClipboard(); }
        }

        private static string LibraryFilters(ConsoleLibrary.ConsoleEntry console)
        {
            string extensions = (string.IsNullOrWhiteSpace(console.FileExtensions)
                ? ConsoleLibrary.GetDefaultFileExtensions(console.ConsoleType)
                : console.FileExtensions).ToLowerInvariant();
            string[] patterns = extensions.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(extension => extension.Length is > 1 and <= 12 && extension[0] == '.' &&
                    extension.Skip(1).All(character => char.IsAsciiLetterOrDigit(character)))
                .Select(extension => "*" + extension)
                .ToArray();
            string mask = patterns.Length == 0 ? "*.*" : string.Join(";", patterns);
            string consoleName = string.IsNullOrWhiteSpace(console.Name) ? "Console" : console.Name;
            return consoleName + " (" + mask + ")\0" + mask + "\0All Files (*.*)\0*.*\0\0";
        }

        internal static string[] PickLibraryFiles(ConsoleLibrary.ConsoleEntry console)
        {
            if (Interlocked.CompareExchange(ref fileDialogOpen, 1, 0) != 0) return [];
            Window.BeginModalDialog();

            const int BufferChars = 262144;
            IntPtr path = IntPtr.Zero;
            IntPtr filter = IntPtr.Zero;
            IntPtr overlay = fileDialogOverlay;
            try
            {
                if (overlay != IntPtr.Zero) EnableWindow(overlay, false);
                path = Marshal.AllocHGlobal(BufferChars * sizeof(char));
                Marshal.Copy(new byte[BufferChars * sizeof(char)], 0, path, BufferChars * sizeof(char));
                filter = Marshal.StringToHGlobalUni(LibraryFilters(console));
                OPENFILENAME dialog = new OPENFILENAME
                {
                    lStructSize = (uint)Marshal.SizeOf<OPENFILENAME>(),
                    hwndOwner = fileDialogOwner,
                    lpstrFilter = filter,
                    nFilterIndex = 1,
                    lpstrFile = path,
                    nMaxFile = BufferChars,
                    lpstrTitle = "Add Games to Library",
                    Flags = OFN_EXPLORER | OFN_ALLOWMULTISELECT | OFN_NOCHANGEDIR | OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST
                };
                if (!GetOpenFileName(ref dialog)) return [];

                string result = Marshal.PtrToStringUni(path, BufferChars) ?? string.Empty;
                int end = result.IndexOf("\0\0", StringComparison.Ordinal);
                if (end >= 0) result = result[..end];
                string[] items = result.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (items.Length == 0) return [];
                if (items.Length == 1) return [items[0]];

                string directory = items[0];
                string[] paths = new string[items.Length - 1];
                for (int i = 1; i < items.Length; i++)
                    paths[i - 1] = Path.Combine(directory, items[i]);
                return paths;
            }
            finally
            {
                if (path != IntPtr.Zero) Marshal.FreeHGlobal(path);
                if (filter != IntPtr.Zero) Marshal.FreeHGlobal(filter);
                if (overlay != IntPtr.Zero) EnableWindow(overlay, true);
                Interlocked.Decrement(ref Window.ModalDialogDepth);
                Interlocked.Exchange(ref fileDialogOpen, 0);
            }
        }

        internal static string? PickMovedFile(ConsoleLibrary.ConsoleEntry console, string missing) =>
            PickFile("Locate " + Path.GetFileName(missing), LibraryFilters(console), Path.GetDirectoryName(missing));

        internal static string? PickDiscFile(IntPtr popup, Consoles console, string? initialDirectory)
        {
            string patterns = console switch
            {
                Consoles.PS1 => "*.cue;*.bin;*.iso;*.img;*.chd",
                Consoles.PS2 => "*.cue;*.bin;*.iso;*.img",
                Consoles.GameCube => "*.iso;*.gcm;*.rvz",
                Consoles.Saturn => "*.cue;*.iso;*.chd",
                Consoles.Dreamcast => "*.gdi;*.cue;*.iso;*.chd",
                Consoles.Xbox => "*.iso;*.xiso",
                _ => "*.iso;*.bin;*.img"
            };
            return PickFile("Select Game Disc", "Game Disc Images (" + patterns + ")\0" + patterns + "\0\0", initialDirectory, popup);
        }

        private static string? PickFile(string title, string filters, string? initialDirectory = null, IntPtr ownerOverride = default)
        {
            // The overlay uses WS_EX_NOACTIVATE, so GetActiveWindow() is not
            // a reliable owner. A real owner makes the common dialog modal.
            if (Interlocked.CompareExchange(ref fileDialogOpen, 1, 0) != 0) return null;
            Window.BeginModalDialog();

            const int MaxFilePathChars = 32768;
            IntPtr path = IntPtr.Zero;
            IntPtr filter = IntPtr.Zero;
            IntPtr initialPath = IntPtr.Zero;
            IntPtr overlay = ownerOverride != IntPtr.Zero ? IntPtr.Zero : fileDialogOverlay;

            try
            {
                if (overlay != IntPtr.Zero) EnableWindow(overlay, false);
                path = Marshal.AllocHGlobal(MaxFilePathChars * sizeof(char));
                filter = Marshal.StringToHGlobalUni(filters);
                string? start = ExistingBrowseDirectory(initialDirectory);
                if (start != null) initialPath = Marshal.StringToHGlobalUni(start);
                Marshal.WriteInt16(path, 0);
                OPENFILENAME dialog = new OPENFILENAME
                {
                    lStructSize = (uint)Marshal.SizeOf<OPENFILENAME>(),
                    hwndOwner = ownerOverride != IntPtr.Zero ? ownerOverride : fileDialogOwner,
                    lpstrFilter = filter,
                    lpstrInitialDir = initialPath,
                    nFilterIndex = 1,
                    lpstrFile = path,
                    nMaxFile = MaxFilePathChars,
                    lpstrTitle = title,
                    Flags = OFN_EXPLORER | OFN_NOCHANGEDIR | OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST
                };

                return GetOpenFileName(ref dialog) ? Marshal.PtrToStringUni(path) : null;
            }
            finally
            {
                if (path != IntPtr.Zero) Marshal.FreeHGlobal(path);
                if (filter != IntPtr.Zero) Marshal.FreeHGlobal(filter);
                if (initialPath != IntPtr.Zero) Marshal.FreeHGlobal(initialPath);
                if (overlay != IntPtr.Zero) EnableWindow(overlay, true);
                Interlocked.Decrement(ref Window.ModalDialogDepth);
                Interlocked.Exchange(ref fileDialogOpen, 0);
            }
        }

        private delegate IntPtr NativeWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClass(ref WNDCLASS windowClass);

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint milliseconds, IntPtr callback);

        [DllImport("user32.dll")]
        private static extern bool KillTimer(IntPtr hwnd, UIntPtr id);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnableWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool enabled);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetActiveWindow();

        [DllImport("comdlg32.dll", EntryPoint = "GetOpenFileNameW", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetOpenFileName(ref OPENFILENAME dialog);

        [DllImport("shell32.dll", EntryPoint = "SHBrowseForFolderW", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHBrowseForFolder(ref BROWSEINFO dialog);

        [DllImport("shell32.dll", EntryPoint = "SHGetPathFromIDListW", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SHGetPathFromIDList(IntPtr item, StringBuilder path);

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenClipboard(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll")]
        private static extern IntPtr GetClipboardData(uint format);

        [DllImport("user32.dll")]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll")]
        private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalFree(IntPtr memory);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalLock(IntPtr memory);

        [DllImport("kernel32.dll")]
        private static extern bool GlobalUnlock(IntPtr memory);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
        private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);

        [DllImport("user32.dll")]
        private static extern IntPtr SetCursor(IntPtr cursor);

        [DllImport("user32.dll")]
        private static extern IntPtr SetCapture(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();



        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);


        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bitmapInfo, uint usage, out IntPtr bits, IntPtr section, uint offset);

        [DllImport("gdi32.dll")]
        private static extern bool GdiFlush();

        [DllImport("gdi32.dll", EntryPoint = "GetTextExtentExPointW", CharSet = CharSet.Unicode)]
        private static extern bool GetTextExtentExPoint(IntPtr hdc, string text, int length, int maximum, IntPtr fit, [Out] int[] ends, out long size);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hwnd, uint command);

        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();


        [DllImport("user32.dll")]
        private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);

        [DllImport("user32.dll")]
        private static extern bool UpdateWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT paint);

        [DllImport("user32.dll")]
        private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT paint);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT track);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string? moduleName);


        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);


        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);


        [DllImport("gdi32.dll", EntryPoint = "CreateFontW", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strikeout, uint charset, uint outPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string faceName);

        [DllImport("gdi32.dll")]
        private static extern int SetBkMode(IntPtr hdc, int mode);

        [DllImport("gdi32.dll")]
        private static extern uint SetTextColor(IntPtr hdc, uint color);


        [DllImport("user32.dll", EntryPoint = "DrawTextW", CharSet = CharSet.Unicode)]
        private static extern int DrawText(IntPtr hdc, string text, int count, ref RECT rect, uint format);
    }
}
