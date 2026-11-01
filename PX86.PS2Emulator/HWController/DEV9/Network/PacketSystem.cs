using PX86;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class PacketSystem : IDisposable
    {
        internal readonly UDP udp;
        internal readonly TCP tcp;
        internal readonly ICMP icmp;

        public PacketSystem(Action<byte[], int> receiveFrame, Action<string> setError, byte[] ps2Mac, byte[] natMac)
        {
            udp = new UDP(receiveFrame, setError, ps2Mac, natMac);
            tcp = new TCP(receiveFrame, setError, ps2Mac, natMac);
            icmp = new ICMP(receiveFrame, setError, ps2Mac, natMac);
        }

        public bool Send(byte[] frame, int length, IPv4.PacketInfo ip)
        {
            return ip.Protocol switch
            {
                IPv4.ProtocolUdp => udp.Send(frame, length, ip),
                IPv4.ProtocolTcp => tcp.Send(frame, length, ip),
                IPv4.ProtocolIcmp => icmp.Send(frame, length, ip),
                _ => Unsupported(frame, ip)
            };
        }

        public void Dispose()
        {
            icmp.Dispose();
            tcp.Dispose();
            udp.Dispose();
        }

        private static bool Unsupported(byte[] frame, IPv4.PacketInfo ip)
        {
            if (Dev9.DEBUG_DEV9)
            {
                ConsoleOutput.PrintLine(
                    ConsoleColor.DarkMagenta,
                    $"[DEV9 NET DROP] IPv4 protocol={ip.Protocol} {IPv4.FormatAddress(frame, ip.IpOffset + 12)} -> {IPv4.FormatAddress(frame, ip.IpOffset + 16)}");
            }
            return true;
        }
    }
}
