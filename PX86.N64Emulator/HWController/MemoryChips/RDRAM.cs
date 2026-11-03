namespace PX86.N64Emulator.HWController
{
    // RDRAM chip registers (0x03F00000-0x03FFFFFF), separate from the RI controller.
    // Two 2 MiB modules are standard; the Expansion Pak adds two more.
    public sealed unsafe partial class RDRAM
    {
        private const int MaximumModules = 4;
        private static int ModuleCount => (int)(Memory.RAM.InstalledRDRAMSize / 0x200000);
        private const int RegisterCount = 10;
        private readonly uint[,] registers = new uint[MaximumModules, RegisterCount];
        public bool CalibrationPending { get; private set; }

        // The six current-control bits are interleaved in the RDRAM MODE register.
        // The IPL3 training loop searches for a stable read window. The analog
        // response is approximated here: early settings fail, settled ones read.
        private static uint CurrentControl(uint mode)
        {
            uint value = mode ^ 0xC0C0C0C0;
            return ((value & 0x00000040) >> 6) | ((value & 0x00004000) >> 13) |
                ((value & 0x00400000) >> 20) | ((value & 0x00000080) >> 4) |
                ((value & 0x00008000) >> 11) | ((value & 0x00800000) >> 18);
        }

        private void UpdateCalibration()
        {
            CalibrationPending = false;
            for (int module = 0; module < ModuleCount; module++)
            {
                if (CurrentControl(registers[module, 3]) < 16)
                {
                    CalibrationPending = true;
                    return;
                }
            }
        }

        public ulong ReadData(uint address, int bits)
        {
            int module = (int)(address >> 21);
            if (module >= ModuleCount || CurrentControl(registers[module, 3]) < 16)
                return 0;

            byte* memory = Memory.RAM.RDRAMPtr + address;
            uint lane = address & 3;
            return bits switch
            {
                8 => *(memory + ((int)(lane ^ 3) - (int)lane)),
                16 => *(ushort*)(memory + ((int)(lane ^ 2) - (int)lane)),
                32 => *(uint*)memory,
                64 => ((ulong)*(uint*)memory << 32) | *(uint*)(memory + 4),
                _ => 0
            };
        }

        public void WriteData(uint address, ulong value, int bits)
        {
            byte* memory = Memory.RAM.RDRAMPtr + address;
            uint lane = address & 3;
            switch (bits)
            {
                case 8:
                    *(memory + ((int)(lane ^ 3) - (int)lane)) = (byte)value;
                    break;
                case 16:
                    *(ushort*)(memory + ((int)(lane ^ 2) - (int)lane)) = (ushort)value;
                    break;
                case 32:
                    *(uint*)memory = (uint)value;
                    break;
                case 64:
                    *(uint*)memory = (uint)(value >> 32);
                    *(uint*)(memory + 4) = (uint)value;
                    break;
            }
        }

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
            UpdateCalibration();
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
                if (index == 3)
                    UpdateCalibration();
                return;
            }

            int selected = FindModule(address);
            if (selected >= 0)
            {
                registers[selected, index] = value;
                if (index == 3)
                    UpdateCalibration();
            }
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
