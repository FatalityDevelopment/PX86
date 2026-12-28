using PX86;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class UDP : IDisposable
    {
        private const int MaxPollDatagramsPerMapping = 32;
        private const int MaxQueuedSendsPerMapping = 64;

        private readonly Action<byte[], int> receiveFrame;
        internal readonly Action<string> setError;
        private readonly byte[] ps2Mac;
        private readonly byte[] natMac;
        private readonly Dictionary<ushort, Mapping> mappings = new Dictionary<ushort, Mapping>();
        private readonly List<Mapping> pollMappings = new List<Mapping>();
        private readonly Dictionary<Socket, Mapping> socketMappings = new Dictionary<Socket, Mapping>();
        private readonly byte[] injectFrame = new byte[1514];

        public UDP(Action<byte[], int> receiveFrame, Action<string> setError, byte[] ps2Mac, byte[] natMac)
        {
            this.receiveFrame = receiveFrame;
            this.setError = setError;
            this.ps2Mac = ps2Mac;
            this.natMac = natMac;
        }

        public bool Send(byte[] frame, int length, IPv4.PacketInfo ip)
        {
            int udp = ip.PayloadOffset;
            if (ip.PayloadLength < 8 || udp + 8 > length)
                return false;

            int udpLength = IPv4.ReadBE16(frame, udp + 4);
            if (udpLength < 8 || udp + udpLength > ip.IpOffset + ip.TotalLength)
                return false;

            ushort sourcePort = IPv4.ReadBE16(frame, udp);
            ushort destinationPort = IPv4.ReadBE16(frame, udp + 2);
            int payload = udp + 8;
            int payloadLength = udpLength - 8;
            uint destinationIp = IPv4.ReadBE32(frame, ip.IpOffset + 16);

            if (!mappings.TryGetValue(sourcePort, out Mapping mapping))
            {
                mapping = new Mapping(this, sourcePort);
                mappings[sourcePort] = mapping;
                pollMappings.Add(mapping);
                socketMappings[mapping.Socket] = mapping;
                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 UDP] open guest-port={sourcePort}");
            }

            mapping.SetGuestIp(frame, ip.IpOffset + 12);
            return mapping.Send(destinationIp, destinationPort, frame, payload, payloadLength);
        }

        public void AppendPollSockets(List<Socket> readSockets, List<Socket> writeSockets, List<Socket> errorSockets)
        {
            for (int i = 0; i < pollMappings.Count; i++)
            {
                Mapping mapping = pollMappings[i];
                if (mapping.Disposed)
                    continue;

                readSockets.Add(mapping.Socket);
                if (mapping.HasPendingSends)
                    writeSockets.Add(mapping.Socket);
            }
        }

        public void ProcessPollSockets(List<Socket> readSockets, List<Socket> writeSockets, List<Socket> errorSockets)
        {
            for (int i = 0; i < writeSockets.Count; i++)
            {
                if (socketMappings.TryGetValue(writeSockets[i], out Mapping mapping) && !mapping.Disposed)
                    mapping.FlushSendsReady();
            }

            for (int i = 0; i < readSockets.Count; i++)
            {
                if (socketMappings.TryGetValue(readSockets[i], out Mapping mapping) && !mapping.Disposed)
                    mapping.ReceiveReady();
            }
        }

        public void Dispose()
        {
            for (int i = 0; i < pollMappings.Count; i++)
                pollMappings[i].Dispose();

            mappings.Clear();
            pollMappings.Clear();
            socketMappings.Clear();
        }

        private void Inject(ushort guestPort, byte[] guestIp, IPEndPoint source, ushort sourcePort, byte[] payload, int length)
        {
            if (source.AddressFamily != AddressFamily.InterNetwork || length < 0 || length > 1472 || IPv4.IsZeroAddress(guestIp, 0))
                return;

            int frameLength = 14 + 20 + 8 + length;
            byte[] frame = injectFrame;

            Buffer.BlockCopy(ps2Mac, 0, frame, 0, 6);
            Buffer.BlockCopy(natMac, 0, frame, 6, 6);
            IPv4.WriteBE16(frame, 12, IPv4.EtherTypeIPv4);

            const int ip = 14;
            frame[ip] = 0x45;
            frame[ip + 1] = 0;
            IPv4.WriteBE16(frame, ip + 2, (ushort)(20 + 8 + length));
            IPv4.WriteBE16(frame, ip + 4, 0);
            IPv4.WriteBE16(frame, ip + 6, 0x4000);
            frame[ip + 8] = 64;
            frame[ip + 9] = IPv4.ProtocolUdp;
            IPv4.WriteBE16(frame, ip + 10, 0);
            if (!source.Address.TryWriteBytes(frame.AsSpan(ip + 12, 4), out int sourceBytes) || sourceBytes != 4)
                return;
            Buffer.BlockCopy(guestIp, 0, frame, ip + 16, 4);
            IPv4.WriteBE16(frame, ip + 10, IPv4.Checksum(frame, ip, 20));

            const int udp = ip + 20;
            IPv4.WriteBE16(frame, udp, sourcePort);
            IPv4.WriteBE16(frame, udp + 2, guestPort);
            IPv4.WriteBE16(frame, udp + 4, (ushort)(8 + length));
            IPv4.WriteBE16(frame, udp + 6, 0);
            if (length != 0)
                Buffer.BlockCopy(payload, 0, frame, udp + 8, length);

            ushort checksum = IPv4.TransportChecksum(frame, ip + 12, guestIp, 0, IPv4.ProtocolUdp, frame, udp, 8 + length);
            if (checksum == 0)
                checksum = 0xFFFF;
            IPv4.WriteBE16(frame, udp + 6, checksum);

            if (Dev9.DEBUG_DEV9)
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 UDP RX] {source.Address}:{sourcePort} -> {IPv4.FormatAddress(guestIp, 0)}:{guestPort} bytes={length}");
            receiveFrame(frame, frameLength);
        }

        private sealed class PendingSend
        {
            public byte[] Data;
            public IPEndPoint Destination;
        }

        private sealed class Mapping : IDisposable
        {
            private readonly UDP owner;
            private readonly ushort guestPort;
            private readonly byte[] guestIp = new byte[4];
            private readonly Socket socket;
            private readonly Queue<PendingSend> pendingSends = new Queue<PendingSend>();
            private readonly byte[] receiveBuffer = new byte[2048];
            private readonly IPEndPoint anyEndpoint = new IPEndPoint(IPAddress.Any, 0);
            private IPEndPoint lastEndpoint;
            private uint lastDestinationIp;
            private ushort lastDestinationPort;
            private int dnsPort; // Where its DNS requests went; replies from there are from port 53 to the guest.
            private bool disposed;

            public Socket Socket => socket;
            public bool HasPendingSends => pendingSends.Count != 0;
            public bool Disposed => disposed;

            public Mapping(UDP owner, ushort guestPort)
            {
                this.owner = owner;
                this.guestPort = guestPort;
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
                socket.ExclusiveAddressUse = true;
                try
                {
                    socket.Bind(new IPEndPoint(IPAddress.Any, guestPort));
                }
                catch
                {
                    socket.Bind(new IPEndPoint(IPAddress.Any, 0));
                }
                socket.Blocking = false;
            }

            public void SetGuestIp(byte[] frame, int offset)
            {
                if (IPv4.IsZeroAddress(frame, offset))
                    return;
                guestIp[0] = frame[offset];
                guestIp[1] = frame[offset + 1];
                guestIp[2] = frame[offset + 2];
                guestIp[3] = frame[offset + 3];
            }

            public bool Send(uint destinationIp, ushort destinationPort, byte[] frame, int payload, int payloadLength)
            {
                if (disposed)
                    return false;

                if (destinationPort == 53)
                {
                    destinationPort = NetworkSettings.RePort(destinationPort);
                    dnsPort = destinationPort;
                }
                IPEndPoint endpoint = GetEndpoint(destinationIp, destinationPort);

                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 UDP TX] {guestPort} -> {endpoint.Address}:{destinationPort} bytes={payloadLength}");

                try
                {
                    socket.SendTo(frame, payload, payloadLength, SocketFlags.None, endpoint);
                    return true;
                }
                catch (SocketException ex) when (SocketUtil.IsWouldBlock(ex))
                {
                    if (pendingSends.Count >= MaxQueuedSendsPerMapping)
                    {
                        owner.setError($"UDP send queue full for guest port {guestPort}");
                        return false;
                    }

                    byte[] data = new byte[payloadLength];
                    if (payloadLength != 0)
                        Buffer.BlockCopy(frame, payload, data, 0, payloadLength);
                    pendingSends.Enqueue(new PendingSend { Data = data, Destination = endpoint });
                    return true;
                }
                catch (Exception ex)
                {
                    owner.setError(ex.Message);
                    return false;
                }
            }

            public void FlushSendsReady()
            {
                int guard = MaxQueuedSendsPerMapping;
                while (pendingSends.Count != 0 && guard-- != 0)
                {
                    PendingSend pending = pendingSends.Peek();
                    try
                    {
                        socket.SendTo(pending.Data, pending.Destination);
                        pendingSends.Dequeue();
                    }
                    catch (SocketException ex) when (SocketUtil.IsWouldBlock(ex))
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        pendingSends.Dequeue();
                        owner.setError(ex.Message);
                    }
                }
            }

            public void ReceiveReady()
            {
                for (int i = 0; i < MaxPollDatagramsPerMapping; i++)
                {
                    EndPoint remote = anyEndpoint;
                    try
                    {
                        int length = socket.ReceiveFrom(receiveBuffer, 0, receiveBuffer.Length, SocketFlags.None, ref remote);
                        if (length <= 0)
                            break;
                        if (remote is IPEndPoint endpoint)
                            owner.Inject(guestPort, guestIp, endpoint, endpoint.Port == dnsPort ? (ushort)53 : (ushort)endpoint.Port, receiveBuffer, length);
                    }
                    catch (SocketException ex) when (SocketUtil.IsWouldBlock(ex))
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        owner.setError(ex.Message);
                        break;
                    }
                }
            }

            private IPEndPoint GetEndpoint(uint destinationIp, ushort destinationPort)
            {
                if (lastEndpoint != null && lastDestinationIp == destinationIp && lastDestinationPort == destinationPort)
                    return lastEndpoint;

                byte[] address =
                {
                    (byte)(destinationIp >> 24),
                    (byte)(destinationIp >> 16),
                    (byte)(destinationIp >> 8),
                    (byte)destinationIp
                };
                lastDestinationIp = destinationIp;
                lastDestinationPort = destinationPort;
                lastEndpoint = new IPEndPoint(new IPAddress(address), destinationPort);
                return lastEndpoint;
            }

            public void Dispose()
            {
                if (disposed)
                    return;

                disposed = true;
                pendingSends.Clear();
                lastEndpoint = null;
                try { socket.Close(); } catch { }
            }
        }
    }
}
