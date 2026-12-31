using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using PX86.Grpc;
using V1 = ConsoleDebug.V1;

namespace PX86
{
    // PX86 owns the window; processor reads and writes remain with each emulator's debugger, and
    // breakpoints, stepping and searches with the services remote debuggers use too (Cdp).
    // Here: the window, its refresh and drawing, the registers and scrolling.
    internal sealed partial class DebuggerWindow : IDisposable
    {
        private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint WM_PAINT = 0x000F, WM_CLOSE = 0x0010, WM_SIZE = 0x0005, WM_TIMER = 0x0113, WM_GETMINMAXINFO = 0x0024;
        private const uint WM_ERASEBKGND = 0x0014, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_RBUTTONDOWN = 0x0204;
        private const uint WM_LBUTTONDBLCLK = 0x0203, WM_MOUSEMOVE = 0x0200, WM_MOUSEWHEEL = 0x020A;
        private const uint WM_KEYDOWN = 0x0100, WM_CHAR = 0x0102, WM_SYSKEYDOWN = 0x0104, WM_CAPTURECHANGED = 0x0215, WM_MOUSELEAVE = 0x02A3;
        private const uint WM_POSTED = 0x8001;
        private const int DT_LEFT = 0, DT_CENTER = 1, DT_VCENTER = 4, DT_SINGLELINE = 32, DT_NOPREFIX = 0x0800;
        private const int TRANSPARENT = 1, SW_HIDE = 0, SW_SHOW = 5;
        private const int RowHeight = 22, ScrollWidth = 15, StatusHeight = 28;
        private const int SmallestWidth = 660, SmallestHeight = 460;
        private const int SubTabTop = 96, SubTabRowHeight = 29;
        private int SubTabBottom => SubTabTop + SubTabRowHeight * subTabRows;
        private int ModeTop => SubTabBottom + 3;
        private int ProcessorContentTop => SubTabBottom + 36;
        private const uint ColorBackground = 0x001A1918, ColorSurface = 0x00292725;
        private const uint ColorSelected = 0x00433427, ColorText = 0x00EFEDEA;
        private const uint ColorMuted = 0x00A6A19B, ColorAccent = 0x00D6AF6B;
        private const uint ColorLine = 0x00383330, ColorChanged = 0x0066B8F0, ColorOff = 0x00686360;
        private const uint ColorBreakpointPause = 0x004B4BDD, ColorBreakpointTrace = 0x00409C45;
        private static int classSerial;
        private readonly Action onHidden;
        private readonly IntPtr owner;
        private readonly NativeProc proc;
        private IntPtr hwnd, measure, uiFont, subTabFont, monoFont, smallGlyphFont, background, surface, selected, divider, accent, breakpointPause, breakpointTrace, changedBrush, separator;
        private bool visible, settingsVisible;
        // 0 memory, 1 breakpoints, 2 processors, 3 search
        private int group, memoryRegion, processor, viewMode, refreshInterval = 250;
        private int textOffset, paintedWidth = 900, paintedHeight = 650;
        private int subTabRows;
        private RECT[] subTabRects = [];
        private int monoWidth = 9, memoryRowBytes = 16;
        private uint memoryOffset;
        private readonly List<string> lines = new();
        private readonly List<uint> lineOffsets = new();
        private readonly List<int> lineWidths = new();
        private readonly List<(string Name, string Value)> registers = new();
        private readonly List<string> registerFamilies = new();
        private readonly List<RegisterCell> registerCells = new();
        private readonly List<(string Name, int X, int Row)> registerHeadings = new();
        private int registerTotalRows, selectedRegister = -1, editRegister;
        private int processorPaneLeft;
        private ulong processorPC;
        private ulong processorAssemblyAddress = ulong.MaxValue;
        // trackCpu is the check box. Without it the page only goes to the PC once, when asked to or at a stop.
        private bool processorHasPC, processorAssemblyFollowPC = true, trackCpu = true;
        private long processorAssemblyManualScrollUntil;
        private readonly List<string> processorAssemblyLines = new();
        private readonly List<ulong> processorAssemblyAddresses = new();
        private int MemoryTextX => 17 + monoWidth + 3;
        private int MemoryAsciiStartChar => 12 + memoryRowBytes * 3;

        private sealed class RegisterCell
        {
            public int Index, X, Row, ValueX, ValueWidth, Width;
        }
        private (string Name, uint Start, int Length, int Processor)[] regions = [];
        private int[] memoryTabRegions = [];
        private List<(string Space, ulong Offset, ulong Length, uint Start)> places = new();
        private string[] processors = [];
        private bool scrollDragging, trackingMouse, suppressChar;
        private int hoverX = -1, hoverY = -1, scrollGrab;
        private string status = string.Empty;

