using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using PX86.Grpc;
using V1 = ConsoleDebug.V1;

namespace PX86
{
    // Memory search: a first scan, scans that narrow it, and the results with their values now.
    internal sealed partial class DebuggerWindow
    {
        private enum FindAs { Number, Hex, Bits, Text, WideText }
        // Type unspecified: a number of any size.
        private static readonly (string Name, V1.ScanValueType Type, FindAs As)[] FindTypes =
        [
            ("Any size", V1.ScanValueType.Unspecified, FindAs.Number),
            ("1 byte", V1.ScanValueType.U8, FindAs.Number), ("2 bytes", V1.ScanValueType.U16, FindAs.Number), ("4 bytes", V1.ScanValueType.U32, FindAs.Number), ("8 bytes", V1.ScanValueType.U64, FindAs.Number),
            ("1 byte, signed", V1.ScanValueType.I8, FindAs.Number), ("2 bytes, signed", V1.ScanValueType.I16, FindAs.Number), ("4 bytes, signed", V1.ScanValueType.I32, FindAs.Number), ("8 bytes, signed", V1.ScanValueType.I64, FindAs.Number),
            ("Float", V1.ScanValueType.F32, FindAs.Number), ("Double", V1.ScanValueType.F64, FindAs.Number),
            ("Hex bytes", V1.ScanValueType.Bytes, FindAs.Hex), ("Bits", V1.ScanValueType.Bytes, FindAs.Bits),
            ("Text", V1.ScanValueType.String, FindAs.Text), ("Text, 2 bytes a character", V1.ScanValueType.String, FindAs.WideText)
        ];
        private static readonly (string Name, V1.ScanComparison How)[] FindWays =
        [
            ("Exact Match", V1.ScanComparison.Equal), ("Not Equal To", V1.ScanComparison.NotEqual), ("Greater Than", V1.ScanComparison.Greater), ("Less Than", V1.ScanComparison.Less),
            ("In Between", V1.ScanComparison.Between), ("Changed", V1.ScanComparison.Changed), ("Unchanged", V1.ScanComparison.Unchanged),
            ("Increased", V1.ScanComparison.Increased), ("Decreased", V1.ScanComparison.Decreased), ("Increased By", V1.ScanComparison.IncreasedBy), ("Decreased By", V1.ScanComparison.DecreasedBy)
        ];
        private int findKind;
        private V1.ScanValueType FindType => FindTypes[findKind].Type;
        private FindAs FindKind => FindTypes[findKind].As;
        private bool findHex, findCase = true;
        private bool? findBigEndian;
        private List<V1.ScanValueType> findRowTypes = new();
        private bool resultHex, resultAll;
        private V1.ScanComparison findHow = V1.ScanComparison.Equal;
        // Memories ticked or not by hand; the others are as they start: ticked when they can be written.
        private readonly Dictionary<string, bool> findTicks = new();
        private bool findUnknown, findAligned = true, scanning, findActive, findUndo;
        private uint findScans;
        private ulong findTotal, findSelected;
        private readonly List<V1.SearchResult> findRows = new();
        private string findHeading = "";
        private V1.SearchResult? resultEdited;

        private static bool IsPattern(V1.ScanValueType type) => type is V1.ScanValueType.Bytes or V1.ScanValueType.String;
        private static int WidthOf(V1.ScanValueType type) => type switch
        {
            V1.ScanValueType.U8 or V1.ScanValueType.I8 => 1, V1.ScanValueType.U16 or V1.ScanValueType.I16 => 2,
            V1.ScanValueType.U64 or V1.ScanValueType.I64 or V1.ScanValueType.F64 => 8, _ => 4
        };
        private static bool NeedsValue(V1.ScanComparison how) =>
            how is <= V1.ScanComparison.Between or V1.ScanComparison.IncreasedBy or V1.ScanComparison.DecreasedBy;

