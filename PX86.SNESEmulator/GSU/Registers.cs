using System.Runtime.InteropServices;
using System;

namespace PX86.SNESEmulator.GSU
{
    public sealed unsafe partial class GSUProcessor
    {
        internal const ushort FlagZ = 0x0002;
        internal const ushort FlagC = 0x0004;
        internal const ushort FlagS = 0x0008;
        internal const ushort FlagV = 0x0010;
        internal const ushort FlagG = 0x0020;
        internal const ushort FlagR = 0x0040;
        internal const ushort FlagALT1 = 0x0100;
        internal const ushort FlagALT2 = 0x0200;
        internal const ushort FlagB = 0x1000;
        internal const ushort FlagIRQ = 0x8000;

        public const int OPCODE = 16;
        public const int TMP = 17;
        public const int DATA = 18;
        public const int PIXEL = 19;
        public const int PENDING = 20;

        private System.Runtime.InteropServices.GCHandle registerPin;
        public Register* GPr;
        private PX86.GSU.ICacheEntry* decodeCache;
        // The breakpoint cache (MemoryLayout.BREAKPOINT_GSU_*), read only while any is set.
        public BreakpointEntry* Breakpoints;
        internal int BreakpointCount;
        // The breakpoint the GSU paused at (null = none): arriving there again on resume runs its
        // opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        private RuntimeState* runState;
        private struct RuntimeState
        {
            public uint GlobalIndex;
        }
        internal readonly byte[] cache = new byte[512];
        internal readonly bool[] cacheValid = new bool[32];
        private byte[] pixel0 = new byte[8];
        private byte[] pixel1 = new byte[8];
        private int pixel0Offset = -1;
        private int pixel1Offset = -1;
        private byte pixel0Mask;
        private byte pixel1Mask;
        internal ushort status;
        internal ushort cacheBase;
        internal ushort lastRAMAddress;
        internal byte programBank;
        internal byte romBank;
        internal byte ramBank;
        internal byte screenBase;
        internal byte screenMode;
        internal byte color;
        internal byte plotOptions;
        internal byte config;
        internal byte clockSelect;
        internal byte backupRAM;
        internal byte pipeline;
        internal byte romBuffer;
        internal int romDelay;
        internal int ramDelay;
        internal ushort pendingRAMAddress;
        internal byte pendingRAMData;
        internal int src;
        internal int dst;
        internal long credit;
        internal long synchronizedCount;
        internal bool pcWritten;
        public bool Running => (status & FlagG) != 0;
        public bool IRQ => (status & FlagIRQ) != 0;
        public bool OwnsROM => Running && (screenMode & 0x10) != 0;
        public bool OwnsRAM => Running && (screenMode & 0x08) != 0;

        private void ResetPrefixes()
        {
            src = 0;
            dst = 0;
            status &= unchecked((ushort)~(FlagALT1 | FlagALT2 | FlagB));
        }

        private bool GetFlag(ushort flag) => (status & flag) != 0;

        private void SetFlag(ushort flag, bool value)
        {
            if (value)
                status |= flag;
            else
                status &= unchecked((ushort)~flag);
        }

        private void SetNZ(int value)
        {
            ushort result = (ushort)value;
            SetFlag(FlagZ, result == 0);
            SetFlag(FlagS, (result & 0x8000) != 0);
        }

        internal void WriteR(int index, int value)
        {
            GPr[index].u16 = (ushort)value;
            if (index == 14)
            {
                SetFlag(FlagR, true);
                romDelay = clockSelect != 0 ? 5 : 6;
            }
            if (index == 15)
                pcWritten = true;
        }

    }
}
