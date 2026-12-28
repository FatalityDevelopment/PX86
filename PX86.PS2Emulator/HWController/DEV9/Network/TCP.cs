using PX86;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class TCP : IDisposable
    {
        private const int MaxReceiveSegmentsPerCheck = 32;
        private const int MaxSendWritesPerCheck = 32;
        private const int MaxQueuedGuestSegments = 128;

        private readonly Func<byte[], int, bool> receiveFrame;
        internal readonly Action<string> setError;
        private readonly byte[] ps2Mac;
        private readonly byte[] natMac;
        private readonly Dictionary<SessionKey, Session> sessions = new Dictionary<SessionKey, Session>();
        private readonly List<Session> pollSessions = new List<Session>();
        private readonly Dictionary<Socket, Session> socketSessions = new Dictionary<Socket, Session>();
        private readonly byte[] injectFrame = new byte[1514];

        public TCP(Action<byte[], int> receiveFrame, Action<string> setError, byte[] ps2Mac, byte[] natMac)
            : this((frame, length) =>
            {
                receiveFrame(frame, length);
                return true;
            }, setError, ps2Mac, natMac)
        {
        }

        public TCP(Func<byte[], int, bool> receiveFrame, Action<string> setError, byte[] ps2Mac, byte[] natMac)
        {
            this.receiveFrame = receiveFrame;
            this.setError = setError;
            this.ps2Mac = ps2Mac;
            this.natMac = natMac;
        }

        public bool Send(byte[] frame, int length, IPv4.PacketInfo ip)
        {
            int tcp = ip.PayloadOffset;
            if (ip.PayloadLength < 20 || tcp + 20 > length)
                return false;

            int headerLength = ((frame[tcp + 12] >> 4) & 0x0F) * 4;
            if (headerLength < 20 || headerLength > ip.PayloadLength)
                return false;

            ushort sourcePort = IPv4.ReadBE16(frame, tcp);
            ushort destinationPort = IPv4.ReadBE16(frame, tcp + 2);
            SessionKey lookupKey = new SessionKey(frame, ip.IpOffset + 12, sourcePort, frame, ip.IpOffset + 16, destinationPort);

            if (!sessions.TryGetValue(lookupKey, out Session session))
            {
                byte flags = frame[tcp + 13];
                if ((flags & 0x02) == 0)
                {
                    SendResetForUnknown(frame, ip, tcp, headerLength);
                    return true;
                }

                SessionKey key = lookupKey.OwnedCopy();
                session = new Session(this, key);
                sessions.Add(key, session);
            }

            return session.Handle(frame, ip, tcp, headerLength);
        }

        public void AppendPollSockets(List<Socket> readSockets, List<Socket> writeSockets, List<Socket> errorSockets)
        {
            foreach (Session session in sessions.Values)
            {
                session.ProcessPendingReceive();

                Socket socket = session.PollSocket;
                if (socket == null)
                    continue;

                if (session.WantsRead)
                    readSockets.Add(socket);
                if (session.WantsWrite)
                    writeSockets.Add(socket);
                if (session.WantsError)
                    errorSockets.Add(socket);
            }
        }

        public void ProcessPollSockets(List<Socket> readSockets, List<Socket> writeSockets, List<Socket> errorSockets)
        {
            for (int i = 0; i < errorSockets.Count; i++)
            {
                if (socketSessions.TryGetValue(errorSockets[i], out Session session))
                    session.ProcessErrorReady();
            }

            for (int i = 0; i < writeSockets.Count; i++)
            {
                if (socketSessions.TryGetValue(writeSockets[i], out Session session))
                    session.ProcessWriteReady();
            }

            for (int i = 0; i < readSockets.Count; i++)
            {
                if (socketSessions.TryGetValue(readSockets[i], out Session session))
                    session.ProcessReadReady();
            }
        }

        public void Dispose()
        {
            pollSessions.Clear();
            foreach (Session session in sessions.Values)
                pollSessions.Add(session);
            sessions.Clear();
            for (int i = 0; i < pollSessions.Count; i++)
                pollSessions[i].Dispose();
            pollSessions.Clear();
            socketSessions.Clear();
        }

        private void Remove(Session session)
        {
            if (sessions.TryGetValue(session.Key, out Session current) && ReferenceEquals(current, session))
                sessions.Remove(session.Key);
        }

        private void RegisterSocket(Session session, Socket socket)
        {
            socketSessions[socket] = session;
        }

        private void UnregisterSocket(Socket socket)
        {
            if (socket != null)
                socketSessions.Remove(socket);
        }

        private bool Inject(SessionKey key, uint sequence, uint acknowledgement, byte flags, byte[] payload, int payloadOffset, int payloadLength, bool synOptions)
        {
            int optionLength = synOptions ? 4 : 0;
            int tcpHeaderLength = 20 + optionLength;
            int tcpLength = tcpHeaderLength + payloadLength;
            int frameLength = 14 + 20 + tcpLength;
            byte[] frame = injectFrame;

            Buffer.BlockCopy(ps2Mac, 0, frame, 0, 6);
            Buffer.BlockCopy(natMac, 0, frame, 6, 6);
            IPv4.WriteBE16(frame, 12, IPv4.EtherTypeIPv4);

            const int ip = 14;
            frame[ip] = 0x45;
            frame[ip + 1] = 0;
            IPv4.WriteBE16(frame, ip + 2, (ushort)(20 + tcpLength));
            IPv4.WriteBE16(frame, ip + 4, 0);
            IPv4.WriteBE16(frame, ip + 6, 0x4000);
            frame[ip + 8] = 64;
            frame[ip + 9] = IPv4.ProtocolTcp;
            IPv4.WriteBE16(frame, ip + 10, 0);
            Buffer.BlockCopy(key.RemoteIp, key.RemoteIpOffset, frame, ip + 12, 4);
            Buffer.BlockCopy(key.GuestIp, key.GuestIpOffset, frame, ip + 16, 4);
            IPv4.WriteBE16(frame, ip + 10, IPv4.Checksum(frame, ip, 20));

            const int tcp = ip + 20;
            IPv4.WriteBE16(frame, tcp, key.RemotePort);
            IPv4.WriteBE16(frame, tcp + 2, key.GuestPort);
            IPv4.WriteBE32(frame, tcp + 4, sequence);
            IPv4.WriteBE32(frame, tcp + 8, acknowledgement);
            frame[tcp + 12] = (byte)((tcpHeaderLength / 4) << 4);
            frame[tcp + 13] = flags;
            IPv4.WriteBE16(frame, tcp + 14, 0xFFFF);
            IPv4.WriteBE16(frame, tcp + 16, 0);
            IPv4.WriteBE16(frame, tcp + 18, 0);

            if (synOptions)
            {
                frame[tcp + 20] = 2;
                frame[tcp + 21] = 4;
                IPv4.WriteBE16(frame, tcp + 22, 1460);
            }

            if (payloadLength != 0)
                Buffer.BlockCopy(payload, payloadOffset, frame, tcp + tcpHeaderLength, payloadLength);

            ushort checksum = IPv4.TransportChecksum(
                key.RemoteIp, key.RemoteIpOffset, key.GuestIp, key.GuestIpOffset,
                IPv4.ProtocolTcp, frame, tcp, tcpLength);
            IPv4.WriteBE16(frame, tcp + 16, checksum);
            return receiveFrame(frame, frameLength);
        }

        private void SendResetForUnknown(byte[] frame, IPv4.PacketInfo ip, int tcp, int headerLength)
        {
            byte flags = frame[tcp + 13];
            uint sequence = IPv4.ReadBE32(frame, tcp + 4);
            uint acknowledgement = IPv4.ReadBE32(frame, tcp + 8);
            int payloadLength = ip.PayloadLength - headerLength;
            uint ack = sequence + (uint)payloadLength;
            if ((flags & 0x02) != 0)
                ack++;
            if ((flags & 0x01) != 0)
                ack++;

            SessionKey key = new SessionKey(
                frame, ip.IpOffset + 12, IPv4.ReadBE16(frame, tcp),
                frame, ip.IpOffset + 16, IPv4.ReadBE16(frame, tcp + 2));

            if ((flags & 0x10) != 0)
                Inject(key, acknowledgement, 0, 0x04, Array.Empty<byte>(), 0, 0, false);
            else
                Inject(key, 0, ack, 0x14, Array.Empty<byte>(), 0, 0, false);
        }

        private enum State
        {
            Connecting,
            SynAckSent,
            Established,
            Closed
        }

        private readonly struct SessionKey : IEquatable<SessionKey>
        {
            public readonly byte[] GuestIp;
            public readonly int GuestIpOffset;
            public readonly ushort GuestPort;
            public readonly byte[] RemoteIp;
            public readonly int RemoteIpOffset;
            public readonly ushort RemotePort;

            public SessionKey(byte[] guestIp, int guestIpOffset, ushort guestPort, byte[] remoteIp, int remoteIpOffset, ushort remotePort)
            {
                GuestIp = guestIp;
                GuestIpOffset = guestIpOffset;
                GuestPort = guestPort;
                RemoteIp = remoteIp;
                RemoteIpOffset = remoteIpOffset;
                RemotePort = remotePort;
            }

            public SessionKey OwnedCopy()
            {
                byte[] guest = new byte[4];
                byte[] remote = new byte[4];
                Buffer.BlockCopy(GuestIp, GuestIpOffset, guest, 0, 4);
                Buffer.BlockCopy(RemoteIp, RemoteIpOffset, remote, 0, 4);
                return new SessionKey(guest, 0, GuestPort, remote, 0, RemotePort);
            }

            public bool Equals(SessionKey other)
            {
                return GuestPort == other.GuestPort && RemotePort == other.RemotePort &&
                       IPv4.AddressEquals(GuestIp, GuestIpOffset, other.GuestIp, other.GuestIpOffset) &&
                       IPv4.AddressEquals(RemoteIp, RemoteIpOffset, other.RemoteIp, other.RemoteIpOffset);
            }

            public override bool Equals(object obj) => obj is SessionKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = GuestPort | (RemotePort << 16);
                    for (int i = 0; i < 4; i++)
                        hash = (hash * 397) ^ GuestIp[GuestIpOffset + i];
                    for (int i = 0; i < 4; i++)
                        hash = (hash * 397) ^ RemoteIp[RemoteIpOffset + i];
                    return hash;
                }
            }
        }

        private sealed class PendingSend
        {
            public byte[] Data;
            public int Offset;
        }

        private sealed class Session : IDisposable
        {
            private readonly TCP owner;
            private readonly Queue<PendingSend> sendQueue = new Queue<PendingSend>();
            private readonly byte[] receiveBuffer = new byte[1400];
            private int pendingReceiveLength;
            private Socket socket;
            private State state = State.Connecting;
            private uint expectedGuestSequence;
            private uint initialLocalSequence;
            private uint localSequence;
            private uint guestAckSequence;
            private uint guestReceiveWindow;
            private bool guestFinReceived;
            private bool remoteFinSent;
            private bool disposed;

            public SessionKey Key { get; }
            public Socket PollSocket => socket;
            public bool WantsRead => !disposed && socket != null && state == State.Established && !remoteFinSent && pendingReceiveLength == 0 && GetGuestReceiveAllowance() > 0;
            public bool WantsWrite => !disposed && socket != null && (state == State.Connecting || (state == State.Established && sendQueue.Count != 0));
            public bool WantsError => !disposed && socket != null && state == State.Connecting;

            public Session(TCP owner, SessionKey key)
            {
                this.owner = owner;
                Key = key;
            }

            public bool Handle(byte[] frame, IPv4.PacketInfo ip, int tcp, int headerLength)
            {
                if (disposed)
                    return true;

                byte flags = frame[tcp + 13];
                uint sequence = IPv4.ReadBE32(frame, tcp + 4);
                uint acknowledgement = IPv4.ReadBE32(frame, tcp + 8);
                int payloadOffset = tcp + headerLength;
                int payloadLength = ip.PayloadLength - headerLength;

                if ((flags & 0x04) != 0)
                {
                    if (Dev9.DEBUG_DEV9)
                        ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 TCP] RST guest={IPv4.FormatAddress(Key.GuestIp, Key.GuestIpOffset)}:{Key.GuestPort} remote={IPv4.FormatAddress(Key.RemoteIp, Key.RemoteIpOffset)}:{Key.RemotePort}");
                    Close();
                    return true;
                }

                if (state == State.Connecting)
                {
                    if ((flags & 0x02) == 0)
                        return true;

                    if (socket == null)
                    {
                        expectedGuestSequence = sequence + 1;
                        initialLocalSequence = NewSequence();
                        localSequence = initialLocalSequence + 1;
                        guestAckSequence = initialLocalSequence;
                        guestReceiveWindow = IPv4.ReadBE16(frame, tcp + 14);
                        StartConnect();
                    }
                    return true;
                }

                if ((flags & 0x02) != 0)
                {
                    owner.Inject(Key, initialLocalSequence, expectedGuestSequence, 0x12, Array.Empty<byte>(), 0, 0, true);
                    return true;
                }

                if (state == State.SynAckSent)
                {
                    if ((flags & 0x10) == 0 || acknowledgement != localSequence)
                        return true;

                    guestAckSequence = acknowledgement;
                    guestReceiveWindow = IPv4.ReadBE16(frame, tcp + 14);
                    state = State.Established;
                    if (Dev9.DEBUG_DEV9)
                        ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 TCP] established {IPv4.FormatAddress(Key.GuestIp, Key.GuestIpOffset)}:{Key.GuestPort} -> {IPv4.FormatAddress(Key.RemoteIp, Key.RemoteIpOffset)}:{Key.RemotePort} win={guestReceiveWindow}");
                }

                if (state != State.Established)
                    return true;

                UpdateGuestFlowControl(flags, acknowledgement, IPv4.ReadBE16(frame, tcp + 14));

                if (payloadLength > 0 && !guestFinReceived)
                {
                    if (sequence <= expectedGuestSequence)
                    {
                        uint overlap = expectedGuestSequence - sequence;
                        if (overlap < (uint)payloadLength)
                        {
                            int skip = (int)overlap;
                            int newLength = payloadLength - skip;
                            if (!SendGuestPayload(frame, payloadOffset + skip, newLength))
                                return false;

                            expectedGuestSequence += (uint)newLength;
                            if (Dev9.DEBUG_DEV9)
                                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 TCP TX] {IPv4.FormatAddress(Key.GuestIp, Key.GuestIpOffset)}:{Key.GuestPort} -> {IPv4.FormatAddress(Key.RemoteIp, Key.RemoteIpOffset)}:{Key.RemotePort} bytes={newLength}");
                        }
                    }

                    owner.Inject(Key, localSequence, expectedGuestSequence, 0x10, Array.Empty<byte>(), 0, 0, false);
                }

                if ((flags & 0x01) != 0 && !guestFinReceived)
                {
                    uint finSequence = sequence + (uint)payloadLength;
                    if (finSequence == expectedGuestSequence)
                    {
                        expectedGuestSequence++;
                        guestFinReceived = true;
                        owner.Inject(Key, localSequence, expectedGuestSequence, 0x10, Array.Empty<byte>(), 0, 0, false);
                        try { socket?.Shutdown(SocketShutdown.Send); } catch { }
                    }
                }

                if (remoteFinSent && guestFinReceived && (flags & 0x10) != 0 && acknowledgement == localSequence)
                    Close();

                return true;
            }

            public void ProcessPendingReceive()
            {
                if (disposed || state != State.Established || pendingReceiveLength == 0)
                    return;

                int length = pendingReceiveLength;
                if (GetGuestReceiveAllowance() < length)
                    return;

                if (!owner.Inject(Key, localSequence, expectedGuestSequence, 0x18, receiveBuffer, 0, length, false))
                    return;

                localSequence += (uint)length;
                pendingReceiveLength = 0;

                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 TCP RX] {IPv4.FormatAddress(Key.RemoteIp, Key.RemoteIpOffset)}:{Key.RemotePort} -> {IPv4.FormatAddress(Key.GuestIp, Key.GuestIpOffset)}:{Key.GuestPort} bytes={length}");
            }

            public void ProcessErrorReady()
            {
                if (disposed || socket == null || state != State.Connecting)
                    return;

                CheckConnectReady();
            }

            public void ProcessWriteReady()
            {
                if (disposed || socket == null)
                    return;

                if (state == State.Connecting)
                {
                    CheckConnectReady();
                    return;
                }

                if (state == State.Established && sendQueue.Count != 0)
                    FlushGuestDataReady();
            }

            public void ProcessReadReady()
            {
                if (disposed || socket == null || state != State.Established || remoteFinSent)
                    return;

                ReceiveHostDataReady();
            }

            private void StartConnect()
            {
                try
                {
                    socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    owner.RegisterSocket(this, socket);
                    socket.NoDelay = true;
                    socket.SendBufferSize = 256 * 1024;
                    socket.ReceiveBufferSize = 256 * 1024;
                    socket.Blocking = false;
                    try
                    {
                        socket.Connect(new IPEndPoint(IPv4.ReadAddress(Key.RemoteIp, Key.RemoteIpOffset), NetworkSettings.RePort(Key.RemotePort)));
                        CompleteConnect();
                    }
                    catch (SocketException ex) when (SocketUtil.IsConnectPending(ex))
                    {
                        if (Dev9.DEBUG_DEV9)
                            ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 TCP] connect-pending {IPv4.FormatAddress(Key.RemoteIp, Key.RemoteIpOffset)}:{Key.RemotePort}");
                    }
                }
                catch (Exception ex)
                {
                    owner.setError(ex.Message);
                    FailConnect(ex.Message);
                }
            }

            private void CheckConnectReady()
            {
                int error;
                try
                {
                    error = SocketUtil.GetPendingError(socket);
                }
                catch (Exception ex)
                {
                    owner.setError(ex.Message);
                    FailConnect(ex.Message);
                    return;
                }

                if (error != 0)
                {
                    FailConnect(((SocketError)error).ToString());
                    return;
                }

                CompleteConnect();
            }

            private void CompleteConnect()
            {
                if (state != State.Connecting)
                    return;

                state = State.SynAckSent;
                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 TCP] host-connected {IPv4.FormatAddress(Key.RemoteIp, Key.RemoteIpOffset)}:{Key.RemotePort}");
                owner.Inject(Key, initialLocalSequence, expectedGuestSequence, 0x12, Array.Empty<byte>(), 0, 0, true);
            }

            private void FailConnect(string reason)
            {
                if (disposed)
                    return;
                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 TCP] connect-failed {IPv4.FormatAddress(Key.RemoteIp, Key.RemoteIpOffset)}:{Key.RemotePort} {reason}");
                owner.Inject(Key, 0, expectedGuestSequence, 0x14, Array.Empty<byte>(), 0, 0, false);
                Close();
            }

            private bool SendGuestPayload(byte[] frame, int offset, int length)
            {
                if (sendQueue.Count == 0)
                {
                    try
                    {
                        int wrote = socket.Send(frame, offset, length, SocketFlags.None);
                        if (wrote <= 0)
                        {
                            SendResetAndClose();
                            return false;
                        }

                        if (wrote == length)
                            return true;

                        offset += wrote;
                        length -= wrote;
                    }
                    catch (SocketException ex) when (SocketUtil.IsWouldBlock(ex))
                    {
                    }
                    catch (Exception ex)
                    {
                        owner.setError(ex.Message);
                        SendResetAndClose();
                        return false;
                    }
                }

                if (sendQueue.Count >= MaxQueuedGuestSegments)
                {
                    owner.setError($"TCP guest send queue full {Key.GuestPort}->{Key.RemotePort}");
                    SendResetAndClose();
                    return false;
                }

                byte[] queued = new byte[length];
                Buffer.BlockCopy(frame, offset, queued, 0, length);
                sendQueue.Enqueue(new PendingSend { Data = queued, Offset = 0 });
                return true;
            }

            private void FlushGuestDataReady()
            {
                int guard = MaxSendWritesPerCheck;
                while (sendQueue.Count != 0 && guard-- != 0)
                {
                    PendingSend pending = sendQueue.Peek();
                    try
                    {
                        int wrote = socket.Send(pending.Data, pending.Offset, pending.Data.Length - pending.Offset, SocketFlags.None);
                        if (wrote <= 0)
                        {
                            SendResetAndClose();
                            return;
                        }

                        pending.Offset += wrote;
                        if (pending.Offset == pending.Data.Length)
                            sendQueue.Dequeue();
                    }
                    catch (SocketException ex) when (SocketUtil.IsWouldBlock(ex))
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        owner.setError(ex.Message);
                        SendResetAndClose();
                        return;
                    }
                }
            }

            private void ReceiveHostDataReady()
            {
                if (pendingReceiveLength != 0)
                    return;

                for (int i = 0; i < MaxReceiveSegmentsPerCheck; i++)
                {
                    int allowance = GetGuestReceiveAllowance();
                    if (allowance <= 0)
                        return;

                    try
                    {
                        int length = socket.Receive(receiveBuffer, 0, allowance, SocketFlags.None);
                        if (length == 0)
                        {
                            SendRemoteFin();
                            return;
                        }

                        if (!owner.Inject(Key, localSequence, expectedGuestSequence, 0x18, receiveBuffer, 0, length, false))
                        {
                            pendingReceiveLength = length;
                            if (Dev9.DEBUG_DEV9)
                                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 TCP RX HOLD] {IPv4.FormatAddress(Key.RemoteIp, Key.RemoteIpOffset)}:{Key.RemotePort} -> {IPv4.FormatAddress(Key.GuestIp, Key.GuestIpOffset)}:{Key.GuestPort} bytes={length}");
                            return;
                        }

                        localSequence += (uint)length;
                        if (Dev9.DEBUG_DEV9)
                            ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 TCP RX] {IPv4.FormatAddress(Key.RemoteIp, Key.RemoteIpOffset)}:{Key.RemotePort} -> {IPv4.FormatAddress(Key.GuestIp, Key.GuestIpOffset)}:{Key.GuestPort} bytes={length}");
                    }
                    catch (SocketException ex) when (SocketUtil.IsWouldBlock(ex))
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        owner.setError(ex.Message);
                        SendResetAndClose();
                        return;
                    }
                }
            }

            private void UpdateGuestFlowControl(byte flags, uint acknowledgement, ushort advertisedWindow)
            {
                if ((flags & 0x10) == 0)
                    return;

                int ackDelta = SequenceDelta(acknowledgement, guestAckSequence);
                if (ackDelta < 0)
                    return;

                if (SequenceDelta(localSequence, acknowledgement) < 0)
                    return;

                if (ackDelta > 0)
                    guestAckSequence = acknowledgement;

                guestReceiveWindow = advertisedWindow;
            }

            private int GetGuestReceiveAllowance()
            {
                uint outstanding = localSequence - guestAckSequence;
                if (outstanding >= guestReceiveWindow)
                    return 0;

                uint available = guestReceiveWindow - outstanding;
                return available > (uint)receiveBuffer.Length ? receiveBuffer.Length : (int)available;
            }

            private static int SequenceDelta(uint a, uint b)
            {
                return unchecked((int)(a - b));
            }

            private void SendRemoteFin()
            {
                if (remoteFinSent || disposed)
                    return;

                if (!owner.Inject(Key, localSequence, expectedGuestSequence, 0x11, Array.Empty<byte>(), 0, 0, false))
                    return;

                localSequence++;
                remoteFinSent = true;
            }

            private void SendResetAndClose()
            {
                if (disposed)
                    return;
                owner.Inject(Key, localSequence, expectedGuestSequence, 0x14, Array.Empty<byte>(), 0, 0, false);
                Close();
            }

            private static uint NewSequence()
            {
                Span<byte> bytes = stackalloc byte[4];
                RandomNumberGenerator.Fill(bytes);
                return BitConverter.ToUInt32(bytes);
            }

            public void Dispose()
            {
                Close();
            }

            private void Close()
            {
                if (disposed)
                    return;

                disposed = true;
                state = State.Closed;
                sendQueue.Clear();
                owner.UnregisterSocket(socket);
                try { socket?.Close(); } catch { }
                socket = null;
                owner.Remove(this);
            }
        }
    }
}
