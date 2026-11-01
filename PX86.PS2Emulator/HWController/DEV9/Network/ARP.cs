using PX86;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class ARP
    {
        private readonly Action<byte[], int> receiveFrame;
        private readonly byte[] natMac;
        private readonly byte[] guestIp;

        public ARP(Action<byte[], int> receiveFrame, byte[] natMac, byte[] guestIp)
        {
            this.receiveFrame = receiveFrame;
            this.natMac = natMac;
            this.guestIp = guestIp;
        }

        public bool Send(byte[] frame, int length)
        {
            if (length < 42 || IPv4.ReadBE16(frame, 14) != 1 || IPv4.ReadBE16(frame, 16) != IPv4.EtherTypeIPv4 ||
                frame[18] != 6 || frame[19] != 4 || IPv4.ReadBE16(frame, 20) != 1)
                return true;

            const int arp = 14;
            int senderIp = arp + 14;
            int targetIp = arp + 24;

            if (Dev9.DEBUG_DEV9)
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 ARP TX] who-has {IPv4.FormatAddress(frame, targetIp)} tell {IPv4.FormatAddress(frame, senderIp)}");

            if (IPv4.IsZeroAddress(frame, senderIp) || IPv4.AddressEquals(frame, senderIp, frame, targetIp))
                return true;

            if (!IPv4.IsZeroAddress(guestIp, 0) && IPv4.AddressEquals(frame, targetIp, guestIp, 0))
                return true;

            byte[] response = new byte[42];
            Buffer.BlockCopy(frame, 6, response, 0, 6);
            Buffer.BlockCopy(natMac, 0, response, 6, 6);
            IPv4.WriteBE16(response, 12, IPv4.EtherTypeArp);
            IPv4.WriteBE16(response, 14, 1);
            IPv4.WriteBE16(response, 16, IPv4.EtherTypeIPv4);
            response[18] = 6;
            response[19] = 4;
            IPv4.WriteBE16(response, 20, 2);
            Buffer.BlockCopy(natMac, 0, response, 22, 6);
            Buffer.BlockCopy(frame, targetIp, response, 28, 4);
            Buffer.BlockCopy(frame, 22, response, 32, 6);
            Buffer.BlockCopy(frame, senderIp, response, 38, 4);

            if (Dev9.DEBUG_DEV9)
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 ARP RX] {IPv4.FormatAddress(frame, targetIp)} is-at {IPv4.FormatMac(natMac)} -> {IPv4.FormatAddress(frame, senderIp)}");
            receiveFrame(response, response.Length);
            return true;
        }
    }
}
