using PX86.GBCEmulator.Memory;

namespace PX86.GBCEmulator.HWController
{
    public sealed partial class Timers
    {
        private readonly Bus bus;
        public ushort Divider;
        private int reloadDelay;
        private bool reloaded;
        private bool Input => (bus.Registers[7] & 4) != 0 &&
            (Divider & (1 << ((bus.Registers[7] & 3) switch { 0 => 9, 1 => 3, 2 => 5, _ => 7 }))) != 0;

        public Timers(Bus memory) { bus = memory; }

        public void Reset(bool useBIOS)
        {
            Divider = useBIOS ? (ushort)0 : bus.ColorHardware ? (ushort)0x1EA0 : (ushort)0xABCC;
            reloadDelay = 0;
            reloaded = false;
        }

        public void Tick()
        {
            reloaded = false;
            if (reloadDelay > 0 && --reloadDelay == 0)
            {
                bus.Registers[5] = bus.Registers[6];
                bus.InterruptFlags |= 4;
                reloaded = true;
            }
            bool old = Input;
            int apuBit = bus.DoubleSpeed ? 13 : 12;
            bool apuOld = (Divider & (1 << apuBit)) != 0;
            Divider++;
            if (old && !Input)
                Increment();
            if (apuOld && (Divider & (1 << apuBit)) == 0)
                bus.apu.ClockSequencer();
        }

        private void Increment()
        {
            if (reloadDelay != 0 || reloaded)
                return;
            if (++bus.Registers[5] == 0)
                reloadDelay = 4;
        }

        public void WriteDIV()
        {
            bool old = Input;
            bool apuOld = (Divider & (1 << (bus.DoubleSpeed ? 13 : 12))) != 0;
            Divider = 0;
            if (old) Increment();
            if (apuOld) bus.apu.ClockSequencer();
        }

        public void WriteTAC(byte value)
        {
            bool old = Input;
            bus.Registers[7] = (byte)(value & 7);
            if (old && !Input) Increment();
        }

        public void WriteTIMA(byte value)
        {
            if (reloaded) return;
            bus.Registers[5] = value;
            reloadDelay = 0;
        }

        public void WriteTMA(byte value)
        {
            bus.Registers[6] = value;
            if (reloaded) bus.Registers[5] = value;
        }
    }
}
