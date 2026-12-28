using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        // XMM6..XMM13 hold copies of FPRs on straight-line paths. The bank stays written
        // through, so exits, handlers and out-of-line code only ever read the bank.
        internal const int HostFprs = 8, FirstHostFpr = 6;
        private readonly sbyte[] fprHost = new sbyte[32];
        private readonly sbyte[] hostFpr = new sbyte[HostFprs];
        private uint fprPair, fprFresh;
        private int nextHostFpr;
        // FPRs a later instruction of this path reads before they are written.
        internal uint FprReadLater;

        private void ForgetHostFprs()
        {
            System.Array.Fill(fprHost, (sbyte)-1);
            System.Array.Fill(hostFpr, (sbyte)-1);
            fprPair = fprFresh = 0;
        }
        private void ForgetHostFpr(int fpr)
        {
            if (fprHost[fpr] < 0) return;
            hostFpr[fprHost[fpr] - FirstHostFpr] = -1;
            fprHost[fpr] = -1;
        }
        // After an instruction: copies of what it wrote are stale unless it renewed them.
        private void SettleHostFprs(uint writes)
        {
            for (uint stale = writes & ~fprFresh; stale != 0; stale &= stale - 1)
                ForgetHostFpr(System.Numerics.BitOperations.TrailingZeroCount(stale));
            fprFresh = 0;
        }

        private int TakeHostFpr(int fpr, bool pair)
        {
            if ((FprReadLater & (1u << fpr)) == 0) return -1;
            int host = fprHost[fpr];
            if (host < 0)
            {
                int slot = System.Array.IndexOf(hostFpr, (sbyte)-1);
                for (int i = 0; slot < 0 && i < HostFprs; i++)
                    if ((FprReadLater & (1u << hostFpr[i])) == 0) slot = i;
                if (slot < 0) { slot = nextHostFpr; nextHostFpr = (nextHostFpr + 1) % HostFprs; }
                if (hostFpr[slot] >= 0) { fprFresh &= ~(1u << hostFpr[slot]); ForgetHostFpr(hostFpr[slot]); }
                hostFpr[slot] = (sbyte)fpr;
                host = slot + FirstHostFpr;
                fprHost[fpr] = (sbyte)host;
            }
            if (pair) fprPair |= 1u << fpr; else fprPair &= ~(1u << fpr);
            fprFresh |= 1u << fpr;
            return host;
        }
        // Copies the value just stored to the bank. pair: both lanes of the register are the FPR's.
        private int KeepFpr(int xmm, int fpr, bool pair)
        {
            int host = TakeHostFpr(fpr, pair);
            if (host >= 0) EmitMovaps(host, xmm);
            return host;
        }
        private int KeepFprRax(int fpr)
        {
            int host = TakeHostFpr(fpr, false);
            if (host >= 0) Bytes(0x66, host >= 8 ? (byte)0x4c : (byte)0x48, 0x0f, 0x6e, (byte)(0xc0 | (host & 7) << 3)); // movq host,rax
            return host;
        }
        private void EmitMovaps(int to, int from)
        {
            if (to >= 8 || from >= 8) Byte((byte)(0x40 | (to >= 8 ? 4 : 0) | (from >= 8 ? 1 : 0)));
            Bytes(0x0f, 0x28, (byte)(0xc0 | (to & 7) << 3 | from & 7));
        }
        private void ReloadHostFpr(int host, int fpr)
        {
            if (host < 0) return;
            if (host >= 8) Byte(0x44);
            Bytes(0x0f, 0x10, (byte)(0x81 | (host & 7) << 3)); Dword(128 + fpr * 16); // movups host,[FPR]
        }
        // The copies this instruction made, for the end of its slow path: one byte (FPR + 1) per register.
        private ulong FreshHostFprs()
        {
            ulong kept = 0;
            for (int i = 0; i < HostFprs; i++)
                if (hostFpr[i] >= 0 && (fprFresh & (1u << hostFpr[i])) != 0) kept |= (ulong)(hostFpr[i] + 1) << (i * 8);
            return kept;
        }
        private void ReloadHostFprs(ulong kept)
        {
            for (int i = 0; i < HostFprs; i++)
                if ((byte)(kept >> (i * 8)) != 0) ReloadHostFpr(i + FirstHostFpr, (byte)(kept >> (i * 8)) - 1);
        }

        private int HostOf(int fpr, bool pair) =>
            fprHost[fpr] >= 0 && (!pair || (fprPair & (1u << fpr)) != 0) ? fprHost[fpr] : -1;

        private void LoadFprPair(int xmm, int fpr)
        {
            int host = HostOf(fpr, true);
            if (host >= 0) { EmitMovaps(xmm, host); return; }
            Bytes(0x66, 0x0f, 0x10, (byte)(0x81 | xmm << 3)); Dword(128 + fpr * 16); // movupd xmm,[FPR]
        }
        // prefix 0F opcode xmm, ps0 of the FPR.
        private void EmitFprOperand(byte prefix, byte opcode, int xmm, int fpr)
        {
            int host = HostOf(fpr, false);
            Byte(prefix);
            if (host >= 8) Byte(0x41);
            Bytes(0x0f, opcode);
            if (host >= 0) Byte((byte)(0xc0 | xmm << 3 | host & 7));
            else { Byte((byte)(0x81 | xmm << 3)); Dword(128 + fpr * 16); }
        }
        // VEX.66.0F opcode xmm0,xmm0,FPR (both lanes).
        private void EmitVexFprPair(byte opcode, int fpr)
        {
            int host = HostOf(fpr, true);
            if (host >= 8) Bytes(0xc4, 0xc1, 0x79, opcode, (byte)(0xc0 | host & 7));
            else if (host >= 0) Bytes(0xc5, 0xf9, opcode, (byte)(0xc0 | host));
            else { Bytes(0xc5, 0xf9, opcode, 0x81); Dword(128 + fpr * 16); }
        }
        // vfmadd231sd/pd target,xmm1,FPR.
        private void EmitFmaFpr(byte opcode, int target, int fpr, bool pair)
        {
            int host = HostOf(fpr, pair);
            Bytes(0xc4, host >= 8 ? (byte)0xc2 : (byte)0xe2, 0xf1, opcode);
            if (host >= 0) Byte((byte)(0xc0 | target << 3 | host & 7));
            else { Byte((byte)(0x81 | target << 3)); Dword(128 + fpr * 16); }
        }
        private void EmitSlowStubReload(ulong metadata, int continuation, int handler, int host, int fpr)
        {
            if (host < 0) { EmitSlowStub(metadata, continuation, handler); return; }
            EmitSlowStub(metadata, length + 12, handler);
            ReloadHostFpr(host, fpr);
            Patch(LongJump(), continuation);
        }
    }
}
