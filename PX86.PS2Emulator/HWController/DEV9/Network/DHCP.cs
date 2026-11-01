using PX86;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class DHCP : IDisposable
    {
        public const ushort ServerPort = 67;
        public const ushort ClientPort = 68;

        private const int MaxReceivePerCheck = 8;
        private const int MaxQueuedSends = 8;

        private readonly Action<byte[], int> receiveFrame;
        private readonly Action<string> setError;
        private readonly byte[] ps2Mac;
        private readonly byte[] wireMac;
        private readonly byte[] natMac;
        private readonly byte[] guestIp;
        private readonly HashSet<uint> pending = new HashSet<uint>();
        private readonly Queue<PendingSend> pendingSends = new Queue<PendingSend>();
        private readonly byte[] receiveBuffer = new byte[2048];
        private readonly IPEndPoint anyEndpoint = new IPEndPoint(IPAddress.Any, 0);
        private Socket socket;

        private sealed class PendingSend
        {
            public byte[] Data;
            public IPEndPoint Destination;
        }

        public DHCP(Action<byte[], int> receiveFrame, Action<string> setError, byte[] ps2Mac, byte[] wireMac, byte[] natMac, byte[] guestIp)
        {
            this.receiveFrame = receiveFrame;
            this.setError = setError;
            this.ps2Mac = ps2Mac;
            this.wireMac = wireMac;
            this.natMac = natMac;
            this.guestIp = guestIp;
        }


        public bool Open()
        {
            Close();
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
                socket.ExclusiveAddressUse = false;
                socket.Bind(new IPEndPoint(IPAddress.Any, ClientPort));
                socket.Blocking = false;
                return true;
            }
            catch (Exception ex)
            {
                setError(ex.Message);
                Close();
                return false;
            }
        }

        public bool IsDhcpClientPacket(byte[] frame, IPv4.PacketInfo ip)
        {
            if (ip.Protocol != IPv4.ProtocolUdp || ip.PayloadLength < 8)
                return false;
            int udp = ip.PayloadOffset;
            return IPv4.ReadBE16(frame, udp) == ClientPort && IPv4.ReadBE16(frame, udp + 2) == ServerPort;
        }

        public bool Send(byte[] frame, IPv4.PacketInfo ip)
        {
            if (!IsDhcpClientPacket(frame, ip))
                return false;

            int udp = ip.PayloadOffset;
            int udpLength = IPv4.ReadBE16(frame, udp + 4);
            if (udpLength < 8 || udpLength > ip.PayloadLength)
                return true;

            int bootp = udp + 8;
            int bootpLength = udpLength - 8;
            if (bootpLength < 240 || IPv4.ReadBE32(frame, bootp + 236) != 0x63825363u)
                return true;

            if (socket == null)
            {
                setError("DHCP relay socket is unavailable");
                return false;
            }

            byte[] packet = new byte[bootpLength];
            Buffer.BlockCopy(frame, bootp, packet, 0, bootpLength);
            uint xid = IPv4.ReadBE32(packet, 4);
            pending.Add(xid);

            if (packet[1] == 1 && packet[2] >= 6)
                Buffer.BlockCopy(wireMac, 0, packet, 28, 6);
            RewriteClientIdentifier(packet, wireMac);
            IPv4.WriteBE16(packet, 10, (ushort)(IPv4.ReadBE16(packet, 10) | 0x8000));

            int dst = ip.IpOffset + 16;
            IPAddress destination = IPAddress.Broadcast;
            if (!IPv4.IsZeroAddress(frame, dst) &&
                !(frame[dst] == 255 && frame[dst + 1] == 255 && frame[dst + 2] == 255 && frame[dst + 3] == 255))
            {
                destination = IPv4.ReadAddress(frame, dst);
            }

            if (Dev9.DEBUG_DEV9)
            {
                byte messageType = GetMessageType(packet, packet.Length);
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 DHCP TX] type={TypeName(messageType)} xid=0x{xid:X8} -> {destination}:67");
            }

            IPEndPoint endpoint = new IPEndPoint(destination, ServerPort);
            try
            {
                socket.SendTo(packet, endpoint);
                return true;
            }
            catch (SocketException ex) when (SocketUtil.IsWouldBlock(ex))
            {
                if (pendingSends.Count >= MaxQueuedSends)
                {
                    setError("DHCP send queue full");
                    return false;
                }
                pendingSends.Enqueue(new PendingSend { Data = packet, Destination = endpoint });
                return true;
            }
            catch (Exception ex)
            {
                setError(ex.Message);
                return false;
            }
        }

        public void AppendPollSockets(List<Socket> readSockets, List<Socket> writeSockets, List<Socket> errorSockets)
        {
            if (socket == null)
                return;

            if (pending.Count != 0)
                readSockets.Add(socket);
            if (pendingSends.Count != 0)
                writeSockets.Add(socket);
        }

        public void ProcessPollSockets(List<Socket> readSockets, List<Socket> writeSockets, List<Socket> errorSockets)
        {
            if (socket == null)
                return;

            if (writeSockets.Contains(socket))
                FlushSendsReady();

            if (!readSockets.Contains(socket))
                return;

            for (int i = 0; i < MaxReceivePerCheck; i++)
            {
                EndPoint remote = anyEndpoint;
                try
                {
                    int length = socket.ReceiveFrom(receiveBuffer, ref remote);
                    if (length <= 0)
                        break;
                    if (!(remote is IPEndPoint source) || source.AddressFamily != AddressFamily.InterNetwork ||
                        source.Port != ServerPort || length < 240 || IPv4.ReadBE32(receiveBuffer, 236) != 0x63825363u)
                        continue;

                    uint xid = IPv4.ReadBE32(receiveBuffer, 4);
                    if (!pending.Contains(xid))
                        continue;
                    if (receiveBuffer[1] == 1 && receiveBuffer[2] >= 6 && !MacEquals(receiveBuffer, 28, wireMac))
                        continue;

                    byte[] reply = new byte[length];
                    Buffer.BlockCopy(receiveBuffer, 0, reply, 0, length);
                    if (reply[1] == 1 && reply[2] >= 6)
                        Buffer.BlockCopy(ps2Mac, 0, reply, 28, 6);

                    byte type = GetMessageType(reply, length);
                    if (Dev9.DEBUG_DEV9)
                    {
                        string dns = GetIpv4Option(reply, length, 6);
                        ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 DHCP RX] type={TypeName(type)} xid=0x{xid:X8} server={source.Address} yiaddr={IPv4.FormatAddress(reply, 16)} dns-option={(dns ?? "none")}");
                    }

                    if (type == 2 || type == 5)
                        Buffer.BlockCopy(reply, 16, guestIp, 0, 4);
                    if (type == 5 || type == 6)
                        pending.Remove(xid);

                    InjectReply(source.Address, reply, length);
                }
                catch (SocketException ex) when (SocketUtil.IsWouldBlock(ex))
                {
                    break;
                }
                catch (Exception ex)
                {
                    setError(ex.Message);
                    break;
                }
            }
        }

        public void Dispose()
        {
            Close();
        }

        private void FlushSendsReady()
        {
            int guard = MaxQueuedSends;
            while (pendingSends.Count != 0 && guard-- != 0)
            {
                PendingSend item = pendingSends.Peek();
                try
                {
                    socket.SendTo(item.Data, item.Destination);
                    pendingSends.Dequeue();
                }
                catch (SocketException ex) when (SocketUtil.IsWouldBlock(ex))
                {
                    return;
                }
                catch (Exception ex)
                {
                    pendingSends.Dequeue();
                    setError(ex.Message);
                }
            }
        }

        private void Close()
        {
            try { socket?.Close(); } catch { }
            socket = null;
            pending.Clear();
            pendingSends.Clear();
        }

        private void InjectReply(IPAddress serverIp, byte[] bootp, int bootpLength)
        {
            byte[] udp = new byte[8 + bootpLength];
            IPv4.WriteBE16(udp, 0, ServerPort);
            IPv4.WriteBE16(udp, 2, ClientPort);
            IPv4.WriteBE16(udp, 4, (ushort)udp.Length);
            IPv4.WriteBE16(udp, 6, 0);
            Buffer.BlockCopy(bootp, 0, udp, 8, bootpLength);

            byte[] srcIp = serverIp.GetAddressBytes();
            byte[] dstIp = { 255, 255, 255, 255 };
            byte[] dstMac = { 255, 255, 255, 255, 255, 255 };
            byte[] frame = IPv4.BuildFrame(dstMac, natMac, srcIp, dstIp, IPv4.ProtocolUdp, udp, udp.Length);
            receiveFrame(frame, frame.Length);
        }

        private static void RewriteClientIdentifier(byte[] packet, byte[] mac)
        {
            if (packet.Length < 240 || IPv4.ReadBE32(packet, 236) != 0x63825363u)
                return;

            for (int opt = 240; opt < packet.Length;)
            {
                byte code = packet[opt++];
                if (code == 0)
                    continue;
                if (code == 255 || opt >= packet.Length)
                    break;

                int len = packet[opt++];
                if (opt + len > packet.Length)
                    break;

                if (code == 61 && len >= 7 && packet[opt] == 1)
                    Buffer.BlockCopy(mac, 0, packet, opt + 1, 6);
                opt += len;
            }
        }

        private static byte GetMessageType(byte[] packet, int length)
        {
            if (length < 240 || IPv4.ReadBE32(packet, 236) != 0x63825363u)
                return 0;

            for (int opt = 240; opt < length;)
            {
                byte code = packet[opt++];
                if (code == 0)
                    continue;
                if (code == 255 || opt >= length)
                    break;
                int len = packet[opt++];
                if (opt + len > length)
                    break;
                if (code == 53 && len >= 1)
                    return packet[opt];
                opt += len;
            }
            return 0;
        }

        private static string GetIpv4Option(byte[] packet, int length, byte wantedCode)
        {
            if (length < 240 || IPv4.ReadBE32(packet, 236) != 0x63825363u)
                return null;

            for (int opt = 240; opt < length;)
            {
                byte code = packet[opt++];
                if (code == 0)
                    continue;
                if (code == 255 || opt >= length)
                    break;
                int len = packet[opt++];
                if (opt + len > length)
                    break;
                if (code == wantedCode && len >= 4)
                    return IPv4.FormatAddress(packet, opt);
                opt += len;
            }
            return null;
        }

        private static bool MacEquals(byte[] data, int offset, byte[] mac)
        {
            for (int i = 0; i < 6; i++)
            {
                if (data[offset + i] != mac[i])
                    return false;
            }
            return true;
        }

        private static string TypeName(byte type)
        {
            return type switch
            {
                1 => "DISCOVER",
                2 => "OFFER",
                3 => "REQUEST",
                4 => "DECLINE",
                5 => "ACK",
                6 => "NAK",
                7 => "RELEASE",
                8 => "INFORM",
                _ => type.ToString()
            };
        }
    }
}
