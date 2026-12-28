namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        // What a 3D object method does with its data word.
        private struct StateWord
        {
            public uint* Target; // StateStore: Target = Target & Keep | data << Shift & Mask
            public uint Keep, Mask;
            public int Shift, Kind;
        }
        // StateConstant: a StateStore of a whole vertex program constant.
        // StateFull: may wait, draw, bind or raise an interrupt. StateCall: changes registers only.
        private const int StateFull = 0, StateStore = 1, StateCall = 2, StateZero = 3, StateLoad = 4, StateConstant = 5;
        private readonly StateWord[] stateWords = GC.AllocateArray<StateWord>(0x2000 / 4, pinned: true);

        private void BuildStateWords()
        {
            void Store(uint first, uint count, uint[] target, uint index, uint mask = uint.MaxValue)
            {
                for (uint i = 0; i < count; i++)
                    fixed (uint* word = &target[index + i])
                        stateWords[first / 4 + i] = new StateWord { Target = word, Mask = mask, Kind = target == graphConstants ? StateConstant : StateStore };
            }
            void Field(uint method, uint register, uint mask, int shift)
            {
                fixed (uint* word = &graphContext[register / 4])
                    stateWords[method / 4] = new StateWord { Target = word, Keep = ~mask, Mask = mask, Shift = shift, Kind = StateStore };
            }
            void Call(uint first, uint last)
            {
                for (uint method = first; method <= last; method += 4) stateWords[method / 4].Kind = StateCall;
            }

            stateWords[0x100 / 4].Kind = stateWords[0x110 / 4].Kind = StateZero;
            for (uint method = 0xB00; method < 0xC00; method += 4) stateWords[method / 4].Kind = StateLoad;

            Call(0x200, 0x214);
            Store(0x260, 8, graphContext, 0x18C0 / 4);
            Store(0x288, 2, graphContext, 0x1944 / 4);
            Call(0x290, 0x2A0);
            Field(0x2A4, 0x1958, 0x100, 8);
            Call(0x2A8, 0x2A8);
            Field(0x2B4, 0x1990, 0x80000000, 31);
            Call(0x2C0, 0x2FC);
            Field(0x300, 0x194C, 0x1000, 12);
            Field(0x304, 0x1804, 0x8, 3);
            Field(0x308, 0x1990, 0x10000000, 28);
            Field(0x30C, 0x194C, 0x4000, 14);
            Field(0x310, 0x194C, 0x400000, 22);
            Field(0x314, 0xFB8, 0x80000000, 31);
            Call(0x318, 0x318);
            Field(0x31C, 0x1990, 0x200, 9);
            Field(0x320, 0x1990, 0x400, 10);
            Field(0x324, 0x1990, 0x800, 11);
            Call(0x328, 0x328);
            Field(0x32C, 0x1950, 0x1, 0);
            Field(0x330, 0x1990, 0x40, 6);
            Field(0x334, 0x1990, 0x80, 7);
            Field(0x338, 0x1990, 0x100, 8);
            Call(0x33C, 0x33C);
            Field(0x340, 0x194C, 0xFF, 0);
            Call(0x344, 0x348);
            Store(0x34C, 1, graphContext, 0x1808 / 4);
            Call(0x350, 0x358);
            Field(0x35C, 0x194C, 0x1000000, 24);
            Field(0x360, 0x1950, 0xFF000000, 24);
            Call(0x364, 0x364);
            Field(0x368, 0x1950, 0xFF00, 8);
            Field(0x36C, 0x1950, 0xFF0000, 16);
            Call(0x370, 0x380);
            Store(0x384, 1, graphContext, 0x1AA8 / 4);
            Store(0x388, 1, graphContext, 0x1AA4 / 4);
            Call(0x38C, 0x390);
            Store(0x394, 1, graphContext, 0x1A90 / 4);
            Store(0x398, 1, graphContext, 0x1A8C / 4);
            Call(0x39C, 0x3A0);
            Field(0x3A4, 0xFB8, 0x8000000, 27);
            Store(0x3A8, 4, kelvinLightA, 0x13 * 4);
            Field(0x3B8, 0xFB8, 0x10000, 16);
            Field(0x3BC, 0xFB4, 0xFFFF, 0);
            Call(0x3C0, 0x3FC);
            Store(0x420, 4, kelvinTextureMatrixEnable, 0, 1);
            Store(0x43C, 1, graphContext, 0x198C / 4, 0x1FF);
            Store(0x440, 16, graphConstants, 0x4 * 4);
            for (uint i = 0; i < 4; i++)
            {
                Store(0x480 + i * 64, 16, graphConstants, (0x8 + i * 8) * 4);
                Store(0x580 + i * 64, 16, graphConstants, (0xC + i * 8) * 4);
                Store(0x6C0 + i * 64, 16, graphConstants, (0x44 + i * 8) * 4);
                Store(0x840 + i * 64, 16, graphConstants, (0x40 + i * 8) * 4);
            }
            Store(0x680, 16, graphConstants, 0);
            Call(0x9C0, 0x9C4);
            Store(0x9C8, 1, kelvinLightA, 0x15 * 4 + 2);
            Field(0x9CC, 0xFB4, 0x100000, 20);
            Store(0x9D0, 4, graphConstants, 0x39 * 4);
            Store(0x9E0, 6, kelvinSpecular, 0);
            Call(0x9F8, 0x9F8);
            Field(0x9FC, 0x1958, 0x1, 0);
            Store(0xA10, 3, kelvinLightA, 0x11 * 4);
            Store(0xA20, 4, graphConstants, 0x3B * 4);
            Store(0xA30, 8, kelvinPointParams, 0);
            Store(0xA50, 4, graphConstants, 0x38 * 4);
            Store(0xA60, 8, graphContext, 0x1880 / 4);
            Store(0xA80, 8, graphContext, 0x18A0 / 4);
            Store(0xAA0, 8, graphContext, 0x18E0 / 4);
            Store(0xAC0, 8, graphContext, 0x1900 / 4);
            Store(0xAE0, 4, graphContext, 0x1870 / 4);
            Store(0xAF0, 4, graphConstants, 0x3A * 4);
            for (uint light = 0; light < 8; light++)
            {
                uint back = 0xC00 + light * 64, front = 0x1000 + light * 128;
                for (uint i = 0; i < 3; i++)
                {
                    Store(back + i * 12, 3, kelvinLightB, (light * 6 + 3 + i) * 4);
                    Store(front + i * 12, 3, kelvinLightB, (light * 6 + i) * 4);
                }
                Store(front + 9 * 4, 1, kelvinLightRange, light);
                Store(front + 10 * 4, 3, kelvinLightHalfVector, light * 3);
                Store(front + 13 * 4, 3, kelvinLightDirection, light * 3);
                Store(front + 16 * 4, 3, kelvinLightFalloff, light * 3);
                Store(front + 19 * 4, 4, kelvinLightSpot, light * 4);
                Store(front + 23 * 4, 3, kelvinLightPosition, light * 3);
                Store(front + 26 * 4, 3, kelvinLightAttenuation, light * 3);
            }
            Call(0x147C, 0x147C);
            Store(0x1480, 32, kelvinPolygonStipple, 0);

            // The last component of attribute 0 submits a vertex.
            Call(0x1500, 0x1504); Call(0x1518, 0x1520);
            Call(0x1530, 0x1538); Call(0x1540, 0x1544); Call(0x1550, 0x1598); Call(0x15A0, 0x15C0);
            Call(0x15C8, 0x15E8); Call(0x15F0, 0x1610); Call(0x1620, 0x1634); Call(0x1698, 0x16A4); Call(0x16B0, 0x16CC);
            Store(0x16D0, 4, graphConstants, 0x3F * 4);
            Store(0x16E0, 12, graphConstants, 0x3C * 4);
            Call(0x1710, 0x1718);
            Call(0x1720, 0x179C);
            Store(0x17A0, 3, kelvinLightA, 0x12 * 4);
            Store(0x17AC, 1, kelvinLightA, 0x14 * 4 + 3);
            Store(0x17B0, 3, kelvinLightA, 0x14 * 4);
            Field(0x17BC, 0x1804, 0x10000, 16);
            Field(0x17C0, 0x1804, 0xF000, 12);
            Call(0x17C4, 0x17C4); Call(0x17CC, 0x17CC);
            Store(0x17D4, 3, kelvinLightContext46, 0);
            Store(0x17E0, 3, kelvinLightA, 0x10 * 4);
            Store(0x17EC, 3, kelvinLightContext49, 0);
            Call(0x17F8, 0x17F8);
            Store(0x181C, 3, graphContext, 0x1AAC / 4);
            Call(0x1880, 0x1880); Call(0x1888, 0x18FC); Call(0x1904, 0x193C); Call(0x1944, 0x197C);
            Call(0x1980, 0x1980); Call(0x1988, 0x19FC); Call(0x1A00, 0x1A08); Call(0x1A10, 0x1AFC);
            for (uint stage = 0; stage < 4; stage++)
            {
                uint method = 0x1B00 + stage * 64;
                Store(method, 1, graphContext, 0x1A24 / 4 + stage);
                Call(method + 0x04, method + 0x04);
                Store(method + 0x08, 1, graphContext, 0x19BC / 4 + stage);
                Store(method + 0x0C, 1, graphContext, 0x19CC / 4 + stage);
                Store(method + 0x10, 1, graphContext, 0x19DC / 4 + stage);
                Store(method + 0x14, 1, graphContext, 0x19F4 / 4 + stage);
                Store(method + 0x1C, 1, graphContext, 0x1A14 / 4 + stage, 0x1FFF1FFF);
                Store(method + 0x20, 1, graphContext, 0x1A34 / 4 + stage, 0xFFFFFFCD);
                Store(method + 0x24, 1, graphContext, 0x180C / 4 + stage);
                Call(method + 0x28, method + 0x3C);
            }
            Call(0x1D6C, 0x1D6C); Call(0x1D78, 0x1D84);
            Store(0x1D8C, 1, graphContext, 0x1A88 / 4);
            Store(0x1D90, 1, graphContext, 0x186C / 4);
            Store(0x1D98, 2, graphContext, 0x1864 / 4, 0x0FFF0FFF);
            Store(0x1E20, 2, graphContext, 0x19AC / 4);
            Store(0x1E28, 6, kelvinSpecular, 6);
            Store(0x1E40, 8, graphContext, 0x1920 / 4);
            Store(0x1E60, 1, graphContext, 0x1940 / 4);
            Store(0x1E68, 1, graphContext, 0x19A8 / 4);
            Field(0x1E6C, 0x19A4, 0x7, 0);
            Store(0x1E70, 1, graphContext, 0x199C / 4);
            Field(0x1E74, 0x1998, 0xFFF, 0);
            Field(0x1E78, 0x1998, 0xFFFF000, 0);
            Store(0x1E80, 4, kelvinTransformInput, 0);
            Call(0x1E94, 0x1EA4);
        }

        // Command and data words of the bound 3D object, up to the first one that does more than set
        // registers. Leaves every PFIFO and trap register as word by word decoding does.
        // Returns the words taken.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private uint RunStateWords(uint* source, uint words, uint subchannel, uint channel, bool swap)
        {
            uint* at = source, end = source + words;
            uint state = pfifo[DMA_STATE / 4], dataCount = pfifo[DCOUNT / 4];
            uint command = pfifo[RSVD_SHADOW / 4], data = 0, method = 0;
            bool stored = false;
            fixed (StateWord* table = stateWords)
            {
                while (at < end)
                {
                    uint word = *at;
                    if (swap) word = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(word);
                    if ((state & 0x1FFC0000) == 0)
                    {
                        if ((word & 0xA0030003) != 0) break;
                        command = word;
                        state = (word & 0x1FFCFFFC) | (word >> 30);
                        dataCount = 0;
                        at++;
                        continue;
                    }
                    if (((state >> 13) & 7) != subchannel) break;
                    uint current = state & 0x1FFC;
                    StateWord* entry = table + (current >> 2);
                    if (entry->Kind == StateStore)
                        *entry->Target = (*entry->Target & entry->Keep) | ((word << entry->Shift) & entry->Mask);
                    else if (entry->Kind == StateConstant) { *entry->Target = word; constantsChanged = true; }
                    else if (entry->Kind == StateCall)
                    {
                        if (Kelvin(current, word, channel) != 0) break;
                    }
                    else if (entry->Kind == StateLoad)
                    {
                        // Vertex program and constant words go to the load pointer.
                        if ((state & 1) != 0) break;
                        bool constants = current >= 0xB80;
                        uint pointer = graphContext[0xFC4 / 4], load = constants ? (pointer >> 8) & 0xFF : pointer & 0xFF;
                        uint capacity = constants ? 192u : 136u, first = current;
                        uint run = Math.Min(Math.Min((state >> 18) & 0x7FF, (uint)(end - at)), ((constants ? 0xC00u : 0xB80u) - current) / 4), done = 0;
                        if (constants) constantsChanged = true; else programChanged = true;
                        fixed (uint* registers = constants ? graphConstants : graphProgram)
                            for (; done < run && load < capacity; done++, current += 4)
                            {
                                word = at[done];
                                if (swap) word = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(word);
                                registers[load * 4 + ((current >> 2) & 3)] = word;
                                data = word;
                                if ((current & 0xC) == 0xC) load++;
                            }
                        if (done == 0) break;
                        graphContext[0xFC4 / 4] = constants ? (pointer & ~0xFF00u) | (load << 8) : (pointer & ~0xFFu) | load;
                        method = current - 4;
                        state += current - first;
                        state -= done << 18;
                        dataCount += done;
                        at += done;
                        stored = true;
                        continue;
                    }
                    else if (entry->Kind != StateZero || word != 0) break;
                    data = word; method = current;
                    if ((state & 1) == 0) state += 4;
                    state -= 1u << 18;
                    dataCount++;
                    at++;
                    stored = true;
                }
            }
            uint taken = (uint)(at - source);
            if (taken == 0) return 0;
            pfifo[DMA_STATE / 4] = state;
            pfifo[DCOUNT / 4] = dataCount;
            pfifo[RSVD_SHADOW / 4] = command;
            if (stored)
            {
                pfifo[DATA_SHADOW / 4] = data;
                graphTrapAddress = method | (subchannel << 16) | (channel << 20);
                graphTrapData = data;
            }
            pfifo[DMA_GET / 4] += taken * 4;
            FIFOProgress += taken;
            return taken;
        }
    }
}
