namespace PX86.SEGASaturnEmulator.SH2
{
    public unsafe partial class SH2
    {
        internal uint LastInterruptVector { get; private set; }
        internal uint LastInterruptPC { get; private set; }
        internal uint LastInterruptTarget { get; private set; }
        internal uint InterruptCount { get; private set; }
        internal uint SCUInterruptCount { get; private set; }

        private int EnterInstructionAddressError(uint target)
        {
            // CPU address error, vector 9. Save the address of the faulting fetch.
            AddressErrors++;
            uint sp = GPr[R15].u32;
            // Exception entry is not re-run: a memory watch it hits stops at the end of the slice.
            Debugger.MemoryWatches.Cpu = tlb.cpu;
            Debugger.MemoryWatches.Entry = true;
            int result = tlb.TLB_Write(sp - 4, 32, GPr[SR].u32);
            if (result >= 0) result = tlb.TLB_Write(sp - 8, 32, target);
            uint handler = 0;
            if (result >= 0) result = tlb.TLB_Read(GPr[VBR].u32 + 36, 32, out handler);
            Debugger.MemoryWatches.Entry = false;
            if (result < 0) return result;
            GPr[R15].u32 = sp - 8;
            Position = handler;
            if (runState->GlobalMaxIndex < 0)
            {
                FaultContext += $" CPU address-error vector 09 points to invalid handler {handler:X8}.";
                tlb.LastAccessAddress = handler;
                tlb.LastAccessWidth = 16;
                tlb.LastAccessWrite = false;
                return HardwareUnavailable;
            }
            return 0;
        }

        public int CheckInterrupts()
        {
            // An interrupt cannot interrupt an outstanding branch delay slot.
            if (runState->isBranching != 0)
                return 0;
            int level = (int)((GPr[SR].u32 >> 4) & 15);
            int currentMask = level;
            uint vector = 0;
            int internalLevel = level;
            bool nmi = tlb.onChip.NmiPending;
            bool standby = runState->Sleeping && tlb.onChip.StandbySelected;
            if (standby && !nmi) return 0;
            bool dmaAddressError = !nmi && tlb.onChip.DMAAddressErrorPending;
            if (nmi)
            {
                vector = 11;
                level = 15;
            }
            else if (dmaAddressError)
            {
                vector = 10;
            }
            else
            {
                tlb.onChip.GetInterrupt(ref level, ref vector);
                internalLevel = level;
                if (!slave)
                    tlb.hw.scu.GetInterrupt(ref level, ref vector);
                else
                {
                    int blankLevel = tlb.hw.vdp2.SlaveInterruptLevel;
                    if (blankLevel > level)
                    {
                        level = blankLevel;
                        vector = blankLevel == 6 ? 0x43u : 0x41u;
                    }
                }
                if (level == currentMask)
                    return 0;
            }

            uint sp = GPr[R15].u32;
            // Interrupt entry is not re-run: a memory watch it hits stops at the end of the slice.
            Debugger.MemoryWatches.Cpu = tlb.cpu;
            Debugger.MemoryWatches.Entry = true;
            int result = tlb.TLB_Read(GPr[VBR].u32 + vector * 4, 32, out uint target);
            if (result >= 0) result = tlb.TLB_Write(sp - 4, 32, GPr[SR].u32);
            if (result >= 0) result = tlb.TLB_Write(sp - 8, 32, Position);
            Debugger.MemoryWatches.Entry = false;
            if (result < 0) return result;
            GPr[R15].u32 = sp - 8;
            if (!dmaAddressError)
                GPr[SR].u32 = (GPr[SR].u32 & ~0xF0u) | ((uint)level << 4);
            LastInterruptPC = Position;
            LastInterruptVector = vector;
            LastInterruptTarget = target;
            InterruptCount++;
            if (!nmi && !dmaAddressError && level > internalLevel)
            {
                SCUInterruptCount++;
            }
            Position = target;
            runState->Sleeping = false;
            if (runState->GlobalMaxIndex < 0)
            {
                FaultContext = $"Invalid SH2 interrupt target: vector={vector:X2} table={GPr[VBR].u32 + vector * 4:X8} interrupted={LastInterruptPC:X8} target={target:X8} level={level} original SP={sp:X8}.";
                tlb.LastAccessAddress = target;
                tlb.LastAccessWidth = 16;
                tlb.LastAccessWrite = false;
                runState->Opcode = 0;
                return HardwareUnavailable;
            }
            if (nmi)
                tlb.onChip.AcknowledgeNmi(standby);
            else if (dmaAddressError)
                tlb.onChip.DMAAddressErrorPending = false;
            else if (!slave && level > internalLevel)
                tlb.hw.scu.Acknowledge(vector);
            return 0;
        }
    }
}
