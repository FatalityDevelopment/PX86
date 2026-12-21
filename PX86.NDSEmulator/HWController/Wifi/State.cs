namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Wifi
    {
        private readonly CPUIO cpuio;
        private readonly ushort[] registers = new ushort[0x800];
        private readonly byte[] baseband = new byte[0x69];
        private readonly uint[] rf = new uint[0x40];
        private bool powered, lite, irq;
        private int rfType, bbCycles, rfCycles;
        private ushort bbCommand;
        private uint rfCommand;
        private ulong counter, compare;
        private long clockRemainder;
        private ushort random;

        public Wifi(CPUIO cpuio) { this.cpuio = cpuio; }

        public void Reset(byte[] firmware)
        {
            Array.Clear(registers);
            Array.Clear(baseband);
            Array.Clear(rf);
            new Span<byte>(Memory.RAM.WifiRAM, Memory.RAM.SIZE_WIFI_RAM).Clear();
            powered = irq = false;
            lite = firmware.Length > 0x40 && firmware[0x1D] == 0x20;
            rfType = firmware.Length > 0x40 ? firmware[0x40] : 2;
            registers[0] = lite ? (ushort)0xC340 : (ushort)0x1440;
            registers[0x36 / 2] = 1;
            registers[0x3C / 2] = 0x200;
            registers[0x34 / 2] = 2;
            registers[0x19C / 2] = 0x46;
            registers[0x214 / 2] = 9;
            registers[0xDA / 2] = 0x0602;
            for (int i = 0; i < 3; i++)
                registers[0x18 / 2 + i] = registers[0x20 / 2 + i] = 0xFFFF;
            baseband[0] = 0x6D;
            baseband[0x5D] = 1;
            baseband[0x64] = 0xFF;
            random = 1;
            bbCycles = rfCycles = 0;
            counter = compare = 0;
            clockRemainder = 0;
        }

        public void SetPower(bool enabled)
        {
            powered = enabled;
            if (!enabled) { bbCycles = rfCycles = 0; irq = false; }
            else UpdateIRQ();
        }

        private void UpdateIRQ()
        {
            bool next = powered && (registers[0x10 / 2] & registers[0x12 / 2]) != 0;
            if (next && !irq) cpuio.Request(24);
            irq = next;
        }

        private void SetIRQ(int bit)
        {
            registers[0x10 / 2] |= (ushort)(1 << bit);
            UpdateIRQ();
        }

        private void SetRadioPower(bool enabled)
        {
            bool previous = (registers[0x3C / 2] & 0x200) == 0;
            registers[0x3C / 2] = (ushort)(enabled ? 0 : 0x200);
            registers[0x34 / 2] = (ushort)(enabled ? 0 : 2);
            registers[0x214 / 2] = (ushort)(enabled ? 1 : 9);
            registers[0x19C / 2] = (ushort)(enabled ? 0x84 : 0x46);
            if (!enabled) registers[0xB0 / 2] = 0;
            if (enabled && !previous) SetIRQ(11);
        }
    }
}
