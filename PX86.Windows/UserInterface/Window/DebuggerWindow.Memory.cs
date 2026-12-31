using System;
using System.Numerics;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using PX86.Grpc;
using V1 = ConsoleDebug.V1;

namespace PX86
{
    // The memory view as an editor: a cursor on a byte, a value or an instruction, a range from the
    // anchor to it, and typing that goes over what is there.
    internal sealed partial class DebuggerWindow
    {
        private uint cursorOffset, anchorOffset; // the first byte of a cell each
        private int cursorDigit;
        private bool cursorSet, cursorText, memorySelecting;
        // A value of which some digits were typed: written once it is whole, or the cursor leaves it.
        private byte[]? pending;
        private uint pendingOffset;
        private readonly List<(Consoles Console, int Region, uint Offset, byte[] Before)> undo = new();
        private readonly List<string> lineCode = new();
        private readonly List<int> lineMarkers = new();
        private (int Space, ulong Offset)? regionPlace;
        private bool regionBigEndian;
        private const int MostUndo = 256, MostCopied = 1 << 20;

        private int CellBytes => viewMode >= 2 ? AlignedStep : 1;
        private int RowBytes => viewMode == 1 ? memoryRowBytes : viewMode == 0 ? 4 : AlignedStep;
        private uint RegionLength => (uint)memoryRegion < (uint)regions.Length ? (uint)Math.Max(0, regions[memoryRegion].Length) : 0;

        private byte[] ReadRegion(uint offset, int length)
        {
            if (GameConsole.ActiveConsole?.DebuggerWindow is not { } debugger) return [];
            byte[] data = new byte[(int)Math.Min((uint)Math.Max(0, length), RegionLength - Math.Min(offset, RegionLength))];
            for (int done = 0; done < data.Length;)
            {
                // PS1 memory is read by whole words.
                int skip = (int)((offset + (uint)done) & 3), part = Math.Min(4096 - skip, data.Length - done);
                byte[] read;
                lock (UnifiedMemory.PageLock) { UnifiedMemory.Commit(); read = debugger.ReadMemory(memoryRegion, offset + (uint)done - (uint)skip, (int)Math.Min((uint)(skip + part + 3 & ~3), RegionLength - (offset + (uint)done - (uint)skip))); }
                if (read.Length < skip + part) return data[..done];
                Buffer.BlockCopy(read, skip, data, done, part);
                done += part;
            }
            return data;
        }

        private void WriteRegion(uint offset, byte[] data, bool keep = true)
        {
            IConsoleDebugger debugger = GameConsole.ActiveConsole?.DebuggerWindow ?? throw RpcError.Unavailable();
            int region = memoryRegion;
            byte[] before = ReadRegion(offset, data.Length);
            if (before.Length != data.Length) throw RpcError.Unavailable("The memory ends there.");
            bool written = Edited(() =>
            {
                for (int done = 0, part; done < data.Length; done += part)
                {
                    part = Math.Min(4096 - (int)((offset + (uint)done) & 4095), data.Length - done);
                    if (!debugger.WriteMemory(region, offset + (uint)done, data[done..(done + part)])) return false;
                }
                return true;
            });
            if (!written) throw RpcError.Unavailable($"{regions[region].Name} cannot be written.");
            if (!keep) return;
            if (undo.Count == MostUndo) undo.RemoveAt(0);
            undo.Add((GameConsole.ActiveType, region, offset, before));
        }

        // An edit while the console runs is made on its own thread.
        private static bool Edited(Func<bool> work)
        {
            bool done = false;
            try { EmulationThread.Run(() => Target?.Running != true, () => done = work()); }
            catch (InvalidOperationException) { return false; }
            return done;
        }

        private void Undo()
        {
            pending = null;
            if (undo.Count == 0) return;
            var (console, region, offset, before) = undo[^1];
            undo.RemoveAt(undo.Count - 1);
            if (console != GameConsole.ActiveType || (uint)region >= (uint)regions.Length) { undo.Clear(); return; }
            memoryRegion = region;
            if (Attempt(() => WriteRegion(offset, before, keep: false))) SetCursor(viewMode == 0 ? offset : offset - offset % (uint)CellBytes, false);
            Refresh(true);
        }

