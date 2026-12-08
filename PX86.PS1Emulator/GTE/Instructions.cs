using Processor = PX86.PS1Emulator.CPU.CPU;
using ICacheEntry = PX86.GTE.ICacheEntry;
using System.Runtime.CompilerServices;
using System.Numerics;

namespace PX86.PS1Emulator.GTE
{
    public unsafe partial class GTE
    {
        // Reciprocal ROM used by the GTE perspective divider.
        private static readonly byte[] UNRTable =
        [
            0xFF, 0xFD, 0xFB, 0xF9, 0xF7, 0xF5, 0xF3, 0xF1, 0xEF, 0xEE, 0xEC, 0xEA, 0xE8, 0xE6, 0xE4, 0xE3,
            0xE1, 0xDF, 0xDD, 0xDC, 0xDA, 0xD8, 0xD6, 0xD5, 0xD3, 0xD1, 0xD0, 0xCE, 0xCD, 0xCB, 0xC9, 0xC8,
            0xC6, 0xC5, 0xC3, 0xC1, 0xC0, 0xBE, 0xBD, 0xBB, 0xBA, 0xB8, 0xB7, 0xB5, 0xB4, 0xB2, 0xB1, 0xB0,
            0xAE, 0xAD, 0xAB, 0xAA, 0xA9, 0xA7, 0xA6, 0xA4, 0xA3, 0xA2, 0xA0, 0x9F, 0x9E, 0x9C, 0x9B, 0x9A,
            0x99, 0x97, 0x96, 0x95, 0x94, 0x92, 0x91, 0x90, 0x8F, 0x8D, 0x8C, 0x8B, 0x8A, 0x89, 0x87, 0x86,
            0x85, 0x84, 0x83, 0x82, 0x81, 0x7F, 0x7E, 0x7D, 0x7C, 0x7B, 0x7A, 0x79, 0x78, 0x77, 0x75, 0x74,
            0x73, 0x72, 0x71, 0x70, 0x6F, 0x6E, 0x6D, 0x6C, 0x6B, 0x6A, 0x69, 0x68, 0x67, 0x66, 0x65, 0x64,
            0x63, 0x62, 0x61, 0x60, 0x5F, 0x5E, 0x5D, 0x5D, 0x5C, 0x5B, 0x5A, 0x59, 0x58, 0x57, 0x56, 0x55,
            0x54, 0x53, 0x53, 0x52, 0x51, 0x50, 0x4F, 0x4E, 0x4D, 0x4D, 0x4C, 0x4B, 0x4A, 0x49, 0x48, 0x48,
            0x47, 0x46, 0x45, 0x44, 0x43, 0x43, 0x42, 0x41, 0x40, 0x3F, 0x3F, 0x3E, 0x3D, 0x3C, 0x3C, 0x3B,
            0x3A, 0x39, 0x39, 0x38, 0x37, 0x36, 0x36, 0x35, 0x34, 0x33, 0x33, 0x32, 0x31, 0x31, 0x30, 0x2F,
            0x2E, 0x2E, 0x2D, 0x2C, 0x2C, 0x2B, 0x2A, 0x2A, 0x29, 0x28, 0x28, 0x27, 0x26, 0x26, 0x25, 0x24,
            0x24, 0x23, 0x22, 0x22, 0x21, 0x20, 0x20, 0x1F, 0x1E, 0x1E, 0x1D, 0x1D, 0x1C, 0x1B, 0x1B, 0x1A,
            0x19, 0x19, 0x18, 0x18, 0x17, 0x16, 0x16, 0x15, 0x15, 0x14, 0x14, 0x13, 0x12, 0x12, 0x11, 0x11,
            0x10, 0x0F, 0x0F, 0x0E, 0x0E, 0x0D, 0x0D, 0x0C, 0x0C, 0x0B, 0x0A, 0x0A, 0x09, 0x09, 0x08, 0x08,
            0x07, 0x07, 0x06, 0x06, 0x05, 0x05, 0x04, 0x04, 0x03, 0x03, 0x02, 0x02, 0x01, 0x01, 0x00, 0x00,
            0x00,
        ];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_AVSZ3(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            long sum = gte.Data[17] + gte.Data[18] + gte.Data[19];
            long mac = sum * (short)gte.Control[29];
            uint flags = mac > int.MaxValue ? 0x10000u : mac < int.MinValue ? 0x8000u : 0;
            gte.Data[24] = unchecked((uint)mac);
            long depth = mac >> 12;
            if (depth < 0 || depth > 65535)
                flags |= 0x40000;
            gte.Data[7] = (uint)Math.Clamp(depth, 0, 65535);
            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_AVSZ4(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            long sum = gte.Data[16] + gte.Data[17] + gte.Data[18] + gte.Data[19];
            long mac = sum * (short)gte.Control[30];
            uint flags = mac > int.MaxValue ? 0x10000u : mac < int.MinValue ? 0x8000u : 0;
            gte.Data[24] = unchecked((uint)mac);
            long depth = mac >> 12;
            if (depth < 0 || depth > 65535)
                flags |= 0x40000;
            gte.Data[7] = (uint)Math.Clamp(depth, 0, 65535);
            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_BC2F(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            // The PS1 does not drive the coprocessor condition input.
            cpu.runState->isBranching = 1;
            cpu.runState->BranchTaken = 1;
            cpu.runState->GlobalNewIndex = cpu.runState->GlobalIndex + 1 + (short)op.Immediate;
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_BC2T(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            // The PS1 does not drive the coprocessor condition input.
            cpu.runState->isBranching = 1;
            cpu.runState->BranchTaken = 0;
            cpu.runState->GlobalNewIndex = cpu.runState->GlobalIndex + 2;
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_CC(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            // Apply the light-color matrix and background color.
            {
                long vx = (short)gte.Data[9];
                long vy = (short)gte.Data[10];
                long vz = (short)gte.Data[11];

                for (int i = 0; i < 3; i++)
                {
                    int element = i * 3;
                    long x = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long y = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long z = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));

                    long mac = (long)(int)gte.Control[13 + i] << 12;
                    mac += x * vx;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += y * vy;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += z * vz;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    if (value < min || value > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                }
            }

            // Modulate by RGBC.
            for (int i = 0; i < 3; i++)
            {
                long mac = (long)((gte.Data[6] >> (i * 8)) & 0xFFu) * (short)gte.Data[9 + i] << 4;
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;

                int value = unchecked((int)(mac >> shift));
                gte.Data[25 + i] = unchecked((uint)value);
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }

            // Push the RGB result and preserve the RGBC command byte.
            uint color = gte.Data[6] & 0xFF000000u;
            for (int i = 0; i < 3; i++)
            {
                int component = unchecked((int)gte.Data[25 + i]) >> 4;
                if (component < 0 || component > 255)
                    flags |= 1u << (21 - i);
                color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
            }
            gte.Data[20] = gte.Data[21];
            gte.Data[21] = gte.Data[22];
            gte.Data[22] = color;

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_CDP(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            // Apply the light-color matrix and background color.
            {
                long vx = (short)gte.Data[9];
                long vy = (short)gte.Data[10];
                long vz = (short)gte.Data[11];

                for (int i = 0; i < 3; i++)
                {
                    int element = i * 3;
                    long x = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long y = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long z = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));

                    long mac = (long)(int)gte.Control[13 + i] << 12;
                    mac += x * vx;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += y * vy;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += z * vz;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    if (value < min || value > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                }
            }

            // Modulate by RGBC.
            for (int i = 0; i < 3; i++)
            {
                long mac = (long)((gte.Data[6] >> (i * 8)) & 0xFFu) * (short)gte.Data[9 + i] << 4;

                // Interpolate toward the far color with signed IR saturation.
                long difference = ((long)(int)gte.Control[21 + i] << 12) - mac;
                if (difference > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (difference < -0x80000000000L)
                    flags |= 1u << (27 - i);
                difference = (difference << 20) >> 20;
                int delta = unchecked((int)(difference >> shift));
                if (delta < -32768 || delta > 32767)
                    flags |= 1u << (24 - i);
                delta = Math.Clamp(delta, -32768, 32767);
                mac += (long)delta * (short)gte.Data[8];
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;

                int value = unchecked((int)(mac >> shift));
                gte.Data[25 + i] = unchecked((uint)value);
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }

            // Push the RGB result and preserve the RGBC command byte.
            uint color = gte.Data[6] & 0xFF000000u;
            for (int i = 0; i < 3; i++)
            {
                int component = unchecked((int)gte.Data[25 + i]) >> 4;
                if (component < 0 || component > 255)
                    flags |= 1u << (21 - i);
                color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
            }
            gte.Data[20] = gte.Data[21];
            gte.Data[21] = gte.Data[22];
            gte.Data[22] = color;

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_CFC2(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            cpu.runState->NextLoadReg = op.Rt;
            cpu.runState->NextLoadValue = gte.Control[op.Rd];
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_CTC2(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            gte.WriteControl(op.Rd, cpu.GPr[op.Rt].u32);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_DCPL(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            // Modulate by RGBC.
            for (int i = 0; i < 3; i++)
            {
                long mac = (long)((gte.Data[6] >> (i * 8)) & 0xFFu) * (short)gte.Data[9 + i] << 4;

                // Interpolate toward the far color with signed IR saturation.
                long difference = ((long)(int)gte.Control[21 + i] << 12) - mac;
                if (difference > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (difference < -0x80000000000L)
                    flags |= 1u << (27 - i);
                difference = (difference << 20) >> 20;
                int delta = unchecked((int)(difference >> shift));
                if (delta < -32768 || delta > 32767)
                    flags |= 1u << (24 - i);
                delta = Math.Clamp(delta, -32768, 32767);
                mac += (long)delta * (short)gte.Data[8];
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;

                int value = unchecked((int)(mac >> shift));
                gte.Data[25 + i] = unchecked((uint)value);
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }

            // Push the RGB result and preserve the RGBC command byte.
            uint color = gte.Data[6] & 0xFF000000u;
            for (int i = 0; i < 3; i++)
            {
                int component = unchecked((int)gte.Data[25 + i]) >> 4;
                if (component < 0 || component > 255)
                    flags |= 1u << (21 - i);
                color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
            }
            gte.Data[20] = gte.Data[21];
            gte.Data[21] = gte.Data[22];
            gte.Data[22] = color;

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_DPCS(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            for (int i = 0; i < 3; i++)
            {
                long mac = (long)((gte.Data[6] >> (i * 8)) & 0xFFu) << 16;

                // Interpolate toward the far color with signed IR saturation.
                long difference = ((long)(int)gte.Control[21 + i] << 12) - mac;
                if (difference > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (difference < -0x80000000000L)
                    flags |= 1u << (27 - i);
                difference = (difference << 20) >> 20;
                int delta = unchecked((int)(difference >> shift));
                if (delta < -32768 || delta > 32767)
                    flags |= 1u << (24 - i);
                delta = Math.Clamp(delta, -32768, 32767);
                mac += (long)delta * (short)gte.Data[8];
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;

                int value = unchecked((int)(mac >> shift));
                gte.Data[25 + i] = unchecked((uint)value);
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }

            // Push the RGB result and preserve the RGBC command byte.
            uint color = gte.Data[6] & 0xFF000000u;
            for (int i = 0; i < 3; i++)
            {
                int component = unchecked((int)gte.Data[25 + i]) >> 4;
                if (component < 0 || component > 255)
                    flags |= 1u << (21 - i);
                color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
            }
            gte.Data[20] = gte.Data[21];
            gte.Data[21] = gte.Data[22];
            gte.Data[22] = color;

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_DPCT(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            for (int vertex = 0; vertex < 3; vertex++)
            {
                for (int i = 0; i < 3; i++)
                {
                    long mac = (long)((gte.Data[20] >> (i * 8)) & 0xFFu) << 16;

                    // Interpolate toward the far color with signed IR saturation.
                    long difference = ((long)(int)gte.Control[21 + i] << 12) - mac;
                    if (difference > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (difference < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    difference = (difference << 20) >> 20;
                    int delta = unchecked((int)(difference >> shift));
                    if (delta < -32768 || delta > 32767)
                        flags |= 1u << (24 - i);
                    delta = Math.Clamp(delta, -32768, 32767);
                    mac += (long)delta * (short)gte.Data[8];
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    if (value < min || value > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                }

                // Push the RGB result and preserve the RGBC command byte.
                uint color = gte.Data[6] & 0xFF000000u;
                for (int i = 0; i < 3; i++)
                {
                    int component = unchecked((int)gte.Data[25 + i]) >> 4;
                    if (component < 0 || component > 255)
                        flags |= 1u << (21 - i);
                    color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
                }
                gte.Data[20] = gte.Data[21];
                gte.Data[21] = gte.Data[22];
                gte.Data[22] = color;
            }

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_GPF(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            for (int i = 0; i < 3; i++)
            {
                long mac = (long)(short)gte.Data[9 + i] * (short)gte.Data[8];
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;

                int value = unchecked((int)(mac >> shift));
                gte.Data[25 + i] = unchecked((uint)value);
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }

            // Push the RGB result and preserve the RGBC command byte.
            uint color = gte.Data[6] & 0xFF000000u;
            for (int i = 0; i < 3; i++)
            {
                int component = unchecked((int)gte.Data[25 + i]) >> 4;
                if (component < 0 || component > 255)
                    flags |= 1u << (21 - i);
                color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
            }
            gte.Data[20] = gte.Data[21];
            gte.Data[21] = gte.Data[22];
            gte.Data[22] = color;

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_GPL(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            for (int i = 0; i < 3; i++)
            {
                long mac = ((long)(int)gte.Data[25 + i] << shift) + (long)(short)gte.Data[9 + i] * (short)gte.Data[8];
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;

                int value = unchecked((int)(mac >> shift));
                gte.Data[25 + i] = unchecked((uint)value);
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }

            // Push the RGB result and preserve the RGBC command byte.
            uint color = gte.Data[6] & 0xFF000000u;
            for (int i = 0; i < 3; i++)
            {
                int component = unchecked((int)gte.Data[25 + i]) >> 4;
                if (component < 0 || component > 255)
                    flags |= 1u << (21 - i);
                color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
            }
            gte.Data[20] = gte.Data[21];
            gte.Data[21] = gte.Data[22];
            gte.Data[22] = color;

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_INTPL(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            for (int i = 0; i < 3; i++)
            {
                long mac = (long)(short)gte.Data[9 + i] << 12;

                // Interpolate toward the far color with signed IR saturation.
                long difference = ((long)(int)gte.Control[21 + i] << 12) - mac;
                if (difference > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (difference < -0x80000000000L)
                    flags |= 1u << (27 - i);
                difference = (difference << 20) >> 20;
                int delta = unchecked((int)(difference >> shift));
                if (delta < -32768 || delta > 32767)
                    flags |= 1u << (24 - i);
                delta = Math.Clamp(delta, -32768, 32767);
                mac += (long)delta * (short)gte.Data[8];
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;

                int value = unchecked((int)(mac >> shift));
                gte.Data[25 + i] = unchecked((uint)value);
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }

            // Push the RGB result and preserve the RGBC command byte.
            uint color = gte.Data[6] & 0xFF000000u;
            for (int i = 0; i < 3; i++)
            {
                int component = unchecked((int)gte.Data[25 + i]) >> 4;
                if (component < 0 || component > 255)
                    flags |= 1u << (21 - i);
                color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
            }
            gte.Data[20] = gte.Data[21];
            gte.Data[21] = gte.Data[22];
            gte.Data[22] = color;

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_LWC2(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            return cpu.tlb.TLB_Read(cpu, unchecked(cpu.GPr[op.Rs].u32 + (uint)(short)op.Immediate), op.Rt, 32, true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_MFC2(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            cpu.runState->NextLoadReg = op.Rt;
            cpu.runState->NextLoadValue = gte.ReadData(op.Rd);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_MTC2(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            gte.WriteData(op.Rd, cpu.GPr[op.Rt].u32);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_MVMVA(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            long vx = op.Vector == 3 ? (short)gte.Data[9] : (short)gte.Data[op.Vector * 2];
            long vy = op.Vector == 3 ? (short)gte.Data[10] : (short)(gte.Data[op.Vector * 2] >> 16);
            long vz = op.Vector == 3 ? (short)gte.Data[11] : (short)gte.Data[op.Vector * 2 + 1];
            int matrix = op.Matrix * 8;

            for (int i = 0; i < 3; i++)
            {
                long x, y, z;

                if (op.Matrix == 3)
                {
                    // The fourth matrix selector reads a fixed set of unrelated registers.
                    switch (i)
                    {
                        case 0:
                            y = (gte.Data[6] & 0xFFu) << 4;
                            x = -y;
                            z = (short)gte.Data[8];
                            break;
                        case 1:
                            x = y = z = (short)gte.Control[1];
                            break;
                        default:
                            x = y = z = (short)gte.Control[2];
                            break;
                    }
                }
                else
                {
                    int element = i * 3;
                    x = (short)(gte.Control[matrix + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    y = (short)(gte.Control[matrix + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    z = (short)(gte.Control[matrix + (element >> 1)] >> ((element & 1) * 16));
                }

                long mac = op.Translation == 3 ? 0 : (long)(int)gte.Control[5 + op.Translation * 8 + i] << 12;
                mac += x * vx;
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;

                // Far-color selection discards the first partial sum after testing it.
                if (op.Translation == 2)
                {
                    int partial = unchecked((int)(mac >> shift));
                    if (partial < -32768 || partial > 32767)
                        flags |= 1u << (24 - i);
                    mac = 0;
                }

                mac += y * vy;
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;
                mac += z * vz;
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;

                int value = unchecked((int)(mac >> shift));
                gte.Data[25 + i] = unchecked((uint)value);
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_NCCS(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            // Transform the normal by the light matrix.
            {
                long vx = (short)gte.Data[0];
                long vy = (short)(gte.Data[0] >> 16);
                long vz = (short)gte.Data[1];

                for (int i = 0; i < 3; i++)
                {
                    int element = i * 3;
                    long x = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long y = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long z = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));

                    long mac = 0;
                    mac += x * vx;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += y * vy;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += z * vz;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    if (value < min || value > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                }
            }

            // Apply the light-color matrix and background color.
            {
                long vx = (short)gte.Data[9];
                long vy = (short)gte.Data[10];
                long vz = (short)gte.Data[11];

                for (int i = 0; i < 3; i++)
                {
                    int element = i * 3;
                    long x = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long y = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long z = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));

                    long mac = (long)(int)gte.Control[13 + i] << 12;
                    mac += x * vx;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += y * vy;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += z * vz;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    if (value < min || value > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                }
            }

            // Modulate by RGBC.
            for (int i = 0; i < 3; i++)
            {
                long mac = (long)((gte.Data[6] >> (i * 8)) & 0xFFu) * (short)gte.Data[9 + i] << 4;
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;

                int value = unchecked((int)(mac >> shift));
                gte.Data[25 + i] = unchecked((uint)value);
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }

            // Push the RGB result and preserve the RGBC command byte.
            uint color = gte.Data[6] & 0xFF000000u;
            for (int i = 0; i < 3; i++)
            {
                int component = unchecked((int)gte.Data[25 + i]) >> 4;
                if (component < 0 || component > 255)
                    flags |= 1u << (21 - i);
                color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
            }
            gte.Data[20] = gte.Data[21];
            gte.Data[21] = gte.Data[22];
            gte.Data[22] = color;

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_NCCT(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            for (int vertex = 0; vertex < 3; vertex++)
            {
                // Transform the normal by the light matrix.
                {
                    long vx = (short)gte.Data[vertex * 2];
                    long vy = (short)(gte.Data[vertex * 2] >> 16);
                    long vz = (short)gte.Data[vertex * 2 + 1];

                    for (int i = 0; i < 3; i++)
                    {
                        int element = i * 3;
                        long x = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long y = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long z = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));

                        long mac = 0;
                        mac += x * vx;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += y * vy;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += z * vz;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        int value = unchecked((int)(mac >> shift));
                        gte.Data[25 + i] = unchecked((uint)value);
                        if (value < min || value > 32767)
                            flags |= 1u << (24 - i);
                        gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                    }
                }

                // Apply the light-color matrix and background color.
                {
                    long vx = (short)gte.Data[9];
                    long vy = (short)gte.Data[10];
                    long vz = (short)gte.Data[11];

                    for (int i = 0; i < 3; i++)
                    {
                        int element = i * 3;
                        long x = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long y = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long z = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));

                        long mac = (long)(int)gte.Control[13 + i] << 12;
                        mac += x * vx;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += y * vy;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += z * vz;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        int value = unchecked((int)(mac >> shift));
                        gte.Data[25 + i] = unchecked((uint)value);
                        if (value < min || value > 32767)
                            flags |= 1u << (24 - i);
                        gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                    }
                }

                // Modulate by RGBC.
                for (int i = 0; i < 3; i++)
                {
                    long mac = (long)((gte.Data[6] >> (i * 8)) & 0xFFu) * (short)gte.Data[9 + i] << 4;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    if (value < min || value > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                }

                // Push the RGB result and preserve the RGBC command byte.
                uint color = gte.Data[6] & 0xFF000000u;
                for (int i = 0; i < 3; i++)
                {
                    int component = unchecked((int)gte.Data[25 + i]) >> 4;
                    if (component < 0 || component > 255)
                        flags |= 1u << (21 - i);
                    color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
                }
                gte.Data[20] = gte.Data[21];
                gte.Data[21] = gte.Data[22];
                gte.Data[22] = color;
            }

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_NCDS(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            // Transform the normal by the light matrix.
            {
                long vx = (short)gte.Data[0];
                long vy = (short)(gte.Data[0] >> 16);
                long vz = (short)gte.Data[1];

                for (int i = 0; i < 3; i++)
                {
                    int element = i * 3;
                    long x = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long y = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long z = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));

                    long mac = 0;
                    mac += x * vx;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += y * vy;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += z * vz;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    if (value < min || value > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                }
            }

            // Apply the light-color matrix and background color.
            {
                long vx = (short)gte.Data[9];
                long vy = (short)gte.Data[10];
                long vz = (short)gte.Data[11];

                for (int i = 0; i < 3; i++)
                {
                    int element = i * 3;
                    long x = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long y = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long z = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));

                    long mac = (long)(int)gte.Control[13 + i] << 12;
                    mac += x * vx;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += y * vy;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += z * vz;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    if (value < min || value > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                }
            }

            // Modulate by RGBC.
            for (int i = 0; i < 3; i++)
            {
                long mac = (long)((gte.Data[6] >> (i * 8)) & 0xFFu) * (short)gte.Data[9 + i] << 4;

                // Interpolate toward the far color with signed IR saturation.
                long difference = ((long)(int)gte.Control[21 + i] << 12) - mac;
                if (difference > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (difference < -0x80000000000L)
                    flags |= 1u << (27 - i);
                difference = (difference << 20) >> 20;
                int delta = unchecked((int)(difference >> shift));
                if (delta < -32768 || delta > 32767)
                    flags |= 1u << (24 - i);
                delta = Math.Clamp(delta, -32768, 32767);
                mac += (long)delta * (short)gte.Data[8];
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> 20;

                int value = unchecked((int)(mac >> shift));
                gte.Data[25 + i] = unchecked((uint)value);
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }

            // Push the RGB result and preserve the RGBC command byte.
            uint color = gte.Data[6] & 0xFF000000u;
            for (int i = 0; i < 3; i++)
            {
                int component = unchecked((int)gte.Data[25 + i]) >> 4;
                if (component < 0 || component > 255)
                    flags |= 1u << (21 - i);
                color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
            }
            gte.Data[20] = gte.Data[21];
            gte.Data[21] = gte.Data[22];
            gte.Data[22] = color;

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_NCDT(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            for (int vertex = 0; vertex < 3; vertex++)
            {
                // Transform the normal by the light matrix.
                {
                    long vx = (short)gte.Data[vertex * 2];
                    long vy = (short)(gte.Data[vertex * 2] >> 16);
                    long vz = (short)gte.Data[vertex * 2 + 1];

                    for (int i = 0; i < 3; i++)
                    {
                        int element = i * 3;
                        long x = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long y = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long z = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));

                        long mac = 0;
                        mac += x * vx;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += y * vy;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += z * vz;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        int value = unchecked((int)(mac >> shift));
                        gte.Data[25 + i] = unchecked((uint)value);
                        if (value < min || value > 32767)
                            flags |= 1u << (24 - i);
                        gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                    }
                }

                // Apply the light-color matrix and background color.
                {
                    long vx = (short)gte.Data[9];
                    long vy = (short)gte.Data[10];
                    long vz = (short)gte.Data[11];

                    for (int i = 0; i < 3; i++)
                    {
                        int element = i * 3;
                        long x = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long y = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long z = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));

                        long mac = (long)(int)gte.Control[13 + i] << 12;
                        mac += x * vx;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += y * vy;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += z * vz;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        int value = unchecked((int)(mac >> shift));
                        gte.Data[25 + i] = unchecked((uint)value);
                        if (value < min || value > 32767)
                            flags |= 1u << (24 - i);
                        gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                    }
                }

                // Modulate by RGBC.
                for (int i = 0; i < 3; i++)
                {
                    long mac = (long)((gte.Data[6] >> (i * 8)) & 0xFFu) * (short)gte.Data[9 + i] << 4;

                    // Interpolate toward the far color with signed IR saturation.
                    long difference = ((long)(int)gte.Control[21 + i] << 12) - mac;
                    if (difference > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (difference < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    difference = (difference << 20) >> 20;
                    int delta = unchecked((int)(difference >> shift));
                    if (delta < -32768 || delta > 32767)
                        flags |= 1u << (24 - i);
                    delta = Math.Clamp(delta, -32768, 32767);
                    mac += (long)delta * (short)gte.Data[8];
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    if (value < min || value > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                }

                // Push the RGB result and preserve the RGBC command byte.
                uint color = gte.Data[6] & 0xFF000000u;
                for (int i = 0; i < 3; i++)
                {
                    int component = unchecked((int)gte.Data[25 + i]) >> 4;
                    if (component < 0 || component > 255)
                        flags |= 1u << (21 - i);
                    color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
                }
                gte.Data[20] = gte.Data[21];
                gte.Data[21] = gte.Data[22];
                gte.Data[22] = color;
            }

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_NCLIP(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            long x0 = (short)gte.Data[12];
            long y0 = (short)(gte.Data[12] >> 16);
            long x1 = (short)gte.Data[13];
            long y1 = (short)(gte.Data[13] >> 16);
            long x2 = (short)gte.Data[14];
            long y2 = (short)(gte.Data[14] >> 16);
            long mac = x0 * (y1 - y2) + x1 * (y2 - y0) + x2 * (y0 - y1);
            gte.Data[24] = unchecked((uint)mac);
            gte.Control[31] = mac > int.MaxValue ? 0x80010000u : mac < int.MinValue ? 0x80008000u : 0;
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_NCS(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            // Transform the normal by the light matrix.
            {
                long vx = (short)gte.Data[0];
                long vy = (short)(gte.Data[0] >> 16);
                long vz = (short)gte.Data[1];

                for (int i = 0; i < 3; i++)
                {
                    int element = i * 3;
                    long x = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long y = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long z = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));

                    long mac = 0;
                    mac += x * vx;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += y * vy;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += z * vz;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    if (value < min || value > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                }
            }

            // Apply the light-color matrix and background color.
            {
                long vx = (short)gte.Data[9];
                long vy = (short)gte.Data[10];
                long vz = (short)gte.Data[11];

                for (int i = 0; i < 3; i++)
                {
                    int element = i * 3;
                    long x = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long y = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                    element++;
                    long z = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));

                    long mac = (long)(int)gte.Control[13 + i] << 12;
                    mac += x * vx;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += y * vy;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += z * vz;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    if (value < min || value > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                }
            }

            // Push the RGB result and preserve the RGBC command byte.
            uint color = gte.Data[6] & 0xFF000000u;
            for (int i = 0; i < 3; i++)
            {
                int component = unchecked((int)gte.Data[25 + i]) >> 4;
                if (component < 0 || component > 255)
                    flags |= 1u << (21 - i);
                color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
            }
            gte.Data[20] = gte.Data[21];
            gte.Data[21] = gte.Data[22];
            gte.Data[22] = color;

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_NCT(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            for (int vertex = 0; vertex < 3; vertex++)
            {
                // Transform the normal by the light matrix.
                {
                    long vx = (short)gte.Data[vertex * 2];
                    long vy = (short)(gte.Data[vertex * 2] >> 16);
                    long vz = (short)gte.Data[vertex * 2 + 1];

                    for (int i = 0; i < 3; i++)
                    {
                        int element = i * 3;
                        long x = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long y = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long z = (short)(gte.Control[8 + (element >> 1)] >> ((element & 1) * 16));

                        long mac = 0;
                        mac += x * vx;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += y * vy;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += z * vz;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        int value = unchecked((int)(mac >> shift));
                        gte.Data[25 + i] = unchecked((uint)value);
                        if (value < min || value > 32767)
                            flags |= 1u << (24 - i);
                        gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                    }
                }

                // Apply the light-color matrix and background color.
                {
                    long vx = (short)gte.Data[9];
                    long vy = (short)gte.Data[10];
                    long vz = (short)gte.Data[11];

                    for (int i = 0; i < 3; i++)
                    {
                        int element = i * 3;
                        long x = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long y = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));
                        element++;
                        long z = (short)(gte.Control[16 + (element >> 1)] >> ((element & 1) * 16));

                        long mac = (long)(int)gte.Control[13 + i] << 12;
                        mac += x * vx;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += y * vy;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += z * vz;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        int value = unchecked((int)(mac >> shift));
                        gte.Data[25 + i] = unchecked((uint)value);
                        if (value < min || value > 32767)
                            flags |= 1u << (24 - i);
                        gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                    }
                }

                // Push the RGB result and preserve the RGBC command byte.
                uint color = gte.Data[6] & 0xFF000000u;
                for (int i = 0; i < 3; i++)
                {
                    int component = unchecked((int)gte.Data[25 + i]) >> 4;
                    if (component < 0 || component > 255)
                        flags |= 1u << (21 - i);
                    color |= (uint)Math.Clamp(component, 0, 255) << (i * 8);
                }
                gte.Data[20] = gte.Data[21];
                gte.Data[21] = gte.Data[22];
                gte.Data[22] = color;
            }

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_OP(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            long* result = stackalloc long[3];
            long ir1 = (short)gte.Data[9];
            long ir2 = (short)gte.Data[10];
            long ir3 = (short)gte.Data[11];
            long d1 = (short)gte.Control[0];
            long d2 = (short)gte.Control[2];
            long d3 = (short)gte.Control[4];
            result[0] = d2 * ir3 - d3 * ir2;
            result[1] = d3 * ir1 - d1 * ir3;
            result[2] = d1 * ir2 - d2 * ir1;

            uint flags = 0;
            for (int i = 0; i < 3; i++)
            {
                long mac = result[i];
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> (20 + op.SF * 12);
                int value = unchecked((int)mac);
                gte.Data[25 + i] = unchecked((uint)value);
                int min = op.LM != 0 ? 0 : -32768;
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }
            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_RTPS(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            // Rotate and translate the vertex, retaining the unshifted Z result.
            long depth = 0;
            {
                long vx = (short)gte.Data[0];
                long vy = (short)(gte.Data[0] >> 16);
                long vz = (short)gte.Data[1];

                for (int i = 0; i < 3; i++)
                {
                    int element = i * 3;
                    long x = (short)(gte.Control[element >> 1] >> ((element & 1) * 16));
                    element++;
                    long y = (short)(gte.Control[element >> 1] >> ((element & 1) * 16));
                    element++;
                    long z = (short)(gte.Control[element >> 1] >> ((element & 1) * 16));

                    long mac = (long)(int)gte.Control[5 + i] << 12;
                    mac += x * vx;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += y * vy;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    mac += z * vz;
                    if (mac > 0x7FFFFFFFFFFL)
                        flags |= 1u << (30 - i);
                    if (mac < -0x80000000000L)
                        flags |= 1u << (27 - i);
                    mac = (mac << 20) >> 20;

                    int value = unchecked((int)(mac >> shift));
                    gte.Data[25 + i] = unchecked((uint)value);
                    int flagValue = i == 2 ? unchecked((int)(mac >> 12)) : value;
                    int flagMin = i == 2 ? -32768 : min;
                    if (flagValue < flagMin || flagValue > 32767)
                        flags |= 1u << (24 - i);
                    gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                    if (i == 2)
                        depth = mac >> 12;
                }
            }

            // Shift the depth FIFO and saturate the new depth.
            if (depth < 0 || depth > 65535)
                flags |= 1u << 18;
            uint sz = (uint)Math.Clamp(depth, 0, 65535);
            gte.Data[16] = gte.Data[17];
            gte.Data[17] = gte.Data[18];
            gte.Data[18] = gte.Data[19];
            gte.Data[19] = sz;

            // The hardware divider uses a reciprocal table and two refinement steps.
            uint h = (ushort)gte.Control[26];
            uint quotient;
            if (h >= sz * 2)
            {
                quotient = 0x1FFFF;
                flags |= 1u << 17;
            }
            else
            {
                int normalization = BitOperations.LeadingZeroCount(sz) - 16;
                uint numerator = h << normalization;
                uint divisor = sz << normalization;
                uint reciprocal = (uint)UNRTable[(divisor - 0x7FC0) >> 7] + 0x101u;
                divisor = (0x2000080u - divisor * reciprocal) >> 8;
                divisor = (0x80u + divisor * reciprocal) >> 8;
                quotient = (uint)Math.Min(0x1FFFFUL, ((ulong)numerator * divisor + 0x8000UL) >> 16);
            }

            // Perspective screen coordinates and screen FIFO.
            long screenX = (long)quotient * (short)gte.Data[9] + (int)gte.Control[24];
            long screenY = (long)quotient * (short)gte.Data[10] + (int)gte.Control[25];
            if (screenX > int.MaxValue || screenY > int.MaxValue)
                flags |= 1u << 16;
            if (screenX < int.MinValue || screenY < int.MinValue)
                flags |= 1u << 15;
            long sx = screenX >> 16;
            long sy = screenY >> 16;
            if (sx < -1024 || sx > 1023)
                flags |= 1u << 14;
            if (sy < -1024 || sy > 1023)
                flags |= 1u << 13;
            gte.Data[12] = gte.Data[13];
            gte.Data[13] = gte.Data[14];
            gte.Data[14] = unchecked((uint)(ushort)Math.Clamp(sx, -1024, 1023) | ((uint)(ushort)Math.Clamp(sy, -1024, 1023) << 16));

            // Depth-cue factor is calculated from the final projected vertex.
            long mac0 = (long)quotient * (short)gte.Control[27] + (int)gte.Control[28];
            if (mac0 > int.MaxValue)
                flags |= 1u << 16;
            if (mac0 < int.MinValue)
                flags |= 1u << 15;
            gte.Data[24] = unchecked((uint)mac0);
            long ir0 = mac0 >> 12;
            if (ir0 < 0 || ir0 > 4096)
                flags |= 1u << 12;
            gte.Data[8] = (uint)Math.Clamp(ir0, 0, 4096);

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_RTPT(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            uint flags = 0;
            int shift = op.SF * 12;
            int min = op.LM != 0 ? 0 : -32768;

            for (int vertex = 0; vertex < 3; vertex++)
            {
                // Rotate and translate the vertex, retaining the unshifted Z result.
                long depth = 0;
                {
                    long vx = (short)gte.Data[vertex * 2];
                    long vy = (short)(gte.Data[vertex * 2] >> 16);
                    long vz = (short)gte.Data[vertex * 2 + 1];

                    for (int i = 0; i < 3; i++)
                    {
                        int element = i * 3;
                        long x = (short)(gte.Control[element >> 1] >> ((element & 1) * 16));
                        element++;
                        long y = (short)(gte.Control[element >> 1] >> ((element & 1) * 16));
                        element++;
                        long z = (short)(gte.Control[element >> 1] >> ((element & 1) * 16));

                        long mac = (long)(int)gte.Control[5 + i] << 12;
                        mac += x * vx;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += y * vy;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        mac += z * vz;
                        if (mac > 0x7FFFFFFFFFFL)
                            flags |= 1u << (30 - i);
                        if (mac < -0x80000000000L)
                            flags |= 1u << (27 - i);
                        mac = (mac << 20) >> 20;

                        int value = unchecked((int)(mac >> shift));
                        gte.Data[25 + i] = unchecked((uint)value);
                        int flagValue = i == 2 ? unchecked((int)(mac >> 12)) : value;
                        int flagMin = i == 2 ? -32768 : min;
                        if (flagValue < flagMin || flagValue > 32767)
                            flags |= 1u << (24 - i);
                        gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
                        if (i == 2)
                            depth = mac >> 12;
                    }
                }

                // Shift the depth FIFO and saturate the new depth.
                if (depth < 0 || depth > 65535)
                    flags |= 1u << 18;
                uint sz = (uint)Math.Clamp(depth, 0, 65535);
                gte.Data[16] = gte.Data[17];
                gte.Data[17] = gte.Data[18];
                gte.Data[18] = gte.Data[19];
                gte.Data[19] = sz;

                // The hardware divider uses a reciprocal table and two refinement steps.
                uint h = (ushort)gte.Control[26];
                uint quotient;
                if (h >= sz * 2)
                {
                    quotient = 0x1FFFF;
                    flags |= 1u << 17;
                }
                else
                {
                    int normalization = BitOperations.LeadingZeroCount(sz) - 16;
                    uint numerator = h << normalization;
                    uint divisor = sz << normalization;
                    uint reciprocal = (uint)UNRTable[(divisor - 0x7FC0) >> 7] + 0x101u;
                    divisor = (0x2000080u - divisor * reciprocal) >> 8;
                    divisor = (0x80u + divisor * reciprocal) >> 8;
                    quotient = (uint)Math.Min(0x1FFFFUL, ((ulong)numerator * divisor + 0x8000UL) >> 16);
                }

                // Perspective screen coordinates and screen FIFO.
                long screenX = (long)quotient * (short)gte.Data[9] + (int)gte.Control[24];
                long screenY = (long)quotient * (short)gte.Data[10] + (int)gte.Control[25];
                if (screenX > int.MaxValue || screenY > int.MaxValue)
                    flags |= 1u << 16;
                if (screenX < int.MinValue || screenY < int.MinValue)
                    flags |= 1u << 15;
                long sx = screenX >> 16;
                long sy = screenY >> 16;
                if (sx < -1024 || sx > 1023)
                    flags |= 1u << 14;
                if (sy < -1024 || sy > 1023)
                    flags |= 1u << 13;
                gte.Data[12] = gte.Data[13];
                gte.Data[13] = gte.Data[14];
                gte.Data[14] = unchecked((uint)(ushort)Math.Clamp(sx, -1024, 1023) | ((uint)(ushort)Math.Clamp(sy, -1024, 1023) << 16));

                if (vertex == 2)
                {
                    // Depth-cue factor is calculated from the final projected vertex.
                    long mac0 = (long)quotient * (short)gte.Control[27] + (int)gte.Control[28];
                    if (mac0 > int.MaxValue)
                        flags |= 1u << 16;
                    if (mac0 < int.MinValue)
                        flags |= 1u << 15;
                    gte.Data[24] = unchecked((uint)mac0);
                    long ir0 = mac0 >> 12;
                    if (ir0 < 0 || ir0 > 4096)
                        flags |= 1u << 12;
                    gte.Data[8] = (uint)Math.Clamp(ir0, 0, 4096);
                }
            }

            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_SQR(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            long* result = stackalloc long[3];
            long ir1 = (short)gte.Data[9];
            long ir2 = (short)gte.Data[10];
            long ir3 = (short)gte.Data[11];
            result[0] = ir1 * ir1;
            result[1] = ir2 * ir2;
            result[2] = ir3 * ir3;

            uint flags = 0;
            for (int i = 0; i < 3; i++)
            {
                long mac = result[i];
                if (mac > 0x7FFFFFFFFFFL)
                    flags |= 1u << (30 - i);
                if (mac < -0x80000000000L)
                    flags |= 1u << (27 - i);
                mac = (mac << 20) >> (20 + op.SF * 12);
                int value = unchecked((int)mac);
                gte.Data[25 + i] = unchecked((uint)value);
                int min = op.LM != 0 ? 0 : -32768;
                if (value < min || value > 32767)
                    flags |= 1u << (24 - i);
                gte.Data[9 + i] = unchecked((uint)Math.Clamp(value, min, 32767));
            }
            gte.Control[31] = flags | ((flags & 0x7F87E000) != 0 ? 0x80000000u : 0);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int _ASM_SWC2(Processor cpu, GTE gte, ref ICacheEntry op)
        {
            return cpu.tlb.TLB_Write(cpu, unchecked(cpu.GPr[op.Rs].u32 + (uint)(short)op.Immediate), op.Rt, 32, true);
        }

    }
}
