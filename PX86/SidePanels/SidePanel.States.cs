using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace PX86
{
    public partial class SidePanel
    {
        private const int StateCount = 10;
        private const int StatePopupWidth = 334;
        private const int StatePopupHeight = 408;
        private const int StateHeaderHeight = 36;
        private const int StateRowHeight = 32;
        private const int StateActionHeight = 40;
        private const uint StateAccent = 0x006AB0EF;
        private const uint StateDisabled = 0x00757575;
        private const uint WS_CHILD = 0x40000000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint WS_BORDER = 0x00800000;
        private const uint ES_AUTOHSCROLL = 0x0080;
        private const uint WM_CTLCOLOREDIT = 0x0133;
        private const uint WM_SETFONT = 0x0030;
        private const uint EM_LIMITTEXT = 0x00C5;
        private const uint MB_YESNO = 0x00000004;
        private const uint MB_ICONQUESTION = 0x00000020;
        private const int IDYES = 6;

        private struct StateSlot
        {
            public bool Occupied;
            public string Name;
            public string? FilePath;
        }

        private readonly StateSlot[] stateSlots = new StateSlot[StateCount];
        private NativeWindowProc stateWindowProc;
        private IntPtr statePopupHwnd;
        private IntPtr stateFont;
        private IntPtr stateHeadingFont;
        private IntPtr stateAccentBrush;
        private IntPtr stateEditHwnd;
        private IntPtr statePaintBuffer;
        private IntPtr statePaintBitmap;
        private IntPtr statePaintPrevious;
        private int statePaintWidth;
        private int statePaintHeight;
        private int stateDockX = int.MinValue;
        private int stateDockY = int.MinValue;
        private int stateDockWidth = -1;
        private int stateDockHeight = -1;
        private bool statePopupDirty;
        private bool stateNeedsReloadOnOpen = true;
        private int stateSelectedSlot = -1;
        private int stateHoveredSlot = -1;
        private int stateHoveredAction = -1;
        private int stateOutsideTicks;
        private bool stateDialogOpen;
        private string? stateConsole;
        public string SaveStateConsoleName => stateConsole ?? string.Empty;
        private string? stateConsoleToLoad;
        private string? stateTitleHash;
        private string stateGameFileName = string.Empty;
        private int pendingSaveSlot = -1;
        private string? pendingSaveConsole;
        private string? pendingSavePath;
        private readonly Queue<(int Slot, string Console, string Path)> completedStateSaves = new();

        // Optional override for hosts that route savestate requests differently.
        public Action<int>? LoadStateRequested;
        public Action<string>? SaveStateRequested;
        public Action<int, string>? RenameStateRequested;
        public Action<int>? DeleteStateRequested;

        public void SetSaveStateConsole(string console)
        {
            if (string.IsNullOrWhiteSpace(console) || console == "." || console == ".." ||
                console.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                console.Contains('/') || console.Contains('\\'))
                throw new ArgumentException("Console must be a single directory name.", nameof(console));

            lock (stateLock)
            {
                ThrowIfDisposed();
                if (string.Equals(stateConsole, console, StringComparison.Ordinal)) return;
                stateConsole = console;
                stateConsoleToLoad = console;
                Array.Clear(stateSlots);
                statePopupDirty = true;
            }
            Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", console, "SaveStates"));
            SignalHost();
        }

        // The complete filename (including extension), never the editable game title,
        // determines the game's save-state directory.
        public void SetActiveGameFileName(string? fileName)
        {
            string name = string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetFileName(fileName);
            string? hash = name.Length == 0 ? null : Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(name)));

            lock (stateLock)
            {
                ThrowIfDisposed();
                if (string.Equals(stateTitleHash, hash, StringComparison.Ordinal)) return;
                stateTitleHash = hash;
                stateGameFileName = name;
                stateConsoleToLoad = stateConsole;
                Array.Clear(stateSlots);
                statePopupDirty = true;
            }
            SignalHost();
        }

        // A failed asynchronous save must release the pending slot, otherwise
        // every subsequent save request is rejected without reaching the emulator.
        public void SaveStateFailed()
        {
            lock (stateLock)
            {
                ThrowIfDisposed();
                pendingSaveSlot = -1;
                pendingSaveConsole = null;
                pendingSavePath = null;
                stateConsoleToLoad = stateConsole;
                statePopupDirty = true;
            }
            SignalHost();
        }

        // Called from the emulator thread only after the savestate was written successfully.
        public void SaveStateComplete()
        {
            lock (stateLock)
            {
                ThrowIfDisposed();
                if (pendingSaveSlot < 0 || pendingSaveConsole == null || pendingSavePath == null) return;
                completedStateSaves.Enqueue((pendingSaveSlot, pendingSaveConsole, pendingSavePath));
                pendingSaveSlot = -1;
                pendingSaveConsole = null;
                pendingSavePath = null;
            }
            SignalHost();
        }

        private void EnsureStateConsole()
        {
            lock (stateLock)
                if (stateConsole != null) return;

            // Use the same console selection the library UI persists. This also
            // works when the state popup is used without explicit registration.
            ConsoleLibrary library = new();
            library.Load();
            ConsoleLibrary.ConsoleEntry[] consoles = library.Consoles ?? [];
            string? savedSelection = Settings.GetString("last_selected_console");
            int selected = uint.TryParse(savedSelection, out uint index) && index < (uint)consoles.Length
                ? (int)index : Array.FindIndex(consoles, entry => entry.Enabled);
            if (selected < 0 || !consoles[selected].Enabled) return;

            string name = consoles[selected].Name;
            if (!string.IsNullOrWhiteSpace(name)) SetSaveStateConsole(name);
        }

        private void RequestStateSave(int index)
        {
            EnsureStateConsole();
            string? path = null;
            lock (stateLock)
            {
                if (pendingSaveSlot >= 0) return;
                if (stateConsole != null && stateTitleHash != null)
                {
                    string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", stateConsole, "SaveStates", stateTitleHash);
                    path = Path.Combine(directory, $"Slot{index}.sav");
                    pendingSaveSlot = index;
                    pendingSaveConsole = stateConsole;
                    pendingSavePath = path;
                }
            }

            if (path == null)
            {
                stateDialogOpen = true;
                try { ShowCenteredStateMessage("An active console and game file are required to save a state.", "Save States", 0x30); }
                finally { stateDialogOpen = false; stateOutsideTicks = 0; }
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            }
            catch (Exception ex)
            {
                lock (stateLock)
                {
                    pendingSaveSlot = -1;
                    pendingSaveConsole = null;
                    pendingSavePath = null;
                }
                stateDialogOpen = true;
                try { ShowCenteredStateMessage("Unable to create the save-state directory: " + ex.Message, "Save States", 0x10); }
                finally { stateDialogOpen = false; stateOutsideTicks = 0; }
                return;
            }

            if (SaveStateRequested != null)
                SaveStateRequested(path);
            else if (!CrossThreadCMD.SendState(path, true, GameConsole.ActiveConsole?.DebuggerWindow?.Paused == true))
            {
                lock (stateLock)
                {
                    pendingSaveSlot = -1;
                    pendingSaveConsole = null;
                    pendingSavePath = null;
                }
                ShowStateError("Another emulator command is pending. Try saving again.");
                return;
            }

            if (statePopupHwnd != IntPtr.Zero) InvalidateRect(statePopupHwnd, IntPtr.Zero, false);
        }

        // The save-state popup owns only slot filenames and captions. The emulator
        // continues to own the .sav contents and the existing SaveState/LoadState commands.
        private void ApplyStateSettings()
        {
            string? loadConsole;
            string? loadHash;
            (int Slot, string Console, string Path)[] completed;
            lock (stateLock)
            {
                loadConsole = stateConsoleToLoad;
                loadHash = stateTitleHash;
                stateConsoleToLoad = null;
                completed = completedStateSaves.ToArray();
                completedStateSaves.Clear();
            }

            if (loadConsole != null)
            {
                StateSlot[] loaded = new StateSlot[StateCount];
                if (loadHash != null)
                {
                    string directory = StateDirectory(loadConsole, loadHash);
                    string[] names = ReadSlotNames(directory);
                    bool prune = false;
                    for (int i = 0; i < StateCount; i++)
                    {
                        string path = Path.Combine(directory, $"Slot{i}.sav");
                        bool exists = File.Exists(path);
                        if (!exists && names[i].Length > 0)
                        {
                            names[i] = string.Empty;
                            prune = true;
                        }
                        loaded[i] = new StateSlot
                        {
                            Occupied = exists,
                            FilePath = exists ? path : null,
                            Name = exists ? (names[i].Length > 0 ? names[i] : $"Slot {i}") : string.Empty
                        };
                    }
                    if (prune && !WriteSlotNames(directory, names))
                        ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to update Slots.cfg for " + directory);
                }

                lock (stateLock)
                {
                    if (string.Equals(stateConsole, loadConsole, StringComparison.Ordinal) &&
                        string.Equals(stateTitleHash, loadHash, StringComparison.Ordinal))
                    {
                        Array.Copy(loaded, stateSlots, StateCount);
                        statePopupDirty = true;
                    }
                }
            }

            foreach (var saved in completed)
            {
                string? hash = Path.GetFileName(Path.GetDirectoryName(saved.Path));
                if (string.IsNullOrEmpty(hash) || !File.Exists(saved.Path)) continue;
                string directory = StateDirectory(saved.Console, hash);
                string[] names = ReadSlotNames(directory);
                if (names[saved.Slot].Length == 0) names[saved.Slot] = $"Slot {saved.Slot}";
                if (!WriteSlotNames(directory, names))
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to update Slots.cfg for " + directory);
                    continue;
                }
                lock (stateLock)
                {
                    if (!string.Equals(stateConsole, saved.Console, StringComparison.Ordinal) ||
                        !string.Equals(stateTitleHash, hash, StringComparison.Ordinal)) continue;
                    stateSlots[saved.Slot] = new StateSlot
                    {
                        Occupied = true,
                        FilePath = saved.Path,
                        Name = names[saved.Slot]
                    };
                    if (stateGameFileName.Length != 0)
                        SetQuickPlayIndex(saved.Console, stateGameFileName, saved.Slot);
                    statePopupDirty = true;
                }
            }
        }

        private static string StateDirectory(string console, string hash)
        {
            return Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", console, "SaveStates", hash);
        }

        // The slots were changed elsewhere.
        internal void ReloadStates()
        {
            lock (stateLock)
            {
                stateConsoleToLoad = stateConsole;
                statePopupDirty = true;
            }
            SignalHost();
        }

        internal static string[] ReadSlotNames(string directory)
        {
            string[] names = new string[StateCount];
            Array.Fill(names, string.Empty);
            string path = Path.Combine(directory, "Slots.cfg");
            if (!File.Exists(path)) return names;
            try
            {
                foreach (string line in File.ReadLines(path))
                {
                    int equals = line.IndexOf('=');
                    if (equals < 0) continue;
                    string key = line[..equals].Trim();
                    if (!key.StartsWith("slot", StringComparison.OrdinalIgnoreCase) ||
                        !int.TryParse(key.AsSpan(4), out int index) || index < 0 || index >= StateCount)
                        continue;
                    string value = line[(equals + 1)..].Trim();
                    if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                    {
                        value = value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
                        names[index] = value;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return names;
        }

        private static bool WriteSlotNames(string directory, string[] names)
        {
            string path = Path.Combine(directory, "Slots.cfg");
            string temporary = path + ".tmp";
            try
            {
                Directory.CreateDirectory(directory);
                string[] lines = new string[StateCount + 1];
                int lastSlot = ReadQuickPlayIndex(directory);
                lines[StateCount] = $"lastslot = {lastSlot}";
                for (int i = 0; i < StateCount; i++)
                {
                    string name = names[i].Replace('\r', ' ').Replace('\n', ' ')
                        .Replace("\\", "\\\\").Replace("\"", "\\\"");
                    lines[i] = $"slot{i} = \"{name}\"";
                }
                File.WriteAllLines(temporary, lines, new UTF8Encoding(false));
                File.Move(temporary, path, true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool IsStateFileForGame(string? path, string console, string hash, int slot)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string expected = Path.Combine(StateDirectory(console, hash), $"Slot{slot}.sav");
            return string.Equals(Path.GetFullPath(path), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);
        }

        // The main-menu Quick Play selector uses the same ten-slot file layout.
        public static (int Slot, string Name)[] GetQuickPlaySlots(string console, string fileName)
        {
            string name = Path.GetFileName(fileName);
            if (string.IsNullOrWhiteSpace(name)) return [];
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(name)));
            string directory = StateDirectory(console, hash);
            // Most library titles have never been played. Avoid probing ten
            // individual state files and Slots.cfg in a nonexistent directory.
            if (!Directory.Exists(directory)) return [];
            string[] names = ReadSlotNames(directory);
            List<(int Slot, string Name)> slots = new();
            for (int i = 0; i < StateCount; i++)
                if (File.Exists(Path.Combine(directory, $"Slot{i}.sav")))
                    slots.Add((i, names[i].Length == 0 ? $"Slot {i}" : names[i]));
            return slots.ToArray();
        }

        // A numbered slot's file for a game, whether or not it has been saved yet.
        public static string StateSlotPath(string console, string fileName, int slot)
        {
            if (slot < 0 || slot >= StateCount || string.IsNullOrWhiteSpace(fileName)) return string.Empty;
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(fileName))));
            return Path.Combine(StateDirectory(console, hash), $"Slot{slot}.sav");
        }

        public static string GetQuickPlayPath(string console, string fileName, int slot)
        {
            if (slot < 0 || slot >= StateCount || string.IsNullOrWhiteSpace(fileName)) return string.Empty;
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(fileName))));
            string path = Path.Combine(StateDirectory(console, hash), $"Slot{slot}.sav");
            return File.Exists(path) ? path : string.Empty;
        }

        public static int GetQuickPlayIndex(string console, string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return -1;
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(fileName))));
            return ReadQuickPlayIndex(StateDirectory(console, hash));
        }

        private static int ReadQuickPlayIndex(string directory)
        {
            try
            {
                string path = Path.Combine(directory, "Slots.cfg");
                if (File.Exists(path))
                    foreach (string line in File.ReadLines(path))
                    {
                        int equals = line.IndexOf('=');
                        if (equals < 0 || !line[..equals].Trim().Equals("lastslot", StringComparison.OrdinalIgnoreCase)) continue;
                        if (int.TryParse(line[(equals + 1)..].Trim(), out int index) && index >= 0 && index < StateCount)
                            return index;
                    }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return -1;
        }

        public static bool SetQuickPlayIndex(string console, string fileName, int slot)
        {
            if (slot < 0 || slot >= StateCount || string.IsNullOrWhiteSpace(fileName)) return false;
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(fileName))));
            string directory = StateDirectory(console, hash);
            if (!File.Exists(Path.Combine(directory, $"Slot{slot}.sav"))) return false;
            string path = Path.Combine(directory, "Slots.cfg");
            try
            {
                Directory.CreateDirectory(directory);
                List<string> lines = File.Exists(path) ? new List<string>(File.ReadAllLines(path)) : [];
                lines.RemoveAll(line => line.Split('=')[0].Trim().Equals("lastslot", StringComparison.OrdinalIgnoreCase));
                lines.Add($"lastslot = {slot}");
                File.WriteAllLines(path, lines, new UTF8Encoding(false));
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // Slots are numbered 1 through 10. Null/empty means an unused slot.
        public void SetStateSlot(int slot, string? name)
        {
            if (slot < 1 || slot > StateCount) throw new ArgumentOutOfRangeException(nameof(slot));
            lock (stateLock)
            {
                ThrowIfDisposed();
                stateSlots[slot - 1] = new StateSlot { Occupied = !string.IsNullOrWhiteSpace(name), Name = name == null ? string.Empty : Path.GetFileNameWithoutExtension(name) };
                statePopupDirty = true;
            }
            SignalHost();
        }

        private void CreateStatePopupWindow(IntPtr instance)
        {
            stateWindowProc = StateWindowProc;
            WNDCLASS windowClass = new WNDCLASS();
            windowClass.lpfnWndProc = stateWindowProc;
            windowClass.hInstance = instance;
            windowClass.lpszClassName = "PX86SaveStates_" + Interlocked.Increment(ref windowClassSerial);
            windowClass.hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512);
            if (RegisterClass(ref windowClass) == 0)
                throw new InvalidOperationException("Could not register the save-state window class.");

            statePopupHwnd = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, windowClass.lpszClassName,
                "Save States", WS_POPUP, 0, 0, StatePopupWidth, StatePopupHeight, owner, IntPtr.Zero, instance, IntPtr.Zero);
            if (statePopupHwnd == IntPtr.Zero)
                throw new InvalidOperationException("Could not create the save-state popup.");

            stateFont = CreateFont(-15, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            stateHeadingFont = CreateFont(-16, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            stateAccentBrush = CreateSolidBrush(StateAccent);
            ShowWindow(statePopupHwnd, SW_HIDE);
        }

        private void DestroyStatePopupWindow()
        {
            CancelStateEdit();
            ReleaseStatePaintBuffer();
            if (statePopupHwnd != IntPtr.Zero)
            {
                DestroyWindow(statePopupHwnd);
                statePopupHwnd = IntPtr.Zero;
            }
            if (stateFont != IntPtr.Zero) DeleteObject(stateFont);
            if (stateHeadingFont != IntPtr.Zero) DeleteObject(stateHeadingFont);
            if (stateAccentBrush != IntPtr.Zero) DeleteObject(stateAccentBrush);
            stateFont = IntPtr.Zero;
            stateHeadingFont = IntPtr.Zero;
            stateAccentBrush = IntPtr.Zero;
            statePanelOpen = false;
            stateDockX = int.MinValue;
            stateDockY = int.MinValue;
            stateDockWidth = -1;
            stateDockHeight = -1;
        }

        private void SyncStatePopup()
        {
            if (statePanelOpen) EnsureStateConsole();
            if (statePanelOpen && stateNeedsReloadOnOpen)
            {
                lock (stateLock) stateConsoleToLoad = stateConsole;
                stateNeedsReloadOnOpen = false;
            }
            else if (!statePanelOpen) stateNeedsReloadOnOpen = true;
            ApplyStateSettings();
            if (!statePanelOpen)
            {
                CloseStatePopup();
                return;
            }
            DockStatePopup();
            bool repaint;
            lock (stateLock)
            {
                repaint = statePopupDirty;
                statePopupDirty = false;
            }
            if (repaint && statePopupHwnd != IntPtr.Zero) InvalidateRect(statePopupHwnd, IntPtr.Zero, false);
        }

        private void HideStatePopupWindow()
        {
            if (statePopupHwnd != IntPtr.Zero) ShowWindow(statePopupHwnd, SW_HIDE);
        }

        private void DockStatePopup()
        {
            if (statePopupHwnd == IntPtr.Zero) return;
            if (!statePanelOpen || !visible || owner == IntPtr.Zero || IsIconic(owner) || !GetClientRect(owner, out RECT client))
            {
                HideStatePopupWindow();
                return;
            }

            POINT origin = new POINT { x = client.left, y = client.top };
            if (!ClientToScreen(owner, ref origin))
            {
                HideStatePopupWindow();
                return;
            }

            // The popup stays inside the GS client area, next to the toolbar
            // on either the left or right edge.
            int inset = borderless ? expandedWidth : 0;
            int width = Math.Min(StatePopupWidth, Math.Max(1, client.right - client.left - inset));
            int height = Math.Min(StatePopupHeight, Math.Max(1, client.bottom - client.top));
            int x = dockRight ? origin.x + client.right - client.left - width - inset : origin.x + inset;
            if (x != stateDockX || origin.y != stateDockY || width != stateDockWidth || height != stateDockHeight)
            {
                SetWindowPos(statePopupHwnd, hwnd, x, origin.y, width, height, SWP_NOACTIVATE);
                stateDockX = x;
                stateDockY = origin.y;
                stateDockWidth = width;
                stateDockHeight = height;
            }
            if (!IsWindowVisible(statePopupHwnd)) ShowWindow(statePopupHwnd, SW_SHOWNOACTIVATE);
        }

        private void CloseStatePopup()
        {
            statePanelOpen = false;
            stateNeedsReloadOnOpen = true;
            lock (stateLock) requestedStatePanel = false;
            stateSelectedSlot = -1;
            stateHoveredSlot = -1;
            stateHoveredAction = -1;
            stateOutsideTicks = 0;
            CancelStateEdit();
            HideStatePopupWindow();
        }

        private int StateRowTop(int index)
        {
            return StateHeaderHeight + index * StateRowHeight + (stateSelectedSlot >= 0 && index > stateSelectedSlot ? StateActionHeight : 0);
        }

        private RECT StateActionBounds(int action)
        {
            int y = StateRowTop(stateSelectedSlot) + StateRowHeight + 4;
            if (stateEditHwnd != IntPtr.Zero)
                return action == 0 ? new RECT { left = 211, top = y, right = 257, bottom = y + 30 }
                                   : new RECT { left = 264, top = y, right = 327, bottom = y + 30 };
            int left = 9 + action * 81;
            return new RECT { left = left, top = y, right = left + 76, bottom = y + 30 };
        }

        private int StateRowAt(int x, int y)
        {
            if (x < 0 || x >= StatePopupWidth) return -1;
            for (int i = 0; i < StateCount; i++)
                if (y >= StateRowTop(i) && y < StateRowTop(i) + StateRowHeight) return i;
            return -1;
        }

        private int StateActionAt(int x, int y)
        {
            if (stateSelectedSlot < 0) return -1;
            int count = stateEditHwnd != IntPtr.Zero ? 2 : 4;
            for (int i = 0; i < count; i++)
            {
                RECT bounds = StateActionBounds(i);
                if (x >= bounds.left && x < bounds.right && y >= bounds.top && y < bounds.bottom) return i;
            }
            return -1;
        }

        private IntPtr StateWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
        {
            // The in-place rename field is itself the active modal surface;
            // permit its OK/Cancel controls, but block this popup behind a
            // separate native confirmation while it is on screen.
            if (Volatile.Read(ref Window.ModalDialogDepth) > (stateEditHwnd != IntPtr.Zero ? 1 : 0) &&
                (message == WM_MOUSEACTIVATE ||
                (message >= 0x0100 && message <= 0x0109) ||
                (message >= 0x0200 && message <= 0x020E)))
                return message == WM_MOUSEACTIVATE ? (IntPtr)3 : IntPtr.Zero;

            switch (message)
            {
                case WM_MOUSEACTIVATE:
                    return (IntPtr)3;
                case WM_MOUSEMOVE:
                    int moveX = (short)(lParam.ToInt64() & 0xFFFF);
                    int moveY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    int row = StateRowAt(moveX, moveY);
                    // Hovering a slot highlights and expands it immediately.
                    // Keep it expanded while crossing its action-button row.
                    bool changedSelection = row >= 0 && row != stateSelectedSlot && stateEditHwnd == IntPtr.Zero;
                    if (changedSelection)
                        stateSelectedSlot = row;
                    int action = StateActionAt(moveX, moveY);
                    if (changedSelection || row != stateHoveredSlot || action != stateHoveredAction)
                    {
                        stateHoveredSlot = row;
                        stateHoveredAction = action;
                        InvalidateRect(window, IntPtr.Zero, false);
                        RedrawWindow(window, IntPtr.Zero, IntPtr.Zero, RDW_UPDATENOW);
                    }
                    return IntPtr.Zero;
                case WM_LBUTTONUP:
                    HandleStateClick((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF));
                    return IntPtr.Zero;
                case WM_PAINT:
                    PaintStates();
                    return IntPtr.Zero;
                case WM_ERASEBKGND:
                    return (IntPtr)1;
                case WM_CTLCOLOREDIT:
                    SetBkColor(wParam, ColorHighlight);
                    SetTextColor(wParam, ColorForeground);
                    return hoverBrush;
                case 0x0010: // WM_CLOSE: hide the dropdown, don't destroy the reusable HWND.
                    CloseStatePopup();
                    return IntPtr.Zero;
                case WM_DESTROY:
                    return IntPtr.Zero;
            }
            return DefWindowProc(window, message, wParam, lParam);
        }

        private void PaintStates()
        {
            IntPtr dc = BeginPaint(statePopupHwnd, out PAINTSTRUCT paint);
            if (dc == IntPtr.Zero) return;
            GetClientRect(statePopupHwnd, out RECT area);
            IntPtr buffer = EnsureStatePaintBuffer(dc, area.right - area.left, area.bottom - area.top);
            IntPtr target = buffer != IntPtr.Zero ? buffer : dc;
            FillRect(target, ref area, backgroundBrush);
            SetBkMode(target, 1);

            RECT heading = new RECT { left = 12, top = 4, right = area.right - 12, bottom = 31 };
            SelectObject(target, stateHeadingFont);
            SetTextColor(target, ColorForeground);
            DrawText(target, "SAVE STATES", -1, ref heading, DT_VCENTER | DT_SINGLELINE);
            RECT divider = new RECT { left = 8, top = 33, right = area.right - 8, bottom = 34 };
            FillRect(target, ref divider, stateAccentBrush);

            SelectObject(target, stateFont);
            for (int i = 0; i < StateCount; i++)
            {
                int y = StateRowTop(i);
                RECT row = new RECT { left = 7, top = y, right = area.right - 7, bottom = y + StateRowHeight - 1 };
                if (i == stateSelectedSlot || i == stateHoveredSlot) FillRect(target, ref row, hoverBrush);
                StateSlot slot;
                lock (stateLock) slot = stateSlots[i];
                string name = slot.Occupied ? (string.IsNullOrWhiteSpace(slot.Name) ? "Saved State" : slot.Name) : "<empty>";
                RECT caption = new RECT { left = 16, top = y + 3, right = area.right - 16, bottom = y + StateRowHeight - 3 };
                SetTextColor(target, i == stateSelectedSlot ? StateAccent : (slot.Occupied ? ColorForeground : ColorMuted));
                HostText.Draw(target, "Slot " + (i + 1) + ":  " + (stateEditHwnd != IntPtr.Zero && i == stateSelectedSlot ? string.Empty : name),
                    caption.left, caption.top, caption.right, caption.bottom, HostText.Align.Left);
            }

            if (stateSelectedSlot >= 0)
            {
                StateSlot slot;
                lock (stateLock) slot = stateSlots[stateSelectedSlot];
                string[] labels = stateEditHwnd != IntPtr.Zero ? ["OK", "Cancel"] : ["Load", pendingSaveSlot == stateSelectedSlot ? "Saving..." : "Save", "Edit", "Delete"];
                for (int i = 0; i < labels.Length; i++)
                {
                    RECT button = StateActionBounds(i);
                    bool enabled = stateEditHwnd != IntPtr.Zero || (pendingSaveSlot < 0 && (i == 1 || slot.Occupied));
                    if (i == stateHoveredAction && enabled) FillRect(target, ref button, hoverBrush);
                    SetTextColor(target, enabled ? (i == stateHoveredAction ? StateAccent : ColorForeground) : StateDisabled);
                    DrawText(target, labels[i], -1, ref button, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
                }
            }
            if (buffer != IntPtr.Zero)
            {
                RECT dirty = paint.rcPaint;
                if (dirty.right > dirty.left && dirty.bottom > dirty.top)
                    BitBlt(dc, dirty.left, dirty.top, dirty.right - dirty.left, dirty.bottom - dirty.top, buffer, dirty.left, dirty.top, 0x00CC0020);
            }
            EndPaint(statePopupHwnd, ref paint);
        }

        private IntPtr EnsureStatePaintBuffer(IntPtr dc, int width, int height)
        {
            if (statePaintBuffer != IntPtr.Zero && statePaintWidth == width && statePaintHeight == height) return statePaintBuffer;
            ReleaseStatePaintBuffer();
            if (width <= 0 || height <= 0) return IntPtr.Zero;

            statePaintBuffer = CreateCompatibleDC(dc);
            if (statePaintBuffer == IntPtr.Zero) return IntPtr.Zero;
            statePaintBitmap = CreateCompatibleBitmap(dc, width, height);
            if (statePaintBitmap == IntPtr.Zero)
            {
                ReleaseStatePaintBuffer();
                return IntPtr.Zero;
            }

            statePaintPrevious = SelectObject(statePaintBuffer, statePaintBitmap);
            statePaintWidth = width;
            statePaintHeight = height;
            return statePaintBuffer;
        }

        private void ReleaseStatePaintBuffer()
        {
            if (statePaintBuffer != IntPtr.Zero && statePaintPrevious != IntPtr.Zero) SelectObject(statePaintBuffer, statePaintPrevious);
            if (statePaintBitmap != IntPtr.Zero) DeleteObject(statePaintBitmap);
            if (statePaintBuffer != IntPtr.Zero) DeleteDC(statePaintBuffer);
            statePaintBuffer = IntPtr.Zero;
            statePaintBitmap = IntPtr.Zero;
            statePaintPrevious = IntPtr.Zero;
            statePaintWidth = 0;
            statePaintHeight = 0;
        }

        private void HandleStateClick(int x, int y)
        {
            int row = StateRowAt(x, y);
            if (row >= 0)
            {
                if (row != stateSelectedSlot) CancelStateEdit();
                stateSelectedSlot = row;
                if (stateSlots[row].Occupied && stateConsole != null && stateGameFileName.Length != 0)
                    SetQuickPlayIndex(stateConsole, stateGameFileName, row);
                InvalidateRect(statePopupHwnd, IntPtr.Zero, false);
                RedrawWindow(statePopupHwnd, IntPtr.Zero, IntPtr.Zero, RDW_UPDATENOW);
                return;
            }

            int action = StateActionAt(x, y);
            if (action < 0 || stateSelectedSlot < 0) return;
            if (pendingSaveSlot >= 0) return;
            int slotNumber = stateSelectedSlot + 1;
            if (stateEditHwnd != IntPtr.Zero)
            {
                if (action == 0) CommitStateEdit();
                else CancelStateEdit();
                InvalidateRect(statePopupHwnd, IntPtr.Zero, false);
                return;
            }

            StateSlot slot;
            lock (stateLock) slot = stateSlots[stateSelectedSlot];
            switch (action)
            {
                case 0:
                    if (slot.Occupied) RequestStateLoad(stateSelectedSlot);
                    break;
                case 1:
                    if (!slot.Occupied || ConfirmStateAction("Are you sure you wish to overwrite Slot " + slotNumber + "?"))
                        RequestStateSave(stateSelectedSlot);
                    break;
                case 2:
                    if (slot.Occupied) BeginStateEdit(slot.Name);
                    break;
                case 3:
                    if (slot.Occupied && ConfirmStateAction("Are you sure?"))
                        DeleteStateSlot(stateSelectedSlot);
                    break;
            }
        }

        private bool ConfirmStateAction(string question)
        {
            stateDialogOpen = true;
            try { return ShowCenteredStateMessage(question, "PX86 Save States", MB_YESNO | MB_ICONQUESTION) == IDYES; }
            finally { stateDialogOpen = false; stateOutsideTicks = 0; }
        }

        private void ShowStateError(string message)
        {
            stateDialogOpen = true;
            try { ShowCenteredStateMessage(message, "PX86 Save States", 0x10); }
            finally { stateDialogOpen = false; stateOutsideTicks = 0; }
        }

        private void RequestStateLoad(int index)
        {
            StateSlot slot;
            string? console;
            string? hash;
            lock (stateLock)
            {
                slot = stateSlots[index];
                console = stateConsole;
                hash = stateTitleHash;
            }

            if (console == null || hash == null || !IsStateFileForGame(slot.FilePath, console, hash, index))
            {
                ShowStateError("This slot does not contain a valid state file for the active game.");
                return;
            }

            if (!File.Exists(slot.FilePath))
            {
                bool pruned = RemoveStateRecord(index, slot.FilePath!, console, hash);
                ShowStateError(pruned ? "The state file no longer exists. Its slot entry has been cleared in Slots.cfg." :
                    "The state file no longer exists, and Slots.cfg could not be updated.");
                return;
            }

            if (!CrossThreadCMD.SendState(slot.FilePath!, false, GameConsole.ActiveConsole?.DebuggerWindow?.Paused == true))
            {
                ShowStateError("Another emulator command is pending. Try loading again.");
                return;
            }
            LoadStateRequested?.Invoke(index + 1);
        }

        private void DeleteStateSlot(int index)
        {
            StateSlot slot;
            string? console;
            string? hash;
            lock (stateLock)
            {
                slot = stateSlots[index];
                console = stateConsole;
                hash = stateTitleHash;
            }

            if (console == null || hash == null || !IsStateFileForGame(slot.FilePath, console, hash, index))
            {
                ShowStateError("This slot does not contain a valid state file for the active game.");
                return;
            }

            try { File.Delete(slot.FilePath!); }
            catch (Exception ex)
            {
                ShowStateError("Unable to delete the state file: " + ex.Message);
                return;
            }

            if (!RemoveStateRecord(index, slot.FilePath!, console, hash))
            {
                ShowStateError("The file was deleted, but Slots.cfg could not be updated.");
                return;
            }
            DeleteStateRequested?.Invoke(index + 1);
        }

        private bool RemoveStateRecord(int index, string path, string console, string hash)
        {
            string directory = StateDirectory(console, hash);
            string[] names = ReadSlotNames(directory);
            names[index] = string.Empty;
            if (!WriteSlotNames(directory, names)) return false;

            lock (stateLock)
            {
                if (string.Equals(stateConsole, console, StringComparison.Ordinal) &&
                    string.Equals(stateTitleHash, hash, StringComparison.Ordinal) &&
                    string.Equals(stateSlots[index].FilePath, path, StringComparison.OrdinalIgnoreCase))
                {
                    stateSlots[index] = default;
                    statePopupDirty = true;
                }
            }
            if (statePopupHwnd != IntPtr.Zero) InvalidateRect(statePopupHwnd, IntPtr.Zero, false);
            return true;
        }

        private void BeginStateEdit(string name)
        {
            CancelStateEdit();
            int y = StateRowTop(stateSelectedSlot) + 5;
            stateEditHwnd = CreateWindowEx(0, "EDIT", name ?? string.Empty, WS_CHILD | WS_VISIBLE | ES_AUTOHSCROLL,
                91, y, 226, 23, statePopupHwnd, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
            if (stateEditHwnd != IntPtr.Zero)
            {
                Interlocked.Increment(ref Window.ModalDialogDepth);
                stateDialogOpen = true;
                SendMessage(stateEditHwnd, WM_SETFONT, stateFont, (IntPtr)1);
                SendMessage(stateEditHwnd, EM_LIMITTEXT, (IntPtr)120, IntPtr.Zero);
                SetFocus(stateEditHwnd);
                SendMessage(stateEditHwnd, 0x00B1, IntPtr.Zero, (IntPtr)(-1)); // EM_SETSEL
            }
            InvalidateRect(statePopupHwnd, IntPtr.Zero, false);
        }

        private void CommitStateEdit()
        {
            if (stateEditHwnd == IntPtr.Zero || stateSelectedSlot < 0) return;
            StringBuilder buffer = new StringBuilder(Math.Min(256, GetWindowTextLength(stateEditHwnd) + 1));
            GetWindowText(stateEditHwnd, buffer, buffer.Capacity);
            string name = buffer.ToString().Trim();
            if (name.Length > 0)
            {
                name = name.Replace('\r', ' ').Replace('\n', ' ');
                string? console;
                string? hash;
                lock (stateLock)
                {
                    console = stateConsole;
                    hash = stateTitleHash;
                }
                if (console != null && hash != null)
                {
                    string directory = StateDirectory(console, hash);
                    string[] names = ReadSlotNames(directory);
                    names[stateSelectedSlot] = name;
                    if (!WriteSlotNames(directory, names))
                    {
                        ShowStateError("Unable to update Slots.cfg.");
                        CancelStateEdit();
                        return;
                    }
                    lock (stateLock)
                    {
                        StateSlot slot = stateSlots[stateSelectedSlot];
                        slot.Name = name;
                        stateSlots[stateSelectedSlot] = slot;
                    }
                    RenameStateRequested?.Invoke(stateSelectedSlot + 1, name);
                }
            }
            CancelStateEdit();
        }

        private void CancelStateEdit()
        {
            if (stateEditHwnd == IntPtr.Zero) return;
            DestroyWindow(stateEditHwnd);
            stateEditHwnd = IntPtr.Zero;
            Interlocked.Decrement(ref Window.ModalDialogDepth);
            stateDialogOpen = false;
            stateOutsideTicks = 0;
            if (owner != IntPtr.Zero) SetFocus(owner);
        }

        private const int StateWH_CBT = 5;
        private const int StateHCBT_ACTIVATE = 5;
        private const uint StateSWP_NOSIZE = 0x0001;
        private delegate IntPtr StateDialogHook(int code, IntPtr dialog, IntPtr data);

        // Match PX86's existing centered exit confirmation: MessageBox itself
        // has no owner-center flag, so position it on activation and unhook.
        private int ShowCenteredStateMessage(string message, string caption, uint flags)
        {
            IntPtr hook = IntPtr.Zero;
            StateDialogHook position = (code, dialog, data) =>
            {
                if (code == StateHCBT_ACTIVATE && owner != IntPtr.Zero &&
                    GetWindowRect(owner, out RECT parent) && GetWindowRect(dialog, out RECT child))
                {
                    int x = parent.left + ((parent.right - parent.left) - (child.right - child.left)) / 2;
                    int y = parent.top + ((parent.bottom - parent.top) - (child.bottom - child.top)) / 2;
                    SetWindowPos(dialog, IntPtr.Zero, x, y, 0, 0, StateSWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                return CallNextStateHook(hook, code, dialog, data);
            };
            hook = SetStateWindowHook(StateWH_CBT, position, IntPtr.Zero, GetCurrentThreadId());
            Interlocked.Increment(ref Window.ModalDialogDepth);
            try { return MessageBox(owner != IntPtr.Zero ? owner : statePopupHwnd, message, caption, flags); }
            finally
            {
                Interlocked.Decrement(ref Window.ModalDialogDepth);
                if (hook != IntPtr.Zero) UnhookStateWindowHook(hook);
                GC.KeepAlive(position);
                // Do not change hovered/selected state while the dialog is visible.
                if (statePopupHwnd != IntPtr.Zero) InvalidateRect(statePopupHwnd, IntPtr.Zero, false);
            }
        }

        [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
        private static extern IntPtr SetStateWindowHook(int kind, StateDialogHook callback, IntPtr module, uint threadId);
        [DllImport("user32.dll", EntryPoint = "UnhookWindowsHookEx")]
        private static extern bool UnhookStateWindowHook(IntPtr hook);
        [DllImport("user32.dll", EntryPoint = "CallNextHookEx")]
        private static extern IntPtr CallNextStateHook(IntPtr hook, int code, IntPtr window, IntPtr data);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBox(IntPtr owner, string text, string caption, uint type);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr window);

        [DllImport("gdi32.dll")]
        private static extern uint SetBkColor(IntPtr dc, uint color);
    }
}
