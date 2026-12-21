#nullable disable
namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        // ==================================================================================
        //  Write-through guest GPR cache.
        //
        //  Two callee-saved host registers hold recently written guest GPRs. Every write still
        //  goes to the register bank first, so the bank is always authoritative: exits,
        //  exceptions, hardware handlers, the interpreter and every instruction that does not
        //  know about the cache read correct memory. The cache only replaces bank LOADS with
        //  register reads.
        //
        //  A mapping is trusted only from the instruction that left it to the very next
        //  instruction on an unbroken path (GprCacheProducer); X86InstructionSet discards it
        //  otherwise, and the builder discards it at every label and control transfer. An
        //  instruction that replaced a register other than through Write32/WriteImm has that
        //  register dropped afterwards, so a mapping can never outlive its bank value.
        // ==================================================================================
        internal static class GprCache
        {
            internal static readonly X64Reg[] Hosts = { X64Reg.R12, X64Reg.RDI };

            internal static int HostIndexOf(X64RegPlan p, int guest)
            {
                int[] g = p.GprCacheGuest;
                return g[0] == guest ? 0 : g[1] == guest ? 1 : -1;
            }

            internal static void Clear(X64RegPlan p) => p.GprCacheGuest[0] = p.GprCacheGuest[1] = -1;

            internal static void Drop(X64RegPlan p, uint guestMask)
            {
                int[] g = p.GprCacheGuest;
                for (int i = 0; i < g.Length; i++)
                    if (g[i] >= 0 && (guestMask & (1u << g[i])) != 0)
                        g[i] = -1;
            }

            private static int Allocate(X64RegPlan p, int guest)
            {
                int slot = HostIndexOf(p, guest);
                if (slot >= 0)
                    return slot;
                int[] g = p.GprCacheGuest;
                slot = -1;
                for (int i = 0; i < g.Length && slot < 0; i++)
                    if (g[i] < 0)
                        slot = i;
                // Both host slots are full. Evict a value with no upcoming read, or one whose
                // next read lies beyond the nearby window, before displacing a value that is
                // about to be consumed. The bank is authoritative, so replacement needs no spill.
                for (int i = 0; i < g.Length && slot < 0; i++)
                    if ((p.GprCacheWantMask & (1u << g[i])) == 0)
                        slot = i;
                for (int i = 0; i < g.Length && slot < 0; i++)
                    if ((p.GprCacheNearMask & (1u << g[i])) == 0)
                        slot = i;
                if (slot < 0)
                {
                    slot = p.GprCacheVictim;
                    p.GprCacheVictim = slot ^ 1;
                }
                g[slot] = guest;
                return slot;
            }

            private static bool Wanted(X64RegPlan p, int guest) => (p.GprCacheWantMask & (1u << guest)) != 0;

            internal static void Read32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = HostIndexOf(p, guest);
                if (s < 0) x.Mov32(dst, X64RegPlan.Bank, X64RegPlan.RegOffset(guest));
                else if (dst != Hosts[s]) x.MovReg32Reg32(dst, Hosts[s]);
            }

            // The host register holding the guest, or scratch after loading it from the bank.
            internal static X64Reg Source32(X64Emitter x, X64RegPlan p, int guest, X64Reg scratch)
            {
                int s = HostIndexOf(p, guest);
                if (s >= 0)
                    return Hosts[s];
                x.Mov32(scratch, X64RegPlan.Bank, X64RegPlan.RegOffset(guest));
                return scratch;
            }

            // dst = guest + imm (an effective address).
            internal static void ReadAddress32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest, int imm)
            {
                int s = HostIndexOf(p, guest);
                if (s >= 0 && imm != 0)
                {
                    x.Lea32(dst, Hosts[s], imm);
                    return;
                }
                Read32(x, p, dst, guest);
                if (imm != 0)
                    x.Add32Imm(dst, imm);
            }

            internal static void Add32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = HostIndexOf(p, guest);
                if (s >= 0) x.Add32RegReg(dst, Hosts[s]);
                else x.Add32(dst, X64RegPlan.Bank, X64RegPlan.RegOffset(guest));
            }

            internal static void Sub32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = HostIndexOf(p, guest);
                if (s >= 0) x.Sub32RegReg(dst, Hosts[s]);
                else x.Sub32(dst, X64RegPlan.Bank, X64RegPlan.RegOffset(guest));
            }

            internal static void And32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = HostIndexOf(p, guest);
                if (s >= 0) x.And32RegReg(dst, Hosts[s]);
                else x.And32(dst, X64RegPlan.Bank, X64RegPlan.RegOffset(guest));
            }

            internal static void Or32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = HostIndexOf(p, guest);
                if (s >= 0) x.Or32RegReg(dst, Hosts[s]);
                else x.Or32(dst, X64RegPlan.Bank, X64RegPlan.RegOffset(guest));
            }

            internal static void Xor32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = HostIndexOf(p, guest);
                if (s >= 0) x.Xor32RegReg(dst, Hosts[s]);
                else x.Xor32(dst, X64RegPlan.Bank, X64RegPlan.RegOffset(guest));
            }

            internal static void Adc32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = HostIndexOf(p, guest);
                if (s >= 0) x.Adc32RegReg(dst, Hosts[s]);
                else x.Adc32(dst, X64RegPlan.Bank, X64RegPlan.RegOffset(guest));
            }

            internal static void Sbb32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = HostIndexOf(p, guest);
                if (s >= 0) x.Sbb32RegReg(dst, Hosts[s]);
                else x.Sbb32(dst, X64RegPlan.Bank, X64RegPlan.RegOffset(guest));
            }

            // Flags of left - right, both guests.
            internal static void Cmp32(X64Emitter x, X64RegPlan p, int left, int right)
            {
                X64Reg l = Source32(x, p, left, X64Reg.RAX);
                int s = HostIndexOf(p, right);
                if (s >= 0) x.Cmp32RegReg(l, Hosts[s]);
                else x.Cmp32(l, X64RegPlan.Bank, X64RegPlan.RegOffset(right));
            }

            // Flags of the guest's value against imm.
            internal static void Cmp32Imm(X64Emitter x, X64RegPlan p, int guest, int imm)
            {
                int s = HostIndexOf(p, guest);
                if (s < 0)
                {
                    if (imm >= -128 && imm <= 127) x.CmpMem32Imm8(X64RegPlan.Bank, X64RegPlan.RegOffset(guest), (sbyte)imm);
                    else x.CmpMem32Imm32(X64RegPlan.Bank, X64RegPlan.RegOffset(guest), imm);
                }
                else if (imm == 0) x.Test32RegReg(Hosts[s], Hosts[s]);
                else x.Cmp32Imm(Hosts[s], imm);
            }

            // The register a writer should produce the guest's new value in: the guest's host
            // register when something ahead reads it (allocated now, so the value lands there
            // directly), scratch otherwise. Pass the result to Write32.
            internal static X64Reg TargetFor(X64RegPlan p, int guest, X64Reg scratch = X64Reg.RAX) =>
                Wanted(p, guest) ? Hosts[Allocate(p, guest)] : scratch;

            // The guest's current value in a register that may be modified in place and passed
            // to Write32.
            internal static X64Reg Modify(X64Emitter x, X64RegPlan p, int guest)
            {
                int s = HostIndexOf(p, guest);
                if (s >= 0)
                    return Hosts[s];
                X64Reg target = TargetFor(p, guest);
                x.Mov32(target, X64RegPlan.Bank, X64RegPlan.RegOffset(guest));
                return target;
            }

            // Nothing holds the guest and nothing ahead reads it: its bank slot is the place to
            // operate on.
            internal static bool InBank(X64RegPlan p, int guest) => HostIndexOf(p, guest) < 0 && !Wanted(p, guest);

            // Bank store, then the same value into the guest's host register (no copy when the
            // value was produced in that register, see TargetFor). Writes no host flags.
            internal static void Write32(X64Emitter x, X64RegPlan p, int guest, X64Reg src)
            {
                x.MovMem32(X64RegPlan.Bank, X64RegPlan.RegOffset(guest), src);
                p.GprCacheWrittenMask |= 1u << guest;
                if (!Wanted(p, guest))
                {
                    // Nothing ahead reads it: no host copy, and any old one is now stale.
                    Drop(p, 1u << guest);
                    return;
                }
                X64Reg host = Hosts[Allocate(p, guest)];
                if (host != src)
                    x.MovReg32Reg32(host, src);
            }

            internal static void WriteImm(X64Emitter x, X64RegPlan p, int guest, int imm)
            {
                x.MovMem32Imm32(X64RegPlan.Bank, X64RegPlan.RegOffset(guest), imm);
                p.GprCacheWrittenMask |= 1u << guest;
                if (!Wanted(p, guest))
                {
                    Drop(p, 1u << guest);
                    return;
                }
                x.MovReg32Imm32(Hosts[Allocate(p, guest)], imm);
            }
        }
    }
}
