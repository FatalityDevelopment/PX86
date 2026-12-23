using PX86.GBCEmulator.HWController;

namespace PX86.GBCEmulator.Memory
{
    public sealed unsafe partial class Bus : IDisposable
    {
        public readonly RAM ram = new();
        public readonly byte[] Registers = new byte[0x80];
        public readonly Cartridge cartridge;
        public readonly Timers timers;
        public readonly DMAC dmac;
        public readonly PPU ppu;
        public readonly APU apu;
        public readonly Controller controllers;
        public bool ColorHardware;
        public bool ColorMode, DoubleSpeed, BIOSMapped;
        public long Cycles, BaseCycles;
        public int SpeedSwitchCycles, SpeedSwitchPPUMode;
        public byte InterruptEnable, InterruptFlags;
        private int speedPhase, serialClock, serialBits;
        public Action<byte>? SerialOutput;
        public Func<bool, bool>? SerialExchange;
        public GameLink Link = GameConsole.Link;
        private bool serialAwaitReply, serialExternalPending, serialExternalFast;
        private byte serialPeerByte, serialExternalByte;
        private int serialRequestId, serialPendingRequestId;
        private bool serialRequestPending, serialPendingFast;
        private byte serialPendingByte;
        private int serialExternalRemaining;
        public bool InfraredInput;
        public Action<bool>? InfraredOutput;
        private byte serialOutgoing;

        public Bus(bool color)
        {
            ColorHardware = color;
            cartridge = new Cartridge(this);
            timers = new Timers(this);
            dmac = new DMAC(this);
            ppu = new PPU(this);
            apu = new APU(this);
            controllers = new Controller(this);
        }

        public void Reset(bool useBIOS = false)
        {
            new Span<byte>(ram.WRAM, RAM.SIZE_WRAM).Clear();
            new Span<byte>(ram.VRAM, RAM.SIZE_VRAM).Clear();
            new Span<byte>(ram.OAM, RAM.SIZE_OAM).Clear();
            new Span<byte>(ram.HRAM, RAM.SIZE_HRAM).Clear();
            new Span<byte>(ram.Palette, RAM.SIZE_Palette).Fill(0xFF);
            Array.Clear(Registers);
            ColorMode = ColorHardware && (cartridge.ColorSupported || useBIOS);
            DoubleSpeed = false;
            BIOSMapped = useBIOS;
            Cycles = BaseCycles = 0;
            speedPhase = serialClock = serialBits = 0;
            if (Link.Mode == GameLink.LinkMode.GameLink && Link.Connected)
            {
                if (serialAwaitReply) Link.CancelGB(serialRequestId);
                if (serialRequestPending) Link.ReplyGB(0xFF, serialPendingRequestId);
            }
            serialAwaitReply = serialExternalPending = serialExternalFast = false;
            serialRequestPending = false;
            serialExternalRemaining = 0;
            SpeedSwitchCycles = SpeedSwitchPPUMode = 0;
            InterruptEnable = 0;
            InterruptFlags = useBIOS ? (byte)0 : (byte)1;
            Registers[0] = 0x30;
            Registers[0x70] = 1;
            Registers[0x40] = useBIOS ? (byte)0 : (byte)0x91;
            Registers[0x47] = 0xFC;
            Registers[0x48] = Registers[0x49] = 0xFF;
            cartridge.ResetBanks();
            controllers.Reset();
            timers.Reset(useBIOS);
            dmac.Reset();
            apu.Reset(useBIOS);
            ppu.Reset();
        }