        // The ways that fit: no earlier values before the first scan; bytes and text are equal or not.
        private List<(string Name, V1.ScanComparison How)> Ways() => [.. Array.FindAll(FindWays, way =>
            (findActive || way.How <= V1.ScanComparison.Between) &&
            (!IsPattern(FindType) || way.How is V1.ScanComparison.Equal or V1.ScanComparison.NotEqual or V1.ScanComparison.Changed or V1.ScanComparison.Unchanged))];

        private List<(string Name, string Id, bool On)> FindPlaces()
        {
            if (Target is not { } target) return new();
            try { return Cdp.Memories().ConvertAll(m => (m.Name, target.Spaces[m.Space].Id, findTicks.GetValueOrDefault(target.Spaces[m.Space].Id, m.Writable))); }
            catch (RpcError) { return new(); }
        }

        // Reads the results on screen. While a scan runs the last ones stay.
        private void UpdateSearch(int rows)
        {
            if (scanning) return;
            try
            {
                var page = Cdp.SearchPage((ulong)textOffset, (uint)Math.Max(1, rows));
                bool before = findActive;
                findActive = page != null;
                // After a scan for anything, what has changed is what there is to ask.
                if (findActive && !before && findUnknown) (findHow, findUnknown) = (V1.ScanComparison.Changed, false);
                findRows.Clear();
                if (page is not { } now) { findTotal = 0; return; }
                (findTotal, findRowTypes, findScans, findUndo) = (now.Page.Total, now.Types, now.Scans, now.CanUndo);
                if (now.Type != FindType) findKind = Array.FindIndex(FindTypes, t => t.Type == now.Type); // started elsewhere
                findRows.AddRange(now.Page.Results);
                if ((ulong)textOffset >= findTotal && textOffset != 0) { textOffset = 0; UpdateSearch(rows); }
            }
            catch (RpcError) { findActive = false; findTotal = 0; findRows.Clear(); }
        }

        // What a choice makes needless is greyed out, never taken away.
        private void LayoutSearch()
        {
            var ways = Ways();
            if (!ways.Exists(w => w.How == findHow)) findHow = ways[0].How;
            var places = FindPlaces();
            bool open = !findActive && !scanning, number = FindKind == FindAs.Number, text = FindKind is FindAs.Text or FindAs.WideText;
            bool wide = !IsPattern(FindType) && WidthOf(FindType) > 1, valued = !findUnknown && NeedsValue(findHow);
            Action? When(bool can, Action act) => can ? () => { act(); Refresh(true); } : null;

            AddTick("Select All", When(open && places.Count != 0, () =>
            {
                bool on = !places.TrueForAll(p => p.On);
                foreach (var place in places) findTicks[place.Id] = on;
            }), places.Count != 0 && places.TrueForAll(p => p.On));
            foreach (var place in places) AddTick(place.Name, When(open, () => findTicks[place.Id] = !place.On), place.On);
            NextLine();

            AddList(FindTypes[findKind].Name, !open ? null : () =>
            {
                List<(string, Action, bool)> kinds = new();
                for (int i = 0; i < FindTypes.Length; i++) { int kind = i; kinds.Add((FindTypes[i].Name, () => { findKind = kind; Refresh(true); }, i == findKind)); }
                return kinds;
            }, TextWidth("2 bytes, signed", uiFont) + 42);
            AddList(ways.Find(w => w.How == findHow).Name, findUnknown || scanning ? null : () =>
                ways.ConvertAll(w => (w.Name, (Action)(() => { findHow = w.How; Refresh(true); }), w.How == findHow)), TextWidth("Decreased By", uiFont) + 42);
            AddField("", Box.FindValue, 22 * monoWidth, valued);
            AddField("and", Box.FindTo, 16 * monoWidth, valued && findHow == V1.ScanComparison.Between);
            AddOption("Decimal", number && valued ? () => SetBase(false) : null, !findHex);
            AddOption("Hex", number && valued ? () => SetBase(true) : null, findHex);
            if (valued) AddText(FindHint());
            NextLine();

            AddTick("Unknown value", When(open, () => findUnknown = !findUnknown), findUnknown);
            AddTick("Aligned addresses", When(open && wide, () => findAligned = !findAligned), findAligned);
            AddTick("Match case", When(!scanning && text, () => findCase = !findCase), findCase);
            (string Name, bool? Big)[] orders = [("Console's byte order", null), ("Little-endian", false), ("Big-endian", true)];
            AddList(Array.Find(orders, o => o.Big == findBigEndian).Name, !open || !wide && FindKind != FindAs.WideText ? null : () =>
                [.. Array.ConvertAll(orders, o => (o.Name, (Action)(() => { findBigEndian = o.Big; Refresh(true); }), o.Big == findBigEndian))], TextWidth(orders[0].Name, uiFont) + 42);
            bool one = open && places.FindAll(p => p.On).Count == 1;
            AddField("from", Box.FindFrom, 10 * monoWidth, one);
            AddField("to", Box.FindEnd, 10 * monoWidth, one);
            NextLine();

            AddButton(findActive ? "Next Scan" : "First Scan", scanning || !loaded ? null : Scan);
            AddButton("Undo Scan", scanning || !findActive || !findUndo ? null : () => { Attempt(Cdp.UndoScan); Refresh(true); });
            AddButton("New Search", scanning || !findActive ? null : () => { Cdp.EndSearch(); textOffset = 0; findSelected = 0; Refresh(true); });
            AddText(scanning ? "Searching" : !findActive ? "" : $"{findTotal:N0} result{(findTotal == 1 ? "" : "s")} after {findScans} scan{(findScans == 1 ? "" : "s")}");
        }

