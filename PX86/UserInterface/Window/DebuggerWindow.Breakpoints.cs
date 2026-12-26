using System;
using System.Collections.Generic;
using System.Linq;
using PX86.Grpc;
using V1 = ConsoleDebug.V1;

namespace PX86
{
    // Breakpoints and memory watches: the margin beside code and memory, the list with its counts,
    // and the form above it that adds and changes them.
    internal sealed partial class DebuggerWindow
    {
        private List<Cdp.PointView> points = new();
        private ulong pointSelected, pointEdited;
        private V1.BreakpointKind pointKind = V1.BreakpointKind.Execute;
        private bool pointCounts;
        private string pointCpu = "", pointSpace = "";

        private void UpdatePoints()
        {
            try { points = Cdp.Points(); }
            catch (RpcError) { points = new(); }
        }

        // 0 none, 1 pauses, 2 only counts or logs, 3 a watch, 4 off.
        private static int MarkerOf(Cdp.PointView view) => !view.Point.Enabled ? 4 : view.Cpu < 0 ? 3 : view.Point.Action == V1.BreakpointAction.Log ? 2 : 1;

        private Cdp.PointView? PointAtCode(int cpu, ulong address)
        {
            if (cpu < 0 || points.Count == 0 || Target is not { } target || Cdp.CodeAddress(target, cpu, address) is not ulong code) return null;
            ulong physical = target.PhysicalKey(cpu, (uint)code);
            return points.Find(p => p.Cpu >= 0 && (p.Cpu == cpu && p.Key == code || physical != 0 && p.Physical == physical));
        }
        private int CodeMarker(int cpu, ulong address) => PointAtCode(cpu, address) is { } point ? MarkerOf(point) : 0;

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
                if (PointAtCode(cpu, address) is { } there) Cdp.RemovePoint(there.Point.Id);
                else Cdp.SetPoint(NewPoint(V1.BreakpointKind.Execute, Target!.Processors[cpu].Id, "", address));
            });
            Refresh(true);
        }

        private void ToggleMemory(uint offset)
        {
            Attempt(() =>
            {
                if (PointInMemory(offset, 1, true) is { } there) { Cdp.RemovePoint(there.Point.Id); return; }
                GrpcAdapter target = Target ?? throw RpcError.Unavailable();
                var place = regionPlace ?? throw RpcError.Unavailable("Set this one under Processors: no processor runs this memory by itself.");
                int own = CpuOf(regions[memoryRegion].Processor);
                if (own < 0 || !target.CanBreak(own) || !target.ExecutesFrom(own, place.Space))
                    own = Enumerable.Range(0, target.Processors.Length).Where(i => target.CanBreak(i) && target.ExecutesFrom(i, place.Space)).DefaultIfEmpty(-1).First();
                if (own < 0) throw RpcError.Unavailable("No processor runs code from this memory.");
                Cdp.SetPoint(NewPoint(V1.BreakpointKind.Execute, target.Processors[own].Id, target.Spaces[place.Space].Id, place.Offset + offset));
            });
            Refresh(true);
        }

        private void WatchRange(uint offset, uint length, bool read, bool write)
        {
            Attempt(() =>
            {
                GrpcAdapter target = Target ?? throw RpcError.Unavailable();
                var place = regionPlace ?? throw RpcError.Unavailable("Accesses to this memory are not watched.");
                Cdp.SetPoint(NewPoint(read && write ? V1.BreakpointKind.Access : write ? V1.BreakpointKind.Write : V1.BreakpointKind.Read, "", target.Spaces[place.Space].Id, place.Offset + offset, length));
            });
            Refresh(true);
        }

        private static V1.Breakpoint NewPoint(V1.BreakpointKind kind, string cpu, string space, ulong address, ulong length = 0) => new()
        {
            Kind = kind, Cpu = cpu, Address = new() { Space = space, Address_ = address }, Length = length, Enabled = true, Action = V1.BreakpointAction.Pause
        };

        // Where a breakpoint can be: a processor's own addresses, or a memory it runs from. A watch: any memory.
        private List<(string Name, string Cpu, string Space)> PointPlaces()
        {
            if (Target is not { } target) return new();
            bool watch = pointKind != V1.BreakpointKind.Execute;
            try
            {
                return Cdp.InProcess(context =>
                {
                    List<(string, string, string)> places = new();
                    if (!watch)
                        for (int i = 0; i < target.Processors.Length; i++)
                            if (target.CanBreak(i)) places.Add((target.Processors[i].Name + " address", target.Processors[i].Id, ""));
                    for (int i = 0; i < target.Spaces.Length; i++)
                    {
                        if (watch) places.Add((Cdp.SpaceName(context, i), "", target.Spaces[i].Id));
                        else if (!target.Spaces[i].Bus)
                            for (int cpu = 0; cpu < target.Processors.Length; cpu++)
                                if (target.CanBreak(cpu) && target.ExecutesFrom(cpu, i)) { places.Add((Cdp.SpaceName(context, i), target.Processors[cpu].Id, target.Spaces[i].Id)); break; }
                    }
                    return places;
                }, game: false);
            }
            catch (RpcError) { return new(); }
        }

        private void LayoutPoints()
        {
            (string, V1.BreakpointKind)[] kinds = [("Execute", V1.BreakpointKind.Execute), ("Read", V1.BreakpointKind.Read), ("Write", V1.BreakpointKind.Write), ("Read or write", V1.BreakpointKind.Access)];
            bool watches = Target?.SupportsWatches == true;
            foreach (var (name, kind) in kinds)
                if (watches || kind == V1.BreakpointKind.Execute) AddButton(name, () => { pointKind = kind; Refresh(true); }, pointKind == kind);
            var places = PointPlaces();
            int at = places.FindIndex(p => p.Cpu == pointCpu && p.Space == pointSpace);
            if (at < 0 && places.Count != 0) { at = 0; (_, pointCpu, pointSpace) = places[0]; }
            AddList(at < 0 ? "Address" : places[at].Name, places.Count == 0 ? null : () =>
                places.ConvertAll(p => (p.Name, (Action)(() => { (_, pointCpu, pointSpace) = p; Refresh(true); }), p.Cpu == pointCpu && p.Space == pointSpace)));
            AddField("", Box.PointAddress, 11 * monoWidth);
            if (pointKind != V1.BreakpointKind.Execute) AddField("Bytes", Box.PointLength, 7 * monoWidth);
            NextLine();
            AddField("Only if", Box.PointCondition, 30 * monoWidth);
            AddField("Only on hit", Box.PointHits, 8 * monoWidth);
            AddButton("Pause", () => { pointCounts = false; Refresh(true); }, !pointCounts);
            AddButton("Only count", () => { pointCounts = true; Refresh(true); }, pointCounts);
            NextLine();
            AddButton(pointEdited != 0 ? "Save" : "Add", SavePoint);
            if (pointEdited != 0) AddButton("Cancel", () => { ClearForm(); Refresh(true); });
            flowX += 18;
            bool any = points.Exists(p => p.Point.Id == pointSelected);
            AddButton("Show", any ? ShowPoint : null);
            AddButton("Change", any ? EditPoint : null);
            AddButton("On / off", any ? TogglePoint : null);
            AddButton("Remove", any ? RemovePoint : null);
            AddButton("Remove all", points.Count == 0 ? null : () => { Attempt(() => { foreach (var view in points) Cdp.RemovePoint(view.Point.Id); }); ClearForm(); Refresh(true); });
        }

        private void ClearForm()
        {
            pointEdited = 0;
            if (edit == Edit.Box) edit = Edit.None;
            boxes[(int)Box.PointAddress] = boxes[(int)Box.PointCondition] = boxes[(int)Box.PointHits] = "";
        }

        private static ulong ParseCount(string text, string what)
        {
            text = text.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return ParseAddress(text);
            return ulong.TryParse(text, out ulong value) && value != 0 ? value : throw new FormatException($"{what} is a number from 1.");
        }

        private void SavePoint()
        {
            bool saved = Attempt(() =>
            {
                ulong address = FromShown(pointSpace, ParseAddress(boxes[(int)Box.PointAddress]));
                var point = NewPoint(pointKind, pointCpu, pointSpace, address, pointKind == V1.BreakpointKind.Execute ? 0 : ParseCount(boxes[(int)Box.PointLength], "Bytes"));
                point.Condition = boxes[(int)Box.PointCondition];
                if (boxes[(int)Box.PointHits].Trim().Length != 0) point.HitTarget = ParseCount(boxes[(int)Box.PointHits], "The hit");
                if (pointCounts) point.Action = V1.BreakpointAction.Log;
                if (points.Find(p => p.Point.Id == pointEdited)?.Point is { } old) (point.Enabled, point.Label, point.LogFormat, point.Temporary) = (old.Enabled, old.Label, old.LogFormat, old.Temporary);
                pointSelected = Cdp.SetPoint(point, pointEdited).Id;
            });
            if (saved) ClearForm();
            Refresh(true);
        }

        private Cdp.PointView? SelectedPoint => points.Find(p => p.Point.Id == pointSelected);

        private void EditPoint()
        {
            if (SelectedPoint is not { } view) return;
            var point = view.Point;
            pointEdited = point.Id;
            pointKind = point.Kind;
            pointCpu = point.Cpu;
            // A processor's own addresses are the choice with no memory named.
            pointSpace = view.Cpu >= 0 && view.Key >> 32 == 0 ? "" : point.Address!.Space;
            pointCounts = point.Action == V1.BreakpointAction.Log;
            boxes[(int)Box.PointAddress] = Shown(point.Address!).ToString("X8");
            boxes[(int)Box.PointLength] = Math.Max(1, point.Length).ToString();
            boxes[(int)Box.PointCondition] = point.Condition;
            boxes[(int)Box.PointHits] = point.HitTarget == 0 ? "" : point.HitTarget.ToString();
            Refresh(true);
            FocusBox(Box.PointAddress);
        }

        private void TogglePoint()
        {
            if (SelectedPoint is { } view) Attempt(() => Cdp.EnablePoint(view.Point.Id, !view.Point.Enabled));
            Refresh(true);
        }

        private void RemovePoint()
        {
            if (SelectedPoint is not { } view) return;
            int at = points.IndexOf(view);
            if (Attempt(() => Cdp.RemovePoint(view.Point.Id)))
            {
                points.RemoveAt(at);
                pointSelected = points.Count == 0 ? 0 : points[Math.Min(at, points.Count - 1)].Point.Id;
                if (pointEdited == view.Point.Id) ClearForm();
            }
            Refresh(true);
        }

        private void ShowPoint()
        {
            if (SelectedPoint is not { } view) return;
            if (view.Cpu >= 0 && view.Key >> 32 == 0) { ShowCode(view.Cpu, view.Key); return; }
            Attempt(() =>
            {
                if (view.Physical == 0) throw new FormatException("Nothing is mapped at that address now.");
                ShowSpace(-1, (uint)view.Physical, view.Cpu >= 0, (int)(view.Physical >> 32) - 1);
            });
        }

        private void RefreshPoints()
        {
            int place = 12;
            foreach (var view in points) place = Math.Max(place, view.Place.Length);
            pointsHeading = $"{"WHERE".PadRight(place)}  ADDRESS   PAUSES ON       HITS      DETAILS";
            foreach (var view in points)
            {
                var point = view.Point;
                string kind = point.Kind switch
                {
                    V1.BreakpointKind.Read => "read", V1.BreakpointKind.Write => "write", V1.BreakpointKind.Access => "read or write", _ => "execute"
                };
                List<string> details = new();
                if (view.Code.Length != 0) details.Add(view.Code);
                if (point.Kind != V1.BreakpointKind.Execute) details.Add(point.Length == 1 ? "1 byte" : point.Length + " bytes");
                if (point.Condition.Length != 0) details.Add("if " + point.Condition);
                if (point.HitTarget != 0) details.Add("on hit " + point.HitTarget);
                if (point.Action == V1.BreakpointAction.Log) details.Add("only counts");
                if (!point.Enabled) details.Add("off");
                if (point.Label.Length != 0) details.Add(point.Label);
                lines.Add($"{view.Place.PadRight(place)}  {Shown(point.Address!):X8}  {kind,-14}  {point.Hits,-8}  {string.Join(", ", details)}");
            }
        }
        private string pointsHeading = "";

        private void PointMenu(int x, int y)
        {
            int row = RowAt(y) + textOffset;
            if (row >= points.Count) return;
            pointSelected = points[row].Point.Id;
            Refresh(true);
            OpenMenu([("Show", ShowPoint, false), ("Change", EditPoint, false), (points[row].Point.Enabled ? "Turn off" : "Turn on", TogglePoint, false), ("Remove", RemovePoint, false)], x, y);
        }

        private void MovePoint(int rows)
        {
            if (points.Count == 0) return;
            int at = points.FindIndex(p => p.Point.Id == pointSelected);
            at = Math.Clamp(at < 0 ? 0 : at + rows, 0, points.Count - 1);
            pointSelected = points[at].Point.Id;
            textOffset = Math.Clamp(textOffset, Math.Max(0, at - AvailableRows + 1), at);
            Refresh(true);
        }
    }
}
