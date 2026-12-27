using System;
using System.Collections.Generic;
using System.Linq;
using PX86.Grpc;
using V1 = ConsoleDebug.V1;

namespace PX86
{
    // Breakpoints on execution, reads and writes: the margin beside code and memory, their page, and
    // the popup that sets and edits them.
    internal sealed partial class DebuggerWindow
    {
        // What stops at one address: an execution breakpoint, a watch on its bytes, or both.
        private sealed record Entry(Cdp.PointView? Code, Cdp.PointView? Watch)
        {
            public Cdp.PointView Main => (Code ?? Watch)!;
            public V1.Breakpoint Point => Main.Point;
            public bool Has(ulong id) => Code?.Point.Id == id || Watch?.Point.Id == id;
            public bool Reads => Watch?.Point.Kind is V1.BreakpointKind.Read or V1.BreakpointKind.Access;
            public bool Writes => Watch?.Point.Kind is V1.BreakpointKind.Write or V1.BreakpointKind.Access;
        }

        private List<Cdp.PointView> points = new();
        private readonly List<Entry> entries = new();
        private ulong pointSelected;

        private void UpdatePoints()
        {
            try { points = Cdp.Points(); }
            catch (RpcError) { points = new(); }
            entries.Clear();
            foreach (var view in points) if (view.Cpu >= 0) entries.Add(new(view, null));
            foreach (var view in points)
            {
                if (view.Cpu >= 0) continue;
                int at = entries.FindIndex(e => e.Watch == null && view.Physical != 0 && e.Main.Physical == view.Physical && SameOptions(e.Point, view.Point));
                if (at < 0) entries.Add(new(null, view));
                else entries[at] = entries[at] with { Watch = view };
            }

            static bool SameOptions(V1.Breakpoint a, V1.Breakpoint b) => a.Enabled == b.Enabled && a.Condition == b.Condition &&
                a.HitTarget == b.HitTarget && a.Action == b.Action && a.Label == b.Label && a.Temporary == b.Temporary;
        }

        // 0 none, 1 pauses, 2 only counts or logs, 3 a watch, 4 off.
        private static int MarkerOf(Cdp.PointView view) => !view.Point.Enabled ? 4 : view.Cpu < 0 ? 3 : view.Point.Action == V1.BreakpointAction.Log ? 2 : 1;

        private Cdp.PointView? PointAtCode(int cpu, ulong address)
        {
            if (cpu < 0 || points.Count == 0 || Target is not { } target || Cdp.CodeAddress(target, cpu, address) is not ulong code) return null;
            ulong physical = target.PhysicalKey(cpu, (uint)code);
            return points.Find(p => p.Cpu >= 0 && (p.Cpu == cpu && p.Key == code || physical != 0 && p.Physical == physical));
        }
        private int CodeMarker(int cpu, ulong address) => PointAtCode(cpu, address) is { } point ? MarkerOf(point) : EntryAtCode(cpu, address) is { } entry ? MarkerOf(entry.Main) : 0;

        private Entry? EntryOf(Cdp.PointView? view) => view == null ? null : entries.Find(e => e.Has(view.Point.Id));
        private Entry? EntryAtCode(int cpu, ulong address)
        {
            if (entries.Count == 0 || cpu < 0 || Target is not { } target) return null;
            if (EntryOf(PointAtCode(cpu, address)) is { } entry) return entry;
            ulong physical = target.PhysicalKey(cpu, (uint)address);
            return physical == 0 ? null : entries.Find(e => e.Main.Physical == physical);
        }
        // Beside an instruction only what starts there; a range of bytes shows on all of them.
        private Entry? EntryInMemory(uint offset, uint length, bool code)
        {
            if (code && EntryOf(PointInMemory(offset, 1, true)) is { } at) return at;
            return EntryOf(PointInMemory(offset, (int)length, false)) is { } watch && (!code || regionPlace is { } place &&
                watch.Main.Physical == ((ulong)(place.Space + 1) << 32 | place.Offset + offset)) ? watch : null;
        }

