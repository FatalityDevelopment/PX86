using PX86;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using static System.Net.Mime.MediaTypeNames;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class UsbKeyboard
    {
        internal const int Nak = -1, Stall = -2;
        private readonly object sync = new();
        private readonly bool[] keys = new bool[256];
        private readonly byte[] reports = new byte[64 * 8];
        private readonly byte[] currentReport = new byte[8];
        private readonly byte[] control = new byte[256];
        private int reportHead, reportCount, controlLength, controlOffset, expectedLength;
        private byte request, requestType;
        private ushort value;
        private bool controlValid, controlIn, statusStage, halted;
        private byte configuration, protocol = 1, idle;
        private uint lastReportFrame;
        public static bool IsSendingMessage = false;
        private string SendMessageBuffer;
        public static bool SendingMessageState = false;
        public static bool SentMessageShifted = false;
        public static uint SendMessageDelay = 2750;
        public byte Address { get; private set; }
        public byte Leds { get; private set; }

        private static readonly byte[] DeviceDescriptor =
            { 18, 1, 0x10, 1, 0, 0, 0, 8, 0, 0, 0, 0, 0, 1, 1, 2, 0, 1 };
        // Boot and report protocols intentionally share the standard eight-byte keyboard report.
        private static readonly byte[] ReportDescriptor =
        {
            0x05, 1, 0x09, 6, 0xA1, 1, 0x05, 7, 0x19, 0xE0, 0x29, 0xE7,
            0x15, 0, 0x25, 1, 0x75, 1, 0x95, 8, 0x81, 2,
            0x95, 1, 0x75, 8, 0x81, 1,
            0x95, 5, 0x75, 1, 0x05, 8, 0x19, 1, 0x29, 5, 0x91, 2,
            0x95, 1, 0x75, 3, 0x91, 1,
            0x95, 6, 0x75, 8, 0x15, 0, 0x25, 0x65, 0x05, 7, 0x19, 0, 0x29, 0x65, 0x81, 0, 0xC0
        };
        private static readonly byte[] ConfigurationDescriptor =
        {
            9, 2, 34, 0, 1, 1, 0, 0x80, 50,
            9, 4, 0, 0, 1, 3, 1, 1, 0,
            9, 0x21, 0x11, 1, 0, 1, 0x22, (byte)ReportDescriptor.Length, 0,
            7, 5, 0x81, 3, 8, 0, 10
        };

        public void ResetBus()
        {
            Address = configuration = idle = Leds = 0;
            protocol = 1;
            halted = controlValid = statusStage = false;
            controlOffset = controlLength = expectedLength = 0;
            lastReportFrame = 0;
            lock (sync)
            {
                reportHead = reportCount = 0;
                QueueReport();
            }
        }

        // Generate the same host key transitions as physical keyboard input.
        public static void SendMessage(string text, uint delay = 2750)
        {
            UsbKeyboard keyboard = SIO2.KeyboardPad.UsbKeyboard;

            keyboard.SendMessageBuffer = text;
            SendingMessageState = false;
            SentMessageShifted = false;
            IsSendingMessage = true;
            SendMessageDelay = delay;

            SendMessageNext();
        }

        private static void ConsumeMessageBuffer()
        {
            UsbKeyboard keyboard = SIO2.KeyboardPad.UsbKeyboard;

            keyboard.SendMessageBuffer = keyboard.SendMessageBuffer.Substring(1);

            if (keyboard.SendMessageBuffer.Length == 0 && !SentMessageShifted)
                IsSendingMessage = false;
        }


        public static void SendMessageNext()
        {
            if (!IsSendingMessage) return;

            UsbKeyboard keyboard = SIO2.KeyboardPad.UsbKeyboard;
            if (string.IsNullOrEmpty(keyboard.SendMessageBuffer))
            {
                if (SentMessageShifted)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Gray, $"[Send Message] Sent 'SHIFT' up");

                    keyboard.SetKey("LeftShift", false);
                    SentMessageShifted = false;
                }

                IsSendingMessage = false;
                return;
            }

            char NextCharacter = keyboard.SendMessageBuffer[0];

            bool shift = NextCharacter is >= 'A' and <= 'Z' or '!' or '@' or '#' or '$' or '%' or '^' or '&' or '*' or '(' or ')' or '_' or '+' or '{' or '}' or '|' or ':' or '"' or '~' or '<' or '>' or '?';

            char baseKey = NextCharacter switch
            {
                '!' => '1',
                '@' => '2',
                '#' => '3',
                '$' => '4',
                '%' => '5',
                '^' => '6',
                '&' => '7',
                '*' => '8',
                '(' => '9',
                ')' => '0',
                '_' => '-',
                '+' => '=',
                '{' => '[',
                '}' => ']',
                '|' => '\\',
                ':' => ';',
                '"' => '\'',
                '~' => '`',
                '<' => ',',
                '>' => '.',
                '?' => '/',
                _ => NextCharacter
            };

            string key = baseKey switch
            {
                >= 'a' and <= 'z' => char.ToUpperInvariant(baseKey).ToString(),
                >= 'A' and <= 'Z' or >= '0' and <= '9' => baseKey.ToString(),
                '\r' or '\n' => "Enter",
                '\t' => "Tab",
                '\b' => "Backspace",
                ' ' => "Space",
                '-' => "Minus",
                '=' => "Equals",
                '[' => "LeftBracket",
                ']' => "RightBracket",
                '\\' => "Backslash",
                ';' => "Semicolon",
                '\'' => "Quote",
                '`' => "Backquote",
                ',' => "Comma",
                '.' => "Period",
                '/' => "Slash",
                _ => null
            };

            if (key == null)
            {
                keyboard.SendMessageBuffer = "";
                IsSendingMessage = false;
                SendingMessageState = false;

                if (SentMessageShifted)
                {
                    keyboard.SetKey("LeftShift", false);
                    SentMessageShifted = false;
                }

                return;
            }

            if (shift != SentMessageShifted && !SendingMessageState)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Gray, $"[Send Message] Sent 'SHIFT' {(shift ? "down" : "up")}");

                keyboard.SetKey("LeftShift", shift);
                SentMessageShifted = shift;
            }
            else
            {
                SendingMessageState = !SendingMessageState;
                ConsoleOutput.PrintLine(ConsoleColor.Gray, $"[Send Message] Sent '{NextCharacter}' {(SendingMessageState ? "down" : "up")}");

                keyboard.SetKey(key, SendingMessageState);

                if (!SendingMessageState) ConsumeMessageBuffer();
            }

            HWController.instance.ScheduleEvent(SendMessageDelay, SendMessageNext);
        }


        public void SetKey(string name, bool pressed)
        {
            int usage = Usage(name);
            if (usage == 0) return;
            lock (sync)
            {
                if (keys[usage] == pressed) return;
                keys[usage] = pressed;
                QueueReport();
            }
        }

        public void ReleaseAll()
        {
            lock (sync)
            {
                Array.Clear(keys);
                reportHead = reportCount = 0;
                QueueReport();
            }
        }

        private void QueueReport()
        {
            Array.Clear(currentReport);
            int count = 0;
            for (int usage = 4; usage <= 0x65; usage++)
                if (keys[usage])
                {
                    if (count < 6) currentReport[2 + count] = (byte)usage;
                    count++;
                }
            if (count > 6) currentReport.AsSpan(2).Fill(1); // HID ErrorRollOver
            for (int i = 0; i < 8; i++) if (keys[0xE0 + i]) currentReport[0] |= (byte)(1 << i);
            if (reportCount == 64) { reportHead = (reportHead + 1) & 63; reportCount--; }
            currentReport.CopyTo(reports, ((reportHead + reportCount) & 63) * 8);
            reportCount++;
        }

        public int Transfer(int endpoint, int pid, Span<byte> packet, uint frame)
        {
            if (endpoint == 1)
            {
                if (pid != 2 || configuration == 0 || halted) return Stall;
                if (packet.Length < 8) return Stall;
                lock (sync)
                {
                    if (reportCount == 0 && (idle == 0 || unchecked(frame - lastReportFrame) < idle * 4u)) return Nak;
                    if (reportCount != 0)
                    {
                        reports.AsSpan(reportHead * 8, 8).CopyTo(packet);
                        reportHead = (reportHead + 1) & 63;
                        reportCount--;
                    }
                    else currentReport.CopyTo(packet);
                }
                lastReportFrame = frame;
                return 8;
            }
            if (endpoint != 0) return Stall;
            if (pid == 0)
            {
                controlValid = false;
                if (packet.Length != 8) return Stall;
                requestType = packet[0]; request = packet[1];
                value = BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]);
                ushort index = BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]);
                expectedLength = BinaryPrimitives.ReadUInt16LittleEndian(packet[6..]);
                controlOffset = controlLength = 0;
                controlIn = (requestType & 0x80) != 0;
                statusStage = expectedLength == 0;
                if (!Setup(index)) return Stall;
                controlLength = Math.Min(controlLength, expectedLength);
                controlValid = true;
                return 8;
            }
            if (!controlValid) return Stall;
            if (statusStage)
            {
                if (pid != (controlIn ? 1 : 2) || (pid == 1 && packet.Length != 0)) return Stall;
                CommitControl();
                controlValid = false;
                return 0;
            }
            if (controlIn)
            {
                if (pid != 2) return Stall;
                int length = Math.Min(packet.Length, controlLength - controlOffset);
                control.AsSpan(controlOffset, length).CopyTo(packet);
                controlOffset += length;
                if (controlOffset == expectedLength || length < packet.Length) statusStage = true;
                return length;
            }
            if (pid != 1 || controlOffset + packet.Length > expectedLength || expectedLength > control.Length) return Stall;
            packet.CopyTo(control.AsSpan(controlOffset));
            controlOffset += packet.Length;
            if (controlOffset == expectedLength) statusStage = true;
            return packet.Length;
        }

        private bool Setup(ushort index)
        {
            if (request == 6 && (requestType == 0x80 || requestType == 0x81))
            {
                int type = value >> 8, id = value & 255;
                ReadOnlySpan<byte> descriptor;
                if (type == 1 && id == 0 && requestType == 0x80 && index == 0) descriptor = DeviceDescriptor;
                else if (type == 2 && id == 0 && requestType == 0x80 && index == 0) descriptor = ConfigurationDescriptor;
                else if (type == 0x21 && id == 0 && requestType == 0x81 && index == 0) descriptor = ConfigurationDescriptor.AsSpan(18, 9);
                else if (type == 0x22 && id == 0 && requestType == 0x81 && index == 0) descriptor = ReportDescriptor;
                else if (type == 3 && requestType == 0x80 && (index == 0 || index == 0x409))
                {
                    if (id == 0) { control[0] = 4; control[1] = 3; control[2] = 9; control[3] = 4; controlLength = 4; return true; }
                    string text = id switch { 1 => "PX86", 2 => "USB Keyboard", _ => "" };
                    if (text.Length == 0) return false;
                    controlLength = 2 + Encoding.Unicode.GetBytes(text, control.AsSpan(2));
                    control[0] = (byte)controlLength; control[1] = 3; return true;
                }
                else return false;
                descriptor.CopyTo(control); controlLength = descriptor.Length; return true;
            }
            if (requestType == 0 && request == 5) return value < 128 && index == 0 && expectedLength == 0;
            if (requestType == 0 && request == 9) return value <= 1 && index == 0 && expectedLength == 0;
            if (requestType == 0x80 && request == 8 && value == 0 && index == 0 && expectedLength == 1)
            { control[0] = configuration; controlLength = 1; return true; }
            if (request == 0 && value == 0 && expectedLength == 2 &&
                ((requestType == 0x80 && index == 0) || (requestType == 0x81 && index == 0 && configuration != 0) ||
                (requestType == 0x82 && (index == 0 || index == 0x80 || (index == 0x81 && configuration != 0)))))
            { control[0] = (byte)(index == 0x81 && halted ? 1 : 0); control[1] = 0; controlLength = 2; return true; }
            if (requestType == 2 && request is 1 or 3 && index == 0x81 && value == 0 && expectedLength == 0 && configuration != 0) return true;
            if (configuration == 0 || index != 0) return false;
            if (requestType == 0x81 && request == 10 && value == 0 && expectedLength == 1)
            { control[0] = 0; controlLength = 1; return true; }
            if (requestType == 1 && request == 11) return value == 0 && expectedLength == 0;
            if (requestType == 0xA1 && request == 1 && value == 0x0100)
            { lock (sync) currentReport.CopyTo(control, 0); controlLength = 8; return true; }
            if (requestType == 0xA1 && request == 1 && value == 0x0200)
            { control[0] = Leds; controlLength = 1; return true; }
            if (requestType == 0x21 && request == 9) return value == 0x0200 && expectedLength == 1;
            if (requestType == 0x21 && request == 10) return (value & 255) == 0 && expectedLength == 0;
            if (requestType == 0x21 && request == 11) return value <= 1 && expectedLength == 0;
            if (requestType == 0xA1 && request == 2 && value == 0 && expectedLength == 1)
            { control[0] = idle; controlLength = 1; return true; }
            if (requestType == 0xA1 && request == 3 && value == 0 && expectedLength == 1)
            { control[0] = protocol; controlLength = 1; return true; }
            return false;
        }

        private void CommitControl()
        {
            if (requestType == 0 && request == 5) Address = (byte)value;
            if (requestType == 0 && request == 9) { configuration = (byte)value; halted = false; }
            if (requestType == 2 && request is 1 or 3) halted = request == 3;
            if (requestType == 0x21)
                switch (request)
                {
                    case 9: Leds = (byte)(control[0] & 31); break;
                    case 10: idle = (byte)(value >> 8); break;
                    case 11: protocol = (byte)value; break;
                }
        }

        internal void Save(BinaryWriter writer)
        {
            lock (sync)
            {
                writer.Write(Address); writer.Write(configuration); writer.Write(protocol); writer.Write(idle);
                writer.Write(Leds); writer.Write(halted); writer.Write(lastReportFrame);
                writer.Write(controlLength); writer.Write(controlOffset); writer.Write(expectedLength);
                writer.Write(request); writer.Write(requestType); writer.Write(value);
                writer.Write(controlValid); writer.Write(controlIn); writer.Write(statusStage); writer.Write(control);
            }
        }

        internal bool Load(BinaryReader reader)
        {
            Address = reader.ReadByte(); configuration = reader.ReadByte(); protocol = reader.ReadByte(); idle = reader.ReadByte();
            Leds = reader.ReadByte(); halted = reader.ReadBoolean(); lastReportFrame = reader.ReadUInt32();
            controlLength = reader.ReadInt32(); controlOffset = reader.ReadInt32(); expectedLength = reader.ReadInt32();
            request = reader.ReadByte(); requestType = reader.ReadByte(); value = reader.ReadUInt16();
            controlValid = reader.ReadBoolean(); controlIn = reader.ReadBoolean(); statusStage = reader.ReadBoolean();
            if (reader.Read(control, 0, control.Length) != control.Length || controlLength < 0 || controlLength > control.Length ||
                controlOffset < 0 || controlOffset > control.Length || expectedLength < 0 || expectedLength > 65535 ||
                Address > 127 || configuration > 1 || protocol > 1) return false;
            ReleaseAll(); // Physical host keys are not replayed from a save state.
            return true;
        }

        private static int Usage(string name)
        {
            if (name.Length == 1)
            {
                char c = char.ToUpperInvariant(name[0]);
                if (c >= 'A' && c <= 'Z') return c - 'A' + 4;
                if (c >= '1' && c <= '9') return c - '1' + 0x1E;
                if (c == '0') return 0x27;
            }
            if (name.Length <= 3 && name.StartsWith('F') && int.TryParse(name.AsSpan(1), out int fn) && fn >= 1 && fn <= 12) return 0x39 + fn;
            return name switch
            {
                "Enter" => 0x28, "Escape" => 0x29, "Backspace" => 0x2A, "Tab" => 0x2B, "Space" => 0x2C,
                "Minus" => 0x2D, "Equals" => 0x2E, "LeftBracket" => 0x2F, "RightBracket" => 0x30,
                "Backslash" => 0x31, "Semicolon" => 0x33, "Quote" => 0x34, "Backquote" => 0x35,
                "Comma" => 0x36, "Period" => 0x37, "Slash" => 0x38, "CapsLock" => 0x39,
                "PrintScreen" => 0x46, "ScrollLock" => 0x47, "Pause" => 0x48,
                "Insert" => 0x49, "Home" => 0x4A, "PageUp" => 0x4B, "Delete" => 0x4C,
                "End" => 0x4D, "PageDown" => 0x4E, "Right" => 0x4F, "Left" => 0x50, "Down" => 0x51, "Up" => 0x52,
                "NumLock" => 0x53, "Divide" => 0x54, "Multiply" => 0x55, "Subtract" => 0x56, "Add" => 0x57,
                "NumPadEnter" => 0x58, "NumPad1" => 0x59, "NumPad2" => 0x5A, "NumPad3" => 0x5B,
                "NumPad4" => 0x5C, "NumPad5" => 0x5D, "NumPad6" => 0x5E, "NumPad7" => 0x5F,
                "NumPad8" => 0x60, "NumPad9" => 0x61, "NumPad0" => 0x62, "Decimal" => 0x63,
                "NonUsBackslash" => 0x64, "Application" => 0x65,
                "LeftControl" => 0xE0, "LeftShift" => 0xE1, "LeftAlt" => 0xE2, "LeftWindows" => 0xE3,
                "RightControl" => 0xE4, "RightShift" => 0xE5, "RightAlt" => 0xE6, "RightWindows" => 0xE7,
                _ => 0
            };
        }
    }
}
