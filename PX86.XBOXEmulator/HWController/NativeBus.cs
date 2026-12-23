using PX86.XBOXEmulator.CPU;
using Processor = PX86.XBOXEmulator.CPU.CPU;

namespace PX86.XBOXEmulator.HWController;

public sealed partial class HWController
{
    // Console-owned handler of the JIT execution hook (CPU.PCHook).
    internal Func<Processor, int>? PCHookService;
    // Device writes to RAM observe deferred GPU work at page/line precision.
    private int ObserveDeviceWrite(uint address, int length)
    {
        uint end = address + (uint)length;
        for (uint at = address; at < end;)
        {
            uint next = Math.Min((at | 0xFFFu) + 1, end);
            int width = (int)(next - at);
            if ((gpu.GpuResultSequence(at) != 0 && JITx86_x86ia32.GpuLinesMarked(false, at, width) ||
                 gpu.GpuSourceSequence(at) != 0 && JITx86_x86ia32.GpuLinesMarked(true, at, width)) &&
                (gpu.ObserveResult?.Invoke(at, width) ?? 0) < 0) return -2;
            at = next;
        }
        return 0;
    }
    // Called by the console scheduler only after RunX86Chain returned an actual
    // external bus request. No guest execution, exception entry, decode, mode
    // change, cache-miss dispatch, or TLB refill is performed here.
    internal unsafe int ServiceNativeBus(Processor cpu, int elapsed = 0)
    {
        Processor.RuntimeState* s = cpu.runState;
        int request = s->HardwareRequest;
        s->HardwareRequest = 0;
        int result;
        switch (request)
        {
            case Processor.PCHook:
                // The hooked instruction has not run; the service may complete it.
                if (PCHookService == null) { JITx86_x86ia32.DisarmHook(); result = 0; }
                else result = PCHookService(cpu);
                break;
            case Processor.MemoryWatch:
                // The instruction has not run: the console stops before it.
                result = Debugger.MemoryWatches.Service(cpu);
                break;
            case Processor.GpuResultSync:
                // The instruction reruns after the pending GPU result is published.
                result = gpu.ObserveResult?.Invoke(s->BusAddress, s->BusWidth / 8) ?? 0;
                break;
            case Processor.BusRead:
                if ((pci.GPUCommand & 2) != 0) gpu.SynchronizeTimer(s->BusAddress - pci.GPUBase, elapsed);
                result = HW_Read(this, s->BusAddress, s->BusWidth, out s->BusValue);
                if (result >= 0) s->BusPending = 1;
                else { s->BusPending = 0; s->BusResume = 0; }
                break;
            case Processor.PortRead:
                result = IO_Read(this, (ushort)s->BusAddress, s->BusWidth, out s->BusValue);
                if (result >= 0) s->PortPending = 1;
                break;
            case Processor.BusWrite:
            case Processor.PortWrite:
            case Processor.PortWriteResume:
                if (request == Processor.BusWrite && (pci.GPUCommand & 2) != 0)
                    gpu.SynchronizeTimer(s->BusAddress - pci.GPUBase, elapsed);
                bool overlay = pci.ROMDisabled;
                uint value = s->BusValue & (s->BusWidth == 32 ? uint.MaxValue : (1u << s->BusWidth) - 1);
                result = request == Processor.BusWrite ? HW_Write(this, s->BusAddress, s->BusWidth, value)
                    : IO_Write(this, (ushort)s->BusAddress, s->BusWidth, value);
                if (result < 0)
                {
                    if (request != Processor.PortWriteResume)
                    {
                        // The native chain has already published the prefix.
                        // Roll back only the failing write's retirement and time.
                        s->PC = s->BusFaultPC;
                        s->Remaining += s->BusCycles;
                        s->TotalCycles -= (ulong)s->BusCycles;
                        s->RetiredInstructions--;
                    }
                }
                else
                {
                    if (overlay != pci.ROMDisabled) JITx86_x86ia32.InvalidateRange(0xFFFFFE00, 512);
                    if (request == Processor.PortWriteResume) s->PortPending = 2;
                }
                break;
            case Processor.InterruptBoundary:
                // INTA is device hardware. The chain consumes the vector and
                // constructs the entire guest exception frame in native code.
                s->AcknowledgedIRQ = pic.InterruptVector(true);
                // INTA changes the in-service and request registers. Other
                // device operations publish changes through PIC.SetIRQ/Write.
                s->PendingIRQ = pic.InterruptVector(false) >= 0 ? 1 : 0;
                result = 0;
                break;
            default:
                cpu.LastError = $"Xbox unknown native bus request {request}.";
                return Processor.HardwareUnavailable;
        }
        if (result < 0) cpu.LastError = LastError;
        return result;
    }

