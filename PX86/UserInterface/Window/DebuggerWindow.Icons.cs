using System;
using System.Runtime.InteropServices;

namespace PX86
{
    // The toolbar's icons, drawn on a grid of 24 by 24.
    internal sealed partial class DebuggerWindow
    {
        private enum Icon { None, Play, Pause, Restart, Stop, Step, StepOver, StepOut, NextFrame, SaveStates, DumpMemory, DumpSelection, CaptureFrame, RecordFrame, Settings }

        private const uint InkGo = 0xFF5CC46A, InkHalt = 0xFFE0605C, InkMove = 0xFF6BAFD6, InkPlain = 0xFFDDDAD6, InkOff = 0xFF5E5A56;

        private IntPtr gdiplus, drawing;
        private float iconX, iconY, iconScale;
        private bool iconOff;

        private void PaintIcon(IntPtr dc, Icon icon, int x, int y, int size, bool off)
        {
            if (gdiplus == IntPtr.Zero)
            {
                GdiplusStartupInput input = new() { Version = 1 };
                if (GdiplusStartup(out gdiplus, ref input, IntPtr.Zero) != 0) return;
            }
            if (GdipCreateFromHDC(dc, out drawing) != 0) return;
            GdipSetSmoothingMode(drawing, 4);
            (iconX, iconY, iconScale, iconOff) = (x, y, size / 24f, off);
            switch (icon)
            {
                case Icon.Play: Shape(InkGo, 7, 4, 20, 12, 7, 20); break;
                case Icon.Pause: Box4(InkMove, 6, 5, 4, 14); Box4(InkMove, 14, 5, 4, 14); break;
                case Icon.Stop: Box4(InkHalt, 5.5f, 5.5f, 13, 13); break;
                case Icon.Restart:
                    Arc(InkMove, 2.4f, 12, 12.5f, 7.5f, -35, 295);
                    Shape(InkMove, 12.6f, 0.8f, 12.6f, 9.2f, 18.6f, 5);
                    break;
                // One line on, past a call, back to the caller.
                case Icon.Step:
                    Line(InkPlain, 2.2f, 5, 4, 19, 4);
                    Line(InkPlain, 2.2f, 5, 20.5f, 19, 20.5f);
                    Line(InkMove, 2.4f, 12, 7, 12, 13);
                    Shape(InkMove, 7.6f, 12, 16.4f, 12, 12, 17.4f);
                    break;
                case Icon.StepOver:
                    Frame(InkPlain, 1.8f, 8, 14.5f, 8, 6);
                    Arc(InkMove, 2.4f, 12, 14, 8.6f, 188, 144);
                    Shape(InkMove, 15.2f, 9.6f, 23.2f, 7.6f, 21.6f, 15.2f);
                    break;
                case Icon.StepOut:
                    Line(InkPlain, 1.8f, 9, 9, 4, 9, 4, 20.5f, 20, 20.5f, 20, 9, 15, 9);
                    Line(InkMove, 2.4f, 12, 16.5f, 12, 7);
                    Shape(InkMove, 7.4f, 8, 16.6f, 8, 12, 2);
                    break;
                case Icon.NextFrame:
                    Frame(InkPlain, 1.8f, 2.5f, 4.5f, 19, 15);
                    Shape(InkMove, 7.5f, 8, 14, 12, 7.5f, 16);
                    Box4(InkMove, 14.6f, 8, 2.2f, 8);
                    break;
                case Icon.SaveStates:
                    Line(InkPlain, 1.8f, 4, 4, 17, 4, 20.5f, 7.5f, 20.5f, 20.5f, 4, 20.5f, 4, 4);
                    Line(InkPlain, 1.8f, 8, 4, 8, 9.5f, 15.5f, 9.5f, 15.5f, 4);
                    Box4(InkMove, 7.5f, 13, 9.5f, 7.5f);
                    break;
                case Icon.DumpMemory:
                    Frame(InkPlain, 1.8f, 5.5f, 5.5f, 13, 13);
                    for (int i = 0; i < 3; i++)
                    {
                        float at = 8 + i * 4;
                        Line(InkPlain, 1.6f, at, 2.2f, at, 5); Line(InkPlain, 1.6f, at, 19, at, 21.8f);
                        Line(InkPlain, 1.6f, 2.2f, at, 5, at); Line(InkPlain, 1.6f, 19, at, 21.8f, at);
                    }
                    Arrow(12, 8);
                    break;
                case Icon.DumpSelection:
                    for (int i = 0; i < 4; i++)
                    {
                        float at = 3 + i * 5.1f, end = at + 2.8f;
                        Line(InkPlain, 1.8f, at, 3, end, 3); Line(InkPlain, 1.8f, at, 21, end, 21);
                        Line(InkPlain, 1.8f, 3, at, 3, end); Line(InkPlain, 1.8f, 21, at, 21, end);
                    }
                    Arrow(12, 6.6f, 1.35f);
                    break;
                case Icon.CaptureFrame:
                    Line(InkPlain, 1.8f, 2.5f, 7.5f, 7, 7.5f, 9, 4.5f, 15, 4.5f, 17, 7.5f, 21.5f, 7.5f, 21.5f, 19.5f, 2.5f, 19.5f, 2.5f, 7.5f);
                    Arc(InkMove, 2.2f, 12, 13, 3.8f, 0, 360);
                    break;
                case Icon.RecordFrame:
                    Frame(InkPlain, 1.8f, 2.5f, 4.5f, 19, 15);
                    Disc(InkHalt, 12, 12, 4.2f);
                    break;
                case Icon.Settings:
                    for (int i = 0; i < 8; i++)
                    {
                        float turn = i * MathF.PI / 4, c = MathF.Cos(turn), s = MathF.Sin(turn);
                        Line(InkPlain, 3.6f, 12 + c * 6.5f, 12 + s * 6.5f, 12 + c * 9.6f, 12 + s * 9.6f);
                    }
                    Arc(InkPlain, 3.4f, 12, 12, 5.4f, 0, 360);
                    break;
            }
            GdipDeleteGraphics(drawing);
        }

