using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        // Native byte loop: load/store string instructions never borrow a GPR
        // for a temporary value. All loop scratch lives in the chain context.
        private bool EmitStringMemory(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            bool load = op.Index is Assembly.OpIndexes.ASM_LSWI or Assembly.OpIndexes.ASM_LSWX;
            bool store = op.Index is Assembly.OpIndexes.ASM_STSWI or Assembly.OpIndexes.ASM_STSWX;
            if (!load && !store) return false;
            bool indexed = op.Index is Assembly.OpIndexes.ASM_LSWX or Assembly.OpIndexes.ASM_STSWX;

            EmitEffectiveAddress(op.Ra, op.Rb, 0, indexed);
            Bytes(0x89, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset);
            if (indexed)
            {
                LoadSpecialEax(Gekko.XER);
                Imm(0x25, 127);
            }
            else ImmEax(op.Rb == 0 ? 32 : op.Rb);
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.StringCountOffset);
            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.StringIndexOffset); Dword(0);
            int head = length;
            Bytes(0x8b, 0x93); Dword(JITx86_Gekko.StringIndexOffset); // edx = byte index
            Bytes(0x3b, 0x93); Dword(JITx86_Gekko.StringCountOffset);
            int end = Near(0x83); // jae done

            if (store)
            {
                // Pick the source register and byte in big-endian string order.
                Bytes(0x41, 0x89, 0xd1);  // mov r9d,edx
                Bytes(0x41, 0xc1, 0xe9, 2);
                Bytes(0x41, 0x83, 0xc1, op.Rd);
                Bytes(0x41, 0x83, 0xe1, 31);
                Bytes(0x42, 0x8b, 0x04, 0x89); // mov eax,[rcx+r9*4]
                Bytes(0x89, 0xd1); // mov ecx,edx
                Bytes(0x83, 0xe1, 3);
                Bytes(0xc1, 0xe1, 3);
                Bytes(0xba); Dword(24);
                Bytes(0x29, 0xca); // sub edx,ecx
                Bytes(0x89, 0xd1); // mov ecx,edx
                Bytes(0xd3, 0xe8); // shr eax,cl
                Bytes(0x25); Dword(255);
                Bytes(0x89, 0x83); Dword(JITx86_Gekko.StringValueOffset);
                RestoreRegisterBank();
            }
            Bytes(0x44, 0x8b, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset); // mov r10d,base
            Bytes(0x44, 0x03, 0x93); Dword(JITx86_Gekko.StringIndexOffset); // add r10d,index
            Bytes(0x45, 0x89, 0xd1);             // mov r9d,r10d
            Bytes(0x41, 0xc1, 0xe9, 12);
            Bytes(0x49, 0xc1, 0xe1, 5);
            Bytes(0x4d, 0x01, load ? (byte)0xe9 : (byte)0xf1); // add r9,r13/r14
            Bytes(0x4d, 0x8b, 0x41, 12);        // valid map flags imply pinned backing
            List<int> slow = new();
            Bytes(0x41, 0x83, 0x79, 8, 1);     // cmp [r9+ramType],RAM_TYPE_HW
            slow.Add(Near(0x84)); // JE hardware: normal RAM uses native byte access
            EmitRamMapValidation(store, slow);
            Bytes(0x45, 0x89, 0xd3); // mov r11d,r10d
            Bytes(0x45, 0x2b, 0x19); // sub r11d,[r9+vBase]
            // Every selected RAM page is fully mapped; a byte stays in it.
            Bytes(0x41, 0x83, 0xf3, 3); // xor r11d,3 (byte lane)
            if (load)
            {
                Bytes(0x43, 0x0f, 0xb6, 0x04, 0x18); // movzx eax,byte [r8+r11]
                Bytes(0x89, 0x83); Dword(JITx86_Gekko.StringValueOffset);
            }
            else
            {
                Bytes(0x8b, 0x83); Dword(JITx86_Gekko.StringValueOffset);
                Bytes(0x43, 0x88, 0x04, 0x18); // mov byte [r8+r11],al
                Bytes(0x41, 0x83, 0xf3, 3);  // restore byte offset
                Bytes(0x44, 0x89, 0xda);      // edx = backing offset from r11d
                MarkExecutableWrite(1);
                Bytes(0x41, 0x83, 0x79, 28, 0); // main RAM?
                int nonMain = Near(0x85);
                Bytes(0x89, 0xd0); // mov eax,edx (restored physical backing offset)
                Bytes(0xc1, 0xe8, 12);
                Bytes(0x48, 0x89, 0x74, 0xc5, 0x00); // mov [rbp+rax*8],rsi (pinned stamps/epoch)
                Patch(nonMain, length);
            }
            int mapSuccess = LongJump();
            int slowAt = length;
            foreach (int at in slow) Patch(at, slowAt);
            Bytes(0x44, 0x89, 0xd1); // mov ecx,r10d (address)
            if (load) Bytes(0x48, 0x89, 0xda); // mov rdx,rbx (context)
            else { Bytes(0x8b, 0x93); Dword(JITx86_Gekko.StringValueOffset); }
            unsafe { CallHost(load ? (long)(delegate* unmanaged[Cdecl]<uint, nint, int>)&JITx86_Gekko.StringReadSlow :
                    (long)(delegate* unmanaged[Cdecl]<uint, uint, int>)&JITx86_Gekko.StringWriteSlow); }
            Bytes(0x85, 0xc0);
            int slowSuccess = Near(0x84);
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.ErrorOffset);
            Bytes(0x81, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); Dword(retiredBefore);
            ImmEax(unchecked((int)pc));
            ExitChain();
            Patch(slowSuccess, length);
            RestoreRegisterBank();
            RestoreMemoryMappings();
            if (store)
            {
            }
            Patch(mapSuccess, length);
            if (load)
            {
                // A first byte clears its target GPR; following bytes OR into
                // progressively lower byte positions, wrapping register 31->0.
                Bytes(0x8b, 0x93); Dword(JITx86_Gekko.StringIndexOffset);
                Bytes(0x41, 0x89, 0xd1); // mov r9d,edx
                Bytes(0x41, 0xc1, 0xe9, 2);
                Bytes(0x41, 0x83, 0xc1, op.Rd);
                Bytes(0x41, 0x83, 0xe1, 31);
                Bytes(0xf7, 0xc2); Dword(3);
                int notFirst = Near(0x85);
                Bytes(0x42, 0xc7, 0x04, 0x89); Dword(0); // mov [rcx+r9*4],0
                Patch(notFirst, length);
                Bytes(0x89, 0xd1); // mov ecx,edx
                Bytes(0x83, 0xe1, 3);
                Bytes(0xc1, 0xe1, 3);
                Bytes(0xba); Dword(24);
                Bytes(0x29, 0xca); // sub edx,ecx
                Bytes(0x89, 0xd1); // mov ecx,edx
                Bytes(0x8b, 0x83); Dword(JITx86_Gekko.StringValueOffset);
                Bytes(0xd3, 0xe0); // shl eax,cl
                RestoreRegisterBank();
                RestoreMemoryMappings();
                Bytes(0x42, 0x09, 0x04, 0x89); // or [rcx+r9*4],eax
            }
            Bytes(0xff, 0x83); Dword(JITx86_Gekko.StringIndexOffset);
            int loop = LongJump(); Patch(loop, head);
            Patch(end, length);
            if (store) ExitAfterCodeWrite(pc, retiredBefore);
            return true;
        }
    }
}
