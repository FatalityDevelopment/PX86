using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SCSP
    {
        private bool dmaActive;

        // Register DMA between sound RAM and the SCSP register window. The
        // transfer completes when EX is written; DMEA, DRGA and DTLG are not
        // altered. The gate forces the transferred data to zero.
        private int RunDMA()
        {
            if (dmaActive)
                return 0;
            dmaActive = true;
            int control = registers[0x416 / 2];
            int length = (control >> 1) & 0x7FF;
            uint memory = (uint)((registers[0x414 / 2] & 0xF000) << 3 | registers[0x412 / 2] >> 1);
            uint register = (uint)(registers[0x414 / 2] >> 1) & 0x7FF;
            bool toMemory = (control & 0x2000) != 0;
            bool gate = (control & 0x4000) != 0;
            int result = 0;
            // The transfer is the SCSP's access, not the sound CPU's that started it.
            int accessor = Debugger.MemoryWatches.Cpu;
            Debugger.MemoryWatches.Cpu = -1;
            for (; length != 0; length--)
            {
                uint byteAddress = memory << 1;
                if (toMemory)
                {
                    uint value = ReadWord(register << 1, 0xFFFF);
                    if (gate)
                        value = 0;
                    if (Debugger.MemoryWatches.SoundActive) Debugger.MemoryWatches.Test(Debugger.MemoryWatches.Sound, byteAddress, 2, true, value);
                    if (byteAddress < RAM.SIZE_SCSP_RAM)
                    {
                        RAM.SCSP_RAM[byteAddress] = (byte)(value >> 8);
                        RAM.SCSP_RAM[byteAddress + 1] = (byte)value;
                    }
                }
                else
                {
                    if (Debugger.MemoryWatches.SoundActive) Debugger.MemoryWatches.Test(Debugger.MemoryWatches.Sound, byteAddress, 2, false);
                    uint value = gate || byteAddress >= RAM.SIZE_SCSP_RAM ? 0u :
                        (uint)(RAM.SCSP_RAM[byteAddress] << 8 | RAM.SCSP_RAM[byteAddress + 1]);
                    result = WriteWord(register << 1, value, 0xFFFF);
                    if (result < 0)
                        break;
                }
                register = (register + 1) & 0x7FF;
                memory = (memory + 1) & 0x7FFFF;
            }
            registers[0x416 / 2] &= 0xEFFF;
            dmaActive = false;
            Debugger.MemoryWatches.Cpu = accessor;
            RaisePending(0x10);
            return result;
        }
    }
}
