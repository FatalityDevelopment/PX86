using Assembly = PX86.x86ia32;

namespace PX86.XBOXEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        // Access from the stopped CPU / owning console thread only.
        public uint PC
        {
            get => runState->PC;
            set
            {
                runState->PC = value;
                runState->MappingValid = 0;
            }
        }
        public uint GlobalIndex => runState->GlobalIndex;
        public uint GlobalBaseAddress => runState->GlobalBaseAddress;
        public byte* EXECRAM => (byte*)runState->EXECRAM;
        public uint EIP { get => unchecked(PC - CSBase); set => PC = unchecked(CSBase + value); }
        public uint EFLAGS
        {
            get => ((runState->PackedFlags >> 8) & 0xD5u) | ((runState->PackedFlags & 1u) << 11) | runState->SystemFlags | 2u;
            set { runState->PackedFlags = (((value & 0xD5u) | 2u) << 8) | ((value >> 11) & 1u); runState->SystemFlags = value & ~ArithmeticFlags & 0x003F7FD5u; }
        }
        public uint* GPr;
        // Eight cached guest descriptors in the pinned native register backing:
        // selector, base, limit, attributes (bit 0 = D/B, bit 1 = unusable).
        internal bool IsHalted => runState->Halted != 0;
        internal string ReadDebugRegisters() =>
            $"EAX={GPr[0]:X8} ECX={GPr[1]:X8} EDX={GPr[2]:X8} EBX={GPr[3]:X8} " +
            $"ESP={GPr[4]:X8} EBP={GPr[5]:X8} ESI={GPr[6]:X8} EDI={GPr[7]:X8} EFLAGS={EFLAGS:X8}\n" +
            $"CR0={CR0:X8} CR2={runState->CR2:X8} CR3={CR3:X8} CR4={CR4:X8} DS={runState->Segment[12]:X4}:{runState->Segment[13]:X8} " +
            $"IDTR={runState->IDTRBase:X8}/{runState->IDTRLimit:X8} " +
            $"GDTR={runState->GDTRBase:X8}/{runState->GDTRLimit:X8} CS={runState->Segment[4]:X4}:{CSBase:X8} " +
            $"SS={runState->Segment[8]:X4}:{runState->Segment[9]:X8} FS={runState->Segment[16]:X4}:{runState->Segment[17]:X8} " +
            $"IRQ shadow={runState->InterruptShadow} halted={runState->Halted} busPending={runState->BusPending} portPending={runState->PortPending}";
        internal string ReadFaultInstruction()
        {
            byte* bytes = stackalloc byte[15];
            uint* physical = stackalloc uint[15];
            int fault = runState->PageFaultCode;
            int count = memory.Fetch(PC, bytes, physical, false);
            runState->PageFaultCode = fault;
            return count == 0 ? "Instruction bytes unavailable" :
                $"Instruction physical={physical[0]:X8} bytes={Convert.ToHexString(new ReadOnlySpan<byte>(bytes, count))}";
        }
        internal uint CR3 => runState->CR3;
        internal bool Direction => (runState->SystemFlags & 0x400) != 0;
        internal bool Paging => (runState->CR0 & 0x80000000) != 0;
        internal uint CR0 => runState->CR0;
        internal uint CR4 => runState->CR4;
        internal bool ProtectedMode => (runState->CR0 & 1) != 0;
        internal bool FirmwareMode { get; private set; }
        internal bool Code32 => (runState->Segment[7] & 1) != 0;
        internal uint CSBase => runState->Segment[5];
        internal uint CSLimit => runState->Segment[6];
        internal bool Stack32 => (runState->Segment[11] & 1) != 0;
        internal bool StackFlat32 => Stack32 && runState->Segment[9] == 0 && runState->Segment[10] == uint.MaxValue;
        internal bool HasROM => memory.ram.ROMReady;
        internal uint SegmentBase(in Assembly.ICacheEntry op) => runState->Segment[SegmentIndex(op) * 4 + 1];
        internal uint SegmentLimit(in Assembly.ICacheEntry op) => runState->Segment[SegmentIndex(op) * 4 + 2];
        internal bool SegmentUsable(in Assembly.ICacheEntry op) => (runState->Segment[SegmentIndex(op) * 4 + 3] & 2) == 0;
        internal uint CSSel => runState->Segment[4];
        internal uint DataSelector(in Assembly.ICacheEntry op) => runState->Segment[SegmentIndex(op) * 4];
        internal static int SegmentIndex(in Assembly.ICacheEntry op)
        {
            if (op.Segment != 0) return op.Segment switch { 0x26 => 0, 0x2E => 1, 0x36 => 2, 0x3E => 3, 0x64 => 4, _ => 5 };
            if (op.HasModRM != 0)
            {
                if (op.AddressSize == 16 && (op.Rm is 2 or 3 || op.Rm == 6 && op.Mod != 0)) return 2;
                if (op.AddressSize == 32)
                {
                    int b = op.HasSIB != 0 ? op.SIBBase : op.Rm;
                    if (b == 4 || b == 5 && op.Mod != 0) return 2;
                }
            }
            return 3;
        }
        private void ResetSystem(bool firmware)
        {
            FirmwareMode = firmware;
            for (int i = 0; i < 6; i++)
            {
                runState->Segment[i * 4 + 2] = firmware ? 0xFFFFu : uint.MaxValue;
                runState->Segment[i * 4 + 3] = firmware ? 0u : 1u;
            }
            runState->CR0 = firmware ? 0x60000010u : 0x10u; runState->CR2 = runState->CR3 = runState->CR4 = 0;
            runState->GDTRLimit = runState->IDTRLimit = 0xFFFF;
            runState->DR[6] = 0xFFFF0FF0; runState->DR[7] = 0x400;
            // Native MSR backing: permission bits 0/1 = read/write, bit 2 = clear-only.
            // Reserved indexes stay inaccessible. No host MSR is ever accessed.
            runState->MSRAccess[0x00] = runState->MSRAccess[0x01] = 1; // P5 machine-check compatibility
            runState->MSRAccess[0x1B] = 3;
            runState->MSR[0x1B] = 0xFEE00100; // single BSP, APIC disabled in the retail model
            runState->MSRAccess[0x79] = 2; // BIOS_UPDT_TRIG; virtual CPU has fixed microcode
            runState->MSRAccess[0x8B] = 7; // BIOS_SIGN_ID; clear, but never invent a revision
            runState->MSRAccess[0xFE] = 1;
            runState->MSR[0xFE] = 0x508; // eight variable ranges, fixed ranges, WC
            for (int i = 0x174; i <= 0x176; i++) runState->MSRAccess[i] = 3; // SYSENTER backing
            runState->MSRAccess[0x179] = 1;
            runState->MSR[0x179] = 0x105; // five machine-check banks, global control
            runState->MSRAccess[0x17A] = runState->MSRAccess[0x17B] = 3;
            for (int i = 0x200; i <= 0x20F; i++) runState->MSRAccess[i] = 3;
            runState->MSRAccess[0x250] = runState->MSRAccess[0x258] = runState->MSRAccess[0x259] = 3;
            for (int i = 0x268; i <= 0x26F; i++) runState->MSRAccess[i] = 3;
            runState->MSRAccess[0x277] = runState->MSRAccess[0x2FF] = 3;
            runState->MSR[0x277] = 0x0007040600070406UL;
            for (int i = 0x400; i < 0x414; i += 4)
            {
                runState->MSRAccess[i] = 3; // CTL
                runState->MSRAccess[i + 1] = 7; // STATUS: write zero to clear
                runState->MSRAccess[i + 2] = runState->MSRAccess[i + 3] = 1; // ADDR/MISC, no error pending
            }
            if (firmware)
            {
                runState->Segment[4] = 0xF000; runState->Segment[5] = 0xFFFF0000;
                runState->IDTRLimit = 0x3FF; PC = 0xFFFFFFF0;
            }
        }
        public int ResetFirmware(byte[] bios, byte[] mcpx)
        {
            if (!Initialized || memory.ram.LoadROM(bios, mcpx) < 0)
            { LastError = "Xbox firmware requires a 256/512/1024 KiB BIOS and 512-byte MCPX ROM."; return HardwareUnavailable; }
            Reset(true); return 0;
        }
        internal uint NextPC(uint pc, int length) => unchecked(CSBase + (Code32 ? pc - CSBase + (uint)length : (pc - CSBase + (uint)length) & 0xFFFF));
        internal uint BranchPC(uint pc, in Assembly.ICacheEntry op)
        {
            int disp = op.ImmediateSize == 1 ? (sbyte)op.Immediate : op.ImmediateSize == 2 ? (short)op.Immediate : (int)op.Immediate;
            uint offset = unchecked(pc - CSBase + op.Length + (uint)disp);
            if (op.ImmediateSize == 2 || op.ImmediateSize == 1 && !Code32) offset &= 0xFFFF;
            return unchecked(CSBase + offset);
        }
        internal int SystemError(string message) { LastError = $"Xbox IA-32 EIP={EIP:X8} linear={PC:X8}: {message}"; return HardwareUnavailable; }
    }
}
