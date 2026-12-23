using System.Runtime.InteropServices;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.Memory
{
    public unsafe partial class TLB : IDisposable
    {
        // CACHED identifies memory with interpreter/JIT entries to invalidate.
        // These types do not describe a simulated processor data/instruction cache.
        public const int RAM_TYPE_UNCACHED = -1;
        public const int RAM_TYPE_CACHED = 0;
        public const int RAM_TYPE_HW = 1;

        private readonly Processor cpu;
        public DSP.DSP? dsp;

        public TLB(Processor processor)
        {
            cpu = processor;
            InitializeTable();
            InitializeDSPTable();
            physicalMapPin = GCHandle.Alloc(physicalTable, GCHandleType.Pinned);
            for (int page = 0; page < physicalTable.Length; page++)
            {
                MapEntry read = physicalTable[page], write = read;
                if (read.mem32 != null)
                {
                    uint slow = read.ramType == RAM_TYPE_HW ? FLAG_SLOW : 0;
                    read.flags = (read.flags & ~4u) | slow;
                    write.flags |= slow;
                }
                physicalReadTable[page] = read;
                physicalWriteTable[page] = write;
            }
            physicalReadPin = GCHandle.Alloc(physicalReadTable, GCHandleType.Pinned);
            physicalWritePin = GCHandle.Alloc(physicalWriteTable, GCHandleType.Pinned);
            physicalReadPointer = (MapEntry*)physicalReadPin.AddrOfPinnedObject();
            physicalWritePointer = (MapEntry*)physicalWritePin.AddrOfPinnedObject();
            instructionMapPin = GCHandle.Alloc(instructionTable, GCHandleType.Pinned);
            instructionMapPointer = (MapEntry*)instructionMapPin.AddrOfPinnedObject();
            readMapPin = GCHandle.Alloc(table, GCHandleType.Pinned);
            writeMapPin = GCHandle.Alloc(writeTable, GCHandleType.Pinned);
            physicalMapPointer = (MapEntry*)physicalMapPin.AddrOfPinnedObject();
            translatedReadPointer = (MapEntry*)readMapPin.AddrOfPinnedObject();
            translatedWritePointer = (MapEntry*)writeMapPin.AddrOfPinnedObject();
            dspInstructionMapPin = GCHandle.Alloc(dspInstructionTable, GCHandleType.Pinned);
            dspDataMapPin = GCHandle.Alloc(dspDataTable, GCHandleType.Pinned);
            dspInstructionMapPointer = (MapEntry*)dspInstructionMapPin.AddrOfPinnedObject();
            dspDataMapPointer = (MapEntry*)dspDataMapPin.AddrOfPinnedObject();
        }

        // watch: a data access's bytes for the debugger's memory watches (0: none; > 0 the
        // bytes from address, < 0 the -watch bytes ending at it, within its page). A watched
        // byte returns BreakPointOperation: the Gekko stops before the access.
        public int Translate(uint address, bool write, bool instruction, out MapEntry entry, out uint offset, int watch = 0)
        {
            offset = 0;
            uint msr = *cpu.MSR;
            uint page = address >> 12;
            uint fault = 0;
            bool translated = (msr & (instruction ? 0x20u : 0x10u)) != 0;
            bool user = (msr & 0x4000) != 0;
            uint physical = address;
            bool resolved = !translated;
            MapEntry[] selected = null!;
            uint version = 0;
            entry = default;

            // The physical bank was completely populated at Init(); never clear
            // or rebuild it on MSR changes, interrupts or exception return.
            if (!translated)
            {
                entry = physicalTable[page];
                if (entry.mem32 != null && (!write || (entry.flags & 4) == 0))
                {
                    offset = address - entry.vBase;
                    ResolveGpuPage(entry.pBase + offset);
                    return watch != 0 && entry.backingIndex == 0 && Debugger.MemoryWatches.Active
                        ? Debugger.MemoryWatches.Cpu(offset, watch, write) : 0;
                }
                fault = entry.mem32 == null ? FAULT_TRANSLATION : FAULT_PROTECTION;
            }
            else
            {
                selected = instruction ? instructionTable : write ? writeTable : table;
                version = instruction ? instructionVersion : dataVersion;
                entry = selected[page];
                // Both translation generation and privilege mode reside in
                // this cached entry; no independent version-array memory read.
                if ((entry.flags >> 4) == version && (entry.flags & 9u) == (user ? 9u : 1u))
                {
                    offset = address - entry.vBase;
                    ResolveGpuPage(entry.pBase + offset);
                    return watch != 0 && entry.backingIndex == 0 && Debugger.MemoryWatches.Active
                        ? Debugger.MemoryWatches.Cpu(offset, watch, write) : 0;
                }
            }

            // Translation-disabled accesses already carry a physical address.
            // Otherwise the first matching BAT decides access before page lookup.
            if (translated && !resolved)
            {
                int first = instruction ? 528 : 536;
                for (int slot = first; slot < first + 8; slot += 2)
                {
                    uint upper = cpu.SPr[slot];
                    uint lower = cpu.SPr[slot + 1];
                    if ((upper & (user ? 1u : 2u)) == 0)
                        continue;

                    uint mask = ~(((upper & 0x1FFC) << 15) | 0x1FFFFu);
                    if ((address & mask) != (upper & mask))
                        continue;

                    uint protection = lower & 3;
                    if (protection == 0 || (write && protection != 2))
                        fault = FAULT_PROTECTION;
                    else if (instruction && (lower & 8) != 0)
                        fault = FAULT_NO_EXECUTE;
                    else
                    {
                        physical = (lower & mask) | (address & ~mask);
                        resolved = true;
                    }
                    break;
                }
            }

            // Only a BAT miss reaches segment and hashed-page translation.
            if (translated && !resolved && fault == 0)
            {
                uint segment = cpu.SR[address >> 28];
                if ((segment & 0x80000000) != 0)
                    fault = FAULT_TRANSLATION;
                else if (instruction && (segment & 0x10000000) != 0)
                    fault = FAULT_NO_EXECUTE;
                else
                {
                    uint vsid = segment & 0x00FFFFFF;
                    uint pageIndex = (address >> 12) & 0xFFFF;
                    uint hash = vsid ^ pageIndex;
                    uint hashMask = ((cpu.SPr[Processor.SDR1] & 0x1FF) << 16) | 0xFFFFu;
                    bool key = (segment & (user ? 0x20000000u : 0x40000000u)) != 0;

                    // Both PTE access and the resolved page use indexed map entries.
                    // A matching PTE's protection fault must not fall through to
                    // another entry or to the secondary hash group.
                    for (uint secondary = 0; secondary < 2 && !resolved && fault == 0; secondary++)
                    {
                        uint selectedHash = secondary == 0 ? hash : ~hash;
                        uint group = (cpu.SPr[Processor.SDR1] & 0xFFFF0000) | ((selectedHash << 6) & hashMask & ~63u);
                        uint match = 0x80000000 | (vsid << 7) | (secondary << 6) | (pageIndex >> 10);
                        MapEntry pteMemory = physicalTable[group >> 12];
                        if (pteMemory.mem32 == null || pteMemory.ramType != RAM_TYPE_CACHED || (pteMemory.flags & 4) != 0)
                            continue;

                        uint pteOffset = group - pteMemory.vBase;
                        for (uint slot = 0; slot < 8; slot++)
                        {
                            uint pteIndex = (pteOffset >> 2) + slot * 2;
                            if (pteMemory.mem32[pteIndex] != match)
                                continue;

                            uint lower = pteMemory.mem32[pteIndex + 1];
                            uint protection = lower & 3;
                            bool readable = !key || protection != 0;
                            bool writable = key ? protection == 2 : protection != 3;
                            if (!readable || (write && !writable))
                                fault = FAULT_PROTECTION;
                            else if (instruction && (lower & 8) != 0)
                                fault = FAULT_NO_EXECUTE;
                            else
                            {
                                uint referenced = lower | 0x100u | (write ? 0x80u : 0);
                                if (referenced != lower)
                                {
                                    pteMemory.mem32[pteIndex + 1] = referenced;
                                    Gekko.JITx86_Gekko.InvalidateCodeWrite(pteMemory.backingIndex,
                                        (pteIndex + 1) << 2, 4);
                                    if (pteMemory.backingIndex == 0)
                                        RAM.GX_RAM_PAGE_STAMP[(pteOffset + slot * 8 + 4) >> 12] = RAM.GX_RAM_WRITE_EPOCH;
                                }
                                physical = (lower & 0xFFFFF000) | (address & 0xFFF);
                                resolved = true;
                            }
                            break;
                        }
                    }

                    if (!resolved && fault == 0)
                        fault = FAULT_TRANSLATION;
                }
            }

            if (translated && fault == 0)
            {
                entry = physicalTable[physical >> 12];
                if (entry.mem32 == null)
                    fault = FAULT_TRANSLATION;
                else
                {
                    offset = physical - entry.vBase;
                    if (write && (entry.flags & 4) != 0)
                        fault = FAULT_PROTECTION;
                    else
                    {
                        ResolveGpuPage(physical);
                        entry.vBase = address - offset;
                        entry.hostBias = (long)entry.mem8 - entry.vBase;
                        entry.flags = (entry.flags & (instruction || write ? 5u : 1u)) | (user ? 8u : 0u) | (version << 4);
                        if (!instruction && entry.ramType == RAM_TYPE_HW) entry.flags |= FLAG_SLOW;
                        if (!instruction && GpuPendingPage(physical >> 12)) entry.flags |= FLAG_SLOW;
                        if (!instruction && WatchedPage(physical >> 12, write)) entry.flags |= FLAG_SLOW;
                        if (write)
                        {
                            if (CodePageMap != null && CodePageMap[physical >> 12] != 0) entry.flags |= FLAG_SLOW;
                            RecordWriteAlias(physical >> 12, page);
                        }
                        else if (!instruction) RecordReadAlias(physical >> 12, page);
                        selected[page] = entry;
                        NoteCachedTranslation(page);
                        return watch != 0 && entry.backingIndex == 0 && Debugger.MemoryWatches.Active
                            ? Debugger.MemoryWatches.Cpu(offset, watch, write) : 0;
                    }
                }
            }

            if (instruction)
            {
                cpu.runState->ExceptionCause = fault;
                return Processor.EXC_ISI;
            }
            cpu.SPr[Processor.DAR] = address;
            cpu.SPr[Processor.DSISR] = fault | (write ? FAULT_STORE : 0);
            return Processor.EXC_DSI;
        }

        public void Dispose()
        {
            if (physicalMapPin.IsAllocated) physicalMapPin.Free();
            if (physicalReadPin.IsAllocated) physicalReadPin.Free();
            if (physicalWritePin.IsAllocated) physicalWritePin.Free();
            physicalReadPointer = physicalWritePointer = null;
            if (instructionMapPin.IsAllocated) instructionMapPin.Free();
            instructionMapPointer = null;
            if (readMapPin.IsAllocated) readMapPin.Free();
            if (writeMapPin.IsAllocated) writeMapPin.Free();
            if (dspInstructionMapPin.IsAllocated) dspInstructionMapPin.Free();
            if (dspDataMapPin.IsAllocated) dspDataMapPin.Free();
            dspInstructionMapPointer = dspDataMapPointer = null;
            physicalMapPointer = translatedReadPointer = translatedWritePointer = null;
            readMap = storeMap = null;
            for (int i = 0; i < dspHandles.Length; i++)
                if (dspHandles[i].IsAllocated)
                    dspHandles[i].Free();
            if (hardwareRegistersPin.IsAllocated)
                hardwareRegistersPin.Free();
        }
    }
}