        private Cdp.PointView? PointInMemory(uint offset, int width, bool code)
        {
            if (points.Count == 0 || regionPlace is not { } place) return null;
            ulong first = (ulong)(place.Space + 1) << 32 | place.Offset + offset, last = first + (uint)width - 1;
            return points.Find(p => p.Physical != 0 && p.Cpu >= 0 == code && p.Physical <= last && p.Physical + (code ? 1 : Math.Max(1, p.Point.Length)) > first);
        }
        private int MemoryMarker(uint offset, int width) =>
            PointInMemory(offset, width, true) is { } code ? MarkerOf(code) : PointInMemory(offset, width, false) is { } watch ? MarkerOf(watch) : 0;

        private void PaintMarker(IntPtr dc, int x, int y, int kind)
        {
            if (kind == 0) return;
            IntPtr brush = kind switch { 1 => breakpointPause, 2 => breakpointTrace, 3 => changedBrush, _ => divider };
            IntPtr oldBrush = SelectObject(dc, brush);
            IntPtr oldPen = SelectObject(dc, GetStockObject(8)); // NULL_PEN: solid circle without an outline.
            Ellipse(dc, x - 1, y + 6, x + 9, y + 16);
            SelectObject(dc, oldPen);
            SelectObject(dc, oldBrush);
        }

        // F9, a click in the margin, or the menu.
        private void ToggleSelected()
        {
            if (group == 2) ToggleCode(codeHasSelection ? codeSelected : processorPC);
            else if (group == 0 && viewMode == 0 && cursorSet) ToggleMemory(cursorOffset);
            else if (group == 1) TogglePoint();
        }

        private void ToggleCode(ulong address)
        {
            int cpu = CpuOf(processor);
            Attempt(() =>
            {
                if (cpu < 0) throw RpcError.Unavailable("This processor has no breakpoints.");
                if (EntryOf(PointAtCode(cpu, address)) is { } there) RemoveEntry(there);
                else Cdp.SetPoint(NewPoint(V1.BreakpointKind.Execute, Target!.Processors[cpu].Id, "", address));
            });
            Refresh(true);
        }

        private void ToggleMemory(uint offset)
        {
            Attempt(() =>
            {
                if (EntryOf(PointInMemory(offset, 1, true)) is { } there) { RemoveEntry(there); return; }
                GrpcAdapter target = Target ?? throw RpcError.Unavailable();
                var place = regionPlace ?? throw RpcError.Unavailable("Set this one under Processors: no processor runs this memory by itself.");
                int own = RunsFrom(target, place.Space, CpuOf(regions[memoryRegion].Processor));
                if (own < 0) throw RpcError.Unavailable("No processor runs code from this memory.");
                Cdp.SetPoint(NewPoint(V1.BreakpointKind.Execute, target.Processors[own].Id, target.Spaces[place.Space].Id, place.Offset + offset));
            });
            Refresh(true);
        }

        // The processor that runs code from a memory: the one it belongs to, where it can.
        private static int RunsFrom(GrpcAdapter target, int space, int own)
        {
            if (own >= 0 && target.CanBreak(own) && target.ExecutesFrom(own, space)) return own;
            for (int i = 0; i < target.Processors.Length; i++) if (target.CanBreak(i) && target.ExecutesFrom(i, space)) return i;
            return -1;
        }

        private static V1.Breakpoint NewPoint(V1.BreakpointKind kind, string cpu, string space, ulong address, ulong length = 0) => new()
        {
            Kind = kind, Cpu = cpu, Address = new() { Space = space, Address_ = address }, Length = length, Enabled = true, Action = V1.BreakpointAction.Pause
        };

        // Where a breakpoint can be: at a processor's own addresses, or in a memory. Cpu: what executes there.
        private List<(string Name, int Cpu, int Space)> PointPlaces()
        {
            if (Target is not { } target) return new();
            try
            {
                return Cdp.InProcess(context =>
                {
                    List<(string, int, int)> list = new();
                    for (int i = 0; i < target.Processors.Length; i++)
                        if (target.CanBreak(i) || target.SupportsWatches && target.BusSpace(i) >= 0) list.Add((target.Processors[i].Name + " address", i, -1));
                    for (int i = 0; i < target.Spaces.Length; i++)
                        if (!target.Spaces[i].Bus && RunsFrom(target, i, target.Spaces[i].Cpu) is int cpu && (cpu >= 0 || target.SupportsWatches))
                            list.Add((Cdp.SpaceName(context, i), cpu, i));
                    return list;
                }, game: false);
            }
            catch (RpcError) { return new(); }
        }