        // Rows of the memory on screen, and the marks of the breakpoints and watches in them.
        private void RefreshMemory(IConsoleDebugger debugger)
        {
            if (memoryTabRegions.Length == 0) return;
            var region = regions[memoryRegion];
            regionBigEndian = false;
            cursorMeaning = "";
            regionPlace = null;
            try
            {
                regionPlace = Cdp.InProcess(context => Cdp.PlaceOf(context, memoryRegion, region), game: false);
                int cpu = CpuOf(region.Processor);
                regionBigEndian = Target is { } target && (cpu >= 0 ? target.Processors[cpu].BigEndian : regionPlace is { } place && Cdp.SpaceBigEndian(target, place.Space));
            }
            catch (RpcError) { }
            if (cursorSet && viewMode == 1) cursorMeaning = MeaningAtCursor();
            int usable = Math.Max(90, paintedWidth - MemoryTextX - 30 - ScrollWidth);
            // Each byte occupies three hexadecimal characters and one ASCII character.
            // 8, 16, 32: the rows start at round addresses.
            memoryRowBytes = Math.Clamp(1 << BitOperations.Log2((uint)Math.Max(1, (usable / Math.Max(1, monoWidth) - 13) / 4)), 1, 128);
            if (memoryOffset >= region.Length) memoryOffset = 0;
            if (cursorSet && (cursorOffset >= region.Length || anchorOffset >= region.Length)) { cursorSet = false; pending = null; }
            int count = AvailableRows + 1, longest = LongestCode(region.Processor);
            // A VU microprogram consists of two independent 32-bit instruction words.
            // Supply the half-pair prefix to the disassembler so its offset always
            // identifies whether the current word is the lower or upper instruction.
            int prefix = viewMode == 0 && region.Name is "VU0 Code" or "VU1 Code" ? (int)(memoryOffset & 4u) : 0;
            byte[] data = ReadRegion(memoryOffset - (uint)prefix, count * (viewMode == 0 ? longest : RowBytes) + 8 + prefix);
            if (pending != null)
                for (int i = 0; i < pending.Length; i++)
                    if ((long)pendingOffset + i - memoryOffset + prefix is long at && at >= 0 && at < data.Length) data[at] = pending[i];
            for (int row = 0, position = prefix; row < count && position < data.Length; row++)
            {
                uint offset = memoryOffset + (uint)(position - prefix), address = unchecked(region.Start + offset);
                int n;
                string value = address.ToString("X8") + "  ", decoded = "";
                if (viewMode == 0)
                {
                    decoded = debugger.Disassemble(region.Processor, data, position, address, out int width);
                    n = Math.Clamp(width, 1, Math.Min(longest, data.Length - position));
                    value += FormatAssemblyValue(data, position, n).PadRight(CodeColumn(region.Processor, true) - 11) + " " + decoded.Trim();
                }
                else if (viewMode == 1)
                {
                    n = Math.Min(memoryRowBytes, data.Length - position);
                    StringBuilder hex = new(n * 3);
                    for (int j = 0; j < n; j++) hex.Append(data[position + j].ToString("X2")).Append(' ');
                    // Reserve the full hex width on a partial final row, keeping ASCII in a fixed column.
                    value += hex.ToString().PadRight(memoryRowBytes * 3) + " |" + Printable(data.AsSpan(position, n)) + "|";
                }
                else
                {
                    n = Math.Min(AlignedStep, data.Length - position);
                    value += FormatAlignedValue(data, position, n);
                    if (n == AlignedStep) value += "  " + Meanings(data.AsSpan(position, n));
                }
                lineOffsets.Add(offset);
                lineWidths.Add(n);
                lineCode.Add(decoded.Trim());
                lineMarkers.Add(MemoryMarker(offset, n));
                lines.Add(value);
                position += n;
            }
        }

