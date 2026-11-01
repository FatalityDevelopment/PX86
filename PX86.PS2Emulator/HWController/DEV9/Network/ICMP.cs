using PX86;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class ICMP : IDisposable
    {
        private const int MaxReceivePerCheck = 16;
        private const int MaxPending = 256;

        private readonly Action<byte[], int> receiveFrame;
        private readonly Action<string> setError;
        private readonly byte[] ps2Mac;
        private readonly byte[] natMac;
        private readonly Dictionary<RequestKey, uint> pending = new Dictionary<RequestKey, uint>();
        private readonly byte[] receiveBuffer = new byte[4096];
        private readonly IPEndPoint anyEndpoint = new IPEndPoint(IPAddress.Any, 0);
        private Socket socket;
        private bool openFailed;

        public ICMP(Action<byte[], int> receiveFrame, Action<string> setError, byte[] ps2Mac, byte[] natMac)
        {
            this.receiveFrame = receiveFrame;
            this.setError = setError;
            this.ps2Mac = ps2Mac;
            this.natMac = natMac;
        }

        public bool Send(byte[] frame, int length, IPv4.PacketInfo ip)
        {
            int icmp = ip.PayloadOffset;
            if (ip.PayloadLength < 8 || icmp + ip.PayloadLength > length)
                return false;

            byte type = frame[icmp];
            byte code = frame[icmp + 1];
            if (type != 8 || code != 0)
            {
                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 ICMP] unsupported type={type} code={code} {IPv4.FormatAddress(frame, ip.IpOffset + 12)} -> {IPv4.FormatAddress(frame, ip.IpOffset + 16)}");
                return true;
            }

            if (!EnsureSocket())
                return false;

            int guest = ip.IpOffset + 12;
            int remote = ip.IpOffset + 16;
            uint guestIp = ReadIp(frame, guest);
            uint remoteIp = ReadIp(frame, remote);
            ushort identifier = IPv4.ReadBE16(frame, icmp + 4);
            ushort sequence = IPv4.ReadBE16(frame, icmp + 6);
            RequestKey key = new RequestKey(remoteIp, identifier, sequence);

            if (pending.Count >= MaxPending)
                pending.Clear();
            pending[key] = guestIp;

            try
            {
                socket.SendTo(frame, icmp, ip.PayloadLength, SocketFlags.None, new IPEndPoint(IPv4.ReadAddress(frame, remote), 0));
                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 ICMP TX] echo {IPv4.FormatAddress(frame, guest)} -> {IPv4.FormatAddress(frame, remote)} id={identifier} seq={sequence}");
                return true;
            }
            catch (SocketException ex) when (SocketUtil.IsWouldBlock(ex))
            {
                return true;
            }
            catch (Exception ex)
            {
                setError(ex.Message);
                pending.Remove(key);
                return false;
            }
        }

        public void AppendPollSockets(List<Socket> readSockets, List<Socket> writeSockets, List<Socket> errorSockets)
        {
            if (socket != null && pending.Count != 0)
                readSockets.Add(socket);
        }

        public void ProcessPollSockets(List<Socket> readSockets, List<Socket> writeSockets, List<Socket> errorSockets)
        {
            if (socket == null || pending.Count == 0 || !readSockets.Contains(socket))
                return;

            for (int i = 0; i < MaxReceivePerCheck; i++)
            {
                EndPoint remote = anyEndpoint;
                try
                {
                    int length = socket.ReceiveFrom(receiveBuffer, ref remote);
                    if (length <= 0 || !(remote is IPEndPoint endpoint) || endpoint.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    ProcessReply(endpoint, receiveBuffer, length);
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
            pending.Clear();
            try { socket?.Close(); } catch { }
            socket = null;
        }

        private bool EnsureSocket()
        {
            if (socket != null)
                return true;
            if (openFailed)
                return false;

            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Raw, ProtocolType.Icmp);
                socket.Blocking = false;
                return true;
            }
            catch (Exception ex)
            {
                openFailed = true;
                setError(ex.Message);
                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 ICMP] raw socket unavailable: {ex.Message}");
                return false;
            }
        }

        private void ProcessReply(IPEndPoint endpoint, byte[] data, int length)
        {
            int icmpOffset = 0;
            byte ttl = 64;
            uint sourceIp;

            if (length >= 20 && (data[0] >> 4) == 4)
            {
                int headerLength = (data[0] & 0x0F) * 4;
                if (headerLength < 20 || headerLength + 8 > length)
                    return;
                ttl = data[8];
                sourceIp = ReadIp(data, 12);
                icmpOffset = headerLength;
            }
            else
            {
                byte[] address = endpoint.Address.GetAddressBytes();
                sourceIp = ReadIp(address, 0);
            }

            if (icmpOffset + 8 > length || data[icmpOffset] != 0 || data[icmpOffset + 1] != 0)
                return;

            ushort identifier = IPv4.ReadBE16(data, icmpOffset + 4);
            ushort sequence = IPv4.ReadBE16(data, icmpOffset + 6);
            RequestKey key = new RequestKey(sourceIp, identifier, sequence);
            if (!pending.TryGetValue(key, out uint guestIp))
                return;
            pending.Remove(key);

            int icmpLength = length - icmpOffset;
            byte[] source = ToIpBytes(sourceIp);
            byte[] guest = ToIpBytes(guestIp);
            byte[] icmp = new byte[icmpLength];
            Buffer.BlockCopy(data, icmpOffset, icmp, 0, icmpLength);
            IPv4.WriteBE16(icmp, 2, 0);
            IPv4.WriteBE16(icmp, 2, IPv4.Checksum(icmp, 0, icmp.Length));

            byte[] response = IPv4.BuildFrame(ps2Mac, natMac, source, guest, IPv4.ProtocolIcmp, icmp, icmp.Length, ttl == 0 ? (byte)64 : ttl);
            if (Dev9.DEBUG_DEV9)
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 ICMP RX] echo-reply {IPv4.FormatAddress(source, 0)} -> {IPv4.FormatAddress(guest, 0)} id={identifier} seq={sequence}");
            receiveFrame(response, response.Length);
        }

        private static uint ReadIp(byte[] data, int offset)
        {
            return ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
        }

        private static byte[] ToIpBytes(uint ip)
        {
            return new[] { (byte)(ip >> 24), (byte)(ip >> 16), (byte)(ip >> 8), (byte)ip };
        }

        private readonly struct RequestKey : IEquatable<RequestKey>
        {
            private readonly uint remote;
            private readonly ushort identifier;
            private readonly ushort sequence;

            public RequestKey(uint remote, ushort identifier, ushort sequence)
            {
                this.remote = remote;
                this.identifier = identifier;
                this.sequence = sequence;
            }

            public bool Equals(RequestKey other) => remote == other.remote && identifier == other.identifier && sequence == other.sequence;
            public override bool Equals(object obj) => obj is RequestKey other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(remote, identifier, sequence);
        }
    }
}
