using PX86.GCEmulator.Memory;
using System.Runtime.CompilerServices;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        private void EmitAtomicAddress(ref Assembly.ICacheEntry op)
        {
            EmitEffectiveAddress(op.Ra, op.Rb, 0, indexed: true);
            Bytes(0x89, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset);
        }

        private void EmitSetAtomicCr0(bool success)
        {
            LoadSpecialEax(Gekko.XER);
            Imm(0x25, unchecked((int)Gekko.XER_SO));
            Bytes(0xc1, 0xe8, 3);
            if (success) Imm(0x0d, unchecked((int)0x20000000));
            LoadEdx(1200);
            Bytes(0x81, 0xe2); Dword(0x0fffffff);
            Bytes(0x09, 0xd0);
            StoreCrEax();
        }

        private bool EmitAtomic(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            if (op.Index is not (Assembly.OpIndexes.ASM_LWARX or Assembly.OpIndexes.ASM_STWCX_))
                return false;
            EmitAtomicAddress(ref op); // Capture EA before the load can replace RA/RB.
            if (op.Index == Assembly.OpIndexes.ASM_LWARX)
            {
                Assembly.ICacheEntry read = op;
                read.Index = Assembly.OpIndexes.ASM_LWZ;
                read.Displacement = 0;
                read.Ra = 0;
                if (!EmitMemory(ref read, pc, retiredBefore, multiple: true)) return false;
                Bytes(0x8b, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset);
                Bytes(0x41, 0x89, 0xd1);       // mov r9d,edx
                Bytes(0x41, 0xc1, 0xe9, 12);  // shr r9d,12
                Bytes(0x49, 0xc1, 0xe1, 5);   // shl r9,5
                Bytes(0x4d, 0x01, 0xe9); // add r9,r13 (read map)
                Bytes(0x41, 0x2b, 0x11);       // sub edx,[r9+0] (vBase)
                Bytes(0x41, 0x03, 0x51, 20);   // add edx,[r9+20] (pBase)
                Bytes(0x83, 0xe2, 0xe0);       // and edx,~31
                Bytes(0x49, 0x89, 0xd8); // mov r8,[ctx+Runtime]
                Bytes(0x41, 0x89, 0x90); Dword(ReservationAddressOffset());
                Bytes(0x41, 0xc6, 0x80); Dword(ReservationValidOffset()); Byte(1);
                Bytes(0x4c, 0x8b, 0xb3); Dword(ReservedStoreMapOffset); // r14 = invalid map
                Bytes(0x4c, 0x89, 0xb3); Dword(StoreMapOffset);
                return true;
            }

            // stwcx. must validate alignment and write translation even if the
            // reservation doesn't match. Only a successful reservation writes RAM.
            Bytes(0x8b, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset);
            Bytes(0xf7, 0xc2); Dword(3); // test edx,3
            int aligned = Near(0x84);
            StoreAtomicAlignmentFault(pc, retiredBefore);
            Patch(aligned, length);
            int retry = length;
            Bytes(0x41, 0x89, 0xd1);       // mov r9d,edx
            Bytes(0x41, 0xc1, 0xe9, 12);
            Bytes(0x49, 0xc1, 0xe1, 5);
            Bytes(0x4c, 0x03, 0x8b); Dword(JITx86_Gekko.WriteMapOffset); // add r9,[write map]: the real map
            // Mapped RAM entries always have a valid pinned backing.
            Bytes(0x4d, 0x8b, 0x51, 12);
            Bytes(0x41, 0x83, 0x79, 8, 1); // HW must not enter native atomic RAM path
            int nonRam = Near(0x84);
            Bytes(0x41, 0x8b, 0x41, 24); // flags, ignoring the code-page slow bit:
            Imm(0x25, unchecked((int)~TLB.FLAG_SLOW)); // the store below handles code pages
            Bytes(0x44, 0x39, 0xf8);     // cmp eax,r15d writable tag
            int wrongTag = Near(0x85);
            Bytes(0x89, 0xd0);           // mov eax,edx
            Bytes(0x41, 0x2b, 0x01);     // sub eax,[r9+vBase]
            Bytes(0x41, 0x03, 0x41, 20);// add eax,[r9+pBase]
            Imm(0x25, unchecked((int)~31u));
            Bytes(0x49, 0x89, 0xd8); // mov r8,[Runtime]
            Bytes(0x41, 0x80, 0xb8); Dword(ReservationValidOffset()); Byte(0);
            int failedValid = Near(0x84);
            Bytes(0x41, 0x3b, 0x80); Dword(ReservationAddressOffset());
            int failedAddress = Near(0x85);
            Assembly.ICacheEntry write = op;
            write.Index = Assembly.OpIndexes.ASM_STW;
            write.Ra = 0;
            write.Displacement = 0;
            if (!EmitMemory(ref write, pc, retiredBefore, multiple: true)) return false;
            Bytes(0x49, 0x89, 0xd8);
            Bytes(0x41, 0xc6, 0x80); Dword(ReservationValidOffset()); Byte(0);
            EmitRestoreStoreMap();
            EmitSetAtomicCr0(true);
            int successDone = LongJump();
            int failure = length;
            Patch(failedValid, failure); Patch(failedAddress, failure);
            Bytes(0x41, 0xc6, 0x80); Dword(ReservationValidOffset()); Byte(0);
            EmitRestoreStoreMap();
            EmitSetAtomicCr0(false);
            int failedDone = LongJump();
            // Unresolved or protected mappings go through the MMU's translation
            // machinery. A successful translation retries the native map path.
            int missEntry = length;
            Patch(nonRam, missEntry);
            Patch(wrongTag, missEntry);
            Bytes(0x89, 0xd1); // mov ecx,edx (address)
            unsafe { CallHost((long)(delegate* unmanaged[Cdecl]<uint, int>)&JITx86_Gekko.CheckWriteTranslation); }
            Bytes(0x85, 0xc0);
            int translated = Near(0x84);
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.ErrorOffset);
            Bytes(0x81, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); Dword(retiredBefore);
            ImmEax(unchecked((int)pc));
            ExitChain();
            Patch(translated, length);
            RestoreRegisterBank();
            RestoreMemoryMappings();
            Bytes(0x8b, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset);
            int back = LongJump(); Patch(back, retry);
            Patch(successDone, length); Patch(failedDone, length);
            ExitAfterCodeWrite(pc, retiredBefore);
            return true;
        }

        private void StoreAtomicAlignmentFault(uint pc, int retiredBefore)
        {
            Bytes(0x8b, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset);
            StoreEdx(160 + Gekko.DAR);
            Bytes(0xc7, 0x81); Dword((160 + Gekko.DSISR) * 4); Dword(0x02000000);
            EmitFault(Gekko.EXC_Alignment, 0, pc, retiredBefore);
        }
    }
}
