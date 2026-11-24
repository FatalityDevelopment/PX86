using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.Gekko
{
    // Native memory slow boundaries: MMIO and faults, never opcode dispatch.
    public static unsafe partial class JITx86_Gekko
    {
        // Translation faults and non-RAM hardware accesses are serviced by
        // the existing MMU/device bus without executing guest opcode handlers.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int CheckWriteTranslation(uint address)
        {
            Gekko cpu = owner!;
            int fault = cpu.tlb.Translate(address, true, false, out TLB.MapEntry entry, out _);
            if (fault != 0) return fault;
            // STWCX's emitted retry loop must never retry a non-RAM page:
            // only mapped ordinary memory can provide an atomic reservation.
            if (entry.ramType == TLB.RAM_TYPE_HW)
            {
                cpu.LastError = $"Gekko JIT STWCX on device memory at 0x{address:X8}.";
                return Gekko.HardwareUnavailable;
            }
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int StringReadSlow(uint address, nint context)
        {
            Gekko cpu = owner!;
            int fault = cpu.tlb.Translate(address, false, false, out TLB.MapEntry memory, out uint offset);
            if (fault != 0) return fault;
            uint value;
            if (memory.ramType == TLB.RAM_TYPE_HW)
            {
                fault = cpu.tlb.HW_Read_GEKKO(offset, 8, out value);
                if (fault != 0) return fault;
            }
            else value = memory.mem8[offset ^ 3];
            ((Gekko.RuntimeState*)context)->StringValue = value & 255;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int StringWriteSlow(uint address, uint value)
        {
            Gekko cpu = owner!;
            int fault = cpu.tlb.Translate(address, true, false, out TLB.MapEntry memory, out uint offset);
            if (fault != 0) return fault;
            if (memory.ramType == TLB.RAM_TYPE_HW)
                return cpu.tlb.HW_Write_GEKKO(offset, 8, value & 255);
            memory.mem8[offset ^ 3] = (byte)value;
            InvalidateCodeWrite(memory.backingIndex, offset, 1);
            if (memory.backingIndex == 0)
                RAM.GX_RAM_PAGE_STAMP[offset >> 12] = RAM.GX_RAM_WRITE_EPOCH;
            if (cpu.runState->ReservationValid &&
                ((memory.pBase + offset) & ~31u) == cpu.runState->ReservationAddress)
                cpu.runState->ClearReservation();
            return 0;
        }

        // Quantized single element slow path. Ordinary aligned mapped RAM is
        // handled entirely in the emitted code; only MMIO, translation misses,
        // and unaligned/edge accesses enter here.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int QuantReadSlow(uint address, int bits, nint context)
        {
            Gekko cpu = owner!;
            uint value = 0;
            int bytes = bits >> 3;
            bool hardware = false;
            if ((address & (uint)(bytes - 1)) != 0)
            {
                int fault = cpu.tlb.Translate(address, false, false, out TLB.MapEntry start, out _);
                if (fault != 0) return fault;
                hardware = start.ramType == TLB.RAM_TYPE_HW;
                if (hardware)
                {
                    cpu.SPr[Gekko.DAR] = address;
                    cpu.SPr[Gekko.DSISR] = 0;
                    return Gekko.EXC_Alignment;
                }
            }
            for (int i = 0; i < bytes; i++)
            {
                uint at = address + (uint)i;
                int fault = cpu.tlb.Translate(at, false, false, out TLB.MapEntry memory, out uint offset);
                if (fault != 0) return fault;
                uint b;
                if (memory.ramType == TLB.RAM_TYPE_HW)
                {
                    if (bytes != 1 && i == 0 && (address & (uint)(bytes - 1)) == 0)
                    {
                        fault = cpu.tlb.HW_Read_GEKKO(offset, bits, out uint whole);
                        if (fault != 0) return fault;
                        ((Gekko.RuntimeState*)context)->QuantWord = whole;
                        return 0;
                    }
                    cpu.SPr[Gekko.DAR] = address;
                    cpu.SPr[Gekko.DSISR] = 0;
                    return Gekko.EXC_Alignment;
                }
                b = memory.mem8[offset ^ 3];
                value = (value << 8) | (b & 255);
            }
            ((Gekko.RuntimeState*)context)->QuantWord = value;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int QuantWriteSlow(uint address, int bits, uint value)
        {
            Gekko cpu = owner!;
            int bytes = bits >> 3;
            if ((address & (uint)(bytes - 1)) != 0)
            {
                int fault = cpu.tlb.Translate(address, true, false, out TLB.MapEntry start, out _);
                if (fault != 0) return fault;
                if (start.ramType == TLB.RAM_TYPE_HW)
                {
                    cpu.SPr[Gekko.DAR] = address;
                    cpu.SPr[Gekko.DSISR] = 0x02000000;
                    return Gekko.EXC_Alignment;
                }
            }
            for (int i = 0; i < bytes; i++)
            {
                uint at = address + (uint)i;
                int fault = cpu.tlb.Translate(at, true, false, out TLB.MapEntry memory, out uint offset);
                if (fault != 0) return fault;
                if (memory.ramType == TLB.RAM_TYPE_HW)
                {
                    if (i == 0 && (address & (uint)(bytes - 1)) == 0)
                        return cpu.tlb.HW_Write_GEKKO(offset, bits, value);
                    cpu.SPr[Gekko.DAR] = address;
                    cpu.SPr[Gekko.DSISR] = 0x02000000;
                    return Gekko.EXC_Alignment;
                }
                memory.mem8[offset ^ 3] = (byte)(value >> ((bytes - 1 - i) * 8));
                InvalidateCodeWrite(memory.backingIndex, offset, 1);
                if (memory.backingIndex == 0)
                    RAM.GX_RAM_PAGE_STAMP[offset >> 12] = RAM.GX_RAM_WRITE_EPOCH;
                if (cpu.runState->ReservationValid &&
                    ((memory.pBase + offset) & ~31u) == cpu.runState->ReservationAddress)
                    cpu.runState->ClearReservation();
            }
            return 0;
        }

        // Used solely by emitted MMIO / unpopulated-TLB slow exits. Normal
        // RAM accesses emit machine loads/stores and never call these functions.
        private static int ReadSlow(uint address, int destination, int bits)
        {
            Gekko cpu = owner!;
            int width = bits is 16 or 17 ? ((address & 1) == 0 ? bits : -16) :
                bits == 32 && (address & 3) != 0 ? -32 : bits;
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, destination, width);
            if (result == 0 && bits == 16 && (address & 1) != 0)
                cpu.GPr[destination].s32 = (short)cpu.GPr[destination].u32;
            return result;
        }

        private static int WriteSlow(uint address, int source, int bits)
        {
            int width = bits == 16 && (address & 1) != 0 ? -16 :
                bits == 32 && (address & 3) != 0 ? -32 : bits;
            return owner!.tlb.TLB_Write_GEKKO(owner, address, source, width);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int FloatingRead(uint address, int destination, int bits) =>
            owner!.tlb.TLB_Read_FPU(owner, address, destination, bits);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int FloatingWrite(uint address, int source, int bits) =>
            owner!.tlb.TLB_Write_FPU(owner, address, source, bits);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int MemoryRead(uint address, int destination, int bits) =>
            ReadSlow(address, destination, bits);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int MemoryWrite(uint address, int source, int bits) =>
            WriteSlow(address, source, bits);
    }
}
