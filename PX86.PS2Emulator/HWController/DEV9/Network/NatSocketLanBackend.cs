using PX86;
using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class NatSocketLanBackend : ILanBackend
    {
        private readonly Action<byte[], int> receiveFrame;
        private readonly Func<byte[], int, bool> tryReceiveFrame;
        private readonly byte[] natMac = { 0x02, 0x50, 0x53, 0x32, 0x4E, 0x41 };
        private readonly byte[] ps2Mac = new byte[6];
        private readonly byte[] wireMac = new byte[6];
        private readonly byte[] guestIp = new byte[4];
        private readonly uint instanceId;
        private readonly List<Socket> readSockets = new List<Socket>();
        private readonly List<Socket> writeSockets = new List<Socket>();
        private readonly List<Socket> errorSockets = new List<Socket>();

        private ARP arp;
        private DHCP dhcp;
        private PeerLan peerLan;
        private UDP udp;
        private TCP tcp;
        private ICMP icmp;
        private bool open;
        private string details = "closed";
        private string lastError = string.Empty;

        public NatSocketLanBackend(Action<byte[], int> receiveFrame, Func<byte[], int, bool> tryReceiveFrame)
        {
            this.receiveFrame = receiveFrame;
            this.tryReceiveFrame = tryReceiveFrame;
            instanceId = CreateWireIdentity(wireMac);
        }

        public string Details => details;
        public string LastError => lastError;

        public bool Open(string adapterName)
        {
            Close();
            lastError = string.Empty;
            Array.Clear(guestIp, 0, guestIp.Length);

            arp = new ARP(receiveFrame, natMac, guestIp);
            dhcp = new DHCP(receiveFrame, SetError, ps2Mac, wireMac, natMac, guestIp);
            peerLan = new PeerLan(receiveFrame, SetError, ps2Mac, wireMac, natMac, guestIp, instanceId);
            udp = new UDP(receiveFrame, SetError, ps2Mac, natMac);
            tcp = new TCP(tryReceiveFrame, SetError, ps2Mac, natMac);
            icmp = new ICMP(receiveFrame, SetError, ps2Mac, natMac);

            bool dhcpRelay = dhcp.Open();
            bool peer = peerLan.Open();
            open = true;
            details = $"NAT/Socket DHCP-relay={(dhcpRelay ? "enabled" : "unavailable")} PeerLAN={(peer ? "enabled" : "unavailable")} TCP/UDP/ICMP=enabled";
            return true;
        }

        public bool Send(byte[] frame, int length)
        {
            if (!open || frame == null || length < 14 || length > frame.Length)
            {
                lastError = "Send called while NAT/socket backend is closed or frame length is invalid";
                return false;
            }

            Buffer.BlockCopy(frame, 6, ps2Mac, 0, 6);
            peerLan.Publish(frame, length);

            ushort etherType = IPv4.ReadBE16(frame, 12);
            if (etherType == IPv4.EtherTypeArp)
                return arp.Send(frame, length);

            if (etherType != IPv4.EtherTypeIPv4)
                return true;

            if (!IPv4.TryParse(frame, length, out IPv4.PacketInfo ip))
            {
                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 NET DROP] malformed IPv4 frame={length}");
                return true;
            }

            LearnGuestIp(frame, ip);

            if (dhcp.IsDhcpClientPacket(frame, ip))
                return dhcp.Send(frame, ip);

            switch (ip.Protocol)
            {
                case IPv4.ProtocolUdp:
                    return udp.Send(frame, length, ip);
                case IPv4.ProtocolTcp:
                    return tcp.Send(frame, length, ip);
                case IPv4.ProtocolIcmp:
                    return icmp.Send(frame, length, ip);
                default:
                    if (Dev9.DEBUG_DEV9)
                    {
                        ConsoleOutput.PrintLine(
                            ConsoleColor.DarkMagenta,
                            $"[DEV9 NET DROP] IPv4 protocol={ip.Protocol} {IPv4.FormatAddress(frame, ip.IpOffset + 12)} -> {IPv4.FormatAddress(frame, ip.IpOffset + 16)}");
                    }
                    return true;
            }
        }

        public void CheckNetworkQueue()
        {
            if (!open)
                return;

            readSockets.Clear();
            writeSockets.Clear();
            errorSockets.Clear();

            dhcp.AppendPollSockets(readSockets, writeSockets, errorSockets);
            peerLan.AppendPollSockets(readSockets, writeSockets, errorSockets);
            udp.AppendPollSockets(readSockets, writeSockets, errorSockets);
            tcp.AppendPollSockets(readSockets, writeSockets, errorSockets);
            icmp.AppendPollSockets(readSockets, writeSockets, errorSockets);

            if (readSockets.Count == 0 && writeSockets.Count == 0 && errorSockets.Count == 0)
                return;

            try
            {
                Socket.Select(
                    readSockets.Count == 0 ? null : readSockets,
                    writeSockets.Count == 0 ? null : writeSockets,
                    errorSockets.Count == 0 ? null : errorSockets,
                    0);
            }
            catch (Exception ex)
            {
                SetError(ex.Message);
                return;
            }

            dhcp.ProcessPollSockets(readSockets, writeSockets, errorSockets);
            peerLan.ProcessPollSockets(readSockets, writeSockets, errorSockets);
            udp.ProcessPollSockets(readSockets, writeSockets, errorSockets);
            tcp.ProcessPollSockets(readSockets, writeSockets, errorSockets);
            icmp.ProcessPollSockets(readSockets, writeSockets, errorSockets);
        }

        public void Dispose()
        {
            Close();
        }

        private void Close()
        {
            open = false;
            icmp?.Dispose();
            icmp = null;
            tcp?.Dispose();
            tcp = null;
            udp?.Dispose();
            udp = null;
            dhcp?.Dispose();
            dhcp = null;
            peerLan?.Dispose();
            peerLan = null;
            arp = null;
            readSockets.Clear();
            writeSockets.Clear();
            errorSockets.Clear();
            details = "closed";
        }

        private void LearnGuestIp(byte[] frame, IPv4.PacketInfo ip)
        {
            int source = ip.IpOffset + 12;
            if (IPv4.IsZeroAddress(frame, source))
                return;
            guestIp[0] = frame[source];
            guestIp[1] = frame[source + 1];
            guestIp[2] = frame[source + 2];
            guestIp[3] = frame[source + 3];
        }

        private void SetError(string error)
        {
            if (!string.IsNullOrWhiteSpace(error))
                lastError = error;
        }

        private static uint CreateWireIdentity(byte[] wireMac)
        {
            Span<byte> random = stackalloc byte[7];
            RandomNumberGenerator.Fill(random);
            wireMac[0] = 0x02;
            wireMac[1] = random[0];
            wireMac[2] = random[1];
            wireMac[3] = random[2];
            wireMac[4] = random[3];
            wireMac[5] = random[4];
            uint id = ((uint)random[3] << 24) | ((uint)random[4] << 16) | ((uint)random[5] << 8) | random[6];
            return id == 0 ? 1u : id;
        }
    }
}
