using System;
using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace PX86
{
    // Two-emulator virtual link cable. Network traffic never blocks a guest CPU instruction.
    // Requests are delivered to the emulated SIO controller, which owns guest clock timing.
    public sealed class GameLink : IDisposable
    {
        public enum LinkMode : byte { GameLink, Printer }
        public enum LinkStatus : byte { Disconnected, Listening, Connecting, Connected }
        private readonly ConcurrentQueue<(byte Type, uint Data, uint Flags)> outgoing = new();
        private readonly SemaphoreSlim sendReady = new(0);
        private readonly GameBoyPrinter printer = new();
        private CancellationTokenSource? cancellation;
        private TcpListener? listener;
        private TcpClient? client;
        private int generation, status, gbSendSerial, gbaSendSerial;
        // Ordered request/response queues prevent dropped bytes when a peer runs ahead.
        private readonly ConcurrentQueue<(byte Kind, uint Data, uint Flags)> gbEvents = new();
        private readonly ConcurrentQueue<(uint Data, uint Flags)> gbResponses = new();
        private readonly ConcurrentQueue<(uint Data, uint Flags)> gbaRequests = new();
        private readonly ConcurrentQueue<(uint Data, uint Flags)> gbaResponses = new();
        private Consoles selectedConsole = (Consoles)255;
        private volatile LinkMode mode;
        private volatile byte device;
        private volatile bool listenerEnd;
        private string lastError = string.Empty;

        public LinkMode Mode => mode;
        public LinkStatus Status => (LinkStatus)Volatile.Read(ref status);
        public bool Connected => Mode == LinkMode.Printer ? device == 1 : Status == LinkStatus.Connected;
        public bool IsHost => listenerEnd;
        public string LastError => Volatile.Read(ref lastError);
        public string PrinterDirectory => printer.OutputDirectory;

        public void SelectConsole(Consoles console)
        {
            byte selected = console == Consoles.GameBoy || console == Consoles.GameBoyColor ? (byte)1 :
                console == Consoles.GBA ? (byte)2 : (byte)0;
            if (selectedConsole == console) return;
            Disconnect();
            selectedConsole = console;
            device = selected;
            mode = LinkMode.GameLink;
            lock (printer)
            {
                printer.ConsoleName = console == Consoles.GameBoyColor ? "GameBoy Color" : "GameBoy";
                printer.Reset();
            }
        }

        public void SelectMode(LinkMode selection)
        {
            if (selection == LinkMode.Printer && device != 1) return;
            if (mode == selection) return;
            Disconnect();
            mode = selection;
            lock (printer) printer.Reset();
        }

        public bool Listen(int port)
        {
            Disconnect();
            if (device == 0 || mode != LinkMode.GameLink || port is < 1 or > 65535) return false;
            try
            {
                TcpListener server = new(IPAddress.Any, port);
                server.Start(1);
                listener = server;
                listenerEnd = true;
                cancellation = new CancellationTokenSource();
                CancellationTokenSource source = cancellation;
                int epoch = Interlocked.Increment(ref generation);
                Volatile.Write(ref status, (int)LinkStatus.Listening);
                Volatile.Write(ref lastError, string.Empty);
                CancellationToken token = cancellation.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using TcpClient peer = await server.AcceptTcpClientAsync(token);
                        await ProcessConnection(peer, epoch, token);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
                    {
                        if (epoch == Volatile.Read(ref generation)) Volatile.Write(ref lastError, ex.Message);
                    }
                    finally { EndConnection(epoch); source.Dispose(); }
                });
                return true;
            }
            catch (SocketException ex)
            {
                Volatile.Write(ref lastError, ex.Message);
                return false;
            }
        }

        public bool Connect(string address, int port)
        {
            Disconnect();
            if (device == 0 || mode != LinkMode.GameLink || port is < 1 or > 65535 ||
                !IPAddress.TryParse(address, out IPAddress? ip)) return false;
            cancellation = new CancellationTokenSource();
            CancellationTokenSource source = cancellation;
            int epoch = Interlocked.Increment(ref generation);
            listenerEnd = false;
            Volatile.Write(ref lastError, string.Empty);
            Volatile.Write(ref status, (int)LinkStatus.Connecting);
            CancellationToken token = cancellation.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    using TcpClient peer = new();
                    await peer.ConnectAsync(ip, port, token);
                    await ProcessConnection(peer, epoch, token);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
                {
                    if (epoch == Volatile.Read(ref generation)) Volatile.Write(ref lastError, ex.Message);
                }
                finally { EndConnection(epoch); source.Dispose(); }
            });
            return true;
        }

        public void Disconnect()
        {
            Interlocked.Increment(ref generation);
            Volatile.Write(ref status, (int)LinkStatus.Disconnected);
            cancellation?.Cancel();
            listener?.Stop();
            client?.Close();
            listener = null;
            client = null;
            cancellation = null;
            while (outgoing.TryDequeue(out _)) { }
            while (gbEvents.TryDequeue(out _)) { }
            while (gbResponses.TryDequeue(out _)) { }
            while (gbaRequests.TryDequeue(out _)) { }
            while (gbaResponses.TryDequeue(out _)) { }
        }

        private async Task ProcessConnection(TcpClient peer, int epoch, CancellationToken token)
        {
            if (epoch != Volatile.Read(ref generation)) return;
            client = peer;
            peer.NoDelay = true;
            using NetworkStream stream = peer.GetStream();
            byte[] hello = [(byte)'P', (byte)'X', (byte)'8', (byte)'6', 4, device, 0, 0];
            await stream.WriteAsync(hello, token);
            byte[] remote = new byte[8];
            await stream.ReadExactlyAsync(remote, token);
            if (remote[0] != 'P' || remote[1] != 'X' || remote[2] != '8' || remote[3] != '6' ||
                remote[4] != 4 || remote[5] != device)
            {
                Volatile.Write(ref lastError, "Incompatible Game Link peer or protocol version.");
                return;
            }
            if (epoch != Volatile.Read(ref generation)) return;
            Volatile.Write(ref status, (int)LinkStatus.Connected);
            Task writer = WritePackets(stream, token);
            byte[] frame = new byte[9];
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await stream.ReadExactlyAsync(frame, token);
                    byte kind = frame[0];
                    uint data = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(1, 4));
                    uint flags = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(5, 4));
                    if (epoch != Volatile.Read(ref generation)) break;
                    switch (kind)
                    {
                        case 1:
                        case 5: gbEvents.Enqueue((kind, data, flags)); break;
                        case 2: gbResponses.Enqueue((data, flags)); break;
                        case 3: gbaRequests.Enqueue((data, flags)); break;
                        case 4: gbaResponses.Enqueue((data, flags)); break;
                    }
                }
            }
            finally
            {
                // Unblocks the writer; the connection's cancellation closes its stream.
                if (epoch == Volatile.Read(ref generation)) cancellation?.Cancel();
                try { await writer; } catch (OperationCanceledException) { }
            }
        }

        private async Task WritePackets(NetworkStream stream, CancellationToken token)
        {
            byte[] frame = new byte[9];
            while (!token.IsCancellationRequested)
            {
                await sendReady.WaitAsync(token);
                while (outgoing.TryDequeue(out var packet))
                {
                    frame[0] = packet.Type;
                    BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(1, 4), packet.Data);
                    BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(5, 4), packet.Flags);
                    await stream.WriteAsync(frame, token);
                }
            }
        }

        private void EndConnection(int epoch)
        {
            if (epoch != Volatile.Read(ref generation)) return;
            Volatile.Write(ref status, (int)LinkStatus.Disconnected);
            client?.Close();
            listener?.Stop();
            client = null;
            listener = null;
            cancellation = null;
        }

        private void Send(byte kind, uint data, uint flags = 0)
        {
            if (Status != LinkStatus.Connected) return;
            outgoing.Enqueue((kind, data, flags));
            sendReady.Release();
        }

        // One request per guest transfer. The response includes the exact
        // request ID; a late reply can never be used for a later byte.
        public int SendGB(byte value, bool fast)
        {
            int serial = Interlocked.Increment(ref gbSendSerial) & 0x7FFFFFFF;
            Send(1, value, ((uint)serial << 1) | (fast ? 1u : 0u));
            return serial;
        }

        public void ReplyGB(byte value, int serial) => Send(2, value, (uint)serial);
        public void CancelGB(int serial) => Send(5, 0, (uint)serial);

        // Requests and cancellations share one ordered queue. The receiver may
        // retain a request until its external-clock port has been armed.
        public bool PeekGBEvent(out bool cancel)
        {
            if (gbEvents.TryPeek(out var packet))
            {
                cancel = packet.Kind == 5;
                return true;
            }
            cancel = false;
            return false;
        }

        public bool ReceiveGBEvent(out byte value, out bool fast, out bool cancel, out int serial)
        {
            if (!gbEvents.TryDequeue(out var packet))
            {
                value = 0xFF;
                fast = cancel = false;
                serial = 0;
                return false;
            }
            cancel = packet.Kind == 5;
            value = (byte)packet.Data;
            fast = !cancel && (packet.Flags & 1) != 0;
            serial = cancel ? (int)packet.Flags : (int)(packet.Flags >> 1);
            return true;
        }

        public bool ReceiveGBResponse(out byte value, out int serial)
        {
            if (!gbResponses.TryDequeue(out var packet))
            {
                value = 0xFF;
                serial = 0;
                return false;
            }
            value = (byte)packet.Data;
            serial = (int)packet.Flags;
            return true;
        }

        public uint SendGBA(uint data, uint flags)
        {
            uint serial = (uint)(Interlocked.Increment(ref gbaSendSerial) & 0xFFFF);
            Send(3, data, (flags & 0xFFFF) | (serial << 16));
            return serial;
        }

        public void ReplyGBA(uint data, uint flags) => Send(4, data, flags);

        public bool ReceiveGBA(out uint data, out uint flags, bool response)
        {
            (uint Data, uint Flags) packet;
            bool received = response ? gbaResponses.TryDequeue(out packet) : gbaRequests.TryDequeue(out packet);
            data = received ? packet.Data : 0;
            flags = received ? packet.Flags : 0;
            return received;
        }

        public bool PrinterBit(bool outgoing)
        {
            if (Mode != LinkMode.Printer || device != 1) return true;
            lock (printer) return printer.Clock(outgoing);
        }

        public void Dispose()
        {
            Disconnect();
            sendReady.Dispose();
        }
    }
}