        // What was typed stays the same number when the base changes.
        private void SetBase(bool hex)
        {
            if (findHex == hex) return;
            foreach (Box box in new[] { Box.FindValue, Box.FindTo })
                if (InOtherBase(boxes[(int)box]) is { } same) boxes[(int)box] = same;
            findHex = hex;
            Refresh(true);
        }

        private string? InOtherBase(string text)
        {
            if (FindType is V1.ScanValueType.F32 or V1.ScanValueType.F64)
            {
                byte[] bytes;
                try { bytes = ParseValue(FindType, text, findHex); } catch (FormatException) { return null; }
                Array.Resize(ref bytes, 8);
                return ShowNumber(FindType, BinaryPrimitives.ReadUInt64LittleEndian(bytes), !findHex);
            }
            if (ParseWhole(text, findHex) is not { } whole) return null;
            return findHex ? whole.ToString() : (whole.Sign < 0 ? "-" : "") + HexOf(BigInteger.Abs(whole));
        }

        private static string HexOf(BigInteger number) => number.ToString("X").TrimStart('0') is { Length: > 0 } digits ? digits : "0";

        private string FindHint()
        {
            switch (FindKind)
            {
                case FindAs.Hex: return "like DE AD ?? EF, where ? is any digit";
                case FindAs.Bits: return "like 0110 ??01, where ? is either";
                case FindAs.Text or FindAs.WideText: return "";
            }
            string text = boxes[(int)Box.FindValue];
            return text.Trim().Length == 0 ? "" : InOtherBase(text) is { } other ? findHex ? "= " + other : "= 0x" + other : "";
        }

        // 0x, $ and a final h say hexadecimal whatever the base is.
        private static BigInteger? ParseWhole(string text, bool hex)
        {
            text = text.Replace(" ", "").Replace(",", "");
            bool negative = text.StartsWith('-');
            if (negative || text.StartsWith('+')) text = text[1..];
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) (text, hex) = (text[2..], true);
            else if (text.StartsWith('$')) (text, hex) = (text[1..], true);
            else if (text.EndsWith('h') || text.EndsWith('H')) (text, hex) = (text[..^1], true);
            if (text.Length == 0) return null;
            foreach (char c in text) if (hex ? !Uri.IsHexDigit(c) : !char.IsAsciiDigit(c)) return null;
            BigInteger value = hex ? BigInteger.Parse("0" + text, NumberStyles.AllowHexSpecifier) : BigInteger.Parse(text, CultureInfo.InvariantCulture);
            return negative ? -value : value;
        }

