using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal partial class Spr
    {
        // DMA8/9 (fromSPR/toSPR) registers themselves live in RAM.HW_REGS, already
        // covered by Dmac's own save-state span. toSprChainTerminalAfterPayload is
        // the only real state this class keeps outside of that. EE_SCRATCHPAD is
        // saved as main memory by SaveState.cs, not here.
        public byte[] DumpState()
        {
            byte[] data = new byte[1];
            data[0] = (byte)(toSprChainTerminalAfterPayload ? 1 : 0);
            return data;
        }

        public void LoadState(byte[] stateData)
        {
            toSprChainTerminalAfterPayload = stateData[0] != 0;
        }
    }
}
