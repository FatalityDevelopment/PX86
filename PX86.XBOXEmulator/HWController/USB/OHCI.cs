namespace PX86.XBOXEmulator.HWController
{
    // MCPX OHCI 1.0a host controller. Register, root-hub and frame-list state
    // belong to the device; guest DMA uses the same physical memory path as IDE/APU.
    public sealed unsafe partial class OHCI
    {
        public const uint MMIO_SIZE = 0x1000;
        private readonly CPU.CPU cpu;
        private readonly PIC pic;
        private readonly PIC.IRQ irq;
        private readonly uint[] ports;
        private readonly uint descriptorDefault;
        private readonly USBDevice?[] rootDevices;
        private readonly int[] rootResets;
        private readonly USBDevice? daughterboard, controllerHub, controller;
        internal readonly XidController keyboard = new();
        // One controller (a hub with its XID pad) per front port; the keyboard's pad is front port 1.
        private readonly USBDevice[] padHubs = [];
        // Front ports 1-4 are hub/root ports 3, 4, 1, 2.
        private static readonly int[] FrontPortSlots = [2, 3, 0, 1];
        private byte revision = 0xB2;
        private int doneDelay = 7;
        public long CompletedTransfers { get; private set; }
        public long FailedTransfers { get; private set; }
        private uint failedEd, failedTd, failedEdFlags, failedTdFlags, failedCbp, failedEnd;
        private int failedCondition;
        private ulong failedSetup;
        private bool failedSetupValid;
        internal string ReadDebugState()
        {
            string state = $"OHCI {irq} control={control:X8} command={command:X8} irq={interrupts:X8}/{enabled:X8} frame={frame:X4} HCCA={hcca:X8} " +
                $"controlED={controlHead:X8}/{controlCurrent:X8} bulkED={bulkHead:X8}/{bulkCurrent:X8} periodicED={periodicCurrent:X8} done={doneHead:X8} DI={doneDelay} TD={CompletedTransfers} failed={FailedTransfers}\n" +
                $"  root ports {string.Join(" ", ports.Select((p, i) => $"{i + 1}:{p:X8}"))}";
            if (FailedTransfers != 0)
                state += $"\n  last failed ED={failedEd:X8} flags={failedEdFlags:X8} TD={failedTd:X8} flags={failedTdFlags:X8} CBP={failedCbp:X8} BE={failedEnd:X8} CC={failedCondition}" +
                    (failedSetupValid ? $" SETUP(bytes LE)={failedSetup:X16}" : string.Empty);
            if (daughterboard != null && revision == 0xB2) state += "\n  daughterboard " + daughterboard.ReadDebugState();
            if (controllerHub != null) state += "\n  pad hub " + controllerHub.ReadDebugState();
            if (controller != null) state += "\n  XID " + controller.ReadDebugState();
            return state;
        }
        public long ControllerReports => controller?.InputReports ?? 0;
        public int ControllerAddress => controller?.Address ?? 0;
        public int ControllerConfigured => controller?.Configured ?? 0;
        private uint control, command, interrupts, enabled, hcca, periodicCurrent,
            controlHead, controlCurrent, bulkHead, bulkCurrent, doneHead,
            interval, remainingToggle, periodicStart, lowSpeed, descriptorA, descriptorB, hubStatus;
        private ushort frame;
        // CPU clock is 2.2 GHz / 3; USB frame timing derives from a 12 MHz bit clock.
        private ulong phase;
        public string LastError { get; private set; } = string.Empty;
        internal OHCI(CPU.CPU cpu, PIC pic, int PCI_USB)
        {
            this.cpu = cpu; this.pic = pic;
            irq = PCI_USB == 0 ? PIC.IRQ.USB0 : PIC.IRQ.USB1;
            ports = new uint[PCI_USB == 0 ? 4 : 2];
            descriptorDefault = PCI_USB == 0 ? 0x01001204u : 0x01000202u;
            rootDevices = new USBDevice?[ports.Length]; rootResets = new int[ports.Length];
            if (PCI_USB == 0)
            {
                padHubs = new USBDevice[FrontPortSlots.Length];
                for (int front = 0; front < padHubs.Length; front++)
                {
                    USBDevice pad = front == 0 ? new USBDevice(keyboard) : new USBDevice(new XidController(front));
                    padHubs[front] = new USBDevice(3, false);
                    padHubs[front].Attach(0, pad);
                    if (front == 0) controller = pad;
                }
                controllerHub = padHubs[0];
                daughterboard = new USBDevice(4, true);
                daughterboard.Attach(2, controllerHub); // front port 1 = downstream port 3
            }
            Reset();
        }
        internal void Reset(byte hardwareRevision) { revision = hardwareRevision; Reset(); }
        public void Reset()
        {
            control = command = interrupts = enabled = hcca = periodicCurrent = controlHead = controlCurrent = 0;
            bulkHead = bulkCurrent = doneHead = periodicStart = descriptorB = hubStatus = remainingToggle = 0;
            interval = 0x2EDF; lowSpeed = 0x628; descriptorA = descriptorDefault;
            frame = 0; phase = 0; LastError = string.Empty;
            doneDelay = 7; CompletedTransfers = FailedTransfers = 0;
            failedEd = failedTd = failedEdFlags = failedTdFlags = failedCbp = failedEnd = 0;
            failedCondition = 0; failedSetup = 0; failedSetupValid = false;
            Array.Clear(rootDevices); Array.Clear(rootResets);
            if (controllerHub != null)
            {
                // Front port 1 holds the keyboard's pad; in Controllers mode each port with a host pad holds one.
                // The pads are plugged when the host controller resets (power-on or a guest reset).
                bool pads = XidController.Pads.Active;
                for (int front = 0; front < padHubs.Length; front++)
                {
                    bool plugged = pads ? XidController.Pads.Connected(front) : front == 0;
                    int slot = FrontPortSlots[front];
                    if (revision == 0xB2)
                    {
                        if (plugged) daughterboard!.Attach(slot, padHubs[front]);
                        else daughterboard!.Detach(slot);
                    }
                    else if (plugged) rootDevices[slot] = padHubs[front];
                }
                if (revision == 0xB2) rootDevices[0] = daughterboard;
            }
            for (int i=0;i<ports.Length;i++)
            {
                rootDevices[i]?.Reset();
                ports[i] = rootDevices[i] != null ? 0x10101u : 0x100u;
            }
            if (controllerHub != null) interrupts |= 0x40;
            pic.SetInterrupt(irq, false);
        }
        private void UpdateIRQ() => pic.SetInterrupt(irq, (enabled & 0x80000000) != 0 && (interrupts & enabled & 0x4000007F) != 0);
        public int Read(uint offset, int width, out uint value)
        {
            value = 0;
            if (width != 32 || (offset & 3) != 0) return -2;
            if (offset >= 0x54 && offset < 0x54 + ports.Length * 4) { value = ports[(offset - 0x54) / 4]; return 0; }
            switch (offset)
            {
                case 0x00: value = 0x10; break;
                case 0x04: value = control; break;
                case 0x08: value = command; break;
                case 0x0C: value = interrupts; break;
                case 0x10: case 0x14: value = enabled; break;
                case 0x18: value = hcca; break;
                case 0x1C: value = periodicCurrent; break;
                case 0x20: value = controlHead; break;
                case 0x24: value = controlCurrent; break;
                case 0x28: value = bulkHead; break;
                case 0x2C: value = bulkCurrent; break;
                case 0x30: value = doneHead; break;
                case 0x34: value = interval; break;
                case 0x38: value = remainingToggle | ((control & 0xC0) == 0x80 ? (uint)((((ulong)(interval & 0x3FFF) + 1) * 2200000000UL - phase) / 2200000000UL) & 0x3FFF : 0); break;
                case 0x3C: value = frame; break;
                case 0x40: value = periodicStart; break;
                case 0x44: value = lowSpeed; break;
                case 0x48: value = descriptorA; break;
                case 0x4C: value = descriptorB; break;
                case 0x50: value = hubStatus; break;
                default: return -2;
            }
            return 0;
        }
        public int Write(uint offset, int width, uint value)
        {
            if (width != 32 || (offset & 3) != 0) return -2;
            if (offset >= 0x54 && offset < 0x54 + ports.Length * 4)
            {
                int i = (int)((offset - 0x54) / 4);
                ref uint port = ref ports[i];
                port &= ~(value & 0x001F0000);
                if ((value & 1) != 0 && (port & 2) != 0) port = (port & ~2u) | 0x20000;
                if ((value & 2) != 0 && (port & 0x101) == 0x101) port |= 2;
                if ((value & 4) != 0 && (port & 2) != 0) port |= 4;
                if ((value & 8) != 0 && (port & 4) != 0) port = (port & ~4u) | 0x40000;
                if ((value & 0x10) != 0 && (port & 0x101) == 0x101)
                { port = (port & ~6u) | 0x10; rootResets[i] = 10; }
                if ((value & 0x100) != 0) port |= 0x100;
                if ((value & 0x200) != 0 && (descriptorA & 0x200) == 0)
                { port &= ~0x116u; rootResets[i]=0; rootDevices[i]?.Reset(); }
                if ((port & 0x1F0000) != 0) interrupts |= 0x40;
                UpdateIRQ(); return 0;
            }
            switch (offset)
            {
                case 0x00: case 0x1C: case 0x30: case 0x38: case 0x3C: return 0; // read-only
                case 0x04:
                    if ((control & 0xC0) != (value & 0xC0)) phase = 0;
                    control = value & 0x7FF; break;
                case 0x08:
                    if ((value & 1) != 0) { Reset(); control = 0xC0; return 0; }
                    command |= value & 6; // CLF/BLF
                    if ((value & 8) != 0) { control &= ~0x100u; interrupts |= 0x40000000; }
                    break;
                case 0x0C: interrupts &= ~(value & 0x4000007F); break;
                case 0x10: enabled |= value & 0xC000007F; break;
                case 0x14: enabled &= ~(value & 0xC000007F); break;
                case 0x18: hcca = value & 0xFFFFFF00; break;
                case 0x20: controlHead = value & ~15u; break;
                case 0x24: controlCurrent = value & ~15u; break;
                case 0x28: bulkHead = value & ~15u; break;
                case 0x2C: bulkCurrent = value & ~15u; break;
                case 0x34: interval = value & 0xFFFF3FFF; break;
                case 0x40: periodicStart = value & 0x3FFF; break;
                case 0x44: lowSpeed = value & 0xFFF; break;
                case 0x48: descriptorA = (value & 0xFF001B00) | (descriptorDefault & 0xFF); break;
                case 0x4C: descriptorB = value; break;
                case 0x50:
                    if ((value & 0x8000) != 0) hubStatus |= 0x8000;
                    if ((value & 0x80000000) != 0) hubStatus &= ~0x8000u;
                    break;
                default: return -2;
            }
            UpdateIRQ(); return 0;
        }
        public int Advance(int cycles, bool busMaster)
        {
            if ((control & 0xC0) != 0x80) return 0;
            phase += (ulong)(uint)cycles * 36000000UL;
            ulong period = ((ulong)(interval & 0x3FFF) + 1) * 2200000000UL;
            while (phase >= period)
            {
                phase -= period;
                remainingToggle = interval & 0x80000000;
                frame++;
                interrupts |= 4; // start of frame
                if ((frame & 0x7FFF) == 0) interrupts |= 0x20;
                for (int i=0;i<ports.Length;i++)
                {
                    if (rootResets[i] != 0 && --rootResets[i] == 0)
                    {
                        ports[i] &= ~0x10u;
                        if ((ports[i] & 0x101) == 0x101)
                        { rootDevices[i]?.Reset(); ports[i] |= 0x100002; interrupts |= 0x40; }
                    }
                    if ((ports[i] & 0x117) == 0x103) rootDevices[i]?.AdvanceFrame();
                }
                if (busMaster && RunFrame() < 0) return DMAError();
                UpdateIRQ();
            }
            return 0;
        }
        private int DMAError()
        {
            interrupts |= 0x10;
            UpdateIRQ();
            if (LastError.Length == 0) LastError = $"Xbox {irq} OHCI invalid DMA schedule.";
            return -2;
        }
    }
}
