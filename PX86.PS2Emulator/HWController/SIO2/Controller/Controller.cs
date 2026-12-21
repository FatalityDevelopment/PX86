using PX86;
using System;
using System.Collections.Generic;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal sealed partial class Controller
    {
        private readonly int portIndex;
        private readonly bool defaultInserted;

        public bool Inserted { get; set; }

        private bool configMode;
        private bool analogMode;
        // DualShock2 pressure mode (pad ID 0x79): entered when 0x4F selects all 18
        // response bytes (mask 0x03FFFF). Poll then carries the 12 pressure bytes after
        // the sticks, and games that enabled it read button presses from THOSE bytes.
        private bool pressureMode;
        private uint responseBytes;
        private bool analogLocked;
        private ulong lastAnalogToggleSequence;
        private byte currentCommand;
        private int commandBytesReceived;
        private byte lastModeByte;
        private ushort lastPolledButtons = 0xFFFF;
        private readonly byte[] motorMap = { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };

        // A poll response is laid out as [0xFF][padId][0x5A][buttons_lo][buttons_hi]...
        // so the button data starts 3 bytes past the response header.
        private const int PollButtonByteOffset = 3;

        // Offset of this pad's button bytes within the SIO2 output FIFO for the
        // poll currently in flight (-1 when none). Resolved to an absolute IOP
        // address by the SIO2 receive-DMA via ResolvePollAddress().
        private int pendingPollFifoOffset = -1;

        // Retained for debugging: the IOP RAM address the SIO2 DMA last wrote
        // this pad's button bytes to, and the button bits that were written.
        public uint LastPollAddress { get; private set; }
        public ushort LastPollButtons { get; private set; } = 0xFFFF;

        private uint reportedPollAddress;
        private ushort reportedPollButtons = 0xFFFF;

        // Poll() is called once per response byte (indices 0-5) within a single poll
        // transaction, but the pad state can't change mid-transaction -- cache the
        // snapshot when returning the pad ID and reuse it instead of re-locking
        // and re-walking KeyboardPad's button map 6x per poll, every frame, per pad.
        private PadSnapshot cachedPollSnapshot;

        // Host input is latched once per serial transaction. Remote setters never touch the FIFO.
        private readonly object inputLock = new();
        private readonly byte[] inputPressures = new byte[16];
        private readonly byte[] pollPressures = new byte[16];
        private readonly byte[] inputAxes = [128, 128, 128, 128];
        private readonly float[] inputDirections = new float[8];
        private ushort inputButtonMask;
        private ushort inputPressedButtons;
        private byte inputAxisMask;
        private bool inputAnalogHeld;
        private bool inputPressureModifier;
        private ulong inputAnalogSequence;

        internal static ReadOnlySpan<PadButton> InputButtons =>
        [
            PadButton.Up, PadButton.Right, PadButton.Down, PadButton.Left,
            PadButton.Triangle, PadButton.Circle, PadButton.Cross, PadButton.Square,
            PadButton.Select, PadButton.Start, PadButton.L1, PadButton.L2,
            PadButton.R1, PadButton.R2, PadButton.L3, PadButton.R3
        ];

        public PadSnapshot GetInput(Span<byte> pressures)
        {
            if (pressures.Length < 16)
                throw new ArgumentException("Sixteen pressure bytes are required.", nameof(pressures));

            PadSnapshot keyboard = Pads.Active ? PadInput() : KeyboardPad.GetSnapshot();
            lock (inputLock)
            {
                ushort buttons = keyboard.ButtonBits;
                for (int i = 0; i < 16; i++)
                {
                    ushort mask = (ushort)InputButtons[i];
                    byte pressure = (inputButtonMask & mask) != 0
                        ? inputPressures[i] : Pads.Active ? padPressures[i] : (buttons & mask) == 0 ? (byte)255 : (byte)0;
                    bool pressed = (inputButtonMask & mask) != 0
                        ? (inputPressedButtons & mask) != 0 : (buttons & mask) == 0;
                    if (pressed) buttons &= (ushort)~mask;
                    else buttons |= mask;
                    // The pressure modifier does not reduce the analog L2/R2 triggers.
                    pressures[i] = inputPressureModifier && i != 11 && i != 13
                        ? (byte)(pressure / 2) : pressure;
                }
                return new PadSnapshot(buttons,
                    (inputAxisMask & 1) != 0 ? inputAxes[0] : keyboard.LeftX,
                    (inputAxisMask & 2) != 0 ? inputAxes[1] : keyboard.LeftY,
                    (inputAxisMask & 4) != 0 ? inputAxes[2] : keyboard.RightX,
                    (inputAxisMask & 8) != 0 ? inputAxes[3] : keyboard.RightY,
                    // A pad's toggles stay counted after a switch back to the keyboard, so the mode does not flip.
                    unchecked(keyboard.AnalogToggleSequence + inputAnalogSequence + (Pads.Active ? 0 : padAnalogSequence)));
            }
        }

        // Host pads in the two controller ports (Controllers input mode); the keyboard drives port 1 otherwise.
        // A port's pad is in its first slot; multitap slots stay empty.
        internal static readonly PX86.Input.ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.Playstation2.Console, PX86.Menus.ConsoleSettings.Playstation2.Pad);
        // Playstation2.Pad control for each InputButtons entry.
        private static ReadOnlySpan<byte> PadControls => [13, 16, 14, 15, 3, 1, 0, 2, 8, 9, 4, 6, 5, 7, 10, 11];
        private const int PadAnalog = 12, LeftUp = 17, LeftDown = 18, LeftLeft = 19, LeftRight = 20, RightUp = 21, RightDown = 22, RightLeft = 23, RightRight = 24;
        private readonly byte[] padPressures = new byte[16];
        private ulong padAnalogSequence;
        private bool padAnalogHeld, padsDriven;

        private int PadPort => portIndex / 4;

        // Plugs this slot as the input mode says; called at the start of each transaction.
        private void SyncInserted()
        {
            if (Pads.Active)
            {
                padsDriven = true;
                Inserted = portIndex % 4 == 0 && Pads.Connected(PadPort);
            }
            else if (padsDriven)
            {
                padsDriven = false;
                Inserted = defaultInserted;
            }
        }

        // The port's host pad as a snapshot, with button pressures from the pad's analog levels.
        private PadSnapshot PadInput()
        {
            int port = PadPort;
            Pads.Poll();
            ushort buttons = 0xFFFF;
            for (int i = 0; i < 16; i++)
            {
                int control = PadControls[i];
                padPressures[i] = Pads.LevelByte(port, control);
                if (Pads.IsPressed(port, control)) buttons &= (ushort)~(ushort)InputButtons[i];
            }
            bool analog = Pads.IsPressed(port, PadAnalog);
            if (analog && !padAnalogHeld) padAnalogSequence++;
            padAnalogHeld = analog;
            return new PadSnapshot(buttons,
                Pads.AxisByte(port, LeftLeft, LeftRight), Pads.AxisByte(port, LeftUp, LeftDown),
                Pads.AxisByte(port, RightLeft, RightRight), Pads.AxisByte(port, RightUp, RightDown),
                unchecked(KeyboardPad.AnalogToggleSequence + padAnalogSequence));
        }

        public bool SetInputButton(int index, float value)
        {
            if ((uint)index >= 26 || !float.IsFinite(value))
                return false;
            value = Math.Clamp(value, 0f, 1f);
            lock (inputLock)
            {
                if (index < 16)
                {
                    inputButtonMask |= (ushort)InputButtons[index];
                    if (value > 0) inputPressedButtons |= (ushort)InputButtons[index];
                    else inputPressedButtons &= (ushort)~InputButtons[index];
                    inputPressures[index] = (byte)(value * 255f);
                }
                else if (index == 16)
                {
                    if (value > 0 && !inputAnalogHeld)
                        inputAnalogSequence++;
                    inputAnalogHeld = value > 0;
                }
                else if (index == 17)
                {
                    inputPressureModifier = value > 0;
                }
                else
                {
                    // Direction order is Up, Right, Down, Left for each stick.
                    int direction = index - 18;
                    inputDirections[direction] = value;
                    int stick = direction / 4;
                    int axis = stick * 2 + ((direction & 1) == 0 ? 1 : 0);
                    int positive = stick * 4 + ((direction & 1) == 0 ? 2 : 1);
                    int negative = stick * 4 + ((direction & 1) == 0 ? 0 : 3);
                    float displacement = inputDirections[positive] - inputDirections[negative];
                    inputAxes[axis] = (byte)Math.Clamp(128 + (int)(displacement *
                        (displacement < 0 ? 128f : 127f)), 0, 255);
                    inputAxisMask |= (byte)(1 << axis);
                }
            }
            return true;
        }

        public void SetInputAnalog(byte leftX, byte leftY, byte rightX, byte rightY)
        {
            lock (inputLock)
            {
                inputAxes[0] = leftX;
                inputAxes[1] = leftY;
                inputAxes[2] = rightX;
                inputAxes[3] = rightY;
                inputAxisMask = 15;
                Array.Clear(inputDirections);
            }
        }

        public bool SetInputState(byte leftX, byte leftY, byte rightX, byte rightY, ReadOnlySpan<byte> pressures, uint mask = uint.MaxValue)
        {
            if (pressures.Length != 16)
                return false;
            lock (inputLock)
            {
                pressures.CopyTo(inputPressures);
                inputButtonMask = 0;
                inputPressedButtons = 0;
                for (int i = 0; i < 16; i++)
                {
                    if ((mask & (1u << i)) == 0) continue;
                    inputButtonMask |= (ushort)InputButtons[i];
                    if (pressures[i] != 0) inputPressedButtons |= (ushort)InputButtons[i];
                }
                inputAxes[0] = leftX;
                inputAxes[1] = leftY;
                inputAxes[2] = rightX;
                inputAxes[3] = rightY;
                inputAxisMask = (byte)((mask >> 16) & 15);
                inputPressureModifier = false;
                Array.Clear(inputDirections);
            }
            return true;
        }


        public Controller(int portIndex, bool inserted)
        {
            this.portIndex = portIndex;
            defaultInserted = inserted;
            Inserted = inserted;
            lastAnalogToggleSequence = KeyboardPad.AnalogToggleSequence;
        }

        internal void ReleaseInput()
        {
            lock (inputLock)
            {
                inputButtonMask = 0;
                inputPressedButtons = 0;
                inputAxisMask = 0;
                inputAnalogHeld = false;
                inputPressureModifier = false;
                inputAnalogSequence = 0;
                Array.Clear(inputDirections);
                Array.Clear(inputPressures);
            }
        }

        public void Reset()
        {
            ReleaseInput();
            Inserted = defaultInserted;
            FullReset();
        }

        private void FullReset()
        {
            configMode = false;
            // Default to analog (DualShock2, ID 0x73) as if the ANALOG button/LED were on.
            // Preserve the existing startup mode; the keyboard Analog button and the
            // game's SetMode (0x44) command can change it after startup.
            analogMode = true;
            pressureMode = false;
            responseBytes = 0;
            analogLocked = false;
            lastAnalogToggleSequence = KeyboardPad.AnalogToggleSequence;
            currentCommand = 0;
            commandBytesReceived = 0;
            lastModeByte = 0;

            for (int i = 0; i < motorMap.Length; i++)
                motorMap[i] = 0xFF;
        }

        private void SoftReset()
        {
            currentCommand = 0;
            commandBytesReceived = 1;
            lastModeByte = 0;
        }

        public void Process(Sio2 sio2, int port, int commandLength, int dmaBlockSize, Queue<byte> input, Sio2ByteFifo output)
        {
            SyncInserted();
            if (!Inserted)
            {
                sio2.MarkMissingDevice(port);
                output.Enqueue(0xFF);

                while (input.Count != 0)
                {
                    input.Dequeue();
                    output.Enqueue(0xFF);
                }

                return;
            }

            sio2.MarkPortAccessed();
            sio2.Reg(Sio2.CMD_STAT) |= Sio2.CMD_STAT_NO_DEVICES_MISSING;
            sio2.Reg(Sio2.PORT_STAT) = 0x00000000;
            sio2.Reg(Sio2.FIFO_STAT) = 0x00000000;

            output.Enqueue(0xFF);
            SoftReset();

            while (input.Count != 0)
            {
                byte value = input.Dequeue();
                output.Enqueue(SendCommandByte(value));
            }
        }

    }
}
