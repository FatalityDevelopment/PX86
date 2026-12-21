using Processor = PX86.XBOXEmulator.DSP.DSP;
namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class APU
    {
        private struct DMAState
        {
            public uint Next, Start, Control, Configuration, CompletionPending;
        }
        private readonly DMAState[] dspDMA = GC.AllocateArray<DMAState>(2, pinned: true);
        internal nint DSPDMARegisters(Processor dsp)
        {
            fixed (DMAState* state = dspDMA) return (nint)(state + (dsp.Global ? 0 : 1));
        }

        // Called by the DSP slice runner only after a native DSP chain has
        // retired a DMA-start instruction and returned to the hardware boundary.
        internal int ServiceDSPDMA(Processor dsp)
        {
            ref DMAState state = ref dspDMA[dsp.Global ? 0 : 1];
            int result = TransferDSP(dsp, ref state);
            if (result < 0)
            {
                // Failure path only: capture the descriptor that could not retire.
                uint node = state.Next & 0x3FFF;
                int space = DMAAddress(node, out uint address);
                var detail = new System.Text.StringBuilder($"Xbox {dsp.Name} DMA next={state.Next:X6} start={state.Start:X6} control={state.Control:X6} config={state.Configuration:X6}; descriptor:");
                for (uint i = 0; i < 7; i++)
                    if (space >= 0 && dsp.Read(space, address + i, out uint word) == 0) detail.Append($" {word:X6}");
                    else detail.Append(" ??????");
                LastError = detail.ToString();
            }
            dsp.CompleteNativeDMA();
            return result;
        }
        // One descriptor conversion buffer per processor, not a RAM snapshot.
        private readonly byte[] gpDMABuffer = GC.AllocateArray<byte>(0x10000, pinned: true);
        private readonly byte[] epDMABuffer = GC.AllocateArray<byte>(0x10000, pinned: true);
        internal void ResetDMA(Processor dsp)
        {
            dspDMA[dsp.Global?0:1]=default;
            dsp.runState.FrameStatus &= ~0x80u;
        }
        internal int DSPRead(Processor dsp,uint address,out uint value)
        {
            // MCPX reference readback; physical B3 semantics are not established.
            if(address==0xFFFFB3){value=0;return 0;}
            ref DMAState s=ref dspDMA[dsp.Global?0:1];
            value=address switch {0xFFFFD4=>s.Next,0xFFFFD5=>s.Start,0xFFFFD6=>s.Control,0xFFFFD7=>s.Configuration,_=>0};
            // Synchronous descriptor execution has already completed. Retain the
            // START acknowledgement until software observes RUNNING once, then
            // publish the completed channel state. This acknowledgement model is
            // not a measured DMA latency. EOL remains independent of RUNNING.
            if (address == 0xFFFFD6 && s.CompletionPending != 0 && (value & 16) != 0)
            {
                s.CompletionPending = 0;
                s.Control = (value & ~16u) | 32;
            }
            return address is >=0xFFFFD4 and <=0xFFFFD7?0:-2;
        }
        internal int DSPWrite(Processor dsp,uint address,uint value)
        {
            ref DMAState s=ref dspDMA[dsp.Global?0:1];
            switch(address)
            {
                // Reserved locations in the related DSP56362 I/O map (table D-1).
                // MCPX reference has no write side effects for these locations.
                // This does not establish readback or physical MCPX semantics.
                case >=0xFFFF80 and <=0xFFFF81:
                case >=0xFFFF95 and <=0xFFFF9F:
                case 0xFFFFA7:
                case >=0xFFFFAC and <=0xFFFFB2:
                case >=0xFFFFC0 and <=0xFFFFC1:
                case >=0xFFFFCA and <=0xFFFFCF:
                    return 0;
                case 0xFFFFD4:s.Next=value&0x7FFF;return 0;
                case 0xFFFFD5:s.Start=value&0x7FFF;return 0;
                case 0xFFFFD7:
                    s.Configuration=value;
                    if((value&8)!=0)dsp.runState.FrameStatus &= ~0x80u;
                    return 0;
                case 0xFFFFD6:
                    switch(value&7)
                    {
                        case 0:return 0;
                        case 1:s.CompletionPending=0;s.Control=(s.Control&~32u)|16;break;
                        case 2:s.CompletionPending=0;s.Control=(s.Control&~16u)|32;return 0;
                        case 3:s.Control|=8;return 0;
                        case 4:s.Control&=~8u;break;
                        case 5:s.CompletionPending=0;s.Control=(s.Control&~24u)|32;return 0;
                        default:return -2;
                    }
                    if((s.Control&24)==16)return TransferDSP(dsp,ref s);
                    return 0;
                default:return -2;
            }
        }
        private static int DMAAddress(uint address,out uint offset)
        {
            if(address<0x1800){offset=address;return 0;}
            if(address<0x2800){offset=address-0x1800;return 1;}
            if(address<0x3800){offset=address-0x2800;return 2;}
            offset=0;return -2;
        }
        // DSP scratch and FIFO buffers are addressed through independent physical SG tables.
        private int DSPTransferBytes(uint table,uint max,uint address,byte* bytes,int length,bool write)
        {
            int pos=0;
            while(pos<length)
            {
                uint page=address>>12;
                if(page>max || ReadRAM((ulong)table+8ul*page,4,out uint physical)<0)return -2;
                uint offset=address&4095;
                ulong target=(ulong)(physical&0xFFFFF000)+offset;
                int count=Math.Min(length-pos,4096-(int)offset);
                if(target+(uint)count>Memory.RAM.SIZE_RAM)return -2;
                int status=write ? cpu.memory.Load((uint)target,bytes+pos,count) :
                    cpu.memory.ReadDMA((uint)target,bytes+pos,count);
                if(status<0)return status;
                if(write)Output?.MonitorWrite((uint)target,bytes+pos,count);
                pos+=count;address+=(uint)count;
            }
            return 0;
        }
        // Debugger-only inspection of both DSP FIFO0 physical scatter/gather rings.
        internal string ReadAudioState()
        {
            var text = new System.Text.StringBuilder();
            text.AppendLine($"APU SECTL={registers[0x2000 / 4]:X8} FECTL={registers[0x1100 / 4]:X8} ISTS={Pending:X8} IEN={registers[0x1004 / 4]:X8} XGSCNT={sampleCount} queued={queued} EP pending={epFramePending}");
            text.AppendLine($"APU voice lists={registers[0x2054 / 4]:X4}/{registers[0x2060 / 4]:X4}/{registers[0x206C / 4]:X4}");
            foreach (Processor dsp in new[] { gp, ep })
            {
                DMAState state = dspDMA[dsp.Global ? 0 : 1];
                text.AppendLine($"{dsp.Name} PC={dsp.GlobalIndex:X6} retired={dsp.RetiredInstructions} reset={dsp.runState.ResetHeld} waiting={dsp.Waiting} active={dsp.runState.FrameActive} status={dsp.runState.FrameStatus:X8} DMA={state.Next:X6}/{state.Start:X6}/{state.Control:X6}/{state.Configuration:X6}");
            }
            int mixNonzero = 0, mixPeak = 0;
            for (uint i = 0; i < 1024; i++)
            {
                gp.Read(0, 0x1400 + i, out uint word);
                int sample = (int)(word << 8) >> 8;
                if (sample != 0) mixNonzero++;
                mixPeak = Math.Max(mixPeak, Math.Abs(sample));
            }
            text.AppendLine($"GP MIXBUF nonzero={mixNonzero}/1024 peak={mixPeak}");
            for (int unit = 0; unit < 2; unit++)
            {
                uint table = registers[(0x2044 + unit * 8) / 4], max = registers[(0x20D8 + unit * 8) / 4];
                int fifo = (0x3024 + unit * 0x1000) / 4;
                uint start = registers[fifo] & 0xFFFFFF, end = registers[fifo + 1] & 0xFFFFFF;
                uint cursor = registers[fifo + 2] & 0xFFFFFF;
                text.Append($"\n{(unit == 0 ? "GP" : "EP")} FIFO0 table={table:X8} max={max:X8} base={start:X8} end={end:X8} cursor={cursor:X8}");
                if (start >= end) continue;
                byte* mem = (byte*)ram.MainAddress;
                for (uint page = start >> 12; page <= (end - 1) >> 12 && page <= max && page < (start >> 12) + 16; page++)
                {
                    if (ReadRAM((ulong)table + 8ul * page, 4, out uint entry) < 0) break;
                    uint address = entry & 0xFFFFF000;
                    if (address > Memory.RAM.SIZE_RAM - 4096) break;
                    int lo = (int)(Math.Max(start, page << 12) & 4095);
                    int hi = (int)(Math.Min(end, (page + 1) << 12) - (page << 12));
                    int peak = 0, nonzero = 0;
                    for (int i = (lo + 1) & ~1; i + 1 < hi; i += 2)
                    {
                        int v = *(short*)(mem + address + i);
                        if (v != 0) nonzero++;
                        peak = Math.Max(peak, Math.Abs(v));
                    }
                    text.Append($"\n  SGE[{page}]={entry:X8} RAM={address:X8} nonzero={nonzero} peak={peak}");
                }
            }
            return text.ToString();
        }
        private int BootstrapDSP(Processor dsp)
        {
            // MCPX boot ROM transfers 2048 24-bit program words from scratch
            // offset zero, each stored in a little-endian 32-bit DMA slot.
            uint table = registers[(dsp.Global ? 0x2040 : 0x2048) / 4];
            uint max = registers[(dsp.Global ? 0x20D4 : 0x20DC) / 4];
            byte* program = stackalloc byte[0x2000];
            int result = DSPTransferBytes(table, max, 0, program, 0x2000, false);
            if (result < 0)
            {
                LastError = $"Xbox {dsp.Name} DSP bootstrap DMA failed: table={table:X8} maxSGE={max:X8}.";
                return result;
            }
            // Commit only after both scatter/gather pages have been read.
            for (uint i = 0; i < 0x800; i++)
            {
                int pos = (int)i * 4;
                uint word = (uint)program[pos] | (uint)program[pos + 1] << 8 | (uint)program[pos + 2] << 16;
                result = dsp.Write(2, i, word);
                if (result < 0) return result;
            }
            return 0;
        }

        private int TransferDSPBuffer(uint table, uint max, uint buffer, int fifoReg,
            uint baseAddress, uint length, uint end, ref uint cursor, byte* data, int size, bool output)
        {
            int position = 0;
            while (position < size)
            {
                ulong address = fifoReg >= 0 ? cursor : (ulong)baseAddress + cursor;
                uint available = fifoReg >= 0 ? end - cursor : buffer == 14 ? length - cursor : (uint)(size - position);
                int chunk = (int)Math.Min((uint)(size - position), available);
                if (chunk <= 0 || address + (uint)chunk > 0x100000000UL ||
                    (ulong)cursor + (uint)chunk > uint.MaxValue) return -2;
                if (DSPTransferBytes(table, max, (uint)address, data + position, chunk, output) < 0) return -2;
                position += chunk;
                cursor += (uint)chunk;
                if (fifoReg >= 0 && cursor == end) cursor = baseAddress;
                else if (buffer == 14 && cursor == length) cursor = 0;
            }
            return 0;
        }

        private int TransferDSP(Processor dsp,ref DMAState s)
        {
            // A complete DMA command list transfers data before reporting EOL.
            // Circular descriptor chains cannot complete synchronously; reject rather than hang the host.
            Span<uint> descriptor=stackalloc uint[7];
            Span<byte> visited=stackalloc byte[0x4000/8];visited.Clear();
            while((s.Next&0x4000)==0)
            {
                uint node=s.Next&0x3FFF;int bit=(int)(node&7),index=(int)(node>>3);
                if((visited[index]&(1<<bit))!=0)return -2;
                visited[index]|=(byte)(1<<bit);
                int descriptorSpace=DMAAddress(node,out uint descriptorAddress);
                if(descriptorSpace<0)return -2;
                for(uint i=0;i<7;i++)if(dsp.Read(descriptorSpace,descriptorAddress+i,out descriptor[(int)i])<0)return -2;
                uint control=descriptor[1],count=descriptor[2],buffer=(control>>5)&15,format=(control>>10)&7;
                if((control&0x200C)!=0)return -2;
                bool output=(control&2)!=0,interleave=(control&1)!=0;
                uint channels=interleave?(count&15)+1:1,blocks=interleave?count>>4:count;
                ulong samples=(ulong)channels*blocks;
                // Hardware measurements: non-word-aligned 8/16-bit transfers,
                // reserved formats and input from output-only FIFOs are skipped.
                if(samples==0 || format is 4 or 5 or 7 ||
                    (format==0 && (samples&3)!=0) || (format==1 && (samples&1)!=0) ||
                    (!output && buffer is 2 or 3))
                {s.Next=descriptor[0]&0x7FFF;continue;}
                uint stride=(control>>14)&1023;
                if(stride==0)stride=interleave?blocks:1;
                int space=DMAAddress(descriptor[3],out uint dspAddress);
                if(space<0)return -2;
                uint cursor=descriptor[4],baseAddress=descriptor[5],length=descriptor[6]+1;
                uint table,max,end=0;int fifoReg=-1;
                if(buffer>=14)
                {
                    table=registers[(dsp.Global?0x2040:0x2048)/4];max=registers[(dsp.Global?0x20D4:0x20DC)/4];
                    if(buffer==14&&cursor>=length)cursor=0;
                }
                else if(buffer<(output?4u:2u))
                {
                    fifoReg=((dsp.Global?0x3024:0x4024)+(output?0:0x40)+(int)buffer*16)/4;
                    baseAddress=registers[fifoReg]&0xFFFFFF;end=registers[fifoReg+1]&0xFFFFFF;
                    cursor=Math.Max(registers[fifoReg+2]&0xFFFFFF,baseAddress);
                    if(baseAddress>=end||cursor>=end)return -2;
                    table=registers[(dsp.Global?0x2044:0x204C)/4];max=registers[(dsp.Global?0x20D8:0x20E0)/4];
                }
                else return -2;
                int size=format switch{0=>1,1=>2,_=>4};
                // Convert a complete descriptor, then use the native bulk DMA path
                // once per contiguous SG range. Never publish two bytes at a time.
                if (samples > 0x4000) return -2;
                int byteCount = (int)samples * size;
                fixed (byte* data = dsp.Global ? gpDMABuffer : epDMABuffer)
                {
                    if (!output && TransferDSPBuffer(table, max, buffer, fifoReg, baseAddress,
                        length, end, ref cursor, data, byteCount, false) < 0) return -2;
                    int position = 0;
                    // One contiguous run of plain DSP memory: the same conversion
                    // without a checked access per word.
                    bool contiguous = !interleave ? stride == 1 : channels == 1;
                    uint* span = contiguous ? dsp.DataSpan(space, dspAddress & 0xFFFFFF, (uint)samples * (format == 3 ? 2u : 1u)) : null;
                    if (span != null)
                    {
                        int total = (int)samples;
                        if (output)
                        {
                            for (int i = 0; i < total; i++)
                            {
                                uint word = format == 3 ? span[2 * i] : span[i];
                                uint packed = format switch
                                {
                                    0 => (uint)Math.Clamp(((int)(word << 8) >> 8) + 0x808000, 0, 0xFFFFFF) >> 16,
                                    1 => word >> 8, 2 => word << 8, 3 => (word >> 16) | (span[2 * i + 1] << 8), _ => word
                                };
                                switch (size)
                                {
                                    case 1: data[i] = (byte)packed; break;
                                    case 2: ((ushort*)data)[i] = (ushort)packed; break;
                                    default: ((uint*)data)[i] = packed; break;
                                }
                            }
                        }
                        else
                        {
                            for (int i = 0; i < total; i++)
                            {
                                uint packed = size switch { 1 => data[i], 2 => ((ushort*)data)[i], _ => ((uint*)data)[i] };
                                uint word = format switch { 0 => (packed ^ 0x80) << 16, 1 => packed << 8,
                                    2 => packed >> 8, 3 => (packed & 255) << 16, _ => packed & 0xFFFFFF };
                                if (format == 3) { span[2 * i] = word & 0xFFFFFF; span[2 * i + 1] = (packed >> 8) & 0xFFFFFF; }
                                else span[i] = word & 0xFFFFFF;
                            }
                        }
                        blocks = 0; // the general loop below has nothing left
                    }
                    for (uint b = 0; b < blocks; b++) for (uint ch = 0; ch < channels; ch++)
                    {
                        uint address = dspAddress + (interleave ? b + ch * stride : b * stride);
                        if (format == 3) address = dspAddress + 2 * (address - dspAddress);
                        byte* item = data + position;
                        if (output)
                        {
                            if (dsp.Read(space, address, out uint word) < 0) return -2;
                            uint second = 0;
                            if (format == 3 && dsp.Read(space, address + 1, out second) < 0) return -2;
                            uint packed = format switch
                            {
                                0 => (uint)Math.Clamp(((int)(word << 8) >> 8) + 0x808000, 0, 0xFFFFFF) >> 16,
                                1 => word >> 8, 2 => word << 8, 3 => (word >> 16) | (second << 8), _ => word
                            };
                            switch (size)
                            {
                                case 1: *item = (byte)packed; break;
                                case 2: *(ushort*)item = (ushort)packed; break;
                                case 4: *(uint*)item = packed; break;
                            }
                        }
                        else
                        {
                            uint packed = size switch { 1 => *item, 2 => *(ushort*)item, _ => *(uint*)item };
                            uint word = format switch { 0 => (packed ^ 0x80) << 16, 1 => packed << 8,
                                2 => packed >> 8, 3 => (packed & 255) << 16, _ => packed & 0xFFFFFF };
                            if (dsp.Write(space, address, word) < 0) return -2;
                            if (format == 3 && dsp.Write(space, address + 1, packed >> 8) < 0) return -2;
                        }
                        position += size;
                    }
                    if (output && TransferDSPBuffer(table, max, buffer, fifoReg, baseAddress,
                        length, end, ref cursor, data, byteCount, true) < 0) return -2;
                    if (output && buffer == 0 && SystemMetrics.Enabled)
                    {
                        int unit = dsp.Global ? 0 : 1;
                        metricFIFOBytes[unit] += (uint)byteCount;
                        int nonzero = 0;
                        for (int i = 0; i < byteCount; i++) if (data[i] != 0) nonzero++;
                        metricFIFONonzero[unit] += (uint)nonzero;
                    }
                }
                if(fifoReg>=0)registers[fifoReg+2]=(registers[fifoReg+2]&0xFF000000)|cursor;
                else if((control&16)!=0&&dsp.Write(descriptorSpace,descriptorAddress+4,cursor)<0)return -2;
                s.Next=descriptor[0]&0x7FFF;
            }
            // Descriptor data and EOL are complete. Preserve the initial
            // RUNNING acknowledgement, but never leave an EOL channel running
            // indefinitely (the EP waits for RUNNING to clear).
            s.CompletionPending = (s.Control & 16) != 0 ? 1u : 0u;
            dsp.runState.FrameStatus |= 0x80u;
            return 0;
        }
    }
}
