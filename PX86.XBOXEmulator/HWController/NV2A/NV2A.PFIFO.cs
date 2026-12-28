namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        // PFIFO local offsets, distinct from BAR0-relative addresses.
        private const uint FIFO_INTR = 0x100, FIFO_INTR_EN = 0x140;
        private const uint DELAY = 0x40, DMA_TIMESLICE = 0x44, PIO_TIMESLICE = 0x48, TIMESLICE = 0x4C, NEXT_CHANNEL = 0x50;
        private const uint CACHES = 0x500, DMA_FETCH = 0x1224, DMA_CTL = 0x1230, DMA_LIMIT = 0x1234;
        private const uint ACQUIRE_TIMEOUT = 0x1260, ACQUIRE_TIMESTAMP = 0x1264, ACQUIRE_VALUE = 0x1268, SEMAPHORE = 0x126C;
        private const uint RAMHT = 0x210, RAMFC = 0x214, RAMRO = 0x218;
        private const uint MODE = 0x504, DMA = 0x508;
        private const uint PUSH0 = 0x1200, PUSH1 = 0x1204, PUT = 0x1210, STATUS = 0x1214;
        private const uint DMA_PUSH = 0x1220, DMA_STATE = 0x1228, DMA_INSTANCE = 0x122C;
        private const uint DMA_PUT = 0x1240, DMA_GET = 0x1244, REFERENCE = 0x1248, SUBROUTINE = 0x124C;
        private const uint PULL0 = 0x1250, PULL1 = 0x1254, GET = 0x1270, ENGINE = 0x1280;
        private const uint DCOUNT = 0x12A0, JMP_SHADOW = 0x12A4, RSVD_SHADOW = 0x12A8, DATA_SHADOW = 0x12AC;
        private readonly uint[] pfifo = new uint[0x2000 / 4];
        private readonly uint[] pramin = new uint[0x100000 / 4];
        private readonly object fifoLock = new();
        private uint dmaAddress, dmaWord0, dmaWord1, dmaWord2, dmaWord3;
        private int dmaWords;
        private bool dmaNotifyInterrupt;

        // PFIFO/PGRAPH completion writes are ordered with CPU-visible UMA.
        // Called under fifoLock by the graphics worker; one pending method
        // owns the slot until the hardware runner publishes it.
        private void QueueDMAWrite(uint address, uint value)
        {
            dmaAddress = address; dmaWord0 = value;
            Volatile.Write(ref dmaWords, 1);
        }
        private void QueueDMAWrite(uint address, uint a, uint b, uint c, uint d)
        {
            dmaAddress = address; dmaWord0 = a; dmaWord1 = b; dmaWord2 = c; dmaWord3 = d;
            Volatile.Write(ref dmaWords, 4);
        }
        internal void PublishDMAWrites()
        {
            if (Volatile.Read(ref dmaWords) == 0) return;
            lock (fifoLock)
            {
                while (dmaWords != 0)
                {
                    int words = dmaWords;
                    fixed (byte* memory = ram.MainRAM)
                    {
                        uint* dest = (uint*)(memory + dmaAddress);
                        dest[0] = dmaWord0;
                        if (words == 4) { dest[1] = dmaWord1; dest[2] = dmaWord2; dest[3] = dmaWord3; }
                    }
                    if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(dmaAddress, words * 4, true);
                    ram.NotifyDMAWrite(dmaAddress, words * 4);
                    Volatile.Write(ref dmaWords, 0);
                    if (dmaNotifyInterrupt)
                    {
                        dmaNotifyInterrupt = false;
                        graphPending |= 1;
                        Volatile.Write(ref fifoInterruptEvent, 1);
                    }
                    CompleteNotifier();
                }
                ScheduleFIFO();
            }
        }
        private int fifoWork, fifoInterruptEvent;
        // Console-owned monotonic decode progress; not guest timing.
        internal ulong FIFOProgress { get; private set; }
        private ulong fifoClockRemainder;
        private bool fifoAcquireWait, fifoAcquireRetry;
        private ulong fifoAcquireDelay;
        private uint fifoAcquireAddress;
        private string fifoError = string.Empty;
        internal string FIFOError => fifoError;
        internal string ReadFIFOMetrics()
        {
            lock (fifoLock)
                return $"FIFO GET={pfifo[DMA_GET / 4]:X8} PUT={pfifo[DMA_PUT / 4]:X8} " +
                    $"cache={pfifo[GET / 4]:X3}/{pfifo[PUT / 4]:X3} wait={graphContextWait}/{graphFlipWait}/{graphNotifyWait}/{fifoAcquireWait} " +
                    $"IRQ={pfifo[FIFO_INTR / 4]:X8}/{graphPending:X8} flip={graphContext[0x710 / 4]:X8}";
        }
        internal bool FIFOReady => Volatile.Read(ref fifoWork) != 0;
        private uint FIFOInterrupt => (Volatile.Read(ref pfifo[FIFO_INTR / 4]) & Volatile.Read(ref pfifo[FIFO_INTR_EN / 4])) != 0 ? 0x100u : 0;

        private void ResetFIFO()
        {
            lock (fifoLock)
            {
                Array.Clear(pfifo); Array.Clear(pramin); ResetPGRAPH();
                FIFOProgress = 0;
                fifoWork = fifoInterruptEvent = dmaWords = 0; dmaNotifyInterrupt = false; fifoError = string.Empty;
                fifoClockRemainder = fifoAcquireDelay = 0; fifoAcquireWait = fifoAcquireRetry = false; fifoAcquireAddress = 0;
                pfifo[0x54 / 4] = 2;
            }
        }
        private static bool FIFORegister(uint offset) => offset switch
        {
            // Cache controls, channel configuration, RAM tables, DMA and puller state.
            DELAY or DMA_TIMESLICE or PIO_TIMESLICE or TIMESLICE or NEXT_CHANNEL or 0x54 or 0x80 or FIFO_INTR or FIFO_INTR_EN or RAMHT or RAMFC or RAMRO or
            0x400 or 0x410 or 0x420 or 0x500 or MODE or DMA or 0x50C or 0x800 or
            0x1000 or 0x1004 or 0x1010 or 0x1014 or 0x1050 or 0x1054 or 0x1058 or 0x1070 or 0x1080 or 0x1100 or 0x1104 or
            PUSH0 or PUSH1 or PUT or STATUS or DMA_PUSH or 0x1224 or DMA_STATE or DMA_INSTANCE or DMA_CTL or DMA_LIMIT or 0x1238 or 0x123C or
            DMA_PUT or DMA_GET or REFERENCE or SUBROUTINE or PULL0 or PULL1 or 0x1258 or 0x1260 or 0x1264 or 0x1268 or 0x126C or GET or ENGINE or
            DCOUNT or JMP_SHADOW or RSVD_SHADOW or DATA_SHADOW => true,
            >= 0x1800 and < 0x2000 => true, // cache method/data slots
            _ => false
        };
        private static uint CacheAddress(uint offset) => offset >= 0x1C00 ? offset - 0x400 : offset;
        private static uint CacheStatus(uint put, uint get, uint capacity)
        {
            uint occupancy = (put - get) & (capacity * 2 - 1);
            return occupancy == 0 ? 0x10u : occupancy >= capacity ? 0x100u : 0u;
        }
        private int ReadFIFO(uint offset, out uint value)
        {
            value = 0;
            if (!FIFORegister(offset)) return -2;
            lock (fifoLock)
            {
                value = offset switch
                {
                    0x400 => CacheStatus(pfifo[0x410 / 4], pfifo[0x420 / 4], (pfifo[RAMRO / 4] & 0x10000) != 0 ? 8192u : 512u),
                    0x1014 => CacheStatus(pfifo[0x1010 / 4], pfifo[0x1070 / 4], 4),
                    STATUS => CacheStatus(pfifo[PUT / 4], pfifo[GET / 4], 512),
                    DMA_PUSH => (pfifo[DMA_PUSH / 4] & ~0x110u) | (pfifo[DMA_GET / 4] == pfifo[DMA_PUT / 4] ? 0x100u : 0u),
                    0x80 => (pfifo[0x1050 / 4] & 0x10) >> 4 | (pfifo[PULL0 / 4] & 0x10),
                    _ => pfifo[CacheAddress(offset) / 4]
                };
                return 0;
            }
        }
        private int WriteFIFO(uint offset, uint mask, uint value)
        {
            if (!FIFORegister(offset)) return -2;
            lock (fifoLock)
            {
                ref uint reg = ref pfifo[CacheAddress(offset) / 4];
                switch (offset)
                {
                    case FIFO_INTR: reg &= ~value; pic.SetInterrupt(PIC.IRQ.GPU, IRQ); break;
                    case FIFO_INTR_EN: reg = ((reg & ~mask) | value) & 0x01111111; pic.SetInterrupt(PIC.IRQ.GPU, IRQ); break;
                    case STATUS: case 0x400: case 0x1014: case 0x80: break;
                    case DELAY: case 0x54: reg = ((reg & ~mask) | value) & 0x3FF; break;
                    case DMA_TIMESLICE: case PIO_TIMESLICE:
                        reg = ((reg & ~mask) | value) & 0x0101FFFF;
                        if (offset == DMA_TIMESLICE) pfifo[TIMESLICE / 4] = reg & 0x1FFFF;
                        break;
                    case TIMESLICE: reg = ((reg & ~mask) | value) & 0x3FFFF; break;
                    case NEXT_CHANNEL: reg = ((reg & ~mask) | value) & 0x111F; break;
                    case CACHES: reg = ((reg & ~mask) | value) & 1; break;
                    case PUSH0: case 0x1000: reg = ((reg & ~mask) | value) & 1; break;
                    case PUSH1: reg = ((reg & ~mask) | value) & 0x11F; break;
                    case 0x1004: reg = ((reg & ~mask) | value) & 31; break;
                    case PUT: case GET: reg = ((reg & ~mask) | value) & 0x3FC; break;
                    case 0x1010: case 0x1070: reg = ((reg & ~mask) | value) & 4; break;
                    case DMA_PUSH: reg = ((reg & ~mask) | value) & 0x11001; break;
                    case DMA_FETCH: reg = ((reg & ~mask) | value) & 0x801FE0F8; break;
                    case DMA_INSTANCE:
                        reg = ((reg & ~mask) | value) & 0xFFFF;
                        pfifo[DMA_CTL / 4] &= 0x7FFFFFFF;
                        break;
                    case DMA_PUT: case DMA_GET: reg = ((reg & ~mask) | value) & ~3u; break;
                    case ACQUIRE_TIMEOUT: reg = ((reg & ~mask) | value) & 0x7FFFFFFF; break;
                    case RAMHT: reg = ((reg & ~mask) | value) & 0x030301F0; break;
                    case RAMFC: reg = ((reg & ~mask) | value) & 0x00FF01FC; break;
                    case RAMRO: reg = ((reg & ~mask) | value) & 0x000101FE; break;
                    default: reg = (reg & ~mask) | value; break;
                }
                ScheduleFIFO();
                return 0;
            }
        }
        private bool DMAActive => (pfifo[PUSH0 / 4] & 1) != 0 &&
            (pfifo[DMA_PUSH / 4] & 0x1001) == 1 && (pfifo[PUSH1 / 4] & 0x100) != 0 &&
            (pfifo[MODE / 4] & (1u << (int)(pfifo[PUSH1 / 4] & 31))) != 0 &&
            (pfifo[DMA_STATE / 4] & 0xE0000000) == 0 && pfifo[DMA_GET / 4] != pfifo[DMA_PUT / 4];
        private bool CachePending => pfifo[GET / 4] != pfifo[PUT / 4];
        private bool Cache0Pending => (pfifo[0x1050 / 4] & 1) != 0 && pfifo[0x1070 / 4] != pfifo[0x1010 / 4];
        private uint OtherDMAChannels => pfifo[DMA / 4] & pfifo[MODE / 4] & ~(1u << (int)(pfifo[PUSH1 / 4] & 31));
        // Data words of the current method that can be consumed at once:
        // the slice budget, PUT (when ahead; behind = the guest wrapped the
        // ring and the method's data runs contiguously up to the wrap jump,
        // which the per-word loop also reads), the DMA limit, RAM, and the
        // gap between outstanding GPU writes computed for this fetch.
        private uint BulkWords(uint count, int budget, uint next, uint limit, uint address, int safeWriteCount, uint safeBegin, uint safeEnd)
        {
            uint put = pfifo[DMA_PUT / 4];
            uint run = Math.Min(count - 1, (uint)Math.Max(budget, 0));
            run = put > next ? Math.Min(run, (put - next) / 4) : put == next ? 0 : run;
            if (run != 0 && (ulong)next + run * 4 - 1 > limit) run = 0;
            if (run != 0 && (ulong)address + next + run * 4 > PX86.XBOXEmulator.Memory.RAM.SIZE_RAM - 1) run = 0;
            if (run != 0 && (safeWriteCount != surfaceWriteCounts[SurfaceSlots] || safeEnd == 0 ||
                address + next < safeBegin || (ulong)address + next + run * 4 > safeEnd)) run = 0;
            return run;
        }
        // Book-keeping after a bulk run of the current method's data words.
        private void BulkAdvance(uint last, uint count, uint run, ref uint next, ref int n)
        {
            graphTrapData = last;
            pfifo[DATA_SHADOW / 4] = last;
            pfifo[DMA_STATE / 4] = (pfifo[DMA_STATE / 4] & ~0x1FFC0000u) | ((count - 1 - run) << 18);
            pfifo[DCOUNT / 4] += run;
            next += run * 4;
            FIFOProgress += run;
            n += (int)run;
        }
        // Another DMA channel enabled is the rare term: tested first (one AND of two registers).
        private bool SwitchDMA => OtherDMAChannels != 0 && (pfifo[CACHES / 4] & 1) != 0 && (pfifo[PUSH0 / 4] & 1) != 0 && !CachePending && !fifoAcquireWait &&
            (!DMAActive || ((pfifo[DMA_TIMESLICE / 4] & 0x1000000) != 0 && pfifo[TIMESLICE / 4] == 0x3FFFF));
        private void ScheduleFIFO()
        {
            bool active = dmaWords == 0 && (pmcEnable & 0x1100) == 0x1100 && graphFIFO != 0 &&
                !graphContextWait && !graphFlipWait && !graphNotifyWait &&
                // Completion barriers become runnable only when the console publishes retirement.
                // Range-specific DMA overlap (0x2000) must still be reevaluated per slot.
                !(SurfaceBlocked && SurfaceBarrierMethod != 0x2000 && SurfaceWorkPending) &&
                (fifoAcquireWait ? fifoAcquireRetry : Cache0Pending || ((pfifo[PULL0 / 4] & 1) != 0 && (CachePending || DMAActive || SwitchDMA)));
            Volatile.Write(ref fifoWork, active ? 1 : 0);
        }

        // Core-clock arbitration; exact NV2A prescaler is not documented. This
        // counts the programmed NVPLL clock, not the host worker's batch size.
        private void AdvanceFIFO(int cycles)
        {
            if ((pmcEnable & 0x100) == 0) return;
            if (!Volatile.Read(ref fifoAcquireWait) && ((pfifo[CACHES / 4] & 1) == 0 || (pfifo[DMA_TIMESLICE / 4] & 0x1000000) == 0)) return;
            // The fractional NVPLL phase belongs to the console clock, not the
            // FIFO channel. It does not reset when the puller switches channels.
            // Advance it once, without acquiring the worker's decode lock.
            uint pll = Volatile.Read(ref nvpll);
            uint m = pll & 255, n = (pll >> 8) & 255, p = (pll >> 16) & 7;
            if (m == 0 || n == 0) return;
            ulong denominator = 44UL * m << (int)p;
            ulong scaled = fifoClockRemainder + (ulong)cycles * n;
            ulong ticks = scaled / denominator;
            fifoClockRemainder = scaled % denominator;
            if (ticks == 0) return;

            // A saturated single-channel counter has no state transition to
            // publish. Do not serialize every 5106-cycle CPU slice behind the
            // Vulkan worker's FIFO decoding lock. Pending channel switches and
            // semaphore acquisitions still use the original locked update.
            uint channel = Volatile.Read(ref pfifo[PUSH1 / 4]) & 31;
            uint other = Volatile.Read(ref pfifo[DMA / 4]) & Volatile.Read(ref pfifo[MODE / 4]) & ~(1u << (int)channel);
            if (!Volatile.Read(ref fifoAcquireWait) && other == 0 &&
                Volatile.Read(ref pfifo[TIMESLICE / 4]) == 0x3FFFF) return;
            lock (fifoLock)
            {
                bool changed = false;
                if ((pfifo[CACHES / 4] & 1) != 0 && DMAActive && pfifo[TIMESLICE / 4] != 0x3FFFF)
                {
                    uint old = pfifo[TIMESLICE / 4];
                    pfifo[TIMESLICE / 4] = (uint)Math.Min(0x3FFFFUL, old + ticks);
                    changed = pfifo[TIMESLICE / 4] != old;
                }
                if (fifoAcquireWait)
                {
                    fifoAcquireDelay += ticks;
                    if (fifoAcquireDelay >= Math.Max(1u, pfifo[DELAY / 4]))
                    {
                        fifoAcquireRetry = true;
                        fifoAcquireDelay = 0;
                        changed = true;
                    }
                }
                if (changed) ScheduleFIFO();
            }
        }
        private uint RAMFCOffset(uint channel) => ((pfifo[RAMFC / 4] & 0x1FC) << 8) + channel * ((pfifo[RAMFC / 4] & 0x10000) != 0 ? 64u : 32u);
        // RAMFC field layout for the pre-NV40 64-byte context. The small
        // context omits the semaphore/subroutine extension.
        private void TransferRAMFC(uint channel, bool save)
        {
            uint at = RAMFCOffset(channel) / 4;
            RAMFCWord(at, DMA_PUT, save); RAMFCWord(at + 1, DMA_GET, save); RAMFCWord(at + 2, REFERENCE, save);
            if (save) pramin[at + 3] = (pfifo[DMA_INSTANCE / 4] & 0xFFFF) | (pfifo[DCOUNT / 4] << 16);
            else { pfifo[DMA_INSTANCE / 4] = pramin[at + 3] & 0xFFFF; pfifo[DCOUNT / 4] = pramin[at + 3] >> 16; }
            RAMFCWord(at + 4, DMA_STATE, save); RAMFCWord(at + 5, DMA_FETCH, save); RAMFCWord(at + 6, ENGINE, save); RAMFCWord(at + 7, PULL1, save);
            if ((pfifo[RAMFC / 4] & 0x10000) != 0)
            {
                RAMFCWord(at + 8, ACQUIRE_VALUE, save); RAMFCWord(at + 9, ACQUIRE_TIMESTAMP, save);
                RAMFCWord(at + 10, ACQUIRE_TIMEOUT, save); RAMFCWord(at + 11, SEMAPHORE, save); RAMFCWord(at + 12, SUBROUTINE, save);
            }
            else if (!save)
            {
                pfifo[ACQUIRE_VALUE / 4] = pfifo[ACQUIRE_TIMESTAMP / 4] = pfifo[ACQUIRE_TIMEOUT / 4] = pfifo[SEMAPHORE / 4] = pfifo[SUBROUTINE / 4] = 0;
            }
        }
        private void RAMFCWord(uint word, uint register, bool save)
        {
            if (save) pramin[word] = pfifo[register / 4]; else pfifo[register / 4] = pramin[word];
        }
        private void SwitchFIFOChannel()
        {
            uint old = pfifo[PUSH1 / 4] & 31, candidates = OtherDMAChannels;
            uint next = old;
            for (uint i = 1; i < 32; i++)
            {
                next = (old + i) & 31;
                if ((candidates & (1u << (int)next)) != 0) break;
            }
            if ((pfifo[PUSH1 / 4] & 0x100) != 0)
            {
                TransferRAMFC(old, true);
                if (pfifo[DMA_PUT / 4] != pfifo[DMA_GET / 4] && (pfifo[DMA_STATE / 4] & 0xE0000000) == 0) pfifo[DMA / 4] |= 1u << (int)old;
                else pfifo[DMA / 4] &= ~(1u << (int)old);
            }
            TransferRAMFC(next, false);
            pfifo[PUSH1 / 4] = next | 0x100;
            pfifo[NEXT_CHANNEL / 4] = next | 0x100;
            pfifo[DMA_PUSH / 4] = 1;
            pfifo[DMA_CTL / 4] &= 0x7FFFFFFF;
            pfifo[TIMESLICE / 4] = pfifo[DMA_TIMESLICE / 4] & 0x1FFFF;
            pfifo[DMA / 4] &= ~(1u << (int)next);
        }
        private static uint SwapFIFO(uint word) => (word << 24) | ((word & 0xFF00) << 8) | ((word >> 8) & 0xFF00) | (word >> 24);
        internal byte[] ReadDebugPRAMIN(uint offset, int length)
        {
            if (length < 1 || (ulong)offset + (uint)length > (uint)(pramin.Length * 4)) return [];
            lock (fifoLock)
                return System.Runtime.InteropServices.MemoryMarshal.AsBytes(pramin.AsSpan()).Slice((int)offset, length).ToArray();
        }
        private int ReadPRAMIN(uint offset, out uint value)
        {
            lock (fifoLock) { value = pramin[offset / 4]; return 0; }
        }
        private int WritePRAMIN(uint offset, uint mask, uint value)
        {
            lock (fifoLock) { ref uint reg = ref pramin[offset / 4]; reg = (reg & ~mask) | value; return 0; }
        }
        private int UserOffset(uint address, out uint reg, out uint instance)
        {
            instance = 0; reg = 0;
            uint channel = address >> 16;
            if (channel >= 32 || (pfifo[MODE / 4] & (1u << (int)channel)) == 0) return -2;
            uint field = address & 0xFFFF;
            reg = field switch { 0x40 => DMA_PUT, 0x44 => DMA_GET, 0x48 => REFERENCE, _ => 0u };
            if (reg == 0) return -2;
            if (channel == (pfifo[PUSH1 / 4] & 31)) return 0;
            // RAMFC's first three words are PUT, GET, REF. Retail NV2A uses 64-byte contexts.
            instance = RAMFCOffset(channel) + field - 0x40;
            return instance < 0x100000 ? 1 : -2;
        }
        private int ReadUSER(uint address, out uint value)
        {
            value = 0;
            lock (fifoLock)
            {
                uint channel = address >> 16;
                if (channel < 32 && (pfifo[MODE / 4] & (1u << (int)channel)) == 0)
                {
                    if ((address & 0x1FFF) != 0x10) return -2;
                    value = channel == (pfifo[PUSH1 / 4] & 31) && (pfifo[PUSH1 / 4] & 0x100) == 0 && (pfifo[PUSH0 / 4] & 1) != 0 ?
                        512u - Math.Min(512u, (pfifo[PUT / 4] - pfifo[GET / 4]) & 0x3FF) : 0;
                    return 0;
                }
                int rc = UserOffset(address, out uint reg, out uint instance);
                if (rc < 0) return rc;
                value = rc == 0 ? pfifo[reg / 4] : pramin[instance / 4];
                return 0;
            }
        }
        private int WriteUSER(uint address, uint mask, uint value)
        {
            lock (fifoLock)
            {
                uint channel = address >> 16;
                if (channel < 32 && (pfifo[MODE / 4] & (1u << (int)channel)) == 0)
                {
                    if (mask != uint.MaxValue || (address & 0x1FFF) < 0x100 && (address & 0x1FFF) is not (0 or 0x50 or 0x60 or 0x64 or 0x68 or 0x6C)) return -2;
                    if (channel == (pfifo[PUSH1 / 4] & 31) && (pfifo[PUSH1 / 4] & 0x100) == 0 && (pfifo[PUSH0 / 4] & 1) != 0 && CacheStatus(pfifo[PUT / 4], pfifo[GET / 4], 512) != 0x100)
                    {
                        uint at = (0x1800 + ((pfifo[PUT / 4] & 0x1FC) << 1)) / 4;
                        pfifo[at] = address & 0xFFFC; pfifo[at + 1] = value;
                        pfifo[PUT / 4] = (pfifo[PUT / 4] + 4) & 0x3FC;
                    }
                    else return -2; // RAMRO replay of nonresident PIO channels remains unsupported.
                    ScheduleFIFO(); return 0;
                }
                int rc = UserOffset(address, out uint reg, out uint instance);
                if (rc < 0) return rc;
                ref uint dst = ref (rc == 0 ? ref pfifo[reg / 4] : ref pramin[instance / 4]);
                dst = (dst & ~mask) | value;
                if (rc == 0) ScheduleFIFO();
                else if (reg is DMA_PUT or DMA_GET)
                {
                    uint baseOffset = instance - (reg - DMA_PUT);
                    uint bit = 1u << (int)(address >> 16);
                    if (pramin[baseOffset / 4] == pramin[baseOffset / 4 + 1]) pfifo[DMA / 4] &= ~bit;
                    else pfifo[DMA / 4] |= bit;
                    ScheduleFIFO();
                }
                return 0;
            }
        }
        private void DMAFault(uint error)
        {
            pfifo[DMA_STATE / 4] = (pfifo[DMA_STATE / 4] & 0x1FFFFFFF) | (error << 29);
            if (error == 6) pfifo[DMA_CTL / 4] &= 0x7FFFFFFF;
            pfifo[DMA_PUSH / 4] |= 0x1000;
            pfifo[FIFO_INTR / 4] |= 0x1000;
            Volatile.Write(ref fifoInterruptEvent, 1);
        }
        // RAMHT lookup uses the programmed table base, size and search depth.
        private bool LookupObject(uint handle, uint channel, out uint context)
        {
            uint config = pfifo[RAMHT / 4];
            int bits = 9 + (int)((config >> 16) & 3);
            uint slots = 1u << bits, hash = 0, key = handle;
            while (key != 0) { hash ^= key & ((1u << bits) - 1); key >>= bits; }
            hash ^= channel << (bits - 4);
            uint start = (config & 0x1F0) << 8;
            uint search = 16u << (int)((config >> 24) & 3);
            for (uint n = 0; n < search; n++)
            {
                uint address = start + ((hash + n) & (slots - 1)) * 8;
                if (address > 0xFFFF8) break;
                uint entry = pramin[address / 4 + 1];
                if (pramin[address / 4] == handle && (entry & 0x80000000) != 0 && ((entry >> 24) & 31) == channel)
                { context = entry; return true; }
            }
            context = 0; return false;
        }
        private int PullMethod(uint method, uint subchannel, uint data, uint channel, uint cache = 0x1200)
        {
            if (notifierCompletion)
            {
                WaitForSurfaceWork(0x2004);
                return 1;
            }
            if (method is 0x50 or 0x60 or 0x64 or 0x68 or 0x6C) return FIFOSemaphore(method, data, channel);
            if (notifierPending && (method is 0 or 0x104 or 0x180 ||
                ((graphContext[0x148 / 4] >> 13) & 7) != subchannel ||
                ((graphContext[0x148 / 4] >> 24) & 31) != channel))
                return -2;
            int rc = SelectGraphChannel(channel);
            if (rc != 0) return rc;
            graphTrapAddress = method | (subchannel << 16) | (channel << 20);
            graphTrapData = data;
            if (method == 0)
            {
                if (!LookupObject(data, channel, out uint context))
                {
                    pfifo[(cache + 0x50) / 4] = (pfifo[(cache + 0x50) / 4] | 0x10) & ~1u; pfifo[(cache + 0x58) / 4] = 0;
                    pfifo[FIFO_INTR / 4] |= 1; pfifo[DMA_PUSH / 4] |= 0x1000; Volatile.Write(ref fifoInterruptEvent, 1); return 1;
                }
                pfifo[(cache + 0x58) / 4] = (context & 0xFFFF) | 0x10000; pfifo[(cache + 0x50) / 4] &= ~0x10u;
                if ((context & 0x30000) != 0x10000) return -2;
                uint instance = (context & 0xFFFF) * 16;
                uint shift = subchannel * 4;
                pfifo[(cache + 0x80) / 4] = (pfifo[(cache + 0x80) / 4] & ~(15u << (int)shift)) | (1u << (int)shift);
                pfifo[(cache + 0x54) / 4] = (pfifo[(cache + 0x54) / 4] & ~15u) | 1;
                for (int i = 0; i < 4; i++) graphContext[0x160 / 4 + i * 8 + subchannel] = pramin[instance / 4 + i];
                graphContext[0x1E0 / 4 + subchannel] = instance;
            }
            // Every method uses the bound object's cached context: copied when
            // the subchannel changes or is rebound (the words cannot change
            // otherwise; register writes, context loads and resets invalidate it).
            if (method == 0 || contextSubchannel != (int)subchannel)
            {
                for (int i = 0; i < 5; i++) graphContext[0x14C / 4 + i] = graphContext[0x160 / 4 + i * 8 + subchannel];
                contextSubchannel = (int)subchannel;
            }
            graphContext[0x148 / 4] = (graphContext[0x148 / 4] & ~0xE000u) | (subchannel << 13);
            if (method == 0) return 0;
            uint objectInstance = graphContext[0x1E0 / 4 + subchannel];
            if (objectInstance > 0xFFFF0 || (objectInstance & 15) != 0) return -2;
            if (method == 0x180)
                return BindNotifier(objectInstance, data, channel);
            if (method == 0x104)
                return RequestNotifier(objectInstance, data);
            uint objectClass = graphContext[0x14C / 4] & 255;
            int result = method switch
            {
                0x100 when data == 0 => 0,
                // Wait-for-idle orders GPU work against later commands, which the
                // queue already does. Guest observations of GPU results sync
                // themselves (pending result pages, busy status, fences).
                0x110 => data != 0 ? -2 : 0,
                _ => objectClass switch
                {
                    0x97 => Kelvin(method, data, channel),
                    0x62 => Surface2DMethod(objectInstance, method, data, channel),
                    0x44 => PatternMethod(objectInstance, method, data),
                    0x9F => ImageBlitMethod(objectInstance, method, data, channel),
                    0x12 => BetaMethod(method, data, channel),
                    _ => -2
                }
            };
            if (result == 0 && notifierPending && notifierObject == objectInstance)
            {
                notifierPending = false;
                notifierCompletion = true;
                CompleteNotifier();
            }
            return result;
        }
        private int FIFOSemaphore(uint method, uint data, uint channel)
        {
            switch (method)
            {
                case 0x50:
                    if (WaitForSurfaceWork((int)method)) return 1;
                    pfifo[REFERENCE / 4] = data; return 0;
                case 0x60:
                    if (!LookupObject(data, channel, out uint context)) return -2;
                    uint instance = (context & 0xFFFF) << 4;
                    if (SurfaceAddress(instance, 0, 4096, true, out uint address) < 0 || (address & 0xFFF) != 0) return -2;
                    pfifo[SEMAPHORE / 4] = address | 1;
                    return 0;
                case 0x64:
                    if ((data & ~0xFFCu) != 0) return -2;
                    pfifo[SEMAPHORE / 4] = (pfifo[SEMAPHORE / 4] & ~0xFFCu) | data;
                    return 0;
                case 0x68: case 0x6C:
                    if (WaitForSurfaceWork((int)method)) return 1;
                    uint semaphore = pfifo[SEMAPHORE / 4];
                    uint physical = semaphore & ~3u;
                    if ((semaphore & 1) == 0 || physical > PX86.XBOXEmulator.Memory.RAM.SIZE_RAM - 4) return -2;
                    bool bigEndian = (pfifo[DMA_FETCH / 4] & 0x80000000) != 0;
                    if (method == 0x68 && PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(physical, 4, false);
                    fixed (byte* memory = ram.MainRAM)
                    {
                        ref uint word = ref *(uint*)(memory + physical);
                        if (method == 0x6C) QueueDMAWrite(physical, bigEndian ? SwapFIFO(data) : data);
                        else
                        {
                            uint actual = Volatile.Read(ref word);
                            if (bigEndian) actual = SwapFIFO(actual);
                            if (actual != data)
                            {
                                pfifo[ACQUIRE_VALUE / 4] = data;
                                pfifo[ACQUIRE_TIMESTAMP / 4] = (uint)timerTicks;
                                fifoAcquireAddress = physical;
                                fifoAcquireWait = true; fifoAcquireRetry = false; fifoAcquireDelay = 0;
                            }
                        }
                    }
                    return 0;
                default: return -2;
            }
        }
        private int DrainCache()
        {
            for (int i = 0; i < 128; i++)
            {
                bool cache0 = Cache0Pending;
                if (!cache0 && (!CachePending || (pfifo[PULL0 / 4] & 1) == 0)) break;
                uint getReg = cache0 ? 0x1070u : GET;
                uint get = pfifo[getReg / 4];
                uint at = cache0 ? 0x1100u / 4 : (0x1800 + ((get & 0x1FC) << 1)) / 4;
                uint command = pfifo[at], data = pfifo[at + 1];
                uint channel = pfifo[(cache0 ? 0x1004u : PUSH1) / 4] & 31;
                int status = PullMethod(command & 0x1FFC, (command >> 13) & 7, data, channel, cache0 ? 0x1000u : 0x1200u);
                if (status < 0)
                {
                    fifoError = $"Xbox NV2A cache method failed: channel={channel:X2} method={command & 0x1FFC:X4} data={data:X8}.";
                    if ((command & 0x1FFC) == 0x17FC && kelvinDrawError.Length != 0) fifoError += " " + kelvinDrawError;
                    return status;
                }
                if (status != 0) break;
                pfifo[getReg / 4] = (get + 4) & (cache0 ? 4u : 0x3FCu);
                FIFOProgress++;
                if (dmaWords != 0 || graphContextWait || graphFlipWait || graphNotifyWait || fifoAcquireWait || SurfaceBlocked) break;
            }
            return 0;
        }
        // Called exclusively by the console scheduler (also by isolated tests).
        // Bound host lock hold time; this is not a guest clock or completion shortcut.
        // Fully optimized at first JIT: tiering left this loop running its
        // on-stack-replacement build (every local in the Tier-0 frame), ~37%
        // of the console thread on the dashboard.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal int ProcessFIFO(int wordBudget = 64)
        {
            lock (fifoLock)
            {
                if (!FIFOReady) return 0;
                SurfaceBlocked = false;
                SurfaceBarrierMethod = 0;
                if (graphFIFO == 0) { Volatile.Write(ref fifoWork, 0); return 0; }
                if (fifoAcquireWait)
                {
                    // A guest-clock event schedules the retry; the console owns the read.
                    fifoAcquireRetry = false;
                    if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(fifoAcquireAddress, 4, false);
                    fixed (byte* memory = ram.MainRAM)
                    {
                        uint actual = Volatile.Read(ref *(uint*)(memory + fifoAcquireAddress));
                        if ((pfifo[DMA_FETCH / 4] & 0x80000000) != 0) actual = SwapFIFO(actual);
                        if (actual == pfifo[ACQUIRE_VALUE / 4]) fifoAcquireWait = false;
                        else if (pfifo[ACQUIRE_TIMEOUT / 4] != 0 && unchecked((uint)timerTicks - pfifo[ACQUIRE_TIMESTAMP / 4]) >= pfifo[ACQUIRE_TIMEOUT / 4])
                        {
                            fifoAcquireWait = false;
                            pfifo[PULL0 / 4] &= ~1u;
                            pfifo[FIFO_INTR / 4] |= 0x1000000;
                            Volatile.Write(ref fifoInterruptEvent, 1);
                            ScheduleFIFO(); return 0;
                        }
                    }
                    if (fifoAcquireWait) { ScheduleFIFO(); return 0; }
                }
                int cacheStatus = DrainCache();
                if (cacheStatus < 0) { Volatile.Write(ref fifoWork, 0); return cacheStatus; }
                if (dmaWords != 0 || (CachePending && (pfifo[PULL0 / 4] & 1) != 0) || Cache0Pending || graphContextWait || graphFlipWait || graphNotifyWait || fifoAcquireWait || SurfaceBlocked) { ScheduleFIFO(); return 0; }
                if (notifierCompletion) { WaitForSurfaceWork(0x2004); ScheduleFIFO(); return 0; }
                if (SwitchDMA)
                {
                    if (WaitForSurfaceWork(0x2008)) { ScheduleFIFO(); return 0; }
                    SwitchFIFOChannel();
                }
                if (!DMAActive || (pfifo[PULL0 / 4] & 1) == 0) { ScheduleFIFO(); return 0; }
                uint instance = (pfifo[DMA_INSTANCE / 4] & 0xFFFF) * 16;
                uint flags = pramin[instance / 4], limit = pramin[instance / 4 + 1], frame = pramin[instance / 4 + 2];
                uint target = flags & 0x30000;
                uint type = flags & 0xFFF;
                uint address = (frame & 0xFFFFF000) | (flags >> 20);
                pfifo[DMA_LIMIT / 4] = limit;
                pfifo[DMA_CTL / 4] = ((flags >> 20) & 0xFFC) | (flags & 0x33000) | 0x80000000;
                pfifo[0x1238 / 4] = 0; pfifo[0x123C / 4] = frame;
                // UMA linear DMA objects. Tiled and paged address translation must not be silently aliased.
                if (type is not (2 or 0x3D) || target is 0x10000 or 0x30000 || (flags & 0x3000) == 0x1000 || address >= PX86.XBOXEmulator.Memory.RAM.SIZE_RAM)
                { DMAFault(6); ScheduleFIFO(); return 0; }
                fixed (byte* memory = ram.MainRAM)
                {
                    // All slot ranges are stable under fifoLock. Reuse the
                    // address gap between outstanding GPU writes while parsing
                    // sequential words. A newly enqueued target invalidates it.
                    uint safeBegin = 0, safeEnd = 0;
                    int safeWriteCount = -1;
                    // Other enabled DMA channels change only by guest register
                    // writes and channel switches, never inside this loop.
                    bool otherChannels = OtherDMAChannels != 0;
                    for (int n = 0; n < wordBudget; n++)
                    {
                        uint get = pfifo[DMA_GET / 4];
                        if (get == pfifo[DMA_PUT / 4]) break;
                        if ((get & 3) != 0 || (ulong)get + 3 > limit || (ulong)address + get + 3 >= PX86.XBOXEmulator.Memory.RAM.SIZE_RAM)
                        { DMAFault(6); break; }
                        // GPU-generated command data must be visible before fetching it.
                        // This is a conservative overlap check, not a guessed FIFO delay.
                        uint fetch = address + get;
                        if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(fetch, 4, false);
                        int writeCount = surfaceWriteCounts[SurfaceSlots];
                        if (safeWriteCount != writeCount || fetch < safeBegin || fetch + 4u > safeEnd)
                        {
                            safeWriteCount = writeCount;
                            safeBegin = 0; safeEnd = PX86.XBOXEmulator.Memory.RAM.SIZE_RAM;
                            for (int slot = 0; slot <= SurfaceSlots; slot++)
                            {
                                if (surfaceWriteCounts[slot] == 0) continue;
                                if (fetch + 4u <= surfaceWriteMin[slot])
                                    safeEnd = Math.Min(safeEnd, surfaceWriteMin[slot]);
                                else if (fetch >= surfaceWriteMax[slot])
                                    safeBegin = Math.Max(safeBegin, surfaceWriteMax[slot]);
                                else
                                {
                                    // Inside the slot's overall bound: narrow the gap to
                                    // its individual targets. Only a fetch inside one
                                    // target's span tests the actual rectangles per word.
                                    int first = slot * SurfaceWriteCapacity, end = first + surfaceWriteCounts[slot];
                                    for (int i = first; i < end; i++)
                                    {
                                        uint start = surfaceWrites[i].Start, stop = surfaceWrites[i].End;
                                        if (fetch + 4u <= start) safeEnd = Math.Min(safeEnd, start);
                                        else if (fetch >= stop) safeBegin = Math.Max(safeBegin, stop);
                                        else { safeBegin = safeEnd = 0; break; }
                                    }
                                    if (safeEnd == 0) break;
                                }
                            }
                            if (safeEnd == 0 && PendingSurfaceWrite(fetch))
                            { SurfaceBlocked = true; SurfaceBarrierMethod = 0x2000; break; }
                        }
                        uint bound = graphContext[0x148 / 4] >> 13 & 7, current = pfifo[PUSH1 / 4] & 31;
                        if (contextSubchannel == (int)bound && (graphContext[0x14C / 4] & 255) == 0x97 && safeEnd != 0 && !otherChannels &&
                            (graphContext[0x144 / 4] & 0x10000) != 0 && ((graphContext[0x148 / 4] >> 24) & 31) == current &&
                            (graphContext[0x1E0 / 4 + bound] & 0xFFF0000F) == 0 &&
                            !notifierPending && !notifierCompletion && !PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive)
                        {
                            ulong stop = Math.Min(Math.Min((ulong)limit + 1, PX86.XBOXEmulator.Memory.RAM.SIZE_RAM - address), safeEnd - address);
                            uint put = pfifo[DMA_PUT / 4];
                            if (put > get) stop = Math.Min(stop, put);
                            uint taken = RunStateWords((uint*)(memory + fetch), Math.Min((uint)(stop - get) / 4, (uint)(wordBudget - n)), bound, current,
                                (pfifo[DMA_FETCH / 4] & 0x80000000) != 0);
                            if (taken != 0) { n += (int)taken - 1; continue; }
                        }
                        uint word = *(uint*)(memory + address + get), next = get + 4;
                        if ((pfifo[DMA_FETCH / 4] & 0x80000000) != 0) word = SwapFIFO(word);
                        uint state = pfifo[DMA_STATE / 4];
                        uint count = (state >> 18) & 0x7FF;
                        if (count != 0)
                        {
                            uint method = state & 0x1FFC, subchannel = (state >> 13) & 7;
                            pfifo[DATA_SHADOW / 4] = word;
                            int result = PullMethod(method, subchannel, word, pfifo[PUSH1 / 4] & 31);
                            if (result < 0)
                            {
                                fifoError = $"Xbox NV2A PGRAPH method failed: channel={pfifo[PUSH1 / 4] & 31:X2} subchannel={subchannel} class={graphContext[0x14C / 4] & 255:X2} method={method:X4} data={word:X8} GET={get:X8}.";
                                if (method == 0x17FC && kelvinDrawError.Length != 0) fifoError += " " + kelvinDrawError;
                                Volatile.Write(ref fifoWork, 0); return result;
                            }
                            if (result != 0) break;
                            if ((state & 1) == 0) state = (state & ~0x1FFCu) | ((method + 4) & 0x1FFC);
                            pfifo[DMA_STATE / 4] = (state & ~0x1FFC0000u) | ((count - 1) << 18);
                            pfifo[DCOUNT / 4]++;
                            // Non-incrementing ARRAY_ELEMENT16 run: the first word took the
                            // full method path (channel, object, notifier, draw checks); each
                            // further word only appends two indices. Same fetch, limit and
                            // pending-GPU-write checks as the per-word loop; anything else
                            // (end of PUT, a guarded range, a full index buffer) stays per word.
                            if (method == 0x1800 && (state & 1) != 0 && count > 1 && !notifierPending && !notifierCompletion &&
                                (graphContext[0x14C / 4] & 255) == 0x97 && kelvinPrimitive != 0 && kelvinDrawMode == 0)
                            {
                                uint run = BulkWords(count, wordBudget - n - 1, next, limit, address, safeWriteCount, safeBegin, safeEnd);
                                run = Math.Min(run, (uint)(kelvinPendingVertices.Length - kelvinPendingWords) / 2);
                                if (run != 0)
                                {
                                    uint* source = (uint*)(memory + address + next);
                                    bool swap = (pfifo[DMA_FETCH / 4] & 0x80000000) != 0;
                                    uint last = 0;
                                    fixed (uint* indices = kelvinPendingVertices)
                                    {
                                        uint* output = indices + kelvinPendingWords;
                                        for (uint i = 0; i < run; i++)
                                        {
                                            last = swap ? SwapFIFO(source[i]) : source[i];
                                            output[0] = last & 0xFFFF; output[1] = last >> 16; output += 2;
                                        }
                                    }
                                    kelvinPendingWords += (int)run * 2;
                                    graphTrapData = last;
                                    pfifo[DATA_SHADOW / 4] = last;
                                    pfifo[DMA_STATE / 4] = (pfifo[DMA_STATE / 4] & ~0x1FFC0000u) | ((count - 1 - run) << 18);
                                    pfifo[DCOUNT / 4] += run;
                                    next += run * 4;
                                    FIFOProgress += run;
                                    n += (int)run;
                                }
                            }
                            // Incrementing vertex-program / constant upload (LOAD_PROGRAM,
                            // LOAD_CONSTANTS): the first word took the full method path; each
                            // further word only stores one register and advances the load
                            // pointer, as Kelvin does. Same bounds as the per-word loop; a
                            // load pointer past its range stops the run there.
                            else if ((state & 1) == 0 && count > 1 && method is >= 0xB00 and < 0xBFC && !notifierPending && !notifierCompletion &&
                                (graphContext[0x14C / 4] & 255) == 0x97)
                            {
                                bool constants = method >= 0xB80;
                                uint run = BulkWords(count, wordBudget - n - 1, next, limit, address, safeWriteCount, safeBegin, safeEnd);
                                run = Math.Min(run, ((constants ? 0xC00u : 0xB80u) - (method + 4)) / 4);
                                if (run != 0)
                                {
                                    uint* source = (uint*)(memory + address + next);
                                    bool swap = (pfifo[DMA_FETCH / 4] & 0x80000000) != 0;
                                    uint load = constants ? (graphContext[0xFC4 / 4] >> 8) & 0xFF : graphContext[0xFC4 / 4] & 0xFF;
                                    uint limitLoad = constants ? 192u : 136u, m = method + 4, done = 0, last = 0;
                                    uint[] registers = constants ? graphConstants : graphProgram;
                                    if (constants) constantsChanged = true; else programChanged = true;
                                    for (; done < run && load < limitLoad; done++, m += 4)
                                    {
                                        last = swap ? SwapFIFO(source[done]) : source[done];
                                        registers[load * 4 + ((m >> 2) & 3)] = last;
                                        if ((m & 0xC) == 0xC) load++;
                                    }
                                    if (done != 0)
                                    {
                                        graphContext[0xFC4 / 4] = constants ? (graphContext[0xFC4 / 4] & ~0xFF00u) | (load << 8)
                                                                            : (graphContext[0xFC4 / 4] & ~0xFFu) | load;
                                        graphTrapAddress = (m - 4) | (subchannel << 16) | ((pfifo[PUSH1 / 4] & 31) << 20);
                                        graphTrapData = last;
                                        pfifo[DATA_SHADOW / 4] = last;
                                        uint after = pfifo[DMA_STATE / 4];
                                        pfifo[DMA_STATE / 4] = (after & ~0x1FFC1FFCu) | (m & 0x1FFC) | ((count - 1 - done) << 18);
                                        pfifo[DCOUNT / 4] += done;
                                        next += done * 4;
                                        FIFOProgress += done;
                                        n += (int)done;
                                    }
                                }
                            }
                            // Non-incrementing INLINE_ARRAY run: the first word took the full
                            // method path; each further word only appends one inline vertex
                            // word, as Kelvin does. Same bounds as the per-word loop.
                            else if (method == 0x1818 && (state & 1) != 0 && count > 1 && !notifierPending && !notifierCompletion &&
                                (graphContext[0x14C / 4] & 255) == 0x97 && kelvinPrimitive != 0 && kelvinDrawMode == 1)
                            {
                                uint run = BulkWords(count, wordBudget - n - 1, next, limit, address, safeWriteCount, safeBegin, safeEnd);
                                run = Math.Min(run, (uint)(kelvinPendingVertices.Length - kelvinPendingWords));
                                if (run != 0)
                                {
                                    uint* source = (uint*)(memory + address + next);
                                    bool swap = (pfifo[DMA_FETCH / 4] & 0x80000000) != 0;
                                    uint last = 0;
                                    fixed (uint* pending = kelvinPendingVertices)
                                    {
                                        uint* output = pending + kelvinPendingWords;
                                        for (uint i = 0; i < run; i++) output[i] = last = swap ? SwapFIFO(source[i]) : source[i];
                                    }
                                    kelvinPendingWords += (int)run;
                                    BulkAdvance(last, count, run, ref next, ref n);
                                }
                            }
                            // Non-incrementing NO_OPERATION run with zero data: each further
                            // zero word only updates the trap shadows. A nonzero word (a
                            // software trap) ends the run and takes the full method path.
                            else if (method == 0x100 && word == 0 && (state & 1) != 0 && count > 1 && !notifierPending && !notifierCompletion)
                            {
                                uint run = BulkWords(count, wordBudget - n - 1, next, limit, address, safeWriteCount, safeBegin, safeEnd);
                                uint* source = (uint*)(memory + address + next);
                                uint zeros = 0;
                                while (zeros < run && source[zeros] == 0) zeros++;
                                if (zeros != 0) BulkAdvance(0, count, zeros, ref next, ref n);
                            }
                        }
                        else
                        {
                            pfifo[RSVD_SHADOW / 4] = word;
                            if ((word & 0xE0000003) == 0x20000000) { pfifo[JMP_SHADOW / 4] = next; next = word & 0x1FFFFFFC; }
                            else if ((word & 3) == 1) { pfifo[JMP_SHADOW / 4] = next; next = word & ~3u; }
                            else if ((word & 3) == 2)
                            {
                                if ((pfifo[SUBROUTINE / 4] & 1) != 0) { DMAFault(1); break; }
                                pfifo[SUBROUTINE / 4] = next | 1; next = word & ~3u;
                            }
                            else if (word == 0x20000)
                            {
                                if ((pfifo[SUBROUTINE / 4] & 1) == 0) { DMAFault(3); break; }
                                next = pfifo[SUBROUTINE / 4] & ~3u; pfifo[SUBROUTINE / 4] = next;
                            }
                            else if ((word & 0xE0030003) is 0 or 0x40000000)
                            { pfifo[DMA_STATE / 4] = (word & 0x1FFCFFFC) | (word >> 30); pfifo[DCOUNT / 4] = 0; }
                            else { DMAFault(4); break; }
                        }
                        pfifo[DMA_GET / 4] = next;
                        FIFOProgress++;
                        if (dmaWords != 0 || graphNotifyWait || graphContextWait || graphFlipWait || fifoAcquireWait || (otherChannels && SwitchDMA) || SurfaceBlocked) break;
                    }
                }
                ScheduleFIFO(); return 0;
            }
        }
    }
}