        // What lies behind a popup.
        private void Shade(IntPtr dc)
        {
            if (gdiplus == IntPtr.Zero || GdipCreateFromHDC(dc, out drawing) != 0) return;
            (iconX, iconY, iconScale, iconOff) = (0, 0, 1, false);
            Box4(0x90101010, 0, 0, paintedWidth, paintedHeight);
            GdipDeleteGraphics(drawing);
        }

        private void Arrow(float x, float y, float size = 1)
        {
            Line(InkMove, 2.2f * size, x, y, x, y + 4.4f * size);
            Shape(InkMove, x - 3.4f * size, y + 4 * size, x + 3.4f * size, y + 4 * size, x, y + 8 * size);
        }

        // A tick box or an option's ring, 16 by 16.
        private void PaintChoice(IntPtr dc, int x, int y, bool round, bool on, bool off)
        {
            if (gdiplus == IntPtr.Zero) PaintIcon(dc, Icon.None, x, y, 16, off);
            if (gdiplus == IntPtr.Zero || GdipCreateFromHDC(dc, out drawing) != 0) return;
            GdipSetSmoothingMode(drawing, 4);
            (iconX, iconY, iconScale, iconOff) = (x, y, 1, off);
            uint ring = on ? InkMove : 0xFF8C8781;
            if (round)
            {
                Arc(ring, 1.5f, 8, 8, 6.5f, 0, 360);
                if (on) Disc(InkMove, 8, 8, 3.6f);
            }
            else
            {
                if (on) Box4(InkMove, 1.5f, 1.5f, 13, 13);
                else Frame(ring, 1.5f, 1.8f, 1.8f, 12.4f, 12.4f);
                if (on) { iconOff = false; Line(0xFF18191A, 2.2f, 4.2f, 8.2f, 7, 11, 12, 4.8f); }
            }
            GdipDeleteGraphics(drawing);
        }

        private uint Ink(uint ink) => iconOff ? InkOff : ink;

