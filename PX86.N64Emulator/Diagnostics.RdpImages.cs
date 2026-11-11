using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Diagnostics;
using PX86.N64Emulator.HWController;

namespace PX86.N64Emulator
{
    // DIAG: RDP color-image / texture-load trace (PX86_N64_RDPLOG=1). Once a second, one whole VI frame of RDP
    // commands is summarized to dumps/n64_rdp_frames.txt (the last 6 frames): every
    // SetColorImage, what was drawn into it, and every texture load, with loads that read
    // from a color image rendered earlier in the same frame marked "<= RENDERED".
    // Delete this file and the two // DIAG RdpImageLog call sites to remove it.
    internal static class RdpImageLog
    {
        private static bool capturing;
        private static long nextCapture;
        private static readonly StringBuilder frame = new();
        private static int lines;
        private static readonly Queue<string> frames = new();

        private sealed class Image
        {
            public int Index;
            public uint Address, Width, Size, Format, MaxBottom, MaxRight;
            public uint End => Address + Width * BytesPerPixelTimes2(Size) / 2 * (MaxBottom + 1);
        }
        private static readonly List<Image> images = new();
        private static Image? current;
        private static readonly Dictionary<string, int> drawCounts = new();
        private static readonly List<string> drawOrder = new();

        private static uint BytesPerPixelTimes2(uint size) => size switch { 0 => 1u, 1 => 2u, 2 => 4u, _ => 8u };
        private static string SizeName(uint size) => size switch { 0 => "4b", 1 => "8b", 2 => "16b", _ => "32b" };
        private static string FormatName(uint format) => format switch
        { 0 => "RGBA", 1 => "YUV", 2 => "CI", 3 => "IA", 4 => "I", _ => "fmt" + format };

        // Called at each VI frame boundary (emulation thread).
        // Off unless PX86_N64_RDPLOG=1.
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("PX86_N64_RDPLOG") == "1";

        internal static void FrameBoundary()
        {
            if (!Enabled)
                return;
            if (capturing)
            {
                FlushSegment();
                frames.Enqueue(frame.ToString());
                if (frames.Count > 6)
                    frames.Dequeue();
                try
                {
                    string root = Path.Combine(AppContext.BaseDirectory, "dumps");
                    Directory.CreateDirectory(root);
                    File.WriteAllText(Path.Combine(root, "n64_rdp_frames.txt"), string.Join(Environment.NewLine, frames));
                }
                catch { }
                capturing = false;
            }
            long now = Stopwatch.GetTimestamp();
            if (now >= nextCapture)
            {
                nextCapture = now + Stopwatch.Frequency;
                capturing = true;
                frame.Clear();
                lines = 0;
                images.Clear();
                current = null;
                drawCounts.Clear();
                drawOrder.Clear();
                frame.AppendLine("======== frame " + DateTime.Now.ToString("HH:mm:ss.fff"));
            }
        }

        private static void Line(string text)
        {
            if (lines++ < 6000)
                frame.AppendLine(text);
        }

        private static void FlushSegment()
        {
            if (current == null)
                return;
            foreach (string key in drawOrder)
                Line($"      {drawCounts[key],5} x {key}");
            Line($"    img#{current.Index} drawn to rows 0..{current.MaxBottom}, cols 0..{current.MaxRight}");
            drawCounts.Clear();
            drawOrder.Clear();
        }

