namespace PX86.N64Emulator.HWController
{
    // Cartridge save hardware on domain 2 and the EEPROM joybus device. A cartridge
    // declares no save type: the first access to one decides it (a FlashRAM command or
    // status read, an SRAM access, an EEPROM read or write), and the save file loads
    // into that hardware from then on.
    //
    // FlashRAM (128 KiB): status register at 0x08000000, command register at
    // 0x08010000. Array reads are DMA'd from 0x08000000 in halfword addressing (the
    // array offset is twice the cartridge offset); writes go through a 128-byte page
    // buffer loaded by DMA in write mode and programmed by the write command.
    public sealed partial class Cartridge
    {
        public const uint FlashStatusAddress = 0x08000000, FlashCommandAddress = 0x08010000;
        private const byte FlashIdle = 0, FlashRead = 1, FlashStatus = 2, FlashErase = 3, FlashWrite = 4, FlashChipErase = 5;

        public byte FlashMode;
        public ulong FlashStatusValue;
        public uint FlashOffset;
        // Cartridge address of the PI DMA in progress (read-mode array addressing).
        public uint FlashDmaStart;
        public readonly byte[] FlashPage = new byte[128];

        public void DetectSave(SaveKind kind)
        {
            if (SaveType == SaveKind.None)
                SaveType = kind;
        }

        public uint ReadFlashStatus() => (uint)(FlashStatusValue >> 32);

        public void FlashCommand(uint command)
        {
            switch (command >> 24)
            {
                case 0x4b: // sector erase: select the page
                    FlashMode = FlashErase;
                    FlashOffset = (command & 0xffff) * 128;
                    break;
                case 0x3c: // chip erase: select the array
                    FlashMode = FlashChipErase;
                    break;
                case 0x78: // erase start
                    FlashStatusValue = 0x1111800800c2001eUL;
                    FlashExecute();
                    break;
                case 0xa5: // program the page buffer at a page
                    FlashOffset = (command & 0xffff) * 128;
                    FlashStatusValue = 0x1111800400c2001eUL;
                    FlashExecute();
                    break;
                case 0xb4: // page buffer load (PI DMA to the cartridge)
                    FlashMode = FlashWrite;
                    break;
                case 0xd2: // execute the selected operation
                    FlashExecute();
                    break;
                case 0xe1: // status / identification
                    FlashMode = FlashStatus;
                    FlashStatusValue = 0x1111800100c2001eUL;
                    break;
                case 0xf0: // array read
                    FlashMode = FlashRead;
                    FlashStatusValue = 0x11118004f0000000UL;
                    break;
            }
        }

        // Erase and program are idempotent, so the start/program command and a later
        // execute command performing the same operation leave the same array.
        private void FlashExecute()
        {
            if (FlashMode == FlashErase)
            {
                uint end = Math.Min(FlashOffset + 128, 0x20000);
                for (uint i = FlashOffset; i < end; i++)
                    Save[i ^ 3] = 0xff;
                Dirty = true;
            }
            else if (FlashMode == FlashChipErase)
            {
                Array.Fill(Save, (byte)0xff, 0, 0x20000);
                Dirty = true;
            }
            else if (FlashMode == FlashWrite)
            {
                for (uint i = 0; i < 128 && FlashOffset + i < 0x20000; i++)
                    Save[(FlashOffset + i) ^ 3] = FlashPage[i];
                Dirty = true;
            }
        }

        // One byte of a PI DMA from the cartridge (domain 2) in FlashRAM.
        public byte FlashDmaRead(uint cart)
        {
            if (FlashMode == FlashStatus)
                return (byte)(FlashStatusValue >> (int)((7 - ((cart - FlashDmaStart) & 7)) * 8));
            if (FlashMode != FlashRead)
                return 0;
            uint offset = (FlashDmaStart - 0x08000000) * 2 + (cart - FlashDmaStart);
            return offset < 0x20000 ? Save[offset ^ 3] : (byte)0;
        }

        // One byte of a PI DMA to the cartridge: the page buffer in write mode.
        public void FlashDmaWrite(uint cart, byte value)
        {
            if (FlashMode == FlashWrite)
                FlashPage[(cart - FlashDmaStart) & 127] = value;
        }
    }
}
