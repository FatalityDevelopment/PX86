using PX86;
namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        // ==================================================================================
        //  Write-through guest GPR cache (chain mode).
        //
        //  Two callee-saved host registers hold the low 64 bits of recently written guest
        //  GPRs. Every write still goes to the GPR bank first, so the bank is always
        //  authoritative: exits, exceptions, hardware handlers, the interpreter and every
        //  instruction that does not know about the cache read correct memory. The cache
        //  only replaces bank LOADS with register reads.
        //
        //  A mapping is trusted only from the cache-aware instruction that left it to the
        //  very next instruction on an unbroken path (GprCacheProducer); X86InstructionSet
        //  discards it otherwise, and the builder discards it at every label, control
        //  transfer and tail clone. A cache-aware instruction that replaced a destination
        //  other than through Write64/WriteImm (loads, partial or 128-bit writes) has that
        //  destination dropped afterwards, so a mapping can never outlive its bank value.
        //
        //  R12 and RDI are callee-saved: hardware footers, native handlers, the VU chains
        //  and managed code all preserve them. The chain links do not read RDI; they take
        //  the ICache base from RuntimeState.
        // ==================================================================================
        internal static class GprCache
        {
            internal static readonly X64Reg[] Hosts = { X64Reg.R12, X64Reg.RDI };

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int Find(X64RegPlan p, int guest)
            {
                if (guest == 0 || p.CompileMode != X86CompileMode.Chain)
                    return -1;
                int[] g = p.GprCacheGuest;
                for (int i = 0; i < g.Length; i++)
                    if (g[i] == guest)
                        return i;
                return -1;
            }

            // The host register index currently holding the guest, or -1.
            internal static int HostIndexOf(X64RegPlan p, int guest) => Find(p, guest);

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Clear(X64RegPlan p)
            {
                int[] g = p.GprCacheGuest;
                for (int i = 0; i < g.Length; i++)
                    g[i] = -1;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Drop(X64RegPlan p, uint guestMask)
            {
                int[] g = p.GprCacheGuest;
                for (int i = 0; i < g.Length; i++)
                    if (g[i] > 0 && (guestMask & (1u << g[i])) != 0)
                        g[i] = -1;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int Allocate(X64RegPlan p, int guest)
            {
                int slot = Find(p, guest);
                if (slot >= 0)
                    return slot;
                int[] g = p.GprCacheGuest;
                for (int i = 0; i < g.Length; i++)
                    if (g[i] < 0)
                    {
                        g[i] = guest;
                        return i;
                    }
                // Both host slots are full. Evict a value with no upcoming read, or
                // one whose next read lies beyond the nearby window, before displacing
                // a value that is about to be consumed. The GPR bank is authoritative,
                // so replacement needs no spill and changes no guest-visible state.
                slot = p.GprCacheVictim;
                for (int i = 0; i < g.Length; i++)
                {
                    if ((p.GprCacheWantMask & (1u << g[i])) == 0)
                    {
                        slot = i;
                        break;
                    }
                }
                if ((p.GprCacheWantMask & (1u << g[slot])) != 0)
                {
                    for (int i = 0; i < g.Length; i++)
                    {
                        if ((p.GprCacheNearMask & (1u << g[i])) == 0)
                        {
                            slot = i;
                            break;
                        }
                    }
                }
                p.GprCacheVictim = (slot + 1) % g.Length;
                g[slot] = guest;
                return slot;
            }

            // The slot Allocate(p, guest) would give an uncached guest right now, without
            // assigning it (the same choice, made from the same state).
            internal static int PeekAllocate(X64RegPlan p, int guest)
            {
                int[] g = p.GprCacheGuest;
                for (int i = 0; i < g.Length; i++)
                    if (g[i] < 0)
                        return i;
                int slot = p.GprCacheVictim;
                for (int i = 0; i < g.Length; i++)
                {
                    if ((p.GprCacheWantMask & (1u << g[i])) == 0)
                    {
                        slot = i;
                        break;
                    }
                }
                if ((p.GprCacheWantMask & (1u << g[slot])) != 0)
                {
                    for (int i = 0; i < g.Length; i++)
                    {
                        if ((p.GprCacheNearMask & (1u << g[i])) == 0)
                        {
                            slot = i;
                            break;
                        }
                    }
                }
                return slot;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Read64(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0)
                {
                    if (dst != Hosts[s]) x.MovReg64Reg64(dst, Hosts[s]);
                }
                else x.Mov64(dst, p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Read32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0)
                {
                    // dst is the guest's own host register only for an in-place ALU
                    // operation, whose next step is a 32-bit operation or a sign extension
                    // of the low half: neither reads the upper half the copy would clear.
                    if (dst != Hosts[s]) x.MovReg32Reg32(dst, Hosts[s]);
                }
                else x.Mov32(dst, p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            // dst = low 32 bits of guest + imm (an effective address): one LEA from the host
            // register when the guest is cached, else the bank load and an ADD.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void ReadAddress32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest, int imm)
            {
                if (imm != 0)
                    KeepRead(x, p, guest);
                int s = Find(p, guest);
                if (s >= 0 && imm != 0)
                {
                    x.Lea32(dst, Hosts[s], imm);
                    return;
                }
                Read32(x, p, dst, guest);
                if (imm != 0)
                    x.Add32Imm(dst, imm);
            }

            // Loads a guest that is read again into a host register nothing ahead wants, in
            // place of a load into a scratch register. Emit it only where every path that
            // comes back to the instruction's end has passed it.
            internal static void KeepRead(X64Emitter x, X64RegPlan p, int guest)
            {
                if (guest == 0 || p.CompileMode != X86CompileMode.Chain ||
                    (p.GprCacheWantMask & (1u << guest)) == 0 || Find(p, guest) >= 0)
                    return;
                int[] g = p.GprCacheGuest;
                int slot = -1;
                for (int i = 0; i < g.Length && slot < 0; i++)
                    if (g[i] < 0)
                        slot = i;
                for (int i = 0; i < g.Length && slot < 0; i++)
                    if ((p.GprCacheWantMask & (1u << g[i])) == 0)
                        slot = i;
                if (slot < 0)
                    return;
                g[slot] = guest;
                x.Mov64(Hosts[slot], p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            // The guest's host register, or scratch after loading it from the bank.
            internal static X64Reg Operand64(X64Emitter x, X64RegPlan p, X64Reg scratch, int guest)
            {
                KeepRead(x, p, guest);
                int s = Find(p, guest);
                if (s >= 0)
                    return Hosts[s];
                x.Mov64(scratch, p.GPrBase, X64RegPlan.GprOffset(guest));
                return scratch;
            }

            // ZF = both guests' 64-bit values are equal.
            internal static void CmpEqual64(X64Emitter x, X64RegPlan p, X64Reg scratch, int a, int b)
            {
                int held = Find(p, b);
                if (held >= 0 && Find(p, a) < 0)
                    x.CmpMem64Reg(p.GPrBase, X64RegPlan.GprOffset(a), Hosts[held]);
                else
                    Cmp64(x, p, Operand64(x, p, scratch, a), b);
            }

            // The host register holding the guest, or RAX after loading it from the bank
            // (a store's source needs no copy when it is cached).
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static X64Reg Source64(X64Emitter x, X64RegPlan p, int guest, bool wide)
            {
                int s = Find(p, guest);
                if (s >= 0)
                    return Hosts[s];
                if (wide) x.Mov64(X64Reg.RAX, p.GPrBase, X64RegPlan.GprOffset(guest));
                else x.Mov32(X64Reg.RAX, p.GPrBase, X64RegPlan.GprOffset(guest));
                return X64Reg.RAX;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void ReadSx32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0) x.Movsxd32To64(dst, Hosts[s]);
                else x.Movsxd64FromMem32(dst, p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Add32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0) x.Add32RegReg(dst, Hosts[s]);
                else x.Add32(dst, p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Sub32(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0) x.Sub32RegReg(dst, Hosts[s]);
                else x.Sub32(dst, p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Add64(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0) x.Add64RegReg(dst, Hosts[s]);
                else x.Add64(dst, p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Sub64(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0) x.Sub64RegReg(dst, Hosts[s]);
                else x.Sub64(dst, p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void And64(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0) x.And64RegReg(dst, Hosts[s]);
                else x.And64(dst, p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Or64(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0) x.Or64RegReg(dst, Hosts[s]);
                else x.Or64(dst, p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Xor64(X64Emitter x, X64RegPlan p, X64Reg dst, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0) x.Xor64RegReg(dst, Hosts[s]);
                else x.Xor64(dst, p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Cmp64(X64Emitter x, X64RegPlan p, X64Reg left, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0) x.Cmp64RegReg(left, Hosts[s]);
                else x.Cmp64(left, p.GPrBase, X64RegPlan.GprOffset(guest));
            }

            // Flags of the guest's 64-bit value against zero, in place: test of the host
            // register, or a compare of the bank slot. ZF/SF set as by cmp value,0, with
            // CF/OF clear, so je/jne/jl/jge/jg/jle read them the same way.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void CmpZero64(X64Emitter x, X64RegPlan p, int guest)
            {
                int s = Find(p, guest);
                if (s >= 0) x.Test64RegReg(Hosts[s], Hosts[s]);
                else x.CmpMem64Imm8(p.GPrBase, X64RegPlan.GprOffset(guest), 0);
            }

            // The register a writer should produce the guest's new 64-bit value in: the
            // guest's host register when something ahead reads it (allocated now, so the
            // value lands there directly), RAX otherwise. Pass the result to Write64.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static X64Reg TargetFor(X64RegPlan p, int guest)
            {
                if (guest == 0 || p.CompileMode != X86CompileMode.Chain ||
                    (p.GprCacheWantMask & (1u << guest)) == 0)
                    return X64Reg.RAX;
                return Hosts[Allocate(p, guest)];
            }

            // Bank store, then the same value into the guest's host register (no copy when
            // the value was produced in that register, see TargetFor).
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Write64(X64Emitter x, X64RegPlan p, int guest, X64Reg src)
            {
                x.MovMem64(p.GPrBase, X64RegPlan.GprOffset(guest), src);
                if (guest == 0 || p.CompileMode != X86CompileMode.Chain)
                    return;
                p.GprCacheWrittenMask |= 1u << guest;
                if ((p.GprCacheWantMask & (1u << guest)) == 0)
                {
                    // Nothing ahead reads it: no host copy, and any old one is now stale.
                    Drop(p, 1u << guest);
                    return;
                }
                X64Reg host = Hosts[Allocate(p, guest)];
                if (host != src)
                    x.MovReg64Reg64(host, src);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void WriteImm(X64Emitter x, X64RegPlan p, int guest, int imm)
            {
                x.MovMem64Imm32(p.GPrBase, X64RegPlan.GprOffset(guest), imm);
                if (guest == 0 || p.CompileMode != X86CompileMode.Chain)
                    return;
                p.GprCacheWrittenMask |= 1u << guest;
                if ((p.GprCacheWantMask & (1u << guest)) == 0)
                {
                    Drop(p, 1u << guest);
                    return;
                }
                x.MovReg64Imm32(Hosts[Allocate(p, guest)], imm);
            }
        }
    }
}
