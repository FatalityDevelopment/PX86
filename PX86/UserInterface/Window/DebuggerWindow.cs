using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86
{
    // PX86 owns the window; processor reads and writes remain with each emulator's debugger.
    internal sealed class DebuggerWindow : IDisposable
    {
        private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint WM_PAINT = 0x000F, WM_CLOSE = 0x0010, WM_SIZE = 0x0005, WM_TIMER = 0x0113;
        private const uint WM_ERASEBKGND = 0x0014, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
        private const uint WM_LBUTTONDBLCLK = 0x0203, WM_MOUSEMOVE = 0x0200, WM_MOUSEWHEEL = 0x020A;
        private const uint WM_KEYDOWN = 0x0100, WM_CHAR = 0x0102, WM_CAPTURECHANGED = 0x0215, WM_MOUSELEAVE = 0x02A3;
        private const int DT_LEFT = 0, DT_CENTER = 1, DT_VCENTER = 4, DT_SINGLELINE = 32, DT_NOPREFIX = 0x0800;
        private const int TRANSPARENT = 1, SW_HIDE = 0, SW_SHOW = 5;
        private const int RowHeight = 22, ScrollWidth = 15;
        private const int SubTabTop = 96, SubTabRowHeight = 29;
        private int SubTabBottom => SubTabTop + SubTabRowHeight * subTabRows;
        private int ModeTop => SubTabBottom + 3;
        private int MemoryColumnsTop => ModeTop + 33;
        private int ContentTop => MemoryColumnsTop + 18;
        private int ProcessorContentTop => SubTabBottom + 3;
        private const uint ColorBackground = 0x001A1918, ColorSurface = 0x00292725;
        private const uint ColorSelected = 0x00433427, ColorText = 0x00EFEDEA;
        private const uint ColorMuted = 0x00A6A19B, ColorAccent = 0x00D6AF6B;
        private const uint ColorLine = 0x00383330;
        private const uint ColorBreakpointPause = 0x004B4BDD, ColorBreakpointTrace = 0x00409C45;
        private static int classSerial;
        private readonly Action onHidden;
        private readonly NativeProc proc;
        private IntPtr hwnd, uiFont, subTabFont, monoFont, glyphFont, background, surface, selected, divider, accent, breakpointPause, breakpointTrace;
        private bool visible, settingsVisible;
        private int group, memoryRegion, processor, viewMode, refreshInterval = 250;
        private int toolbarOffset, modeOffset, textOffset, paintedWidth = 900, paintedHeight = 650;
        private const int ToolbarActions = 6;
        private int toolbarShown, modeShown, subTabRows;
        private RECT[] subTabRects = [];
        private int monoWidth = 9, memoryRowBytes = 16;
        private uint memoryOffset;
        private readonly List<string> lines = new();
        private readonly List<uint> lineOffsets = new();
        private readonly List<int> lineWidths = new();
        private readonly List<uint> instructionOffsets = new() { 0 };
        private readonly List<(string Name, string Value)> registers = new();
        private readonly List<string> registerFamilies = new();
        private readonly List<RegisterCell> registerCells = new();
        private readonly List<(string Name, int X, int Row)> registerHeadings = new();
        private int registerTotalRows, selectedRegister = -1;
        private int processorPaneLeft;
        private ulong processorPC;
        private ulong processorAssemblyAddress;
        private int processorAssemblyRegion = -1, processorAssemblyStep = 4;
        private bool processorHasPC, processorAssemblyFollowPC = true;
        private long processorAssemblyManualScrollUntil;
        private readonly List<string> processorAssemblyLines = new();
        private readonly List<ulong> processorAssemblyAddresses = new();
        private (int Processor, int Space, uint Address, byte Type, byte Flags)[] breakpointEntries = [];
        private int MemoryTextX => 17 + monoWidth + 3;
        private int MemoryAsciiStartChar => 12 + memoryRowBytes * 3;

        private sealed class RegisterCell
        {
            public int Index, X, Row, ValueX, ValueWidth, Width;
        }
        private (string Name, uint Start, int Length, int Processor)[] regions = [];
        private int[] memoryTabRegions = [];
        private string[] processors = [];
        private bool selecting, selectionActive, scrollDragging;
        private int selectStartRow, selectStartChar, selectEndRow, selectEndChar;
        private uint selectedMemoryAddress, selectStartMemoryAddress, selectEndMemoryAddress;
        private string selectionCopyText = string.Empty;
        private int editKind, editLine, editRegister, editLength, editX, editY, editWidth;
        private uint editOffset;
        private string editText = string.Empty;
        private bool suppressGotoChar, editMouseSelecting, editOvertype, trackingMouse;
        private int editCaret, editAnchor, editHitLeft, editHitRight, hoverX = -1, hoverY = -1, scrollGrab;
        private bool rowSelected;
        private int selectedRow;
        private string status = string.Empty;

        public bool Visible => visible;
        public DebuggerWindow(IntPtr owner, Action onHidden)
        {
            this.onHidden = onHidden;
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
                unchecked((int)0x80000000), unchecked((int)0x80000000), 950, 730,
                owner, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) return;
            int dark = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
            uiFont = CreateFont(-17, 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            subTabFont = CreateFont(-13, 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            monoFont = CreateFont(-16, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, "Consolas");
            glyphFont = CreateFont(-23, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe MDL2 Assets");
            background = CreateSolidBrush(ColorBackground);
            surface = CreateSolidBrush(ColorSurface);
            selected = CreateSolidBrush(ColorSelected);
            divider = CreateSolidBrush(ColorLine);
            accent = CreateSolidBrush(ColorAccent);
            breakpointPause = CreateSolidBrush(ColorBreakpointPause);
            breakpointTrace = CreateSolidBrush(ColorBreakpointTrace);
            uint stored = Settings.GetU32("debugger_refresh_ms");
            if (stored >= 100 && stored <= 5000) refreshInterval = (int)stored;
        }

        public void Show()
        {
            if (hwnd == IntPtr.Zero || visible) return;
            visible = true;
            memoryRegion = -1;
            processor = toolbarOffset = modeOffset = textOffset = 0;
            memoryOffset = 0;
            viewMode = 0;
            instructionOffsets.Clear(); instructionOffsets.Add(0);
            selecting = selectionActive = scrollDragging = rowSelected = editMouseSelecting = false; selectedRegister = -1;
            selectionCopyText = string.Empty;
            editKind = 0;
            hoverX = hoverY = -1; trackingMouse = false;
            settingsVisible = false;
            processorAssemblyFollowPC = true; processorAssemblyRegion = -1;
            processorAssemblyLines.Clear(); processorAssemblyAddresses.Clear();
            processorAssemblyManualScrollUntil = 0;
            status = string.Empty;
            ShowWindow(hwnd, SW_SHOW);
            Refresh(true);
        }

        public void RefreshAfterAction() => Refresh(true);

        public void Hide()
        {
            if (!visible) return;
            visible = false;
            KillTimer(hwnd, (UIntPtr)1);
            if (selecting || scrollDragging || editMouseSelecting) ReleaseCapture();
            selecting = scrollDragging = selectionActive = rowSelected = editMouseSelecting = false; selectedRegister = -1;
            selectionCopyText = string.Empty;
            editKind = 0;
            lines.Clear(); lineOffsets.Clear(); lineWidths.Clear(); registers.Clear(); registerFamilies.Clear(); registerCells.Clear(); registerHeadings.Clear(); registerTotalRows = 0;
            regions = []; memoryTabRegions = []; processors = []; breakpointEntries = []; processorAssemblyLines.Clear(); processorAssemblyAddresses.Clear(); processorAssemblyRegion = -1;
            ShowWindow(hwnd, SW_HIDE);
            onHidden();
        }

        private int DataTop => group == 2 ? ProcessorContentTop : group == 0 ? ContentTop : 187;
        // Each instruction/register row keeps a fixed height as the window resizes.
        private int DataHeight => Math.Max(1, paintedHeight - DataTop - 3);
        private int AvailableRows => Math.Max(1, DataHeight / RowHeight);
        private int DataBottom => Math.Min(paintedHeight, DataTop + AvailableRows * RowHeight);
        private int RowTop(int row) => DataTop + row * RowHeight;
        private int RowBottom(int row) => Math.Min(paintedHeight, RowTop(row) + RowHeight);
        private int RowAt(int y) => Math.Clamp((y - DataTop) / RowHeight, 0, AvailableRows - 1);
        private int AlignedStep => viewMode switch { 2 => 2, 3 => 4, 4 => 8, _ => 1 };
        private bool AlignedBigEndian => GameConsole.ActiveType == Consoles.N64 && memoryRegion < 3;

        // The PS2 and GBA adapters supply the instruction's bytes in increasing address order.
        // Assembly displays the decoded instruction value, not the raw byte sequence.
        private static bool AssemblyNumericValue(int count) =>
            (GameConsole.ActiveType == Consoles.PS2 && count == 4) ||
            (GameConsole.ActiveType == Consoles.GBA && (count == 2 || count == 4));

        private static string FormatAssemblyValue(byte[] bytes, int offset, int count)
        {
            if (!AssemblyNumericValue(count)) return Convert.ToHexString(bytes, offset, count);
            uint value = bytes[offset] | (uint)bytes[offset + 1] << 8;
            if (count == 4) value |= (uint)bytes[offset + 2] << 16 | (uint)bytes[offset + 3] << 24;
            return value.ToString(count == 4 ? "X8" : "X4");
        }

        private string FormatAlignedValue(byte[] bytes, int offset, int count)
        {
            if (AlignedBigEndian || count == 1) return Convert.ToHexString(bytes, offset, count);
            StringBuilder value = new StringBuilder(count * 2);
            for (int i = count - 1; i >= 0; i--) value.Append(bytes[offset + i].ToString("X2"));
            return value.ToString();
        }
        private static bool IsCpuRegisterRegion(string name) => name is
            "CPU Registers" or "EE Registers" or "IOP Registers" or "VU0 Registers" or "VU1 Registers" or
            "S-CPU Registers" or "SMP Registers" or "GSU Registers" or "R3000A Registers" or "GTE Registers";

        // Display priority only. The integer stored in memoryTabRegions always remains the
        // original backend index used by ReadMemory, WriteMemory and the breakpoint margin.
        private static int MemoryTabPriority(string name)
        {
            if (name is "EE RAM" or "RDRAM" or "WRAM" or "EWRAM") return 0;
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
            if (settingsVisible) { InvalidateRect(hwnd, IntPtr.Zero, false); return; }
            GetClientRect(hwnd, out RECT client);
            paintedWidth = Math.Max(1, client.right);
            paintedHeight = Math.Max(1, client.bottom);
            IConsoleDebugger? debugger = GameConsole.ActiveConsole?.DebuggerWindow;
            lines.Clear(); lineOffsets.Clear(); lineWidths.Clear(); registers.Clear(); registerFamilies.Clear(); registerCells.Clear(); registerHeadings.Clear(); registerTotalRows = 0;
            // Keep the last complete instruction snapshot until its replacement is ready.
            // A transient read failure must not blank the processor assembly pane.
            if (debugger == null)
            {
                lines.Add("No active debugger backend.");
                InvalidateRect(hwnd, IntPtr.Zero, false);
                return;
            }
            breakpointEntries = debugger.Breakpoints();
            if (group == 0 || group == 2) regions = debugger.MemoryRegions();
            if (group == 0)
            {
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
                LayoutSubTabs(ActiveSubTabs());
                if (memoryTabRegions.Length != 0)
                {
                    if (Array.IndexOf(memoryTabRegions, memoryRegion) < 0) memoryRegion = memoryTabRegions[0];
                    var region = regions[memoryRegion];
                    int usable = Math.Max(90, paintedWidth - MemoryTextX - 30 - ScrollWidth);
                    // Each byte occupies three hexadecimal characters and one ASCII character.
                    memoryRowBytes = Math.Clamp((usable / Math.Max(1, monoWidth) - 13) / 4, 1, 128);
                    if (viewMode != 0 && viewMode != 1) memoryRowBytes = AlignedStep;
                    if (memoryOffset >= region.Length) memoryOffset = 0;
                    int count = AvailableRows + 1;
                    int rowSize = viewMode == 0 ? (GameConsole.ActiveType == Consoles.Xbox && region.Processor == 0 ? 15 : 8) : viewMode == 1 ? memoryRowBytes : AlignedStep;
                    long available = (long)region.Length - memoryOffset;
                    // A VU microprogram consists of two independent 32-bit instruction words.
                    // Supply the half-pair prefix to the disassembler so its offset always
                    // identifies whether the current word is the lower or upper instruction.
                    int prefix = viewMode == 0 && GameConsole.ActiveType == Consoles.PS2 &&
                        (region.Name == "VU0 Code" || region.Name == "VU1 Code") ? (int)(memoryOffset & 4u) : 0;
                    int fetch = available > 0 ? (int)Math.Min((long)count * rowSize + 8 + prefix, available + prefix) : 0;
                    byte[] data = new byte[fetch];
                    int received = 0;
                    while (received < fetch)
                    {
                        int lengthToRead = Math.Min(4096, fetch - received);
                        byte[] segment;
                        lock (UnifiedMemory.PageLock) { UnifiedMemory.Commit(); segment = debugger.ReadMemory(memoryRegion, memoryOffset - (uint)prefix + (uint)received, lengthToRead); }
                        if (segment.Length != lengthToRead) break;
                        Buffer.BlockCopy(segment, 0, data, received, segment.Length);
                        received += segment.Length;
                    }
                    if (received != fetch) Array.Resize(ref data, received);
                    int position = prefix;
                    for (int row = 0; row < count && position < data.Length; row++)
                    {
                        uint address = unchecked(region.Start + memoryOffset + (uint)(position - prefix));
                        int n;
                        string value;
                        if (viewMode == 0)
                        {
                            string decoded = debugger.Disassemble(region.Processor, data, position, address, out int width);
                            n = Math.Clamp(width, 1, Math.Min(GameConsole.ActiveType == Consoles.Xbox && region.Processor == 0 ? 15 : 8, data.Length - position));
                            string raw = FormatAssemblyValue(data, position, n);
                            value = address.ToString("X8") + "  " + raw.PadRight(GameConsole.ActiveType == Consoles.Xbox && region.Processor == 0 ? 30 : 18) + " " + decoded;
                            uint next = memoryOffset + (uint)(position - prefix + n);
                            if (next > instructionOffsets[^1]) instructionOffsets.Add(next);
                        }
                        else if (viewMode == 1)
                        {
                            n = Math.Min(memoryRowBytes, data.Length - position);
                            StringBuilder hex = new StringBuilder(n * 3);
                            StringBuilder ascii = new StringBuilder(n);
                            for (int j = 0; j < n; j++)
                            {
                                byte b = data[position + j];
                                if (j != 0) hex.Append(' ');
                                hex.Append(b.ToString("X2"));
                                ascii.Append(b >= 32 && b <= 126 ? (char)b : '.');
                            }
                            // Reserve the full hex width on a partial final row, keeping ASCII in a fixed column.
                            value = address.ToString("X8") + "  " + hex.ToString().PadRight(memoryRowBytes * 3 - 1) + "  |" + ascii + "|";
                        }
                        else
                        {
                            n = Math.Min(AlignedStep, data.Length - position);
                            string raw = FormatAlignedValue(data, position, n);
                            value = address.ToString("X8") + "  " + (viewMode == 4 && n == 8 ? raw[..8] + " " + raw[8..] : raw);
                        }
                        lineOffsets.Add(memoryOffset + (uint)(position - prefix));
                        lineWidths.Add(n);
                        lines.Add(value);
                        position += n;
                    }
                }
            }
            else if (group == 1)
            {
                subTabRows = 0;
                subTabRects = [];
                processors = debugger.Processors();
                var entries = breakpointEntries;
                if (entries.Length == 0) lines.Add("No breakpoints.");
                foreach (var entry in entries)
                {
                    string name = (uint)entry.Processor < (uint)processors.Length ? processors[entry.Processor] : "CPU " + entry.Processor;
                    string at = entry.Space == 0 ? $"{entry.Address:X8}" : $"S{entry.Space}:{entry.Address:X8}";
                    lines.Add($"{name,-14} {at}  Type {entry.Type:X2}  Flags {entry.Flags:X2}");
                }
            }
            else
            {
                processors = debugger.Processors();
                LayoutSubTabs(processors);
                if (processors.Length != 0)
                {
                    processor = Math.Clamp(processor, 0, processors.Length - 1);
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
                    RefreshProcessorAssembly(debugger);
                    BuildRegisterLayout();
                }
            }
            textOffset = Math.Clamp(textOffset, 0, Math.Max(0, (group == 2 ? registerTotalRows : lines.Count) - AvailableRows));
            InvalidateRect(hwnd, IntPtr.Zero, false);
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
                families[f] = (family.Name, family.Indices, labelWidth + valueWidth + 13, labelWidth, valueWidth);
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
            // Fixed per-ISA widths: address (8), raw instruction (8), separators,
            // and the longest instruction emitted by that processor's disassembler.
            // These are static pixel widths, never measured from visible rows;
            // changing processors or resizing does not resize the debugger window.
            int assemblyWidth = GameConsole.ActiveType switch
            {
                Consoles.PS2 => processor switch { 1 or 2 => 564, 3 => 428, _ => 436 },
                Consoles.N64 => processor switch { 2 => 328, _ => 436 },
                Consoles.SNES => processor switch { 1 => 410, 2 => 392, _ => 436 },
                Consoles.NES => 392,
                Consoles.GameBoy or Consoles.GameBoyColor => 392,
                Consoles.GBA => 970,
                Consoles.PS1 => 436,
                _ => 436
            };
            processorPaneLeft = assemblyWidth;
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
            Fill(dc, processorPaneLeft - 1, ProcessorContentTop - 4, 1, paintedHeight - ProcessorContentTop - 10, divider);
            foreach (var heading in registerHeadings)
            {
                int local = heading.Row - textOffset;
                if (local >= 0 && local < AvailableRows)
                    DrawTextLine(dc, heading.Name, heading.X, RowTop(local),
                        Math.Max(0, paintedWidth - heading.X - ScrollWidth - 5), RowBottom(local) - RowTop(local), ColorAccent, monoFont);
            }
            foreach (RegisterCell cell in registerCells)
            {
                int local = cell.Row - textOffset;
                if (local < 0 || local >= AvailableRows) continue;
                int y = RowTop(local), h = RowBottom(local) - y;
                var item = registers[cell.Index];
                if (selectedRegister == cell.Index)
                    Fill(dc, cell.ValueX - 2, y + 1, cell.ValueWidth, h - 2, selected);
                DrawTextLine(dc, RegisterLabel(item.Name), cell.X, y, cell.ValueX - cell.X - 3, h - 1, ColorMuted, monoFont);
                DrawTextLine(dc, item.Value, cell.ValueX, y, cell.ValueWidth, h - 1, ColorText, monoFont);
            }
        }

        private static uint CanonicalAddress(uint address) =>
            address >= 0x80000000u && address < 0xC0000000u ? address & 0x1FFFFFFFu : address;

        private int BreakpointProcessor(int current)
        {
            if (GameConsole.ActiveType == Consoles.PS2)
                return current == 3 ? 1 : current == 0 ? 0 : -1;
            return current;
        }

        private int BreakpointMarker(int current, uint address)
        {
            int cpu = BreakpointProcessor(current);
            if (cpu < 0) return 0;
            uint physical = CanonicalAddress(address);
            foreach (var entry in breakpointEntries)
                if (entry.Processor == cpu && entry.Space == 0 && entry.Type != 0 &&
                    (entry.Address == address || CanonicalAddress(entry.Address) == physical ||
                        (GameConsole.ActiveType == Consoles.N64 && current == 1 &&
                            (entry.Address & 0xFFFu) == (address & 0xFFFu))))
                    return entry.Type == 1 || (entry.Flags & 1) != 0 ? 1 : 2;
            return 0;
        }

        private int BreakpointMarkerSpan(int current, uint address, int byteWidth)
        {
            int cpu = BreakpointProcessor(current);
            if (cpu < 0 || byteWidth < 1) return 0;
            uint first = CanonicalAddress(address);
            int marker = 0;
            foreach (var entry in breakpointEntries)
            {
                if (entry.Processor != cpu || entry.Space != 0 || entry.Type == 0) continue;
                uint point = CanonicalAddress(entry.Address);
                if ((point >= first && (ulong)point - first < (uint)byteWidth) ||
                    (GameConsole.ActiveType == Consoles.N64 && current == 1 &&
                        (entry.Address & 0xFFFu) >= (address & 0xFFFu) &&
                        (ulong)((entry.Address & 0xFFFu) - (address & 0xFFFu)) < (uint)byteWidth))
                {
                    if (entry.Type == 1 || (entry.Flags & 1) != 0) return 1;
                    marker = 2;
                }
            }
            return marker;
        }

        private void PaintBreakpointMarker(IntPtr dc, int x, int y, int kind)
        {
            if (kind == 0) return;
            IntPtr oldBrush = SelectObject(dc, kind == 1 ? breakpointPause : breakpointTrace);
            IntPtr oldPen = SelectObject(dc, GetStockObject(8)); // NULL_PEN: solid circle without an outline.
            Ellipse(dc, x, y + 7, x + 8, y + 15);
            SelectObject(dc, oldPen);
            SelectObject(dc, oldBrush);
        }

        private void RefreshProcessorAssembly(IConsoleDebugger debugger)
        {
            ulong pc = debugger.ExecutionPC(processor);
            processorHasPC = pc != ulong.MaxValue;
            if (!processorHasPC)
            {
                processorAssemblyLines.Clear(); processorAssemblyAddresses.Clear();
                return;
            }
            processorPC = pc;
            processorAssemblyStep = GameConsole.ActiveType switch
            {
                Consoles.PS2 or Consoles.GBA or Consoles.N64 or Consoles.PS1 => 4,
                Consoles.Xbox when processor != 0 => 4,
                Consoles.Dreamcast => processor == 0 ? 2 : 4,
                _ => 1
            };
            if (processorAssemblyRegion != -2)
            {
                processorAssemblyRegion = -2;
                processorAssemblyFollowPC = true;
                processorAssemblyManualScrollUntil = 0;
                processorAssemblyAddress = pc;
            }
            if (!processorAssemblyFollowPC && !debugger.Paused &&
                Environment.TickCount64 >= processorAssemblyManualScrollUntil)
                processorAssemblyFollowPC = true;

            // Variable-length ISAs have no fixed instruction preceding the PC.
            // Decode forward from the real PC rather than guessing row boundaries.
            bool xboxCpu = GameConsole.ActiveType == Consoles.Xbox && processor == 0;
            bool variableLength = xboxCpu || GameConsole.ActiveType is Consoles.SNES or Consoles.NES or Consoles.GameBoy or Consoles.GameBoyColor;
            if (processorAssemblyFollowPC)
            {
                if (variableLength || pc < processorAssemblyAddress ||
                    pc >= processorAssemblyAddress + (ulong)Math.Max(1, AvailableRows) * (ulong)processorAssemblyStep)
                    processorAssemblyAddress = pc;
            }
            // VU microcode consists of two distinct 32-bit words per pair.
            // Keep the first read pair-aligned so the lower/upper decoder stays correct.
            bool vu = GameConsole.ActiveType == Consoles.PS2 && (processor == 1 || processor == 2);
            if (vu) processorAssemblyAddress &= ~7UL;

            int fetch = Math.Min(4096, (AvailableRows + 2) * (xboxCpu ? 15 : variableLength ? 4 : 8));
            byte[] data;
            lock (UnifiedMemory.PageLock) { UnifiedMemory.Commit(); data = debugger.ReadExecution(processor, processorAssemblyAddress, fetch); }
            if (data.Length == 0 && processorAssemblyFollowPC && processorAssemblyAddress != pc)
            {
                processorAssemblyAddress = vu ? pc & ~7UL : pc;
                lock (UnifiedMemory.PageLock) { UnifiedMemory.Commit(); data = debugger.ReadExecution(processor, processorAssemblyAddress, fetch); }
            }
            List<string> nextLines = new List<string>(AvailableRows + 1);
            List<ulong> nextAddresses = new List<ulong>(AvailableRows + 1);
            int unit = Math.Max(1, debugger.AddressUnit(processor));
            for (int pos = 0; pos < data.Length && nextLines.Count <= AvailableRows;)
            {
                ulong address = processorAssemblyAddress + (uint)(pos / unit);
                if (GameConsole.ActiveType is Consoles.NES or Consoles.GameBoy or Consoles.GameBoyColor)
                    address &= 0xFFFFUL;
                else if (GameConsole.ActiveType == Consoles.SNES)
                    address = (processorAssemblyAddress & ~0xFFFFUL) | (address & 0xFFFFUL);
                string decoded = debugger.Disassemble(processor, data, pos, (uint)address, out int width);
                int step = Math.Clamp(width, unit, Math.Min(xboxCpu ? 15 : 8, data.Length - pos));
                string raw = FormatAssemblyValue(data, pos, step);
                nextAddresses.Add(address);
                nextLines.Add(((uint)address).ToString("X8") + "  " + raw.PadRight(xboxCpu ? 30 : 8) + " " + decoded);
                pos += step;
            }
            processorAssemblyLines.Clear(); processorAssemblyLines.AddRange(nextLines);
            processorAssemblyAddresses.Clear(); processorAssemblyAddresses.AddRange(nextAddresses);
        }

        private void ScrollProcessorAssembly(int delta)
        {
            if (processorAssemblyRegion != -2) return;
            long move = -(long)delta * processorAssemblyStep;
            if (move < 0)
                processorAssemblyAddress = processorAssemblyAddress < (ulong)-move ? 0 : processorAssemblyAddress - (ulong)-move;
            else
                processorAssemblyAddress = ulong.MaxValue - processorAssemblyAddress < (ulong)move ?
                    ulong.MaxValue & ~3UL : processorAssemblyAddress + (ulong)move;
            if (GameConsole.ActiveType == Consoles.N64 && processor == 1 && processorAssemblyAddress >= 0x1000)
                processorAssemblyAddress = 0xFFC;
            processorAssemblyFollowPC = false;
            processorAssemblyManualScrollUntil = Environment.TickCount64 + 1500;
            Refresh(true);
        }

        private void PaintProcessorAssembly(IntPtr dc)
        {
            int width = processorPaneLeft - MemoryTextX - 8;
            for (int i = 0; i < processorAssemblyLines.Count && i < AvailableRows; i++)
            {
                int y = RowTop(i), h = RowBottom(i) - y;
                if ((i & 1) == 1) Fill(dc, 12, y, processorPaneLeft - 13, h - 1, surface);
                ulong address = processorAssemblyAddresses[i];
                if (processorHasPC && address == processorPC)
                    Fill(dc, MemoryTextX - 2, y + 1, processorPaneLeft - MemoryTextX - 5, h - 2, selected);
                PaintBreakpointMarker(dc, 17, y, BreakpointMarker(processor, (uint)address));
                DrawTextLine(dc, processorAssemblyLines[i], MemoryTextX, y, width, h - 1, ColorText, monoFont);
                Fill(dc, 12, y + h - 1, processorPaneLeft - 13, 1, divider);
            }
            Fill(dc, MemoryTextX - 4, DataTop, 1, Math.Min(DataHeight, RowTop(Math.Min(AvailableRows, processorAssemblyLines.Count)) - DataTop), divider);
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

        private bool Hover(int x, int y, int width, int height) => hoverX >= x && hoverX < x + width && hoverY >= y && hoverY < y + height;
        private int HoverCell(int x, int y)
        {
            if (x < 0 || y < 0) return -1;
            if (y >= 8 && y < 44)
            {
                bool overflow = toolbarShown < ToolbarActions;
                if (overflow && x >= 9 && x < 37) return 100;
                if (overflow && x >= paintedWidth - 38 && x < paintedWidth - 10) return 101;
                int left = overflow ? 42 : 12;
                if (x >= left && (x - left) / 44 < toolbarShown && (x - left) % 44 < 38)
                    return 110 + toolbarOffset + (x - left) / 44;
            }
            if (y >= 54 && y < 90)
            {
                if (x >= 12 && x < paintedWidth - 12)
                    return 210 + Math.Min(2, (int)((long)(x - 12) * 3 / Math.Max(1, paintedWidth - 24)));
            }
            else if (group != 1 && !settingsVisible && y >= SubTabTop && y < SubTabBottom)
            {
                string[] names = ActiveSubTabs();
                for (int i = 0; i < names.Length; i++)
                {
                    RECT rect = subTabRects[i];
                    if (x >= rect.left && x < rect.right && y >= rect.top && y < rect.bottom)
                        return 310 + i;
                }
            }
            if (y >= ModeTop && y < ModeTop + 31 && group == 0 && !settingsVisible)
            {
                bool overflow = modeShown < 5;
                if (overflow && x >= 12 && x < 38) return 400;
                if (overflow && x >= paintedWidth - 38 && x < paintedWidth - 12) return 401;
                int left = overflow ? 38 : 12;
                int width = Math.Max(1, (paintedWidth - left - (overflow ? 38 : 12)) / Math.Max(1, modeShown));
                if (x >= left && (x - left) / width < modeShown) return 410 + modeOffset + (x - left) / width;
            }
            if (settingsVisible && y >= 118 && y < 153)
            {
                if (x >= 230 && x < 266) return 500;
                if (x >= 276 && x < 312) return 501;
            }
            if (editKind == 1 && y >= 195 && y < 227)
            {
                int left = Math.Max(15, (paintedWidth - 365) / 2);
                if (x >= left + 181 && x < left + 259) return 600;
                if (x >= left + 266 && x < left + 360) return 601;
            }
            return 0;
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

        private void PaintSubTabs(IntPtr dc, string[] names, int active)
        {
            for (int i = 0; i < names.Length; i++)
            {
                RECT rect = subTabRects[i];
                int w = rect.right - rect.left;
                bool hovered = Hover(rect.left, rect.top, w, SubTabRowHeight);
                Fill(dc, rect.left, rect.top + (i == active ? 0 : 2), w - 1,
                    i == active ? SubTabRowHeight : SubTabRowHeight - 2,
                    i == active || hovered ? selected : surface);
                DrawTextLine(dc, SubTabLabel(names[i]), rect.left + 2, rect.top,
                    Math.Max(1, w - 5), SubTabRowHeight - 2,
                    i == active || hovered ? ColorAccent : ColorText, subTabFont, DT_CENTER);
                if (i == active) Fill(dc, rect.left, rect.bottom - 3, w - 1, 3, accent);
                else Fill(dc, rect.right - 2, rect.top + 6, 1, SubTabRowHeight - 12, divider);
            }
        }

        private void PaintMainTabs(IntPtr dc)
        {
            string[] names = ["Memory", "Breakpoints", "Processors"];
            int available = Math.Max(1, paintedWidth - 24);
            for (int i = 0; i < names.Length; i++)
            {
                int left = 12 + (int)((long)available * i / 3);
                int right = 12 + (int)((long)available * (i + 1) / 3);
                int width = right - left;
                bool hovered = Hover(left, 54, width, 36);
                Fill(dc, left, 54 + (i == group ? 0 : 3), width - 1,
                    i == group ? 36 : 32, i == group || hovered ? selected : surface);
                DrawTextLine(dc, names[i], left + 4, 54, width - 9, 33,
                    i == group || hovered ? ColorAccent : ColorText, uiFont, DT_CENTER);
                if (i == group) Fill(dc, left, 87, width - 1, 3, accent);
                else Fill(dc, right - 2, 61, 1, 19, divider);
            }
        }

        private void PaintToolbar(IntPtr dc)
        {
            bool paused = GameConsole.ActiveConsole?.DebuggerWindow?.Paused == true;
            string[] glyphs = [paused ? "\uE768" : "\uE769", "\uE72C", "\uE74E", "\uE896", "\uE722", "\uE713"];
            int total = glyphs.Length;
            toolbarShown = Math.Max(1, Math.Min(total, (paintedWidth - 24) / 44));
            if (toolbarShown < total) toolbarShown = Math.Max(1, Math.Min(total, (paintedWidth - 80) / 44));
            bool overflow = toolbarShown < total;
            int left = overflow ? 42 : 12;
            if (overflow)
            {
                Fill(dc, 9, 8, 28, 36, Hover(9, 8, 28, 36) ? selected : surface);
                Fill(dc, paintedWidth - 38, 8, 28, 36, Hover(paintedWidth - 38, 8, 28, 36) ? selected : surface);
                DrawTextLine(dc, "‹", 9, 8, 28, 36, toolbarOffset > 0 ? ColorAccent : ColorMuted, uiFont, DT_CENTER);
                DrawTextLine(dc, "›", paintedWidth - 38, 8, 28, 36, toolbarOffset + toolbarShown < total ? ColorAccent : ColorMuted, uiFont, DT_CENTER);
            }
            toolbarOffset = Math.Clamp(toolbarOffset, 0, Math.Max(0, total - toolbarShown));
            for (int i = 0; i < toolbarShown; i++)
            {
                int action = toolbarOffset + i;
                int x = left + i * 44;
                bool highlighted = Hover(x, 8, 38, 36) || settingsVisible && action == 5;
                Fill(dc, x, 8, 38, 36, highlighted ? selected : surface);
                DrawTextLine(dc, glyphs[action], x + 1, 9, 36, 34, highlighted ? ColorText : ColorAccent, glyphFont, DT_CENTER);
                // Descriptive tooltips are painted after the rest of the window.
            }
        }

        private void PaintToolbarTooltip(IntPtr dc)
        {
            if (hoverY < 8 || hoverY >= 44) return;
            int cell = HoverCell(hoverX, hoverY);
            string label;
            if (cell == 100) label = "Previous actions";
            else if (cell == 101) label = "Next actions";
            else if (cell >= 110 && cell < 110 + ToolbarActions)
            {
                bool paused = GameConsole.ActiveConsole?.DebuggerWindow?.Paused == true;
                label = (cell - 110) switch
                {
                    0 => paused ? "Resume emulator" : "Pause emulator",
                    1 => "Restart emulator", 2 => "Save states", 3 => "Dump memory",
                    4 => "Capture screenshot", 5 => "Debugger settings", _ => string.Empty
                };
            }
            else return;
            int width = label.Length * 9 + 18;
            int buttonX;
            int buttonWidth;
            if (cell == 100) { buttonX = 9; buttonWidth = 28; }
            else if (cell == 101) { buttonX = paintedWidth - 38; buttonWidth = 28; }
            else
            {
                bool overflow = toolbarShown < ToolbarActions;
                buttonX = (overflow ? 42 : 12) + (cell - 110 - toolbarOffset) * 44;
                buttonWidth = 38;
            }
            int x = Math.Clamp(buttonX + buttonWidth / 2, 8, Math.Max(8, paintedWidth - width - 8));
            Fill(dc, x, 48, width, 29, selected);
            Fill(dc, x, 76, width, 2, accent);
            DrawTextLine(dc, label, x + 9, 49, width - 16, 26, ColorText, uiFont);
        }

        private void PaintModes(IntPtr dc)
        {
            string[] names = ["Assembly", "Aligned 8", "Aligned 16", "Aligned 32", "Aligned 64"];
            modeShown = paintedWidth >= 630 ? 5 : Math.Max(1, (paintedWidth - 65) / 105);
            modeOffset = Math.Clamp(modeOffset, 0, Math.Max(0, 5 - modeShown));
            bool overflow = modeShown < 5;
            int left = overflow ? 38 : 12;
            int available = Math.Max(1, paintedWidth - left - (overflow ? 38 : 12));
            int width = Math.Max(1, available / modeShown);
            if (overflow)
            {
                DrawTextLine(dc, "‹", 12, ModeTop, 25, 30, modeOffset > 0 ? ColorAccent : ColorMuted, uiFont, DT_CENTER);
                DrawTextLine(dc, "›", paintedWidth - 38, ModeTop, 25, 30, modeOffset + modeShown < 5 ? ColorAccent : ColorMuted, uiFont, DT_CENTER);
            }
            for (int i = 0; i < modeShown; i++)
            {
                int m = i + modeOffset;
                bool highlighted = Hover(left + i * width, ModeTop, width - 4, 31);
                if (highlighted) Fill(dc, left + i * width, ModeTop, width - 4, 31, selected);
                DrawTextLine(dc, (viewMode == m ? "●  " : "○  ") + names[m], left + i * width, ModeTop, width - 4, 30,
                    viewMode == m || highlighted ? ColorAccent : ColorText, uiFont, DT_CENTER);
            }
        }

        private bool MemoryRowContains(int row, uint address)
        {
            return (uint)row < (uint)lineOffsets.Count &&
                (ulong)address >= lineOffsets[row] &&
                (ulong)address < (ulong)lineOffsets[row] + (uint)lineWidths[row];
        }

        private void PaintScrollBar(IntPtr dc)
        {
            int total;
            int first;
            if (group == 0 && regions.Length != 0)
            {
                int step = viewMode == 1 ? memoryRowBytes : viewMode == 0 ? 4 : AlignedStep;
                total = Math.Max(1, (regions[memoryRegion].Length + step - 1) / step);
                first = (int)(memoryOffset / (uint)step);
            }
            else { total = group == 2 ? registerTotalRows : lines.Count; first = textOffset; }
            int available = AvailableRows;
            int height = DataHeight;
            int top = DataTop, x = paintedWidth - ScrollWidth - 3;
            Fill(dc, x, top, ScrollWidth, height, surface);
            if (total <= available) return;
            int thumbHeight = Math.Clamp((int)((long)height * available / total), 22, height);
            int thumbTop = top + (int)((long)(height - thumbHeight) * Math.Clamp(first, 0, total - available) / (total - available));
            Fill(dc, x + 2, thumbTop, ScrollWidth - 4, thumbHeight, selected);
            Fill(dc, x + 4, thumbTop + 2, ScrollWidth - 8, Math.Max(1, thumbHeight - 4), accent);
        }

        // Custom inline editing: no Windows edit controls. Selection and caret are character-indexed.
        private void PaintEditField(IntPtr dc, int x, int y, int width, int height)
        {
            Fill(dc, x, y, width, height, background);
            int from = Math.Min(editAnchor, editCaret);
            int to = Math.Max(editAnchor, editCaret);
            if (from != to)
                Fill(dc, x + 3 + from * monoWidth, y + 3, (to - from) * monoWidth, height - 6, selected);
            DrawTextLine(dc, editText, x + 3, y, width - 6, height, ColorText, monoFont);
            Fill(dc, x + 3 + editCaret * monoWidth, y + 4, 2, height - 8, accent);
        }

        private void MoveEditCaret(int next, bool extend)
        {
            editCaret = Math.Clamp(next, 0, editText.Length);
            if (!extend) editAnchor = editCaret;
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        private void ClickEditCaret(int x, int textX)
        {
            MoveEditCaret((x - textX + monoWidth / 2) / monoWidth, false);
            editMouseSelecting = true;
            SetCapture(hwnd);
        }

        private void EraseEditSelection()
        {
            int from = Math.Min(editAnchor, editCaret), to = Math.Max(editAnchor, editCaret);
            if (from == to) return;
            editText = editText.Remove(from, to - from);
            editCaret = editAnchor = from;
        }

        private void EditBackspace()
        {
            if (editAnchor != editCaret) EraseEditSelection();
            else if (editCaret > 0)
            {
                editText = editText.Remove(--editCaret, 1);
                editAnchor = editCaret;
            }
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        private void EditDelete()
        {
            if (editAnchor != editCaret) EraseEditSelection();
            else if (editCaret < editText.Length) editText = editText.Remove(editCaret, 1);
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        private void EditInsert(string value)
        {
            if (value.Length == 0) return;
            foreach (char c in value) if (!Uri.IsHexDigit(c)) return;
            int selectedLength = Math.Abs(editCaret - editAnchor);
            int limit = editKind == 1 ? 8 : editKind == 2 ? 4096 : 64;
            if (editText.Length - selectedLength + value.Length > limit) return;
            EraseEditSelection();
            if (editOvertype && editCaret + value.Length <= editText.Length)
                editText = editText.Remove(editCaret, value.Length);
            editText = editText.Insert(editCaret, value.ToUpperInvariant());
            editCaret += value.Length;
            editAnchor = editCaret;
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        private bool EditFieldHit(int x, int y)
        {
            if (editKind == 0) return false;
            if (editKind == 1)
            {
                int left = Math.Max(15, (paintedWidth - 365) / 2);
                if (y >= 195 && y < 227 && x >= left && x < left + 173)
                { ClickEditCaret(x, left + 3); return true; }
                return false;
            }
            if (y >= editY && y < Math.Min(DataBottom, editY + RowHeight) && x >= editHitLeft && x < editHitRight)
            { ClickEditCaret(x, editX + 1); return true; }
            return false;
        }

        private void Paint()
        {
            IntPtr dc = BeginPaint(hwnd, out PAINTSTRUCT paint);
            if (dc == IntPtr.Zero) return;
            GetClientRect(hwnd, out RECT bounds);
            paintedWidth = Math.Max(1, bounds.right);
            paintedHeight = Math.Max(1, bounds.bottom);
            IntPtr buffer = CreateCompatibleDC(dc), bitmap = CreateCompatibleBitmap(dc, paintedWidth, paintedHeight);
            IntPtr former = IntPtr.Zero, target = dc;
            if (buffer != IntPtr.Zero && bitmap != IntPtr.Zero) { former = SelectObject(buffer, bitmap); target = buffer; }
            Fill(target, 0, 0, paintedWidth, paintedHeight, background);
            SetBkMode(target, TRANSPARENT);
            if (monoFont != IntPtr.Zero)
            {
                SelectObject(target, monoFont);
                if (GetTextExtentPoint32(target, "0", 1, out SIZE metric) && metric.cx > 0) monoWidth = metric.cx;
            }
            PaintToolbar(target);
            if (settingsVisible)
            {
                DrawTextLine(target, "Debugger Settings", 18, 64, paintedWidth - 34, 35, ColorAccent, uiFont);
                DrawTextLine(target, "Refresh: " + refreshInterval + " ms", 20, 118, 200, 34, ColorText, uiFont);
                Fill(target, 230, 118, 36, 34, Hover(230, 118, 36, 34) ? selected : surface);
                Fill(target, 276, 118, 36, 34, Hover(276, 118, 36, 34) ? selected : surface);
                DrawTextLine(target, "−", 230, 118, 36, 34, ColorText, uiFont, DT_CENTER);
                DrawTextLine(target, "+", 276, 118, 36, 34, ColorText, uiFont, DT_CENTER);
                DrawTextLine(target, "Live reads stop when this window is hidden.", 20, 166, paintedWidth - 32, 28, ColorMuted, uiFont);
            }
            else
            {
                PaintMainTabs(target);
                if (group != 1)
                {
                    PaintSubTabs(target, ActiveSubTabs(), group == 0 ? Array.IndexOf(memoryTabRegions, memoryRegion) : processor);
                }
                if (group == 0) PaintModes(target);
                if (group != 2) Fill(target, 12, DataTop - 4, paintedWidth - 42, 1, divider);
                if (group == 0 && regions.Length != 0)
                {
                    string columns = viewMode == 1 ? "ADDRESS   HEX BYTES".PadRight(MemoryAsciiStartChar) + "TEXT" :
                        viewMode == 0 ? "ADDRESS   INSTRUCTION         DISASSEMBLY" : "ADDRESS   DATA";
                    DrawTextLine(target, columns, MemoryTextX, MemoryColumnsTop, paintedWidth - MemoryTextX - 25, 16, ColorMuted, monoFont);
                }
                else if (group == 1)
                    DrawTextLine(target, "PROCESSOR      ADDRESS   TYPE / FLAGS", 17, 167, paintedWidth - 45, 16, ColorMuted, monoFont);
                if (group == 2) PaintRegisters(target);
                int first = group == 0 ? 0 : textOffset;
                for (int i = first; group != 2 && i < lines.Count && i - first < AvailableRows; i++)
                {
                    int local = i - first;
                    int y = RowTop(local), h = RowBottom(local) - y;
                    if ((local & 1) == 1) Fill(target, 12, y, paintedWidth - 42, h - 1, surface);
                    if (rowSelected && (group == 0 ? MemoryRowContains(local, selectedMemoryAddress) : selectedRow == i))
                        Fill(target, 12, y, paintedWidth - 42, h - 1, selected);
                    Fill(target, 12, y + h - 1, paintedWidth - 42, 1, divider);
                    if (selectionActive)
                    {
                        if (group == 0 && local < lineOffsets.Count)
                        {
                            bool backwards = selectStartMemoryAddress > selectEndMemoryAddress ||
                                (selectStartMemoryAddress == selectEndMemoryAddress && selectStartChar > selectEndChar);
                            uint firstAddress = backwards ? selectEndMemoryAddress : selectStartMemoryAddress;
                            uint lastAddress = backwards ? selectStartMemoryAddress : selectEndMemoryAddress;
                            int firstChar = backwards ? selectEndChar : selectStartChar;
                            int lastChar = backwards ? selectStartChar : selectEndChar;
                            if ((ulong)lineOffsets[local] <= lastAddress &&
                                (ulong)lineOffsets[local] + (uint)lineWidths[local] > firstAddress)
                            {
                                int begin = MemoryRowContains(local, firstAddress) ? firstChar : 0;
                                int end = MemoryRowContains(local, lastAddress) ? lastChar : lines[i].Length;
                                begin = Math.Clamp(begin, 0, lines[i].Length);
                                end = Math.Clamp(end, begin, lines[i].Length);
                                Fill(target, MemoryTextX + begin * monoWidth, y + 1, (end - begin) * monoWidth, h - 3, selected);
                            }
                        }
                        else if (group != 0)
                        {
                            int beginRow = Math.Min(selectStartRow, selectEndRow), endRow = Math.Max(selectStartRow, selectEndRow);
                            if (i >= beginRow && i <= endRow)
                            {
                                bool backwards = selectStartRow > selectEndRow ||
                                    (selectStartRow == selectEndRow && selectStartChar > selectEndChar);
                                int begin = i == (backwards ? selectEndRow : selectStartRow) ?
                                    (backwards ? selectEndChar : selectStartChar) : 0;
                                int end = i == (backwards ? selectStartRow : selectEndRow) ?
                                    (backwards ? selectStartChar : selectEndChar) : lines[i].Length;
                                begin = Math.Clamp(begin, 0, lines[i].Length);
                                end = Math.Clamp(end, begin, lines[i].Length);
                                Fill(target, 17 + begin * monoWidth, y + 1, (end - begin) * monoWidth, h - 3, selected);
                            }
                        }
                    }
                    if (group == 0 && local < lineOffsets.Count)
                        PaintBreakpointMarker(target, 17, y, BreakpointMarkerSpan(regions[memoryRegion].Processor,
                            unchecked(regions[memoryRegion].Start + lineOffsets[local]), lineWidths[local]));
                    DrawTextLine(target, lines[i], group == 0 ? MemoryTextX : 17, y,
                        paintedWidth - (group == 0 ? MemoryTextX + 31 : 51), h - 1, ColorText, monoFont);
                }
                if (group == 0)
                    Fill(target, MemoryTextX - 4, DataTop, 1,
                        Math.Min(DataHeight, RowTop(Math.Min(AvailableRows, lineOffsets.Count)) - DataTop), divider);
                PaintScrollBar(target);
                if (status.Length != 0)
                    DrawTextLine(target, status, 16, paintedHeight - 24, paintedWidth - 33, 20, ColorAccent, uiFont);
                if (editKind != 0)
                {
                    if (editKind == 1)
                    {
                        int x = Math.Max(15, (paintedWidth - 365) / 2), y = 193;
                        Fill(target, x - 7, y - 36, Math.Min(380, paintedWidth - x), 102, selected);
                        DrawTextLine(target, "Goto — hexadecimal address", x, y - 33, 345, 30, ColorAccent, uiFont);
                        PaintEditField(target, x, y + 2, 173, 30);
                        Fill(target, x + 181, y + 2, 78, 30, Hover(x + 181, y + 2, 78, 30) ? accent : surface);
                        DrawTextLine(target, "Goto", x + 181, y + 2, 78, 30, ColorText, uiFont, DT_CENTER);
                        Fill(target, x + 266, y + 2, 94, 30, Hover(x + 266, y + 2, 94, 30) ? selected : surface);
                        DrawTextLine(target, "Cancel", x + 266, y + 2, 94, 30, ColorText, uiFont, DT_CENTER);
                    }
                    else
                    {
                        int fieldWidth = Math.Max(Math.Max(editWidth, (editText.Length + 2) * monoWidth), editHitRight - editX + 2);
                        PaintEditField(target, editX - 2, editY + 1, Math.Max(1, Math.Min(paintedWidth - ScrollWidth - editX - 2, fieldWidth)), RowHeight - 2);
                    }
                }
            }
            PaintToolbarTooltip(target);
            if (target == buffer)
            {
                BitBlt(dc, 0, 0, paintedWidth, paintedHeight, buffer, 0, 0, 0x00CC0020);
                SelectObject(buffer, former);
            }
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (buffer != IntPtr.Zero) DeleteDC(buffer);
            EndPaint(hwnd, ref paint);
        }

        private void SetGroup(int next)
        {
            editKind = 0; rowSelected = false; selectedRegister = -1;
            group = next;
            textOffset = 0; processorAssemblyFollowPC = true; processorAssemblyRegion = -1; processorAssemblyManualScrollUntil = 0;
            processorAssemblyLines.Clear(); processorAssemblyAddresses.Clear();
            selectionActive = false; selectionCopyText = string.Empty;
            Refresh(true);
        }

        private void GoTo()
        {
            settingsVisible = false;
            if (group != 0 || regions.Length == 0) SetGroup(0);
            editKind = 1;
            editText = regions.Length != 0 ? unchecked(regions[memoryRegion].Start + memoryOffset).ToString("X8") : "00000000";
            editAnchor = 0; editCaret = editText.Length; editOvertype = false;
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        private void ExecuteToolbar(int action)
        {
            IConsoleDebugger? debugger = GameConsole.ActiveConsole?.DebuggerWindow;
            switch (action)
            {
                case 0:
                    if (debugger?.Paused == true) CrossThreadCMD.SendUI("resume");
                    else CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause);
                    break;
                case 1:
                    if (debugger?.Paused == true) CrossThreadCMD.SendUI("restart");
                    else CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart);
                    break;
                case 2: GameConsole.ActiveConsole?.SidePanel.ShowStatePanel(); break;
                case 3:
                    string console = ConsoleLibrary.GetRegisteredName(GameConsole.ActiveType);
                    if (console.Length != 0)
                    {
                        string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", console, "MemoryDumps");
                        Directory.CreateDirectory(directory);
                        CrossThreadCMD.SendGame(CrossThreadCMD.CMD.MemoryDump,
                            Path.Combine(directory, DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".bin"));
                    }
                    break;
                case 4: GameConsole.ActiveConsole?.SidePanel.CaptureScreenshot(); break;
                case 5: settingsVisible = !settingsVisible; editKind = 0; break;
            }
            Refresh(true);
        }

        private bool HitToolbar(int x, int y)
        {
            if (y < 8 || y >= 44) return false;
            bool overflow = toolbarShown < ToolbarActions;
            if (overflow && x >= 9 && x < 38) { toolbarOffset = Math.Max(0, toolbarOffset - Math.Max(1, toolbarShown - 1)); InvalidateRect(hwnd, IntPtr.Zero, false); return true; }
            if (overflow && x >= paintedWidth - 38 && x < paintedWidth - 10) { toolbarOffset = Math.Min(ToolbarActions - toolbarShown, toolbarOffset + Math.Max(1, toolbarShown - 1)); InvalidateRect(hwnd, IntPtr.Zero, false); return true; }
            int left = overflow ? 42 : 12;
            if (x < left) return false;
            int index = (x - left) / 44;
            if (index >= 0 && index < toolbarShown && (x - left) % 44 < 38)
            { ExecuteToolbar(toolbarOffset + index); return true; }
            return false;
        }

        private bool HitTabs(int x, int y)
        {
            if (y >= 54 && y < 90)
            {
                if (x < 12 || x >= paintedWidth - 12) return true;
                SetGroup(Math.Min(2, (int)((long)(x - 12) * 3 / Math.Max(1, paintedWidth - 24))));
                return true;
            }
            if (group == 1 || y < SubTabTop || y >= SubTabBottom) return false;
            string[] names = ActiveSubTabs();
            for (int i = 0; i < names.Length; i++)
            {
                RECT rect = subTabRects[i];
                if (x < rect.left || x >= rect.right || y < rect.top || y >= rect.bottom) continue;
                if (group == 0)
                {
                    memoryRegion = memoryTabRegions[i];
                    memoryOffset = 0;
                    instructionOffsets.Clear(); instructionOffsets.Add(0);
                    editKind = 0; selectionActive = rowSelected = false; selectionCopyText = string.Empty; textOffset = 0;
                }
                else
                {
                    processor = i;
                    processorAssemblyFollowPC = true; processorAssemblyRegion = -1; processorAssemblyManualScrollUntil = 0;
                    processorAssemblyLines.Clear(); processorAssemblyAddresses.Clear();
                    editKind = 0; selectionActive = rowSelected = false; selectedRegister = -1;
                    selectionCopyText = string.Empty; textOffset = 0;
                }
                Refresh(true);
                return true;
            }
            return true;
        }

        private void ApplyEdit()
        {
            if (editKind == 0) return;
            IConsoleDebugger? debugger = GameConsole.ActiveConsole?.DebuggerWindow;
            string hex = editText.Trim();
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
            if (editKind == 1)
            {
                if (hex.Length == 0 || hex.Length > 8 || !uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out uint address))
                { status = "Invalid hexadecimal address."; InvalidateRect(hwnd, IntPtr.Zero, false); return; }
                if (regions.Length != 0)
                {
                    var region = regions[memoryRegion];
                    if (address < region.Start || (ulong)address >= (ulong)region.Start + (uint)region.Length)
                    { status = "Address is outside this memory backing."; InvalidateRect(hwnd, IntPtr.Zero, false); return; }
                    int step = viewMode switch { 1 => memoryRowBytes, 2 => 2, 3 => 4, 4 => 8, _ => 1 };
                    uint offset = address - region.Start;
                    memoryOffset = (uint)((offset / (uint)step) * (uint)step);
                    instructionOffsets.Clear(); instructionOffsets.Add(memoryOffset);
                }
                status = string.Empty;
                editKind = 0;
                Refresh(true);
                return;
            }
            if (editKind == 3 && debugger?.Paused != true)
            {
                status = "Pause the emulator before editing processor registers.";
                InvalidateRect(hwnd, IntPtr.Zero, false);
                return;
            }
            if (editKind == 2)
            {
                if (hex.Length > editLength * 2)
                { status = "Value exceeds the selected field width."; InvalidateRect(hwnd, IntPtr.Zero, false); return; }
                // A short value is left-padded with zeroes; a full-width value stays unchanged.
                hex = hex.PadLeft(editLength * 2, '0');
                byte[] bytes = new byte[editLength];
                if (Convert.FromHexString(hex.AsSpan(), bytes, out int charsConsumed, out int written) != OperationStatus.Done || charsConsumed != hex.Length || written != bytes.Length)
                { status = "Invalid hexadecimal value."; InvalidateRect(hwnd, IntPtr.Zero, false); return; }
                // Reconstruct the backing byte sequence from the numeric value shown in the editor.
                if ((viewMode == 0 && AssemblyNumericValue(editLength)) ||
                    (viewMode >= 2 && !AlignedBigEndian)) Array.Reverse(bytes);
                if (debugger == null || !debugger.WriteMemory(memoryRegion, editOffset, bytes))
                { status = "Memory write failed at " + editOffset.ToString("X8") + " in " + regions[memoryRegion].Name + "."; InvalidateRect(hwnd, IntPtr.Zero, false); return; }
            }
            if (editKind == 3)
            {
                if (editRegister < 0 || editRegister >= registers.Count || debugger?.WriteRegister(processor, registers[editRegister].Name, hex) != true)
                { status = "Register write is not supported by this processor debugger."; InvalidateRect(hwnd, IntPtr.Zero, false); return; }
            }
            status = string.Empty;
            editKind = 0;
            Refresh(true);
        }

        private void BeginEdit(int x, int y)
        {
            if (settingsVisible || y < DataTop || y >= DataBottom ||
                x < 17 || x >= paintedWidth - ScrollWidth - 3) return;
            int row = RowAt(y);
            if (row < 0 || row >= AvailableRows) return;
            IConsoleDebugger? debugger = GameConsole.ActiveConsole?.DebuggerWindow;
            if (debugger == null) return;
            // Memory is writable live. Only processor register changes require pause.
            if (group == 2 && RegisterAt(x, y) != null && !debugger.Paused)
            {
                status = "Pause the emulator before editing processor registers.";
                InvalidateRect(hwnd, IntPtr.Zero, false);
                return;
            }
            bool asciiClicked = false;
            if (group == 0 && row < lineOffsets.Count)
            {
                int column = (x - MemoryTextX) / monoWidth;
                if (column < 10) return;
                uint offset = lineOffsets[row];
                int len = lineWidths[row];
                int start = 10;
                if (viewMode == 1)
                {
                    int asciiStart = MemoryAsciiStartChar;
                    int byteIndex;
                    if (column >= asciiStart && column < asciiStart + len)
                    {
                        byteIndex = column - asciiStart;
                        asciiClicked = true;
                    }
                    else if (column >= 10 && column < asciiStart) byteIndex = Math.Min(len - 1, (column - 10) / 3);
                    else return;
                    if (byteIndex < 0 || byteIndex >= len) return;
                    offset += (uint)byteIndex;
                    len = 1;
                    start = 10 + byteIndex * 3;
                }
                else if (viewMode == 0 && column >= 29) return;
                byte[] value;
                lock (UnifiedMemory.PageLock) { UnifiedMemory.Commit(); value = debugger.ReadMemory(memoryRegion, offset, len); }
                if (value.Length != len) return;
                editKind = 2; editOffset = offset; editLength = len; editLine = row;
                editText = viewMode >= 2 ? FormatAlignedValue(value, 0, len) : viewMode == 0 ? FormatAssemblyValue(value, 0, len) : Convert.ToHexString(value);
                editX = MemoryTextX + start * monoWidth; editY = RowTop(row);
                editWidth = Math.Max(78, (len * 2 + 2) * monoWidth);
                editHitLeft = viewMode == 1 ? editX - 2 : MemoryTextX + 10 * monoWidth;
                editHitRight = viewMode == 1 ? (asciiClicked ? MemoryTextX + (MemoryAsciiStartChar + lineWidths[row]) * monoWidth : editX + 3 * monoWidth)
                    : viewMode == 0 ? MemoryTextX + 29 * monoWidth : paintedWidth - ScrollWidth - 3;
            }
            else if (group == 2)
            {
                RegisterCell? cell = RegisterAt(x, y);
                if (cell == null) return;
                editKind = 3; editRegister = cell.Index;
                editText = registers[cell.Index].Value;
                editX = cell.ValueX; editY = RowTop(cell.Row - textOffset);
                editWidth = Math.Max(cell.ValueWidth, (editText.Length + 1) * monoWidth);
                editHitLeft = cell.ValueX - 2;
                editHitRight = Math.Min(paintedWidth - ScrollWidth - 3, cell.ValueX + cell.ValueWidth);
            }
            if (editKind != 0)
            {
                selecting = false; editOvertype = false;
                if (GetCapture() == hwnd) ReleaseCapture();
                selectedRow = group == 0 ? row : row + textOffset;
                if (group == 0) selectedMemoryAddress = lineOffsets[row];
                if (group == 2) selectedRegister = editRegister;
                rowSelected = group == 0; selectionActive = false;
                selectionCopyText = (uint)selectedRow < (uint)lines.Count ? lines[selectedRow] : string.Empty;
                int clickPosition = asciiClicked ? 0 : (x - editX - 1 + monoWidth / 2) / monoWidth;
                if (group == 0 && viewMode == 4 && clickPosition > 8) clickPosition--;
                editCaret = editAnchor = Math.Clamp(clickPosition, 0, editText.Length);
                status = string.Empty;
                InvalidateRect(hwnd, IntPtr.Zero, false);
            }
        }

        private void OnClick(int x, int y)
        {
            if (editKind == 1)
            {
                int left = Math.Max(15, (paintedWidth - 365) / 2);
                if (y >= 195 && y < 227)
                {
                    if (x >= left + 181 && x < left + 259) { ApplyEdit(); return; }
                    if (x >= left + 266 && x < left + 360) { editKind = 0; InvalidateRect(hwnd, IntPtr.Zero, false); return; }
                }
                if (EditFieldHit(x, y)) return;
                editKind = 0; InvalidateRect(hwnd, IntPtr.Zero, false); return;
            }
            if (editKind > 1)
            {
                if (EditFieldHit(x, y)) return;
                // Clicking outside the field discards the unfinished edit.
                editKind = 0;
                InvalidateRect(hwnd, IntPtr.Zero, false);
            }
            if (HitToolbar(x, y)) return;
            if (settingsVisible)
            {
                if (y >= 118 && y < 153)
                {
                    if (x >= 230 && x < 266) refreshInterval = Math.Max(100, refreshInterval - 50);
                    else if (x >= 276 && x < 312) refreshInterval = Math.Min(5000, refreshInterval + 50);
                    Settings.SetValue("debugger_refresh_ms", (uint)refreshInterval);
                    Refresh(true);
                }
                return;
            }
            if (HitTabs(x, y)) return;
            if (group == 0 && y >= ModeTop && y < ModeTop + 31)
            {
                if (modeShown < 5 && x < 38) modeOffset = Math.Max(0, modeOffset - 1);
                else if (modeShown < 5 && x >= paintedWidth - 38) modeOffset = Math.Min(5 - modeShown, modeOffset + 1);
                else
                {
                    int left = modeShown < 5 ? 38 : 12;
                    int width = Math.Max(1, (paintedWidth - left - (modeShown < 5 ? 38 : 12)) / modeShown);
                    int selectedMode = modeOffset + (x - left) / width;
                    if (x >= left && selectedMode < 5)
                    {
                        viewMode = selectedMode;
                        int step = viewMode < 2 ? 1 : AlignedStep;
                        memoryOffset -= memoryOffset % (uint)step;
                        instructionOffsets.Clear(); instructionOffsets.Add(memoryOffset);
                    }
                }
                Refresh(true);
                return;
            }
            if (x >= paintedWidth - ScrollWidth - 3 && y >= DataTop && y < DataTop + DataHeight)
            {
                int step = group == 0 && regions.Length != 0 ? viewMode == 1 ? memoryRowBytes : viewMode == 0 ? 4 : AlignedStep : 1;
                int total = group == 0 && regions.Length != 0 ? Math.Max(1, (int)(((long)regions[memoryRegion].Length + step - 1) / step)) : group == 2 ? registerTotalRows : lines.Count;
                int first = group == 0 && regions.Length != 0 ? (int)(memoryOffset / (uint)step) : textOffset;
                int height = DataHeight;
                int thumb = total > AvailableRows ? Math.Clamp((int)((long)height * AvailableRows / total), 22, height) : height;
                int track = Math.Max(0, height - thumb);
                int firstMax = Math.Max(0, total - AvailableRows);
                int top = DataTop + (firstMax > 0 ? (int)((long)track * Math.Clamp(first, 0, firstMax) / firstMax) : 0);
                scrollGrab = y >= top && y < top + thumb ? y - top : thumb / 2;
                scrollDragging = true; SetCapture(hwnd); ScrollTo(y); return;
            }
            if (group == 2 && y >= DataTop && y < DataBottom)
            {
                RegisterCell? cell = RegisterAt(x, y);
                selectedRegister = cell?.Index ?? -1;
                selectionActive = rowSelected = false;
                selectionCopyText = cell == null ? string.Empty :
                    registers[cell.Index].Name + "=" + registers[cell.Index].Value;
                InvalidateRect(hwnd, IntPtr.Zero, false);
                return;
            }
            if (y >= DataTop && y < DataBottom)
            {
                int row = RowAt(y);
                if (row >= (group == 0 ? lineOffsets.Count : lines.Count - textOffset)) return;
                selectStartRow = selectEndRow = group == 0 ? row : row + textOffset;
                selectedRow = selectStartRow;
                if (group == 0)
                    selectedMemoryAddress = selectStartMemoryAddress = selectEndMemoryAddress = lineOffsets[row];
                rowSelected = true;
                selectStartChar = selectEndChar = Math.Clamp((x - (group == 0 ? MemoryTextX : 17)) / monoWidth, 0, 1024);
                selecting = true; selectionActive = false;
                selectionCopyText = lines[selectedRow];
                SetCapture(hwnd);
                InvalidateRect(hwnd, IntPtr.Zero, false);
            }
        }

        private void ScrollTo(int y)
        {
            int height = DataHeight;
            int step = group == 0 && regions.Length != 0 ? viewMode == 1 ? memoryRowBytes : viewMode == 0 ? 4 : AlignedStep : 1;
            int total = group == 0 && regions.Length != 0 ? Math.Max(1, (int)(((long)regions[memoryRegion].Length + step - 1) / step)) : group == 2 ? registerTotalRows : lines.Count;
            int thumb = total > AvailableRows ? Math.Clamp((int)((long)height * AvailableRows / total), 22, height) : height;
            double fraction = Math.Clamp((double)(y - scrollGrab - DataTop) / Math.Max(1, height - thumb), 0, 1);
            if (group == 0 && regions.Length != 0)
            {
                int maxFirst = Math.Max(0, total - AvailableRows);
                memoryOffset = (uint)((long)Math.Round(maxFirst * fraction) * step);
                int maxByte = Math.Max(0, regions[memoryRegion].Length - 1);
                if (memoryOffset > maxByte) memoryOffset = (uint)(maxByte / step * step);
                instructionOffsets.Clear(); instructionOffsets.Add(memoryOffset);
            }
            else textOffset = (int)(Math.Max(0, (group == 2 ? registerTotalRows : lines.Count) - AvailableRows) * fraction);
            Refresh(true);
        }

        private void Scroll(int delta)
        {
            if (group == 0 && !settingsVisible && regions.Length != 0)
            {
                var region = regions[memoryRegion];
                if (viewMode == 0)
                {
                    if (delta < 0 && lineOffsets.Count > 0)
                    {
                        int index = Math.Clamp(-delta, 0, lineOffsets.Count - 1);
                        memoryOffset = lineOffsets[index];
                    }
                    else if (delta > 0)
                    {
                        int at = instructionOffsets.BinarySearch(memoryOffset);
                        if (at < 0) at = Math.Max(0, ~at - 1);
                        int known = Math.Min(delta, at);
                        memoryOffset = instructionOffsets[Math.Max(0, at - known)];
                        int remaining = delta - known;
                        if (remaining > 0)
                        {
                            // A scrollbar jump discards the forward instruction history. Do not
                            // treat the jump address as the beginning of RAM for wheel scrolling.
                            int fallback = GameConsole.ActiveType switch
                            {
                                Consoles.N64 or Consoles.PS2 or Consoles.PS1 => 4,
                                Consoles.GBA => 2,
                                _ => 1
                            };
                            memoryOffset = (uint)Math.Max(0, (long)memoryOffset - (long)remaining * fallback);
                            instructionOffsets.Clear(); instructionOffsets.Add(memoryOffset);
                        }
                    }
                }
                else
                {
                    int step = viewMode == 1 ? memoryRowBytes : AlignedStep;
                    long updated = (long)memoryOffset - (long)delta * step;
                    memoryOffset = (uint)Math.Clamp(updated / step * step, 0, Math.Max(0, (region.Length - 1) / step * step));
                }
            }
            else textOffset = Math.Max(0, Math.Min(Math.Max(0, (group == 2 ? registerTotalRows : lines.Count) - AvailableRows), textOffset - delta));
            // Scrolling changes the viewport, not the selected memory address or text range.
            Refresh(true);
        }

        private void CaptureSelectionText()
        {
            if ((!selectionActive && !rowSelected) || lines.Count == 0) return;
            if (!selectionActive)
            {
                int index = selectedRow;
                if ((uint)index < (uint)lines.Count) selectionCopyText = lines[index];
                return;
            }
            // The dragged range is still in the viewport at mouse-up. Save its displayed
            // text so Ctrl+C works even after that range has been scrolled off-screen.
            int fromRow = Math.Min(selectStartRow, selectEndRow);
            int toRow = Math.Max(selectStartRow, selectEndRow);
            bool backwards = selectStartRow > selectEndRow ||
                (selectStartRow == selectEndRow && selectStartChar > selectEndChar);
            int firstChar = backwards ? selectEndChar : selectStartChar;
            int lastChar = backwards ? selectStartChar : selectEndChar;
            StringBuilder result = new StringBuilder();
            for (int row = fromRow; row <= toRow; row++)
            {
                if ((uint)row >= (uint)lines.Count) break;
                string line = lines[row];
                int begin = Math.Clamp(row == fromRow ? firstChar : 0, 0, line.Length);
                int end = Math.Clamp(row == toRow ? lastChar : line.Length, begin, line.Length);
                if (row != fromRow) result.Append("\r\n");
                result.Append(line.AsSpan(begin, end - begin));
            }
            selectionCopyText = result.ToString();
        }

        private void CopySelection()
        {
            if (group == 2 && (uint)selectedRegister < (uint)registers.Count)
            {
                var item = registers[selectedRegister];
                CopyText(item.Name + "=" + item.Value);
                return;
            }
            if (!selectionActive && !rowSelected) return;
            CopyText(selectionCopyText);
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

        private IntPtr WndProc(IntPtr handle, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case WM_CLOSE: Hide(); return IntPtr.Zero;
                case WM_TIMER:
                    if (wParam == (IntPtr)1 && visible) Refresh(false);
                    return IntPtr.Zero;
                case WM_SIZE: if (visible) Refresh(true); return IntPtr.Zero;
                case WM_PAINT: Paint(); return IntPtr.Zero;
                case WM_ERASEBKGND: return (IntPtr)1;
                case WM_LBUTTONDOWN:
                    if (visible) OnClick((short)(lParam.ToInt64() & 0xffff), (short)((lParam.ToInt64() >> 16) & 0xffff));
                    return IntPtr.Zero;
                case WM_LBUTTONDBLCLK:
                    if (visible)
                    {
                        int clickX = (short)(lParam.ToInt64() & 0xffff);
                        int clickY = (short)((lParam.ToInt64() >> 16) & 0xffff);
                        if (clickY >= 8 && clickY < 44 || clickY >= 54 && clickY < 90 ||
                            (group != 1 && clickY >= SubTabTop && clickY < SubTabBottom) ||
                            (group == 0 && clickY >= ModeTop && clickY < ModeTop + 31))
                            OnClick(clickX, clickY);
                        else if (!EditFieldHit(clickX, clickY)) BeginEdit(clickX, clickY);
                    }
                    return IntPtr.Zero;
                case WM_MOUSEMOVE:
                    if (visible)
                    {
                        int x = (short)(lParam.ToInt64() & 0xffff), y = (short)((lParam.ToInt64() >> 16) & 0xffff);
                        if (!trackingMouse)
                        {
                            TRACKMOUSEEVENT tracking = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = 2, hwndTrack = hwnd };
                            trackingMouse = TrackMouseEvent(ref tracking);
                        }
                        int previousHover = HoverCell(hoverX, hoverY);
                        hoverX = x; hoverY = y;
                        if (HoverCell(x, y) != previousHover) InvalidateRect(hwnd, IntPtr.Zero, false);
                        if (editMouseSelecting && editKind != 0)
                        {
                            int textX = editKind == 1 ? Math.Max(15, (paintedWidth - 365) / 2) + 3 : editX + 1;
                            editCaret = Math.Clamp((x - textX + monoWidth / 2) / monoWidth, 0, editText.Length);
                            InvalidateRect(hwnd, IntPtr.Zero, false);
                        }
                        else if (scrollDragging) ScrollTo(y);
                        else if (selecting)
                        {
                            int targetRow = RowAt(y);
                            selectEndRow = group == 0 ? targetRow : targetRow + textOffset;
                            if (group == 0 && (uint)targetRow < (uint)lineOffsets.Count)
                                selectEndMemoryAddress = lineOffsets[targetRow];
                            selectEndChar = Math.Clamp((x - (group == 0 ? MemoryTextX : 17)) / monoWidth, 0, 1024);
                            selectionActive = (group == 0 ? selectStartMemoryAddress != selectEndMemoryAddress :
                                selectStartRow != selectEndRow) || selectStartChar != selectEndChar;
                            InvalidateRect(hwnd, IntPtr.Zero, false);
                        }
                    }
                    return IntPtr.Zero;
                case WM_MOUSELEAVE:
                    trackingMouse = false; hoverX = hoverY = -1;
                    if (visible) InvalidateRect(hwnd, IntPtr.Zero, false);
                    return IntPtr.Zero;
                case WM_LBUTTONUP:
                    if (selecting) CaptureSelectionText();
                    if (selecting || scrollDragging || editMouseSelecting) ReleaseCapture();
                    selecting = scrollDragging = editMouseSelecting = false;
                    return IntPtr.Zero;
                case WM_CAPTURECHANGED:
                    selecting = scrollDragging = editMouseSelecting = false;
                    return IntPtr.Zero;
                case WM_MOUSEWHEEL:
                    if (visible && editKind == 0)
                    {
                        int delta = (short)((wParam.ToInt64() >> 16) & 0xffff) / 120 * 3;
                        POINT point = new POINT { x = (short)(lParam.ToInt64() & 0xffff),
                            y = (short)((lParam.ToInt64() >> 16) & 0xffff) };
                        ScreenToClient(hwnd, ref point);
                        if (group != 1 && point.y >= SubTabTop && point.y < SubTabBottom)
                        { /* The wrapped tab strip does not scroll. */ }
                        else if (group == 2 && point.x < processorPaneLeft && point.y >= DataTop)
                            ScrollProcessorAssembly(delta);
                        else Scroll(delta);
                    }
                    return IntPtr.Zero;
                case WM_KEYDOWN:
                    if (!visible) break;
                    int key = (int)wParam;
                    if (editKind != 0)
                    {
                        bool ctrl = (GetKeyState(0x11) & 0x8000) != 0;
                        bool shift = (GetKeyState(0x10) & 0x8000) != 0;
                        if (key == 0x1b) { editKind = 0; status = string.Empty; InvalidateRect(hwnd, IntPtr.Zero, false); }
                        else if (key == 0x0d) ApplyEdit();
                        else if (key == 0x25) MoveEditCaret(editCaret - 1, shift); // Left
                        else if (key == 0x27) MoveEditCaret(editCaret + 1, shift); // Right
                        else if (key == 0x24) MoveEditCaret(0, shift); // Home
                        else if (key == 0x23) MoveEditCaret(editText.Length, shift); // End
                        else if (key == 0x2e) EditDelete();
                        else if (key == 0x2d) { editOvertype = !editOvertype; InvalidateRect(hwnd, IntPtr.Zero, false); }
                        else if (ctrl && key == 0x41) { editAnchor = 0; editCaret = editText.Length; InvalidateRect(hwnd, IntPtr.Zero, false); }
                        else if (ctrl && key == 0x43 && editAnchor != editCaret)
                            CopyText(editText.Substring(Math.Min(editCaret, editAnchor), Math.Abs(editCaret - editAnchor)));
                        else if (ctrl && key == 0x56 && OpenClipboard(hwnd))
                        {
                            try
                            {
                                IntPtr ptr = GetClipboardData(13);
                                if (ptr != IntPtr.Zero)
                                {
                                    IntPtr textPtr = GlobalLock(ptr);
                                    if (textPtr != IntPtr.Zero)
                                    {
                                        string paste = Marshal.PtrToStringUni(textPtr) ?? string.Empty;
                                        GlobalUnlock(ptr);
                                        EditInsert(paste.Trim());
                                    }
                                }
                            }
                            finally { CloseClipboard(); }
                        }
                        return IntPtr.Zero;
                    }
                    if (key == 0x47 && (GetKeyState(0x11) & 0x8000) == 0)
                    { GoTo(); suppressGotoChar = true; return IntPtr.Zero; }
                    if (key == 0x43 && (GetKeyState(0x11) & 0x8000) != 0)
                    { CopySelection(); return IntPtr.Zero; }
                    if (key == 0x26) Scroll(1);
                    else if (key == 0x28) Scroll(-1);
                    else if (key == 0x21) Scroll(AvailableRows);
                    else if (key == 0x22) Scroll(-AvailableRows);
                    return IntPtr.Zero;
                case WM_CHAR:
                    if (!visible) break;
                    char c = (char)(wParam.ToInt64() & 0xffff);
                    if (suppressGotoChar) { suppressGotoChar = false; return IntPtr.Zero; }
                    if (editKind != 0)
                    {
                        if (c == '\b') EditBackspace();
                        else if (Uri.IsHexDigit(c) && (GetKeyState(0x11) & 0x8000) == 0)
                            EditInsert(c.ToString());
                    }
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
            if (glyphFont != IntPtr.Zero) DeleteObject(glyphFont);
            if (background != IntPtr.Zero) DeleteObject(background);
            if (surface != IntPtr.Zero) DeleteObject(surface);
            if (selected != IntPtr.Zero) DeleteObject(selected);
            if (divider != IntPtr.Zero) DeleteObject(divider);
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