        public bool Visible => visible;
        public DebuggerWindow(IntPtr owner, Action onHidden)
        {
            this.onHidden = onHidden;
            this.owner = owner;
            proc = WndProc;
            WNDCLASS wc = new WNDCLASS
            {
                style = 0x0008, // CS_DBLCLKS: double-click edits a field.
                lpfnWndProc = proc,
                hInstance = GetModuleHandle(null),
                lpszClassName = "PX86Debugger_" + System.Threading.Interlocked.Increment(ref classSerial),
                hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512)
            };
            if (RegisterClass(ref wc) == 0) return;
            hwnd = CreateWindowEx(WS_EX_TOOLWINDOW, wc.lpszClassName, "PX86 Debugger", WS_OVERLAPPEDWINDOW,
                unchecked((int)0x80000000), unchecked((int)0x80000000), 1080, 780,
                owner, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) return;
            int dark = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
            uiFont = CreateFont(-17, 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            subTabFont = CreateFont(-13, 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            monoFont = CreateFont(-16, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, "Consolas");
            smallGlyphFont = CreateFont(-12, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe MDL2 Assets");
            measure = CreateCompatibleDC(IntPtr.Zero);
            monoWidth = Math.Max(1, TextWidth("0", monoFont));
            background = CreateSolidBrush(ColorBackground);
            surface = CreateSolidBrush(ColorSurface);
            selected = CreateSolidBrush(ColorSelected);
            divider = CreateSolidBrush(ColorLine);
            separator = CreateSolidBrush(ColorOff);
            accent = CreateSolidBrush(ColorAccent);
            breakpointPause = CreateSolidBrush(ColorBreakpointPause);
            breakpointTrace = CreateSolidBrush(ColorBreakpointTrace);
            changedBrush = CreateSolidBrush(ColorChanged);
            LoadHotkeys();
            uint stored = Settings.GetU32("debugger_refresh_ms");
            if (stored >= 100 && stored <= 5000) refreshInterval = (int)stored;
        }

        public void Show()
        {
            if (hwnd == IntPtr.Zero || visible) return;
            visible = true;
            memoryRegion = -1;
            memoryOffset = 0;
            processor = viewMode = 0;
            hoverX = hoverY = -1; trackingMouse = false;
            settingsVisible = false;
            popup = Popup.None;
            hotkeyAsked = Icon.None;
            cursorSet = false;
            status = string.Empty;
            ResetView(group);
            ShowWindow(hwnd, SW_SHOW);
            Refresh(true);
        }

        public void RefreshAfterAction() => Refresh(true);

        public void Hide()
        {
            if (!visible) return;
            LeaveEdit();
            CommitPending();
            visible = false;
            KillTimer(hwnd, (UIntPtr)1);
            if (GetCapture() == hwnd) ReleaseCapture();
            ResetView(group);
            ClearRows();
            menu.Clear(); controls.Clear(); points.Clear(); entries.Clear(); findRows.Clear(); undo.Clear(); registerStops.Clear();
            pause = null;
            regions = []; memoryTabRegions = []; processors = [];
            ShowWindow(hwnd, SW_HIDE);
            onHidden();
        }

        private void ClearRows()
        {
            lines.Clear(); lineOffsets.Clear(); lineWidths.Clear(); lineCode.Clear(); lineMarkers.Clear();
            registers.Clear(); registerFamilies.Clear(); registerCells.Clear(); registerHeadings.Clear(); registerTotalRows = 0;
        }

        // Another view, from its start.
        private void ResetView(int next)
        {
            edit = Edit.None;
            group = next;
            textOffset = 0; selectedRegister = -1;
            memorySelecting = scrollDragging = editMouseSelecting = false;
            processorAssemblyFollowPC = true; processorAssemblyAddress = ulong.MaxValue; processorAssemblyManualScrollUntil = 0; codeHasSelection = false;
            processorAssemblyLines.Clear(); processorAssemblyAddresses.Clear();
        }

        private void SetGroup(int next)
        {
            LeaveEdit();
            CommitPending();
            ResetView(next);
            Refresh(true);
        }

        private void SelectSubTab(int index)
        {
            CommitPending();
            if (group == 0)
            {
                if (memoryRegion == memoryTabRegions[index]) return;
                memoryRegion = memoryTabRegions[index];
                memoryOffset = 0;
                cursorSet = false;
            }
            else { ResetView(2); processor = index; }
            Refresh(true);
        }

        private int DataTop => group switch { 0 => ModeTop + 51, 2 => ProcessorContentTop, _ => panelBottom + 24 };
        // Each instruction/register row keeps a fixed height as the window resizes.
        private int DataHeight => Math.Max(1, paintedHeight - DataTop - StatusHeight - 3);
        private int AvailableRows => Math.Max(1, DataHeight / RowHeight);
        private int DataBottom => Math.Min(paintedHeight, DataTop + AvailableRows * RowHeight);
        private int RowTop(int row) => DataTop + row * RowHeight;
        private int RowBottom(int row) => Math.Min(paintedHeight, RowTop(row) + RowHeight);
        private int RowAt(int y) => Math.Clamp((y - DataTop) / RowHeight, 0, AvailableRows - 1);
        private int TotalRows => group switch
        {
            0 => (int)((RegionLength + (long)RowBytes - 1) / RowBytes), 1 => entries.Count, 2 => registerTotalRows, _ => (int)Math.Min(findTotal, int.MaxValue)
        };
        private int AlignedStep => viewMode switch { 2 => 2, 3 => 4, 4 => 8, _ => 1 };

        // The PS2 and GBA adapters supply the instruction's bytes in increasing address order.
        // Assembly displays the decoded instruction value, not the raw byte sequence.
        private static bool AssemblyNumericValue(int count) =>
            GameConsole.ActiveType is Consoles.PS1 or Consoles.PS2 or Consoles.GBA or Consoles.NDS or Consoles.Dreamcast && (count is 2 or 4);

        private static string FormatAssemblyValue(byte[] bytes, int offset, int count)
        {
            if (!AssemblyNumericValue(count)) return Convert.ToHexString(bytes, offset, count);
            uint value = bytes[offset] | (uint)bytes[offset + 1] << 8;
            if (count == 4) value |= (uint)bytes[offset + 2] << 16 | (uint)bytes[offset + 3] << 24;
            return value.ToString(count == 4 ? "X8" : "X4");
        }

        private string FormatAlignedValue(byte[] bytes, int offset, int count)
        {
            if (regionBigEndian || count == 1) return Convert.ToHexString(bytes, offset, count);
            StringBuilder value = new StringBuilder(count * 2);
            for (int i = count - 1; i >= 0; i--) value.Append(bytes[offset + i].ToString("X2"));
            return value.ToString();
        }
        private static bool IsCpuRegisterRegion(string name) => name is
            "CPU Registers" or "EE Registers" or "IOP Registers" or "VU0 Registers" or "VU1 Registers" or
            "S-CPU Registers" or "SMP Registers" or "GSU Registers" or "SH4 Registers" or "ARM7 Registers" or "R3000A Registers" or "GTE Registers";

        // Display priority only. The integer stored in memoryTabRegions always remains the
        // original backend index used by ReadMemory, WriteMemory and the breakpoint margin.
        private static int MemoryTabPriority(string name)
        {
            if (name is "Main RAM" or "EE RAM" or "RDRAM" or "WRAM" or "EWRAM") return 0;
            if (name is "IOP RAM" or "IWRAM") return 1;
            if (name is "HRAM" or "ARAM") return 2;
            if (name.Contains("Scratchpad", StringComparison.OrdinalIgnoreCase)) return 10;
            if (name is "VRAM" or "GS Local" or "SPU2 RAM" or "RSP DMEM" or "RSP IMEM") return 20;
            if (name.Contains("GS", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("HW", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Registers", StringComparison.OrdinalIgnoreCase)) return 30;
            if (name.Contains("ROM", StringComparison.OrdinalIgnoreCase) || name == "BIOS") return 60;
            if (name.Contains("HLE", StringComparison.OrdinalIgnoreCase)) return 90;
            if (name.Contains("Expansion", StringComparison.OrdinalIgnoreCase)) return 100;
            return 40;
        }

        private void Refresh(bool resetTimer)
        {
            if (!visible) return;
            if (resetTimer)
            {
                KillTimer(hwnd, (UIntPtr)1);
                SetTimer(hwnd, (UIntPtr)1, (uint)refreshInterval, IntPtr.Zero);
            }
            GetClientRect(hwnd, out RECT client);
            paintedWidth = Math.Max(1, client.right);
            paintedHeight = Math.Max(1, client.bottom);
            InvalidateRect(hwnd, IntPtr.Zero, false);
            IConsoleDebugger? debugger = GameConsole.ActiveConsole?.DebuggerWindow;
            UpdateState();
            if (popup == Popup.States) ReadStates();
            ClearRows();
            if (debugger == null) { regions = []; memoryTabRegions = []; processors = []; points.Clear(); entries.Clear(); Layout(); return; }
            regions = debugger.MemoryRegions();
            processors = debugger.Processors();
            try { places = Cdp.Places(); } catch (RpcError) { places = []; }
            UpdatePoints();
            List<int> tabs = new List<int>(regions.Length);
            for (int i = 0; i < regions.Length; i++)
                if (!IsCpuRegisterRegion(regions[i].Name)) tabs.Add(i);
            // PS1 declares its memory regions in the intended display order.
            if (GameConsole.ActiveType is not (Consoles.PS1 or Consoles.Xbox))
                tabs.Sort((a, b) =>
                {
                    int order = MemoryTabPriority(regions[a].Name).CompareTo(MemoryTabPriority(regions[b].Name));
                    return order != 0 ? order : a.CompareTo(b);
                });
            memoryTabRegions = tabs.ToArray();
            if (tabs.Count != 0 && !tabs.Contains(memoryRegion)) { memoryRegion = tabs[0]; memoryOffset = 0; cursorSet = false; pending = null; }
            processor = Math.Clamp(processor, 0, Math.Max(0, processors.Length - 1));
            Layout();
            if (settingsVisible) return;
            if (group != 2) NeedWidth(group == 0 && viewMode == 0 && memoryTabRegions.Length != 0 ? CodePixels(regions[memoryRegion].Processor, true) + ScrollWidth + 14 : 0);
            if (group == 0) RefreshMemory(debugger);
            else if (group == 1) RefreshPoints();
            else if (group == 3)
            {
                UpdateSearch(AvailableRows);
                Layout(); // with what the search is now
                RefreshResults();
            }
            else if (processors.Length != 0)
            {
                ReadRegisters(debugger);
                KeepRegisters();
                RefreshProcessorAssembly(debugger);
                BuildRegisterLayout();
            }
            if (group != 0) textOffset = Math.Clamp(textOffset, 0, Math.Max(0, TotalRows - AvailableRows));
        }

        // An address in a memory, as the memory's own page shows it, and back.
        private uint Shown(V1.Address address)
        {
            foreach (var place in places)
                if (place.Space == address.Space && address.Address_ >= place.Offset && address.Address_ - place.Offset < place.Length)
                    return (uint)(place.Start + (address.Address_ - place.Offset));
            return (uint)address.Address_;
        }

        private ulong FromShown(string space, ulong shown)
        {
            foreach (var place in places)
                if (place.Space == space && shown >= place.Start && shown - place.Start < place.Length) return place.Offset + (shown - place.Start);
            return shown;
        }

        private void ReadRegisters(IConsoleDebugger debugger)
        {
            string registerText;
            lock (UnifiedMemory.PageLock) { UnifiedMemory.Commit(); registerText = debugger.ReadRegisters(processor).Replace("\r", ""); }
            if (registerText.Contains('=') && (registerText.Contains(';') || registerText.Contains("pc=")))
            {
                foreach (string item in registerText.Replace('\n', ';').Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    int equals = item.IndexOf('=');
                    if (equals <= 0) continue;
                    string key = item[..equals].Trim(), value = item[(equals + 1)..].Trim();
                    if (key.Length != 0 && key != "raw" && key != "upper" && key != "mips")
                    {
                        string family = RegisterFamily(key);
                        // IOP session frames interleave GPR and COP0 entries.
                        if (GameConsole.ActiveType == Consoles.PS2 && processor == 3 &&
                            family != "PC" && family != "Special")
                        {
                            int count = 0;
                            foreach (string existing in registerFamilies)
                                if (existing == "GPR" || existing == "COP0") count++;
                            family = (count & 1) == 0 ? "GPR" : "COP0";
                        }
                        AddRegister(key, value, family);
                    }
                }
            }
            else
            {
                // EE regDump(): 128-bit GPR, 32-bit FPR and 32-bit COP0 columns.
                foreach (string line in registerText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 10 && parts[0].Length == 8 && parts[1].Length == 8 &&
                        parts[2].Length == 8 && parts[3].Length == 8 &&
                        parts[5].Length == 8 && parts[6].Length == 8 &&
                        parts[7].Length == 8 && parts[8].Length == 8)
                    {
                        AddRegister(parts[4], parts[0] + parts[1] + parts[2] + parts[3], "Special");
                        AddRegister(parts[9], parts[5] + parts[6] + parts[7] + parts[8], "Special");
                    }
                    else if (parts.Length >= 9 && parts[0].Length == 8 && parts[1].Length == 8 &&
                        parts[2].Length == 8 && parts[3].Length == 8)
                    {
                        AddRegister(parts[4], parts[0] + parts[1] + parts[2] + parts[3], "GPR");
                        AddRegister(parts[6], parts[5], "FPU");
                        AddRegister(parts[8], parts[7], "COP0");
                    }
                    else if (parts.Length == 1 && parts[0].Contains('='))
                    {
                        int eq = parts[0].IndexOf('=');
                        string key = parts[0][..eq];
                        AddRegister(key, parts[0][(eq + 1)..], RegisterFamily(key));
                    }
                }
            }
        }

        private void AddRegister(string name, string value, string family)
        {
            registers.Add((name, value));
            registerFamilies.Add(family);
        }

        private string RegisterFamily(string name)
        {
            string key = name.ToLowerInvariant();
            if (key == "pc") return "PC";
            if (GameConsole.ActiveType == Consoles.Xbox && processor == 0)
            {
                if (x86ia32.GetRegVal(key) >= 0) return "GPR";
                if (key is "eip" or "eflags") return "Status";
                if (key.StartsWith("xmm", StringComparison.Ordinal)) return "Vector";
                if (key.StartsWith("st", StringComparison.Ordinal) || key is "fcw" or "fsw" or "ftw" or "mxcsr") return "FPU";
            }
            if (GameConsole.ActiveType == Consoles.PS1)
            {
                if (R3000A.GetIOPRegVal(key) >= 0 || key is "hi" or "lo") return "GPR / HI / LO";
                if (key.StartsWith("cp0.", StringComparison.Ordinal)) return "COP0";
                if (GTE.GetRegVal(key) >= 0) return "GTE Data (COP2)";
                if (GTE.GetRegVal(key, true) >= 0) return "GTE Control (COP2)";
            }
            if (GameConsole.ActiveType == Consoles.N64 && (processor == 0 || processor == 1))
            {
                if (key is "zero" or "at" or "v0" or "v1" or "a0" or "a1" or "a2" or "a3" or
                    "t0" or "t1" or "t2" or "t3" or "t4" or "t5" or "t6" or "t7" or
                    "s0" or "s1" or "s2" or "s3" or "s4" or "s5" or "s6" or "s7" or
                    "t8" or "t9" or "k0" or "k1" or "gp" or "sp" or "fp" or "ra") return "GPR";
                if (key is "index" or "random" or "entrylo0" or "entrylo1" or "context" or "pagemask" or
                    "wired" or "badvaddr" or "count" or "entryhi" or "compare" or "status" or "cause" or
                    "epc" or "prid" or "config" or "lladdr" or "watchlo" or "watchhi" or
                    "xcontext" or "parityerr" or "cacheerr" or "taglo" or "taghi" or "errorepc") return "COP0";
            }
            if (key == "sp") return "GPR";
            if (key.StartsWith("cp0.", StringComparison.Ordinal)) return "COP0";
            if (key.StartsWith("vf", StringComparison.Ordinal) && key.Length > 2 && char.IsDigit(key[2])) return "Vector";
            if (key.StartsWith("vi", StringComparison.Ordinal) && key.Length > 2 && char.IsDigit(key[2])) return "Integer";
            if (key[0] == 'v' && key.Contains('[')) return "Vector";
            if (key.StartsWith("acc", StringComparison.Ordinal)) return "Accumulator";
            if (key.Length > 1 && key[0] == 'r' && char.IsDigit(key[1])) return "GPR";
            if (key.Length > 1 && key[0] == 'f' && char.IsDigit(key[1])) return "FPU";
            if (key is "hi" or "lo" or "sa" or "hi1" or "lo1" or "sa1") return "Special";
            if (key is "cpsr" or "spsr" or "status" or "mac" or "clip" or "vco" or "vcc" or "vce" or "fcr31") return "Status";
            if (key is "i" or "q" or "p" or "r" or "divin" or "divout" or "divhigh" || key.StartsWith("acc", StringComparison.Ordinal)) return "Special";
            // Small processor GPRs remain together in one compact vertical family.
            if (key is "a" or "f" or "b" or "c" or "d" or "e" or "h" or "l" or "x" or "y" or "s") return "GPR";
            if (key is "pbr" or "dbr") return "Bank Registers";
            return "Control";
        }

        private void BuildRegisterLayout()
        {
            bool ps2 = GameConsole.ActiveType == Consoles.PS2;
            bool ee = ps2 && processor == 0;
            bool iop = ps2 && processor == 3;
            bool vu = ps2 && (processor == 1 || processor == 2);
            bool n64Cpu = GameConsole.ActiveType == Consoles.N64 && processor == 0;
            bool separateSpecials = ee || iop;
            string[][] specialGroups = ee
                ? new string[][] { new[] { "hi", "lo", "sa" }, new[] { "hi1", "lo1", "sa1" } }
                : new string[][] { new[] { "hi", "lo", "sa" } };

            // Register cells use their own label and value widths; they do not
            // determine the fixed width of the assembly pane or the window.
            List<(string Name, List<int> Indices, int Width, int LabelWidth, int ValueWidth)> families = new();
            for (int i = 0; i < registers.Count; i++)
            {
                string family = registerFamilies[i];
                if (family == "PC" || (separateSpecials && family == "Special")) continue;
                int familyIndex = families.FindIndex(item => item.Name == family);
                if (familyIndex < 0)
                {
                    families.Add((family, new List<int>(), 0, 0, 0));
                    familyIndex = families.Count - 1;
                }
                families[familyIndex].Indices.Add(i);
            }
            if (ee || iop)
                families.Sort((a, b) => EeFamilyOrder(a.Name).CompareTo(EeFamilyOrder(b.Name)));
            else if (vu)
                families.Sort((a, b) => VuFamilyOrder(a.Name).CompareTo(VuFamilyOrder(b.Name)));
            else if (n64Cpu)
                families.Sort((a, b) => N64FamilyOrder(a.Name).CompareTo(N64FamilyOrder(b.Name)));
            for (int f = 0; f < families.Count; f++)
            {
                var family = families[f];
                int nameChars = 2, valueChars = 2;
                foreach (int index in family.Indices)
                {
                    nameChars = Math.Max(nameChars, RegisterLabel(registers[index].Name).Length);
                    valueChars = Math.Max(valueChars, registers[index].Value.Length);
                }
                int labelWidth = nameChars * monoWidth + 9;
                int valueWidth = valueChars * monoWidth + 6;
                families[f] = (family.Name, family.Indices, Math.Max(labelWidth + valueWidth, family.Name.Length * monoWidth) + 13, labelWidth, valueWidth);
            }

            int[] specialWidths = [0, 0];
            if (separateSpecials)
            {
                for (int g = 0; g < specialGroups.Length; g++)
                {
                    int nameChars = 2, valueChars = 2;
                    foreach (string name in specialGroups[g])
                    {
                        int index = registers.FindIndex(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                        if (index < 0) continue;
                        nameChars = Math.Max(nameChars, registers[index].Name.Length);
                        valueChars = Math.Max(valueChars, registers[index].Value.Length);
                    }
                    specialWidths[g] = nameChars * monoWidth + 9 + valueChars * monoWidth + 6 + 13;
                }
            }
            // Instructions get the width of the longest one; the registers what they need of the rest, the widest at least.
            int code = CodePixels(processor, false) + 10, beside = ScrollWidth + 21;
            int room = paintedWidth - beside, all = 0, widest = 0;
            foreach (var family in families) { all += family.Width; widest = Math.Max(widest, family.Width); }
            foreach (int width in specialWidths) widest = Math.Max(widest, width);
            for (int i = 0; i < registers.Count; i++)
                if (registerFamilies[i] == "PC") widest = Math.Max(widest, (registers[i].Name.Length + registers[i].Value.Length) * monoWidth + 20);
            all = Math.Max(all, widest);
            NeedWidth(code + widest + beside);
            processorPaneLeft = Math.Max(Math.Min(code, Math.Max(240, room - widest)), Math.Min(970, room - all));
            int x = processorPaneLeft + 14;
            int right = paintedWidth - ScrollWidth - 7;

            // PC shares the first register line, rather than getting its own heading.
            int firstFamilyRow = 0;
            for (int i = 0; i < registers.Count; i++)
                if (registerFamilies[i] == "PC")
                {
                    int labelWidth = Math.Max(2, registers[i].Name.Length) * monoWidth + 9;
                    int valueWidth = Math.Max(2, registers[i].Value.Length) * monoWidth + 6;
                    registerCells.Add(new RegisterCell { Index = i, X = x, Row = 0,
                        ValueX = x + labelWidth, ValueWidth = valueWidth,
                        Width = labelWidth + valueWidth });
                    firstFamilyRow = 1;
                    break;
                }

            int columnX = x, rowStart = firstFamilyRow, rowBottom = firstFamilyRow;
            if (vu && families.Count > 0 && families[0].Name == "Vector")
            {
                // VU vector registers occupy the first column. The shorter integer,
                // accumulator, special and status families share the second column,
                // stacked beneath each other rather than creating empty columns.
                var vector = families[0];
                registerHeadings.Add((vector.Name, x, firstFamilyRow));
                for (int i = 0; i < vector.Indices.Count; i++)
                    registerCells.Add(new RegisterCell { Index = vector.Indices[i], X = x,
                        Row = firstFamilyRow + i + 1, ValueX = x + vector.LabelWidth,
                        ValueWidth = vector.ValueWidth, Width = vector.Width - 5 });
                rowBottom = firstFamilyRow + vector.Indices.Count + 1;

                int secondaryWidth = 0;
                for (int f = 1; f < families.Count; f++)
                    secondaryWidth = Math.Max(secondaryWidth, families[f].Width);
                bool secondColumn = x + vector.Width + secondaryWidth <= right;
                int otherX = secondColumn ? x + vector.Width : x;
                int otherRow = secondColumn ? firstFamilyRow : rowBottom;
                for (int f = 1; f < families.Count; f++)
                {
                    var family = families[f];
                    registerHeadings.Add((family.Name, otherX, otherRow));
                    for (int i = 0; i < family.Indices.Count; i++)
                        registerCells.Add(new RegisterCell { Index = family.Indices[i], X = otherX,
                            Row = otherRow + i + 1, ValueX = otherX + family.LabelWidth,
                            ValueWidth = family.ValueWidth, Width = family.Width - 5 });
                    otherRow += family.Indices.Count + 1;
                }
                rowBottom = Math.Max(rowBottom, otherRow);
            }
            else if (n64Cpu)
            {
                // The VR4300's primary columns are GPR / FPU / COP0. HI/LO
                // and FCR31 are grouped below COP0 within that same column.
                int cop0X = x, cop0Bottom = firstFamilyRow;
                bool hasCop0 = false;
                int lastColumnX = x, lastColumnBottom = firstFamilyRow;
                foreach (var family in families)
                {
                    if (family.Name != "GPR" && family.Name != "FPU" && family.Name != "COP0") continue;
                    if (columnX > x && columnX + family.Width > right)
                    {
                        columnX = x;
                        rowStart = rowBottom;
                    }
                    registerHeadings.Add((family.Name, columnX, rowStart));
                    for (int i = 0; i < family.Indices.Count; i++)
                        registerCells.Add(new RegisterCell { Index = family.Indices[i], X = columnX,
                            Row = rowStart + i + 1, ValueX = columnX + family.LabelWidth,
                            ValueWidth = family.ValueWidth, Width = family.Width - 5 });
                    int bottom = rowStart + family.Indices.Count + 1;
                    rowBottom = Math.Max(rowBottom, bottom);
                    lastColumnX = columnX;
                    lastColumnBottom = bottom;
                    if (family.Name == "COP0")
                    {
                        hasCop0 = true;
                        cop0X = columnX;
                        cop0Bottom = bottom;
                    }
                    columnX += family.Width;
                }
                if (!hasCop0)
                {
                    cop0X = lastColumnX;
                    cop0Bottom = lastColumnBottom;
                }
                foreach (var family in families)
                {
                    if (family.Name == "GPR" || family.Name == "FPU" || family.Name == "COP0") continue;
                    registerHeadings.Add((family.Name, cop0X, cop0Bottom));
                    for (int i = 0; i < family.Indices.Count; i++)
                        registerCells.Add(new RegisterCell { Index = family.Indices[i], X = cop0X,
                            Row = cop0Bottom + i + 1, ValueX = cop0X + family.LabelWidth,
                            ValueWidth = family.ValueWidth, Width = family.Width - 5 });
                    cop0Bottom += family.Indices.Count + 1;
                }
                rowBottom = Math.Max(rowBottom, cop0Bottom);
            }
            else
            {
                foreach (var family in families)
                {
                    if (columnX > x && columnX + family.Width > right)
                    {
                        columnX = x;
                        rowStart = rowBottom;
                    }
                    registerHeadings.Add((family.Name, columnX, rowStart));
                    for (int i = 0; i < family.Indices.Count; i++)
                        registerCells.Add(new RegisterCell { Index = family.Indices[i], X = columnX,
                            Row = rowStart + i + 1, ValueX = columnX + family.LabelWidth,
                            ValueWidth = family.ValueWidth, Width = family.Width - 5 });
                    rowBottom = Math.Max(rowBottom, rowStart + family.Indices.Count + 1);
                    columnX += family.Width;
                }
            }

            // PS2 HI/LO/SA are beneath the primary register families, never a
            // permanent full-height column. The EE's paired groups sit side by side
            // when they fit and stack only if the window is too narrow.
            if (separateSpecials)
            {
                bool sideBySide = ee && specialWidths[0] + specialWidths[1] <= right - x;
                int specialRow = rowBottom;
                for (int g = 0; g < specialGroups.Length; g++)
                {
                    int groupX = sideBySide && g == 1 ? x + specialWidths[0] : x;
                    if (g > 0 && !sideBySide) specialRow = rowBottom;
                    int nameChars = ee && g == 1 ? 3 : 2;
                    int labelWidth = nameChars * monoWidth + 9;
                    int valueWidth = Math.Max(1, specialWidths[g] - labelWidth - 13);
                    registerHeadings.Add((ee ? (g == 0 ? "HI / LO / SA" : "HI1 / LO1 / SA1") : "HI / LO / SA", groupX, specialRow));
                    for (int row = 0; row < specialGroups[g].Length; row++)
                    {
                        int index = registers.FindIndex(item => item.Name.Equals(specialGroups[g][row], StringComparison.OrdinalIgnoreCase));
                        if (index < 0) continue;
                        registerCells.Add(new RegisterCell { Index = index, X = groupX, Row = specialRow + row + 1,
                            ValueX = groupX + labelWidth, ValueWidth = valueWidth, Width = specialWidths[g] - 5 });
                    }
                    rowBottom = Math.Max(rowBottom, specialRow + specialGroups[g].Length + 1);
                }
            }
            registerTotalRows = rowBottom + 1;
        }

        private static int EeFamilyOrder(string name) => name switch
        {
            "GPR" => 0, "FPU" => 1, "COP0" => 2, _ => 3
        };

        private static int N64FamilyOrder(string name) => name switch
        {
            "GPR" => 0, "FPU" => 1, "COP0" => 2,
            "Special" => 3, "Status" => 4, _ => 5
        };

        private static int VuFamilyOrder(string name) => name switch
        {
            "Vector" => 0, "Integer" => 1, "Accumulator" => 2,
            "Special" => 3, "Status" => 4, _ => 5
        };

        private RegisterCell? RegisterAt(int x, int y)
        {
            if (group != 2 || x < processorPaneLeft || y < DataTop || y >= DataBottom) return null;
            int row = RowAt(y) + textOffset;
            foreach (RegisterCell cell in registerCells)
                if (cell.Row == row && x >= cell.X && x < cell.X + cell.Width)
                    return cell;
            return null;
        }

        private static string RegisterLabel(string name) =>
            GameConsole.ActiveType == Consoles.PS1 && name.StartsWith("cp0.", StringComparison.OrdinalIgnoreCase)
                ? name[4..] : name;

        private void PaintRegisters(IntPtr dc)
        {
            PaintProcessorAssembly(dc);
            Fill(dc, processorPaneLeft - 1, ProcessorContentTop - 4, 1, DataHeight + 4, divider);
            foreach (var heading in registerHeadings)
            {
                int local = heading.Row - textOffset;
                if (local >= 0 && local < AvailableRows)
                    DrawTextLine(dc, heading.Name, heading.X, RowTop(local),
                        Math.Max(0, paintedWidth - heading.X - ScrollWidth - 5), RowBottom(local) - RowTop(local), ColorAccent, monoFont);
            }
            string isa = IsaOf(processor);
            foreach (RegisterCell cell in registerCells)
            {
                int local = cell.Row - textOffset;
                if (local < 0 || local >= AvailableRows) continue;
                int y = RowTop(local), h = RowBottom(local) - y;
                var item = registers[cell.Index];
                if (selectedRegister == cell.Index)
                    Fill(dc, cell.ValueX - 2, y + 1, cell.ValueWidth, h - 2, selected);
                string key = RegisterKey(isa, item.Name);
                DrawTextLine(dc, RegisterLabel(item.Name), cell.X, y, cell.ValueX - cell.X - 3, h - 1, RegisterColor(isa, key, ColorMuted), monoFont);
                DrawTextLine(dc, item.Value, cell.ValueX, y, cell.ValueWidth, h - 1, RegisterChanged(item.Name, item.Value) ? ColorChanged : RegisterColor(isa, key, ColorText), monoFont);
            }
        }

        private void DrawTextLine(IntPtr dc, string value, int x, int y, int width, int height, uint ink, IntPtr font, int format = DT_LEFT)
        {
            SelectObject(dc, font);
            SetTextColor(dc, ink);
            RECT rect = new RECT { left = x, top = y, right = x + Math.Max(0, width), bottom = y + height };
            DrawText(dc, value, -1, ref rect, format | DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX);
        }

        private void Fill(IntPtr dc, int x, int y, int width, int height, IntPtr brush)
        {
            if (width <= 0 || height <= 0) return;
            RECT rect = new RECT { left = x, top = y, right = x + width, bottom = y + height };
            FillRect(dc, ref rect, brush);
        }

        // Compact labels are presentation-only; regions continue to use backend indices and full names.
        private static string SubTabLabel(string name) => name switch
        {
            "EE Scratchpad" => "EE Scratch", "IOP Scratchpad" => "IOP Scratch",
            "HW Registers" => GameConsole.ActiveType == Consoles.PS2 ? "EE HW" : "HW Registers", "IOP HW Registers" => "IOP HW",
            "GS Registers" => "GS Reg", "CDVD Registers" => "CDVD",
            "SPU2 Registers" => "SPU2 Reg", "Config Registers" => "Config",
            "PS1 Expansion" => "PS1 Exp", "Expansion RAM" => "Expansion",
            "IOP KSEG3" => "IOP K3", "GS Local" => "GS Local",
            _ => name
        };

        private static int SubTabPreferredWidth(string name) => Math.Max(39, SubTabLabel(name).Length * 7 + 10);

        private string[] ActiveSubTabs()
        {
            if (group == 0)
            {
                string[] names = new string[memoryTabRegions.Length];
                for (int i = 0; i < names.Length; i++) names[i] = regions[memoryTabRegions[i]].Name;
                return names;
            }
            return group == 2 ? processors : [];
        }

        // Wrap tabs by their readable widths, then balance the occupied space across rows.
        // There is no fixed row count: resizing determines how many rows are necessary.
        private void LayoutSubTabs(string[] names)
        {
            subTabRects = new RECT[names.Length];
            subTabRows = 0;
            if (names.Length == 0) return;

            int available = Math.Max(1, paintedWidth - 24);
            int[] widths = new int[names.Length];
            int widest = 1;
            for (int i = 0; i < names.Length; i++)
            {
                widths[i] = Math.Min(available, SubTabPreferredWidth(names[i]));
                widest = Math.Max(widest, widths[i]);
            }

            // Find the number of rows needed at natural widths.
            int neededRows = 1, occupied = 0;
            for (int i = 0; i < widths.Length; i++)
            {
                if (occupied > 0 && occupied + widths[i] > available)
                {
                    neededRows++;
                    occupied = 0;
                }
                occupied += widths[i];
            }

            // Find the smallest per-row width that can hold the same number of rows.
            // This prevents a packed first row and a mostly empty final row.
            int minimum = widest, maximum = available;
            while (minimum < maximum)
            {
                int limit = minimum + (maximum - minimum) / 2;
                int rows = 1, used = 0;
                for (int i = 0; i < widths.Length; i++)
                {
                    if (used > 0 && used + widths[i] > limit)
                    {
                        rows++;
                        used = 0;
                    }
                    used += widths[i];
                }
                if (rows > neededRows) minimum = limit + 1;
                else maximum = limit;
            }

            // All rows use the full strip width; both painting and hit-testing use these rectangles.
            for (int start = 0; start < names.Length;)
            {
                int end = start, desired = 0;
                while (end < names.Length && (end == start || desired + widths[end] <= minimum))
                {
                    desired += widths[end];
                    end++;
                }
                int sum = 0;
                for (int i = start; i < end; i++)
                {
                    int left = 12 + (int)((long)available * sum / desired);
                    sum += widths[i];
                    int right = i == end - 1 ? 12 + available : 12 + (int)((long)available * sum / desired);
                    subTabRects[i] = new RECT
                    {
                        left = left, right = right,
                        top = SubTabTop + subTabRows * SubTabRowHeight,
                        bottom = SubTabTop + (subTabRows + 1) * SubTabRowHeight
                    };
                }
                subTabRows++;
                start = end;
            }
        }

        private (int Top, int Height) ScrollThumb()
        {
            int total = TotalRows, first = group == 0 ? (int)(memoryOffset / (uint)RowBytes) : textOffset, height = DataHeight;
            if (total <= AvailableRows) return (DataTop, height);
            int thumb = Math.Clamp((int)((long)height * AvailableRows / total), 22, height);
            return (DataTop + (int)((long)(height - thumb) * Math.Clamp(first, 0, total - AvailableRows) / (total - AvailableRows)), thumb);
        }

        private void PaintScrollBar(IntPtr dc)
        {
            int x = paintedWidth - ScrollWidth - 3;
            Fill(dc, x, DataTop, ScrollWidth, DataHeight, surface);
            if (TotalRows <= AvailableRows) return;
            var (top, height) = ScrollThumb();
            Fill(dc, x + 2, top, ScrollWidth - 4, height, selected);
            Fill(dc, x + 4, top + 2, ScrollWidth - 8, Math.Max(1, height - 4), accent);
        }

        private void ScrollTo(int y)
        {
            int total = TotalRows, last = Math.Max(0, total - AvailableRows);
            double fraction = Math.Clamp((double)(y - scrollGrab - DataTop) / Math.Max(1, DataHeight - ScrollThumb().Height), 0, 1);
            int first = (int)Math.Round(last * fraction);
            if (group == 0) memoryOffset = (uint)((long)first * RowBytes);
            else textOffset = first;
            Refresh(true);
        }

        // Moves the view; what is selected stays selected.
        private void Scroll(int delta)
        {
            if (group == 0 && RegionLength != 0)
            {
                if (viewMode != 0)
                {
                    long step = RowBytes;
                    memoryOffset = (uint)Math.Clamp((memoryOffset - delta * step) / step * step, 0, (RegionLength - 1) / step * step);
                }
                else if (delta < 0) { if (lineOffsets.Count != 0) memoryOffset = lineOffsets[Math.Min(-delta, lineOffsets.Count - 1)]; }
                else if (GameConsole.ActiveConsole?.DebuggerWindow is { } debugger)
                {
                    int of = regions[memoryRegion].Processor, cpu = CpuOf(of), step = 4;
                    bool isFixed = true;
                    if (cpu >= 0 && Target is { } target)
                    {
                        string isa = target.Isa(cpu);
                        isFixed = Grpc.CodeFlow.FixedWidth(isa);
                        step = isa == "thumb" ? 2 : Math.Max(1, target.Processors[cpu].InstructionBytes);
                    }
                    for (; delta > 0 && memoryOffset > 0; delta--)
                        memoryOffset = isFixed || debugger.AddressUnit(of) != 1 ? memoryOffset - Math.Min(memoryOffset, (uint)step)
                            : (uint)InstructionBefore(debugger, of, memoryOffset, step, (at, length) => ReadRegion((uint)at, length));
                }
            }
            else textOffset = Math.Clamp(textOffset - delta, 0, Math.Max(0, TotalRows - AvailableRows));
            Refresh(true);
        }

        private void Paint()
        {
            IntPtr dc = BeginPaint(hwnd, out PAINTSTRUCT paint);
            if (dc == IntPtr.Zero) return;
            IntPtr buffer = CreateCompatibleDC(dc), bitmap = CreateCompatibleBitmap(dc, paintedWidth, paintedHeight);
            IntPtr former = IntPtr.Zero, target = dc;
            if (buffer != IntPtr.Zero && bitmap != IntPtr.Zero) { former = SelectObject(buffer, bitmap); target = buffer; }
            PaintTo(target);
            if (target == buffer)
            {
                BitBlt(dc, 0, 0, paintedWidth, paintedHeight, buffer, 0, 0, 0x00CC0020);
                SelectObject(buffer, former);
            }
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (buffer != IntPtr.Zero) DeleteDC(buffer);
            EndPaint(hwnd, ref paint);
        }

        private void PaintTo(IntPtr dc)
        {
            Fill(dc, 0, 0, paintedWidth, paintedHeight, background);
            SetBkMode(dc, TRANSPARENT);
            if (!settingsVisible) Fill(dc, 0, MainTabBottom - 1, paintedWidth, 1, separator);
            PaintControls(dc, controls, popup == Popup.None);
            if (!settingsVisible)
            {
                if (group == 2) PaintRegisters(dc);
                else PaintRows(dc);
                PaintScrollBar(dc);
            }
            PaintStatus(dc);
            PaintPopup(dc);
            PaintEdit(dc);
            PaintTip(dc);
            PaintMenu(dc);
        }

        private void PaintRows(IntPtr dc)
        {
            Fill(dc, 12, DataTop - 4, paintedWidth - 42, 1, divider);
            string heading = group == 0 ? regions.Length == 0 ? "" : MemoryHeading() : lines.Count == 0 ? "" : group == 1 ? pointsHeading : findHeading;
            int textX = group == 3 ? 17 : group == 1 ? PointTextX : MemoryTextX;
            DrawTextLine(dc, heading, textX, DataTop - 21, paintedWidth - textX - 25, 16, ColorMuted, monoFont);
            if (group == 1 && entries.Count == 0)
                DrawTextLine(dc, "No breakpoints. Add one here, or right-click an instruction or a byte.", 17, DataTop, paintedWidth - 40, 28, ColorMuted, uiFont);
            if (group == 3 && !findActive && !scanning)
                DrawTextLine(dc, "Scan, let the value change in the game, then scan again.", 17, DataTop, paintedWidth - 40, 28, ColorMuted, uiFont);
            int first = group == 1 ? textOffset : 0;
            for (int i = first; i < lines.Count && i - first < AvailableRows; i++)
            {
                int y = RowTop(i - first), h = RowBottom(i - first) - y;
                if ((i - first & 1) == 1) Fill(dc, 12, y, paintedWidth - 42, h - 1, surface);
                Fill(dc, 12, y + h - 1, paintedWidth - 42, 1, divider);
                if (group == 0) { PaintMemoryRow(dc, i, y, h); continue; }
                if (group == 1 ? entries[i].Has(pointSelected) : findSelected == (ulong)(i + textOffset)) Fill(dc, 12, y, paintedWidth - 42, h - 1, selected);
                bool stopped = group == 1 && pause?.BreakpointId is ulong hit && entries[i].Has(hit);
                if (group == 1) PaintChoice(dc, 18, y + (h - 17) / 2, false, entries[i].Point.Enabled, false);
                DrawTextLine(dc, lines[i], textX, y, paintedWidth - textX - 31, h - 1, stopped ? ColorAccent : group == 1 && !entries[i].Point.Enabled ? ColorMuted : ColorText, monoFont);
            }
            if (group == 0 && lines.Count != 0) Fill(dc, MemoryTextX - 4, DataTop, 1, RowTop(Math.Min(AvailableRows, lines.Count - first)) - DataTop, divider);
        }

        private void PaintStatus(IntPtr dc)
        {
            int y = paintedHeight - StatusHeight;
            Fill(dc, 0, y, paintedWidth, StatusHeight, surface);
            string state = StateText();
            int width = TextWidth(state, uiFont);
            DrawTextLine(dc, state, 14, y, paintedWidth - 20, StatusHeight - 2, pause != null ? ColorAccent : ColorMuted, uiFont);
            string said = popup != Popup.None ? "" : status.Length != 0 ? status : group == 0 && !settingsVisible ? cursorMeaning : "";
            if (said.Length != 0) DrawTextLine(dc, said, 14 + width + 28, y, paintedWidth - width - 48, StatusHeight - 2, status.Length != 0 ? ColorChanged : ColorText, uiFont);
        }

        private void OnClick(int x, int y, bool twice)
        {
            if (menu.Count != 0)
            {
                int item = MenuAt(x, y);
                Action? act = item >= 0 ? menu[item].Act : null;
                menu = new();
                InvalidateRect(hwnd, IntPtr.Zero, false);
                act?.Invoke();
                return;
            }
            if (EditHit(x, y))
            {
                if (twice) { editAnchor = 0; editCaret = editText.Length; ShowCaret(); }
                else ClickEditCaret(x);
                return;
            }
            Control? control = ControlAt(x, y);
            if (hotkeyAsked != Icon.None) { hotkeyAsked = Icon.None; Refresh(true); }
            if (popup != Popup.None)
            {
                if (control is { Box: not Box.None }) FocusBox(control.Box, x);
                else control?.Act?.Invoke();
                return;
            }
            status = string.Empty;
            if (edit != Edit.None) { LeaveEdit(); Refresh(true); }
            if (control != null)
            {
                if (control.Box != Box.None) FocusBox(control.Box, x);
                else control.Act?.Invoke();
                return;
            }
            if (settingsVisible || y < DataTop || y >= DataTop + DataHeight) return;
            if (x >= paintedWidth - ScrollWidth - 3)
            {
                var (top, height) = ScrollThumb();
                scrollGrab = y >= top && y < top + height ? y - top : height / 2;
                scrollDragging = true;
                SetCapture(hwnd);
                ScrollTo(y);
                return;
            }
            if (y >= DataBottom) return;
            int row = RowAt(y);
            bool margin = x < MemoryTextX - 4;
            if (group == 0)
            {
                if (row >= lineOffsets.Count) return;
                if (margin && viewMode == 0) { SetCursor(lineOffsets[row], false); ToggleMemory(cursorOffset); return; }
                if (twice && viewMode >= 2 && ValueColumn((x - MemoryTextX) / monoWidth) is { } shown)
                {
                    SetCursor(lineOffsets[row], false);
                    BeginValue(shown.Type, shown.Column, shown.Width, x);
                    return;
                }
                if (twice && viewMode == 0)
                {
                    SetCursor(lineOffsets[row], false);
                    int column = (x - MemoryTextX) / monoWidth;
                    if (column >= CodeColumn(regions[memoryRegion].Processor, true)) BeginAssemble();
                    else if (column >= 10) BeginRaw(row, x);
                    return;
                }
                CommitPending();
                bool extend = (GetKeyState(0x10) & 0x8000) != 0 && cursorSet;
                if (!MemoryHit(x, y, out uint offset, out int digit, out bool text)) return;
                if (!extend) cursorText = text;
                SetCursor(offset, extend);
                if (!extend && !text) cursorDigit = digit;
                memorySelecting = true;
                SetCapture(hwnd);
                Refresh(true);
            }
            else if (group == 1)
            {
                if (row + textOffset >= entries.Count) return;
                pointSelected = entries[row + textOffset].Point.Id;
                if (x < PointTextX - 4) TogglePoint();
                else if (twice) ShowPoint();
                else Refresh(true);
            }
            else if (group == 3)
            {
                if (row >= findRows.Count) return;
                findSelected = (ulong)(row + textOffset);
                int column = (x - 17) / monoWidth;
                int value = findHeading.IndexOf("VALUE NOW", StringComparison.Ordinal), hex = findHeading.IndexOf("HEX ", StringComparison.Ordinal);
                if (twice && column >= value) EditResult(hex >= 0 && column >= hex && column < findHeading.IndexOf("AT THE", StringComparison.Ordinal));
                else if (twice) ShowResult();
                InvalidateRect(hwnd, IntPtr.Zero, false);
            }
            else if (x < processorPaneLeft)
            {
                if (row >= processorAssemblyAddresses.Count) return;
                SelectCode(processorAssemblyAddresses[row]);
                if (margin) ToggleCode(codeSelected);
                else if (twice) BeginAssemble();
            }
            else
            {
                selectedRegister = RegisterAt(x, y)?.Index ?? -1;
                InvalidateRect(hwnd, IntPtr.Zero, false);
                if (twice) EditRegister(x);
            }
        }

        private void OnRightClick(int x, int y)
        {
            if (popup != Popup.None) return;
            menu = new();
            LeaveEdit();
            Refresh(true);
            if (settingsVisible || y < DataTop || y >= DataBottom || x >= paintedWidth - ScrollWidth - 3) return;
            if (group == 0) { if (RowAt(y) < lineOffsets.Count) MemoryMenu(x, y); }
            else if (group == 1) PointMenu(x, y);
            else if (group == 3) ResultMenu(x, y);
            else if (x < processorPaneLeft) CodeMenu(x, y);
            else if (RegisterAt(x, y) is { } cell)
            {
                selectedRegister = cell.Index;
                var (name, value) = registers[cell.Index];
                OpenMenu(
                [
                    ("Change Value", () => EditRegister(), false), ("Copy Value", () => CopyText(value), false), MenuDivider,
                    ("Show in Memory", () => Attempt(() => { int cpu = CpuOf(processor); ShowSpace(cpu, ParseAddress(value.Length > 8 ? value[^8..] : value), false); }), false)
                ], x, y);
            }
        }

        // The whole value is selected, so typing replaces it; a click puts the cursor in it.
        private void EditRegister(int clickX = -1)
        {
            RegisterCell? cell = registerCells.Find(c => c.Index == selectedRegister);
            if (cell == null) return;
            if (cell.Row < textOffset || cell.Row - textOffset >= AvailableRows) { textOffset = Math.Clamp(textOffset, Math.Max(0, cell.Row - AvailableRows + 1), cell.Row); Refresh(true); }
            editRegister = cell.Index;
            string value = registers[cell.Index].Value;
            BeginEdit(Edit.Register, value, cell.ValueX - 4, RowTop(cell.Row - textOffset), Math.Max(cell.ValueWidth, value.Length * monoWidth) + 12, RowHeight - 1, true, 64,
                clickX < 0 ? -1 : (clickX - cell.ValueX) / monoWidth);
            editOvertype = true;
        }

        private void MoveRegister(int rows)
        {
            RegisterCell? now = registerCells.Find(c => c.Index == selectedRegister), next = null;
            if (now == null) return;
            foreach (RegisterCell cell in registerCells)
                if (cell.X == now.X && (cell.Row - now.Row) * rows > 0 && (next == null || Math.Abs(cell.Row - now.Row) < Math.Abs(next.Row - now.Row))) next = cell;
            if (next == null) return;
            selectedRegister = next.Index;
            textOffset = Math.Clamp(textOffset, Math.Max(0, next.Row - AvailableRows + 1), next.Row);
            Refresh(true);
        }

        private void CopySelection()
        {
            if (group == 0) CopyMemory();
            else if (group == 1) { if (SelectedEntry is { } entry) CopyText($"{Shown(entry.Point.Address!):X8}"); }
            else if (group == 3) { if (SelectedResult is { } row) CopyText(ShowValue(TypeOf(row), row.Value)); }
            else if ((uint)selectedRegister < (uint)registers.Count) CopyText(registers[selectedRegister].Name + "=" + registers[selectedRegister].Value);
            else if (codeHasSelection && processorAssemblyAddresses.IndexOf(codeSelected) is int at and >= 0) CopyText(processorAssemblyLines[at]);
        }

        private void OnKey(int key)
        {
            bool ctrl = (GetKeyState(0x11) & 0x8000) != 0, shift = (GetKeyState(0x10) & 0x8000) != 0;
            if (menu.Count != 0)
            {
                if (key == 0x1B) { menu = new(); InvalidateRect(hwnd, IntPtr.Zero, false); }
                return;
            }
            if (hotkeyAsked != Icon.None) { AnswerHotkey(key, ctrl, shift); return; }
            if (popup != Popup.None) { PopupKey(key, ctrl, shift); return; }
            if (PressHotkey(key, ctrl, shift)) return;
            switch (key) // whatever has the cursor
            {
                case 0x46 when ctrl: OpenFind(); return;
                case 0x78: ToggleSelected(); return;
                case 0x73: RunToSelected(); return;
                case 0x72: LeaveEdit(); if (quickLast && group == 0) QuickFind(shift); else NextResult(shift ? -1 : 1); return;
            }
            if (edit != Edit.None) { EditKey(key, ctrl, shift); return; }
            if (key == 0x47 && (ctrl || !(group == 0 && cursorSet && cursorText))) { suppressChar = true; GoTo(); return; }
            if (ctrl && key == 0x43) { CopySelection(); return; }
            if (ctrl && key == 0x5A) { Undo(); return; }
            if (settingsVisible || group == 0 && MemoryKey(key, ctrl, shift)) return;
            int rows = key switch { 0x26 => -1, 0x28 => 1, 0x21 => -AvailableRows, 0x22 => AvailableRows, _ => 0 };
            if (rows != 0)
            {
                if (group == 0) Scroll(-rows);
                else if (group == 1) MovePoint(rows);
                else if (group == 3) MoveResult(rows);
                else if (selectedRegister >= 0) MoveRegister(rows);
                else MoveCode(rows);
            }
            else if (group == 1)
            {
                if (key == 0x2E) RemovePoint();
                else if (key == 0x20) { suppressChar = true; TogglePoint(); }
                else if (key == 0x0D) ShowPoint();
                else if (key == 0x71 && SelectedEntry is { } entry) EditEntry(entry);
            }
            else if (group == 3)
            {
                if (key == 0x0D) ShowResult();
                else if (key == 0x71) EditResult();
            }
            else if (group == 2)
            {
                if (key is 0x0D or 0x71) { if (selectedRegister >= 0) EditRegister(); else BeginAssemble(); }
                else if (key == 0x2E && selectedRegister < 0) EraseInstruction();
                else if (key == 0x1B) { selectedRegister = -1; codeHasSelection = false; processorAssemblyFollowPC = true; Refresh(true); }
            }
        }

        private void OnChar(char c)
        {
            if (suppressChar) { suppressChar = false; return; }
            if (menu.Count != 0 || popup != Popup.None && edit == Edit.None || c < 32 || c == 127) return;
            if (edit != Edit.None) EditInsert(c.ToString());
            else if (settingsVisible) return;
            else if (group == 0) MemoryChar(c);
            else if (group == 2 && selectedRegister >= 0 && Uri.IsHexDigit(c))
            {
                EditRegister();
                if (edit == Edit.Register) EditInsert(c.ToString());
            }
        }

        private void CopyText(string copy)
        {
            if (copy.Length == 0 || !OpenClipboard(hwnd)) return;
            try
            {
                EmptyClipboard();
                byte[] utf16 = Encoding.Unicode.GetBytes(copy + '\0');
                IntPtr allocation = GlobalAlloc(0x0002, (UIntPtr)utf16.Length);
                if (allocation == IntPtr.Zero) return;
                IntPtr destination = GlobalLock(allocation);
                if (destination == IntPtr.Zero) { GlobalFree(allocation); return; }
                Marshal.Copy(utf16, 0, destination, utf16.Length);
                GlobalUnlock(allocation);
                if (SetClipboardData(13, allocation) == IntPtr.Zero) GlobalFree(allocation);
            }
            finally { CloseClipboard(); }
        }

        private static (int X, int Y) PointOf(IntPtr value) => ((short)(value.ToInt64() & 0xffff), (short)((value.ToInt64() >> 16) & 0xffff));

        private IntPtr WndProc(IntPtr handle, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_GETMINMAXINFO)
            {
                Marshal.WriteInt32(lParam, 24, smallestWidth); // MINMAXINFO.ptMinTrackSize
                Marshal.WriteInt32(lParam, 28, SmallestHeight);
                return IntPtr.Zero;
            }
            var (x, y) = PointOf(lParam);
            switch (msg)
            {
                case WM_CLOSE: Hide(); return IntPtr.Zero;
                case WM_POSTED:
                    while (posted.TryDequeue(out Action? work)) work();
                    return IntPtr.Zero;
                case WM_TIMER:
                    if (wParam == (IntPtr)1 && visible) Refresh(false);
                    return IntPtr.Zero;
                case WM_SIZE:
                    if (visible) { menu = new(); if (edit != Edit.Box) LeaveEdit(); Refresh(true); }
                    return IntPtr.Zero;
                case WM_PAINT: Paint(); return IntPtr.Zero;
                case WM_ERASEBKGND: return (IntPtr)1;
                case WM_LBUTTONDOWN or WM_LBUTTONDBLCLK:
                    if (visible) OnClick(x, y, msg == WM_LBUTTONDBLCLK);
                    return IntPtr.Zero;
                case WM_RBUTTONDOWN:
                    if (visible) OnRightClick(x, y);
                    return IntPtr.Zero;
                case WM_MOUSEMOVE:
                    if (!visible) return IntPtr.Zero;
                    if (!trackingMouse)
                    {
                        TRACKMOUSEEVENT tracking = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = 2, hwndTrack = hwnd };
                        trackingMouse = TrackMouseEvent(ref tracking);
                    }
                    object? before = HoverPlace(hoverX, hoverY);
                    hoverX = x; hoverY = y;
                    if (!Equals(before, HoverPlace(x, y))) InvalidateRect(hwnd, IntPtr.Zero, false);
                    if (editMouseSelecting && edit != Edit.None) MoveEditCaret(EditCharAt(x), true);
                    else if (scrollDragging) ScrollTo(y);
                    else if (memorySelecting)
                    {
                        // Past the first or last row the memory moves along.
                        if (y < DataTop) Scroll(1);
                        else if (y >= DataBottom) Scroll(-1);
                        if (MemoryHit(x, y, out uint offset, out _, out _) && offset != cursorOffset) SetCursor(offset, true);
                    }
                    return IntPtr.Zero;
                case WM_MOUSELEAVE:
                    trackingMouse = false; hoverX = hoverY = -1;
                    if (visible) InvalidateRect(hwnd, IntPtr.Zero, false);
                    return IntPtr.Zero;
                case WM_LBUTTONUP:
                    if (GetCapture() == hwnd) ReleaseCapture();
                    memorySelecting = scrollDragging = editMouseSelecting = false;
                    return IntPtr.Zero;
                case WM_CAPTURECHANGED:
                    memorySelecting = scrollDragging = editMouseSelecting = false;
                    return IntPtr.Zero;
                case WM_MOUSEWHEEL:
                    if (visible && !settingsVisible && popup == Popup.None && menu.Count == 0 && edit is Edit.None or Edit.Box)
                    {
                        int delta = (short)((wParam.ToInt64() >> 16) & 0xffff) / 120 * 3;
                        POINT point = new POINT { x = x, y = y };
                        ScreenToClient(hwnd, ref point);
                        if (group == 2 && point.x < processorPaneLeft) ScrollCode(delta);
                        else Scroll(delta);
                    }
                    return IntPtr.Zero;
                case WM_KEYDOWN:
                    suppressChar = false;
                    keyRepeats = (lParam.ToInt64() >> 30 & 1) != 0;
                    if (visible) OnKey((int)wParam);
                    return IntPtr.Zero;
                case WM_SYSKEYDOWN:
                    if (wParam != (IntPtr)0x79) break; // F10
                    keyRepeats = (lParam.ToInt64() >> 30 & 1) != 0;
                    if (visible) OnKey(0x79);
                    return IntPtr.Zero;
                case WM_CHAR:
                    if (visible) OnChar((char)(wParam.ToInt64() & 0xffff));
                    return IntPtr.Zero;
            }
            return DefWindowProc(handle, msg, wParam, lParam);
        }

        public void Dispose()
        {
            Hide();
            if (hwnd != IntPtr.Zero) { DestroyWindow(hwnd); hwnd = IntPtr.Zero; }
            if (uiFont != IntPtr.Zero) DeleteObject(uiFont);
            if (subTabFont != IntPtr.Zero) DeleteObject(subTabFont);
            if (monoFont != IntPtr.Zero) DeleteObject(monoFont);
            ReleaseIcons();
            if (smallGlyphFont != IntPtr.Zero) DeleteObject(smallGlyphFont);
            if (measure != IntPtr.Zero) DeleteDC(measure);
            if (changedBrush != IntPtr.Zero) DeleteObject(changedBrush);
            if (background != IntPtr.Zero) DeleteObject(background);
            if (surface != IntPtr.Zero) DeleteObject(surface);
            if (selected != IntPtr.Zero) DeleteObject(selected);
            if (divider != IntPtr.Zero) DeleteObject(divider);
            if (separator != IntPtr.Zero) DeleteObject(separator);
            if (accent != IntPtr.Zero) DeleteObject(accent);
            if (breakpointPause != IntPtr.Zero) DeleteObject(breakpointPause);
            if (breakpointTrace != IntPtr.Zero) DeleteObject(breakpointTrace);
        }

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] private struct TRACKMOUSEEVENT
        {
            public uint cbSize, dwFlags;
            public IntPtr hwndTrack;
            public uint dwHoverTime;
        }
        [StructLayout(LayoutKind.Sequential)] private struct PAINTSTRUCT
        {
            public IntPtr hdc; public int fErase; public RECT rcPaint;
            public int fRestore, fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
        }
        private delegate IntPtr NativeProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASS
        {
            public uint style; public NativeProc lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string? lpszMenuName, lpszClassName;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? value);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WNDCLASS wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int width, int height, IntPtr owner, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursor);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int action);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);
        [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT ps);
        [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT ps);
        [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr hwnd, IntPtr region, bool erase);
        [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint ms, IntPtr callback);
        [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, UIntPtr id);
        [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr GetCapture();
        [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tracking);
        [DllImport("user32.dll")] private static extern short GetKeyState(int key);
        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool EmptyClipboard();
        [DllImport("user32.dll")] private static extern bool CloseClipboard();
        [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr data);
        [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr length);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strikeOut, uint charset, uint outputPrecision, uint clipPrecision, uint quality, uint pitchFamily, string face);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
        [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int index);
        [DllImport("gdi32.dll")] private static extern bool Ellipse(IntPtr dc, int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dc, int x, int y, int width, int height, IntPtr source, int sx, int sy, uint rop);
        [DllImport("gdi32.dll")] private static extern bool GetTextExtentPoint32(IntPtr dc, string text, int length, out SIZE result);
        [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr dc, uint color);
        [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr dc, int mode);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DrawText(IntPtr dc, string text, int length, ref RECT rect, int flags);
        [DllImport("user32.dll")] private static extern int FillRect(IntPtr dc, ref RECT rect, IntPtr brush);
    }
}
