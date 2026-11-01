using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace PX86.PINE
{
    // One client and one outstanding request at a time: the PINE wire protocol
    // has neither request identifiers nor an unsolicited response channel.
    internal static class Socket
    {
        private const int MaxPacketSize = 650000;
        private const int CompletionTimeoutMs = 30000;
        private static readonly object gate = new();
        private static readonly ManualResetEventSlim completed = new(false);
        private static TcpListener? listener;
        private static TcpClient? client;
        private static Thread? worker;
        private static bool pending;
        private static byte pendingCommand;
        private static byte responseStatus;
        private static byte[] responseData = [];

        public static bool IsRunning
        {
            get { lock (gate) return listener != null; }
        }

        public static bool Start(int port)
        {
            lock (gate)
            {
                if (listener != null)
                    return true;

                TcpListener next = new(IPAddress.Loopback, port);
                try
                {
                    next.Start(1);
                }
                catch (SocketException)
                {
                    return false;
                }
                catch (System.Security.SecurityException)
                {
                    return false;
                }

                listener = next;
                worker = new Thread(() => Listen(next))
                {
                    IsBackground = true,
                    Name = "PX86 PINE Socket"
                };
                worker.Start();
                return true;
            }
        }

        public static void Stop()
        {
            TcpListener? previous;
            TcpClient? connected;
            Thread? previousWorker;
            lock (gate)
            {
                previous = listener;
                connected = client;
                previousWorker = worker;
                listener = null;
                client = null;
                worker = null;
                pending = false;
                completed.Set();
            }
            connected?.Close();
            previous?.Stop();
            if (previousWorker != null && previousWorker != Thread.CurrentThread)
                previousWorker.Join(1000);
        }

        public static void Complete(byte command, byte status, byte[] data)
        {
            lock (gate)
            {
                if (!pending || command != pendingCommand)
                    return;
                responseStatus = status;
                responseData = (byte[])data.Clone();
                pending = false;
                completed.Set();
            }
        }

        private static void Listen(TcpListener server)
        {
            while (true)
            {
                TcpClient incoming;
                try
                {
                    incoming = server.AcceptTcpClient();
                }
                catch (SocketException) { return; }
                catch (ObjectDisposedException) { return; }

                lock (gate)
                {
                    if (!ReferenceEquals(listener, server))
                    {
                        incoming.Close();
                        return;
                    }
                    client = incoming;
                }

                incoming.NoDelay = true;
                incoming.SendTimeout = CompletionTimeoutMs;
                Serve(incoming);
                incoming.Close();

                lock (gate)
                {
                    if (ReferenceEquals(client, incoming))
                        client = null;
                    if (!ReferenceEquals(listener, server))
                        return;
                }
            }
        }

        private static void Serve(TcpClient connection)
        {
            try
            {
                using NetworkStream stream = connection.GetStream();
                byte[] sizeBytes = new byte[4];
                while (true)
                {
                    if (!ReadExact(stream, sizeBytes))
                        return;

                    int packetSize = BinaryPrimitives.ReadInt32LittleEndian(sizeBytes);
                    if (packetSize < 5 || packetSize > MaxPacketSize)
                        return;

                    byte[] packet = new byte[packetSize - 4];
                    if (!ReadExact(stream, packet))
                        return;

                    byte command = packet[0];
                    byte[] arguments = new byte[packet.Length - 1];
                    Buffer.BlockCopy(packet, 1, arguments, 0, arguments.Length);

                    lock (gate)
                    {
                        if (!ReferenceEquals(client, connection))
                            return;
                        pending = true;
                        pendingCommand = command;
                        responseStatus = Commands.IPC_FAIL;
                        responseData = [];
                        completed.Reset();
                    }

                    bool dispatched = PINE.Dispatch(command, arguments);
                    if (!dispatched || !completed.Wait(CompletionTimeoutMs))
                    {
                        lock (gate)
                        {
                            pending = false;
                            responseStatus = Commands.IPC_FAIL;
                            responseData = [];
                        }
                    }

                    byte status;
                    byte[] response;
                    lock (gate)
                    {
                        if (!ReferenceEquals(client, connection))
                            return;
                        status = responseStatus;
                        response = responseData;
                        pending = false;
                    }
                    if (!WriteReply(stream, status, response))
                        return;
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (System.Net.Sockets.SocketException) { }
        }

        private static bool ReadExact(Stream stream, byte[] buffer)
        {
            int read = 0;
            while (read < buffer.Length)
            {
                int count = stream.Read(buffer, read, buffer.Length - read);
                if (count <= 0)
                    return false;
                read += count;
            }
            return true;
        }

        private static bool WriteReply(Stream stream, byte status, byte[] data)
        {
            if (data.Length > MaxPacketSize - 5)
                return false;
            byte[] reply = new byte[data.Length + 5];
            BinaryPrimitives.WriteInt32LittleEndian(reply, reply.Length);
            reply[4] = status;
            Buffer.BlockCopy(data, 0, reply, 5, data.Length);
            stream.Write(reply);
            return true;
        }
    }
}