        private void Line(uint ink, float width, params ReadOnlySpan<float> at)
        {
            if (GdipCreatePen1(Ink(ink), width * iconScale, 2, out IntPtr pen) != 0) return;
            GdipSetPenLineJoin(pen, 2);
            Span<PointF> points = stackalloc PointF[at.Length / 2];
            GdipDrawLines(drawing, pen, ref Place(at, points)[0], points.Length);
            GdipDeletePen(pen);
        }

        private void Frame(uint ink, float width, float x, float y, float w, float h) => Line(ink, width, x, y, x + w, y, x + w, y + h, x, y + h, x, y - width / 2);

        private void Shape(uint ink, params ReadOnlySpan<float> at)
        {
            if (GdipCreateSolidFill(Ink(ink), out IntPtr brush) != 0) return;
            Span<PointF> points = stackalloc PointF[at.Length / 2];
            GdipFillPolygon(drawing, brush, ref Place(at, points)[0], points.Length, 0);
            GdipDeleteBrush(brush);
        }

        private Span<PointF> Place(ReadOnlySpan<float> at, Span<PointF> points)
        {
            for (int i = 0; i < points.Length; i++) points[i] = new() { X = iconX + at[i * 2] * iconScale, Y = iconY + at[i * 2 + 1] * iconScale };
            return points;
        }

        private void Box4(uint ink, float x, float y, float w, float h) => Shape(ink, x, y, x + w, y, x + w, y + h, x, y + h);

        private void Disc(uint ink, float x, float y, float radius)
        {
            if (GdipCreateSolidFill(Ink(ink), out IntPtr brush) != 0) return;
            float r = radius * iconScale;
            GdipFillEllipse(drawing, brush, iconX + x * iconScale - r, iconY + y * iconScale - r, r * 2, r * 2);
            GdipDeleteBrush(brush);
        }

        private void Arc(uint ink, float width, float x, float y, float radius, float start, float sweep)
        {
            if (GdipCreatePen1(Ink(ink), width * iconScale, 2, out IntPtr pen) != 0) return;
            float r = radius * iconScale;
            GdipDrawArc(drawing, pen, iconX + x * iconScale - r, iconY + y * iconScale - r, r * 2, r * 2, start, sweep);
            GdipDeletePen(pen);
        }

        private void ReleaseIcons()
        {
            if (gdiplus != IntPtr.Zero) GdiplusShutdown(gdiplus);
            gdiplus = IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)] private struct PointF { public float X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct GdiplusStartupInput { public uint Version; public IntPtr DebugCallback; public int SuppressThread, SuppressCodecs; }
        [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);
        [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(IntPtr token);
        [DllImport("gdiplus.dll")] private static extern int GdipCreateFromHDC(IntPtr dc, out IntPtr graphics);
        [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(IntPtr graphics);
        [DllImport("gdiplus.dll")] private static extern int GdipSetSmoothingMode(IntPtr graphics, int mode);
        [DllImport("gdiplus.dll")] private static extern int GdipCreatePen1(uint color, float width, int unit, out IntPtr pen);
        [DllImport("gdiplus.dll")] private static extern int GdipSetPenLineJoin(IntPtr pen, int join);
        [DllImport("gdiplus.dll")] private static extern int GdipDeletePen(IntPtr pen);
        [DllImport("gdiplus.dll")] private static extern int GdipCreateSolidFill(uint color, out IntPtr brush);
        [DllImport("gdiplus.dll")] private static extern int GdipDeleteBrush(IntPtr brush);
        [DllImport("gdiplus.dll")] private static extern int GdipDrawLines(IntPtr graphics, IntPtr pen, ref PointF points, int count);
        [DllImport("gdiplus.dll")] private static extern int GdipFillPolygon(IntPtr graphics, IntPtr brush, ref PointF points, int count, int mode);
        [DllImport("gdiplus.dll")] private static extern int GdipFillEllipse(IntPtr graphics, IntPtr brush, float x, float y, float width, float height);
        [DllImport("gdiplus.dll")] private static extern int GdipDrawArc(IntPtr graphics, IntPtr pen, float x, float y, float width, float height, float start, float sweep);
    }
}
