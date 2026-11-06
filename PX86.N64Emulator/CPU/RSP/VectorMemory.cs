using RSPAssembly = PX86.RSP;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
        // SP vector transfers use a byte element, rather than the lane selector
        // used by vector arithmetic. Effective offsets are signed seven-bit values.


        private static void _ASM_LBV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 0));
            int element = (int)((c.Raw32 >> 7) & 15);
            for (int i = 0; i < 1 && element + i < 16; i++)
            {
                int byteElement = element + i;
                int index = (c.Rt << 3) + (byteElement >> 1);
                ushort original = r.vector[index];
                uint value = Bus.Read_RSP(address + (uint)i, 8);
                r.vector[index] = (ushort)((byteElement & 1) == 0
                    ? (original & 0x00ff) | (value << 8)
                    : (original & 0xff00) | value);
            }
        }

        private static void _ASM_LSV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 1));
            int element = (int)((c.Raw32 >> 7) & 15);
            for (int i = 0; i < 2 && element + i < 16; i++)
            {
                int byteElement = element + i;
                int index = (c.Rt << 3) + (byteElement >> 1);
                ushort original = r.vector[index];
                uint value = Bus.Read_RSP(address + (uint)i, 8);
                r.vector[index] = (ushort)((byteElement & 1) == 0
                    ? (original & 0x00ff) | (value << 8)
                    : (original & 0xff00) | value);
            }
        }

        private static void _ASM_LLV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 2));
            int element = (int)((c.Raw32 >> 7) & 15);
            for (int i = 0; i < 4 && element + i < 16; i++)
            {
                int byteElement = element + i;
                int index = (c.Rt << 3) + (byteElement >> 1);
                ushort original = r.vector[index];
                uint value = Bus.Read_RSP(address + (uint)i, 8);
                r.vector[index] = (ushort)((byteElement & 1) == 0
                    ? (original & 0x00ff) | (value << 8)
                    : (original & 0xff00) | value);
            }
        }

        private static void _ASM_LDV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 3));
            int element = (int)((c.Raw32 >> 7) & 15);
            for (int i = 0; i < 8 && element + i < 16; i++)
            {
                int byteElement = element + i;
                int index = (c.Rt << 3) + (byteElement >> 1);
                ushort original = r.vector[index];
                uint value = Bus.Read_RSP(address + (uint)i, 8);
                r.vector[index] = (ushort)((byteElement & 1) == 0
                    ? (original & 0x00ff) | (value << 8)
                    : (original & 0xff00) | value);
            }
        }

        private static void _ASM_SBV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 0));
            int element = (int)((c.Raw32 >> 7) & 15);
            for (int i = 0; i < 1; i++)
            {
                int byteElement = (element + i) & 15;
                ushort value = r.vector[(c.Rt << 3) + (byteElement >> 1)];
                uint data = (byteElement & 1) == 0 ? (uint)(value >> 8) : (uint)(value & 0xff);
                Bus.Write_RSP(address + (uint)i, data, 8);
            }
        }

        private static void _ASM_SSV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 1));
            int element = (int)((c.Raw32 >> 7) & 15);
            for (int i = 0; i < 2; i++)
            {
                int byteElement = (element + i) & 15;
                ushort value = r.vector[(c.Rt << 3) + (byteElement >> 1)];
                uint data = (byteElement & 1) == 0 ? (uint)(value >> 8) : (uint)(value & 0xff);
                Bus.Write_RSP(address + (uint)i, data, 8);
            }
        }

        private static void _ASM_SLV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 2));
            int element = (int)((c.Raw32 >> 7) & 15);
            for (int i = 0; i < 4; i++)
            {
                int byteElement = (element + i) & 15;
                ushort value = r.vector[(c.Rt << 3) + (byteElement >> 1)];
                uint data = (byteElement & 1) == 0 ? (uint)(value >> 8) : (uint)(value & 0xff);
                Bus.Write_RSP(address + (uint)i, data, 8);
            }
        }

        private static void _ASM_SDV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 3));
            int element = (int)((c.Raw32 >> 7) & 15);
            for (int i = 0; i < 8; i++)
            {
                int byteElement = (element + i) & 15;
                ushort value = r.vector[(c.Rt << 3) + (byteElement >> 1)];
                uint data = (byteElement & 1) == 0 ? (uint)(value >> 8) : (uint)(value & 0xff);
                Bus.Write_RSP(address + (uint)i, data, 8);
            }
        }

        private static void _ASM_LQV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 4));
            int element = (int)((c.Raw32 >> 7) & 15);
            int count = 16 - (int)(address & 15);
            for (int i = 0; i < count && element + i < 16; i++)
            {
                int byteElement = element + i;
                int index = (c.Rt << 3) + (byteElement >> 1);
                ushort original = r.vector[index];
                uint value = Bus.Read_RSP(address + (uint)i, 8);
                r.vector[index] = (ushort)((byteElement & 1) == 0
                    ? (original & 0x00ff) | (value << 8)
                    : (original & 0xff00) | value);
            }
        }

        private static void _ASM_SQV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 4));
            int element = (int)((c.Raw32 >> 7) & 15);
            int count = 16 - (int)(address & 15);
            for (int i = 0; i < count; i++)
            {
                int byteElement = (element + i) & 15;
                ushort value = r.vector[(c.Rt << 3) + (byteElement >> 1)];
                uint data = (byteElement & 1) == 0 ? (uint)(value >> 8) : (uint)(value & 0xff);
                Bus.Write_RSP(address + (uint)i, data, 8);
            }
        }

        private static void _ASM_LRV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 4));
            int element = (int)((c.Raw32 >> 7) & 15);
            int count = (int)(address & 15);
            uint baseAddress = address & ~15u;
            for (int i = 0; i < count; i++)
            {
                int byteElement = element + 16 - count + i;
                if (byteElement >= 16) break;
                int index = (c.Rt << 3) + (byteElement >> 1);
                ushort original = r.vector[index];
                uint value = Bus.Read_RSP(baseAddress + (uint)i, 8);
                r.vector[index] = (ushort)((byteElement & 1) == 0
                    ? (original & 0x00ff) | (value << 8)
                    : (original & 0xff00) | value);
            }
        }

        private static void _ASM_SRV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 4));
            int element = (int)((c.Raw32 >> 7) & 15);
            int count = (int)(address & 15);
            uint baseAddress = address & ~15u;
            for (int i = 0; i < count; i++)
            {
                int byteElement = (element + 16 - count + i) & 15;
                ushort value = r.vector[(c.Rt << 3) + (byteElement >> 1)];
                uint data = (byteElement & 1) == 0 ? (uint)(value >> 8) : (uint)(value & 0xff);
                Bus.Write_RSP(baseAddress + (uint)i, data, 8);
            }
        }

        private static void _ASM_LPV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 3));
            uint aligned = address & ~7u;
            int misalignment = (int)(address & 7);
            int element = (int)((c.Raw32 >> 7) & 15);
            int destination = c.Rt << 3;
            for (int i = 0; i < 8; i++)
            {
                uint source = aligned + (uint)((misalignment + 16 - element + i) & 15);
                r.vector[destination + i] = (ushort)(Bus.Read_RSP(source, 8) << 8);
            }
        }
        private static void _ASM_LUV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 3));
            uint aligned = address & ~7u;
            int misalignment = (int)(address & 7);
            int element = (int)((c.Raw32 >> 7) & 15);
            int destination = c.Rt << 3;
            for (int i = 0; i < 8; i++)
            {
                uint source = aligned + (uint)((misalignment + 16 - element + i) & 15);
                r.vector[destination + i] = (ushort)(Bus.Read_RSP(source, 8) << 7);
            }
        }
        private static void _ASM_SPV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 3));
            int element = (int)((c.Raw32 >> 7) & 15);
            for (int i = 0; i < 8; i++)
            {
                int index = (element + i) & 15;
                ushort value = r.vector[(c.Rt << 3) + (index & 7)];
                Bus.Write_RSP(address + (uint)i, (uint)(index < 8 ? value >> 8 : value >> 7), 8);
            }
        }

        private static void _ASM_SUV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 3));
            int element = (int)((c.Raw32 >> 7) & 15);
            for (int i = 0; i < 8; i++)
            {
                int index = (element + i) & 15;
                ushort value = r.vector[(c.Rt << 3) + (index & 7)];
                Bus.Write_RSP(address + (uint)i, (uint)(index < 8 ? value >> 7 : value >> 8), 8);
            }
        }

        private static void _ASM_LHV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 4));
            uint aligned = address & ~7u;
            int misalignment = (int)(address & 7);
            int element = (int)((c.Raw32 >> 7) & 15);
            int destination = c.Rt << 3;
            for (int i = 0; i < 8; i++)
            {
                uint source = aligned + (uint)((misalignment + 16 - element + (i << 1)) & 15);
                r.vector[destination + i] = (ushort)(Bus.Read_RSP(source, 8) << 7);
            }
        }
        private static void _ASM_SHV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 4));
            uint aligned = address & ~7u;
            int misalignment = (int)(address & 7);
            int element = (int)((c.Raw32 >> 7) & 15);
            int sourceBase = c.Rt << 3;
            for (int i = 0; i < 8; i++)
            {
                int first = (element + (i << 1)) & 15;
                int second = (first + 1) & 15;
                ushort firstLane = r.vector[sourceBase + (first >> 1)];
                ushort secondLane = r.vector[sourceBase + (second >> 1)];
                int firstByte = (first & 1) == 0 ? firstLane >> 8 : firstLane & 255;
                int secondByte = (second & 1) == 0 ? secondLane >> 8 : secondLane & 255;
                uint value = (uint)(((firstByte << 8) | secondByte) >> 7);
                uint destination = aligned + (uint)((misalignment + (i << 1)) & 15);
                Bus.Write_RSP(destination, value, 8);
            }
        }
        private static void _ASM_LFV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 4));
            uint aligned = address & ~7u;
            int misalignment = (int)(address & 7);
            int element = (int)((c.Raw32 >> 7) & 15);
            ushort* loaded = stackalloc ushort[8];
            loaded[0] = (ushort)(Bus.Read_RSP(aligned + (uint)((misalignment + element) & 15), 8) << 7);
            loaded[1] = (ushort)(Bus.Read_RSP(aligned + (uint)((misalignment + 4 - element) & 15), 8) << 7);
            loaded[2] = (ushort)(Bus.Read_RSP(aligned + (uint)((misalignment + 8 - element) & 15), 8) << 7);
            loaded[3] = (ushort)(Bus.Read_RSP(aligned + (uint)((misalignment + 12 - element) & 15), 8) << 7);
            loaded[4] = (ushort)(Bus.Read_RSP(aligned + (uint)((misalignment + 8 - element) & 15), 8) << 7);
            loaded[5] = (ushort)(Bus.Read_RSP(aligned + (uint)((misalignment + 12 - element) & 15), 8) << 7);
            loaded[6] = (ushort)(Bus.Read_RSP(aligned + (uint)((misalignment - element) & 15), 8) << 7);
            loaded[7] = (ushort)(Bus.Read_RSP(aligned + (uint)((misalignment + 4 - element) & 15), 8) << 7);

            int destinationBase = c.Rt << 3;
            for (int byteIndex = element; byteIndex < 16 && byteIndex < element + 8; byteIndex++)
            {
                ushort value = loaded[byteIndex >> 1];
                uint data = (uint)((byteIndex & 1) == 0 ? value >> 8 : value & 255);
                int destination = destinationBase + (byteIndex >> 1);
                ushort original = r.vector[destination];
                r.vector[destination] = (ushort)((byteIndex & 1) == 0
                    ? (original & 0x00ff) | (data << 8)
                    : (original & 0xff00) | data);
            }
        }
        private static void _ASM_SFV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 4));
            uint aligned = address & ~7u;
            int misalignment = (int)(address & 7);
            int element = (int)((c.Raw32 >> 7) & 15);
            int start = element switch
            {
                0 or 15 => 0,
                1 => 6,
                4 => 1,
                5 => 7,
                8 => 4,
                11 => 3,
                12 => 5,
                _ => -1
            };
            int registerBase = c.Rt << 3;
            for (int i = 0; i < 4; i++)
            {
                int lane = start < 0 ? -1 : (start & 4) | ((start + i) & 3);
                uint value = lane < 0 ? 0u : (uint)(r.vector[registerBase + lane] >> 7);
                Bus.Write_RSP(aligned + (uint)((misalignment + (i << 2)) & 15), value, 8);
            }
        }
        private static void _ASM_LWV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            // This LWC2 encoding is a no-op on the production RSP.
        }

        private static void _ASM_SWV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 4));
            int element = (int)((c.Raw32 >> 7) & 15);
            uint baseAddress = address & ~7u;
            for (int i = 0; i < 16; i++)
            {
                int byteElement = (element + i) & 15;
                ushort value = r.vector[(c.Rt << 3) + (byteElement >> 1)];
                uint data = (byteElement & 1) == 0 ? (uint)(value >> 8) : (uint)(value & 0xff);
                Bus.Write_RSP(baseAddress + (((address & 7u) + (uint)i) & 15u), data, 8);
            }
        }

        private static void _ASM_LTV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 4));
            uint window = address & ~15u;
            int offset = (int)(address & 8u);
            int element = (int)((c.Raw32 >> 7) & 15);
            int registerBase = c.Rt & ~7;
            for (int i = 0; i < 8; i++)
            {
                int register = registerBase + (((element >> 1) + i) & 7);
                uint source = window + (uint)((offset + element + (i << 1)) & 15);
                uint high = Bus.Read_RSP(source, 8);
                uint low = Bus.Read_RSP(window + (uint)((offset + element + (i << 1) + 1) & 15), 8);
                r.vector[(register << 3) + i] = (ushort)((high << 8) | low);
            }
        }
        private static void _ASM_STV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = unchecked(r.gpr[c.Rs] + (uint)(c.VectorOffset << 4));
            uint window = address & ~15u;
            int offset = (int)(address & 8u);
            int element = (int)((c.Raw32 >> 7) & 15);
            int registerBase = c.Rt & ~7;
            for (int i = 0; i < 16; i++)
            {
                int register = registerBase + (((i >> 1) - (offset >> 1) + (element >> 1)) & 7);
                int byteElement = (i + offset) & 15;
                ushort value = r.vector[(register << 3) + (byteElement >> 1)];
                uint data = (uint)((byteElement & 1) == 0 ? value >> 8 : value & 255);
                uint destination = window + (uint)((offset + i) & 15);
                Bus.Write_RSP(destination, data, 8);
            }
        }
    }
}