        public int LoadBIOS(string path)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length != (ColorHardware ? 0x900 : 0x100))
                    return -2;
                ram.BIOS = bytes;
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return -2;
            }
        }

        public byte Read_CPU(ushort address)
        {
            Advance(4);
            if (dmac.BlocksCPUAddress(address)) return 0xFF;
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Cpu(this, address, false, 0);
            return Read(address);
        }

        public void Write_CPU(ushort address, byte value)
        {
            Advance(4);
            if (dmac.BlocksCPUAddress(address) && address != 0xFF46) return;
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Cpu(this, address, true, value);
            Write(address, value);
        }

        // An opcode or operand fetch: not a data access, so no memory watch.
        public byte Fetch_CPU(ushort address)
        {
            Advance(4);
            return dmac.BlocksCPUAddress(address) ? (byte)0xFF : Read(address);
        }

        public byte Read(ushort address, bool dma = false)
        {
            if (BIOSMapped && (address < 0x100 || (ColorHardware && address >= 0x200 && address < 0x900))
                && address < ram.BIOS.Length)
                return ram.BIOS[address];
            if (address < 0x8000)
                return cartridge.ReadROM(address);
            if (address < 0xA000)
                return !dma && ppu.Mode == 3 ? (byte)0xFF
                    : ram.VRAM[(address & 0x1FFF) | (ColorMode ? (Registers[0x4F] & 1) << 13 : 0)];
            if (address < 0xC000)
                return cartridge.ReadRAM(address);
            if (address < 0xFE00)
            {
                int bank = ColorMode ? Math.Max(1, Registers[0x70] & 7) : 1;
                int offset = address & 0x1FFF;
                return ram.WRAM[offset < 0x1000 ? offset : bank * 0x1000 + (offset & 0xFFF)];
            }
            if (address < 0xFEA0)
                return !dma && (ppu.Mode >= 2 || dmac.OAMActive) ? (byte)0xFF : ram.OAM[address - 0xFE00];
            if (address < 0xFF00)
                return 0xFF;
            if (address < 0xFF80)
                return ReadRegister(address & 0x7F);
            if (address < 0xFFFF)
                return ram.HRAM[address - 0xFF80];
            return InterruptEnable;
        }

        public void Write(ushort address, byte value)
        {
            if (address < 0x8000)
                cartridge.WriteControl(address, value);
            else if (address < 0xA000)
            {
                if (ppu.Mode == 3)
                    return;
                int offset = (address & 0x1FFF) | (ColorMode ? (Registers[0x4F] & 1) << 13 : 0);
                ram.VRAM[offset] = value;
                ppu.RecordWrite(offset, value);
            }
            else if (address < 0xC000)
                cartridge.WriteRAM(address, value);
            else if (address < 0xFE00)
            {
                int bank = ColorMode ? Math.Max(1, Registers[0x70] & 7) : 1;
                int offset = address & 0x1FFF;
                ram.WRAM[offset < 0x1000 ? offset : bank * 0x1000 + (offset & 0xFFF)] = value;
            }
            else if (address < 0xFEA0)
            {
                if (ppu.Mode >= 2 || dmac.OAMActive)
                    return;
                ram.OAM[address - 0xFE00] = value;
                ppu.RecordWrite(0x4000 + address - 0xFE00, value);
            }
            else if (address < 0xFF00) { }
            else if (address < 0xFF80)
                WriteRegister(address & 0x7F, value);
            else if (address < 0xFFFF)
                ram.HRAM[address - 0xFF80] = value;
            else
                InterruptEnable = value;
        }

        public void Advance(int cycles)
        {
            controllers.CheckEdge();
            if (Link.Mode == GameLink.LinkMode.GameLink && Link.Connected)
                PumpSerialLink();
            else
            {
                if (serialAwaitReply)
                {
                    serialAwaitReply = false;
                    serialPeerByte = 0xFF;
                }
                serialExternalPending = serialRequestPending = false;
            }
            for (int i = 0; i < cycles; i++)
            {
                Cycles++;
                if (SpeedSwitchCycles > 0)
                {
                    // KEY1's settling interval stops the CPU clock domain and
                    // DIV-driven frame sequencer; video and oscillators continue.
                    SpeedSwitchCycles--;
                    if (DoubleSpeed && (speedPhase ^= 1) != 0)
                        continue;
                    BaseCycles++;
                    ppu.Tick();
                    apu.Tick();
                    cartridge.Tick();
                    continue;
                }
                timers.Tick();
                dmac.TickCPU();
                if ((Registers[2] & 0x80) != 0 &&
                    ((Registers[2] & 1) != 0 || serialExternalPending))
                {
                    int period = (Registers[2] & 1) == 0
                        ? serialExternalFast ? 16 : 512
                        : ColorMode && (Registers[2] & 2) != 0 ? 16 : 512;
                    if (++serialClock >= period)
                    {
                        serialClock = 0;
                        if ((Registers[2] & 1) != 0)
                        {
                            if (!serialAwaitReply)
                            {
                                bool outgoing = (Registers[1] & 0x80) != 0;
                                bool incoming = Link.Mode == GameLink.LinkMode.Printer
                                    ? Link.PrinterBit(outgoing)
                                    : Link.Connected
                                        ? (serialPeerByte & (0x80 >> serialBits)) != 0
                                        : SerialExchange?.Invoke(outgoing) ?? true;
                                Registers[1] = (byte)((Registers[1] << 1) | (incoming ? 1 : 0));
                                if (++serialBits == 8)
                                {
                                    Registers[2] &= 0x7F;
                                    InterruptFlags |= 8;
                                    SerialOutput?.Invoke(serialOutgoing);
                                }
                            }
                        }
                        else
                        {
                            ClockSerial((serialExternalByte & 0x80) != 0);
                            serialExternalByte <<= 1;
                            if (--serialExternalRemaining <= 0) serialExternalPending = false;
                        }
                    }
                }
                if (DoubleSpeed && (speedPhase ^= 1) != 0)
                    continue;
                BaseCycles++;
                ppu.Tick();
                apu.Tick();
                dmac.TickVideo();
                cartridge.Tick();
            }
        }

        // The TCP peer may be several guest instructions ahead or behind us.
        // Do not replace a real pending link byte with 0xFF just because the
        // receiver has not yet armed SC when the request reaches this console.
        private void PumpSerialLink()
        {
            while (Link.PeekGBEvent(out bool cancel) && (cancel || !serialRequestPending))
            {
                if (!Link.ReceiveGBEvent(out byte request, out bool fast, out cancel, out int requestSerial))
                    break;
                if (cancel)
                {
                    if (serialRequestPending && requestSerial == serialPendingRequestId)
                        serialRequestPending = false;
                }
                else
                {
                    serialPendingByte = request;
                    serialPendingFast = fast;
                    serialPendingRequestId = requestSerial;
                    serialRequestPending = true;
                }
            }

            // A connected peer is a real serial endpoint, not a disconnected
            // high data line. Defer the reply until its external-clock port is
            // ready, preserving the original outgoing byte for this exchange.
            if (serialRequestPending && (Registers[2] & 0x81) == 0x80 && !serialExternalPending)
            {
                Link.ReplyGB(Registers[1], serialPendingRequestId);
                serialExternalByte = serialPendingByte;
                serialExternalRemaining = 8;
                serialExternalPending = true;
                serialExternalFast = serialPendingFast;
                serialClock = 0;
                serialRequestPending = false;
            }

            // The master consumes only the response for its own current SC
            // start. Old replies from aborted transfers cannot inject bytes.
            while (Link.ReceiveGBResponse(out byte reply, out int replySerial))
            {
                if (serialAwaitReply && replySerial == serialRequestId)
                {
                    serialPeerByte = reply;
                    serialAwaitReply = false;
                }
            }
        }

        // One externally supplied serial clock edge. The returned bit is the
        // output pin before shifting, so connected consoles exchange simultaneously.
        public bool ClockSerial(bool incoming)
        {
            bool outgoing = (Registers[2] & 0x80) == 0 || (Registers[1] & 0x80) != 0;
            if ((Registers[2] & 0x81) != 0x80)
                return outgoing;

            Registers[1] = (byte)((Registers[1] << 1) | (incoming ? 1 : 0));
            if (++serialBits == 8)
            {
                Registers[2] &= 0x7F;
                InterruptFlags |= 8;
                SerialOutput?.Invoke(serialOutgoing);
            }
            return outgoing;
        }
        public void Dispose() { }
    }
}
