using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class PE
    {
        public static int WriteBP(uint command)
        {
            uint address = command >> 24;
            ref uint latch = ref RAM.GX_BP_REGS[address];
            ref uint mask = ref RAM.GX_BP_REGS[0xFE];
            uint value = (latch & ~mask) | (command & mask);

            // Only the command registers and TEV banks have side effects
            // beyond updating the latch. Consume the BP mask exactly once.
            if (address == 0xFE)
            {
                mask = value;
                return 0;
            }
            if (address is not (>= 0x43 and <= 0x65) && address is not (>= 0xE0 and <= 0xE7))
            {
                mask = 0x00FFFFFF;
                if (latch == value) return 0;
                // The shader sees the full BP latch. Only stage counts,
                // texture selectors and sampler/image state affect bindings.
                uint changed = value ^ latch;
                latch = value;
                RenderStateRevision++;
                bool bindingChanged = address switch
                {
                    0x00 => (changed & 0x073C00) != 0,                 // TEV and indirect counts
                    >= 0x10 and <= 0x1F => (changed & 0x783) != 0,  // indirect stage and matrix
                    0x27 => (changed & 0x1C71C7) != 0,               // four indirect maps
                    >= 0x28 and <= 0x2F => (changed & 0x047047) != 0, // two maps and enables
                    >= 0x80 and <= 0x9B or >= 0xA0 and <= 0xBB => true,
                    _ => false
                };
                if (bindingChanged) TextureStateRevision++;
                return 0;
            }

            // Complete command side effects before committing the BP latch and
            // consuming its one-shot mask. A failed transfer cannot signal finish.
            switch (address)
            {
                case 0x43:
                    if (((value ^ RAM.GX_BP_REGS[0x43]) & 7) != 0 && HWController.gx != null)
                    {
                        // Changing the PE storage format does not transfer ownership
                        // of the color/depth images to the CPU.
                        int result = HWController.gx.ChangeEfbFormat(value & 7);
                        if (result < 0) { LastError = HWController.gx.ErrorContext; return result; }
                    }
                    break;
                case 0x45: case 0x48:
                    if (HWController.gx != null)
                    {
                        int result = HWController.gx.FlushDraws(false);
                        if (result < 0) { LastError = HWController.gx.ErrorContext; return result; }
                    }
                    break;
                case 0x52:
                {
                    // A zero stride suppresses copying but still permits clear.
                    if ((RAM.GX_BP_REGS[0x4D] & 0x3FF) != 0)
                    {
                        int result = (value & 0x4000) != 0 ? CopyDisplay(value) : CopyTexture(value);
                        if (result < 0) return result;
                    }
                    if ((value & 0x800) != 0)
                    {
                        int result = ClearEfb();
                        if (result < 0) return result;
                    }
                    break;
                }
                case 0x63: case 0x65:
                {
                    int result = TransferTexture(value, address == 0x65);
                    if (result < 0) return result;
                    break;
                }
            }
            // Commands that only signal or transfer do not change draw state.
            if (value != latch && address is not (0x45 or 0x47 or 0x48 or 0x52 or
                0x55 or 0x56 or 0x57 or 0x63 or 0x65))
                RenderStateRevision++;
            latch = value;
            mask = 0x00FFFFFF;
            switch (address)
            {
                case 0xE0: case 0xE1: case 0xE2: case 0xE3:
                case 0xE4: case 0xE5: case 0xE6: case 0xE7:
                    RAM.GX_TEV_REGS[(address - 0xE0) + ((value >> 20) & 8)] = value & 0x7FF7FF;
                    break;
                case 0x45:
                    if ((value & 255) != 2) break;
                    PendingInterrupts |= 2;
                    if ((RAM.HW_REGS[CONTROL] & 2) != 0) PI.SetInterrupt(PI.IRQ.PEFinish);
                    break;
                case 0x47: case 0x48:
                    RAM.HW_REGS[TOKEN] = value & 0xFFFF;
                    if (address == 0x48)
                    {
                        PendingInterrupts |= 1;
                        if ((RAM.HW_REGS[CONTROL] & 1) != 0) PI.SetInterrupt(PI.IRQ.PEToken);
                    }
                    break;
                case 0x55: case 0x56:
                    RAM.HW_REGS[address == 0x55 ? BBOX_X : BBOX_Y] =
                        ((value & 0x3FF) << 16) | ((value >> 10) & 0x3FF);
                    BoundingBoxEnabled = 1;
                    break;
                case 0x57:
                    Array.Clear(RAM.HW_REGS, BASE + 0x18 / 4, 0x18 / 4);
                    break;
            }
            return 0;
        }
    }
}