    // MOVS/STOS/LODS element with a device operand. The native string path
    // serves RAM only and leaves with NativeMemoryUnavailable before the
    // element executes (registers and PC published). Perform exactly that one
    // element through the device bus, as the CPU would, and step the indices;
    // a REP keeps its PC so the following elements run natively again.
    // Paged flat mode (games, kernel after init) only; false = not handled.
    internal unsafe bool StringDeviceElement(Processor cpu, int elapsed)
    {
        Processor.RuntimeState* s = cpu.runState;
        if (s->NativeFailure != Processor.NativeMemoryUnavailable || (s->CR0 & 0x80000001u) != 0x80000001u || (s->Segment[7] & 1) == 0) return false;
        Span<byte> code = stackalloc byte[15];
        for (int i = 0; i < code.Length; i++)
        {
            if (!Linear(s, s->PC + (uint)i, false, out uint at) || at >= Memory.RAM.RAM_APERTURE) return false;
            code[i] = ((byte*)s->MainRAM)[at & Memory.RAM.RAM_MASK];
        }
        int length = 0, width = 4, source = 3; // DS
        bool repeat = false;
        for (; length < code.Length; length++)
        {
            byte prefix = code[length];
            if (prefix is 0x26 or 0x2E or 0x36 or 0x3E) { source = (prefix >> 3) & 3; continue; } // ES CS SS DS
            if (prefix == 0x66) { width = 2; continue; }
            if (prefix is 0xF2 or 0xF3) { repeat = true; continue; }
            break; // FS/GS bases, 0x67 address size and LOCK are not this case
        }
        if (length >= code.Length) return false;
        byte opcode = code[length];
        if (opcode is not (0xA4 or 0xA5 or 0xAA or 0xAB or 0xAC or 0xAD)) return false;
        if ((opcode & 1) == 0) width = 1;
        // Flat segments only (base 0, 4 GiB): the destination is always ES.
        bool load0 = opcode is 0xA4 or 0xA5 or 0xAC or 0xAD, store0 = opcode is 0xA4 or 0xA5 or 0xAA or 0xAB;
        if (load0 && (s->Segment[source * 4 + 1] != 0 || s->Segment[source * 4 + 2] != uint.MaxValue)) return false;
        if (store0 && (s->Segment[1] != 0 || s->Segment[2] != uint.MaxValue)) return false;
        uint next = s->PC + (uint)length + 1;
        uint* gpr = s->GPR;
        if (repeat && gpr[1] == 0) { s->PC = next; return Resume(s); }
        bool load = opcode is 0xA4 or 0xA5 or 0xAC or 0xAD, store = opcode is 0xA4 or 0xA5 or 0xAA or 0xAB;
        uint value = gpr[0];
        if (load && !Access(s, gpr[6], width, false, ref value, elapsed)) return false;
        if (store && !Access(s, gpr[7], width, true, ref value, elapsed)) return false;
        if (opcode is 0xAC or 0xAD)
            gpr[0] = width == 4 ? value : (gpr[0] & ~((1u << (width * 8)) - 1)) | value;
        uint step = (s->SystemFlags & 0x400) != 0 ? unchecked((uint)-width) : (uint)width;
        if (load) gpr[6] += step;
        if (store) gpr[7] += step;
        bool done = !repeat || --gpr[1] == 0;
        if (done) { s->PC = next; s->RetiredInstructions++; }
        s->TotalCycles++;
        return Resume(s);
    }
    private static unsafe bool Resume(Processor.RuntimeState* s)
    {
        s->NativeFailure = 0; s->Status = 0;
        return true;
    }
    // Two-level IA-32 walk (4 MiB pages with CR4.PSE), as the MMU sets
    // accessed and dirty bits. Supervisor accesses honour CR0.WP.
    private static unsafe bool Linear(Processor.RuntimeState* s, uint linear, bool write, out uint physical)
    {
        physical = 0;
        byte* ram = (byte*)s->MainRAM;
        uint pdeAt = (s->CR3 & 0xFFFFF000) + (linear >> 22) * 4;
        if (pdeAt >= Memory.RAM.SIZE_RAM) return false;
        uint pde = *(uint*)(ram + pdeAt);
        if ((pde & 1) == 0) return false;
        bool wp = (s->CR0 & 0x10000) != 0;
        if ((pde & 0x80) != 0 && (s->CR4 & 0x10) != 0)
        {
            if (write && wp && (pde & 2) == 0) return false;
            *(uint*)(ram + pdeAt) = pde | 0x20 | (write ? 0x40u : 0);
            physical = (pde & 0xFFC00000) | (linear & 0x3FFFFF);
            return true;
        }
        uint pteAt = (pde & 0xFFFFF000) + ((linear >> 12) & 0x3FF) * 4;
        if (pteAt >= Memory.RAM.SIZE_RAM) return false;
        uint pte = *(uint*)(ram + pteAt);
        if ((pte & 1) == 0 || (write && wp && (pde & pte & 2) == 0)) return false;
        *(uint*)(ram + pdeAt) = pde | 0x20;
        *(uint*)(ram + pteAt) = pte | 0x20 | (write ? 0x40u : 0);
        physical = (pte & 0xFFFFF000) | (linear & 0xFFF);
        return true;
    }
    private unsafe bool Access(Processor.RuntimeState* s, uint linear, int width, bool write, ref uint value, int elapsed)
    {
        if ((linear & 0xFFF) > 0x1000 - (uint)width || !Linear(s, linear, write, out uint physical)) return false;
        bool ram = physical < Memory.RAM.RAM_APERTURE || physical - 0xF0000000u < 0x08000000u;
        if (ram)
        {
            uint offset = physical & Memory.RAM.RAM_MASK;
            // A pending GPU result line (or a store to an unpublished GPU source
            // line) completes first, with the same line precision as the chain.
            if ((gpu.GpuResultSequence(offset) != 0 && JITx86_x86ia32.GpuLinesMarked(false, offset, width) ||
                 write && gpu.GpuSourceSequence(offset) != 0 && JITx86_x86ia32.GpuLinesMarked(true, offset, width)) &&
                (gpu.ObserveResult?.Invoke(offset, width) ?? 0) < 0) return false;
            byte* at = (byte*)s->MainRAM + offset;
            if (!write) { value = width == 1 ? *at : width == 2 ? *(ushort*)at : *(uint*)at; return true; }
            if (width == 1) *at = (byte)value; else if (width == 2) *(ushort*)at = (ushort)value; else *(uint*)at = value;
            JITx86_x86ia32.InvalidateRange(offset, width);
            return true;
        }
        if (physical >= Memory.RAM.FLASH_BASE) return false;
        if ((pci.GPUCommand & 2) != 0 && physical - pci.GPUBase < NV2A.MMIO_SIZE) gpu.SynchronizeTimer(physical - pci.GPUBase, elapsed);
        int result = write ? HW_Write(this, physical, width * 8, value & (width == 4 ? uint.MaxValue : (1u << (width * 8)) - 1))
            : HW_Read(this, physical, width * 8, out value);
        return result >= 0;
    }
}
