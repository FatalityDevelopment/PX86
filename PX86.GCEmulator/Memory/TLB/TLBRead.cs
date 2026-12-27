using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int TLB_Read_DSP(ushort address, bool instruction, out ushort value)
        {
            ref MapEntry entry = ref (instruction ? ref dspInstructionMapPointer[address >> 8] : ref dspDataMapPointer[address >> 8]);
            value = 0;
            if (entry.mem16 == null)
            {
                dsp!.LastError = $"Unmapped DSP {(instruction ? "instruction" : "data")} read: 0x{address:X4}.";
                return DSP.DSP.HardwareUnavailable;
            }
            if (entry.ramType == RAM_TYPE_HW)
                return HW_Read_DSP(address, out value);
            value = entry.mem16[address - entry.vBase];
            return 0;
        }

        // The bytes of an integer access code (TLB_Read_GEKKO / TLB_Write_GEKKO) for the watches.
        private static int AccessBytes(int bits) => bits switch { 8 => 1, 16 or 17 or 61 or -16 => 2, _ => 4 };

        public int TLB_Read_GEKKO(Processor processor, uint memAddr, int regIndex, int bits)
        {
            // Cache-hit path is one selected-page lookup. Translation, fault
            // handling, and permission checks remain in Translate() on a miss.
            ref MapEntry cached = ref readMap[memAddr >> 12];
            MapEntry translatedEntry;
            ref MapEntry memory = ref cached;
            uint pAddr;
            if (cached.mem32 != null &&
                (dataMapTag == 0 ? (cached.flags & FLAG_SLOW) == 0 : (cached.flags & ~4u) == dataMapTag))
                pAddr = memAddr - cached.vBase;
            else
            {
                int translated = Translate(memAddr, false, false, out translatedEntry, out pAddr, AccessBytes(bits));
                if (translated != 0) return translated;
                memory = ref translatedEntry;
            }
            int result;
            int ramType = memory.ramType;
            uint value;
            switch (bits)
            {
                case 8:
                    if (ramType == RAM_TYPE_HW)
                    {
                        result = HW_Read_GEKKO(pAddr, 8, out value);
                        if (result != 0) return result;
                    }
                    else value = memory.mem8[pAddr ^ 3];
                    processor.GPr[regIndex].u32 = value & 0xFF;
                    break;

                case 16: // signed halfword
                    if (ramType == RAM_TYPE_HW)
                    {
                        result = HW_Read_GEKKO(pAddr, 16, out value);
                        if (result != 0) return result;
                    }
                    else value = memory.mem16[(pAddr ^ 2) >> 1];
                    processor.GPr[regIndex].s32 = (short)value;
                    break;

                case 17: // unsigned halfword
                    if (ramType == RAM_TYPE_HW)
                    {
                        result = HW_Read_GEKKO(pAddr, 16, out value);
                        if (result != 0) return result;
                    }
                    else value = memory.mem16[(pAddr ^ 2) >> 1];
                    processor.GPr[regIndex].u32 = value & 0xFFFF;
                    break;

                case 32:
                    if (ramType == RAM_TYPE_HW)
                    {
                        result = HW_Read_GEKKO(pAddr, 32, out value);
                        if (result != 0) return result;
                    }
                    else value = memory.mem32[pAddr >> 2];
                    processor.GPr[regIndex].u32 = value;
                    break;

                case 61:
                    if ((memAddr & 1) != 0) goto case -16;
                    if (ramType == RAM_TYPE_HW)
                    {
                        result = HW_Read_GEKKO(pAddr, 16, out value);
                        if (result != 0) return result;
                    }
                    else value = memory.mem16[(pAddr ^ 2) >> 1];
                    processor.GPr[regIndex].u32 = ((value & 0xFF) << 8) | ((value >> 8) & 0xFF);
                    break;

                case 23:
                    if ((memAddr & 3) != 0) goto case -32;
                    if (ramType == RAM_TYPE_HW)
                    {
                        result = HW_Read_GEKKO(pAddr, 32, out value);
                        if (result != 0) return result;
                    }
                    else value = memory.mem32[pAddr >> 2];
                    processor.GPr[regIndex].u32 = (value >> 24) | ((value >> 8) & 0x0000FF00) |
                        ((value << 8) & 0x00FF0000) | (value << 24);
                    break;

                case -16: // unaligned halfword; signed and unsigned handling is owned by the instruction
                {
                    if (ramType == RAM_TYPE_HW)
                    {
                        processor.SPr[Processor.DAR] = memAddr;
                        processor.SPr[Processor.DSISR] = 0;
                        return Processor.EXC_Alignment;
                    }
                    if ((pAddr & 3) == 1)
                        value = (memory.mem32[pAddr >> 2] >> 8) & 0xFFFF;
                    else
                    {
                        MapEntry tail = memory;
                        uint tailOffset = pAddr + 1;
                        if ((memAddr & 0xFFF) == 0xFFF)
                        {
                            result = Translate(memAddr + 1, false, false, out tail, out tailOffset, 1);
                            if (result != 0) return result;
                            if (tail.ramType == RAM_TYPE_HW)
                            {
                                processor.SPr[Processor.DAR] = memAddr;
                                processor.SPr[Processor.DSISR] = 0;
                                return Processor.EXC_Alignment;
                            }
                        }
                        value = ((memory.mem32[pAddr >> 2] & 0xFF) << 8) | (tail.mem32[tailOffset >> 2] >> 24);
                    }
                    processor.GPr[regIndex].u32 = bits == 61 ? ((value & 0xFF) << 8) | (value >> 8) : value;
                    break;
                }

                case -32: // unaligned word
                {
                    if (ramType == RAM_TYPE_HW)
                    {
                        processor.SPr[Processor.DAR] = memAddr;
                        processor.SPr[Processor.DSISR] = 0;
                        return Processor.EXC_Alignment;
                    }
                    MapEntry tail = memory;
                    uint tailOffset = pAddr + 3;
                    if ((memAddr & 0xFFF) > 0xFFC)
                    {
                        result = Translate(memAddr + 3, false, false, out tail, out tailOffset, -(int)(((memAddr + 3) & 0xFFF) + 1));
                        if (result != 0) return result;
                        if (tail.ramType == RAM_TYPE_HW)
                        {
                            processor.SPr[Processor.DAR] = memAddr;
                            processor.SPr[Processor.DSISR] = 0;
                            return Processor.EXC_Alignment;
                        }
                    }
                    int shift = (int)(pAddr & 3) * 8;
                    value = (memory.mem32[pAddr >> 2] << shift) | (tail.mem32[tailOffset >> 2] >> (32 - shift));
                    processor.GPr[regIndex].u32 = bits == 23 ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(value) : value;
                    break;
                }

                default:
                    return Processor.HardwareUnavailable;
            }
            return 0;
        }

        public int TLB_Read_FPU(Processor processor, uint memAddr, int regIndex, int bits)
        {
            if ((memAddr & 3) != 0)
            {
                processor.SPr[Processor.DAR] = memAddr;
                processor.SPr[Processor.DSISR] = 0;
                return Processor.EXC_Alignment;
            }
            if (bits != 32 && bits != 64) return Processor.HardwareUnavailable;

            ref MapEntry cached = ref readMap[memAddr >> 12];
            MapEntry translatedEntry;
            ref MapEntry memory = ref cached;
            uint pAddr;
            int result;
            if (cached.mem32 != null &&
                (dataMapTag == 0 ? (cached.flags & FLAG_SLOW) == 0 : (cached.flags & ~4u) == dataMapTag))
                pAddr = memAddr - cached.vBase;
            else
            {
                result = Translate(memAddr, false, false, out translatedEntry, out pAddr, bits >> 3);
                if (result != 0) return result;
                memory = ref translatedEntry;
            }
            uint high;
            if (memory.ramType == RAM_TYPE_HW)
            {
                result = HW_Read_GEKKO(pAddr, 32, out high);
                if (result != 0) return result;
            }
            else high = memory.mem32[pAddr >> 2];

            if (bits == 64)
            {
                MapEntry second = memory;
                uint lowOffset = pAddr + 4;
                if ((memAddr & 0xFFF) == 0xFFC)
                {
                    result = Translate(memAddr + 4, false, false, out second, out lowOffset, 4);
                    if (result != 0) return result;
                }
                uint low;
                if (second.ramType == RAM_TYPE_HW)
                {
                    result = HW_Read_GEKKO(lowOffset, 32, out low);
                    if (result != 0) return result;
                }
                else low = second.mem32[lowOffset >> 2];
                processor.FPr[regIndex].u64 = ((ulong)high << 32) | low;
                return 0;
            }

            uint exponent = high >> 23 & 255;
            ulong fraction = high & 0x7FFFFF;
            ulong converted;
            if (exponent == 255)
                converted = ((ulong)(high & 0x80000000) << 32) | 0x7FF0000000000000 | (fraction << 29);
            else if (exponent != 0)
                converted = ((ulong)(high & 0x80000000) << 32) | ((ulong)(exponent + 896) << 52) | (fraction << 29);
            else
            {
                float source = *(float*)&high;
                double promoted = source;
                converted = *(ulong*)&promoted;
            }
            processor.FPr[regIndex].u64 = converted;
            if ((processor.SPr[920] & 0x20000000) != 0)
                processor.FPr[regIndex].ps1Bits = converted;
            return 0;
        }

        private int ReadQuantizedElement(Processor processor, uint address, int width, out uint value)
        {
            value = 0;
            ref MapEntry cached = ref readMap[address >> 12];
            MapEntry translatedEntry;
            ref MapEntry memory = ref cached;
            uint offset;
            int result;
            if (cached.mem32 != null &&
                (dataMapTag == 0 ? (cached.flags & FLAG_SLOW) == 0 : (cached.flags & ~4u) == dataMapTag))
                offset = address - cached.vBase;
            else
            {
                result = Translate(address, false, false, out translatedEntry, out offset, width);
                if (result != 0) return result;
                memory = ref translatedEntry;
            }

            bool hardware = memory.ramType == RAM_TYPE_HW;
            switch (width)
            {
                case 1:
                    if (hardware) return HW_Read_GEKKO(offset, 8, out value);
                    value = memory.mem8[offset ^ 3];
                    break;

                case 2:
                    if ((address & 1) != 0)
                    {
                        if (hardware)
                        {
                            processor.SPr[Processor.DAR] = address;
                            processor.SPr[Processor.DSISR] = 0;
                            return Processor.EXC_Alignment;
                        }
                        uint first = memory.mem32[offset >> 2];
                        if ((address & 3) == 1)
                            value = (first >> 8) & 0xFFFF;
                        else
                        {
                            MapEntry next = memory;
                            uint end = offset + 1;
                            if ((address & 0xFFF) == 0xFFF)
                            {
                                result = Translate(address + 1, false, false, out next, out end, 1);
                                if (result != 0) return result;
                            }
                            if (next.ramType == RAM_TYPE_HW)
                            {
                                processor.SPr[Processor.DAR] = address;
                                processor.SPr[Processor.DSISR] = 0;
                                return Processor.EXC_Alignment;
                            }
                            value = ((first & 0xFF) << 8) | (next.mem32[end >> 2] >> 24);
                        }
                        break;
                    }
                    if (hardware) return HW_Read_GEKKO(offset, 16, out value);
                    value = memory.mem16[(offset ^ 2) >> 1];
                    break;

                case 4:
                    if ((address & 3) != 0)
                    {
                        if (hardware)
                        {
                            processor.SPr[Processor.DAR] = address;
                            processor.SPr[Processor.DSISR] = 0;
                            return Processor.EXC_Alignment;
                        }
                        MapEntry next = memory;
                        uint end = offset + 3;
                        if ((address & 0xFFF) > 0xFFC)
                        {
                            result = Translate(address + 3, false, false, out next, out end, -(int)(((address + 3) & 0xFFF) + 1));
                            if (result != 0) return result;
                        }
                        if (next.ramType == RAM_TYPE_HW)
                        {
                            processor.SPr[Processor.DAR] = address;
                            processor.SPr[Processor.DSISR] = 0;
                            return Processor.EXC_Alignment;
                        }
                        int shift = (int)(offset & 3) * 8;
                        value = (memory.mem32[offset >> 2] << shift) | (next.mem32[end >> 2] >> (32 - shift));
                        break;
                    }
                    if (hardware) return HW_Read_GEKKO(offset, 32, out value);
                    value = memory.mem32[offset >> 2];
                    break;

                default:
                    return Processor.HardwareUnavailable;
            }
            return 0;
        }

        public int TLB_Read_PSQ(Processor processor, uint address, int regIndex, uint quantization, int count)
        {
            int type = (int)(quantization & 7);
            if (type is >= 1 and <= 3)
            {
                processor.runState->ExceptionCause = 0x00080000;
                return Processor.EXC_Program;
            }
            int scale = (int)(quantization << 18) >> 26;
            int width = type == 0 ? 4 : (type & 1) != 0 ? 2 : 1;
            uint first = 0, second = 0;
            bool contiguous = false;

            // Two elements in one aligned memory page have one translation,
            // not two separate per-element walks through the Gekko TLB.
            // Hardware ports and unaligned/cross-page reads keep their original
            // access and exception order below.
            if (count == 2 && (address & (uint)(width - 1)) == 0 &&
                (address & 0xFFF) <= (uint)(0x1000 - width * 2))
            {
                ref MapEntry cached = ref readMap[address >> 12];
                MapEntry translatedEntry;
                ref MapEntry memory = ref cached;
                uint offset;
                if (cached.mem32 != null &&
                    (dataMapTag == 0 ? (cached.flags & FLAG_SLOW) == 0 : (cached.flags & ~4u) == dataMapTag))
                    offset = address - cached.vBase;
                else
                {
                    int translated = Translate(address, false, false, out translatedEntry, out offset, width * 2);
                    if (translated != 0) return translated;
                    memory = ref translatedEntry;
                }
                if (memory.ramType != RAM_TYPE_HW)
                {
                    switch (width)
                    {
                        case 1:
                            first = memory.mem8[offset ^ 3];
                            second = memory.mem8[(offset + 1) ^ 3];
                            break;
                        case 2:
                            first = memory.mem16[(offset ^ 2) >> 1];
                            second = memory.mem16[((offset + 2) ^ 2) >> 1];
                            break;
                        default:
                            first = memory.mem32[offset >> 2];
                            second = memory.mem32[(offset + 4) >> 2];
                            break;
                    }
                    contiguous = true;
                }
            }
            if (!contiguous)
            {
                int result = ReadQuantizedElement(processor, address, width, out first);
                if (result != 0) return result;
                if (count == 2)
                {
                    result = ReadQuantizedElement(processor, address + (uint)width, width, out second);
                    if (result != 0) return result;
                }
            }

            // Quantization scales are exact binary powers. Construct the
            // exponent directly instead of calling Math.ScaleB per component.
            // The integer source has <=16 significant bits, so conversion and
            // scaling are exact over the Gekko quantization range.
            long factorBits = (long)(1023 - scale) << 52;
            double factor = *(double*)&factorBits;
            double firstValue = type switch
            {
                0 => *(float*)&first,
                4 => (byte)first * factor,
                5 => (ushort)first * factor,
                6 => unchecked((sbyte)first) * factor,
                _ => unchecked((short)first) * factor
            };
            double secondValue = 1;
            if (count == 2)
            {
                secondValue = type switch
                {
                    0 => *(float*)&second,
                    4 => (byte)second * factor,
                    5 => (ushort)second * factor,
                    6 => unchecked((sbyte)second) * factor,
                    _ => unchecked((short)second) * factor
                };
            }
            processor.FPr[regIndex].ps0 = firstValue;
            processor.FPr[regIndex].ps1 = secondValue;
            return 0;
        }

        public int TLB_Read_String(Processor processor, uint address, int regIndex, int count)
        {
            MapEntry memory = default;
            uint offset = 0;
            for (int index = 0; index < count; index++, address++, offset++)
            {
                if (index == 0 || (address & 0xFFF) == 0)
                {
                    // One mapping lookup per page instead of one page-table
                    // walk per byte. Re-evaluate on a page boundary so faults
                    // and MMIO side effects occur in the original byte order.
                    ref MapEntry cached = ref readMap[address >> 12];
                    if (cached.mem32 != null &&
                        (dataMapTag == 0 ? (cached.flags & FLAG_SLOW) == 0 : (cached.flags & ~4u) == dataMapTag))
                    {
                        memory = cached;
                        offset = address - cached.vBase;
                    }
                    else
                    {
                        int translated = Translate(address, false, false, out memory, out offset, count - index);
                        if (translated != 0) return translated;
                    }
                }

                uint value;
                if (memory.ramType == RAM_TYPE_HW)
                {
                    int result = HW_Read_GEKKO(offset, 8, out value);
                    if (result != 0) return result;
                }
                else
                    value = memory.mem8[offset ^ 3];

                int register = (regIndex + (index >> 2)) & 31;
                int shift = 24 - (index & 3) * 8;
                if ((index & 3) == 0)
                    processor.GPr[register].u32 = 0;
                processor.GPr[register].u32 |= value << shift;
            }
            return 0;
        }

    }
}