        // The popup. Space -1: the processor's own addresses.
        private int pointCpu, pointSpace = -1;
        private bool pointOn, pointReads, pointWrites, pointRuns, pointPauses;
        private ulong editedCode, editedWatch;
        private V1.Breakpoint? editedPoint;

        private bool CanRun => Target is { } target && pointCpu >= 0 && target.CanBreak(pointCpu);
        private int WatchSpace => Target is not { SupportsWatches: true } target ? -1 : pointSpace >= 0 ? pointSpace : pointCpu >= 0 ? target.BusSpace(pointCpu) : -1;

        private void OpenNewPoint(int cpu, int space, ulong? address, ulong length, bool runs)
        {
            (pointCpu, pointSpace) = (cpu, space);
            (pointOn, pointReads, pointPauses, pointRuns, pointWrites) = (true, false, true, runs && CanRun, !runs || !CanRun);
            (editedCode, editedWatch, editedPoint) = (0, 0, null);
            boxes[(int)Box.PointAddress] = address is ulong at ? ShownIn(space, at).ToString("X8") : "";
            boxes[(int)Box.PointLength] = length.ToString();
            boxes[(int)Box.PointCondition] = boxes[(int)Box.PointHits] = "";
            OpenPopup(Popup.Breakpoint, address == null ? Box.PointAddress : Box.None);
        }

        private ulong ShownIn(int space, ulong address) => space < 0 ? address : Shown(new V1.Address { Space = Target!.Spaces[space].Id, Address_ = address });

        private void NewPointAtCode(int cpu, ulong address) => OpenNewPoint(cpu, -1, Cdp.CodeAddress(Target!, cpu, address) ?? address, (ulong)CodeBytes(cpu), true);

        private void NewPointInMemory(uint offset, uint length, bool code) => Attempt(() =>
        {
            GrpcAdapter target = Target ?? throw RpcError.Unavailable();
            var place = regionPlace ?? throw RpcError.Unavailable("Breakpoints cannot be set in this memory.");
            int cpu = RunsFrom(target, place.Space, CpuOf(regions[memoryRegion].Processor));
            OpenNewPoint(cpu, place.Space, place.Offset + offset, code ? (ulong)CodeBytes(cpu) : length, code);
        });

        private static int CodeBytes(int cpu) => cpu >= 0 && Target is { } target && Grpc.CodeFlow.FixedWidth(target.Isa(cpu)) ? Math.Max(1, target.Processors[cpu].InstructionBytes) : 1;

        private void NewPointOnPage()
        {
            var places = PointPlaces();
            if (places.Count == 0) { status = "This console has no breakpoints."; Refresh(true); return; }
            var place = places.Find(p => p.Cpu == pointCpu && p.Space == pointSpace);
            if (place.Name == null) place = places[0];
            OpenNewPoint(place.Cpu, place.Space, null, 4, true);
        }

        private void EditEntry(Entry entry)
        {
            if (Target is not { } target) return;
            var point = editedPoint = entry.Point;
            (editedCode, editedWatch) = (entry.Code?.Point.Id ?? 0, entry.Watch?.Point.Id ?? 0);
            int space = Array.FindIndex(target.Spaces, s => s.Id == point.Address!.Space);
            pointSpace = space < 0 || target.Spaces[space].Bus ? -1 : space;
            pointCpu = entry.Code?.Cpu ?? (pointSpace >= 0 ? RunsFrom(target, space, target.Spaces[space].Cpu) : Math.Max(0, target.Spaces[space].Cpu));
            (pointOn, pointReads, pointWrites, pointRuns, pointPauses) = (point.Enabled, entry.Reads, entry.Writes, entry.Code != null, point.Action != V1.BreakpointAction.Log);
            boxes[(int)Box.PointAddress] = Shown(point.Address!).ToString("X8");
            boxes[(int)Box.PointLength] = (entry.Watch != null ? Math.Max(1, entry.Watch.Point.Length) : (ulong)CodeBytes(pointCpu)).ToString();
            boxes[(int)Box.PointCondition] = point.Condition;
            boxes[(int)Box.PointHits] = point.HitTarget == 0 ? "" : point.HitTarget.ToString();
            OpenPopup(Popup.Breakpoint);
        }

