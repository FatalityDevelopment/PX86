using RSPAssembly = PX86.RSP;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
        private static void _ASM_MFC2(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            int element = (int)((c.Raw32 >> 7) & 15);
            int register = c.Rd << 3;
            ushort first = r.vector[register + (element >> 1)];
            byte high = (byte)((element & 1) == 0 ? first >> 8 : first);
            int nextElement = (element + 1) & 15;
            ushort second = r.vector[register + (nextElement >> 1)];
            byte low = (byte)((nextElement & 1) == 0 ? second >> 8 : second);
            r.gpr[c.Rt] = unchecked((uint)(short)((high << 8) | low));
        }

        private static void _ASM_MTC2(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            int element = (int)((c.Raw32 >> 7) & 15);
            int register = c.Rd << 3;
            int lane = register + (element >> 1);
            uint value = r.gpr[c.Rt];
            ushort original = r.vector[lane];
            r.vector[lane] = (ushort)((element & 1) == 0
                ? (original & 0x00ff) | ((value >> 8) << 8)
                : (original & 0xff00) | ((value >> 8) & 0xff));

            if (element < 15)
            {
                lane = register + ((element + 1) >> 1);
                original = r.vector[lane];
                r.vector[lane] = (ushort)(((element + 1) & 1) == 0
                    ? (original & 0x00ff) | ((value & 0xff) << 8)
                    : (original & 0xff00) | (value & 0xff));
            }
        }

        private static void _ASM_CFC2(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint value = (c.Rd & 3) switch
            {
                0 => unchecked((uint)(short)r.State->Vco),
                1 => unchecked((uint)(short)r.State->Vcc),
                2 => r.State->Vce,
                _ => 0u
            };
            r.gpr[c.Rt] = value;
        }

        private static void _ASM_CTC2(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            switch (c.Rd & 3)
            {
                case 0: r.State->Vco = (ushort)r.gpr[c.Rt]; break;
                case 1: r.State->Vcc = (ushort)r.gpr[c.Rt]; break;
                case 2: r.State->Vce = (byte)r.gpr[c.Rt]; break;
            }
        }
    }
}
