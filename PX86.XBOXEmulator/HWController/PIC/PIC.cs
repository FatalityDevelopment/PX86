using System.Numerics;

namespace PX86.XBOXEmulator.HWController
{
    // MCPX dual 8259 register banks. Interrupt acknowledgement and CPU delivery
    // are separate from programming these registers.
    public sealed unsafe partial class PIC
    {
        public struct Controller
        {
            public byte Request, InService, Mask, Vector, Cascade, ICW1, ICW4, InitStep, Priority, Level;
            public bool ReadISR, SpecialMask, RotateAuto, Poll;
            public byte Pins;
        }
        public Controller Master, Slave;
        private CPU.CPU.RuntimeState* cpuState;
        internal void Bind(CPU.CPU.RuntimeState* state)
        {
            cpuState = state;
            if (state != null) state->PendingIRQ = InterruptVector(false) >= 0 ? 1 : 0;
        }
        internal readonly ulong[] DeliveredInterrupts = new ulong[16];
        private ushort legacyPins, routedPins;
        public enum IRQ { GPU, LPC, SMBus, APU, AC97, USB0, USB1 }
        private readonly byte[] routes = new byte[7];
        private readonly byte[] sources = new byte[16];
        private byte assertedSources;

        public bool InterruptAsserted(IRQ source) => (assertedSources & (1 << (int)source)) != 0;
        public void SetInterrupt(IRQ source, bool asserted)
        {
            int index = (int)source;
            byte bit = (byte)(1 << index);
            if (((assertedSources & bit) != 0) == asserted) return;
            if (asserted) assertedSources |= bit;
            else assertedSources &= (byte)~bit;
            int irq = routes[index];
            if (irq == 0 || irq >= 16) return;
            if (asserted) sources[irq] |= bit;
            else sources[irq] &= (byte)~bit;
            SetIRQ(irq, sources[irq] != 0, true);
        }
        public void SetRoute(IRQ source, byte irq)
        {
            int index = (int)source;
            byte old = routes[index];
            if (old == irq) return;
            routes[index] = irq;
            byte bit = (byte)(1 << index);
            if ((assertedSources & bit) == 0) return;
            if (old > 0 && old < 16)
            {
                sources[old] &= (byte)~bit;
                SetIRQ(old, sources[old] != 0, true);
            }
            if (irq > 0 && irq < 16)
            {
                sources[irq] |= bit;
                SetIRQ(irq, true, true);
            }
        }
        public void Reset()
        {
            Master = default; Slave = default;
            legacyPins = routedPins = 0;
            assertedSources = 0; Array.Clear(routes); Array.Clear(sources);
            Array.Clear(DeliveredInterrupts);
            Master.Mask = Slave.Mask = 255;
            Master.Vector = 8; Slave.Vector = 0x70;
            if (cpuState != null) cpuState->PendingIRQ = 0;
        }
        public void SetIRQ(int irq, bool asserted, bool routed = false)
        {
            ushort pin = (ushort)(1 << irq);
            // Independent sources may share the same PIC input. Clearing one
            // source must not deassert a line driven by the other source.
            ref ushort pins = ref (routed ? ref routedPins : ref legacyPins);
            if (asserted) pins |= pin;
            else pins &= (ushort)~pin;
            asserted = ((legacyPins | routedPins) & pin) != 0;
            ref Controller c = ref (irq < 8 ? ref Master : ref Slave);
            byte bit = (byte)(1 << (irq & 7));
            if (asserted)
            {
                if ((c.Pins & bit) == 0 || (c.Level & bit) != 0) c.Request |= bit;
                c.Pins |= bit;
            }
            else
            {
                c.Pins &= (byte)~bit;
                if ((c.Level & bit) != 0) c.Request &= (byte)~bit;
            }
            if (cpuState != null) cpuState->PendingIRQ = InterruptVector(false) >= 0 ? 1 : 0;
        }
        private static int Pending(in Controller c)
        {
            int requests = c.Request & ~c.Mask;
            int service = c.InService & (c.SpecialMask ? ~c.Mask : 255);
            // Resolve the first pending OR in-service line in rotating
            // priority order without scanning eight lines per controller.
            int events = requests | service;
            if (events == 0) return -1;
            int priority = c.Priority & 7;
            uint rotated = (uint)((events >> priority | events << (8 - priority)) & 255);
            int line = (BitOperations.TrailingZeroCount(rotated) + priority) & 7;
            return (service & (1 << line)) != 0 ? -1 : line;
        }
        private static void Acknowledge(ref Controller c, int line)
        {
            byte bit = (byte)(1 << line);
            if ((c.Level & bit & c.Pins) == 0) c.Request &= (byte)~bit;
            if ((c.ICW4 & 2) == 0) c.InService |= bit;
            else if (c.RotateAuto) c.Priority = (byte)((line + 1) & 7);
        }
        public int InterruptVector(bool acknowledge)
        {
            int slave = Pending(Slave);
            if (slave >= 0) Master.Request |= 4;
            else Master.Request &= 0xFB;
            int master = Pending(Master);
            if (master < 0) return -1;
            if (acknowledge) Acknowledge(ref Master, master);
            if (master != 2)
            {
                if (acknowledge) DeliveredInterrupts[master]++;
                return Master.Vector + master;
            }
            if (slave < 0) return Slave.Vector + 7;
            if (acknowledge)
            {
                Acknowledge(ref Slave, slave);
                DeliveredInterrupts[slave + 8]++;
            }
            return Slave.Vector + slave;
        }
        public int Read(ushort port, int width, out uint value)
        {
            value = 0;
            switch (port)
            {
                case 0x4D0 when width == 8: value = Master.Level; return 0;
                case 0x4D1 when width == 8: value = Slave.Level; return 0;
                case 0x20 or 0x21 or 0xA0 or 0xA1 when width == 8:
                {
                    if (port == 0x20) InterruptVector(false);
                    ref Controller c = ref (port < 0xA0 ? ref Master : ref Slave);
                    if ((port & 1) == 0 && c.Poll)
                    {
                        c.Poll = false;
                        int irq = Pending(c);
                        if (irq >= 0) { Acknowledge(ref c, irq); value = (uint)(0x80 | irq); }
                        if (cpuState != null) cpuState->PendingIRQ = InterruptVector(false) >= 0 ? 1 : 0;
                        return 0;
                    }
                    value = (port & 1) != 0 ? c.Mask : c.ReadISR ? c.InService : c.Request;
                    return 0;
                }
                default: return -2;
            }
        }
        public int Write(ushort port, int width, uint value)
        {
            switch (port)
            {
                case 0x4D0 when width == 8: Master.Level = (byte)(value & 0xF8); goto Publish;
                case 0x4D1 when width == 8: Slave.Level = (byte)(value & 0xDE); goto Publish;
                case 0x20 or 0x21 or 0xA0 or 0xA1 when width == 8:
                {
                    ref Controller c = ref (port < 0xA0 ? ref Master : ref Slave);
                    switch (port & 1)
                    {
                        case 1:
                            switch (c.InitStep)
                            {
                                case 0: c.Mask = (byte)value; break;
                                case 2: c.Vector = (byte)(value & 0xF8); c.InitStep = (byte)((c.ICW1 & 2) == 0 ? 3 : (c.ICW1 & 1) != 0 ? 4 : 0); break;
                                case 3: c.Cascade = (byte)value; c.InitStep = (byte)((c.ICW1 & 1) != 0 ? 4 : 0); break;
                                case 4: c.ICW4 = (byte)value; c.InitStep = 0; break;
                            }
                            goto Publish;
                        default:
                            switch (value & 0x18)
                            {
                                case 0x10: case 0x18:
                                    c.ICW1 = (byte)value; c.InitStep = 2; c.Mask = c.Request = c.InService = c.Priority = c.ICW4 = 0;
                                    c.ReadISR = c.SpecialMask = c.RotateAuto = c.Poll = false; goto Publish;
                                case 0x08:
                                    if ((value & 4) != 0) c.Poll = true;
                                    if ((value & 2) != 0) c.ReadISR = (value & 1) != 0;
                                    if ((value & 0x40) != 0) c.SpecialMask = (value & 0x20) != 0;
                                    goto Publish;
                                default:
                                {
                                    int line = (int)(value & 7);
                                    switch (value & 0xE0)
                                    {
                                        case 0: c.RotateAuto = false; goto Publish;
                                        case 0x80: c.RotateAuto = true; goto Publish;
                                        case 0xC0: c.Priority = (byte)((line + 1) & 7); goto Publish;
                                        case 0x20: case 0xA0:
                                            for (int i = 0; i < 8; i++)
                                            {
                                                line = (c.Priority + i) & 7;
                                                if ((c.InService & (1 << line)) != 0) break;
                                            }
                                            if ((c.InService & (1 << line)) == 0) goto Publish;
                                            break;
                                        case 0x60: case 0xE0: break;
                                        default: goto Publish;
                                    }
                                    c.InService &= (byte)~(1 << line);
                                    if ((value & 0x80) != 0) c.Priority = (byte)((line + 1) & 7);
                                    goto Publish;
                                }
                            }
                    }
                }
                default: return -2;
            }
        Publish:
            if (cpuState != null) cpuState->PendingIRQ = InterruptVector(false) >= 0 ? 1 : 0;
            return 0;
        }
    }
}