        private void LayoutPoint()
        {
            const int Width = 440, Left = 116;
            PlacePopup(Width, 412, Math.Clamp((paintedHeight - 412) / 3, 8, 90), editedPoint == null ? "Set Breakpoint" : "Edit Breakpoint");
            var places = PointPlaces();
            int at = places.FindIndex(p => p.Space == pointSpace && (pointSpace >= 0 || p.Cpu == pointCpu));
            RECT list = Rect(popupAt.left + Left, popupAt.top + 42, Width - Left - 14, 30);
            PopupLabel(42, "Memory");
            popupControls.Add(new(Look.List, list, at < 0 ? "" : places[at].Name, false, places.Count < 2 ? null : () => OpenMenu(places.ConvertAll(p =>
                (p.Name, (Action)(() => { (_, pointCpu, pointSpace) = p; Refresh(true); }), places.IndexOf(p) == at)), list.left, list.bottom + 1)));
            bool runs = CanRun, watches = WatchSpace >= 0, data = watches && (pointReads || pointWrites);
            PopupLabel(78, "Address");
            PopupField(Box.PointAddress, Left, 78, 11 * monoWidth);
            PopupLabel(78, "Size in bytes", Left + 11 * monoWidth + 20, !data);
            PopupField(Box.PointLength, Width - 14 - 8 * monoWidth, 78, 8 * monoWidth, !data);
            PopupChoice(Look.Tick, 12, 122, "Enabled", pointOn, () => { pointOn = !pointOn; Refresh(true); });
            PopupChoice(Look.Tick, 12, 164, "Read", pointReads && watches, !watches ? null : () => { pointReads = !pointReads; Refresh(true); });
            PopupChoice(Look.Tick, 12, 192, "Write", pointWrites && watches, !watches ? null : () => { pointWrites = !pointWrites; Refresh(true); });
            PopupChoice(Look.Tick, 12, 220, "Execute", pointRuns && runs, !runs ? null : () => { pointRuns = !pointRuns; Refresh(true); });
            // Without the pause it still counts its hits.
            PopupChoice(Look.Tick, 12, 264, "Pause on hit", pointPauses, () => { pointPauses = !pointPauses; Refresh(true); });
            int number = Width - 14 - 8 * monoWidth;
            PopupLabel(264, "Hit number", number - TextWidth("Hit number", uiFont) - 16, !pointPauses);
            PopupField(Box.PointHits, number, 264, 8 * monoWidth, !pointPauses, "every");
            PopupLabel(300, "Only when");
            var registers = Target is { } console && pointCpu < console.Processors.Length ? console.Processors[Math.Max(0, pointCpu)].Registers : [];
            PopupField(Box.PointCondition, Left, 300, Width - Left - 14, false, registers.Length == 0 ? "" : $"example: {registers[Math.Min(2, registers.Length - 1)].Id} == 5");
            PopupButton(Width - 184, 348, 80, "Apply", ApplyPoint);
            PopupButton(Width - 94, 348, 80, "Cancel", ClosePopup);
            popupLines.AddRange([116, 158, 256, 340]);
        }