        private static FormatException NotANumber(string text, bool hex) => new(text.Trim().Length == 0 ? "Type a value." :
            hex ? $"'{text}' is not a hexadecimal number." : ParseWhole(text, true) != null ? $"'{text}' is hexadecimal: choose Hex." : $"'{text}' is not a number.");

        // A value as typed, little-endian in its width.
        private static byte[] ParseValue(V1.ScanValueType type, string text, bool hex)
        {
            byte[] bytes = new byte[WidthOf(type)];
            bool real = type is V1.ScanValueType.F32 or V1.ScanValueType.F64;
            if (real && !hex && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
            {
                if (bytes.Length == 4) BinaryPrimitives.WriteSingleLittleEndian(bytes, (float)number);
                else BinaryPrimitives.WriteDoubleLittleEndian(bytes, number);
                return bytes;
            }
            BigInteger value = ParseWhole(text, hex) ?? throw NotANumber(text, hex);
            int bits = bytes.Length * 8;
            if (value >= BigInteger.One << bits || value < -(BigInteger.One << bits - 1)) throw new FormatException($"{text} does not fit {bytes.Length} byte{(bytes.Length == 1 ? "" : "s")}.");
            ulong raw = (ulong)(value & ulong.MaxValue);
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(raw >> i * 8);
            return bytes;
        }

        private static Cdp.Number ParseNumber(string text, bool hex)
        {
            if (ParseWhole(text, hex) is { } whole)
                return whole <= ulong.MaxValue && whole >= long.MinValue ? new(whole, (double)whole) : throw new FormatException($"{text} does not fit 8 bytes.");
            return !hex && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) ? new(null, number) : throw NotANumber(text, hex);
        }

        // Bytes, bits or text, and which of their bits count (null: all).
        private static (byte[] Bytes, byte[]? Mask) ParsePattern(FindAs kind, string text, bool matchCase)
        {
            byte[] bytes, mask;
            if (kind is FindAs.Text or FindAs.WideText)
            {
                if (text.Length == 0) throw new FormatException("Type the text.");
                bytes = kind == FindAs.Text ? Encoding.UTF8.GetBytes(text) : Encoding.Unicode.GetBytes(text);
                if (matchCase) return (bytes, null);
                mask = new byte[bytes.Length];
                Array.Fill(mask, (byte)0xFF);
                int step = kind == FindAs.Text ? 1 : 2;
                for (int i = 0; i < bytes.Length; i += step)
                    if (char.IsAsciiLetter((char)bytes[i]) && (step == 1 || bytes[i + 1] == 0)) { mask[i] = 0xDF; bytes[i] &= 0xDF; }
                return (bytes, mask);
            }
            text = text.Replace(" ", "");
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
            int digits = kind == FindAs.Hex ? 2 : 8, each = 8 / digits;
            if (text.Length == 0 || text.Length % digits != 0) throw Whole();
            bytes = new byte[text.Length / digits];
            mask = new byte[bytes.Length];
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool any = c == '?';
                if (!any && !(kind == FindAs.Hex ? Uri.IsHexDigit(c) : c is '0' or '1')) throw Whole();
                bytes[i / digits] = (byte)(bytes[i / digits] << each | (any ? 0 : Convert.ToInt32(c.ToString(), 16)));
                mask[i / digits] = (byte)(mask[i / digits] << each | (any ? 0 : (1 << each) - 1));
            }
            return (bytes, Array.TrueForAll(mask, m => m == 0xFF) ? null : mask);