        private static string Printable(ReadOnlySpan<byte> data)
        {
            StringBuilder text = new(data.Length);
            foreach (byte b in data) text.Append(b >= 32 && b <= 126 ? (char)b : '.');
            return text.ToString();
        }

        // The same value unsigned, signed, as a float and as text.
        private string Meanings(ReadOnlySpan<byte> raw)
        {
            Span<byte> wide = stackalloc byte[8];
            wide.Clear();
            raw.CopyTo(wide);
            if (regionBigEndian) wide[..raw.Length].Reverse();
            ulong value = BinaryPrimitives.ReadUInt64LittleEndian(wide);
            int bits = raw.Length * 8;
            long signed = (long)(value << 64 - bits) >> 64 - bits;
            int digits = raw.Length switch { 2 => 6, 4 => 11, _ => 21 };
            string number = raw.Length switch
            {
                4 => BitConverter.UInt32BitsToSingle((uint)value).ToString("G7", CultureInfo.InvariantCulture).PadRight(15),
                8 => BitConverter.UInt64BitsToDouble(value).ToString("G9", CultureInfo.InvariantCulture).PadRight(17),
                _ => ""
            };
            return value.ToString().PadRight(digits) + " " + signed.ToString().PadRight(digits) + " " + number + " |" + Printable(raw) + "|";
        }

        private string cursorMeaning = "";
        private uint valueOffset;
        private V1.ScanValueType valueType;

        // The value at an offset, as a number of a type.
        private ulong? ValueAt(uint offset, V1.ScanValueType type)
        {
            byte[] raw = ReadRegion(offset, WidthOf(type));
            if (raw.Length != WidthOf(type)) return null;
            if (regionBigEndian) Array.Reverse(raw);
            Array.Resize(ref raw, 8);
            return BinaryPrimitives.ReadUInt64LittleEndian(raw);
        }

        // What starts at the cursor, in each size.
        private string MeaningAtCursor()
        {
            StringBuilder text = new();
            Add("1 byte", V1.ScanValueType.U8, V1.ScanValueType.I8);
            Add("2 bytes", V1.ScanValueType.U16, V1.ScanValueType.I16);
            Add("4 bytes", V1.ScanValueType.U32, V1.ScanValueType.I32);
            Add("Float", V1.ScanValueType.F32, V1.ScanValueType.F32);
            return text.ToString();

            void Add(string name, V1.ScanValueType type, V1.ScanValueType signed)
            {
                if (ValueAt(cursorOffset, type) is not { } raw) return;
                string value = ShowNumber(type, raw), other = ShowNumber(signed, raw);
                text.Append(text.Length == 0 ? "" : "      ").Append(name).Append(": ").Append(value);
                if (other != value) text.Append(" or ").Append(other);
            }
        }

        // The decimal and float columns of the aligned views.
        private (V1.ScanValueType Type, int Column, int Width)? ValueColumn(int column)
        {
            int bytes = CellBytes, digits = bytes switch { 2 => 6, 4 => 11, _ => 21 }, first = 12 + bytes * 2, second = first + digits + 1, third = second + digits + 1;
            int wide = bytes switch { 4 => 15, 8 => 17, _ => 0 };
            if (column >= first && column < second) return (bytes switch { 2 => V1.ScanValueType.U16, 4 => V1.ScanValueType.U32, _ => V1.ScanValueType.U64 }, first, digits);
            if (column >= second && column < third) return (bytes switch { 2 => V1.ScanValueType.I16, 4 => V1.ScanValueType.I32, _ => V1.ScanValueType.I64 }, second, digits);
            if (column >= third && column < third + wide) return (bytes == 4 ? V1.ScanValueType.F32 : V1.ScanValueType.F64, third, wide);
            return null;
        }

        private void BeginValue(V1.ScanValueType type, int column, int width, int clickX = -1)
        {
            CommitPending();
            int row = RowOf(cursorOffset);
            if (row < 0 || ValueAt(cursorOffset, type) is not { } now) return;
            (valueOffset, valueType) = (cursorOffset, type);
            int left = MemoryTextX + column * monoWidth - 4;
            BeginEdit(Edit.Value, ShowNumber(type, now), left, RowTop(row), Math.Max(width, 20) * monoWidth, RowHeight - 1, false, 64, clickX < 0 ? -1 : (clickX - left) / monoWidth);
        }

