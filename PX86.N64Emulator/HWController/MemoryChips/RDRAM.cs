namespace PX86.N64Emulator.HWController
{
    // RDRAM chip registers (0x03F00000-0x03FFFFFF), separate from the RI controller.
    // Four 2 MiB modules back the configured 8 MiB RDRAM.
    public sealed partial class RDRAM
    {
        private const int ModuleCount = 4;
        private const int RegisterCount = 10;
        private readonly uint[,] registers = new uint[ModuleCount, RegisterCount];

        public void Reset()
        {
            Array.Clear(registers);
            for (int module = 0; module < ModuleCount; module++)
            {
                registers[module, 0] = 0xB5190010; // CONFIG
                registers[module, 2] = 0x230B0223; // DELAY
                registers[module, 3] = 0xC4C0C0C0; // MODE, internal encoding
                registers[module, 7] = 0x0040C0E0; // MIN_INTERVAL
                registers[module, 9] = 0x00000500; // DEVICE_MANUF
            }
        }

        public uint Read(uint address)
        {
            int index = (int)((address & 0x3ff) >> 2);
            if (index >= RegisterCount || (address & 0x00080000) != 0)
                return 0;

            int module = FindModule(address);
            if (module < 0)
                return 0;

            uint value = registers[module, index];
            return index == 3 ? value ^ 0xC0C0C0C0 : value;
        }

        public void Write(uint address, uint value)
        {
            int index = (int)((address & 0x3ff) >> 2);
            if (index >= RegisterCount)
                return;

            if ((address & 0x00080000) != 0)
            {
                for (int module = 0; module < ModuleCount; module++)
                    registers[module, index] = value;
                return;
            }

            int selected = FindModule(address);
            if (selected >= 0)
                registers[selected, index] = value;
        }

        private int FindModule(uint address)
        {
            // The RDRAM device address is determined by the RI multiplexed ID field.
            // Device IDs and address-select swaps determine the responding module.
            uint adr = (address & 0x3ff) | (((address >> 10) & 0x1ff) << 11) |
                (((address >> 10) & 0x1ff) << 20);
            for (int module = 0; module < ModuleCount; module++)
            {
                uint device = registers[module, 1];
                uint deviceId = ((device >> 26) & 0x3f) | (((device >> 23) & 1) << 6) |
                    (((device >> 8) & 0xff) << 7) | (((device >> 7) & 1) << 15);
                uint select = registers[module, 8];
                uint swap = ((select >> 25) & 0x7f) | (((select >> 15) & 1) << 7);
                uint id = (swap & ((adr >> 11) & 0x1ff)) |
                    (~swap & ((adr >> 20) & 0x1ff));
                if (deviceId == id)
                    return module;
            }
            return -1;
        }
    }
}
