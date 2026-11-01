using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Text;
using System.Collections.Generic;
using System.IO;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class SifRpc
    {
        public static bool EnableSifRpcLogger = false; // DIAG: enable RPC packet decode to identify the FMV-livelock RPC

        public static bool ShowRpcConsoleOutput = false;
        public static bool ShowCdvdRpcConsoleOutput = false;
        public static bool ShowRpcTraceOutput = false;
        public static bool ShowMcservConsoleOutput = false;

        // DIAG: spin loops (the FMV wedge re-issues the same RPC forever) flood the bounded
        // trace window. Log the first 32 occurrences per key in full, then 1-in-64; the count
        // resets after a 2s quiet gap so a NEW storm is always captured from its start.
        private sealed class TraceSampler { public long LastMs; public int Count; }
        private static readonly Dictionary<string, TraceSampler> traceSamplers = new();
        internal static void TraceSampled(string key, string line)
        {
            if (!ShowRpcTraceOutput) return;
            lock (traceSamplers)
            {
                if (!traceSamplers.TryGetValue(key, out TraceSampler s))
                    traceSamplers[key] = s = new TraceSampler();
                long now = Environment.TickCount64;
                if (now - s.LastMs > 2000)
                    s.Count = 0;
                s.LastMs = now;
                int n = s.Count++;
                if (n < 32 || (n & 63) == 0)
                    IPU.TraceConsumer(n >= 32 ? $"{line} [sampled n={n}]" : line);
            }
        }

        private static void PrintRpc(ConsoleColor color, string text)
        {
            if (ShowRpcConsoleOutput)
                ConsoleOutput.PrintLine(color, text);
        }

        private static void PrintCdvdRpc(ConsoleColor color, string text)
        {
            if (ShowCdvdRpcConsoleOutput)
                ConsoleOutput.PrintLine(color, text);
        }

        private static void PrintMcserv(ConsoleColor color, string text)
        {
            if (ShowMcservConsoleOutput)
                ConsoleOutput.PrintLine(color, text);
        }

        private const uint SIF_CMD_CHANGE_SADDR = 0x80000000;
        private const uint SIF_CMD_SET_SREG = 0x80000001;
        private const uint SIF_CMD_INIT = 0x80000002;
        private const uint SIF_CMD_REBOOT_IOP = 0x80000003;

        private const uint SIF_CMD_RPC_END = 0x80000008;
        private const uint SIF_CMD_RPC_BIND = 0x80000009;
        private const uint SIF_CMD_RPC_CALL = 0x8000000A;
        private const uint SIF_CMD_RPC_OTHER_DATA = 0x8000000C;

        private uint lastEeToIopDataAddr;
        private uint lastEeToIopDataSize;
        private uint lastIopToEeDataAddr;
        private uint lastIopToEeDataSize;
        private readonly Dictionary<uint, byte[]> eeToIopDataSnapshotsByAddr = new();

        private readonly Dictionary<uint, uint> clientSid = new();
        private readonly Dictionary<uint, string> clientServiceName = new();
        private readonly Dictionary<uint, uint> clientLastRpc = new();
        private readonly Dictionary<uint, RpcCallInfo> clientLastCall = new();
        private readonly Dictionary<ulong, byte[]> runtimeReturnDataLast = new();
        private readonly Dictionary<uint, byte[]> unmatchedIopToEeDataLast = new();
        private readonly Queue<CompletedPacket> completedPackets = new();

        private readonly struct RpcCallInfo
        {
            public readonly uint RpcNumber;
            public readonly uint SendAddr;
            public readonly uint SendSize;
            public readonly uint RecvAddr;
            public readonly uint RecvSize;

            public RpcCallInfo(uint rpcNumber, uint sendAddr, uint sendSize, uint recvAddr, uint recvSize)
            {
                RpcNumber = rpcNumber;
                SendAddr = sendAddr;
                SendSize = sendSize;
                RecvAddr = recvAddr;
                RecvSize = recvSize;
            }
        }


        private readonly struct CompletedPacket
        {
            public readonly uint Addr;
            public readonly uint SizeBytes;
            public readonly bool EeMemory;
            public readonly bool IsCommandPacket;
            public readonly byte[] Snapshot;

            public CompletedPacket(uint addr, uint sizeBytes, bool eeMemory, bool isCommandPacket)
            {
                Addr = addr;
                SizeBytes = sizeBytes;
                EeMemory = eeMemory;
                IsCommandPacket = isCommandPacket;
                Snapshot = SnapshotMemory(addr, sizeBytes, eeMemory);
            }
        }

        public SifRpc(Sif sif)
        {
        }

        public void Reset()
        {
            // Observation only. Drop per-game RPC associations, not logging settings.
            lastEeToIopDataAddr = lastEeToIopDataSize = 0;
            lastIopToEeDataAddr = lastIopToEeDataSize = 0;
            eeToIopDataSnapshotsByAddr.Clear();
            clientSid.Clear();
            clientServiceName.Clear();
            clientLastRpc.Clear();
            clientLastCall.Clear();
            runtimeReturnDataLast.Clear();
            unmatchedIopToEeDataLast.Clear();
            completedPackets.Clear();
            lock (traceSamplers)
                traceSamplers.Clear();
        }

        // RPC observation is pure debug logging (not HLE). Packets are queued by the
        // real SIF0/SIF1 completion paths and decoded in arrival order here.
        private void Drain()
        {
            while (completedPackets.Count != 0)
                DecodePacket(completedPackets.Dequeue());
        }

        public void QueueEeToIopPacket(uint iopAddr, uint sizeBytes)
        {
            if (!EnableSifRpcLogger) return;
            completedPackets.Enqueue(new CompletedPacket(iopAddr & 0x001FFFFFu, sizeBytes, false, true));
            Drain();
        }

        public void QueueIopToEePacket(uint eeAddr, uint sizeBytes)
        {
            if (!EnableSifRpcLogger) return;
            completedPackets.Enqueue(new CompletedPacket(eeAddr & 0x01FFFFFFu, sizeBytes, true, true));
            Drain();
        }

        public void QueueIopToEeData(uint eeAddr, uint sizeBytes)
        {
            if (!EnableSifRpcLogger) return;
            completedPackets.Enqueue(new CompletedPacket(eeAddr & 0x01FFFFFFu, sizeBytes, true, false));
            Drain();
        }

        public void QueueEeToIopData(uint iopAddr, uint sizeBytes)
        {
            if (!EnableSifRpcLogger) return;
            completedPackets.Enqueue(new CompletedPacket(iopAddr & 0x001FFFFFu, sizeBytes, false, false));
            Drain();
        }

        private void DecodePacket(CompletedPacket packet)
        {
            bool eeMemory = packet.EeMemory;
            uint addr = packet.Addr & (eeMemory ? 0x01FFFFFFu : 0x001FFFFFu);
            uint sizeBytes = packet.SizeBytes;

            if (!packet.IsCommandPacket)
            {
                if (eeMemory)
                {
                    lastIopToEeDataAddr = addr;
                    lastIopToEeDataSize = sizeBytes;

                    bool matchedReturn = false;
                    foreach (KeyValuePair<uint, RpcCallInfo> entry in clientLastCall)
                    {
                        RpcCallInfo call = entry.Value;
                        if (call.RecvSize == 0 ||
                            (call.RecvAddr & 0x01FFFFFFu) != addr)
                            continue;

                        matchedReturn = true;
                        uint sid = clientSid.TryGetValue(entry.Key, out uint savedSid) ? savedSid : 0;
                        if (EnableSifRpcLogger && ShowRpcConsoleOutput && sid != 0 && string.IsNullOrEmpty(RpcName(sid)))
                        {
                            ulong key = ((ulong)entry.Key << 32) | call.RpcNumber;
                            bool changed = true;

                            if (runtimeReturnDataLast.TryGetValue(key, out byte[] previous) &&
                                previous.Length == packet.Snapshot.Length)
                            {
                                changed = false;
                                for (int i = 0; i < previous.Length; i++)
                                {
                                    if (previous[i] == packet.Snapshot[i])
                                        continue;

                                    changed = true;
                                    break;
                                }
                            }

                            if (changed)
                            {
                                runtimeReturnDataLast[key] = (byte[])packet.Snapshot.Clone();
                                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta,
                                    $"[SIFRPC] RETURN-DATA sid=0x{sid:X8} client=0x{entry.Key:X8} rpc=0x{call.RpcNumber:X8} " +
                                    $"addr=0x{addr:X8} size=0x{sizeBytes:X} bytes=[{DumpBytesSnapshot(packet.Snapshot, sizeBytes)}]");
                            }
                        }
                        break;
                    }

                    if (!matchedReturn && EnableSifRpcLogger && ShowRpcConsoleOutput)
                    {
                        bool changed = true;
                        if (unmatchedIopToEeDataLast.TryGetValue(addr, out byte[] previous) &&
                            previous.Length == packet.Snapshot.Length)
                        {
                            changed = false;
                            for (int i = 0; i < previous.Length; i++)
                            {
                                if (previous[i] == packet.Snapshot[i])
                                    continue;

                                changed = true;
                                break;
                            }
                        }

                        if (changed)
                        {
                            unmatchedIopToEeDataLast[addr] = (byte[])packet.Snapshot.Clone();
                            ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta,
                                $"[SIFRPC] DATA IOP->EE addr=0x{addr:X8} size=0x{sizeBytes:X} " +
                                $"bytes=[{DumpBytesSnapshot(packet.Snapshot, sizeBytes)}]");
                        }
                    }

                    return;
                }

                lastEeToIopDataAddr = addr;
                lastEeToIopDataSize = sizeBytes;
                eeToIopDataSnapshotsByAddr[addr] = packet.Snapshot;

                // If the command arrived before its extra-data DMA, the data packet
                // finishes decoding that recorded call through this same DecodePacket path.
                foreach (KeyValuePair<uint, RpcCallInfo> entry in clientLastCall)
                {
                    RpcCallInfo call = entry.Value;
                    if (call.SendSize == 0 ||
                        (call.SendAddr & 0x001FFFFFu) != addr ||
                        packet.Snapshot.Length < call.SendSize)
                        continue;

                    uint clientKey = entry.Key;
                    uint sid = clientSid.TryGetValue(clientKey, out uint savedSid) ? savedSid : 0;

                    if (EnableSifRpcLogger && ShowRpcConsoleOutput && sid != 0 && string.IsNullOrEmpty(RpcName(sid)))
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta,
                            $"[SIFRPC] SEND-DATA sid=0x{sid:X8} client=0x{clientKey:X8} rpc=0x{call.RpcNumber:X8} " +
                            $"addr=0x{addr:X8} size=0x{sizeBytes:X} bytes=[{DumpBytesSnapshot(packet.Snapshot, Math.Min(sizeBytes, 96))}]");
                    }

                    switch (sid)
                    {
                        case 0x80000001:
                            DebugFileIO(call.RpcNumber, call.SendAddr, call.SendSize, packet.Snapshot);
                            break;
                        case 0x80000006:
                            DebugLoadFile(call.RpcNumber, call.SendAddr, call.SendSize, packet.Snapshot);
                            break;
                        case 0x80000400:
                            DebugMcServ(call.RpcNumber, call.SendAddr, call.SendSize, packet.Snapshot);
                            break;
                    }

                    eeToIopDataSnapshotsByAddr.Remove(addr);
                    break;
                }

                return;
            }

            if (sizeBytes < 0x10) return;

            string direction = eeMemory ? "IOP->EE/SIF0" : "EE->IOP/SIF1";
            uint cmd = Read32(addr + 0x08, eeMemory);

            string name = cmd switch
            {
                SIF_CMD_CHANGE_SADDR => "CHANGE_SADDR",
                SIF_CMD_SET_SREG => "SET_SREG",
                SIF_CMD_INIT => "INIT",
                SIF_CMD_REBOOT_IOP => "REBOOT_IOP",
                SIF_CMD_RPC_END => "RPC_END",
                SIF_CMD_RPC_BIND => "RPC_BIND",
                SIF_CMD_RPC_CALL => "RPC_CALL",
                SIF_CMD_RPC_OTHER_DATA => "RPC_OTHER_DATA",
                _ => ""
            };

            ConsoleColor color = direction[0] == 'I' ? ConsoleColor.DarkMagenta : ConsoleColor.Magenta;

            switch (cmd)
            {
                case SIF_CMD_CHANGE_SADDR:
                    {
                        uint buff = Read32(addr + 0x10, eeMemory);
                        if (EnableSifRpcLogger && ShowRpcConsoleOutput)
                            ConsoleOutput.PrintLine(color, $"[{direction}] {name} buff=0x{buff:X8} addr=0x{addr:X8} size=0x{sizeBytes:X}");
                        return;
                    }

                case SIF_CMD_SET_SREG:
                    {
                        uint index = Read32(addr + 0x10, eeMemory) & 31u;
                        uint value = Read32(addr + 0x14, eeMemory);
                        if (EnableSifRpcLogger && ShowRpcConsoleOutput)
                            ConsoleOutput.PrintLine(color, $"[{direction}] {name} SREG[{index}]=0x{value:X8} addr=0x{addr:X8} size=0x{sizeBytes:X}");
                        return;
                    }

                case SIF_CMD_INIT:
                    {
                        uint opt = Read32(addr + 0x0C, eeMemory);
                        uint buff = Read32(addr + 0x10, eeMemory);
                        if (EnableSifRpcLogger && ShowRpcConsoleOutput)
                            ConsoleOutput.PrintLine(color, $"[{direction}] {name} opt=0x{opt:X8} buff=0x{buff:X8} addr=0x{addr:X8} size=0x{sizeBytes:X}");
                        return;
                    }

                case SIF_CMD_REBOOT_IOP:
                    {
                        uint argLen = Read32(addr + 0x10, eeMemory);
                        uint mode = Read32(addr + 0x64, eeMemory);

                        int max = Math.Clamp(unchecked((int)argLen), 0, 80);
                        StringBuilder sb = new StringBuilder(max);

                        for (int i = 0; i < max; i++) { byte b = Read8(addr + 0x14u + (uint)i, eeMemory); if (b == 0) break; sb.Append((char)b); }

                        if (EnableSifRpcLogger && ShowRpcConsoleOutput)
                            ConsoleOutput.PrintLine(color, $"[{direction}] {name} mode=0x{mode:X8} argLen={argLen} arg=\"{sb}\" addr=0x{addr:X8} size=0x{sizeBytes:X}");
                        return;
                    }

                case SIF_CMD_RPC_END:
                    {
                        uint pkt = Read32(addr + 0x14, eeMemory);
                        uint client = Read32(addr + 0x1C, eeMemory);
                        uint cid = Read32(addr + 0x20, eeMemory);
                        uint server = Read32(addr + 0x24, eeMemory);
                        uint buf = Read32(addr + 0x28, eeMemory);
                        uint cbuf = Read32(addr + 0x2C, eeMemory);
                        uint clientKey = client & 0x001FFFFFu;
                        uint result = 0;

                        if (clientLastCall.TryGetValue(clientKey, out RpcCallInfo endCall) && endCall.RecvSize >= 4)
                            result = Read32(endCall.RecvAddr, true);
                        else if (lastIopToEeDataSize >= 4)
                            result = Read32(lastIopToEeDataAddr, true);

                        string endKind = cid switch
                        {
                            SIF_CMD_RPC_BIND => "BIND",
                            SIF_CMD_RPC_CALL => "CALL",
                            SIF_CMD_RPC_OTHER_DATA => "OTHER_DATA",
                            _ => $"0x{cid:X8}"
                        };

                        string resolved =
                            cid == SIF_CMD_RPC_BIND
                                ? (server == 0 ? " NOT_REGISTERED" : " OK")
                                : "";

                        // DIAG (FMV wedge): pair responses with >>RPC_CALL lines in the IPU
                        // trace stream and retire the outstanding-call watchdog entry.
                        if (cid == SIF_CMD_RPC_CALL)
                        {
                            uint endSid = clientSid.TryGetValue(clientKey, out uint endSavedSid) ? endSavedSid : 0;
                            uint endRpc = clientLastRpc.TryGetValue(clientKey, out uint endLastRpc) ? endLastRpc : 0xFFFFFFFFu;
                            if (EnableSifRpcLogger)
                                TraceSampled($"end:{endSid:X8}:{endRpc:X}", $">>RPC_END sid=0x{endSid:X8} rpc=0x{endRpc:X8} result=0x{result:X8}");
                        }


                        if (cid == SIF_CMD_RPC_CALL)
                        {
                            uint runtimeSid = clientSid.TryGetValue(clientKey, out uint boundSid) ? boundSid : 0;
                            if (EnableSifRpcLogger && ShowRpcConsoleOutput &&
                                runtimeSid != 0 &&
                                string.IsNullOrEmpty(RpcName(runtimeSid)) &&
                                clientLastRpc.TryGetValue(clientKey, out uint unknownRpc) &&
                                clientLastCall.TryGetValue(clientKey, out RpcCallInfo unknownCall))
                            {
                                string recvDump = unknownCall.RecvSize != 0
                                    ? DumpBytes(unknownCall.RecvAddr, Math.Min(unknownCall.RecvSize, 96), true)
                                    : string.Empty;
                                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta,
                                    $"[SIFRPC] END sid=0x{runtimeSid:X8} client=0x{clientKey:X8} rpc=0x{unknownRpc:X8} " +
                                    $"result=0x{result:X8} ({unchecked((int)result)}) recv=0x{unknownCall.RecvAddr:X8}/0x{unknownCall.RecvSize:X} " +
                                    $"recvBytes=[{recvDump}]");
                            }
                        }

                        if (cid == SIF_CMD_RPC_CALL &&
                            clientServiceName.TryGetValue(clientKey, out string svcName) &&
                            clientLastRpc.TryGetValue(clientKey, out uint lastRpc))
                        {
                            if (svcName == "FILEIO")
                            {
                                //ConsoleOutput.PrintLine(color, $"[FILEIO END] rpc=0x{lastRpc:X8} result={unchecked((int)result)} retBuf=0x{lastIopToEeDataAddr:X8} retSize={lastIopToEeDataSize} client=0x{client:X8}");
                            }
                            else if (svcName == "SPU2/RSPU2" && clientLastCall.TryGetValue(clientKey, out RpcCallInfo call))
                            {
                                //TraceRspu2($"END rpc=0x{lastRpc:X8} send=0x{call.SendAddr:X8} recv=0x{call.RecvAddr:X8} recvSize={call.RecvSize} ret={DumpBytes(call.RecvAddr, Math.Min(call.RecvSize, 32), true)} client=0x{client:X8}");
                            }
                            else if (svcName == "CDVD N commands / CDVDFSV" && lastRpc == 0x09)
                            {
                                // DIAG (FMV stream-starve): sceCdStRead result = sectors actually
                                // handed to the EE. 0 forever = the cdvdman stream ring is starved.
                                string recvBytes = clientLastCall.TryGetValue(clientKey, out RpcCallInfo stCall)
                                    ? DumpBytes(stCall.RecvAddr, Math.Min(stCall.RecvSize, 16), true)
                                    : "(no recv)";
                                TraceSampled("stend", $">>CdStRead-END result=0x{result:X8} recv=[{recvBytes}]");
                            }
                            else if (svcName == "CDVD S commands / CDVDFSV" &&
                                     clientLastCall.TryGetValue(clientKey, out RpcCallInfo cdvdCall) &&
                                     (lastRpc == 0x24 || lastRpc == 0x26 || lastRpc == 0x01))
                            {
                                //TraceCdvdRpc($"END rpc=0x{lastRpc:X8} send=0x{cdvdCall.SendAddr:X8} sendSize={cdvdCall.SendSize} send={DumpBytes(cdvdCall.SendAddr, Math.Min(cdvdCall.SendSize, 32), false)} recv=0x{cdvdCall.RecvAddr:X8} recvSize={cdvdCall.RecvSize} ret={DumpBytes(cdvdCall.RecvAddr, Math.Min(cdvdCall.RecvSize, 32), true)} client=0x{client:X8}");
                            }
                            else if (svcName == "MCSERV")
                            {
                                // Diagnostic: log the mcserv return so we can see whether
                                // mcman accepted the card (getInfo type/free/formatted) and
                                // whether CHDIR/GETDIR into the save folder SUCCEEDED.
                                // result is rpc_stat.result; the param buffer (eP) is DMA'd
                                // back separately into EE. REMOVE with the rest of the
                                // memcard diagnostics.
                                string recvDump = clientLastCall.TryGetValue(clientKey, out RpcCallInfo mcCall)
                                    ? DumpBytes(mcCall.RecvAddr, Math.Min(mcCall.RecvSize, 32), true)
                                    : "(no recv)";
                                PrintMcserv(ConsoleColor.DarkCyan,
                                    $"[MCSERV END] rpc=0x{lastRpc:X8} result={unchecked((int)result)} recv={recvDump}");
                            }
                        }

                        if (cid == SIF_CMD_RPC_CALL)
                            clientLastCall.Remove(clientKey);

                        return;
                    }

                case SIF_CMD_RPC_BIND:
                    {
                        uint recId = Read32(addr + 0x10, eeMemory);
                        uint pktAddr = Read32(addr + 0x14, eeMemory);
                        uint rpcId = Read32(addr + 0x18, eeMemory);
                        uint client = Read32(addr + 0x1C, eeMemory);
                        uint sid = Read32(addr + 0x20, eeMemory);
                        uint clientKey = client & 0x001FFFFFu;
                        clientSid[clientKey] = sid;
                        string svc = RpcName(sid);
                        string svcText = string.IsNullOrEmpty(svc) ? $"sid=0x{sid:X8}" : svc;
                        PrintRpc(color, $"[{direction}] {name} rec=0x{recId:X8} pkt=0x{pktAddr:X8} rpcid=0x{rpcId:X8} client=0x{client:X8} sid=0x{sid:X8} svc={svcText} addr=0x{addr:X8} size=0x{sizeBytes:X}");

                        if (EnableSifRpcLogger && ShowRpcConsoleOutput && sid != 0 && string.IsNullOrEmpty(svc))
                            ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta,
                                $"[SIFRPC] BIND client=0x{clientKey:X8} sid=0x{sid:X8} pkt=0x{pktAddr:X8} rpcid=0x{rpcId:X8}");

                        return;
                    }

                case SIF_CMD_RPC_CALL:
                    {
                        uint client = Read32(addr + 0x1C, eeMemory);
                        uint rpcNumber = Read32(addr + 0x20, eeMemory);
                        uint sendSize = Read32(addr + 0x24, eeMemory);
                        uint receive = Read32(addr + 0x28, eeMemory);
                        uint recvSize = Read32(addr + 0x2C, eeMemory);
                        uint rmode = Read32(addr + 0x30, eeMemory);
                        uint server = Read32(addr + 0x34, eeMemory);
                        uint sid = clientSid.TryGetValue(client & 0x001FFFFFu, out uint savedSid) ? savedSid : 0;
                        uint serverSid = server != 0 ? Read32(server & 0x001FFFFFu, false) : 0;
                        uint directServer = client != 0 ? Read32((client & 0x001FFFFFu) + 0x04, false) : 0;
                        uint directSid = directServer != 0 ? Read32((directServer & 0x001FFFFFu) + 0x00, false) : 0;

                        if (serverSid != 0)
                            sid = serverSid;
                        else if (sid == 0 && directSid != 0)
                            sid = directSid;
                        string rpcName = RpcName(sid);
                        uint clientKey = client & 0x001FFFFFu;

                        // SifCmdHeader_t is the first 0x10 bytes of every SIF RPC packet.
                        // sceSifCallRpc() sends the RPC argument buffer as the command extra DMA:
                        //     sceSifSendCmd(SIF_CMD_RPC_CALL, call, RPC_PACKET_SIZE, sendbuf, cd->buf, ssize)
                        // Therefore header.dest (+0x04) is the IOP destination that now contains the
                        // FILEIO/LOADFILE argument struct. Do not guess by scanning for strings and do
                        // not reuse stale OTHER_DATA bookkeeping here.
                        uint extraDest = Read32(addr + 0x04, eeMemory);
                        uint sendAddr = sendSize != 0 && extraDest != 0
                            ? extraDest & 0x001FFFFFu
                            : lastEeToIopDataAddr & 0x001FFFFFu;

                        // DIAG: identify the RPC being (re)called during the FMV SIF livelock.
                        if (EnableSifRpcLogger)
                            TraceSampled($"call:{sid:X8}:{rpcNumber:X}",
                                $">>RPC_CALL sid=0x{sid:X8} svc={(rpcName.Length == 0 ? "?" : rpcName)} rpc=0x{rpcNumber:X8} send=0x{sendAddr:X8}/0x{sendSize:X} recv=0x{receive & 0x01FFFFFFu:X8}/0x{recvSize:X}");

                        clientLastCall[clientKey] = new RpcCallInfo(
                            rpcNumber,
                            sendAddr,
                            sendSize,
                            receive & 0x01FFFFFFu,
                            recvSize);
                        clientLastRpc[clientKey] = rpcNumber;

                        if (EnableSifRpcLogger && ShowRpcConsoleOutput && sid != 0 && string.IsNullOrEmpty(rpcName))
                        {
                            string sendDump = string.Empty;
                            if (sendSize != 0 &&
                                eeToIopDataSnapshotsByAddr.TryGetValue(sendAddr, out byte[] unknownSnapshot) &&
                                unknownSnapshot.Length >= sendSize)
                            {
                                sendDump = DumpBytesSnapshot(unknownSnapshot, Math.Min(sendSize, 96));
                            }

                            ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta,
                                $"[SIFRPC] CALL sid=0x{sid:X8} client=0x{clientKey:X8} rpc=0x{rpcNumber:X8} " +
                                $"send=0x{sendAddr:X8}/0x{sendSize:X} recv=0x{receive & 0x01FFFFFFu:X8}/0x{recvSize:X} " +
                                $"rmode=0x{rmode:X8} server=0x{server:X8} sendBytes=[{sendDump}]");
                        }


                        if (!string.IsNullOrEmpty(rpcName))
                        {
                            clientServiceName[clientKey] = rpcName;
                            switch (sid)
                            {
                                case 0x80000001:
                                    if (sendSize == 0)
                                    {
                                        DebugFileIO(rpcNumber, sendAddr, sendSize, Array.Empty<byte>());
                                    }
                                    else if (eeToIopDataSnapshotsByAddr.TryGetValue(sendAddr, out byte[] fileIoSnapshot) &&
                                             fileIoSnapshot.Length >= sendSize)
                                    {
                                        DebugFileIO(rpcNumber, sendAddr, sendSize, fileIoSnapshot);
                                        eeToIopDataSnapshotsByAddr.Remove(sendAddr);
                                    }
                                    //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO CALL] rpc=0x{rpcNumber:X8} recv=0x{receive:X8} recvSize={recvSize} rmode=0x{rmode:X8}");
                                    break;
                                case 0x80000006:
                                    if (sendSize == 0)
                                    {
                                        DebugLoadFile(rpcNumber, sendAddr, sendSize, Array.Empty<byte>());
                                    }
                                    else if (eeToIopDataSnapshotsByAddr.TryGetValue(sendAddr, out byte[] loadFileSnapshot) &&
                                             loadFileSnapshot.Length >= sendSize)
                                    {
                                        DebugLoadFile(rpcNumber, sendAddr, sendSize, loadFileSnapshot);
                                        eeToIopDataSnapshotsByAddr.Remove(sendAddr);
                                    }
                                    break;
                                case 0x80000003:
                                    PrintRpc(ConsoleColor.DarkCyan, $"[RPC:{rpcName}] rpc=0x{rpcNumber:X8} send=0x{sendAddr:X8} size={sendSize}");
                                    break;
                                case 0x80000400:
                                    if (sendSize == 0)
                                    {
                                        DebugMcServ(rpcNumber, sendAddr, sendSize, Array.Empty<byte>());
                                    }
                                    else if (eeToIopDataSnapshotsByAddr.TryGetValue(sendAddr, out byte[] mcServSnapshot) &&
                                             mcServSnapshot.Length >= sendSize)
                                    {
                                        DebugMcServ(rpcNumber, sendAddr, sendSize, mcServSnapshot);
                                        eeToIopDataSnapshotsByAddr.Remove(sendAddr);
                                    }
                                    break;

                                case 0x80000601:
                                    {
                                        //TraceRspu2($"CALL rpc=0x{rpcNumber:X8} send=0x{sendAddr:X8} sendSize={sendSize} recv=0x{receive:X8} recvSize={recvSize} rmode=0x{rmode:X8} server=0x{server:X8} bytes={DumpBytes(sendAddr, Math.Min(sendSize, 64), false)}");
                                        return;
                                    }

                                case 0x80000701:
                                    //DebugLibSd(rpcNumber, sendAddr, sendSize);
                                    break;
                                case 0x80000593: // CDVDFSV S-service RPC functions
                                    {
                                        // IMPORTANT: rpcNumber is a CDVDFSV RPC function index, NOT a raw
                                        // Mechacon S-command.  Raw S-command activity is visible separately
                                        // in the CDVD MMIO trace.  Never run this value through SCommandName().
                                        string fnName = CdvdfsvSFuncName(rpcNumber);
                                        PrintCdvdRpc(ConsoleColor.DarkCyan,
                                            $"[RPC: CDVD S] {fnName} (fn=0x{rpcNumber:X2} send=0x{sendAddr:X8} size={sendSize} bytes=[{DumpBytes(sendAddr, Math.Min(sendSize, 16), false)}])");
                                        break;
                                    }
                                case 0x80000595: // CDVD N commands (sceCdRead/etc via CDVDFSV)
                                    {
                                        // The N service rpc# is a CDVDFSV function index (its own
                                        // namespace), not the raw mechacon N-command.  For reads the
                                        // sceCdRead struct's first word is the LBN -> resolve the file.
                                        string fileInfo = string.Empty;
                                        if (rpcNumber <= 2 && sendSize >= 4) // read / cdda_read
                                        {
                                            uint lba = Read32(sendAddr, false);
                                            string f = PX86.PS2Emulator.HWController.Cdvd.instance?.ResolveSectorFile(lba);
                                            if (!string.IsNullOrEmpty(f)) fileInfo = $" lbn={lba} file=\"{f}\"";
                                        }
                                        PrintCdvdRpc(ConsoleColor.DarkCyan,
                                            $"[RPC: CDVD N] {CdvdfsvNFuncName(rpcNumber)} (fn=0x{rpcNumber:X2} size={sendSize}){fileInfo}");

                                        // DIAG (FMV stream-starve): fn0x09 = sceCdStRead is the call the
                                        // EE spins on when the FMV wedges — log its full argument struct
                                        // (sectors, buf, mode) into the IPU trace so request vs delivery
                                        // is visible inline with the CDVD read lines.
                                        if (rpcNumber == 0x09)
                                            TraceSampled("stcall", $">>CdStRead-CALL args=[{DumpBytes(sendAddr, Math.Min(sendSize, 20), false)}]");
                                        break;
                                    }
                                default:
                                    PrintRpc(ConsoleColor.DarkCyan, $"[RPC:{rpcName}] rpc=0x{rpcNumber:X8} send=0x{sendAddr:X8} size={sendSize}");
                                    break;
                            }
                        }
                        return;
                    }

                case SIF_CMD_RPC_OTHER_DATA:
                    {
                        uint receive = Read32(addr + 0x1C, eeMemory);
                        uint src = Read32(addr + 0x20, eeMemory);
                        uint dest = Read32(addr + 0x24, eeMemory);
                        uint size = Read32(addr + 0x28, eeMemory);

                        // Debug only: RPC_OTHER_DATA is its own RPC packet type. It is not the
                        // argument buffer for the previous SIF_CMD_RPC_CALL, so do not let it overwrite
                        // lastEeToIopDataAddr. The RPC_CALL argument buffer is resolved from the
                        // SifCmdHeader_t.dest field at packet +0x04 above.
                        if (eeMemory)
                        {
                            lastIopToEeDataAddr = dest & 0x01FFFFFFu;
                            lastIopToEeDataSize = size;
                        }

                        //ConsoleOutput.PrintLine(color, $"[{direction}] {name} receive=0x{receive:X8} src=0x{src:X8} dest=0x{dest:X8} size={size} addr=0x{addr:X8} pktSize=0x{sizeBytes:X}");
                        return;
                    }

                default:
                    return;
            }
        }

        // CDVDFSV S-service RPC function indices.  This is a separate namespace from
        // the raw Mechacon S-command register values.  The base mapping follows libcdvd's
        // CD_SCMD_CMDS table.  DNAS/newer extensions not proven here remain explicitly
        // unknown instead of being mislabeled as raw S-commands.
        private static string CdvdfsvSFuncName(uint fn)
        {
            return fn switch
            {
                0x01 => "read_clock",
                0x02 => "write_clock",
                0x03 => "get_disk_type",
                0x04 => "get_error",
                0x05 => "tray_req",
                0x06 => "read_ilink_id",
                0x07 => "write_ilink_id",
                0x08 => "read_nvm",
                0x09 => "write_nvm",
                0x0A => "dec_set",
                0x0B => "apply_scmd",
                0x0C => "status",
                0x0D => "set_hd_mode",
                0x0E => "open_config",
                0x0F => "close_config",
                0x10 => "read_config",
                0x11 => "write_config",
                0x12 => "read_console_id",
                0x13 => "write_console_id",
                0x14 => "read_mechacon_version",
                0x15 => "ctrl_audio_digital_out",
                0x16 => "break",
                0x17 => "read_subq",
                0x18 => "forbid_dvdp",
                0x19 => "auto_adjust_ctrl",
                0x1A => "read_model_name",
                0x1B => "write_model_name",
                0x1C => "forbid_read",
                0x1D => "spin_ctrl",
                0x1E => "boot_certify",
                0x1F => "cancel_poweroff",
                0x20 => "blue_led_ctrl",
                0x21 => "poweroff",
                0x22 => "mmode",
                0x23 => "set_thread_priority",
                0x24 => "read_guid",
                0x26 => "read_model_id",
                _ => $"dn/extended_fn0x{fn:X2}"
            };
        }

        private static string CdvdfsvNFuncName(uint fn)
        {
            return fn switch
            {
                0x01 => "read",
                0x02 => "cdda_read",
                0x03 => "get_toc",
                0x04 => "seek",
                0x05 => "standby",
                0x06 => "stop",
                0x07 => "pause",
                0x08 => "break",
                0x0C => "read_key",
                0x0E => "status/disk_ready",
                _ => $"fn0x{fn:X2}"
            };
        }

        private static string RpcName(uint id)
        {
            return id switch
            {
                0x80000001 => "FILEIO",
                0x80000003 => "IOP heap alloc / FILEIO",
                0x80000006 => "LOADFILE",
                0x80000100 => "PADMAN",
                0x80000101 => "PADMAN ext",
                0x80000400 => "MCSERV",
                0x80000592 => "CDVD Init / CDVDFSV",
                0x80000593 => "CDVD S commands / CDVDFSV",
                0x80000595 => "CDVD N commands / CDVDFSV",
                0x80000597 => "CDVD SearchFile / CDVDFSV",
                0x8000059A => "CDVD Disk Ready / CDVDFSV",
                0x80000701 => "LIBSD Remote / SDRDRV",
                0x80000901 => "MTAP Port Open",
                0x80000902 => "MTAP Port Close",
                0x80000903 => "MTAP Get Connection",
                0x80001400 => "EYETOY",
                0x80000601 => "SPU2/RSPU2",
                _ => ""
            };
        }

        private static uint FileIoArgBase(byte[] sendSnapshot, uint sendSize)
        {
            // In this emulator's SIF1 capture path, the FILEIO argument bytes can be
            // preceded by the 0x10-byte SIF command header. ps2sdk's fioOpen/fioRead
            // structs themselves still start at {mode/name} and {fd/ptr/size/read_data};
            // this only selects where that struct begins inside the captured debug buffer.
            if (sendSnapshot != null &&
                sendSnapshot.Length >= 0x14 &&
                Read32Snapshot(sendSnapshot, 0x08) == SIF_CMD_RPC_CALL)
                return 0x10u;

            return 0u;
        }

        private void DebugFileIO(uint rpc, uint sendAddr, uint sendSize, byte[] sendSnapshot)
        {
            sendAddr &= 0x001FFFFFu;
            uint argBase = FileIoArgBase(sendSnapshot, sendSize);

            // ps2sdk ee/kernel/src/fileio.c argument layouts:
            // fioOpen:    struct _fio_open_arg  { int mode; char name[FIO_PATH_MAX]; }
            // fioRead:    struct _fio_read_arg  { int fd; void *ptr; int size; struct _fio_read_data *read_data; }
            // fioWrite:   struct _fio_write_arg { int fd; const void *ptr; int size; int mis; byte aligned[16]; }
            // fioLseek:   struct _fio_lseek_arg { union { int fd; int result; } p; int offset; int whence; }
            // fioGetstat: struct _fio_getstat_arg { union { io_stat_t *buf; int result; } p; char name[FIO_PATH_MAX]; }
            switch (rpc)
            {
                case 0x00: // FIO_F_OPEN / fioOpen
                    {
                        int mode = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x00));
                        uint nameOffset = argBase + 0x04u;
                        string path = ReadStringSnapshot(sendSnapshot, nameOffset);
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] OPEN path=\"{path}\" mode=0x{mode:X8} send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                case 0x01: // FIO_F_CLOSE / fioClose
                    {
                        int fd = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x00));
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] CLOSE fd={fd} send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                case 0x02: // FIO_F_READ / fioRead
                    {
                        int fd = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x00));
                        uint dst = Read32Snapshot(sendSnapshot, argBase + 0x04);
                        int size = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x08));
                        uint readData = Read32Snapshot(sendSnapshot, argBase + 0x0C);
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] READ fd={fd} dst=0x{dst:X8} size={size} readData=0x{readData:X8} send=0x{sendAddr:X8} rpcSize={sendSize}");
                        break;
                    }

                case 0x03: // FIO_F_WRITE / fioWrite
                    {
                        int fd = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x00));
                        uint src = Read32Snapshot(sendSnapshot, argBase + 0x04);
                        int size = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x08));
                        int mis = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x0C));
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] WRITE fd={fd} src=0x{src:X8} size={size} mis={mis} send=0x{sendAddr:X8} rpcSize={sendSize}");
                        break;
                    }

                case 0x04: // FIO_F_LSEEK / fioLseek
                    {
                        int fd = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x00));
                        int offset = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x04));
                        int whence = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x08));
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] LSEEK fd={fd} offset={offset} whence={whence} send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                case 0x05: // FIO_F_IOCTL / fioIoctl
                    {
                        int fd = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x00));
                        int request = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x04));
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] IOCTL fd={fd} request=0x{request:X8} send=0x{sendAddr:X8} size={sendSize} bytes={DumpBytesSnapshot(sendSnapshot, Math.Min(sendSize, 64))}");
                        break;
                    }

                case 0x06: // FIO_F_REMOVE / fioRemove
                    {
                        string path = ReadStringSnapshot(sendSnapshot, argBase + 0x00);
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] REMOVE path=\"{path}\" send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                case 0x07: // FIO_F_MKDIR / fioMkdir
                    {
                        string path = ReadStringSnapshot(sendSnapshot, argBase + 0x00);
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] MKDIR path=\"{path}\" send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                case 0x08: // FIO_F_RMDIR / fioRmdir
                    {
                        string path = ReadStringSnapshot(sendSnapshot, argBase + 0x00);
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] RMDIR path=\"{path}\" send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                case 0x09: // FIO_F_DOPEN / fioDopen
                    {
                        string path = ReadStringSnapshot(sendSnapshot, argBase + 0x00);
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] DOPEN path=\"{path}\" send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                case 0x0A: // FIO_F_DCLOSE / fioDclose
                    {
                        int fd = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x00));
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] DCLOSE fd={fd} send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                case 0x0B: // FIO_F_DREAD / fioDread
                    {
                        int fd = unchecked((int)Read32Snapshot(sendSnapshot, argBase + 0x00));
                        uint dirent = Read32Snapshot(sendSnapshot, argBase + 0x04);
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] DREAD fd={fd} dirent=0x{dirent:X8} send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                case 0x0C: // FIO_F_GETSTAT / fioGetstat
                    {
                        uint statBuf = Read32Snapshot(sendSnapshot, argBase + 0x00);
                        uint nameOffset = argBase + 0x04u;
                        string path = ReadStringSnapshot(sendSnapshot, nameOffset);
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] GETSTAT path=\"{path}\" stat=0x{statBuf:X8} send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                case 0x0D: // FIO_F_CHSTAT / fioChstat
                    {
                        uint cbit = Read32Snapshot(sendSnapshot, argBase + 0x00);
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] CHSTAT cbit=0x{cbit:X8} send=0x{sendAddr:X8} size={sendSize} bytes={DumpBytesSnapshot(sendSnapshot, Math.Min(sendSize, 64))}");
                        break;
                    }

                case 0x0E: // FIO_F_FORMAT / fioFormat
                    {
                        string path = ReadStringSnapshot(sendSnapshot, argBase + 0x00);
                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[FILEIO] FORMAT path=\"{path}\" send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                default:
                    //ConsoleOutput.PrintLine(ConsoleColor.DarkCyan, $"[FILEIO] rpc=0x{rpc:X8} send=0x{sendAddr:X8} size={sendSize} bytes={DumpBytesSnapshot(sendSnapshot, sendSize)}");
                    break;
            }
        }

        private void DebugLoadFile(uint rpc, uint sendAddr, uint sendSize, byte[] sendSnapshot)
        {
            sendAddr &= 0x001FFFFFu;

            switch (rpc)
            {
                case 0x00: // LoadModule
                case 0x01: // LoadModuleBuffer-ish / variant
                    {
                        uint argLen = Read32Snapshot(sendSnapshot, 0x00);
                        uint modres = Read32Snapshot(sendSnapshot, 0x04);
                        string path = ReadStringSnapshot(sendSnapshot, 0x08, 128);
                        string args = ReadStringSnapshot(sendSnapshot, 0x104, 252);

                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[LOADFILE] rpc=0x{rpc:X8} path=\"{path}\" argLen={argLen} args=\"{args}\" modres=0x{modres:X8} send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                case 0x06: // LF_F_MOD_BUF_LOAD / SifLoadModuleBuffer
                    {
                        uint iopPtr = Read32Snapshot(sendSnapshot, 0x00) & 0x001FFFFFu;
                        uint argLen = Read32Snapshot(sendSnapshot, 0x04);
                        string args = ReadStringSnapshot(sendSnapshot, 0x108, 128);
                        uint w0 = Read32(iopPtr + 0x00, false);
                        uint w1 = Read32(iopPtr + 0x04, false);
                        uint w2 = Read32(iopPtr + 0x08, false);
                        uint w3 = Read32(iopPtr + 0x0C, false);
                        string magic = w0 == 0x464C457Fu ? "ELF/IRX" : "UNKNOWN";

                        //ConsoleOutput.PrintLine(ConsoleColor.Cyan,
                        //    $"[LOADFILE] MOD_BUF_LOAD ptr=0x{iopPtr:X8} magic={magic} " +
                        //    $"head={w0:X8} {w1:X8} {w2:X8} {w3:X8} argLen={argLen} args=\"{args}\" " +
                        //    $"send=0x{sendAddr:X8} size={sendSize}");
                        break;
                    }

                default:
                    //ConsoleOutput.PrintLine(ConsoleColor.DarkCyan, $"[LOADFILE] rpc=0x{rpc:X8} send=0x{sendAddr:X8} size={sendSize}");
                    break;
            }
        }

        private void DebugMcServ(uint rpc, uint sendAddr, uint sendSize, byte[] sendSnapshot)
        {
            switch (rpc)
            {
                case 0x00:
                    PrintMcserv(ConsoleColor.Cyan, $"[MCSERV] INIT send=0x{sendAddr:X8} size={sendSize}");
                    break;

                case 0x01:
                    PrintMcserv(ConsoleColor.Cyan, $"[MCSERV] PORT/CARD request send=0x{sendAddr:X8} size={sendSize} bytes={DumpBytesSnapshot(sendSnapshot, sendSize)}");
                    break;

                default:
                    PrintMcserv(ConsoleColor.DarkCyan, $"[MCSERV] rpc=0x{rpc:X8} send=0x{sendAddr:X8} size={sendSize} bytes={DumpBytesSnapshot(sendSnapshot, sendSize)}");
                    break;
            }
        }

        private void DebugLibSd(uint rpc, uint sendAddr, uint sendSize)
        {
            uint function = sendSize >= 4 ? Read32(sendAddr + 0x00, false) : 0;

            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[LIBSD/SDRDRV] rpc=0x{rpc:X8} func=0x{function:X8} send=0x{sendAddr:X8} size={sendSize} bytes={DumpBytes(sendAddr, Math.Min(sendSize, 32), false)}");
        }


        private static byte[] SnapshotMemory(uint addr, uint sizeBytes, bool eeMemory)
        {
            uint max = Math.Min(sizeBytes, 4096u);
            byte[] snapshot = new byte[max];

            for (uint i = 0; i < max; i++)
                snapshot[i] = Read8(addr + i, eeMemory);

            return snapshot;
        }

        private static uint Read32Snapshot(byte[] snapshot, uint offset)
        {
            if (snapshot == null || offset + 3u >= snapshot.Length)
                return 0;

            return
                (uint)snapshot[offset + 0u] |
                ((uint)snapshot[offset + 1u] << 8) |
                ((uint)snapshot[offset + 2u] << 16) |
                ((uint)snapshot[offset + 3u] << 24);
        }

        private static string ReadStringSnapshot(byte[] snapshot, uint offset, int maxLen = 256)
        {
            if (snapshot == null || offset >= snapshot.Length)
                return string.Empty;

            StringBuilder sb = new StringBuilder();
            int max = Math.Min(maxLen, snapshot.Length - (int)offset);

            for (int i = 0; i < max; i++)
            {
                byte b = snapshot[(int)offset + i];
                if (b == 0)
                    break;
                sb.Append((char)b);
            }

            return sb.ToString();
        }

        private static string DumpBytesSnapshot(byte[] snapshot, uint size)
        {
            StringBuilder sb = new StringBuilder();
            uint max = snapshot != null
                ? Math.Min(size, (uint)snapshot.Length)
                : 0;

            for (uint i = 0; i < max; i++)
            {
                if (i != 0)
                    sb.Append(' ');
                sb.Append(snapshot[i].ToString("X2"));
            }

            if (size > max)
                sb.Append(" ...");

            return sb.ToString();
        }

        private static string ReadString(uint addr, bool eeMemory, int maxLen = 256)
        {
            StringBuilder sb = new StringBuilder();

            for (int i = 0; i < maxLen; i++)
            {
                byte b = Read8(addr + (uint)i, eeMemory);
                if (b == 0) break;
                sb.Append((char)b);
            }

            return sb.ToString();
        }
        private static uint Read32(uint addr, bool eeMemory)
        {
            if (eeMemory)
                return RAM.EE[(addr & 0x01FFFFFFu) >> 2];

            return RAM.IOP[(addr & 0x001FFFFFu) >> 2];
        }

        private static byte Read8(uint addr, bool eeMemory)
        {
            uint word = Read32(addr, eeMemory);
            return (byte)(word >> (int)((addr & 3) * 8));
        }
        private static string DumpBytes(uint addr, uint size, bool eeMemory)
        {
            StringBuilder sb = new StringBuilder();
            uint max = Math.Min(size, 64);

            for (uint i = 0; i < max; i++)
            {
                if (i != 0) sb.Append(' ');
                sb.Append(Read8(addr + i, eeMemory).ToString("X2"));
            }

            if (size > max) sb.Append(" ...");
            return sb.ToString();
        }

    }
}
