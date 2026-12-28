namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        // PGRAPH MMIO, context cache and indexed internal register storage.
        // The backing state is distinct from PFIFO and PRAMIN.
        private readonly uint[] graphContext = GC.AllocateArray<uint>(0x2000 / 4, pinned: true);
        // Subchannel whose object context is in graphContext 0x14C-0x15C (-1: recopy).
        private int contextSubchannel = -1;
        private readonly uint[] graphTileRDI = new uint[0xB0 / 4];
        private readonly uint[] graphConstants = GC.AllocateArray<uint>(192 * 4, pinned: true);
        private readonly uint[] graphProgram = new uint[136 * 4];
        private readonly uint[] graphRDI3D = new uint[15];
        private uint graphRDIE0, graphRDIDF;
        private uint graphFIFO, graphTable, graphPointer, graphPending, graphEnable;
        private uint graphTrapAddress, graphTrapData;
        private bool graphContextWait, graphFlipWait, graphNotifyWait;
        // Console-thread diagnostic: an accepted FLIP_INCREMENT is a newly
        // generated guest frame, after its preceding rendering has retired.
        // This counter is host telemetry, not serialized NV2A hardware state.
        internal ulong CompletedFlipCount { get; private set; }
        internal bool UsesFlipRing => CompletedFlipCount != 0 && ((graphContext[0x710 / 4] >> 28) & 7) != 0;
        private bool graphNotifySubmissionPending;
        internal bool GraphNotifySubmissionPending => Volatile.Read(ref graphNotifySubmissionPending);
        private readonly uint[] graphNotifyDMA = new uint[0x10000];
        private uint notifierObject, notifierAddress, notifierMode;
        private bool notifierPending, notifierCompletion;
        private uint graphSemaphoreInstance;
        private bool graphSemaphoreBound;
        private uint GraphInterrupt => (Volatile.Read(ref graphPending) & Volatile.Read(ref graphEnable)) != 0 ? 0x1000u : 0;

        private void ResetPGRAPH()
        {
            Array.Clear(graphContext); Array.Clear(graphTileRDI); contextSubchannel = -1;
            Array.Clear(graphConstants); Array.Clear(graphProgram); constantsChanged = programChanged = true; Array.Clear(graphRDI3D);
            graphRDIE0 = graphRDIDF = 0;
            graphFIFO = graphTable = graphPointer = graphPending = graphEnable = 0;
            graphTrapAddress = graphTrapData = 0;
            CompletedFlipCount = 0;
            graphContextWait = graphFlipWait = graphNotifyWait = graphNotifySubmissionPending = false;
            Array.Clear(graphNotifyDMA);
            notifierObject = notifierAddress = notifierMode = 0;
            notifierPending = notifierCompletion = false;
            graphSemaphoreInstance = 0; graphSemaphoreBound = false;
            ResetSurface();
            ResetKelvinState();
        }

        // Explicitly decoded configuration/state registers. In particular,
        // reserved holes and unknown command registers are not accepted.
        // Electrical debug controls and tile compression effects remain unmodeled.
        private static bool GraphRegister(uint offset) => offset switch
        {
            0x080 or 0x084 or 0x088 or 0x08C or 0x090 or 0x094 or 0x098 or 0x09C => true,
            >= 0x144 and < 0x200 => true,
            0xFBC or 0xFC0 or 0x710 or 0x750 or 0x764 or 0x880 or 0xB10 or 0xB80 or 0xB84 or 0xB88 or 0xFB4 or 0xFB8 or 0xFC4 => true,
            >= 0x900 and < 0x980 when (offset & 0xF) != 0xC => true,
            >= 0x980 and <= 0x9A8 => true,
            >= 0x1800 and <= 0x1860 => true,
            >= 0x1864 and <= 0x1958 => true,
            >= 0x1980 and <= 0x19B0 => true,
            >= 0x19BC and <= 0x1A8C => true,
            0x1A90 or 0x1AA4 or 0x1AA8 or 0x1AAC or 0x1AB0 or 0x1AB4 or 0x1ABC => true,
            _ => false
        };

        private int ReadRDI(out uint value)
        {
            uint index = graphContext[0x750 / 4];
            uint select = (index >> 16) & 0x1FF, address = index & 0x1FFC;
            value = 0;
            switch (select)
            {
                case 0x17 when address / 4 < graphConstants.Length:
                    value = graphConstants[(address / 4) ^ 3]; break;
                case 0xEA when address / 4 < graphTileRDI.Length:
                    value = graphTileRDI[address / 4]; break;
                case 0x3D when address / 4 < graphRDI3D.Length:
                    value = graphRDI3D[address / 4]; break;
                case 0xE0 when address == 0x50: value = graphRDIE0; break;
                case 0xDF when address == 8: value = graphRDIDF; break;
                default: return -2;
            }
            graphContext[0x750 / 4] = (index & ~0x1FFCu) | ((address + 4) & 0x1FFC);
            return 0;
        }

        private int WriteRDI(uint mask, uint value)
        {
            uint index = graphContext[0x750 / 4];
            uint select = (index >> 16) & 0x1FF, address = index & 0x1FFC;
            switch (select)
            {
                case 0x17 when address / 4 < graphConstants.Length:
                    graphConstants[(address / 4) ^ 3] = (graphConstants[(address / 4) ^ 3] & ~mask) | value; constantsChanged = true; break;
                case 0xEA when address / 4 < graphTileRDI.Length:
                    graphTileRDI[address / 4] = (graphTileRDI[address / 4] & ~mask) | value; break;
                case 0x3D when address / 4 < graphRDI3D.Length:
                    graphRDI3D[address / 4] = (graphRDI3D[address / 4] & ~mask) | value; break;
                case 0xE0 when address == 0x50: graphRDIE0 = (graphRDIE0 & ~mask) | value; break;
                case 0xDF when address == 8: graphRDIDF = (graphRDIDF & ~mask) | value; break;
                default: return -2;
            }
            graphContext[0x750 / 4] = (index & ~0x1FFCu) | ((address + 4) & 0x1FFC);
            return 0;
        }

        // Channel context image: the header and vertex constants are the
        // documented portions of the context image. Other serialized pipeline
        // state is not yet restored by this implementation.
        private int TransferGraphContext(uint command)
        {
            uint address = graphPointer << 4;
            const uint constantOffset = 0x231C;
            if (address > 0xFFFFC) return -2;
            uint user = (command & 1) != 0 ? pramin[address / 4] : graphContext[0x148 / 4];
            contextSubchannel = -1;
            if ((user & 1) != 0 && (ulong)address + constantOffset + (uint)graphConstants.Length * 4 > 0x100000) return -2;
            if ((command & 1) != 0)
            {
                graphContext[0x148 / 4] = user;
                graphSemaphoreBound = false; // DMA bindings outside the known context image are not restored.
                kelvinSurface = default;
                ResetKelvinState();
                if ((user & 1) != 0)
                    for (int i = 0; i < graphConstants.Length; i++) graphConstants[i ^ 3] = pramin[(address + constantOffset) / 4 + i];
                    constantsChanged = true;
            }
            if ((command & 2) != 0)
            {
                pramin[address / 4] = graphContext[0x148 / 4];
                if ((user & 1) != 0)
                    for (int i = 0; i < graphConstants.Length; i++) pramin[(address + constantOffset) / 4 + i] = graphConstants[i ^ 3];
            }
            return 0;
        }

        private int ReadPGRAPH(uint offset, out uint value)
        {
            value = 0;
            // Busy status observes GPU completion: outstanding work finishes
            // now, at this guest instruction, rather than on a host schedule.
            if (offset == 0x700 && SurfaceWorkOutstanding)
            {
                int synced = SynchronizeOutstanding?.Invoke(ulong.MaxValue) ?? 0;
                if (synced < 0) return synced;
            }
            lock (fifoLock)
            {
                switch (offset)
                {
                    case 0x100: value = graphPending; break;
                    case 0x104: case 0x108: value = graphContext[offset / 4]; break;
                    case 0x140: value = graphEnable; break;
                    case 0x700: value = SurfaceWorkPending ? 1u : 0u; break;
                    case 0x704: value = graphTrapAddress; break;
                    case 0x708: value = graphTrapData; break;
                    case 0x70C: // Upper trapped data word; FIFO packets carry 32-bit data.
                        value = 0;
                        break;
                    case 0x71C: // INCREMENT is a write-trigger, not a retained command.
                    case 0x788: // CHANNEL_CTX_TRIGGER is also self-clearing.
                        value = 0;
                        break;
                    case 0x720: value = graphFIFO; break;
                    case 0x754: return ReadRDI(out value);
                    case 0x780: value = graphTable; break;
                    case 0x784: value = graphPointer; break;
                    default:
                        if (!GraphRegister(offset)) return -2;
                        value = graphContext[offset / 4]; break;
                }
                return 0;
            }
        }

        private int WritePGRAPH(uint offset, uint mask, uint value)
        {
            lock (fifoLock)
            {
                switch (offset)
                {
                    case 0x100:
                        graphPending &= ~value;
                        if ((graphPending & 0x1000) == 0) graphContextWait = false;
                        if ((graphPending & 0x100000) == 0 && !graphNotifySubmissionPending) graphNotifyWait = false;
                        pic.SetInterrupt(PIC.IRQ.GPU, IRQ);
                        break;
                    case 0x140:
                        graphEnable = ((graphEnable & ~mask) | value) & 0x011137D1;
                        pic.SetInterrupt(PIC.IRQ.GPU, IRQ); break;
                    case 0x71C:
                        // READ_3D advances the consumer slot, modulo the guest
                        // programmed ring size. Never fabricate a completed flip.
                        if ((value & 1) != 0) return -2; // BLIT flip not implemented
                        if ((value & 2) != 0)
                        {
                            uint surface = graphContext[0x710 / 4], modulo = (surface >> 28) & 7;
                            if (modulo == 0) return -2;
                            SetGraphSurface((surface & ~0x07000000u) | ((((surface >> 24) & 7) + 1) % modulo << 24));
                        }
                        break;
                    case 0x720: graphFIFO = ((graphFIFO & ~mask) | value) & 1; break;
                    case 0x754: return WriteRDI(mask, value);
                    case 0x780: graphTable = ((graphTable & ~mask) | value) & 0xFFFF; break;
                    case 0x784: graphPointer = ((graphPointer & ~mask) | value) & 0xFFFF; break;
                    case 0x788:
                        if ((value & ~3u) != 0) return -2;
                        if (value != 0)
                        {
                            int result = TransferGraphContext(value);
                            if (result != 0) return result;
                        }
                        break;
                    case 0x710:
                        SetGraphSurface((graphContext[0x710 / 4] & ~mask) | value);
                        break;
                    case 0x104: case 0x108: case 0x700: case 0x704: case 0x708: case 0x70C:
                        break; // read-only status
                    default:
                        if (!GraphRegister(offset)) return -2;
                        graphContext[offset / 4] = (graphContext[offset / 4] & ~mask) | value;
                        contextSubchannel = -1;
                        break;
                }
                ScheduleFIFO();
                return 0;
            }
        }

        private void SetGraphSurface(uint surface)
        {
            graphContext[0x710 / 4] = surface;
            if (((surface >> 24) & 7) != ((surface >> 20) & 7))
                graphFlipWait = false;
        }

        private int SelectGraphChannel(uint channel)
        {
            if ((graphContext[0x144 / 4] & 0x10000) != 0 && ((graphContext[0x148 / 4] >> 24) & 31) == channel) return 0;
            if (WaitForSurfaceWork(0x200C)) return 1;
            if ((graphContext[0x08C / 4] & 4) != 0) return -2; // hardware context switching not implemented
            graphTrapAddress = (graphTrapAddress & ~0x01F00000u) | (channel << 20);
            graphPending |= 0x1000;
            graphContextWait = true;
            Volatile.Write(ref fifoInterruptEvent, 1);
            return 1;
        }

        // NV4+ common object methods. The notifier DMA object is per RAMIN
        // graphics object, not a property of the currently selected subchannel.
        private int BindNotifier(uint instance, uint handle, uint channel)
        {
            if (!LookupObject(handle, channel, out uint context) || (context & 0x30000) is not (0 or 0x10000))
                return -2;
            uint dma = (context & 0xFFFF) << 4;
            uint type = pramin[dma / 4] & 0xFFF;
            if (type == 0x30) // NULL object: no notifier DMA destination.
            {
                graphNotifyDMA[instance >> 4] = 0;
                return 0;
            }
            if (type is not (2 or 3 or 0x3D))
                return -2;
            graphNotifyDMA[instance >> 4] = dma + 1;
            return 0;
        }

        private int RequestNotifier(uint instance, uint mode)
        {
            uint binding = graphNotifyDMA[instance >> 4];
            if (binding == 0 || mode > 1 || notifierPending || notifierCompletion)
                return -2;
            if (SurfaceAddress(binding - 1, 0, 16, true, out notifierAddress) < 0 || (notifierAddress & 3) != 0)
                return -2;
            notifierObject = instance;
            notifierMode = mode;
            notifierPending = true;
            return 0;
        }

        private void CompleteNotifier()
        {
            // Timestamp and status are visible only after the ordered graphics
            // operation has completed. The status word is published last.
            if (!notifierCompletion || SurfaceWorkPending || dmaWords != 0)
                return;
            ulong timestamp = Volatile.Read(ref timerTicks) << 5;
            bool bigEndian = (pfifo[DMA_FETCH / 4] & 0x80000000) != 0;
            uint low = (uint)timestamp, high = (uint)(timestamp >> 32);
            QueueDMAWrite(notifierAddress, bigEndian ? SwapFIFO(high) : low, bigEndian ? SwapFIFO(low) : high, 0, 0);
            notifierCompletion = false;
            dmaNotifyInterrupt = notifierMode == 1;
        }

        // Called under fifoLock after all preceding staged GPU work is submitted.
        private void PublishGraphMethodTrap()
        {
            Volatile.Write(ref graphNotifySubmissionPending, false);
            graphPending |= 0x100000;
            Volatile.Write(ref fifoInterruptEvent, 1);
        }

        private int Kelvin(uint method, uint data, uint channel)
        {
            uint surface = graphContext[0x710 / 4];
            switch (method)
            {
                case 0x100:
                    if (data == 0) return 0;
                    // NO_OPERATION with nonzero data is a software-method trap,
                    // not WAIT_FOR_IDLE. The preceding work is accepted in command
                    // order (the open batch executes before anything decoded later,
                    // and every guest observation of GPU results or of memory the
                    // GPU still reads is guarded), so a small open batch raises the
                    // IRQ now and keeps accumulating; a large one is handed off
                    // first so the host GPU does not fall far behind the sources it reads.
                    graphContext[0x108 / 4] = 1;
                    graphTrapData = data;
                    graphNotifyWait = true;
                    if (surfaceTransferCount != 0 && !KeepBatchOpen) Volatile.Write(ref graphNotifySubmissionPending, true);
                    else PublishGraphMethodTrap();
                    return 0;
                // WAIT_FOR_IDLE orders later PGRAPH work after earlier work,
                // which the in-order Vulkan queue already guarantees. Guest
                // observation of idleness (status, results) synchronizes there.
                case 0x110: return data != 0 ? -2 : 0;
                case 0x120:
                    SetGraphSurface((surface & ~0x07000000u) | ((data & 7) << 24));
                    return 0;
                case 0x124:
                    SetGraphSurface((surface & ~0x00700000u) | ((data & 7) << 20));
                    return 0;
                case 0x128:
                    SetGraphSurface((surface & ~0x70000000u) | ((data & 7) << 28));
                    return 0;
                case 0x12C:
                    // The field capture is queued behind all earlier rendering.
                    uint modulo = (surface >> 28) & 7;
                    if (modulo == 0 || data != 0) return -2;
                    SetGraphSurface((surface & ~0x00700000u) | ((((surface >> 20) & 7) + 1) % modulo << 20));
                    CompletedFlipCount++;
                    return 0;
                case 0x130:
                    if (data != 0) return -2;
                    if (((surface >> 20) & 7) != ((surface >> 24) & 7)) return 0;
                    graphFlipWait = true; return 0;
                case 0x184: case 0x188: case 0x190: case 0x194: case 0x198:
                case 0x19C: case 0x1A0: case 0x1A4: case 0x1A8:
                    return BindKelvinDMA(method, data, channel);
                case 0x1D6C:
                    if ((data & 3) != 0) return -2;
                    graphContext[0x19A0 / 4] = data; return 0;
                case 0x1D70:
                    // PGRAPH release is an ordered GPU write, not a PFIFO idle
                    // request. Retry only when the decoded command batch is full.
                    if (surfaceTransferCount == surfaceTransfers.Length) return 1;
                    if (!graphSemaphoreBound) return -2;
                    uint graphSemaphoreOffset = graphContext[0x19A0 / 4];
                    uint flags = pramin[graphSemaphoreInstance / 4];
                    uint limit = pramin[graphSemaphoreInstance / 4 + 1];
                    uint frame = pramin[graphSemaphoreInstance / 4 + 2];
                    if ((flags & 0xFFF) is not (3 or 0x3D) || (flags & 0x30000) is 0x10000 or 0x30000 || (flags & 0x3000) == 0x1000) return -2;
                    ulong target = (ulong)((frame & 0xFFFFF000) | (flags >> 20)) + graphSemaphoreOffset;
                    if ((ulong)graphSemaphoreOffset + 3 > limit || target + 3 >= PX86.XBOXEmulator.Memory.RAM.SIZE_RAM || (target & 3) != 0) return -2;
                    QueueRelease((uint)target, data);
                    return 0;
                case 0x1D98: graphContext[0x1864 / 4] = data & 0x0FFF0FFF; return 0;
                case 0x1D9C: graphContext[0x1868 / 4] = data & 0x0FFF0FFF; return 0;
                case 0x1EA0:
                    if (data >= 136) return -2;
                    graphContext[0xFB8 / 4] = (graphContext[0xFB8 / 4] & ~0xFF00u) | (data << 8); return 0;
                case 0x1E9C:
                    if (data >= 136) return -2;
                    graphContext[0xFC4 / 4] = (graphContext[0xFC4 / 4] & ~0xFFu) | data; return 0;
                case 0x1EA4:
                    if (data >= 192) return -2;
                    graphContext[0xFC4 / 4] = (graphContext[0xFC4 / 4] & ~0xFF00u) | (data << 8); return 0;
                case >= 0xB00 and < 0xB80:
                    uint programLoad = graphContext[0xFC4 / 4] & 0xFF;
                    if (programLoad >= 136) return -2;
                    graphProgram[programLoad * 4 + ((method >> 2) & 3)] = data; programChanged = true;
                    if ((method & 0xC) == 0xC) graphContext[0xFC4 / 4] = (graphContext[0xFC4 / 4] & ~0xFFu) | (programLoad + 1);
                    return 0;
                case >= 0xB80 and < 0xC00:
                    uint constantLoad = (graphContext[0xFC4 / 4] >> 8) & 0xFF;
                    if (constantLoad >= 192) return -2;
                    graphConstants[constantLoad * 4 + ((method >> 2) & 3)] = data; constantsChanged = true;
                    if ((method & 0xC) == 0xC) graphContext[0xFC4 / 4] = (graphContext[0xFC4 / 4] & ~0xFF00u) | ((constantLoad + 1) << 8);
                    return 0;
                default: return KelvinStateMethod(method, data, channel);
            }
        }
    }
}
