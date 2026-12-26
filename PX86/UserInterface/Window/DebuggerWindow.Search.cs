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
        private static readonly (string Name, V1.ScanValueType Type)[] FindTypes =
        [
            ("1 byte", V1.ScanValueType.U8), ("2 bytes", V1.ScanValueType.U16), ("4 bytes", V1.ScanValueType.U32), ("8 bytes", V1.ScanValueType.U64),
            ("1 byte, signed", V1.ScanValueType.I8), ("2 bytes, signed", V1.ScanValueType.I16), ("4 bytes, signed", V1.ScanValueType.I32), ("8 bytes, signed", V1.ScanValueType.I64),
            ("Float", V1.ScanValueType.F32), ("Double", V1.ScanValueType.F64), ("Hex bytes", V1.ScanValueType.Bytes), ("Text", V1.ScanValueType.String)
        ];
        private static readonly (string Name, V1.ScanComparison How)[] FindWays =
        [
            ("Exactly", V1.ScanComparison.Equal), ("Not", V1.ScanComparison.NotEqual), ("Greater than", V1.ScanComparison.Greater), ("Less than", V1.ScanComparison.Less),
            ("Between", V1.ScanComparison.Between), ("Unknown value", V1.ScanComparison.Unknown), ("Changed", V1.ScanComparison.Changed), ("Unchanged", V1.ScanComparison.Unchanged),
            ("Increased", V1.ScanComparison.Increased), ("Decreased", V1.ScanComparison.Decreased), ("Increased by", V1.ScanComparison.IncreasedBy), ("Decreased by", V1.ScanComparison.DecreasedBy)
        ];
        private V1.ScanValueType findType = V1.ScanValueType.U32;
        private V1.ScanComparison findHow = V1.ScanComparison.Equal;
        private string findSpace = "";
        private bool findAligned = true, scanning, findActive, findUndo;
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
            (findActive ? way.How != V1.ScanComparison.Unknown : way.How <= V1.ScanComparison.Between || way.How == V1.ScanComparison.Unknown) &&
            (!IsPattern(findType) || way.How is V1.ScanComparison.Equal or V1.ScanComparison.NotEqual or V1.ScanComparison.Changed or V1.ScanComparison.Unchanged))];

        private List<(string Name, string Id)> FindPlaces()
        {
            List<(string, string)> places = [("All memory", "")];
            if (Target is not { } target) return places;
            try
            {
                Cdp.InProcess(context =>
                {
                    for (int i = 0; i < target.Spaces.Length; i++) if (!target.Spaces[i].Bus) places.Add((Cdp.SpaceName(context, i), target.Spaces[i].Id));
                    return 0;
                }, game: false);
            }
            catch (RpcError) { }
            return places;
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
                if (findActive && !before && findHow == V1.ScanComparison.Unknown) findHow = V1.ScanComparison.Changed;
                findRows.Clear();
                if (page is not { } now) { findTotal = 0; return; }
                (findTotal, findType, findScans, findUndo) = (now.Page.Total, now.Type, now.Scans, now.CanUndo);
                findRows.AddRange(now.Page.Results);
                if ((ulong)textOffset >= findTotal && textOffset != 0) { textOffset = 0; UpdateSearch(rows); }
            }
            catch (RpcError) { findActive = false; findTotal = 0; findRows.Clear(); }
        }

        private void LayoutSearch()
        {
            var ways = Ways();
            if (!ways.Exists(w => w.How == findHow)) findHow = ways[0].How;
            var places = FindPlaces();
            if (!places.Exists(p => p.Id == findSpace)) findSpace = "";
            AddList(Array.Find(FindTypes, t => t.Type == findType).Name, findActive || scanning ? null : () =>
                [.. Array.ConvertAll(FindTypes, t => (t.Name, (Action)(() => { findType = t.Type; Refresh(true); }), t.Type == findType))]);
            AddList(places.Find(p => p.Id == findSpace).Name, findActive || scanning ? null : () =>
                places.ConvertAll(p => (p.Name, (Action)(() => { findSpace = p.Id; Refresh(true); }), p.Id == findSpace)));
            if (!IsPattern(findType) && WidthOf(findType) > 1)
                AddButton(findAligned ? "Aligned addresses" : "Every address", findActive || scanning ? null : () => { findAligned = !findAligned; Refresh(true); }, false);
            NextLine();
            AddList(ways.Find(w => w.How == findHow).Name, () => ways.ConvertAll(w => (w.Name, (Action)(() => { findHow = w.How; Refresh(true); }), w.How == findHow)));
            if (NeedsValue(findHow)) AddField("", Box.FindValue, 26 * monoWidth);
            if (findHow == V1.ScanComparison.Between) AddField("and", Box.FindTo, 18 * monoWidth);
            NextLine();
            AddButton(findActive ? "Next scan" : "First scan", scanning || !loaded ? null : Scan);
            if (findActive)
            {
                AddButton("Undo scan", scanning || !findUndo ? null : () => { Attempt(Cdp.UndoScan); Refresh(true); });
                AddButton("New search", scanning ? null : () => { Cdp.EndSearch(); textOffset = 0; Refresh(true); });
            }
            AddText(scanning ? "Searching" : !findActive ? "" : $"{findTotal:N0} result{(findTotal == 1 ? "" : "s")} after {findScans} scan{(findScans == 1 ? "" : "s")}");
        }

        // A value as typed, little-endian in its width, or a pattern as it is.
        private static byte[] ParseValue(V1.ScanValueType type, string text)
        {
            if (type == V1.ScanValueType.String) return text.Length != 0 ? Encoding.UTF8.GetBytes(text) : throw new FormatException("Type the text.");
            text = text.Trim();
            if (text.Length == 0) throw new FormatException("Type a value.");
            bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (type == V1.ScanValueType.Bytes)
            {
                string digits = (hex ? text[2..] : text).Replace(" ", "");
                byte[] pattern = new byte[digits.Length / 2];
                return (digits.Length & 1) == 0 && Convert.FromHexString(digits, pattern, out _, out _) == OperationStatus.Done ? pattern
                    : throw new FormatException("Type whole bytes in hexadecimal, like DE AD BE EF.");
            }
            byte[] bytes = new byte[WidthOf(type)];
            if (type is V1.ScanValueType.F32 or V1.ScanValueType.F64)
            {
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)) throw new FormatException($"'{text}' is not a number.");
                if (bytes.Length == 4) BinaryPrimitives.WriteSingleLittleEndian(bytes, (float)number);
                else BinaryPrimitives.WriteDoubleLittleEndian(bytes, number);
                return bytes;
            }
            BigInteger value;
            if (hex ? !BigInteger.TryParse("0" + text[2..], NumberStyles.AllowHexSpecifier, null, out value) : !BigInteger.TryParse(text, out value)) throw new FormatException($"'{text}' is not a whole number.");
            int bits = bytes.Length * 8;
            if (value >= BigInteger.One << bits || value < -(BigInteger.One << bits - 1)) throw new FormatException($"{text} does not fit {bytes.Length} byte{(bytes.Length == 1 ? "" : "s")}.");
            ulong raw = (ulong)(value & ulong.MaxValue);
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(raw >> i * 8);
            return bytes;
        }

        private static string ShowValue(V1.ScanValueType type, V1.Value? value)
        {
            if (value == null) return "?";
            byte[] bytes = value.Bytes;
            if (type == V1.ScanValueType.String) return Printable(bytes);
            if (type == V1.ScanValueType.Bytes) return Convert.ToHexString(bytes);
            ulong raw = value.U64 ?? 0;
            return type switch
            {
                V1.ScanValueType.F32 => BitConverter.UInt32BitsToSingle((uint)raw).ToString("G9", CultureInfo.InvariantCulture),
                V1.ScanValueType.F64 => BitConverter.UInt64BitsToDouble(raw).ToString("G17", CultureInfo.InvariantCulture),
                V1.ScanValueType.I8 => ((sbyte)raw).ToString(), V1.ScanValueType.I16 => ((short)raw).ToString(),
                V1.ScanValueType.I32 => ((int)raw).ToString(), V1.ScanValueType.I64 => ((long)raw).ToString(), _ => raw.ToString()
            };
        }

        private void Scan()
        {
            if (scanning) return;
            Attempt(() =>
            {
                bool first = !findActive;
                V1.Value? value = NeedsValue(findHow) ? new() { Bytes = ParseValue(findType, boxes[(int)Box.FindValue]) } : null;
                V1.Value? to = findHow == V1.ScanComparison.Between ? new() { Bytes = ParseValue(findType, boxes[(int)Box.FindTo]) } : null;
                V1.StartSearchRequest start = new() { Type = findType, Comparison = findHow, Value = value, ValueTo = to, Aligned = findAligned };
                if (findSpace.Length != 0) start.Ranges.Add(new() { Space = findSpace });
                V1.NextSearchRequest next = new() { Comparison = findHow, Value = value, ValueTo = to };
                scanning = true;
                textOffset = 0;
                Background(() => { if (first) Cdp.BeginSearch(start); else Cdp.ContinueSearch(next); return Task.CompletedTask; }, () => scanning = false);
            });
            Refresh(true);
        }

        private void RefreshResults()
        {
            if (!findActive) return;
            Dictionary<string, string> names = new();
            foreach (var (name, id) in FindPlaces()) names[id] = name;
            int place = 6, wide = IsPattern(findType) ? 24 : 22;
            foreach (var row in findRows) place = Math.Max(place, names.GetValueOrDefault(row.Address!.Space, row.Address.Space).Length);
            findHeading = $"{"MEMORY".PadRight(place)}  ADDRESS   {"VALUE NOW".PadRight(wide)}  {"HEX".PadRight(16)}  AT THE LAST SCAN";
            foreach (var row in findRows)
            {
                string hex = IsPattern(findType) || row.Value == null ? "" : row.Value.U64!.Value.ToString("X" + WidthOf(findType) * 2);
                lines.Add($"{names.GetValueOrDefault(row.Address!.Space, row.Address.Space).PadRight(place)}  {Shown(row.Address):X8}  " +
                    $"{ShowValue(findType, row.Value).PadRight(wide)}  {hex.PadRight(16)}  {ShowValue(findType, row.Previous)}");
            }
        }

        private V1.SearchResult? SelectedResult => findSelected >= (ulong)textOffset && findSelected - (ulong)textOffset < (ulong)findRows.Count
            ? findRows[(int)(findSelected - (ulong)textOffset)] : null;

        private static int SpaceIndex(string id) => Target is { } target ? Array.FindIndex(target.Spaces, s => s.Id == id) : -1;

        private void ShowResult()
        {
            if (SelectedResult is { } row) Attempt(() => ShowSpace(-1, row.Address!.Address_, false, SpaceIndex(row.Address.Space)));
        }

        private void EditResult()
        {
            if (SelectedResult is not { Value: not null } row) return;
            resultEdited = row;
            int at = (int)(findSelected - (ulong)textOffset), column = findHeading.IndexOf("VALUE NOW", StringComparison.Ordinal);
            BeginEdit(Edit.Result, ShowValue(findType, row.Value), 17 + column * monoWidth - 4, RowTop(at), 24 * monoWidth, RowHeight - 1, false, 256);
        }

        private void WriteResult()
        {
            var row = resultEdited!;
            byte[] bytes = ParseValue(findType, editText);
            int space = SpaceIndex(row.Address!.Space);
            if (space < 0) throw RpcError.Unavailable();
            if (IsPattern(findType)) { if (bytes.Length != row.Value!.Bytes.Length) throw new FormatException($"The value has {row.Value.Bytes.Length} bytes."); }
            else if (Cdp.SpaceBigEndian(Target!, space)) Array.Reverse(bytes);
            if (!Cdp.WriteSpace(space, row.Address.Address_, bytes)) throw RpcError.Unavailable("This memory cannot be written.");
        }

        private void WatchResult(bool write)
        {
            if (SelectedResult is not { } row) return;
            int length = IsPattern(findType) ? row.Previous!.Bytes.Length : WidthOf(findType);
            if (Attempt(() => Cdp.SetPoint(NewPoint(write ? V1.BreakpointKind.Write : V1.BreakpointKind.Read, "", row.Address!.Space, row.Address.Address_, (ulong)length)))) status = "Added under Breakpoints.";
            Refresh(true);
        }

        private void ResultMenu(int x, int y)
        {
            int at = RowAt(y);
            if (at >= findRows.Count) return;
            findSelected = (ulong)(at + textOffset);
            var row = findRows[at];
            OpenMenu(
            [
                ("Show in memory", ShowResult, false), ("Change the value", EditResult, false),
                ("Pause when it is written", () => WatchResult(true), false), ("Pause when it is read", () => WatchResult(false), false),
                ("Copy address", () => CopyText($"{Shown(row.Address!):X8}"), false), ("Copy value", () => CopyText(ShowValue(findType, row.Value)), false)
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
