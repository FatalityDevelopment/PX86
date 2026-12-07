using PX86;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    /// <summary>
    /// Two facilities over every write that lands in a memory block from outside the CPU cores
    /// (DMA copy primitives, SIF word writers, the IOP DMAC / CDVD / SIO2 byte-lane writers,
    /// SPR stores):
    ///
    ///  1. EE RAM write ring: every write into RAM.EE is recorded (caller file:line captured at
    ///     compile time, the DMA channel whose handler was running, EE/IOP PC, vblank, that
    ///     channel's registers, first 16 bytes after the write). Dumped by F10 and by the EE
    ///     exception path to dumps/ee_write_trace.txt.
    ///
    ///  2. DMA watch on any block: SetDMAWatch(RAM.EE, start, stop) / SetDMAWatch(RAM.IOP, addr) /
    ///     SetDMAWatch(RAM.EE_SCRATCHPAD, ...). Every write from those paths that overlaps
    ///     [start, stop) is printed to the console the moment it happens with the same record,
    ///     and kept in a 256-entry hit ring that goes into the same dump file. Offsets are
    ///     physical byte offsets inside the block. ClearDMAWatch() turns it off.
    ///
    ///  Enabled=false removes the per-write record cost of (1); the watch is independent.
    /// </summary>
    public static unsafe class DmaTrace
    {
        public static bool Enabled
        {
            get => enabled;
            set { enabled = value; RefreshNativeActive(); }
        }
        private static bool enabled;

        // Nonzero while records are kept or a watch is armed: emitted copies that bypass the
        // managed copiers (SprKickX86) leave those to them.
        internal static readonly int* NativeActive = (int*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(4);
        private static void RefreshNativeActive() => *NativeActive = enabled || watchPtr != 0 ? 1 : 0;

        public const int Capacity = 8192;
        public const int WatchCapacity = 256;

        // Source kinds.
        public const byte SrcEe = 0;      // EE RAM
        public const byte SrcSpr = 1;     // EE scratchpad
        public const byte SrcIop = 2;     // IOP RAM
        public const byte SrcHost = 3;    // managed array / device buffer (CDVD, IPU, VIF, GS readback, SPU2)
        public const byte SrcZero = 4;    // zero fill
        public const byte SrcWord = 5;    // single word/byte-lane write (value in Src)

        public const byte NoChannel = 255;
        public const byte IopChannelBase = 0x80;   // IOP DMAC channel n is tagged 0x80 | n

        // The DMAC dispatchers set this around a channel handler so every write the handler
        // performs (directly or through VIF/GIF/SIF/IPU) is attributed to that channel.
        public static byte CurrentChannel = NoChannel;

        // ---- watch ----
        private static uint[] watchBacking;
        private static nuint watchPtr;
        private static uint watchStart;
        private static uint watchEnd;
        public static long WatchHits;

        public static void SetDMAWatch(uint[] backing, uint address) => SetDMAWatch(backing, address, address + 16u);

        public static void SetDMAWatch(uint[] backing, uint start, uint stop)
        {
            watchBacking = backing;
            watchStart = start;
            watchEnd = stop > start ? stop : start + 16u;
            watchPtr = 0;
            if (backing != null)
            {
                fixed (uint* p = backing)
                    watchPtr = (nuint)p;   // RAM.EE / RAM.IOP / RAM.EE_SCRATCHPAD are pinned for process lifetime
            }
            WatchHits = 0;
            RefreshNativeActive();
            ConsoleOutput.PrintLine(ConsoleColor.Magenta, backing == null
                ? "[DMA-WATCH] cleared"
                : $"[DMA-WATCH] {BlockName(backing)}[0x{watchStart:X8}..0x{watchEnd - 1:X8}] armed");
        }

        public static void ClearDMAWatch() => SetDMAWatch(null, 0, 0);

        public static bool WatchArmed => watchBacking != null;

        // Pointer-form check used by the native copy primitives (destination base pointer).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WatchesPtr(nuint dstPtr) => watchPtr != 0 && dstPtr == watchPtr;

        // Array-form check for managed writers.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WatchesArray(uint[] backing) => watchBacking != null && ReferenceEquals(backing, watchBacking);

        private struct Entry
        {
            public uint Seq;
            public uint Dst;
            public uint Bytes;
            public uint Src;
            public uint EePc;
            public uint IopPc;
            public uint Chcr;
            public uint Madr;
            public uint Tadr;
            public uint Qwc;
            public ulong Vblank;
            public ulong Data0;
            public ulong Data1;
            public string File;
            public string Block;
            public int Line;
            public byte SrcKind;
            public byte Channel;
        }

        private static readonly Entry[] ring = new Entry[Capacity];
        private static int count;
        private static uint sequence;
        private static readonly Entry[] watchRing = new Entry[WatchCapacity];
        private static int watchCount;

        private static readonly string[] EeChannelNames =
            { "VIF0", "VIF1", "GIF", "fromIPU", "toIPU", "SIF0", "SIF1", "SIF2", "fromSPR", "toSPR" };
        private static readonly string[] IopChannelNames =
            { "MDECin", "MDECout", "SIF2", "CDVD", "SPU2c0", "PIO", "OTC", "SPU2c1", "DEV9", "SIF0", "SIF1", "SIO2in", "SIO2out" };
        private static readonly uint[] EeChannelBases =
            { 0x8000, 0x9000, 0xA000, 0xB000, 0xB400, 0xC000, 0xC400, 0xC800, 0xD000, 0xD400 };

        public static string BlockName(uint[] backing)
        {
            if (ReferenceEquals(backing, RAM.EE)) return "EE";
            if (ReferenceEquals(backing, RAM.IOP)) return "IOP";
            if (ReferenceEquals(backing, RAM.EE_SCRATCHPAD)) return "SPR";
            return backing?.GetType().Name ?? "?";
        }

        // ---------------------------------------------------------------- EE RAM ring
        public static void Record(uint dst, uint bytes, uint src, byte srcKind, string file, int line)
        {
            if (!Enabled || bytes == 0)
                return;

            ref Entry e = ref ring[count & (Capacity - 1)];
            count++;
            Fill(ref e, RAM.EE, "EE", dst & 0x01FFFFFFu, bytes, src, srcKind, file, line);
        }

        // ---------------------------------------------------------------- watch
        // Native copy primitives: dstPtr already matched WatchesPtr.
        public static void WatchWrite(uint dst, uint bytes, uint src, byte srcKind, string file, int line)
        {
            uint[] backing = watchBacking;
            if (backing == null || bytes == 0)
                return;
            uint mask = (uint)(backing.Length << 2) - 1u;
            dst &= mask;
            if (dst >= watchEnd || dst + bytes <= watchStart)
                return;

            WatchHits++;
            ref Entry e = ref watchRing[watchCount & (WatchCapacity - 1)];
            watchCount++;
            Fill(ref e, backing, BlockName(backing), dst, bytes, src, srcKind, file, line);
            ConsoleOutput.PrintLine(ConsoleColor.Magenta, "[DMA-WATCH] " + Format(ref e));
        }

        // Managed word / byte-lane writers: `backing` is the array being written.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void NoteWord(uint[] backing, uint byteOffset, uint bytes, uint value,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        {
            if (watchBacking != null && ReferenceEquals(backing, watchBacking))
                WatchWrite(byteOffset, bytes, value, SrcWord, file, line);
        }

        private static void Fill(ref Entry e, uint[] backing, string block, uint dst, uint bytes, uint src, byte srcKind, string file, int line)
        {
            e.Seq = ++sequence;
            e.Block = block;
            e.Dst = dst;
            e.Bytes = bytes;
            e.Src = src;
            e.SrcKind = srcKind;
            e.Channel = CurrentChannel;
            e.File = file;
            e.Line = line;

            HWController hw = HWController.instance;
            e.EePc = hw?.ee != null ? (uint)hw.ee.Position : 0u;
            e.IopPc = hw?.iop != null ? (uint)hw.iop.Position : 0u;
            e.Vblank = global::PX86.PS2Emulator.GS.PS2Vulkan.instance != null ? global::PX86.PS2Emulator.GS.PS2Vulkan.instance.VBlankStartCount : 0ul;

            if (e.Channel < EeChannelBases.Length)
            {
                uint b = EeChannelBases[e.Channel];
                e.Chcr = RAM.HW_REGS[(b + 0x00) >> 2];
                e.Madr = RAM.HW_REGS[(b + 0x10) >> 2];
                e.Qwc = RAM.HW_REGS[(b + 0x20) >> 2];
                e.Tadr = RAM.HW_REGS[(b + 0x30) >> 2];
            }
            else if (e.Channel != NoChannel)
            {
                // IOP DMAC: ch0-6 at 0x1F801080 + n*0x10, ch7-12 at 0x1F801500 + (n-7)*0x10.
                int n = e.Channel & 0x7F;
                uint b = n < 7 ? 0x080u + (uint)n * 0x10u : 0x500u + (uint)(n - 7) * 0x10u;
                e.Madr = RAM.IOP_HW_REGS[(b + 0x0) >> 2];
                e.Qwc = RAM.IOP_HW_REGS[(b + 0x4) >> 2];   // BCR
                e.Chcr = RAM.IOP_HW_REGS[(b + 0x8) >> 2];
                e.Tadr = RAM.IOP_HW_REGS[(b + 0xC) >> 2];
            }
            else
            {
                e.Chcr = e.Madr = e.Qwc = e.Tadr = 0;
            }

            uint w = dst >> 2;
            e.Data0 = w + 1 < (uint)backing.Length ? backing[w] | ((ulong)backing[w + 1] << 32) : 0ul;
            e.Data1 = w + 3 < (uint)backing.Length ? backing[w + 2] | ((ulong)backing[w + 3] << 32) : 0ul;
        }

        public static string ChannelName(byte channel)
        {
            if (channel == NoChannel) return "-";
            if (channel < EeChannelNames.Length) return $"EE{channel}:{EeChannelNames[channel]}";
            int n = channel & 0x7F;
            return n < IopChannelNames.Length ? $"IOP{n}:{IopChannelNames[n]}" : $"IOP{n}";
        }

        private static string SrcName(byte kind, uint src) => kind switch
        {
            SrcEe => $"EE[0x{src:X8}]",
            SrcSpr => $"SPR[0x{src:X4}]",
            SrcIop => $"IOP[0x{src:X6}]",
            SrcHost => $"host[+0x{src:X}]",
            SrcZero => "zero",
            SrcWord => $"value=0x{src:X8}",
            _ => $"?[0x{src:X8}]"
        };

        private static string Format(ref Entry e)
        {
            string chan = ChannelName(e.Channel);
            string regs = e.Channel == NoChannel
                ? ""
                : e.Channel < EeChannelBases.Length
                    ? $" chcr={e.Chcr:X8} madr={e.Madr:X8} qwc={e.Qwc:X4} tadr={e.Tadr:X8}"
                    : $" chcr={e.Chcr:X8} madr={e.Madr:X6} bcr={e.Qwc:X8} tadr={e.Tadr:X6}";
            return $"#{e.Seq:D7} vbl={e.Vblank} eePC={e.EePc:X8} iopPC={e.IopPc:X8} {chan,-12} " +
                   $"{Path.GetFileName(e.File ?? string.Empty)}:{e.Line} " +
                   $"dst={e.Block}[0x{e.Dst:X8}..0x{e.Dst + e.Bytes - 1:X8}] bytes=0x{e.Bytes:X} src={SrcName(e.SrcKind, e.Src)}{regs} " +
                   $"data={(uint)e.Data0:X8} {(uint)(e.Data0 >> 32):X8} {(uint)e.Data1:X8} {(uint)(e.Data1 >> 32):X8}";
        }

        public static void Dump(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? "dumps");
            File.WriteAllText(path, BuildText());
        }

        public static string BuildText()
        {
            StringBuilder sb = new StringBuilder(count * 200);
            if (watchBacking != null)
            {
                sb.Append($"==== DMA watch {BlockName(watchBacking)}[0x{watchStart:X8}..0x{watchEnd - 1:X8}] hits={WatchHits} (last {Math.Min(watchCount, WatchCapacity)}) ====\r\n");
                int wn = Math.Min(watchCount, WatchCapacity);
                int wfirst = watchCount - wn;
                for (int i = 0; i < wn; i++)
                {
                    sb.Append(Format(ref watchRing[(wfirst + i) & (WatchCapacity - 1)]));
                    sb.Append("\r\n");
                }
                sb.Append("\r\n");
            }
            sb.Append($"==== EE RAM write trace {DateTime.Now:HH:mm:ss.fff} records={Math.Min(count, Capacity)} total={sequence} ====\r\n");
            int n = Math.Min(count, Capacity);
            int first = count - n;
            for (int i = 0; i < n; i++)
            {
                sb.Append(Format(ref ring[(first + i) & (Capacity - 1)]));
                sb.Append("\r\n");
            }
            return sb.ToString();
        }
    }
}