        // Called for every RDP command parsed (emulation thread), before it executes.
        internal static void Command(DPC dpc, uint opcode, uint word0, uint word1)
        {
            if (!capturing)
                return;
            switch (opcode)
            {
                case 0x3f:
                {
                    uint address = word1 & 0x00ffffff, width = (word0 & 0x3ff) + 1;
                    uint size = (word0 >> 19) & 3, format = (word0 >> 21) & 7;
                    if (current != null && current.Address == address && current.Width == width &&
                        current.Size == size && current.Format == format)
                        return;
                    FlushSegment();
                    current = new Image { Index = images.Count, Address = address, Width = width, Size = size, Format = format };
                    images.Add(current);
                    Line($"  SetColorImage img#{current.Index} addr={address:X6} width={width} {FormatName(format)}/{SizeName(size)}" +
                         (size != 2 && size != 3 ? "   <== NOT 16/32-BIT" : ""));
                    return;
                }
                case 0x3e:
                    Line($"    SetDepthImage addr={word1 & 0x00ffffff:X6}");
                    return;
                case 0x3d:
                    Line($"    SetTextureImage addr={word1 & 0x00ffffff:X6} width={(word0 & 0x3ff) + 1} " +
                         $"{FormatName((word0 >> 21) & 7)}/{SizeName((word0 >> 19) & 3)}{RenderedTag(word1 & 0x00ffffff)}");
                    return;
                case 0x30:
                case 0x33:
                case 0x34:
                {
                    ref DPC.TileDescriptor tile = ref dpc.Tiles[(int)((word1 >> 24) & 7)];
                    string name = opcode == 0x30 ? "LoadTLUT" : opcode == 0x33 ? "LoadBlock" : "LoadTile";
                    Line($"    {name} tile{(word1 >> 24) & 7} ({FormatName(tile.Format)}/{SizeName(tile.Size)} tmem={tile.Tmem} line={tile.Line}) " +
                         $"from {dpc.TextureAddress:X6} {FormatName(dpc.TextureFormat)}/{SizeName(dpc.TextureSize)} w={dpc.TextureWidth} " +
                         $"s={(word0 >> 12) & 0xfff:X3} t={word0 & 0xfff:X3} s2={(word1 >> 12) & 0xfff:X3} t2={word1 & 0xfff:X3}" +
                         RenderedTag(dpc.TextureAddress));
                    return;
                }
                case 0x36:
                case 0x24:
                case 0x25:
                case >= 0x08 and <= 0x0f:
                {
                    if (current == null || dpc.ImageWidth == 0)
                        return;
                    current.MaxBottom = Math.Max(current.MaxBottom, Math.Min(dpc.ScissorBottom, 1023));
                    current.MaxRight = Math.Max(current.MaxRight, Math.Min(dpc.ScissorRight, 1023));
                    uint cycle = (dpc.OtherModes >> 20) & 3;
                    string kind = opcode == 0x36 ? "Fill" : opcode is 0x24 or 0x25 ? (opcode == 0x24 ? "TexRect" : "TexRectFlip") :
                        "Tri" + ((opcode & 4) != 0 ? "S" : "") + ((opcode & 2) != 0 ? "T" : "") + ((opcode & 1) != 0 ? "Z" : "");
                    string key;
                    if (opcode == 0x36 || cycle == 3)
                        key = $"{kind} fill={dpc.FillColor:X8} cycle={cycle}";
                    else
                    {
                        ref DPC.TileDescriptor tile = ref dpc.Tiles[(int)((opcode is >= 0x08 and <= 0x0f ? word0 >> 16 : word1 >> 24) & 7)];
                        bool textured = opcode is 0x24 or 0x25 || (opcode & 2) != 0;
                        key = $"{kind} cycle={cycle} om={dpc.OtherModes:X8}:{dpc.OtherModesLow:X8} cc={dpc.CombineHigh:X8}:{dpc.CombineLow:X8}" +
                              $" prim={dpc.PrimitiveColor:X8} env={dpc.EnvironmentColor:X8} blend={dpc.BlendColor:X8} fog={dpc.FogColor:X8}" +
                              (textured ? $" tile=({FormatName(tile.Format)}/{SizeName(tile.Size)} tmem={tile.Tmem} line={tile.Line} pal={tile.Palette})" : "");
                    }
                    if (drawCounts.TryGetValue(key, out int count))
                        drawCounts[key] = count + 1;
                    else
                    {
                        drawCounts[key] = 1;
                        drawOrder.Add(key);
                    }
                    return;
                }
            }
        }

        private static string RenderedTag(uint address)
        {
            for (int i = images.Count - 1; i >= 0; i--)
            {
                Image image = images[i];
                if (address >= image.Address && address < image.End)
                    return $"   <= RENDERED img#{image.Index} (+{address - image.Address:X})";
            }
            return "";
        }
    }
}
