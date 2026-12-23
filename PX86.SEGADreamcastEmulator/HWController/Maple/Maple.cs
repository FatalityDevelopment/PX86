using PX86;
using PX86.Input;
using ConsoleSettings = PX86.Menus.ConsoleSettings.SEGADreamcast;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // Maple bus DMA engine and the standard controllers on ports A-D.
    public sealed unsafe partial class Maple
    {
        private readonly HWController hw;
        private uint mdstar, mdtsel, mden, mdst, msys, mshtcl, mdapro, mmsel;
        private uint mtxdad, mrxdad, mrxdbd;
        private ulong dmaDue
        {
            get => hw.events.DueAt(HardwareEvent.MapleDmaEnd);
            set => hw.events.Schedule(HardwareEvent.MapleDmaEnd, value);
        }
        // Metrics (not machine state).
        internal long DmaCount;

        // Host pads in Controllers mode; the keyboard drives port A otherwise.
        internal static readonly ControllerPorts Pads = new(ConsoleSettings.Console, ConsoleSettings.Pad);
        // Active-low controller bits for each layout control (sticks/triggers are analog).
        private static readonly uint[] PadBits = [0x0004, 0x0002, 0x0400, 0x0200, 0x0008, 0x0010, 0x0020, 0x0040, 0x0080, 0, 0, 0, 0, 0, 0];
        private const int StickUp = 9, StickDown = 10, StickLeft = 11, StickRight = 12, TriggerL = 13, TriggerR = 14;

        public readonly MapleKeyboard keyboard = new();

        public Maple(HWController hw)
        {
            this.hw = hw;
            hw.events.Register(HardwareEvent.MapleDmaEnd, DmaEnd);
        }

        public void Reset()
        {
            mdstar = mdtsel = mden = mdst = msys = mshtcl = mdapro = mmsel = 0;
            mtxdad = mrxdad = mrxdbd = 0;
            dmaDue = ulong.MaxValue;
            keyboard.LoadBindings();
        }

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 32)
            {
                int narrow = Read(address & ~3u, 32, out uint word);
                value = (word >> (int)((address & 3u) * 8)) & (bits == 16 ? 0xFFFFu : 0xFFu);
                return narrow;
            }
            switch (address)
            {
                case 0x005F6C04: value = mdstar; return 0;
                case 0x005F6C10: value = mdtsel; return 0;
                case 0x005F6C14: value = mden; return 0;
                case 0x005F6C18: value = mdst; return 0;
                case 0x005F6C80: value = msys; return 0;
                case 0x005F6C84: value = 0; return 0;
                case 0x005F6C88: value = mshtcl; return 0;
                case 0x005F6C8C: value = mdapro; return 0;
                case 0x005F6CE8: value = mmsel; return 0;
                case 0x005F6CF4: value = mtxdad; return 0;
                case 0x005F6CF8: value = mrxdad; return 0;
                case 0x005F6CFC: value = mrxdbd; return 0;
            }
            return hw.Fail($"Maple read {address:X8} ({bits}-bit) is not a Maple register.");
        }

        public int Write(uint address, int bits, uint value)
        {
            if (bits != 32)
            {
                uint shift = (address & 3u) * 8, lanes = (bits == 16 ? 0xFFFFu : 0xFFu) << (int)shift;
                int current = Read(address & ~3u, 32, out uint word);
                if (current < 0) return current;
                return Write(address & ~3u, 32, (word & ~lanes) | ((value << (int)shift) & lanes));
            }
            switch (address)
            {
                case 0x005F6C04: mdstar = value & 0x1FFFFFE0u; return 0;
                case 0x005F6C10: mdtsel = value & 1u; return 0;
                case 0x005F6C14: mden = value & 1u; return 0;
                case 0x005F6C18:
                    if ((value & 1u) == 0) return 0;
                    if (mden == 0 || mdst != 0) return 0;
                    if (mdtsel != 0) return 0; // V-blank triggered: starts at the next V-blank
                    return Start();
                case 0x005F6C80: msys = value; return 0;
                case 0x005F6C88: mshtcl = value & 1u; return 0;
                case 0x005F6C8C:
                    if ((value >> 16) == 0x6155u) mdapro = value & 0x7F7Fu;
                    return 0;
                case 0x005F6CE8: mmsel = value & 1u; return 0;
            }
            return hw.Fail($"Maple write {address:X8} ({bits}-bit) is not a Maple register.");
        }

        internal void VBlank()
        {
            SeatVmus();
            if (mden != 0 && mdtsel != 0 && mdst == 0)
            {
                int result = Start();
                if (result < 0) hw.Fail("Maple V-blank DMA failed: " + hw.Error);
            }
        }


        // Walk the command table, answer each frame, finish after the bus time.
        private int Start()
        {
            mdst = 1;
            SamplePads();
            uint address = mdstar;
            ulong bytes = 0;
            for (int guard = 0; guard < 256; guard++)
            {
                if (hw.sh4.tlb.Bus_Read(0xA0000000u | address, 32, out uint instruction) < 0) return hw.Fail($"Maple command table read at {address:X8} failed.");
                uint pattern = (instruction >> 8) & 7;
                bool last = (instruction & 0x80000000u) != 0;
                if (pattern != 0)
                {
                    // One instruction word, no frame: 2 light-gun mode (no gun is attached,
                    // so no H/V position latches), 3 bus reset, 4 return from light-gun mode,
                    // 7 NOP; 1, 5 and 6 are reserved and do nothing.
                    address += 4;
                }
                else
                {
                    if (hw.sh4.tlb.Bus_Read(0xA0000000u | address + 4, 32, out uint receive) < 0) return hw.Fail("Maple receive address read failed.");
                    receive &= 0x1FFFFFE0u;
                    int words = (int)(instruction & 0xFF) + 1;
                    int port = (int)((instruction >> 16) & 3);
                    if (hw.sh4.tlb.Bus_Read(0xA0000000u | address + 8, 32, out uint header) < 0) return hw.Fail("Maple frame read failed.");
                    int result = Transfer(port, header, address + 12, words - 1, receive, out int replyWords);
                    if (result < 0) return result;
                    mtxdad = address;
                    mrxdad = receive;
                    bytes += (ulong)(words + replyWords) * 4;
                    address += 8 + (uint)words * 4;
                }
                if (last) break;
            }
            // 2 Mbit/s bus: 800 SH4 clocks per byte.
            dmaDue = hw.sh4.runState->Cycle + Math.Max(1000UL, bytes * 800);
            return 0;
        }

        // DMA end interrupt once the bus time has elapsed.
        private void DmaEnd(ulong due)
        {
            DmaCount++;
            mdst = 0;
            hw.holly.istnrm |= 1u << Holly.IRQ_MAPLE_DMA;
            hw.holly.UpdateIRL();
        }

        //================================================================ Devices
        private const uint FT_CONTROLLER = 0x01000000u; // big-endian 0x00000001
        private uint[] padButtons = new uint[4];
        private byte[] padStickX = new byte[4], padStickY = new byte[4], padL = new byte[4], padR = new byte[4];
        private bool[] padConnected = new bool[4];
        // Controls a debugger holds (CDP Input), in Grpc.Controls order: bit i of InjectedMask
        // overrides control i with InjectedValues (buttons 0/255; stick 0..255, 128 centred).
        internal readonly uint[] InjectedMask = new uint[4];
        internal readonly byte[,] InjectedValues = new byte[4, 13];

        // The pad state a port reports now, in Grpc.Controls order.
        internal bool ReadPad(int port, Span<byte> values)
        {
            if ((uint)port >= 4 || !padConnected[port]) return false;
            for (int i = 0; i < 9; i++) values[i] = (padButtons[port] & PadBits[i]) == 0 ? (byte)255 : (byte)0;
            values[9] = padStickX[port]; values[10] = padStickY[port]; values[11] = padL[port]; values[12] = padR[port];
            return true;
        }

        private void SamplePads()
        {
            SampleHostPads();
            for (int port = 0; port < 4; port++)
            {
                uint mask = InjectedMask[port];
                if (mask == 0 || !padConnected[port]) continue;
                for (int i = 0; i < 9; i++)
                    if ((mask & (1u << i)) != 0)
                        padButtons[port] = InjectedValues[port, i] != 0 ? padButtons[port] & ~PadBits[i] : padButtons[port] | PadBits[i];
                if ((mask & (1u << 9)) != 0) padStickX[port] = InjectedValues[port, 9];
                if ((mask & (1u << 10)) != 0) padStickY[port] = InjectedValues[port, 10];
                if ((mask & (1u << 11)) != 0) padL[port] = InjectedValues[port, 11];
                if ((mask & (1u << 12)) != 0) padR[port] = InjectedValues[port, 12];
            }
        }

        private void SampleHostPads()
        {
            if (Pads.Active)
            {
                Pads.Poll();
                for (int port = 0; port < 4; port++)
                {
                    padConnected[port] = Pads.Connected(port);
                    if (!padConnected[port]) continue;
                    padButtons[port] = 0xFFFFu & ~Pads.Buttons(port, PadBits);
                    padStickX[port] = Pads.AxisByte(port, StickLeft, StickRight);
                    padStickY[port] = Pads.AxisByte(port, StickUp, StickDown);
                    padL[port] = Pads.LevelByte(port, TriggerL);
                    padR[port] = Pads.LevelByte(port, TriggerR);
                }
                return;
            }
            keyboard.Sample(out uint buttons, out byte x, out byte y, out byte l, out byte r);
            padConnected[0] = true;
            padButtons[0] = 0xFFFFu & ~buttons;
            padStickX[0] = x; padStickY[0] = y; padL[0] = l; padR[0] = r;
            for (int port = 1; port < 4; port++) padConnected[port] = false;
        }

        private int Transfer(int port, uint header, uint data, int dataWords, uint receive, out int replyWords)
        {
            uint command = header & 0xFF;
            uint recipient = (header >> 8) & 0xFF;
            uint sender = (header >> 16) & 0xFF;
            replyWords = 1;
            // The controller (0x20) and a VMU in its first expansion slot (0x01).
            uint unit = recipient & 0x3Fu;
            bool vmu = unit == 0x01u && VmuPresent[port];
            if (!padConnected[port] || (unit != 0x20u && !vmu))
                return hw.sh4.tlb.Bus_Write(0xA0000000u | receive, 32, 0xFFFFFFFFu) < 0 ? hw.Fail("Maple reply write failed.") : 0;
            Span<uint> payload = stackalloc uint[160];
            uint reply;
            int length;
            uint device;
            if (vmu)
            {
                device = (uint)port << 6 | 0x01u;
                lock (vmuLock)
                {
                    int result = VmuTransfer(port, command, data, dataWords, payload, out reply, out length);
                    if (result < 0) return result;
                }
            }
            else
            {
            // The main unit's address reports the expansion units attached to it.
            device = (uint)port << 6 | 0x20u | (VmuPresent[port] ? 1u : 0u);
            switch (command)
            {
                case 0x01: // Device request -> device status
                {
                    reply = 0x05;
                    length = 28;
                    Span<byte> bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(payload);
                    bytes[..112].Clear();
                    // Function type and its capability word (big-endian on the bus).
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes, FT_CONTROLLER);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], 0x000F06FEu);
                    bytes[16] = 0xFF; // destination code: all regions
                    bytes[17] = 0x00; // connection direction
                    const string productName = "Dreamcast Controller";
                    const string license = "Produced By or Under License From SEGA ENTERPRISES,LTD.";
                    bytes.Slice(18, 30).Fill((byte)' ');
                    for (int k = 0; k < productName.Length && k < 30; k++) bytes[18 + k] = (byte)productName[k];
                    bytes.Slice(48, 60).Fill((byte)' ');
                    for (int k = 0; k < license.Length && k < 60; k++) bytes[48 + k] = (byte)license[k];
                    bytes[108] = 0xAE; bytes[109] = 0x01; // standby current 43.0 mA
                    bytes[110] = 0xF4; bytes[111] = 0x01; // maximum current 50.0 mA
                    break;
                }
                case 0x03: // Reset
                case 0x04: // Shutdown
                    reply = 0x07;
                    length = 0;
                    break;
                case 0x09: // Get condition
                    if (dataWords < 1 || hw.sh4.tlb.Bus_Read(0xA0000000u | data, 32, out uint function) < 0 || function != FT_CONTROLLER)
                    {
                        reply = 0xFE; // function not supported
                        length = 0;
                        break;
                    }
                    reply = 0x08;
                    length = 3;
                    payload[0] = FT_CONTROLLER;
                    payload[1] = padButtons[port] | (uint)padR[port] << 16 | (uint)padL[port] << 24;
                    payload[2] = padStickX[port] | (uint)padStickY[port] << 8 | 0x80u << 16 | 0x80u << 24;
                    break;
                default:
                    // The controller answers commands it does not know with "unknown command".
                    reply = 0xFD;
                    length = 0;
                    break;
            }
            }
            replyWords = 1 + length;
            if (hw.sh4.tlb.Bus_Write(0xA0000000u | receive, 32, reply | (sender << 8) | (device << 16) | ((uint)length << 24)) < 0)
                return hw.Fail("Maple reply write failed.");
            for (int k = 0; k < length; k++)
                if (hw.sh4.tlb.Bus_Write(0xA0000000u | receive + 4 + (uint)k * 4, 32, payload[k]) < 0)
                    return hw.Fail("Maple reply write failed.");
            return 0;
        }
    }
}