        private void ApplyPoint()
        {
            bool applied = Attempt(() =>
            {
                GrpcAdapter target = Target ?? throw RpcError.Unavailable();
                int watchSpace = WatchSpace;
                bool runs = pointRuns && CanRun, reads = pointReads && watchSpace >= 0, writes = pointWrites && watchSpace >= 0;
                if (!runs && !reads && !writes) throw new FormatException("Tick Read, Write or Execute.");
                string space = pointSpace < 0 ? "" : target.Spaces[pointSpace].Id;
                ulong address = FromShown(space, ParseAddress(boxes[(int)Box.PointAddress]));
                if (pointSpace < 0) address = Cdp.CodeAddress(target, pointCpu, address) ?? throw new FormatException("This processor has no such address.");
                ulong length = reads || writes ? ParseCount(boxes[(int)Box.PointLength], "Size") : 0;
                ulong hits = !pointPauses || boxes[(int)Box.PointHits].Trim().Length == 0 ? 0 : ParseCount(boxes[(int)Box.PointHits], "Hit number");
                bool newWatch = editedWatch == 0;
                if (reads || writes)
                    editedWatch = Cdp.SetPoint(With(NewPoint(reads && writes ? V1.BreakpointKind.Access : writes ? V1.BreakpointKind.Write : V1.BreakpointKind.Read,
                        "", target.Spaces[watchSpace].Id, address, length)), editedWatch).Id;
                try
                {
                    if (runs) editedCode = Cdp.SetPoint(With(NewPoint(V1.BreakpointKind.Execute, target.Processors[pointCpu].Id, space, address)), editedCode).Id;
                }
                catch (RpcError)
                {
                    if (newWatch && editedWatch != 0) { Cdp.RemovePoint(editedWatch); editedWatch = 0; }
                    throw;
                }
                if (!runs && editedCode != 0) { Cdp.RemovePoint(editedCode); editedCode = 0; }
                if (!reads && !writes && editedWatch != 0) { Cdp.RemovePoint(editedWatch); editedWatch = 0; }
                pointSelected = editedCode != 0 ? editedCode : editedWatch;

                V1.Breakpoint With(V1.Breakpoint point)
                {
                    (point.Enabled, point.Condition, point.HitTarget) = (pointOn, boxes[(int)Box.PointCondition], hits);
                    if (!pointPauses) point.Action = V1.BreakpointAction.Log;
                    if (editedPoint is { } old) (point.Label, point.LogFormat, point.Temporary) = (old.Label, old.LogFormat, old.Temporary);
                    return point;
                }
            });
            if (applied) ClosePopup();
            else Refresh(true);
        }

        private void LayoutPoints()
        {
            var entry = SelectedEntry;
            AddButton("Add Breakpoint", loaded ? NewPointOnPage : null);
            flowX += 14;
            AddButton("Edit", entry == null ? null : () => EditEntry(entry));
            AddButton(entry?.Point.Enabled == false ? "Enable" : "Disable", entry == null ? null : TogglePoint);
            AddButton("Go To", entry == null ? null : ShowPoint);
            AddButton("Remove", entry == null ? null : RemovePoint);
            flowX += 14;
            bool any = entries.Exists(e => e.Point.Enabled);
            AddButton(any || entries.Count == 0 ? "Disable All" : "Enable All", entries.Count == 0 ? null : () => { Attempt(() => { foreach (var each in entries) EnableEntry(each, !any); }); Refresh(true); });
            AddButton("Remove All", entries.Count == 0 ? null : () => { Attempt(() => { foreach (var each in entries) RemoveEntry(each); }); Refresh(true); });
        }

        private static ulong ParseCount(string text, string what)
        {
            text = text.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return ParseAddress(text);
            return ulong.TryParse(text, out ulong value) && value != 0 ? value : throw new FormatException($"{what} is a number from 1.");
        }

        private Entry? SelectedEntry => entries.Find(e => e.Has(pointSelected));

        private static void EnableEntry(Entry entry, bool on)
        {
            if (entry.Code != null) Cdp.EnablePoint(entry.Code.Point.Id, on);
            if (entry.Watch != null) Cdp.EnablePoint(entry.Watch.Point.Id, on);
        }

        private static void RemoveEntry(Entry entry)
        {
            if (entry.Code != null) Cdp.RemovePoint(entry.Code.Point.Id);
            if (entry.Watch != null) Cdp.RemovePoint(entry.Watch.Point.Id);
        }

        private void TogglePoint()
        {
            if (SelectedEntry is { } entry) Attempt(() => EnableEntry(entry, !entry.Point.Enabled));
            Refresh(true);
        }

        private void RemovePoint()
        {
            if (SelectedEntry is not { } entry) return;
            int at = entries.IndexOf(entry);
            if (Attempt(() => RemoveEntry(entry)))
            {
                entries.RemoveAt(at);
                pointSelected = entries.Count == 0 ? 0 : entries[Math.Min(at, entries.Count - 1)].Point.Id;
            }
            Refresh(true);
        }

