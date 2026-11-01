using PX86;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class PeerLan : IDisposable
    {
        private const uint Magic = 0x44395632u;
        private const int Port = 47991;
        private const int HeaderSize = 10;
        private const int MaxReceivePerCheck = 16;
        private const int MaxQueuedSends = 32;
        private static readonly IPAddress MulticastAddress = IPAddress.Parse("239.255.77.57");
        private static readonly IPEndPoint MulticastEndpoint = new IPEndPoint(MulticastAddress, Port);

        private readonly Action<byte[], int> receiveFrame;
        private readonly Action<string> setError;
        private readonly byte[] ps2Mac;
        private readonly byte[] wireMac;
        private readonly byte[] natMac;
        private readonly byte[] guestIp;
        private readonly uint instanceId;
        private readonly Queue<byte[]> pendingSends = new Queue<byte[]>();
        private readonly byte[] sendBuffer = new byte[HeaderSize + 1514];
        private readonly byte[] receiveBuffer = new byte[HeaderSize + 1514];
        private readonly IPEndPoint anyEndpoint = new IPEndPoint(IPAddress.Any, 0);
        private Socket socket;

        public PeerLan(Action<byte[], int> receiveFrame, Action<string> setError, byte[] ps2Mac, byte[] wireMac, byte[] natMac, byte[] guestIp, uint instanceId)
        {
            this.receiveFrame = receiveFrame;
            this.setError = setError;
            this.ps2Mac = ps2Mac;
            this.wireMac = wireMac;
            this.natMac = natMac;
            this.guestIp = guestIp;
            this.instanceId = instanceId;
        }

        public bool Open()
        {
            Close();
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                socket.ExclusiveAddressUse = false;
                socket.Bind(new IPEndPoint(IPAddress.Any, Port));
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                    new MulticastOption(MulticastAddress, IPAddress.Loopback));
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                    IPAddress.Loopback.GetAddressBytes());
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 0);
                socket.MulticastLoopback = true;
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

        public void Publish(byte[] frame, int length)
        {
            if (socket == null || length < 14 || length > 1514)
                return;

            IPv4.WriteBE32(sendBuffer, 0, Magic);
            IPv4.WriteBE32(sendBuffer, 4, instanceId);
            IPv4.WriteBE16(sendBuffer, 8, (ushort)length);
            Buffer.BlockCopy(frame, 0, sendBuffer, HeaderSize, length);
            Buffer.BlockCopy(wireMac, 0, sendBuffer, HeaderSize + 6, 6);
            if (IPv4.ReadBE16(sendBuffer, HeaderSize + 12) == IPv4.EtherTypeArp && length >= 42)
                Buffer.BlockCopy(wireMac, 0, sendBuffer, HeaderSize + 22, 6);

            int packetLength = HeaderSize + length;
            try
            {
                socket.SendTo(sendBuffer, 0, packetLength, SocketFlags.None, MulticastEndpoint);
            }
            catch (SocketException ex) when (SocketUtil.IsWouldBlock(ex))
            {
                if (pendingSends.Count < MaxQueuedSends)
                {
                    byte[] queued = new byte[packetLength];
                    Buffer.BlockCopy(sendBuffer, 0, queued, 0, packetLength);
                    pendingSends.Enqueue(queued);
                }
            }
            catch (Exception ex)
            {
                setError(ex.Message);
            }
        }

        public void AppendPollSockets(List<Socket> readSockets, List<Socket> writeSockets, List<Socket> errorSockets)
        {
            if (socket == null)
                return;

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
                    int length = socket.ReceiveFrom(receiveBuffer, 0, receiveBuffer.Length, SocketFlags.None, ref remote);
                    if (length <= 0)
                        break;
                    ProcessPacket(length);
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
                byte[] packet = pendingSends.Peek();
                try
                {
                    socket.SendTo(packet, 0, packet.Length, SocketFlags.None, MulticastEndpoint);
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

        private void ProcessPacket(int length)
        {
            if (length < HeaderSize + 14 || IPv4.ReadBE32(receiveBuffer, 0) != Magic || IPv4.ReadBE32(receiveBuffer, 4) == instanceId)
                return;

            int frameLength = IPv4.ReadBE16(receiveBuffer, 8);
            if (frameLength < 14 || frameLength > 1514 || HeaderSize + frameLength > length)
                return;

            int frame = HeaderSize;
            ushort etherType = IPv4.ReadBE16(receiveBuffer, frame + 12);
            bool deliver = IPv4.IsBroadcastMac(receiveBuffer, frame) || IPv4.IsMulticastMac(receiveBuffer, frame);

            if (!deliver && etherType == IPv4.EtherTypeIPv4 && frameLength >= 34 && !IPv4.IsZeroAddress(guestIp, 0))
                deliver = IPv4.AddressEquals(receiveBuffer, frame + 30, guestIp, 0);

            if (!deliver)
                return;

            if (!IPv4.IsBroadcastMac(receiveBuffer, frame) && !IPv4.IsMulticastMac(receiveBuffer, frame))
                Buffer.BlockCopy(ps2Mac, 0, receiveBuffer, frame, 6);
            Buffer.BlockCopy(natMac, 0, receiveBuffer, frame + 6, 6);

            Buffer.BlockCopy(receiveBuffer, frame, receiveBuffer, 0, frameLength);
            receiveFrame(receiveBuffer, frameLength);
        }

        private void Close()
        {
            pendingSends.Clear();
            try { socket?.Close(); } catch { }
            socket = null;
        }
    }
}