        private void BeginValue(V1.ScanValueType type = default)
        {
            if (!cursorSet || viewMode == 0) return;
            if (viewMode >= 2) { var (shown, at, width) = ValueColumn(12 + CellBytes * 2)!.Value; BeginValue(shown, at, width); return; }
            BeginValue(type == default ? V1.ScanValueType.U8 : type, 10 + (int)((cursorOffset - lineOffsets[Math.Max(0, RowOf(cursorOffset))]) * 3), 20);
        }

        private void WriteValue()
        {
            byte[] bytes = ParseValue(valueType, editText, false);
            if (regionBigEndian) Array.Reverse(bytes);
            WriteRegion(valueOffset, bytes);
        }

        private string MemoryHeading()
        {
            string address = "ADDRESS   ";
            return viewMode switch
            {
                0 => (address + "INSTRUCTION").PadRight(CodeColumn(regions[memoryRegion].Processor, true)) + "DISASSEMBLY",
                1 => (address + "HEX BYTES").PadRight(MemoryAsciiStartChar) + "TEXT",
                2 => address + "HEX   UNSIGNED SIGNED  TEXT",
                3 => address + "HEX       UNSIGNED    SIGNED      FLOAT           TEXT",
                _ => address + "HEX               UNSIGNED              SIGNED                DOUBLE            TEXT"
            };
        }

        private void SetMode(int mode)
        {
            CommitPending();
            viewMode = mode;
            uint cell = (uint)CellBytes;
            memoryOffset -= memoryOffset % cell;
            cursorDigit = 0; cursorText = false;
            if (mode == 0) anchorOffset = cursorOffset;
            else { cursorOffset -= cursorOffset % cell; anchorOffset -= anchorOffset % cell; }
            if (cursorSet) memoryOffset = mode == 1 ? cursorOffset - cursorOffset % (uint)memoryRowBytes : cursorOffset;
            Refresh(true);
        }

        private int RowOf(uint offset)
        {
            for (int i = 0; i < lineOffsets.Count; i++)
                if (offset >= lineOffsets[i] && offset - lineOffsets[i] < (uint)lineWidths[i]) return i;
            return -1;
        }

        // The cell at a point of the rows (the nearest one, for a drag that left them).
        private bool MemoryHit(int x, int y, out uint offset, out int digit, out bool text)
        {
            offset = 0; digit = 0; text = false;
            if (lineOffsets.Count == 0) return false;
            int row = Math.Min(RowAt(y), lineOffsets.Count - 1), column = Math.Max(0, (x - MemoryTextX) / monoWidth);
            offset = lineOffsets[row];
            if (viewMode == 1)
            {
                text = memorySelecting ? cursorText : column >= MemoryAsciiStartChar - 1;
                int index = Math.Clamp(text ? column - MemoryAsciiStartChar : (column - 10) / 3, 0, lineWidths[row] - 1);
                if (!text) digit = Math.Clamp(column - 10 - index * 3, 0, 1);
                offset += (uint)index;
            }
            else if (viewMode >= 2) digit = Math.Clamp(column - 10, 0, CellBytes * 2 - 1);
            return true;
        }