        private void ShowPoint()
        {
            if (SelectedEntry?.Main is not { } view) return;
            if (view.Cpu >= 0 && view.Key >> 32 == 0) { ShowCode(view.Cpu, view.Key); return; }
            Attempt(() =>
            {
                if (view.Physical == 0) throw new FormatException("Nothing is mapped at that address now.");
                ShowSpace(-1, (uint)view.Physical, view.Cpu >= 0, (int)(view.Physical >> 32) - 1);
            });
        }

        private void RefreshPoints()
        {
            // Only the columns that something has a value for.
            (string Heading, Func<Entry, string> Value, bool Always)[] columns =
            [
                ("ADDRESS", e => $"{Shown(e.Point.Address!):X8}", true),
                ("MEMORY", e => e.Main.Place.EndsWith(" address") ? e.Main.Place[..^8] : e.Main.Place, true),
                ("TYPE", e => string.Join(", ", new[] { e.Reads ? "Read" : "", e.Writes ? "Write" : "", e.Code != null ? "Execute" : "" }.Where(t => t.Length != 0)), true),
                ("SIZE", e => e.Watch == null ? "" : Math.Max(1, e.Watch.Point.Length).ToString(), false),
                ("HITS", e => ((e.Code?.Point.Hits ?? 0) + (e.Watch?.Point.Hits ?? 0)).ToString(), true),
                ("PAUSES", e => e.Point.Action == V1.BreakpointAction.Log ? "Never" : e.Point.HitTarget != 0 ? "On hit " + e.Point.HitTarget : "", false),
                ("ONLY WHEN", e => e.Point.Condition, false),
                ("NAME", e => e.Point.Label, false),
                ("INSTRUCTION", e => e.Code?.Code ?? "", false)
            ];
            string[] rows = new string[entries.Count];
            pointsHeading = "";
            foreach (var (heading, value, always) in columns)
            {
                string[] values = entries.ConvertAll(e => value(e)).ToArray();
                if (!always && Array.TrueForAll(values, v => v.Length == 0)) continue;
                int width = heading.Length;
                foreach (string v in values) width = Math.Max(width, v.Length);
                pointsHeading += heading.PadRight(width + 3);
                for (int i = 0; i < rows.Length; i++) rows[i] += values[i].PadRight(width + 3);
            }
            foreach (string row in rows) lines.Add(row.TrimEnd());
        }
        private string pointsHeading = "";
        private const int PointTextX = 43;

        // The menu lines of a breakpoint, or the one that sets it.
        private void AddPointItems(List<(string, Action, bool)> items, Entry? entry, Action set)
        {
            if (entry == null) items.Add(("Set Breakpoint", set, false));
            else
            {
                items.Add(("Remove Breakpoint", () => { Attempt(() => RemoveEntry(entry)); Refresh(true); }, false));
                items.Add(("Edit Breakpoint", () => EditEntry(entry), false));
                items.Add((entry.Point.Enabled ? "Disable Breakpoint" : "Enable Breakpoint", () => { Attempt(() => EnableEntry(entry, !entry.Point.Enabled)); Refresh(true); }, false));
            }
            items.Add(MenuDivider);
        }

        private void PointMenu(int x, int y)
        {
            int row = RowAt(y) + textOffset;
            if (row >= entries.Count) { OpenMenu([("Add Breakpoint", NewPointOnPage, false)], x, y); return; }
            var entry = entries[row];
            pointSelected = entry.Point.Id;
            Refresh(true);
            List<(string, Action, bool)> items = new();
            AddPointItems(items, entry, NewPointOnPage);
            items.Add(("Go To", ShowPoint, false));
            items.Add(("Copy Address", () => CopyText($"{Shown(entry.Point.Address!):X8}"), false));
            OpenMenu(items, x, y);
        }

        private void MovePoint(int rows)
        {
            if (entries.Count == 0) return;
            int at = entries.FindIndex(e => e.Has(pointSelected));
            at = Math.Clamp(at < 0 ? 0 : at + rows, 0, entries.Count - 1);
            pointSelected = entries[at].Point.Id;
            textOffset = Math.Clamp(textOffset, Math.Max(0, at - AvailableRows + 1), at);
            Refresh(true);
        }
    }
}
