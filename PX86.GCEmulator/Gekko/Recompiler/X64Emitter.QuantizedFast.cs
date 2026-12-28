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
        private List<int> EmitQuantizedFloatFast(ref Assembly.ICacheEntry op, bool store, bool indexed,
            bool update, bool one, int gqr, uint pc)
        {
            List<int> fails = new(6);
            int fpr = 128 + op.Rd * 16;
            if (store)
            {
                if (!one) EmitPairedSingleBits(fpr, pc); // XMM2 = ps1:ps0 single bits
                eaxSource = -1;
            }
            EmitEffectiveAddress(op.Ra, op.Rb, (short)(op.Immediate << 4) >> 4, indexed);
            // GQR ST_TYPE (bits 0-2) / LD_TYPE (bits 16-18) must be float.
            Bytes(0xf7, 0x81); Dword((160 + 912 + gqr) * 4); Dword(store ? 7 : 0x70000);
            fails.Add(Near(0x85));
            Bytes(0xf7, 0xc2); Dword(3);                       // 4-byte lanes
            fails.Add(Near(0x85));
            if (!one)
            {
                // 8 bytes within one page. (A store never reaches this path
                // while a reservation is held: the store map is then invalid.)
                Bytes(0x89, 0xd0);                             // mov eax,edx
                Bytes(0x25); Dword(0xfff);
                Bytes(0x3d); Dword(0xffc);
                fails.Add(Near(0x84));
            }
            if (update) Bytes(0x41, 0x89, 0xd0);               // mov r8d,edx
            byte mapSib = store ? (byte)0x0e : (byte)0x0d;
            PageIndexR9();                     // r9 = page * sizeof(MapEntry)
            Bytes(0x4f, 0x8b, 0x54, mapSib, store ? (byte)0x0c : (byte)0x04); // r10 = backing (store) / host bias (load)
            // Exact tag: device and compiled-code pages (FLAG_SLOW) go generic.
            Bytes(0x47, 0x39, 0x7c, mapSib, 24);               // cmp [map+r9+flags],r15d
            fails.Add(Near(0x85));
            if (store) Bytes(0x43, 0x2b, 0x54, mapSib, 0x00);  // sub edx,[map+r9]: backing offset (loads: [bias+EA])
            if (!store)
            {
                if (!one)
                {
                    Bytes(0xf3, 0x41, 0x0f, 0x7e, 0x04, 0x12); // movq xmm0,[RAM]
                    EmitWidenPair();
                    Bytes(0x66, 0x0f, 0x11, 0x81); Dword(fpr); // movupd [FPR],xmm0
                    quantizedHost = KeepFpr(0, op.Rd, pair: true);
                }
                else
                {
                    Bytes(0x41, 0x8b, 0x04, 0x12);             // mov eax,[r10+rdx]
                    EmitWidenSingle();
                    // A following paired operation reads the whole FPR. One
                    // 128-bit store lets that load forward from this write;
                    // separate ps0/ps1 stores stall the wider host load.
                    Bytes(0x66, 0x0f, 0x14, 0x05); RipConstant(QuantScaleConstant(0)); // ps1 = 1.0
                    Bytes(0x66, 0x0f, 0x11, 0x81); Dword(fpr); // movupd [FPR],xmm0
                    quantizedHost = KeepFpr(0, op.Rd, pair: true);
                }
            }
            else
            {
                if (!one) Bytes(0x66, 0x41, 0x0f, 0xd6, 0x14, 0x12); // movq [r10+rdx],xmm2
                else
                {
                    EmitGroupSingleBits(fpr);                  // EDX and R10 hold the mapped address
                    Bytes(0x41, 0x89, 0x04, 0x12);             // mov [r10+rdx],eax
                }
                EmitGxStamp();
            }
            if (update) StoreR8dAsRegister(op.Ra);
            return fails;
        }

        // Both lanes of the FPR at fpr as a float-typed PSQ_ST stores them
        // (EmitSingleFtzFromRax per lane), packed: XMM2 low qword = ps1:ps0
        // single bits. Integer SSE2 only (no MXCSR); XMM0/XMM1 clobbered,
        // no general-purpose register touched.
        private void EmitPairedSingleBits(int fpr, uint pc)
        {
            if (pairedStoreFpr == fpr && pairedStorePc == pc)
            {
                pairedStoreFpr = -1;
                // Arithmetic already rounded both singles. PSQ_ST only
                // flushes subnormal mantissas, preserving each lane's sign.
                // Consume this forwarding fact once: a grouped fallback or
                // any later store must use the architectural FPR backing.
                Bytes(0x66, 0x0f, 0x6f, 0xd4); // xmm2 = retained single bits
                Bytes(0x66, 0x0f, 0x6f, 0xcc);
                Bytes(0x66, 0x0f, 0x72, 0xf1, 1);
                Bytes(0x66, 0x0f, 0x72, 0xd1, 24); // single exponents
                Bytes(0x66, 0x0f, 0xef, 0xc0);
                Bytes(0x66, 0x0f, 0x76, 0xc8); // exponent == 0
                Bytes(0x66, 0x0f, 0x72, 0xd1, 9); // subnormal mantissa mask
                Bytes(0x66, 0x0f, 0xdf, 0xca);
                Bytes(0x66, 0x0f, 0x6f, 0xd1);
                return;
            }
            LoadFprPair(0, (fpr - 128) >> 4);                  // x0,x1
            EmitPairedSingleBits();
        }
        private void EmitPairedSingleBits()
        {
            Bytes(0x66, 0x0f, 0x6f, 0xc8);                     // movdqa xmm1,xmm0
            Bytes(0x66, 0x0f, 0x73, 0xd1, 29);                 // psrlq xmm1,29
            Bytes(0x66, 0x0f, 0x70, 0xc9, 0x08);               // pshufd xmm1,xmm1: low dwords
            Bytes(0x66, 0x0f, 0xdb, 0x0d); RipConstant(QuantLowBits); // mantissa + low exponent
            Bytes(0x66, 0x0f, 0x70, 0xc0, 0x0d);               // pshufd xmm0,xmm0: high words
            Bytes(0x66, 0x0f, 0x6f, 0xd0);                     // movdqa xmm2,xmm0
            Bytes(0x66, 0x0f, 0xdb, 0x15); RipConstant(QuantMagnitude);
            Bytes(0x66, 0x0f, 0x66, 0x15); RipConstant(QuantSingleNormalConstant);
            Bytes(0x66, 0x0f, 0xdb, 0xd1);                     // keep low bits only for normal exponents
            // A flushed lane's double exponent is <= 896, so its top bit
            // is already zero. Both cases keep the original sign.
            Bytes(0x66, 0x0f, 0xdb, 0x05); RipConstant(QuantHighBits);
            Bytes(0x66, 0x0f, 0xeb, 0xd0);                     // por xmm2,xmm0
        }

        // Quantized float store: the double in RAX to single bits in EAX the
        // way Gekko stores a float-typed PSQ lane (as STFS, but a result
        // below the single normal range is flushed to a signed zero). No
        // MXCSR rounding mode or flags are involved. Clobbers RDX, R9, R10.
        private void EmitSingleFtzFromRax()
        {
            Bytes(0x4c, 0x8d, 0x0c, 0x00);                     // lea r9,[rax+rax]: drop the sign
            Bytes(0x49, 0xc1, 0xe9, 53);                       // shr r9,53: exponent
            Bytes(0x49, 0x89, 0xc2);                           // mov r10,rax
            Bytes(0x49, 0xc1, 0xea, 29);                       // shr r10,29
            Bytes(0x41, 0x81, 0xe2); Dword(0x3fffffff);        // and r10d,0x3fffffff
            Bytes(0x48, 0xc1, 0xe8, 32);                       // shr rax,32
            Bytes(0x89, 0xc2);                                 // mov edx,eax
            Bytes(0x25); Dword(unchecked((int)0xc0000000));    // and eax,0xc0000000
            Bytes(0x44, 0x09, 0xd0);                           // or eax,r10d
            Bytes(0x81, 0xe2); Dword(unchecked((int)0x80000000)); // and edx,sign
            Bytes(0x41, 0x81, 0xf9); Dword(896);               // cmp r9d,896
            Bytes(0x0f, 0x46, 0xc2);                           // cmovbe eax,edx: flush to zero
        }

        // GQR values when the block is compiled (set by the block compiler).
        // An integer-typed PSQ transfer is compiled for that exact GQR and
        // guarded by one compare; any other value takes the generic transfer.
        internal readonly uint[] GqrValues = new uint[8];

        // 16-byte constant pairs at the end of the shared handler code:
        // 2^k for k = -32..32, then per integer type (4..7) the clamp bounds.
        internal int QuantTableOffset { get; private set; }
        private static int QuantScaleConstant(int exponent) => (exponent + 32) * 16;
        private static int QuantMinConstant(int type) => 65 * 16 + (type - 4) * 32;
        private static int QuantMaxConstant(int type) => QuantMinConstant(type) + 16;
        private const int QuantAbsConstant = 65 * 16 + 4 * 32;
        // Largest |x| bits whose scaling by 2^s (s = 0..31) stays far from overflow.
        private static int QuantSafeConstant(int scale) => QuantAbsConstant + 16 + scale * 16;
        // |x| bits above +inf (NaN), then per negative scale s = -32..-1 the
        // largest |x| bits whose scaling by 2^s would leave the normal range.
        private const int QuantNanConstant = QuantAbsConstant + 16 + 32 * 16;
        private static int QuantTinyConstant(int scale) => QuantNanConstant + 16 + (scale + 32) * 16;
        // Four dwords 0x380FFFFF: |double high word| above it has exponent >= 897
        // (a single normal); at or below it a float-typed PSQ_ST lane flushes.
        private const int QuantSingleNormalConstant = QuantNanConstant + 16 + 32 * 16;
        private const int QuantLowBits = QuantSingleNormalConstant + 16;
        private const int QuantHighBits = QuantLowBits + 16;
        private const int QuantMagnitude = QuantHighBits + 16;
        private const int SingleExtractMask = QuantMagnitude + 16;
        private const int SingleUnderflowLimit = SingleExtractMask + 8;
        private const int LaneBias = SingleUnderflowLimit + 8;
        private const int LaneLimit = LaneBias + 16;
        private const int DoubleSigns = LaneLimit + 16;
        private void EmitQuantConstantTable()
        {
            while ((length & 15) != 0) Byte(0xcc);
            QuantTableOffset = length;
            for (int k = -32; k <= 32; k++)
            {
                long bits = (long)(k + 1023) << 52;
                Qword(bits); Qword(bits);
            }
            for (int type = 4; type <= 7; type++)
            {
                double min = type switch { 4 or 5 => 0, 6 => -128, _ => -32768 };
                double max = type switch { 4 => 255, 5 => 65535, 6 => 127, _ => 32767 };
                Qword(BitConverter.DoubleToInt64Bits(min)); Qword(BitConverter.DoubleToInt64Bits(min));
                Qword(BitConverter.DoubleToInt64Bits(max)); Qword(BitConverter.DoubleToInt64Bits(max));
            }
            Qword(long.MaxValue); Qword(long.MaxValue);
            for (int scale = 0; scale < 32; scale++)
            {
                long safe = ((long)(2046 - scale) << 52) - 1;
                Qword(safe); Qword(safe);
            }
            Qword(0x7FF0000000000000); Qword(0x7FF0000000000000);
            for (int scale = -32; scale < 0; scale++)
            {
                long tiny = ((long)(1 - scale) << 52) - 1;
                Qword(tiny); Qword(tiny);
            }
            Qword(0x380FFFFF380FFFFF); Qword(0x380FFFFF380FFFFF);
            Qword(0x3FFFFFFF3FFFFFFF); Qword(0x3FFFFFFF3FFFFFFF);
            Qword(unchecked((long)0xC0000000C0000000)); Qword(unchecked((long)0xC0000000C0000000));
            Qword(0x7FFFFFFF7FFFFFFF); Qword(0x7FFFFFFF7FFFFFFF);
            Qword(unchecked((long)0xC7FFFFFFE0000000));
            Qword((897L << 53) - 1);
            Qword(0x0080000000800000); Qword(0x0080000000800000);
            Qword(0x00FFFFFF00FFFFFF); Qword(0x00FFFFFF00FFFFFF);
            Qword(long.MinValue); Qword(long.MinValue);
        }
        // rip-relative disp32 of a quantization constant, patched at placement.
        private readonly List<(int At, int Offset)> constantRefs = new();
        internal IReadOnlyList<(int At, int Offset)> ConstantRefs => constantRefs;
        private void RipConstant(int offset)
        {
            constantRefs.Add((length, offset));
            Dword(0);
        }

        // PSQ_L/PSQ_ST with an integer-typed GQR (u8/u16/s8/s16 and its
        // scale), one RAM translation for both lanes. Loads: packed integer
        // widening and cvtdq2pd (exact; no MXCSR dependence or flags). Stores:
        // the generic clamp-then-truncate as maxpd/minpd/cvttpd2dq, with NaN
        // taking the minimum as in the generic transfer. Pairs must lie in
        // one host word (s16 pair 4-aligned, byte pair 2-aligned). A halfword pair
        // across two words of a page is the split form, out of line: EDX = EA.
        private int splitPairEdge;
        private List<int> EmitQuantizedIntegerFast(ref Assembly.ICacheEntry op, bool store, bool indexed,
            bool update, bool one, int gqr, uint gqrValue, bool inRun, bool split = false)
        {
            List<int> fails = new();
            uint half = store ? gqrValue : gqrValue >> 16;
            int type = (int)(half & 7);
            int scale = (int)((half >> 8) & 0x3f);
            if (scale >= 32) scale -= 64;
            int width = (type & 1) + 1;
            bool signedType = type >= 6;
            if (split)
            {
                Bytes(0xf6, 0xc2, 1);                          // test dl,1
                fails.Add(Near(0x85));
                Bytes(0x8d, 0x42, 2);                          // lea eax,[rdx+2]
                Bytes(0xa9); Dword(0xfff);
                fails.Add(Near(0x84));                         // the second lane is on the next page
            }
            else
            {
                EmitEffectiveAddress(op.Ra, op.Rb, (short)(op.Immediate << 4) >> 4, indexed);
                Bytes(0x81, 0xb9); Dword((160 + 912 + gqr) * 4); Dword(unchecked((int)gqrValue)); // cmp GQR,compiled
                fails.Add(Near(0x85));
                int alignMask = one ? (width == 2 ? 1 : 0) : (width == 2 ? 3 : 1);
                splitPairEdge = -1;
                if (alignMask != 0)
                {
                    Bytes(0xf6, 0xc2, (byte)alignMask);        // test dl,mask
                    if (alignMask == 3) splitPairEdge = Near(0x85);
                    else fails.Add(Near(0x85));
                }
            }
            int fpr = 128 + op.Rd * 16;
            // Stores inside an FP run must leave the run's MXCSR flags as they
            // are. With a non-negative scale, lanes below 2^(1023-s) (finite,
            // no NaN) cannot raise a flag the run merges (DE is not merged):
            // the scale is exact and ROUNDPD truncates without PE. Others take
            // the generic transfer, which suspends the run. With a negative
            // scale only NaN lanes fail; lanes whose scaled value would be
            // subnormal (it truncates to 0 either way) are zeroed so the
            // scaling cannot underflow.
            bool runFlags = store && inRun;
            bool precheck = runFlags && System.Runtime.Intrinsics.X86.Sse42.IsSupported;
            bool flagCompare = runFlags && !precheck && System.Runtime.Intrinsics.X86.Sse41.IsSupported;
            if (precheck)
            {
                if (!one) LoadFprPair(0, op.Rd); else EmitFprXmm(0, op.Rd);
                Bytes(0x66, 0x0f, 0x28, 0xc8);                       // movapd xmm1,xmm0
                Bytes(0x66, 0x0f, 0x54, 0x0d); RipConstant(QuantAbsConstant);          // andpd xmm1,|.|
                if (scale >= 0)
                {
                    Bytes(0x66, 0x0f, 0x38, 0x37, 0x0d); RipConstant(QuantSafeConstant(scale)); // pcmpgtq
                }
                else
                {
                    Bytes(0x66, 0x0f, 0x6f, 0xd1);                   // movdqa xmm2,xmm1
                    Bytes(0x66, 0x0f, 0x38, 0x37, 0x0d); RipConstant(QuantNanConstant);          // pcmpgtq: NaN
                    Bytes(0x66, 0x0f, 0x38, 0x37, 0x15); RipConstant(QuantTinyConstant(scale));  // pcmpgtq: kept
                    Bytes(0x66, 0x0f, 0x54, 0xc2);                   // andpd xmm0,xmm2
                }
                Bytes(0x66, 0x0f, 0x50, 0xc1);                       // movmskpd eax,xmm1
                Bytes(0x85, 0xc0);
                fails.Add(Near(0x85));
            }
            if (update) Bytes(0x41, 0x89, 0xd0);               // mov r8d,edx
            byte mapSib = store ? (byte)0x0e : (byte)0x0d;
            PageIndexR9();                     // r9 = page * sizeof(MapEntry)
            Bytes(0x4f, 0x8b, 0x54, mapSib, store ? (byte)0x0c : (byte)0x04); // r10 = backing (store) / host bias (load)
            Bytes(0x47, 0x39, 0x7c, mapSib, 24);               // cmp [map+r9+flags],r15d
            fails.Add(Near(0x85));
            if (store) Bytes(0x43, 0x2b, 0x54, mapSib, 0x00);  // sub edx,[map+r9]: backing offset (loads: [bias+EA])
            if (!store)
            {
                if (!one)
                {
                    if (width == 2)
                    {
                        if (split)
                        {
                            Bytes(0x41, 0x0f, 0xb7, 0x44, 0x12, 0xfe);       // movzx eax,word [r10+rdx-2]
                            Bytes(0xc1, 0xe0, 16);
                            Bytes(0x66, 0x41, 0x8b, 0x44, 0x12, 4);          // mov ax,[r10+rdx+4]
                            Bytes(0x66, 0x0f, 0x6e, 0xc0);                   // movd xmm0,eax
                        }
                        else Bytes(0x66, 0x41, 0x0f, 0x6e, 0x04, 0x12); // movd xmm0,[r10+rdx]
                        Bytes(0xf2, 0x0f, 0x70, 0xc0, 0x05);         // pshuflw: hi,hi,lo,lo halves
                        Bytes(0x66, 0x0f, 0x72, signedType ? (byte)0xe0 : (byte)0xd0, 16); // psrad/psrld 16
                    }
                    else
                    {
                        Bytes(0x83, 0xf2, 0x02);                     // xor edx,2: byte pair halfword
                        Bytes(0x66, 0x41, 0x0f, 0xc4, 0x04, 0x12, 0x00); // pinsrw xmm0,[r10+rdx],0
                        Bytes(0x66, 0x0f, 0x60, 0xc0);               // punpcklbw xmm0,xmm0
                        Bytes(0xf2, 0x0f, 0x70, 0xc0, 0x05);         // pshuflw
                        Bytes(0x66, 0x0f, 0x72, signedType ? (byte)0xe0 : (byte)0xd0, 24); // psrad/psrld 24
                    }
                    Bytes(0xf3, 0x0f, 0xe6, 0xc0);                   // cvtdq2pd xmm0,xmm0
                    if (scale != 0) { Bytes(0x66, 0x0f, 0x59, 0x05); RipConstant(QuantScaleConstant(-scale)); } // mulpd
                    Bytes(0x66, 0x0f, 0x11, 0x81); Dword(fpr);       // movupd [FPR],xmm0
                    quantizedHost = KeepFpr(0, op.Rd, pair: true);
                }
                else
                {
                    Bytes(0x83, 0xf2, width == 2 ? (byte)2 : (byte)3);
                    Bytes(0x41, 0x0f, width == 2 ? (signedType ? (byte)0xbf : (byte)0xb7)
                        : (signedType ? (byte)0xbe : (byte)0xb6), 0x04, 0x12); // movsx/movzx eax,[r10+rdx]
                    Bytes(0xf2, 0x0f, 0x2a, 0xc0);                   // cvtsi2sd xmm0,eax
                    if (scale != 0) { Bytes(0xf2, 0x0f, 0x59, 0x05); RipConstant(QuantScaleConstant(-scale)); } // mulsd
                    // Integer-typed W loads have the same complete-FPR result.
                    Bytes(0x66, 0x0f, 0x14, 0x05); RipConstant(QuantScaleConstant(0)); // ps1 = 1.0
                    Bytes(0x66, 0x0f, 0x11, 0x81); Dword(fpr);       // movupd [FPR],xmm0
                    quantizedHost = KeepFpr(0, op.Rd, pair: true);
                }
            }
            else
            {
                // The result is independent of the MXCSR mode (power-of-two
                // scale, clamp, truncation). Inside an FP run only the run's
                // accumulated flags must not change: prechecked lanes (above),
                // or a flags compare restored out of line when a NaN or an
                // extreme scaled value raised any.
                if (flagCompare) StmxcsrRbx(MxcsrScratchOffset);
                else if (runFlags && !precheck) StmxcsrRbx(MxcsrSavedOffset);
                if (!precheck)
                {
                    if (!one) LoadFprPair(0, op.Rd); else EmitFprXmm(0, op.Rd);
                }
                if (scale != 0) { Bytes(0x66, 0x0f, 0x59, 0x05); RipConstant(QuantScaleConstant(scale)); } // mulpd
                Bytes(0x66, 0x0f, 0x5f, 0x05); RipConstant(QuantMinConstant(type)); // maxpd: NaN -> min
                Bytes(0x66, 0x0f, 0x5d, 0x05); RipConstant(QuantMaxConstant(type)); // minpd
                if (precheck)
                {
                    Bytes(0x66, 0x0f, 0x3a, 0x09, 0xc0, 0x0b);       // roundpd xmm0,xmm0,trunc|no-PE
                    Bytes(0xf2, 0x0f, 0xe6, 0xc0);                   // cvtpd2dq xmm0,xmm0 (exact)
                }
                else if (flagCompare)
                {
                    Bytes(0x66, 0x0f, 0x3a, 0x09, 0xc0, 0x0b);       // roundpd xmm0,xmm0,trunc|no-PE
                    Bytes(0xf2, 0x0f, 0xe6, 0xc0);                   // cvtpd2dq xmm0,xmm0 (exact)
                    StmxcsrRbx(MxcsrSavedOffset);
                    Bytes(0x8b, 0x83); Dword(MxcsrSavedOffset);      // mov eax,[after]
                    Bytes(0x3b, 0x83); Dword(MxcsrScratchOffset);    // cmp eax,[before]
                    int raised = Near(0x85);
                    int resume = length;
                    DeferStub(raised, () =>
                    {
                        LdmxcsrRbx(MxcsrScratchOffset);              // the run's flags as before
                        int back = LongJump(); Patch(back, resume);
                    });
                }
                else
                {
                    Bytes(0x66, 0x0f, 0xe6, 0xc0);                   // cvttpd2dq xmm0,xmm0
                    if (runFlags) LdmxcsrRbx(MxcsrSavedOffset);
                }
                if (!one)
                {
                    Bytes(0xf2, 0x0f, 0x70, 0xc0, 0x02);             // pshuflw: lane1, lane0 low halves
                    if (width == 1) Bytes(0x66, 0x0f, signedType ? (byte)0x63 : (byte)0x67, 0xc0); // packsswb/packuswb
                    Bytes(0x66, 0x0f, 0x7e, 0xc0);                   // movd eax,xmm0
                    if (split)
                    {
                        Bytes(0x66, 0x41, 0x89, 0x44, 0x12, 4);      // mov [r10+rdx+4],ax
                        Bytes(0xc1, 0xe8, 16);
                        Bytes(0x66, 0x41, 0x89, 0x44, 0x12, 0xfe);   // mov [r10+rdx-2],ax
                    }
                    else if (width == 2) Bytes(0x41, 0x89, 0x04, 0x12); // mov [r10+rdx],eax
                    else
                    {
                        Bytes(0x83, 0xf2, 0x02);
                        Bytes(0x66, 0x41, 0x89, 0x04, 0x12);         // mov [r10+rdx],ax
                    }
                }
                else
                {
                    Bytes(0x66, 0x0f, 0x7e, 0xc0);                   // movd eax,xmm0
                    Bytes(0x83, 0xf2, width == 2 ? (byte)2 : (byte)3);
                    if (width == 2) Bytes(0x66, 0x41, 0x89, 0x04, 0x12);
                    else Bytes(0x41, 0x88, 0x04, 0x12);
                }
                EmitGxStamp();                                       // page index unaffected by the xor
            }
            if (update) StoreR8dAsRegister(op.Ra);
            return fails;
        }

        // Inside an FP run a lane converts natively only when its conversion is
        // independent of the guest MXCSR and raises no flags: a normal or zero
        // single. Others are converted out of line with the host's.
        // One lane in EAX or up to four in XMM0 on AVX hosts. Keep the address and map intact.
        private void EmitHostMxcsr(Action body, int resume)
        {
            StmxcsrRbx(MxcsrScratchOffset);
            LdmxcsrRbx(HostMxcsrOffset);
            body();
            LdmxcsrRbx(MxcsrScratchOffset);
            int back = LongJump(); Patch(back, resume);
        }
        // XMM0 = the two singles in its low half as doubles.
        private void EmitWidenPair()
        {
            List<int> special = new();
            if (fpRunActive) EmitRunLaneCheck(special, paired: true);
            Bytes(0x0f, 0x5a, 0xc0);                                     // cvtps2pd xmm0,xmm0
            int resume = length;
            if (special.Count != 0) DeferStub(special, () => EmitHostMxcsr(() => Bytes(0x0f, 0x5a, 0xc0), resume));
        }
        // XMM0 = the single in EAX as a double.
        private void EmitWidenSingle()
        {
            List<int> special = new();
            if (fpRunActive) EmitRunLaneCheck(special);
            Bytes(0x66, 0x0f, 0x6e, 0xc0);                               // movd xmm0,eax
            Bytes(0xf3, 0x0f, 0x5a, 0xc0);                               // cvtss2sd xmm0,xmm0
            int resume = length;
            if (special.Count != 0) DeferStub(special, () => EmitHostMxcsr(() =>
            {
                Bytes(0x66, 0x0f, 0x6e, 0xc0);
                Bytes(0xf3, 0x0f, 0x5a, 0xc0);
            }, resume));
        }
        private void EmitRunLaneCheck(List<int> fails, bool paired = false)
        {
            if (paired && System.Runtime.Intrinsics.X86.Avx.IsSupported)
            {
                // Add one exponent step to each magnitude. Exponent 255
                // wraps negative and exponent 0 stays below 0x01000000.
                // VPTEST's carry accepts both zeros alongside normal lanes.
                Bytes(0xc5, 0xf9, 0xdb, 0x0d); RipConstant(QuantMagnitude); // vpand xmm1,xmm0,[abs]
                Bytes(0xc5, 0xf1, 0xfe, 0x15); RipConstant(LaneBias);       // vpaddd xmm2,xmm1,[bias]
                Bytes(0xc5, 0xe9, 0x66, 0x15); RipConstant(LaneLimit);      // vpcmpgtd xmm2,xmm2,[limit]
                Bytes(0xc4, 0xe2, 0x79, 0x17, 0xd1);                        // vptest xmm2,xmm1
                fails.Add(Near(0x83));                                      // jnc: exceptional nonzero
                return;
            }
            if (paired) Bytes(0x66, 0x48, 0x0f, 0x7e, 0xc0); // movq rax,xmm0
            for (int lane = 0; lane < (paired ? 2 : 1); lane++)
            {
                if (lane != 0) Bytes(0x48, 0xc1, 0xe8, 32);
                Bytes(0x44, 0x8d, 0x9c, 0x00); Dword(0x01000000); // lea r11d,[rax+rax+2^24]
                Bytes(0x41, 0x81, 0xfb); Dword(0x02000000);
                int normal = Near(0x83);                           // jae: exponent 1..254
                Bytes(0xa9); Dword(0x7fffffff);
                fails.Add(Near(0x85));                             // nonzero: subnormal/inf/NaN
                Patch(normal, length);
            }
        }
    }
}