        private void SetCursor(uint offset, bool extend)
        {
            cursorOffset = offset;
            if (!extend || !cursorSet) anchorOffset = offset;
            cursorSet = true;
            cursorDigit = 0;
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        // First and last byte of the range.
        private (uint From, uint To) SelectedRange()
        {
            uint from = Math.Min(cursorOffset, anchorOffset), last = Math.Max(cursorOffset, anchorOffset);
            int width = CellBytes;
            if (viewMode == 0)
            {
                int row = lineOffsets.IndexOf(last);
                width = row >= 0 ? lineWidths[row] : 1;
            }
            return (from, (uint)Math.Min((ulong)last + (uint)width, RegionLength) - 1);
        }

        private void CommitPending()
        {
            if (pending is not { } value) return;
            pending = null;
            Attempt(() => WriteRegion(pendingOffset, value));
        }

        private void MoveCursor(long cells, bool extend)
        {
            if (!cursorSet || lineOffsets.Count == 0) return;
            CommitPending();
            if (viewMode == 0)
            {
                int row = lineOffsets.IndexOf(cursorOffset), last = Math.Min(AvailableRows, lineOffsets.Count) - 1;
                if (row < 0) { memoryOffset = cursorOffset; Refresh(true); row = 0; }
                long to = row + cells;
                if (to < 0) { Scroll((int)-to); to = 0; }
                else if (to > last) { Scroll((int)(last - to)); to = Math.Min(AvailableRows, lineOffsets.Count) - 1; }
                SetCursor(lineOffsets[(int)to], extend);
                return;
            }
            long cell = CellBytes, end = (RegionLength - 1) / cell * cell;
            SetCursor((uint)Math.Clamp(cursorOffset + cells * cell, 0, end), extend);
            ShowCursor();
        }

        private void ShowCursor()
        {
            long step = RowBytes, distance = (long)cursorOffset - memoryOffset;
            if (distance < 0) memoryOffset = (uint)Math.Max(0, memoryOffset - (-distance + step - 1) / step * step);
            else if (distance >= AvailableRows * step) memoryOffset += (uint)((distance / step - AvailableRows + 1) * step);
            Refresh(true);
        }

        private void TypeDigit(int value)
        {
            uint cell = cursorOffset;
            if (pending == null || pendingOffset != cell)
            {
                CommitPending();
                byte[] now = ReadRegion(cell, CellBytes);
                if (now.Length != CellBytes) return;
                (pending, pendingOffset) = (now, cell);
            }
            int at = regionBigEndian ? cursorDigit / 2 : CellBytes - 1 - cursorDigit / 2;
            pending[at] = (byte)((cursorDigit & 1) == 0 ? pending[at] & 0x0F | value << 4 : pending[at] & 0xF0 | value);
            anchorOffset = cell;
            if (++cursorDigit < CellBytes * 2) Refresh(true);
            else if (cell + (ulong)CellBytes < RegionLength) MoveCursor(1, false);
            else { CommitPending(); cursorDigit = 0; Refresh(true); }
        }

        private void MemoryChar(char c)
        {
            if (!cursorSet || viewMode == 0) return;
            if (cursorText)
            {
                if (c >= 32 && c <= 126 && Attempt(() => WriteRegion(cursorOffset, [(byte)c]))) MoveCursor(1, false);
            }
            else if (Uri.IsHexDigit(c)) TypeDigit(Convert.ToInt32(c.ToString(), 16));
        }

        private bool MemoryKey(int key, bool ctrl, bool shift)
        {
            if (!cursorSet) return false;
            int across = viewMode == 1 ? memoryRowBytes : 1;
            switch (key)
            {
                case 0x25 when viewMode >= 1: // Left and Right: digits of a value, or bytes
                    if (viewMode >= 2 && !shift && cursorDigit > 0) { cursorDigit--; InvalidateRect(hwnd, IntPtr.Zero, false); }
                    else MoveCursor(-1, shift);
                    return true;
                case 0x27 when viewMode >= 1:
                    if (viewMode >= 2 && !shift && cursorDigit < CellBytes * 2 - 1) { cursorDigit++; InvalidateRect(hwnd, IntPtr.Zero, false); }
                    else MoveCursor(1, shift);
                    return true;
                case 0x26: MoveCursor(-across, shift); return true;
                case 0x28: MoveCursor(across, shift); return true;
                case 0x21: MoveCursor(-(long)across * AvailableRows, shift); return true;
                case 0x22: MoveCursor((long)across * AvailableRows, shift); return true;
                case 0x24 when ctrl: SetCursor(0, shift); memoryOffset = 0; Refresh(true); return true;
                case 0x23 when ctrl && viewMode != 0: MoveCursor(RegionLength, shift); return true;
                case 0x24 when viewMode == 1: MoveCursor(-(long)((cursorOffset - memoryOffset) % (uint)across), shift); return true;
                case 0x23 when viewMode == 1: MoveCursor(across - 1 - (long)((cursorOffset - memoryOffset) % (uint)across), shift); return true;
                case 0x09 when viewMode == 1: CommitPending(); cursorText = !cursorText; cursorDigit = 0; Refresh(true); return true;
                case 0x0D: if (viewMode == 0) BeginAssemble(); else { CommitPending(); cursorDigit = 0; Refresh(true); } return true;
                case 0x1B:
                    if (pending != null) { pending = null; cursorDigit = 0; }
                    else if (cursorOffset != anchorOffset) anchorOffset = cursorOffset;
                    else cursorSet = false;
                    status = "";
                    Refresh(true);
                    return true;
                case 0x2E: if (viewMode == 0) EraseInstruction(); else FillZero(); return true;
                case 0x71 when viewMode != 0: BeginValue(); return true;
                case 0x56 when ctrl: PasteBytes(); return true;
            }
            return false;
        }

        private void FillZero()
        {
            pending = null;
            var (from, to) = SelectedRange();
            Attempt(() => WriteRegion(from, new byte[to - from + 1]));
            Refresh(true);
        }

        private void PasteBytes()
        {
            CommitPending();
            string text = PasteText();
            uint from = Math.Min(cursorOffset, anchorOffset);
            Attempt(() =>
            {
                byte[] data;
                if (cursorText) data = Encoding.Latin1.GetBytes(text);
                else
                {
                    List<byte> bytes = new();
                    foreach (string word in text.Split([' ', '\t', '\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        string hex = word.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? word[2..] : word;
                        if ((hex.Length & 1) != 0) hex = "0" + hex;
                        byte[] part = new byte[hex.Length / 2];
                        if (Convert.FromHexString(hex, part, out _, out _) != OperationStatus.Done) throw new FormatException("The clipboard holds no hexadecimal bytes.");
                        // Values are copied and pasted as they read.
                        if (viewMode >= 2 && part.Length == CellBytes && !regionBigEndian) Array.Reverse(part);
                        bytes.AddRange(part);
                    }
                    data = bytes.ToArray();
                }
                if (data.Length == 0) throw new FormatException("The clipboard holds nothing to paste.");
                WriteRegion(from, data);
                cursorOffset = viewMode == 0 ? from : (uint)(from + data.Length - 1) / (uint)CellBytes * (uint)CellBytes;
                anchorOffset = from;
            });
            Refresh(true);
        }

        private void CopyMemory()
        {
            if (!cursorSet) return;
            CommitPending();
            var (from, to) = SelectedRange();
            int length = (int)Math.Min(to - from + 1, MostCopied);
            byte[] data = ReadRegion(from, length);
            StringBuilder text = new();
            if (cursorText) text.Append(Printable(data));
            else if (viewMode == 1)
                for (int i = 0; i < data.Length; i++) text.Append(i == 0 ? "" : " ").Append(data[i].ToString("X2"));
            else if (viewMode >= 2)
                for (int i = 0; i + CellBytes <= data.Length; i += CellBytes) text.Append(i == 0 ? "" : "\r\n").Append(FormatAlignedValue(data, i, CellBytes));
            else if (GameConsole.ActiveConsole?.DebuggerWindow is { } debugger)
            {
                var region = regions[memoryRegion];
                for (int i = 0, width; i < data.Length; i += Math.Max(1, width))
                {
                    uint address = unchecked(region.Start + from + (uint)i);
                    string code = debugger.Disassemble(region.Processor, data, i, address, out width).Trim();
                    text.Append(i == 0 ? "" : "\r\n").Append(address.ToString("X8")).Append("  ").Append(code);
                }
            }
            CopyText(text.ToString());
        }

        // The raw bytes of an instruction, edited beside its text.
        private uint rawOffset;
        private int rawLength;
        private void BeginRaw(int row, int x)
        {
            rawOffset = lineOffsets[row]; rawLength = lineWidths[row];
            byte[] now = ReadRegion(rawOffset, rawLength);
            if (now.Length != rawLength) return;
            int left = MemoryTextX + 10 * monoWidth - 4;
            BeginEdit(Edit.Raw, FormatAssemblyValue(now, 0, rawLength), left, RowTop(row), (rawLength * 2 + 2) * monoWidth, RowHeight - 1, true, rawLength * 2, (x - left) / monoWidth);
            editOvertype = true;
        }

        private void WriteRaw()
        {
            if (editText.Length == 0) throw new FormatException("Type the bytes.");
            byte[] bytes = Convert.FromHexString(editText.PadLeft(rawLength * 2, '0'));
            if (AssemblyNumericValue(rawLength)) Array.Reverse(bytes);
            WriteRegion(rawOffset, bytes);
        }

        private void PaintMemoryRow(IntPtr dc, int row, int y, int h)
        {
            if (cursorSet)
            {
                var (from, to) = SelectedRange();
                uint start = lineOffsets[row], end = start + (uint)lineWidths[row] - 1;
                if (from <= end && to >= start)
                {
                    if (viewMode != 1) Fill(dc, MemoryTextX - 2, y, paintedWidth - MemoryTextX - 28, h - 1, selected);
                    else
                    {
                        int first = (int)(Math.Max(from, start) - start), last = (int)(Math.Min(to, end) - start);
                        Fill(dc, MemoryTextX + (10 + first * 3) * monoWidth - 2, y, ((last - first) * 3 + 2) * monoWidth + 4, h - 1, selected);
                        Fill(dc, MemoryTextX + (MemoryAsciiStartChar + first) * monoWidth, y, (last - first + 1) * monoWidth, h - 1, selected);
                    }
                }
                if (viewMode != 0 && cursorOffset >= start && cursorOffset <= end)
                {
                    int column = cursorText ? MemoryAsciiStartChar + (int)(cursorOffset - start) : 10 + (viewMode == 1 ? (int)(cursorOffset - start) * 3 : 0) + cursorDigit;
                    Fill(dc, MemoryTextX + column * monoWidth, y + h - 4, monoWidth, 3, accent);
                }
            }
            PaintMarker(dc, 17, y, lineMarkers[row]);
            if (viewMode == 0)
            {
                int active = cursorSet ? lineOffsets.IndexOf(cursorOffset) : -1, of = regions[memoryRegion].Processor;
                if (row == 0) MarkRegisters(of, active >= 0 ? lineCode[active] : null);
                DrawCode(dc, of, lines[row], lineCode[row], MemoryTextX, y, paintedWidth - 31, h - 1, ColorText);
            }
            else DrawTextLine(dc, lines[row], MemoryTextX, y, paintedWidth - MemoryTextX - 31, h - 1, ColorText, monoFont);
            if (pending != null && pendingOffset >= lineOffsets[row] && pendingOffset - lineOffsets[row] < (uint)lineWidths[row])
            {
                int column = 10 + (viewMode == 1 ? (int)(pendingOffset - lineOffsets[row]) * 3 : 0);
                DrawTextLine(dc, lines[row].Substring(column, CellBytes * 2), MemoryTextX + column * monoWidth, y, CellBytes * 2 * monoWidth + 2, h - 1, ColorChanged, monoFont);
            }
        }

        private void MemoryMenu(int x, int y)
        {
            if (!MemoryHit(x, y, out uint offset, out _, out bool text)) return;
            CommitPending();
            var (from, to) = cursorSet ? SelectedRange() : (1u, 0u);
            if (offset < from || offset > to) { cursorText = text; SetCursor(offset, false); (from, to) = SelectedRange(); }
            List<(string, Action, bool)> items = new();
            uint length = to - from + 1;
            AddPointItems(items, EntryInMemory(from, length, viewMode == 0), () => NewPointInMemory(from, length, viewMode == 0));
            if (viewMode == 0)
            {
                items.Add(("Assemble", BeginAssemble, false));
                items.Add(("Replace with NOP", EraseInstruction, false));
                items.Add(MenuDivider);
            }
            items.Add(("Copy", CopyMemory, false));
            items.Add(("Copy Address", () => CopyText(unchecked(regions[memoryRegion].Start + from).ToString("X8")), false));
            items.Add(("Paste", PasteBytes, false));
            items.Add(MenuDivider);
            if (viewMode >= 2) items.Add(("Change Value", () => BeginValue(), false));
            else if (viewMode == 1)
            {
                items.Add(("Change 1 Byte as a Number", () => BeginValue(V1.ScanValueType.U8), false));
                items.Add(("Change 2 Bytes as a Number", () => BeginValue(V1.ScanValueType.U16), false));
                items.Add(("Change 4 Bytes as a Number", () => BeginValue(V1.ScanValueType.U32), false));
                items.Add(("Change 4 Bytes as a Float", () => BeginValue(V1.ScanValueType.F32), false));
            }
            if (viewMode != 0) items.Add(("Fill with Zeros", FillZero, false));
            if (undo.Count != 0) items.Add(("Undo", Undo, false));
            if (viewMode != 0 || undo.Count != 0) items.Add(MenuDivider);
            items.Add(("Find", OpenFind, false));
            items.Add(("Go to Address", GoTo, false));
            OpenMenu(items, x, y);
        }

        private void GoTo()
        {
            LeaveEdit();
            settingsVisible = false;
            if (group is 1 or 3) SetGroup(0);
            string now = group == 2 ? $"{(uint)processorAssemblyAddress:X8}" : regions.Length == 0 ? "00000000" : unchecked(regions[memoryRegion].Start + (cursorSet ? cursorOffset : memoryOffset)).ToString("X8");
            boxes[(int)Box.Goto] = now;
            OpenPopup(Popup.Goto, Box.Goto);
        }

        // An address of the memory on screen, of its processor, or of another memory.
        private void GoToAddress(ulong address)
        {
            if (group == 2)
            {
                codeHasSelection = false;
                if (CpuOf(processor) is int cpu and >= 0) ShowCode(cpu, address);
                else { StopTracking(); processorAssemblyAddress = address; SelectCode(address); Refresh(true); }
                return;
            }
            bool Holds(int index) => address >= regions[index].Start && address - regions[index].Start < (ulong)regions[index].Length;
            if (Holds(memoryRegion)) { ShowRegion(memoryRegion, (uint)(address - regions[memoryRegion].Start), viewMode == 0); return; }
            if (Target is { } target)
                foreach (int cpu in new[] { CpuOf(regions[memoryRegion].Processor), 0 })
                    if (cpu >= 0 && RegionAt(target.BusSpace(cpu), address, cpu) is { } at) { ShowRegion(at.Region, at.Offset, viewMode == 0); return; }
            foreach (int index in memoryTabRegions)
                if (Holds(index)) { ShowRegion(index, (uint)(address - regions[index].Start), viewMode == 0); return; }
            throw new FormatException($"No memory here has the address {address:X8}.");
        }

        private static (int Region, uint Offset)? RegionAt(int space, ulong address, int cpu = -1) => Cdp.InProcess(context =>
        {
            if (cpu >= 0 && !context.Target.Translate(cpu, (uint)address, false, out space, out address)) return null;
            return space < 0 ? null : Cdp.RegionOf(context, space, address);
        }, game: false);

        private void ShowSpace(int cpu, ulong address, bool code, int space = -1)
        {
            var at = RegionAt(space, address, cpu) ?? throw new FormatException($"No memory here has the address {address:X8}.");
            ShowRegion(at.Region, at.Offset, code);
        }

        private void ShowRegion(int region, uint offset, bool code)
        {
            CommitPending();
            if (group != 0) ResetView(0);
            memoryRegion = region;
            if (code) viewMode = 0;
            else if (viewMode == 0) viewMode = 1;
            uint cell = (uint)CellBytes;
            offset -= offset % cell;
            cursorText = false;
            SetCursor(offset, false);
            uint step = viewMode == 1 ? (uint)memoryRowBytes : cell;
            memoryOffset = offset - offset % step;
            Refresh(true);
        }
    }
}
