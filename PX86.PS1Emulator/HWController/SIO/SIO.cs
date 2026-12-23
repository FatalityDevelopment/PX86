using PX86.PS1Emulator.Memory;

namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class SIO
    {
        private readonly byte[,] receive = new byte[2, 8];
        private readonly int[] read = new int[2];
        private readonly int[] count = new int[2];
        private readonly long[] transmitCycles = new long[2];
        private readonly byte[] transmit = new byte[2];
        private int position;
        private bool cardSelected;
        // Also the lock on the cards: the debugger protocol changes and writes them out from its own
        // thread, so a byte to a card holds it.
        private readonly MemoryCard[] cards = [new(), new()];
        // A card mode of this run alone (Settings.ChangeForGame): the slot is empty.
        internal const string NoCard = "None";

        // The card a slot starts with; no path for an empty slot.
        internal static (string Path, bool Folder, bool ReadOnly) CardSetting(int slot)
        {
            string console = PX86.Menus.ConsoleSettings.Playstation1.Console;
            string? mode = Settings.GetString($"mc{slot}_mode", console), path = Settings.GetString($"mc{slot}_path", console);
            if (mode == NoCard) return (string.Empty, false, false);
            bool folder = mode != "Image Mode";
            if (string.IsNullOrWhiteSpace(path))
                path = Path.Combine("Devices", "Consoles", console, "MemoryCards", folder ? $"mc{slot}" : $"mc{slot}.mcr");
            return (Path.GetFullPath(path, AppContext.BaseDirectory), folder, Settings.GetString($"mc{slot}_read_only", console) == "1");
        }

        public void InitCards()
        {
            lock (cards)
                for (int slot = 0; slot < cards.Length; slot++)
                {
                    var (path, folder, readOnly) = CardSetting(slot);
                    cards[slot].Flush();
                    cards[slot] = new MemoryCard { ReadOnly = readOnly };
                    if (path.Length == 0) continue;
                    if (folder)
                        cards[slot].SetMCDir(path);
                    else
                        cards[slot].SetMCImage(path);
                }
        }

        public void FlushCards()
        {
            lock (cards)
                foreach (MemoryCard card in cards)
                    card.Flush();
        }

        internal (string Path, bool Folder, bool ReadOnly) Card(int slot)
        {
            lock (cards) return (cards[slot].StoragePath, cards[slot].FolderMode, cards[slot].ReadOnly);
        }

        internal void FlushCard(int slot)
        {
            lock (cards) if (!cards[slot].Flush()) throw new IOException(cards[slot].Error);
        }

        // Changes the card, running or not. The game sees it as on the console: the new card's flag
        // says it has not been written since it was put in. The old one is written to its file
        // first, and stays where that fails or the new one cannot be read.
        internal void InsertCard(int slot, string path, bool folder, bool readOnly)
        {
            lock (cards)
            {
                if (string.Equals(cards[slot ^ 1].StoragePath, path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("That card is in the other slot");
                FlushCard(slot);
                MemoryCard card = new() { ReadOnly = readOnly };
                if (!(folder ? card.SetMCDir(path) : card.SetMCImage(path))) throw new ArgumentException(card.Error);
                card.SitOut();
                cards[slot] = card;
            }
        }

        internal void EjectCard(int slot)
        {
            lock (cards)
            {
                FlushCard(slot);
                cards[slot] = new MemoryCard();
            }
        }

        public void Dispose()
        {
            foreach (MemoryCard card in cards)
                card.Dispose();
        }

        // Independent controller protocol and host-input state for each physical port.
        private sealed class Pad
        {
            public byte padCommand;
            public int responseLength;
            public readonly byte[] padResponse = new byte[9];
            public readonly byte[] motorMap = new byte[6];
            public volatile bool analogMode;
            public bool configMode, analogLocked;
            public long padWatchdog;
            public int analogSequence, seenAnalogSequence;
            public volatile bool connected;
            public ushort buttons = 0xFFFF, digitalButtons = 0xFFFF;
            public uint sticks = 0x80808080;
            public uint heldControls;
            // Held by the debugger protocol on top of the host's input: which buttons and stick bytes, and as what.
            public ushort injectedMask, injectedPressed;
            public uint injectedStickMask, injectedSticks;
            public int leftLevel = 100, rightLevel = 100;
            public int leftPartial = 50, rightPartial = 50;
            public readonly int[][] bindings = new int[27][];
            public readonly int[][] digitalBindings = new int[14][];
            public int[] digitalToggle = [];
            public bool digitalToggleHeld;
        }

        private readonly Pad[] pads = [new() { connected = true }, new()];

        // Host pads in the two controller ports (Controllers input mode); the keyboard drives the pads otherwise.
        internal static readonly PX86.Input.ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.Playstation1.Console, PX86.Menus.ConsoleSettings.Playstation1.Pad);
        // Active-low button bits for each layout control, in Playstation1.Pad order (Analog and the sticks have none).
        private static readonly uint[] PadBits =
            [0x4000, 0x2000, 0x8000, 0x1000, 0x0400, 0x0800, 0x0100, 0x0200, 0x0001, 0x0008, 0x0002, 0x0004, 0, 0x0010, 0x0040, 0x0080, 0x0020];
        private const int PadAnalog = 12, LeftUp = 17, LeftDown = 18, LeftLeft = 19, LeftRight = 20, RightUp = 21, RightDown = 22, RightLeft = 23, RightRight = 24;
        private bool padsDriven;
        // The left stick presses the D-pad while Analog is off (setting left_stick_dpad).
        private volatile bool stickDPad;

        // Plugs the pads as the input mode says and publishes the polled host pads.
        // Called at the start of each controller transaction.
        private void SyncPads()
        {
            if (!Pads.Active)
            {
                if (!padsDriven) return;
                // Back to keyboard: controller 1 is inserted in port 1 again, controller 2 per its setting.
                padsDriven = false;
                lock (inputSync)
                {
                    controller1Port = 1;
                    pads[0].connected = true;
                    pads[1].connected = Settings.GetString("controller2_enabled", PX86.Menus.ConsoleSettings.Playstation1.Console) == "1";
                    foreach (Pad pad in pads) { pad.buttons = pad.digitalButtons = 0xFFFF; pad.sticks = 0x80808080; pad.heldControls = 0; }
                }
                return;
            }
            padsDriven = true;
            Pads.Poll();
            lock (inputSync)
            {
                controller1Port = 1;
                for (int port = 0; port < pads.Length; port++)
                {
                    Pad pad = pads[port];
                    pad.connected = Pads.Connected(port);
                    if (!pad.connected) continue;
                    ushort digital = (ushort)~Pads.Buttons(port, PadBits);
                    pad.buttons = pad.digitalButtons = digital;
                    // The D-pad itself wins: the two never hold opposite directions.
                    if (stickDPad && (digital & 0x00F0) == 0x00F0)
                        pad.digitalButtons &= (ushort)~((Pads.IsPressed(port, LeftUp) ? 0x10 : 0) | (Pads.IsPressed(port, LeftRight) ? 0x20 : 0) |
                            (Pads.IsPressed(port, LeftDown) ? 0x40 : 0) | (Pads.IsPressed(port, LeftLeft) ? 0x80 : 0));
                    uint held = Pads.IsPressed(port, PadAnalog) ? 1u << 26 : 0;
                    if (held != 0 && (pad.heldControls & (1u << 26)) == 0)
                        Interlocked.Increment(ref pad.analogSequence);
                    pad.heldControls = held;
                    uint lx = Pads.AxisByte(port, LeftLeft, LeftRight), ly = Pads.AxisByte(port, LeftUp, LeftDown);
                    uint rx = Pads.AxisByte(port, RightLeft, RightRight), ry = Pads.AxisByte(port, RightUp, RightDown);
                    pad.sticks = rx | (ry << 8) | (lx << 16) | (ly << 24);
                }
            }
        }
        private volatile int controller1Port = 1;
        public (bool Inserted, int Port) ControllerPadState => (pads[0].connected, controller1Port);

        public bool SetControllerPadState(bool inserted, int port)
        {
            if (port is not (1 or 2)) return false;
            if (controller1Port == port && pads[0].connected == inserted) return true;
            lock (inputSync)
            {
                // Interrupt only a controller transaction, never a memory-card transfer.
                int selectedPort = (int)((RAM.HW_REGS[0x48 >> 2] >> 29) & 1) + 1;
                if (!cardSelected && position > 0 && (selectedPort == controller1Port || selectedPort == port))
                {
                    position = -1;
                    ackCycles = 0;
                    ackPending = false;
                    RAM.HW_REGS[0x44 >> 2] &= ~0x80u;
                }
                Pad pad = pads[0];
                pad.buttons = pad.digitalButtons = 0xFFFF;
                pad.sticks = 0x80808080;
                pad.heldControls = 0;
                pad.digitalToggleHeld = false;
                pad.padCommand = 0;
                pad.responseLength = 0;
                pad.analogMode = pad.configMode = pad.analogLocked = false;
                pad.padWatchdog = 0;
                pad.seenAnalogSequence = Volatile.Read(ref pad.analogSequence);
                Array.Fill(pad.motorMap, (byte)0xFF);
                ClearInput();
                controller1Port = port;
                pad.connected = inserted;
            }
            return true;
        }

        // Active low, and the sticks (RX, RY, LX, LY from the low byte), as the game reads them.
        private static ushort PadButtons(Pad pad) =>
            (ushort)(((pad.analogMode ? pad.buttons : pad.digitalButtons) | pad.injectedMask) & ~(pad.injectedPressed & pad.injectedMask));
        private static uint PadSticks(Pad pad) => pad.sticks & ~pad.injectedStickMask | pad.injectedSticks & pad.injectedStickMask;

        // The debugger protocol's view of a physical port (0 or 1), from its own thread.
        private Pad PadAt(int port) => pads[port + 1 == controller1Port ? 0 : 1];
        internal bool PadConnected(int port) => PadAt(port).connected;
        internal (ushort Pressed, uint Sticks) ReadPad(int port)
        {
            lock (inputSync) { Pad pad = PadAt(port); return ((ushort)~PadButtons(pad), PadSticks(pad)); }
        }
        internal void InjectPad(int port, ushort mask, ushort pressed, uint stickMask, uint sticks)
        {
            lock (inputSync)
            {
                Pad pad = PadAt(port);
                (pad.injectedMask, pad.injectedPressed, pad.injectedStickMask, pad.injectedSticks) = (mask, pressed, stickMask, sticks);
            }
        }

        public bool AnalogMode => pads[0].analogMode;
        // Called only by the console owner (running or paused). The keybind
        // still publishes its existing edge-triggered analog sequence.
        public bool SetAnalogMode(bool enabled)
        {
            Pad pad = pads[0];
            if (!pad.connected || (pad.analogLocked && pad.analogMode != enabled)) return false;
            // An explicit checkbox selection supersedes previously queued key edges.
            pad.seenAnalogSequence = Volatile.Read(ref pad.analogSequence);
            if (pad.analogMode != enabled)
            {
                pad.analogMode = enabled;
                pad.configMode = false;
                Array.Fill(pad.motorMap, (byte)0xFF);
            }
            return true;
        }
        private readonly object inputSync = new();
        private readonly bool[] pressed = new bool[256];

        private static readonly string[] Names =
        [
            "key_select", "key_start", "key_dpad_up", "key_dpad_right", "key_dpad_down", "key_dpad_left",
            "key_l2", "key_r2", "key_l1", "key_r1", "key_triangle", "key_circle", "key_cross", "key_square",
            "key_l3", "key_r3",
            "key_left_stick_up", "key_left_stick_down", "key_left_stick_left", "key_left_stick_right",
            "key_right_stick_up", "key_right_stick_down", "key_right_stick_left", "key_right_stick_right",
            "key_left_stick_partial", "key_right_stick_partial", "key_analog"
        ];
        private static readonly string[] Defaults =
        [
            "Backspace", "Enter", "Up", "Right", "Down", "Left",
            "Q", "O", "E", "U", "I", "L", "K", "J", "F", "H",
            "W", "S", "A", "D", "Num5", "Num2", "Num1", "Num3", "Shift", "Shift", "VKDC"
        ];
        private static readonly string[] DigitalDefaults =
        [
            "Backspace", "Enter", "W", "D", "S", "A",
            "Q", "O", "E", "U", "I", "L", "K", "J"
        ];
        private static readonly ushort[] Buttons =
        [
            0x0001, 0x0008, 0x0010, 0x0020, 0x0040, 0x0080,
            0x0100, 0x0200, 0x0400, 0x0800, 0x1000, 0x2000, 0x4000, 0x8000, 0x0002, 0x0004
        ];
        private long ackCycles;
        private bool ackPending;

        public void Reset()
        {
            Array.Clear(receive);
            Array.Clear(read);
            Array.Clear(count);
            Array.Clear(transmitCycles);
            Array.Clear(transmit);
            position = 0;
            cardSelected = false;
            foreach (MemoryCard card in cards)
                card.Reset();
            controller1Port = 1;
            pads[0].connected = true;
            pads[1].connected = false;
            foreach (Pad pad in pads)
            {
                pad.padCommand = 0;
                pad.responseLength = 0;
                pad.analogMode = pad.configMode = pad.analogLocked = false;
                pad.padWatchdog = 0;
                pad.seenAnalogSequence = Volatile.Read(ref pad.analogSequence);
                Array.Fill(pad.motorMap, (byte)0xFF);
                Array.Clear(pad.padResponse);
            }
            ackCycles = 0;
            ackPending = false;
            ClearInput();
            RAM.HW_REGS[0x44 >> 2] = 5;
            RAM.HW_REGS[0x54 >> 2] = 5;
        }

        public void LoadBindings()
        {
            lock (inputSync)
            {
                Array.Clear(pressed);
                var stored = Settings.GetAllValues(PX86.Menus.ConsoleSettings.Playstation1.Console);
                stickDPad = stored.GetValueOrDefault("left_stick_dpad") == "1";
                for (int port = 0; port < pads.Length; port++)
                {
                    Pad pad = pads[port];
                    string prefix = port == 0 ? string.Empty : "p2_";
                    // Controller 1 insertion is session state; retain any separately configured pad 2.
                    if (port == 1)
                        pad.connected = stored.TryGetValue("controller2_enabled", out string? enabled) && enabled == "1";
                    pad.buttons = pad.digitalButtons = 0xFFFF;
                    pad.sticks = 0x80808080;
                    pad.heldControls = 0;
                    pad.digitalToggleHeld = false;

                    for (int i = 0; i < Names.Length; i++)
                    {
                        string text = stored.TryGetValue(prefix + Names[i], out string? value) ? value : port == 0 ? Defaults[i] : string.Empty;
                        pad.bindings[i] = ParseBinding(text);
                        if (i < pad.digitalBindings.Length)
                            pad.digitalBindings[i] = ParseBinding(stored.TryGetValue(prefix + "key_off_" + Names[i][4..], out string? off) ? off : port == 0 ? DigitalDefaults[i] : string.Empty);
                    }

                    pad.digitalToggle = ParseBinding(stored.TryGetValue(prefix + "key_off_analog", out string? offToggle) ? offToggle : port == 0 ? Defaults[26] : string.Empty);
                    pad.leftLevel = stored.TryGetValue(prefix + "left_stick_input_level", out string? left) && int.TryParse(left, out int ll) ? Math.Clamp(ll, 0, 100) : 100;
                    pad.rightLevel = stored.TryGetValue(prefix + "right_stick_input_level", out string? right) && int.TryParse(right, out int rl) ? Math.Clamp(rl, 0, 100) : 100;
                    pad.leftPartial = stored.TryGetValue(prefix + "left_stick_partial_level", out string? lp) && int.TryParse(lp, out int l) ? Math.Clamp(l, 0, 100) : 50;
                    pad.rightPartial = stored.TryGetValue(prefix + "right_stick_partial_level", out string? rp) && int.TryParse(rp, out int r) ? Math.Clamp(r, 0, 100) : 50;
                }
            }
        }

        public void ClearInput()
        {
            lock (inputSync)
            {
                Array.Clear(pressed);
                foreach (Pad pad in pads)
                {
                    pad.buttons = pad.digitalButtons = 0xFFFF;
                    pad.sticks = 0x80808080;
                    pad.heldControls = 0;
                    pad.digitalToggleHeld = false;
                }
            }
        }

        public void Key(int key, IntPtr lParam, bool down)
        {
            // Match the PS2 physical numpad handling even with Num Lock off.
            long data = lParam.ToInt64();
            if ((data & 0x01000000) == 0)
            {
                key = ((data >> 16) & 0xFF) switch
                {
                    0x52 => 0x60, 0x4F => 0x61, 0x50 => 0x62, 0x51 => 0x63,
                    0x4B => 0x64, 0x4C => 0x65, 0x4D => 0x66, 0x47 => 0x67,
                    0x48 => 0x68, 0x49 => 0x69, 0x53 => 0x6E, _ => key
                };
            }
            key = key switch
            {
                0xA0 or 0xA1 => 0x10,
                0xA2 or 0xA3 => 0x11,
                0xA4 or 0xA5 => 0x12,
                _ => key
            };
            if ((uint)key >= (uint)pressed.Length || Pads.Active)
                return;

            lock (inputSync)
            {
                if (pressed[key] == down)
                    return;

                pressed[key] = down;
                foreach (Pad pad in pads)
                {
                    if (!pad.connected) continue;
                    uint state = 0;
                    ushort digital = 0xFFFF;

                    for (int i = 0; i < pad.bindings.Length; i++)
                    {
                        int[] keys = pad.bindings[i];
                        if (keys == null || keys.Length == 0)
                            continue;

                        bool held = true;
                        for (int j = 0; j < keys.Length; j++)
                        {
                            if (!pressed[keys[j]])
                            {
                                held = false;
                                break;
                            }
                        }

                        if (held)
                        {
                            state |= 1u << i;
                            if (i < Buttons.Length)
                                digital &= (ushort)~Buttons[i];
                        }
                    }

                    bool offToggle = pad.digitalToggle.Length != 0;
                    for (int i = 0; i < pad.digitalToggle.Length; i++)
                        if (!pressed[pad.digitalToggle[i]]) { offToggle = false; break; }
                    if (pad.analogMode ? (state & (1u << 26)) != 0 && (pad.heldControls & (1u << 26)) == 0 : offToggle && !pad.digitalToggleHeld)
                        Interlocked.Increment(ref pad.analogSequence);
                    pad.digitalToggleHeld = offToggle;

                    pad.heldControls = state;
                    pad.buttons = digital;
                    pad.digitalButtons = 0xFFFF;
                    for (int i = 0; i < pad.digitalBindings.Length; i++)
                    {
                        int[] keys = pad.digitalBindings[i];
                        if (keys == null || keys.Length == 0) continue;
                        bool held = true;
                        for (int j = 0; j < keys.Length; j++)
                            if (!pressed[keys[j]]) { held = false; break; }
                        if (held) pad.digitalButtons &= (ushort)~Buttons[i];
                    }

                    int left = (127 * ((state & (1u << 24)) != 0 ? pad.leftPartial : pad.leftLevel) + 50) / 100;
                    int right = (127 * ((state & (1u << 25)) != 0 ? pad.rightPartial : pad.rightLevel) + 50) / 100;
                    int lx = 128 + ((int)((state >> 19) & 1) - (int)((state >> 18) & 1)) * left;
                    int ly = 128 + ((int)((state >> 17) & 1) - (int)((state >> 16) & 1)) * left;
                    int rx = 128 + ((int)((state >> 23) & 1) - (int)((state >> 22) & 1)) * right;
                    int ry = 128 + ((int)((state >> 21) & 1) - (int)((state >> 20) & 1)) * right;
                    pad.sticks = (uint)(rx | (ry << 8) | (lx << 16) | (ly << 24));
                }
            }
        }

        private static int[] ParseBinding(string binding)
        {
            if (string.IsNullOrWhiteSpace(binding)) return [];
            string[] keys = binding.Replace("Num+", "NumAdd", StringComparison.OrdinalIgnoreCase)
                .Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (keys.Length == 0) return [];
            int[] codes = new int[keys.Length];
            for (int i = 0; i < codes.Length; i++)
            {
                int code = ParseKey(keys[i]);
                if ((uint)code >= 256) return [];
                codes[i] = code switch
                {
                    0xA0 or 0xA1 => 0x10,
                    0xA2 or 0xA3 => 0x11,
                    0xA4 or 0xA5 => 0x12,
                    _ => code
                };
            }
            return codes;
        }

        private static int ParseKey(string key)
        {
            key = key.Trim().ToUpperInvariant();
            if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0])) return key[0];
            if (key.StartsWith("VK", StringComparison.Ordinal) &&
                int.TryParse(key.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out int code)) return code;
            if (key.StartsWith("KEY 0X", StringComparison.Ordinal) &&
                int.TryParse(key.AsSpan(6), System.Globalization.NumberStyles.HexNumber, null, out code)) return code;
            if (key.Length >= 2 && key[0] == 'F' && int.TryParse(key.AsSpan(1), out int function) &&
                function is >= 1 and <= 24) return 111 + function;
            if (key.Length == 4 && key.StartsWith("NUM", StringComparison.Ordinal) && key[3] is >= '0' and <= '9')
                return 96 + key[3] - '0';
            return key switch
            {
                "ENTER" => 13, "SPACE" => 32, "SHIFT" => 16, "CTRL" => 17, "ALT" => 18,
                "LEFT" => 37, "UP" => 38, "RIGHT" => 39, "DOWN" => 40,
                "TAB" => 9, "BACKSPACE" => 8, "ESC" => 27, "PAUSE" => 19,
                "CAPSLOCK" => 20, "PAGEUP" => 33, "PAGEDOWN" => 34,
                "END" => 35, "HOME" => 36, "INSERT" => 45, "DELETE" => 46,
                "NUM*" => 106, "NUMADD" => 107, "NUM ENTER" => 108,
                "NUM-" => 109, "NUM." => 110, "NUM/" => 111,
                "NUMLOCK" => 144, "SCROLLLOCK" => 145,
                "LEFT WIN" => 91, "RIGHT WIN" => 92, "MENU" => 93,
                "MUTE" => 173, "VOLUME DOWN" => 174, "VOLUME UP" => 175,
                "NEXT TRACK" => 176, "PREVIOUS TRACK" => 177, "STOP MEDIA" => 178,
                "PLAY/PAUSE" => 179, "PRINT SCREEN" => 44, "HELP" => 47,
                ";" => 186, "=" => 187, "," => 188, "-" => 189, "." => 190,
                "/" => 191, "`" => 192, "[" => 219, "\\" => 220, "]" => 221, "'" => 222,
                _ => -1
            };
        }

        public uint Read(uint address, int bits)
        {
            int port = (int)((address - 0x40) >> 4);
            ref uint status = ref RAM.HW_REGS[(0x44 + port * 16) >> 2];
            uint value = 0;
            int bytes = bits == 32 ? 4 : bits == 16 || bits == 17 ? 2 : 1;

            for (int i = 0; i < bytes; i++)
                value |= (uint)receive[port, (read[port] + i) & 7] << (i * 8);

            int consumed = Math.Min(count[port], bits == 32 ? 4 : 1);
            read[port] = (read[port] + consumed) & 7;
            count[port] -= consumed;

            if (count[port] == 0)
                status &= ~2u;

            return value;
        }

        public void Write(uint address, byte value)
        {
            int port = (int)((address - 0x40) >> 4);
            int index = (0x40 + port * 16) >> 2;
            uint control = RAM.HW_REGS[index + 2] >> 16;

            if ((control & 1) == 0)
                return;

            uint mode = RAM.HW_REGS[index + 2] & 0xFFFF;
            uint baud = RAM.HW_REGS[index + 3] >> 16;
            int factor = (mode & 3) switch { 2 => 16, 3 => 64, _ => 1 };
            int length = 5 + (int)((mode >> 2) & 3);

            transmit[port] = value;
            transmitCycles[port] = Math.Max(1L, ((long)baud * factor & ~1L)) * length;
            RAM.HW_REGS[index + 1] &= ~5u;
        }

        public void WriteControl(uint address, ushort value)
        {
            int port = (int)((address - 0x4A) >> 4);
            int index = (0x40 + port * 16) >> 2;
            ref uint modeControl = ref RAM.HW_REGS[index + 2];
            uint old = modeControl >> 16;

            if ((value & 0x40) != 0)
            {
                modeControl = 0;
                RAM.HW_REGS[index + 1] = 5;
                RAM.HW_REGS[index + 3] = 0;
                read[port] = count[port] = 0;
                transmitCycles[port] = 0;
                value = 0;
            }

            if ((value & 0x10) != 0)
                RAM.HW_REGS[index + 1] &= ~0x238u;

            if (port == 0 && (((old ^ value) & 0x2002) != 0 || (value & 2) == 0))
            {
                position = 0;
                cardSelected = false;
                foreach (MemoryCard card in cards)
                    card.Reset();
                ackCycles = 0;
                ackPending = false;
                RAM.HW_REGS[index + 1] &= ~0x80u;
            }

            modeControl = (modeControl & 0xFFFF) | ((uint)(value & 0x3FAF) << 16);
            UpdateInterrupt(port);
        }

        // The acknowledge line interrupts as it goes low: a flag reset while it is still low stays reset.
        private void UpdateInterrupt(int port, bool acknowledged = false)
        {
            int index = (0x40 + port * 16) >> 2;
            ref uint status = ref RAM.HW_REGS[index + 1];
            uint control = RAM.HW_REGS[index + 2] >> 16;
            if ((status & 0x200u) != 0)
                return;
            if (((control & 0x400u) != 0 && (status & 5u) != 0) ||
                ((control & 0x800u) != 0 && count[port] >= (1 << (int)((control >> 8) & 3))) ||
                ((control & 0x1000u) != 0 && acknowledged))
            {
                status |= 0x200u;
                RAM.HW_REGS[0x70 >> 2] |= port == 0 ? 0x80u : 0x100u;
            }
        }

        private void AdvanceAck(long cycles)
        {
            if (ackCycles <= 0)
                return;
            ackCycles -= cycles;
            if (ackCycles > 0)
                return;
            if (ackPending)
            {
                ackPending = false;
                ackCycles += 128;
                RAM.HW_REGS[0x44 >> 2] |= 0x80u;
                UpdateInterrupt(0, true);
                if (ackCycles > 0)
                    return;
            }
            ackCycles = 0;
            RAM.HW_REGS[0x44 >> 2] &= ~0x80u;
        }

        public void Advance(long cycles)
        {
            //------------------------------------------------------------------- Controller mode
            foreach (Pad pad in pads)
            {
                int sequence = Volatile.Read(ref pad.analogSequence);
                if (sequence != pad.seenAnalogSequence)
                {
                    if (!pad.analogLocked && ((sequence - pad.seenAnalogSequence) & 1) != 0)
                    {
                        pad.analogMode = !pad.analogMode;
                        pad.configMode = false;
                        Array.Fill(pad.motorMap, (byte)0xFF);
                    }
                    pad.seenAnalogSequence = sequence;
                }
                if (pad.padWatchdog > 0)
                {
                    pad.padWatchdog -= cycles;
                    if (pad.padWatchdog <= 0)
                    {
                        pad.analogMode = pad.configMode = pad.analogLocked = false;
                        Array.Fill(pad.motorMap, (byte)0xFF);
                    }
                }
            }

            //------------------------------------------------------------------- Controller acknowledge
            AdvanceAck(cycles);

            //------------------------------------------------------------------- Serial transfer
            for (int port = 0; port < 2; port++)
            {
                if (transmitCycles[port] <= 0)
                    continue;

                transmitCycles[port] -= cycles;
                if (transmitCycles[port] > 0)
                    continue;

                int index = (0x40 + port * 16) >> 2;
                ref uint status = ref RAM.HW_REGS[index + 1];
                uint control = RAM.HW_REGS[index + 2] >> 16;
                byte response = 0xFF;
                bool acknowledge = false;

                if (position == 0) SyncPads();
                // SIO0 selects the controller or memory card on the chosen physical port.
                int physicalPort = (int)((control >> 13) & 1) + 1;
                int padIndex = pads[0].connected && physicalPort == controller1Port ? 0 : physicalPort == 2 ? 1 : -1;
                if (port == 0 && (control & 2) != 0 && (cardSelected || (position == 0 && transmit[0] == 0x81)))
                {
                    cardSelected = true;
                    position = -1;
                    lock (cards) response = cards[(control >> 13) & 1].Transfer(transmit[0], out acknowledge);
                }
                else if (port == 0 && (control & 2) != 0 && padIndex >= 0 && pads[padIndex].connected)
                {
                    Pad pad = pads[padIndex];
                    byte input = transmit[0];
                    switch (position)
                    {
                        case 0:
                            if (input == 0x01)
                            {
                                position = 1;
                                acknowledge = true;
                                if (pad.padWatchdog > 0)
                                    pad.padWatchdog = HWController.Clock;
                            }
                            break;

                        case 1:
                        {
                            pad.padCommand = input;
                            Array.Clear(pad.padResponse);
                            pad.responseLength = pad.configMode || pad.analogMode ? 9 : 5;
                            pad.padResponse[2] = 0x5A;
                            switch (pad.padCommand)
                            {
                                case 0x42:
                                case 0x43 when !pad.configMode:
                                {
                                    lock (inputSync)
                                    {
                                        ushort digital = PadButtons(pad);
                                        pad.padResponse[3] = (byte)digital;
                                        pad.padResponse[4] = (byte)(digital >> 8);
                                        uint axes = pad.analogMode ? PadSticks(pad) : 0x80808080u;
                                        pad.padResponse[5] = (byte)axes;
                                        pad.padResponse[6] = (byte)(axes >> 8);
                                        pad.padResponse[7] = (byte)(axes >> 16);
                                        pad.padResponse[8] = (byte)(axes >> 24);
                                    }
                                    break;
                                }
                                case 0x43 when pad.configMode:
                                case 0x44 when pad.configMode:
                                case 0x46 when pad.configMode:
                                case 0x4C when pad.configMode:
                                    break;
                                case 0x45 when pad.configMode:
                                    pad.padResponse[3] = 1;
                                    pad.padResponse[4] = 2;
                                    pad.padResponse[5] = pad.analogMode ? (byte)1 : (byte)0;
                                    pad.padResponse[6] = 2;
                                    pad.padResponse[7] = 1;
                                    break;
                                case 0x47 when pad.configMode:
                                    pad.padResponse[5] = 2;
                                    pad.padResponse[7] = 1;
                                    break;
                                case 0x48 when pad.configMode:
                                    pad.padResponse[7] = 1;
                                    break;
                                case 0x4D when pad.configMode:
                                    pad.motorMap.CopyTo(pad.padResponse, 3);
                                    break;
                                case >= 0x40 and <= 0x4F when pad.configMode:
                                    break;
                                default:
                                    position = -1;
                                    break;
                            }
                            if (position == -1)
                                break;

                            response = pad.configMode ? (byte)0xF3 : pad.analogMode ? (byte)0x73 : (byte)0x41;
                            position = 2;
                            acknowledge = true;
                            break;
                        }

                        case >= 2 and <= 8:
                            switch (pad.padCommand)
                            {
                                case 0x43 when position == 3:
                                    if (input <= 1)
                                    {
                                        pad.configMode = input == 1;
                                        pad.padWatchdog = HWController.Clock;
                                    }
                                    break;
                                case 0x44 when position == 3:
                                    if (input <= 1)
                                        pad.analogMode = input == 1;
                                    break;
                                case 0x44 when position == 4:
                                    pad.analogLocked = (input & 3) == 3;
                                    break;
                                case 0x46 when position == 3:
                                    if (input <= 1)
                                    {
                                        pad.padResponse[5] = 1;
                                        pad.padResponse[6] = input == 0 ? (byte)2 : (byte)1;
                                        pad.padResponse[7] = input;
                                        pad.padResponse[8] = input == 0 ? (byte)0x0A : (byte)0x14;
                                    }
                                    break;
                                case 0x4C when position == 3:
                                    pad.padResponse[6] = input == 0 ? (byte)4 : input == 1 ? (byte)7 : (byte)0;
                                    break;
                                case 0x4D when position >= 3:
                                    pad.motorMap[position - 3] = input;
                                    break;
                            }

                            response = pad.padResponse[position++];
                            acknowledge = position < pad.responseLength;
                            if (!acknowledge)
                                position = -1;
                            break;
                    }
                }

                status |= 5;

                if (port == 0 && (control & 6) != 0)
                {
                    if (count[port] < 8)
                        receive[port, (read[port] + count[port]++) & 7] = response;
                    else
                        receive[port, (read[port] + 7) & 7] = response;

                    status |= 2;
                    // RXEN is a one-byte receive request. DTR continues to enable
                    // reception for an ordinary selected SIO0 peripheral.
                    RAM.HW_REGS[index + 2] &= ~0x00040000u;
                }

                if (acknowledge)
                {
                    ackPending = true;
                    ackCycles = 512;
                    // The byte may have completed before the end of this slice.
                    AdvanceAck(-transmitCycles[port]);
                }

                transmitCycles[port] = 0;
                UpdateInterrupt(port);
            }
        }
    }
}
