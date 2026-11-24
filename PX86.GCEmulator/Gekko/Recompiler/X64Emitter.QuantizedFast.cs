using System.Collections.Generic;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        // PSQ_L/PSQ_ST with a float-typed GQR: one translation for both lanes,
        // one 8-byte access and one packed conversion (cvtps2pd/cvtpd2ps are
        // the per-lane cvtss2sd/cvtsd2ss of the generic transfer). Returns the
        // edges that must take the generic transfer instead.
        private (List<int> Fails, List<int> LaneFails) EmitQuantizedFloatFast(ref Assembly.ICacheEntry op, bool store, bool indexed,
            bool update, bool one, int gqr)
        {
            List<int> fails = new(), laneFails = new();
            EmitEffectiveAddress(op.Ra, op.Rb, (short)(op.Immediate << 4) >> 4, indexed);
            // GQR ST_TYPE (bits 0-2) / LD_TYPE (bits 16-18) must be float.
            Bytes(0xf7, 0x81); Dword((160 + 912 + gqr) * 4); Dword(store ? 7 : 0x70000);
            fails.Add(Near(0x85));
            Bytes(0xf7, 0xc2); Dword(3);                       // 4-byte lanes
            fails.Add(Near(0x85));
            if (!one)
            {
                Bytes(0x89, 0xd0);                             // mov eax,edx
                if (store)
                {
                    // 8 bytes within one 32-byte reservation line (and page).
                    Bytes(0x83, 0xe0, 31);
                    Bytes(0x83, 0xf8, 28);
                }
                else
                {
                    Bytes(0x25); Dword(0xfff);
                    Bytes(0x3d); Dword(0xffc);
                }
                fails.Add(Near(0x84));
            }
            if (update) Bytes(0x41, 0x89, 0xd0);               // mov r8d,edx
            byte mapSib = store ? (byte)0x0e : (byte)0x0d;
            Bytes(0x41, 0x89, 0xd1);                           // mov r9d,edx
            Bytes(0x41, 0xc1, 0xe9, 0x0c);
            Bytes(0x49, 0xc1, 0xe1, 0x05);                     // r9 = page * sizeof(MapEntry)
            Bytes(0x4f, 0x8b, 0x54, mapSib, 0x0c);             // mov r10,[map+r9+12]
            // Exact tag: device and compiled-code pages (FLAG_SLOW) go generic.
            Bytes(0x47, 0x39, 0x7c, mapSib, 24);               // cmp [map+r9+flags],r15d
            fails.Add(Near(0x85));
            Bytes(0x43, 0x2b, 0x54, mapSib, 0x00);             // sub edx,[map+r9]
            int fpr = 128 + op.Rd * 16;
            if (!store)
            {
                if (!one)
                {
                    Bytes(0x49, 0x8b, 0x04, 0x12);             // mov rax,[r10+rdx]
                    if (fpRunActive)
                    {
                        EmitRunLaneCheck(laneFails);
                        Bytes(0x48, 0xc1, 0xc8, 32);           // ror rax,32: second lane
                        EmitRunLaneCheck(laneFails);
                        Bytes(0x48, 0xc1, 0xc8, 32);           // ror rax,32
                    }
                    Bytes(0x66, 0x48, 0x0f, 0x6e, 0xc0);       // movq xmm0,rax
                    Bytes(0x0f, 0x5a, 0xc0);                   // cvtps2pd xmm0,xmm0
                    Bytes(0x66, 0x0f, 0x11, 0x81); Dword(fpr); // movupd [FPR],xmm0
                }
                else
                {
                    Bytes(0x41, 0x8b, 0x04, 0x12);             // mov eax,[r10+rdx]
                    if (fpRunActive) EmitRunLaneCheck(laneFails);
                    Bytes(0x66, 0x0f, 0x6e, 0xc0);             // movd xmm0,eax
                    Bytes(0xf3, 0x0f, 0x5a, 0xc0);             // cvtss2sd xmm0,xmm0
                    Bytes(0xf2, 0x0f, 0x11, 0x81); Dword(fpr); // movsd [FPR.ps0],xmm0
                    Bytes(0x49, 0xb9); Qword(unchecked((long)0x3FF0000000000000ul));
                    Bytes(0x4c, 0x89, 0x89); Dword(fpr + 8);   // ps1 = 1.0
                }
            }
            else
            {
                if (!one)
                {
                    Bytes(0x66, 0x0f, 0x10, 0x81); Dword(fpr); // movupd xmm0,[FPR]
                    if (fpRunActive) { StmxcsrRbx(MxcsrSavedOffset); LdmxcsrRbx(HostMxcsrOffset); }
                    Bytes(0x66, 0x0f, 0x5a, 0xc0);             // cvtpd2ps xmm0,xmm0
                    if (fpRunActive) LdmxcsrRbx(MxcsrSavedOffset);      // host conversion; run flags kept
                    Bytes(0x66, 0x48, 0x0f, 0x7e, 0xc0);       // movq rax,xmm0
                    Bytes(0x49, 0x89, 0x04, 0x12);             // mov [r10+rdx],rax
                }
                else
                {
                    Bytes(0xf2, 0x0f, 0x10, 0x81); Dword(fpr); // movsd xmm0,[FPR.ps0]
                    if (fpRunActive) { StmxcsrRbx(MxcsrSavedOffset); LdmxcsrRbx(HostMxcsrOffset); }
                    Bytes(0xf2, 0x0f, 0x5a, 0xc0);             // cvtsd2ss xmm0,xmm0
                    if (fpRunActive) LdmxcsrRbx(MxcsrSavedOffset);      // host conversion; run flags kept
                    Bytes(0x66, 0x0f, 0x7e, 0xc0);             // movd eax,xmm0
                    Bytes(0x41, 0x89, 0x04, 0x12);             // mov [r10+rdx],eax
                }
                EmitGxStamp();
            }
            if (update) StoreR8dAsRegister(op.Ra);
            return (fails, laneFails);
        }

        // Inside an FP run a lane converts natively only when its conversion is
        // independent of the guest MXCSR and raises no flags: a normal or zero
        // single. Others take the generic (host-MXCSR) transfer.
        // Lane in EAX. A failure leaves EDX = page offset and R9 = map index.
        private void EmitRunLaneCheck(List<int> fails)
        {
            Bytes(0x41, 0x89, 0xc3);                           // mov r11d,eax
            Bytes(0x41, 0x81, 0xe3); Dword(0x7f800000);
            Bytes(0x41, 0x81, 0xeb); Dword(0x00800000);
            Bytes(0x41, 0x81, 0xfb); Dword(0x7f000000);
            int normal = Near(0x82);                           // jb: exponent 1..254
            Bytes(0xa9); Dword(0x7fffffff);
            fails.Add(Near(0x85));                             // nonzero: subnormal/inf/NaN
            Patch(normal, length);
        }
    }
}
