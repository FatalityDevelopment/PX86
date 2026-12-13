using System;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class RTC
    {
        public void Write(ushort value, ushort mask)
        {
            ushort previous = port;
            port = (ushort)((port & ~mask) | (value & mask));
            if ((port & 4) == 0)
            {
                if ((previous & 4) != 0 && valid && !reading && bit >= 8 + length * 8)
                    Commit();
                bit = length = 0;
                valid = false;
                output = 0;
                return;
            }
            if ((previous & 4) == 0)
            {
                bit = length = 0;
                command = 0;
                output = 0;
                valid = false;
                Array.Clear(transfer);
                return;
            }
            if ((previous & 2) == 0 || (port & 2) != 0) return;
            if (bit < 8)
            {
                if ((port & 0x10) == 0) return;
                command |= (byte)((port & 1) << bit);
                if (++bit == 8) Decode();
                return;
            }
            if (!valid || bit >= 8 + length * 8) return;
            int index = bit - 8;
            if (reading)
            {
                output = (byte)((transfer[index >> 3] >> (index & 7)) & 1);
            }
            else if ((port & 0x10) != 0)
                transfer[index >> 3] |= (byte)((port & 1) << (index & 7));
            bit++;
        }

        private void Decode()
        {
            // Seiko commands may be transmitted in either documented bit order.
            if ((command & 15) != 6 && (command >> 4) == 6)
            {
                byte reversed = 0;
                for (int i = 0; i < 8; i++) reversed |= (byte)(((command >> i) & 1) << (7 - i));
                command = reversed;
            }
            if ((command & 15) != 6) return;
            valid = true;
            reading = (command & 0x80) != 0;
            register = (command >> 4) & 7;
            length = register switch { 2 => 7, 6 => 3, 1 => (status2 & 4) != 0 ? 3 : 1, 5 => 3, _ => 1 };
            if (!reading) return;
            switch (register)
            {
                case 0: transfer[0] = status1; status1 &= 15; break;
                case 4: transfer[0] = status2; break;
                case 2: case 6: ReadClock(); break;
                case 1:
                    if (length == 1) transfer[0] = alarm1[2];
                    else Array.Copy(alarm1, transfer, 3);
                    break;
                case 5: Array.Copy(alarm2, transfer, 3); break;
                case 3: transfer[0] = adjustment; break;
                case 7: transfer[0] = free; break;
            }
        }

        private void Commit()
        {
            switch (register)
            {
                case 0:
                    if ((transfer[0] & 1) != 0)
                    {
                        status2 = adjustment = free = 0;
                        Array.Clear(alarm1);
                        Array.Clear(alarm2);
                    }
                    status1 = (byte)((status1 & 0xF0) | (transfer[0] & 0x0E));
                    break;
                case 4: status2 = transfer[0]; break;
                case 2: case 6: SetClock(); break;
                case 1:
                    if (length == 1) alarm1[2] = transfer[0];
                    else Array.Copy(transfer, alarm1, 3);
                    break;
                case 5: Array.Copy(transfer, alarm2, 3); break;
                case 3: adjustment = transfer[0]; break;
                case 7: free = transfer[0]; break;
            }
        }
    }
}
