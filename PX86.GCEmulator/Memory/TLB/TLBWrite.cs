using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int TLB_Write_DSP(ushort address, ushort value)
        {
            ref MapEntry entry = ref dspDataMapPointer[address >> 8];
            if (entry.mem16 == null)
            {
                dsp!.LastError = $"Unmapped DSP data write: 0x{address:X4}.";
                return DSP.DSP.HardwareUnavailable;
            }
            if (entry.ramType == RAM_TYPE_HW)
                return HW_Write_DSP(address, value);
            if ((entry.flags & 4) == 0)
                entry.mem16[address - entry.vBase] = value;
            return 0;
        }

        public int TLB_Write_GEKKO(Processor processor, uint memAddr, int regIndex, int bits)
        {
            // Cached integer stores directly use the selected write bank;
            // protection, BAT and page-table decisions stay in Translate().
            ref MapEntry cached = ref storeMap[memAddr >> 12];
            MapEntry translatedEntry;
            ref MapEntry memory = ref cached;
            uint pAddr;
            if (cached.mem32 != null &&
                (dataMapTag == 0 ? (cached.flags & (4 | FLAG_SLOW)) == 0 :
                    (cached.flags & ~4u) == dataMapTag))
                pAddr = memAddr - cached.vBase;
            else
            {
                int translated = Translate(memAddr, true, false, out translatedEntry, out pAddr, AccessBytes(bits));
                if (translated != 0) return translated;
                memory = ref translatedEntry;
            }
            int result;
            int ramType = memory.ramType;
            uint value = processor.GPr[regIndex].u32;
            switch (bits)
            {
                case 8:
                    if (ramType == RAM_TYPE_HW) return HW_Write_GEKKO(pAddr, 8, value & 0xFF);
                    memory.mem8[pAddr ^ 3] = (byte)value;
                    break;

                case 16:
                    if (ramType == RAM_TYPE_HW) return HW_Write_GEKKO(pAddr, 16, value & 0xFFFF);
                    memory.mem16[(pAddr ^ 2) >> 1] = (ushort)value;
                    break;

                case 32:
                    if (ramType == RAM_TYPE_HW) return HW_Write_GEKKO(pAddr, 32, value);
                    memory.mem32[pAddr >> 2] = value;
                    break;

                case 61:
                    value = ((value & 0xFF) << 8) | ((value >> 8) & 0xFF);
                    if ((memAddr & 1) != 0) { bits = -16; goto case -16; }
                    if (ramType == RAM_TYPE_HW) return HW_Write_GEKKO(pAddr, 16, value);
                    memory.mem16[(pAddr ^ 2) >> 1] = (ushort)value;
                    break;

                case 23:
                    value = (value >> 24) | ((value >> 8) & 0x0000FF00) |
                        ((value << 8) & 0x00FF0000) | (value << 24);
                    if ((memAddr & 3) != 0) { bits = -32; goto case -32; }
                    if (ramType == RAM_TYPE_HW) return HW_Write_GEKKO(pAddr, 32, value);
                    memory.mem32[pAddr >> 2] = value;
                    break;

                case -16: // unaligned halfword; the first page is already resolved
                {
                    if (ramType == RAM_TYPE_HW)
                    {
                        processor.SPr[Processor.DAR] = memAddr;
                        processor.SPr[Processor.DSISR] = 0x02000000;
                        return Processor.EXC_Alignment;
                    }
                    if ((pAddr & 3) == 1)
                    {
                        uint word = memory.mem32[pAddr >> 2];
                        memory.mem32[pAddr >> 2] = (word & 0xFF0000FF) | ((value & 0xFFFF) << 8);
                        break;
                    }

                    // A halfword beginning in the last byte touches two memory words.
                    MapEntry tail = memory;
                    uint tailOffset = pAddr + 1;
                    if ((memAddr & 0xFFF) == 0xFFF)
                    {
                        result = Translate(memAddr + 1, true, false, out tail, out tailOffset, 1);
                        if (result != 0) return result;
                        if (tail.ramType == RAM_TYPE_HW)
                        {
                            processor.SPr[Processor.DAR] = memAddr;
                            processor.SPr[Processor.DSISR] = 0x02000000;
                            return Processor.EXC_Alignment;
                        }
                    }
                    memory.mem32[pAddr >> 2] = (memory.mem32[pAddr >> 2] & 0xFFFFFF00) | ((value >> 8) & 0xFF);
                    tail.mem32[tailOffset >> 2] = (tail.mem32[tailOffset >> 2] & 0x00FFFFFF) | (value << 24);
                    Gekko.JITx86_Gekko.InvalidateCodeWrite(tail.backingIndex, tailOffset, 1);
                    if (tail.backingIndex == 0)
                        RAM.GX_RAM_PAGE_STAMP[tailOffset >> 12] = RAM.GX_RAM_WRITE_EPOCH;
                    if (processor.runState->ReservationValid &&
                        ((tail.pBase + tailOffset) & ~31u) == processor.runState->ReservationAddress)
                        processor.runState->ClearReservation();
                    break;
                }

                case -32: // unaligned word
                {
                    if (ramType == RAM_TYPE_HW)
                    {
                        processor.SPr[Processor.DAR] = memAddr;
                        processor.SPr[Processor.DSISR] = 0x02000000;
                        return Processor.EXC_Alignment;
                    }
                    MapEntry tail = memory;
                    uint tailOffset = pAddr + 3;
                    if ((memAddr & 0xFFF) > 0xFFC)
                    {
                        result = Translate(memAddr + 3, true, false, out tail, out tailOffset, -(int)(((memAddr + 3) & 0xFFF) + 1));
                        if (result != 0) return result;
                        if (tail.ramType == RAM_TYPE_HW)
                        {
                            processor.SPr[Processor.DAR] = memAddr;
                            processor.SPr[Processor.DSISR] = 0x02000000;
                            return Processor.EXC_Alignment;
                        }
                    }
                    int shift = (int)(pAddr & 3) * 8;
                    memory.mem32[pAddr >> 2] = (memory.mem32[pAddr >> 2] & (0xFFFFFFFFu << (32 - shift))) | (value >> shift);
                    tail.mem32[tailOffset >> 2] = (tail.mem32[tailOffset >> 2] & (0xFFFFFFFFu >> shift)) | (value << (32 - shift));
                    Gekko.JITx86_Gekko.InvalidateCodeWrite(tail.backingIndex, tailOffset, 1);
                    if (tail.backingIndex == 0)
                        RAM.GX_RAM_PAGE_STAMP[tailOffset >> 12] = RAM.GX_RAM_WRITE_EPOCH;
                    if (processor.runState->ReservationValid &&
                        ((tail.pBase + tailOffset) & ~31u) == processor.runState->ReservationAddress)
                        processor.runState->ClearReservation();
                    break;
                }

                default:
                    return Processor.HardwareUnavailable;
            }

            Gekko.JITx86_Gekko.InvalidateCodeWrite(memory.backingIndex, pAddr,
                bits is -16 or -32 ? 1u : bits is 8 ? 1u : bits is 16 or 61 ? 2u : 4u);
            if (memory.backingIndex == 0)
                RAM.GX_RAM_PAGE_STAMP[pAddr >> 12] = RAM.GX_RAM_WRITE_EPOCH;
            if (processor.runState->ReservationValid &&
                ((memory.pBase + pAddr) & ~31u) == processor.runState->ReservationAddress)
                processor.runState->ClearReservation();
            return 0;
        }

        public int TLB_Write_FPU(Processor processor, uint memAddr, int regIndex, int bits)
        {
            if ((memAddr & 3) != 0)
            {
                processor.SPr[Processor.DAR] = memAddr;
                processor.SPr[Processor.DSISR] = 0x02000000;
                return Processor.EXC_Alignment;
            }
            if (bits != 64 && bits != 32 && bits != -32) return Processor.HardwareUnavailable;

            ulong value = processor.FPr[regIndex].u64;
            if (bits == 32)
            {
                int exponent = (int)((value >> 52) & 0x7FF);
                uint sign = (uint)(value >> 32) & 0x80000000;
                if (exponent > 896 || (value & 0x7FFFFFFFFFFFFFFF) == 0)
                    value = ((value >> 32) & 0xC0000000) | ((value >> 29) & 0x3FFFFFFF);
                else if (exponent >= 874)
                {
                    uint significand = 0x80000000 | (uint)((value & 0x000FFFFFFFFFFFFF) >> 21);
                    value = sign | (significand >> (905 - exponent));
                }
                else value = sign;
            }

            ref MapEntry cached = ref storeMap[memAddr >> 12];
            MapEntry translatedEntry;
            ref MapEntry memory = ref cached;
            uint pAddr;
            int result;
            if (cached.mem32 != null &&
                (dataMapTag == 0 ? (cached.flags & (4 | FLAG_SLOW)) == 0 :
                    (cached.flags & ~4u) == dataMapTag))
                pAddr = memAddr - cached.vBase;
            else
            {
                result = Translate(memAddr, true, false, out translatedEntry, out pAddr, bits >> 3);
                if (result != 0) return result;
                memory = ref translatedEntry;
            }
            uint high = bits == 64 ? (uint)(value >> 32) : (uint)value;
            if (memory.ramType == RAM_TYPE_HW)
            {
                result = HW_Write_GEKKO(pAddr, 32, high);
                if (result != 0) return result;
            }
            else
            {
                memory.mem32[pAddr >> 2] = high;
                Gekko.JITx86_Gekko.InvalidateCodeWrite(memory.backingIndex, pAddr, 4);
                if (memory.backingIndex == 0)
                    RAM.GX_RAM_PAGE_STAMP[pAddr >> 12] = RAM.GX_RAM_WRITE_EPOCH;
                if (processor.runState->ReservationValid &&
                    ((memory.pBase + pAddr) & ~31u) == processor.runState->ReservationAddress)
                    processor.runState->ClearReservation();
            }
            if (bits != 64) return 0;

            MapEntry second = memory;
            uint lowOffset = pAddr + 4;
            if ((memAddr & 0xFFF) == 0xFFC)
            {
                result = Translate(memAddr + 4, true, false, out second, out lowOffset, 4);
                if (result != 0) return result;
            }
            if (second.ramType == RAM_TYPE_HW)
                return HW_Write_GEKKO(lowOffset, 32, (uint)value);

            second.mem32[lowOffset >> 2] = (uint)value;
            Gekko.JITx86_Gekko.InvalidateCodeWrite(second.backingIndex, lowOffset, 4);
            if (second.backingIndex == 0)
                RAM.GX_RAM_PAGE_STAMP[lowOffset >> 12] = RAM.GX_RAM_WRITE_EPOCH;
            if (processor.runState->ReservationValid &&
                ((second.pBase + lowOffset) & ~31u) == processor.runState->ReservationAddress)
                processor.runState->ClearReservation();
            return 0;
        }

        private int WriteQuantizedElement(Processor processor, uint address, int width, uint value)
        {
            ref MapEntry cached = ref storeMap[address >> 12];
            MapEntry translatedEntry;
            ref MapEntry memory = ref cached;
            uint offset;
            int result;
            if (cached.mem32 != null &&
                (dataMapTag == 0 ? (cached.flags & (4 | FLAG_SLOW)) == 0 :
                    (cached.flags & ~4u) == dataMapTag))
                offset = address - cached.vBase;
            else
            {
                result = Translate(address, true, false, out translatedEntry, out offset, width);
                if (result != 0) return result;
                memory = ref translatedEntry;
            }

            bool hardware = memory.ramType == RAM_TYPE_HW;
            switch (width)
            {
                case 1:
                    if (hardware) return HW_Write_GEKKO(offset, 8, value & 255);
                    memory.mem8[offset ^ 3] = (byte)value;
                    break;

                case 2:
                    if ((address & 1) != 0)
                    {
                        if (hardware)
                        {
                            processor.SPr[Processor.DAR] = address;
                            processor.SPr[Processor.DSISR] = 0x02000000;
                            return Processor.EXC_Alignment;
                        }
                        uint first = memory.mem32[offset >> 2];
                        if ((address & 3) == 1)
                            memory.mem32[offset >> 2] = (first & 0xFF0000FF) | ((value & 0xFFFF) << 8);
                        else
                        {
                            MapEntry next = memory;
                            uint end = offset + 1;
                            if ((address & 0xFFF) == 0xFFF)
                            {
                                result = Translate(address + 1, true, false, out next, out end, 1);
                                if (result != 0) return result;
                            }
                            if (next.ramType == RAM_TYPE_HW)
                            {
                                processor.SPr[Processor.DAR] = address;
                                processor.SPr[Processor.DSISR] = 0x02000000;
                                return Processor.EXC_Alignment;
                            }
                            memory.mem32[offset >> 2] = (first & 0xFFFFFF00) | (value >> 8);
                            next.mem32[end >> 2] = (next.mem32[end >> 2] & 0x00FFFFFF) | (value << 24);
                            Gekko.JITx86_Gekko.InvalidateCodeWrite(next.backingIndex, end, 1);
                            if (next.backingIndex == 0)
                                RAM.GX_RAM_PAGE_STAMP[end >> 12] = RAM.GX_RAM_WRITE_EPOCH;
                            if (processor.runState->ReservationValid &&
                                ((next.pBase + end) & ~31u) == processor.runState->ReservationAddress)
                                processor.runState->ClearReservation();
                        }
                    }
                    else if (hardware) return HW_Write_GEKKO(offset, 16, value & 0xFFFF);
                    else memory.mem16[(offset ^ 2) >> 1] = (ushort)value;
                    break;

                case 4:
                    if ((address & 3) != 0)
                    {
                        if (hardware)
                        {
                            processor.SPr[Processor.DAR] = address;
                            processor.SPr[Processor.DSISR] = 0x02000000;
                            return Processor.EXC_Alignment;
                        }
                        MapEntry next = memory;
                        uint end = offset + 3;
                        if ((address & 0xFFF) > 0xFFC)
                        {
                            result = Translate(address + 3, true, false, out next, out end, -(int)(((address + 3) & 0xFFF) + 1));
                            if (result != 0) return result;
                        }
                        if (next.ramType == RAM_TYPE_HW)
                        {
                            processor.SPr[Processor.DAR] = address;
                            processor.SPr[Processor.DSISR] = 0x02000000;
                            return Processor.EXC_Alignment;
                        }
                        int shift = (int)(offset & 3) * 8;
                        memory.mem32[offset >> 2] = (memory.mem32[offset >> 2] & (0xFFFFFFFFu << (32 - shift))) | (value >> shift);
                        next.mem32[end >> 2] = (next.mem32[end >> 2] & (0xFFFFFFFFu >> shift)) | (value << (32 - shift));
                        if (next.backingIndex == 0)
                            RAM.GX_RAM_PAGE_STAMP[end >> 12] = RAM.GX_RAM_WRITE_EPOCH;
                        if (processor.runState->ReservationValid &&
                            ((next.pBase + end) & ~31u) == processor.runState->ReservationAddress)
                            processor.runState->ClearReservation();
                    }
                    else if (hardware) return HW_Write_GEKKO(offset, 32, value);
                    else memory.mem32[offset >> 2] = value;
                    break;

                default:
                    return Processor.HardwareUnavailable;
            }

            Gekko.JITx86_Gekko.InvalidateCodeWrite(memory.backingIndex, offset,
                width == 1 ? 1u : width == 2 ? ((offset & 3) == 3 ? 1u : 2u) : ((offset & 3) != 0 ? 1u : 4u));
            if (memory.backingIndex == 0)
                RAM.GX_RAM_PAGE_STAMP[offset >> 12] = RAM.GX_RAM_WRITE_EPOCH;
            if (processor.runState->ReservationValid &&
                ((memory.pBase + offset) & ~31u) == processor.runState->ReservationAddress)
                processor.runState->ClearReservation();
            return 0;
        }

        public int TLB_Write_PSQ(Processor processor, uint address, int regIndex, uint quantization, int count)
        {
            int type = (int)(quantization & 7);
            if (type is >= 1 and <= 3)
            {
                processor.runState->ExceptionCause = 0x00080000;
                return Processor.EXC_Program;
            }
            int scale = (int)(quantization << 18) >> 26;
            int width = type == 0 ? 4 : (type & 1) != 0 ? 2 : 1;
            int minimum = type == 6 ? sbyte.MinValue : type == 7 ? short.MinValue : 0;
            int maximum = type == 4 ? byte.MaxValue : type == 5 ? ushort.MaxValue : type == 6 ? sbyte.MaxValue : short.MaxValue;
            long factorBits = (long)(1023 + scale) << 52;
            double factor = *(double*)&factorBits;
            double first = processor.FPr[regIndex].ps0;
            uint firstValue;
            if (type == 0)
            {
                float single = (float)first;
                firstValue = *(uint*)&single;
            }
            else
            {
                double scaled = first * factor;
                firstValue = unchecked((uint)(int)Math.Clamp(double.IsNaN(scaled) ? minimum : scaled, minimum, maximum));
            }
            int result = WriteQuantizedElement(processor, address, width, firstValue);
            if (result != 0 || count == 1) return result;

            double second = processor.FPr[regIndex].ps1;
            uint secondValue;
            if (type == 0)
            {
                float single = (float)second;
                secondValue = *(uint*)&single;
            }
            else
            {
                double scaled = second * factor;
                secondValue = unchecked((uint)(int)Math.Clamp(double.IsNaN(scaled) ? minimum : scaled, minimum, maximum));
            }
            return WriteQuantizedElement(processor, address + (uint)width, width, secondValue);
        }

        public int TLB_Write_String(Processor processor, uint address, int regIndex, int count)
        {
            MapEntry memory = default;
            uint offset = 0;
            for (int index = 0; index < count; index++, address++, offset++)
            {
                if (index == 0 || (address & 0xFFF) == 0)
                {
                    ref MapEntry cached = ref storeMap[address >> 12];
                    if (cached.mem32 != null &&
                        (dataMapTag == 0 ? (cached.flags & (4 | FLAG_SLOW)) == 0 :
                            (cached.flags & ~4u) == dataMapTag))
                    {
                        memory = cached;
                        offset = address - cached.vBase;
                    }
                    else
                    {
                        int translated = Translate(address, true, false, out memory, out offset, count - index);
                        if (translated != 0) return translated;
                    }
                }

                int register = (regIndex + (index >> 2)) & 31;
                int shift = 24 - (index & 3) * 8;
                byte value = (byte)(processor.GPr[register].u32 >> shift);
                if (memory.ramType == RAM_TYPE_HW)
                {
                    int result = HW_Write_GEKKO(offset, 8, value);
                    if (result != 0) return result;
                }
                else
                {
                    memory.mem8[offset ^ 3] = value;
                    Gekko.JITx86_Gekko.InvalidateCodeWrite(memory.backingIndex, offset, 1);
                    if (memory.backingIndex == 0)
                        RAM.GX_RAM_PAGE_STAMP[offset >> 12] = RAM.GX_RAM_WRITE_EPOCH;
                    if (processor.runState->ReservationValid &&
                        ((memory.pBase + offset) & ~31u) == processor.runState->ReservationAddress)
                        processor.runState->ClearReservation();
                }
            }
            return 0;
        }

        public int TLB_Write_BlockZero(Processor processor, uint address)
        {
            int result = Translate(address, true, false, out MapEntry memory, out uint offset, 32);
            if (result != 0)
                return result;
            if (memory.ramType == RAM_TYPE_HW)
            {
                processor.SPr[Processor.DAR] = address;
                processor.SPr[Processor.DSISR] = 0x02000000;
                return Processor.EXC_Alignment;
            }
            int first = (int)(offset >> 2);
            uint* destination = memory.mem32 + first;
            destination[0] = 0; destination[1] = 0; destination[2] = 0; destination[3] = 0;
            destination[4] = 0; destination[5] = 0; destination[6] = 0; destination[7] = 0;
            Gekko.JITx86_Gekko.InvalidateCodeWrite(memory.backingIndex, offset, 32);
            if (memory.backingIndex == 0)
                RAM.GX_RAM_PAGE_STAMP[offset >> 12] = RAM.GX_RAM_WRITE_EPOCH;
            if (processor.runState->ReservationValid && ((memory.pBase + offset) & ~31u) == processor.runState->ReservationAddress)
                processor.runState->ClearReservation();
            return 0;
        }
    }
}
