using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using PX86.Grpc;

namespace PX86
{
    // What the toolbar saves and loads: states, memory and pictures. The save states have their own panel in this window.
    internal sealed partial class DebuggerWindow
    {
        private bool statesBusy, statesAskDelete;
        private int statesAsked = -1;
        private List<Cdp.StateView> states = new();
        private const int StateRow = 34, StatesWidth = 560;

        private void ReadStates()
        {
            try { states = Cdp.States(); }
            catch (RpcError error) { states = new(); status = error.Message; }
        }

        private void LayoutStates()
        {
            PlacePopup(StatesWidth, states.Count * StateRow + 78, 20, statesBusy ? "Working" : "Save States");
            PopupButton(StatesWidth - 82, states.Count * StateRow + 42, 68, "Close", ClosePopup);
            (int x, int y) = (popupAt.left, popupAt.top);
            for (int i = 0; i < states.Count; i++)
            {
                int slot = i, top = y + 38 + i * StateRow;
                Cdp.StateView state = states[i];
                bool asked = statesAsked == slot, used = state.Saved != null;
                popupControls.Add(new(Look.Text, Rect(x + 14, top, 70, 30), $"Slot {slot + 1}", asked, null));
                string says = asked ? statesAskDelete ? "Delete this state?" : "Replace this state?" :
                    !used ? "Empty" : (state.Name.Length == 0 ? "" : state.Name + "   ") + state.Saved!.Value.ToString("g");
                popupControls.Add(new(Look.Text, Rect(x + 80, top, StatesWidth - 80 - 232, 30), says, asked, null));
                if (asked)
                {
                    bool delete = statesAskDelete;
                    Add(1, "Yes", () => { if (delete) DeleteState(slot); else TransferState(true, slot); });
                    Add(2, "No", () => { statesAsked = -1; Refresh(true); });
                    continue;
                }
                Add(0, "Load", used ? () => TransferState(false, slot) : null);
                Add(1, "Save", used ? () => Ask(slot, false) : () => TransferState(true, slot));
                Add(2, "Delete", used ? () => Ask(slot, true) : null);

                void Add(int at, string name, Action? act) =>
                    popupControls.Add(new(Look.Button, Rect(x + StatesWidth - 226 + at * 72, top, 68, 29), name, false, statesBusy ? null : act));
            }
        }

        private void Ask(int slot, bool delete)
        {
            (statesAsked, statesAskDelete) = (slot, delete);
            Refresh(true);
        }

        private void TransferState(bool save, int slot)
        {
            statesAsked = -1;
            statesBusy = true;
            bool done = false;
            Background(async () => { await Cdp.TransferSlot(save, slot); done = true; }, () =>
            {
                statesBusy = false;
                if (!done) return;
                status = save ? $"Saved to slot {slot + 1}." : $"Slot {slot + 1} loaded.";
                if (save) GameConsole.ActiveConsole?.SidePanel.ReloadStates();
                else if (popup == Popup.States) ClosePopup();
            });
            Refresh(true);
        }

        private void DeleteState(int slot)
        {
            statesAsked = -1;
            if (Attempt(() => Cdp.DeleteSlot(slot)))
            {
                GameConsole.ActiveConsole?.SidePanel.ReloadStates();
                status = $"Slot {slot + 1} deleted.";
            }
            Refresh(true);
        }

        private void PaintStateLines(IntPtr dc)
        {
            for (int i = 0; i <= states.Count; i++)
                Fill(dc, popupAt.left + 8, popupAt.top + 36 + i * StateRow, StatesWidth - 16, 1, divider);
        }

        private static string DumpFolder() =>
            Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName(), "MemoryDumps");

        private static string ConsoleName() =>
            GameConsole.ActiveConsole?.SidePanel.SaveStateConsoleName is { Length: > 0 } name ? name : throw RpcError.Unavailable();

        private static string FileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '-');
            return name;
        }

        // Says where a file went, or why it did not.
        private void Save(Func<Task<string>> work)
        {
            string saved = "";
            status = "Saving";
            Background(async () =>
            {
                try { saved = await work(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw RpcError.Unavailable(error.Message); }
            }, () => { if (saved.Length != 0) status = "Saved: " + saved; });
        }

        // Every memory the console can write, a file each.
        private void DumpMemory() => Save(() =>
        {
            string folder = Path.Combine(DumpFolder(), DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
            Directory.CreateDirectory(folder);
            Cdp.CopyMemories((name, bytes) =>
            {
                using FileStream file = File.Create(Path.Combine(folder, FileName(name) + ".bin"));
                file.Write(bytes.Span);
            });
            return Task.FromResult(folder);
        });

        private bool CanDumpSelection => group == 0 && cursorSet && (uint)memoryRegion < (uint)regions.Length;

        private void DumpSelection()
        {
            if (!CanDumpSelection) return;
            CommitPending();
            var (from, to) = SelectedRange();
            uint start = unchecked(regions[memoryRegion].Start + from), end = unchecked(regions[memoryRegion].Start + to);
            string name = $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{FileName(regions[memoryRegion].Name)}_{start:X8}-{end:X8}.bin";
            byte[] bytes = ReadRegion(from, (int)(to - from + 1));
            Save(() =>
            {
                string folder = DumpFolder();
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, name);
                File.WriteAllBytes(path, bytes);
                return Task.FromResult(path);
            });
        }

        // The next picture of a running game; of a paused one, the picture its window shows.
        private void CaptureFrame()
        {
            string path = "";
            byte[]? shown = null;
            bool paused = pause != null;
            if (!Attempt(() =>
            {
                path = SidePanel.NewScreenshotPath(ConsoleName());
                if (paused) shown = ShownPicture();
            })) return;
            Save(async () =>
            {
                byte[] png = shown ?? await Cdp.CapturePicture();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, png);
                return path;
            });
        }

        private byte[] ShownPicture()
        {
            if (IsIconic(owner) || !GetClientRect(owner, out RECT client) || client.right <= 0 || client.bottom <= 0)
                throw RpcError.Unavailable("The game window is not shown.");
            int width = client.right, height = client.bottom;
            BITMAPINFO info = new() { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
            IntPtr dc = CreateCompatibleDC(IntPtr.Zero), bitmap = CreateDIBSection(dc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
            try
            {
                if (dc == IntPtr.Zero || bitmap == IntPtr.Zero) throw RpcError.Unavailable("There is no memory for the picture.");
                IntPtr former = SelectObject(dc, bitmap);
                bool drawn = PrintWindow(owner, dc, 3); // the client area, as composed
                GdiFlush();
                SelectObject(dc, former);
                if (!drawn) throw RpcError.Unavailable("The game window could not be read.");
                byte[] rgba = new byte[width * height * 4];
                Marshal.Copy(bits, rgba, 0, rgba.Length);
                for (int i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 2], rgba[i + 3]) = (rgba[i + 2], rgba[i], 255);
                return Cdp.Png(rgba, (uint)width, (uint)height);
            }
            finally
            {
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                if (dc != IntPtr.Zero) DeleteDC(dc);
            }
        }

        private void RecordFrame()
        {
            status = "Recording single frames is not available yet.";
            Refresh(true);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public int Size, Width, Height;
            public short Planes, Bits;
            public int Compression, SizeImage, XPels, YPels, Used, Important, Colors;
        }
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    }
}