            FormatException Whole() => new(kind == FindAs.Hex ? "Type whole bytes in hexadecimal, like DE AD ?? EF." : "Type whole bytes in binary, like 0110 ??01.");
        }

        private static string ShowNumber(V1.ScanValueType type, ulong raw, bool hex = false) => hex ? raw.ToString("X" + WidthOf(type) * 2) : type switch
        {
            V1.ScanValueType.F32 => BitConverter.UInt32BitsToSingle((uint)raw).ToString("G9", CultureInfo.InvariantCulture),
            V1.ScanValueType.F64 => BitConverter.UInt64BitsToDouble(raw).ToString("G17", CultureInfo.InvariantCulture),
            V1.ScanValueType.I8 => ((sbyte)raw).ToString(), V1.ScanValueType.I16 => ((short)raw).ToString(),
            V1.ScanValueType.I32 => ((int)raw).ToString(), V1.ScanValueType.I64 => ((long)raw).ToString(), _ => raw.ToString()
        };

        private string ShowValue(V1.ScanValueType type, V1.Value? value, bool hex = false)
        {
            if (value == null) return "?";
            byte[] bytes = value.Bytes;
            if (!IsPattern(type)) return ShowNumber(type, value.U64 ?? 0, hex);
            if (hex || type == V1.ScanValueType.Bytes && FindKind != FindAs.Bits) return Convert.ToHexString(bytes);
            if (FindKind == FindAs.Bits) return string.Join(' ', Array.ConvertAll(bytes, b => b.ToString("b8")));
            if (FindKind != FindAs.WideText) return Printable(bytes);
            byte[] characters = new byte[bytes.Length / 2];
            for (int i = 0; i < characters.Length; i++) characters[i] = Math.Max(bytes[i * 2], bytes[i * 2 + 1]);
            return Printable(characters);
        }

        private V1.ScanValueType TypeOf(V1.SearchResult row) =>
            findRows.IndexOf(row) is int at and >= 0 && at < findRowTypes.Count ? findRowTypes[at] : FindType;

        // The ticked memories. A single one can be searched in part, as its own page numbers it; an empty field is that end.
        private V1.AddressRange[] FindRanges()
        {
            var places = FindPlaces().FindAll(p => p.On);
            if (places.Count == 0) throw new FormatException("Tick the memory to search.");
            if (places.Count > 1) return [.. places.ConvertAll(p => new V1.AddressRange { Space = p.Id })];
            string space = places[0].Id;
            V1.AddressRange range = new() { Space = space };
            ulong size = Target is { } target && SpaceIndex(space) is int index and >= 0 ? target.Spaces[index].Size : 0;
            string from = boxes[(int)Box.FindFrom], to = boxes[(int)Box.FindEnd];
            if (from.Trim().Length != 0) range.Address = FromShown(space, ParseAddress(from));
            ulong last = to.Trim().Length != 0 ? FromShown(space, ParseAddress(to)) : size - 1;
            if (range.Address > last || last >= size) throw new FormatException("This memory has no such addresses.");
            range.Length = last - range.Address + 1;
            return [range];
        }

        private void Scan()
        {
            if (scanning) return;
            Attempt(() =>
            {
                bool first = !findActive;
                V1.ScanComparison how = findUnknown && first ? V1.ScanComparison.Unknown : findHow;
                bool valued = NeedsValue(how), between = how == V1.ScanComparison.Between;
                string text = boxes[(int)Box.FindValue], end = boxes[(int)Box.FindTo];
                bool? bigEndian = FindKind == FindAs.WideText || !IsPattern(FindType) && WidthOf(FindType) > 1 ? findBigEndian : null;
                V1.AddressRange[] ranges = first ? FindRanges() : [];
                Action scan;
                if (FindType == V1.ScanValueType.Unspecified)
                {
                    Cdp.Number? value = valued ? ParseNumber(text, findHex) : null, to = between ? ParseNumber(end, findHex) : null;
                    bool aligned = findAligned;
                    scan = first ? () => Cdp.BeginAnySize(ranges, bigEndian, aligned, how, value, to) : () => Cdp.ContinueAnySize(how, value, to);
                }
                else
                {
                    V1.Value? value = null, to = null;
                    Cdp.PatternRules? rules = null;
                    if (valued && IsPattern(FindType))
                    {
                        var (bytes, mask) = ParsePattern(FindKind, text, findCase);
                        (value, rules) = (new() { Bytes = bytes }, new(mask, FindKind == FindAs.WideText));
                    }
                    else if (valued) value = new() { Bytes = ParseValue(FindType, text, findHex) };
                    if (between) to = new() { Bytes = ParseValue(FindType, end, findHex) };
                    V1.StartSearchRequest start = new() { Type = FindType, Comparison = how, Value = value, ValueTo = to, Aligned = findAligned, BigEndian = bigEndian };
                    start.Ranges.AddRange(ranges);
                    V1.NextSearchRequest next = new() { Comparison = how, Value = value, ValueTo = to };
                    scan = first ? () => Cdp.BeginSearch(start, rules) : () => Cdp.ContinueSearch(next, rules);
                }
                scanning = true;
                quickLast = false;
                textOffset = 0;
                findSelected = 0;
                Background(() => { scan(); return Task.CompletedTask; }, () => scanning = false);
            });
            Refresh(true);
        }

        private void RefreshResults()
        {
            if (!findActive) return;
            Dictionary<string, string> names = new();
            foreach (var (name, id, _) in FindPlaces()) names[id] = name;
            bool anySize = FindType == V1.ScanValueType.Unspecified, pattern = IsPattern(FindType);
            int place = 6, wide = 22, hexWide = 16;
            foreach (var row in findRows)
            {
                place = Math.Max(place, names.GetValueOrDefault(row.Address!.Space, row.Address.Space).Length);
                if (!pattern) continue;
                wide = Math.Clamp(ShowValue(FindType, row.Previous).Length, wide, 48);
                hexWide = Math.Clamp(row.Previous!.Bytes.Length * 2, hexWide, 48);
            }
            bool showHex = FindKind != FindAs.Hex;
            findHeading = $"{"MEMORY".PadRight(place)}  ADDRESS   {(anySize ? "SIZE     " : "")}{"VALUE NOW".PadRight(wide)}  {(showHex ? "HEX".PadRight(hexWide) + "  " : "")}AT THE LAST SCAN";
            foreach (var row in findRows)
            {
                V1.ScanValueType type = TypeOf(row);
                string size = !anySize ? "" : (type == V1.ScanValueType.F32 ? "Float" : WidthOf(type) == 1 ? "1 byte" : WidthOf(type) + " bytes").PadRight(9);
                lines.Add($"{names.GetValueOrDefault(row.Address!.Space, row.Address.Space).PadRight(place)}  {Shown(row.Address):X8}  {size}" +
                    $"{ShowValue(type, row.Value).PadRight(wide)}  {(showHex ? ShowValue(type, row.Value, true).PadRight(hexWide) + "  " : "")}{ShowValue(type, row.Previous, findHex)}");
            }
        }

        private V1.SearchResult? SelectedResult => findSelected >= (ulong)textOffset && findSelected - (ulong)textOffset < (ulong)findRows.Count
            ? findRows[(int)(findSelected - (ulong)textOffset)] : null;

        private static int SpaceIndex(string id) => Target is { } target ? Array.FindIndex(target.Spaces, s => s.Id == id) : -1;

        private void ShowResult()
        {
            if (SelectedResult is { } row) Attempt(() => ShowSpace(-1, row.Address!.Address_, false, SpaceIndex(row.Address.Space)));
        }

        // The value, or its hexadecimal column. All: the new value goes to every result.
        private void EditResult(bool hex = false, bool all = false)
        {
            if (SelectedResult is not { Value: not null } row) return;
            (resultEdited, resultHex, resultAll) = (row, hex, all);
            int at = (int)(findSelected - (ulong)textOffset), column = findHeading.IndexOf(hex ? "HEX " : "VALUE NOW", StringComparison.Ordinal);
            BeginEdit(Edit.Result, ShowValue(TypeOf(row), row.Value, hex), 17 + column * monoWidth - 4, RowTop(at), 24 * monoWidth, RowHeight - 1, false, 256);
        }

        private const int MostWritten = 10_000;
        private void WriteResult()
        {
            if (!resultAll) { Write(resultEdited!, TypeOf(resultEdited!)); return; }
            if (findTotal > MostWritten) throw new FormatException($"There are more than {MostWritten:N0} results: narrow them first.");
            var page = Cdp.SearchPage(0, MostWritten) ?? throw RpcError.Unavailable("There is no search.");
            for (int i = 0; i < page.Page.Results.Count; i++) Write(page.Page.Results[i], page.Types.Count != 0 ? page.Types[i] : FindType);

            void Write(V1.SearchResult row, V1.ScanValueType type)
            {
                int space = SpaceIndex(row.Address!.Space);
                if (space < 0) throw RpcError.Unavailable();
                bool bigEndian = findBigEndian ?? Cdp.SpaceBigEndian(Target!, space);
                byte[] bytes;
                if (!IsPattern(type))
                {
                    bytes = ParseValue(type, editText, resultHex);
                    if (bigEndian) Array.Reverse(bytes);
                }
                else
                {
                    bytes = ParsePattern(resultHex ? FindAs.Hex : FindKind, editText, true) is { Mask: null } typed ? typed.Bytes : throw new FormatException("Type the whole value.");
                    if (bytes.Length != row.Previous!.Bytes.Length) throw new FormatException($"The value has {row.Previous.Bytes.Length} bytes.");
                    if (FindKind == FindAs.WideText && !resultHex && bigEndian) for (int i = 0; i + 1 < bytes.Length; i += 2) Array.Reverse(bytes, i, 2);
                }
                if (!Cdp.WriteSpace(space, row.Address.Address_, bytes)) throw RpcError.Unavailable("This memory cannot be written.");
            }
        }

        // The next result, shown in the memory it is in.
        private void NextResult(int step)
        {
            var page = Cdp.SearchPage(0, 0);
            if (page is not { Page.Total: > 0 } now) { status = "There are no search results to go through."; Refresh(true); return; }
            long total = (long)Math.Min(now.Page.Total, int.MaxValue);
            if (group == 3) step = 0; // the selected one first
            findSelected = (ulong)((((long)findSelected + step) % total + total) % total);
            if (Cdp.SearchPage(findSelected, 1) is not { Page.Results: [var row, ..] }) return;
            if (Attempt(() => ShowSpace(-1, row.Address!.Address_, false, SpaceIndex(row.Address.Space)))) status = $"Result {findSelected + 1:N0} of {total:N0}";
        }

        private void WatchResult()
        {
            if (SelectedResult is not { } row || Target is not { } target) return;
            int length = IsPattern(FindType) ? row.Previous!.Bytes.Length : WidthOf(TypeOf(row)), space = SpaceIndex(row.Address!.Space);
            if (space >= 0) OpenNewPoint(RunsFrom(target, space, target.Spaces[space].Cpu), space, row.Address.Address_, (ulong)length, false);
        }

        private void ResultMenu(int x, int y)
        {
            int at = RowAt(y);
            if (at >= findRows.Count) return;
            findSelected = (ulong)(at + textOffset);
            var row = findRows[at];
            OpenMenu(
            [
                ("Set Breakpoint", WatchResult, false), MenuDivider,
                ("Change Value", () => EditResult(), false), ("Change Every Result", () => EditResult(all: true), false), MenuDivider,
                ("Copy Value", () => CopyText(ShowValue(TypeOf(row), row.Value)), false), ("Copy Value in Hexadecimal", () => CopyText(ShowValue(TypeOf(row), row.Value, true)), false),
                ("Copy Address", () => CopyText($"{Shown(row.Address!):X8}"), false), MenuDivider,
                ("Show in Memory", ShowResult, false)
            ], x, y);
        }

        private void MoveResult(int rows)
        {
            if (findTotal == 0) return;
            long at = Math.Clamp((long)findSelected + rows, 0, (long)Math.Min(findTotal, int.MaxValue) - 1);
            findSelected = (ulong)at;
            textOffset = (int)Math.Clamp(textOffset, Math.Max(0, at - AvailableRows + 1), at);
            Refresh(true);
        }
    }
}
