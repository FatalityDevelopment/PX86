using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        // For paired transfers a single native loop handles both lanes. The
        // loop counter lives in the second half of the chain's private 8-byte
        // scratch slot ([rsp+36]); [rsp+32] remains the update-form EA.
        // XMM0 <-> FPR lane; register -1 selects the handler's dynamic FPR.
        private void QuantFpr(bool toFpr, int register, int lane)
        {
            if (register >= 0)
            {
                if (toFpr) EmitXmmFpr(0, register, lane); else EmitFprXmm(0, register, lane);
                return;
            }
            Bytes(0x44, 0x8b, 0x9b); Dword(HandlerFprOffset);          // r11d = FPR * 16
            Bytes(0xf2, 0x42, 0x0f, toFpr ? (byte)0x11 : (byte)0x10, 0x84, 0x19); Dword(128 + lane);
        }

        private void EmitQuantizeLoad(int register, int lane, bool pairedLoop = false)
        {
            // Read from the context on both paths: the hardware slow call
            // returns a status in EAX, not the quantized sample word.
            Bytes(0x8b, 0x83); Dword(JITx86_Gekko.QuantWordOffset);
            Bytes(0x8b, 0x93); Dword(JITx86_Gekko.QuantTypeOffset);
            Bytes(0x85, 0xd2);
            int integer = Near(0x85);
            Bytes(0x66, 0x0f, 0x6e, 0xc0); // movd xmm0,eax
            Bytes(0xf3, 0x0f, 0x5a, 0xc0); // cvtss2sd xmm0,xmm0
            int done = LongJump();
            Patch(integer, length);
            Bytes(0x83, 0xfa, 6); // type6/7 are signed
            int unsigned = Near(0x82);
            Bytes(0x83, 0xfa, 6);
            int half = Near(0x85);
            Bytes(0x0f, 0xbe, 0xc0); // movsx eax,al
            int signDone = LongJump();
            Patch(half, length);
            Bytes(0x0f, 0xbf, 0xc0); // movsx eax,ax
            Patch(signDone, length); Patch(unsigned, length);
            Bytes(0xf2, 0x0f, 0x2a, 0xc0); // cvtsi2sd xmm0,eax
            Bytes(0xf2, 0x0f, 0x59, 0x83); Dword(JITx86_Gekko.QuantScaleOffset);
            Patch(done, length);
            if (pairedLoop)
            {
                Bytes(0x83, 0x7c, 0x24, 0x24, 0); // cmp dword [rsp+36],0
                int secondLane = Near(0x85);
                QuantFpr(true, register, 0);
                int stored = LongJump();
                Patch(secondLane, length);
                QuantFpr(true, register, 8);
                Patch(stored, length);
            }
            else QuantFpr(true, register, lane);
        }

        private void EmitQuantizeStore(int register, int lane, bool pairedLoop = false)
        {
            if (pairedLoop)
            {
                Bytes(0x83, 0x7c, 0x24, 0x24, 0); // cmp dword [rsp+36],0
                int secondLane = Near(0x85);
                QuantFpr(false, register, 0);
                int loaded = LongJump();
                Patch(secondLane, length);
                QuantFpr(false, register, 8);
                Patch(loaded, length);
            }
            else QuantFpr(false, register, lane);
            Bytes(0x8b, 0x93); Dword(JITx86_Gekko.QuantTypeOffset);
            Bytes(0x85, 0xd2);
            int integer = Near(0x85);
            Bytes(0x66, 0x48, 0x0f, 0x7e, 0xc0); // movq rax,xmm0
            EmitSingleFtzFromRax();              // float type: bit conversion (EDX type no longer needed)
            int done = LongJump();
            Patch(integer, length);
            Bytes(0xf2, 0x0f, 0x59, 0x83); Dword(JITx86_Gekko.QuantScaleOffset);
            // Clamp before truncating, so x86 indefinite-conversion on large
            // positive source values cannot wrap to the wrong guest integer.
            Bytes(0x83, 0xfa, 4);
            int uint8 = Near(0x84);
            Bytes(0x83, 0xfa, 5);
            int uint16 = Near(0x84);
            Bytes(0x83, 0xfa, 6);
            int sint8 = Near(0x84);
            Bytes(0x41, 0xb9); Dword(-32768); // min
            Bytes(0x41, 0xba); Dword(32767);  // max
            int rangeDone = LongJump();
            Patch(uint8, length);
            Bytes(0x45, 0x31, 0xc9); // min 0
            Bytes(0x41, 0xba); Dword(255);
            int rangeDone2 = LongJump();
            Patch(uint16, length);
            Bytes(0x45, 0x31, 0xc9);
            Bytes(0x41, 0xba); Dword(65535);
            int rangeDone3 = LongJump();
            Patch(sint8, length);
            Bytes(0x41, 0xb9); Dword(-128);
            Bytes(0x41, 0xba); Dword(127);
            Patch(rangeDone, length); Patch(rangeDone2, length); Patch(rangeDone3, length);
            Bytes(0xf2, 0x41, 0x0f, 0x2a, 0xc9); // cvtsi2sd xmm1,r9d
            Bytes(0x66, 0x0f, 0x2e, 0xc1); // ucomisd xmm0,xmm1
            int setMin = Near(0x82), nan = Near(0x8a);
            Bytes(0xf2, 0x41, 0x0f, 0x2a, 0xca); // cvtsi2sd xmm1,r10d
            Bytes(0x66, 0x0f, 0x2e, 0xc1);
            int setMax = Near(0x87);
            Bytes(0xf2, 0x0f, 0x2c, 0xc0); // cvttsd2si eax,xmm0
            int converted = LongJump();
            Patch(setMin, length); Patch(nan, length);
            Bytes(0x44, 0x89, 0xc8); // mov eax,r9d
            int minDone = LongJump();
            Patch(setMax, length);
            Bytes(0x44, 0x89, 0xd0); // mov eax,r10d
            Patch(minDone, length); Patch(converted, length); Patch(done, length);
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.QuantWordOffset);
        }

        private void EmitQuantizedTransfer(bool store, uint pc, int retiredBefore, bool dynamicFault = false)
        {
            // One native direct page map lookup per quantized element. Device
            // accesses and MMU misses alone call the hardware memory bus.
            Bytes(0x8b, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset); // EA
            Bytes(0x8b, 0x83); Dword(JITx86_Gekko.QuantWidthOffset);
            Bytes(0x83, 0xf8, 4);
            int four = Near(0x84);
            Bytes(0x83, 0xf8, 2);
            int two = Near(0x84);
            int widthReady = LongJump();
            Patch(four, length);
            Bytes(0xf7, 0xc2); Dword(3);
            int misalign4 = Near(0x85);
            int afterFour = LongJump();
            Patch(two, length);
            Bytes(0xf7, 0xc2); Dword(1);
            int misalign2 = Near(0x85);
            Patch(afterFour, length); Patch(widthReady, length);
            PageIndexR9();
            Bytes(0x4d, 0x01, store ? (byte)0xf1 : (byte)0xe9); // add r9,r14/r13
            Bytes(0x4d, 0x8b, 0x51, 12); // valid map flags imply pinned backing
            Bytes(0x66, 0x41, 0x83, 0x79, 28, 1);
            int hardware = Near(0x84); // JE ramType==HW; preserve MMIO semantics
            // Same direct writable-tag gate as ordinary integer stores.
            // A read accepts read-only tags; a store does not.
            int wrongTag;
            if (store)
            {
                Bytes(0x45, 0x39, 0x79, 24); // cmp flags,r15d (writable tag)
                wrongTag = Near(0x85);
            }
            else
            {
                Bytes(0x41, 0x8b, 0x41, 24);
                Imm(0x25, unchecked((int)~4u));
                Bytes(0x44, 0x39, 0xf8); // cmp eax,r15d
                wrongTag = Near(0x85);
            }
            Bytes(0x41, 0x2b, 0x11); // subtract virtual base from address
            // Mapped RAM entries contain complete pages. Each quantized lane
            // is 1, 2 or 4 bytes, and the alignment gate keeps it inside one.
            Bytes(0x8b, 0x83); Dword(JITx86_Gekko.QuantWidthOffset);
            Bytes(0x83, 0xf8, 4);
            int size4 = Near(0x84);
            Bytes(0x83, 0xf8, 2);
            int size2 = Near(0x84);
            Bytes(0x83, 0xf2, 3); // xor offset,3 for bytes
            int access1 = LongJump();
            Patch(size2, length);
            Bytes(0x83, 0xf2, 2);
            Patch(access1, length); Patch(size4, length);
            if (!store) Bytes(0x31, 0xc0);
            Bytes(0x8b, 0x83); Dword(JITx86_Gekko.QuantWidthOffset);
            Bytes(0x83, 0xf8, 4);
            int memoryWord = Near(0x84);
            Bytes(0x83, 0xf8, 2);
            int memoryHalf = Near(0x84);
            if (store)
            {
                Bytes(0x8b, 0x83); Dword(JITx86_Gekko.QuantWordOffset);
                Bytes(0x41, 0x88, 0x04, 0x12); // mov [r10+rdx],al
            }
            else Bytes(0x41, 0x0f, 0xb6, 0x04, 0x12); // movzx eax, byte
            int exit8 = LongJump();
            Patch(memoryHalf, length);
            if (store)
            {
                Bytes(0x8b, 0x83); Dword(JITx86_Gekko.QuantWordOffset);
                Bytes(0x66, 0x41, 0x89, 0x04, 0x12);
            }
            else Bytes(0x41, 0x0f, 0xb7, 0x04, 0x12);
            int exit16 = LongJump();
            Patch(memoryWord, length);
            if (store)
            {
                Bytes(0x8b, 0x83); Dword(JITx86_Gekko.QuantWordOffset);
                Bytes(0x41, 0x89, 0x04, 0x12);
            }
            else Bytes(0x41, 0x8b, 0x04, 0x12);
            Patch(exit8, length); Patch(exit16, length);
            if (store)
            {
                // Restore the unmangled backing offset: byte/halfword lanes
                // were XOR-adjusted only for host memory access. The exact
                // dynamic width (1, 2, 4) is passed to the physical owner
                // invalidator; no adjacent instruction word is invalidated.
                Bytes(0x8b, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset);
                Bytes(0x41, 0x2b, 0x11); // edx = EA - map.vBase
                MarkExecutableWrite(4, JITx86_Gekko.QuantWidthOffset);
                // Track dirty RAM pages and invalidate reservations when a
                // guest store overlaps the reserved physical cache line.
                Bytes(0x66, 0x41, 0x83, 0x79, 30, 0);
                int notRam = Near(0x85);
                Bytes(0x8b, 0x83); Dword(JITx86_Gekko.MultipleAddressOffset);
                Bytes(0x41, 0x2b, 0x01);
                Bytes(0xc1, 0xe8, 12);
                Bytes(0x49, 0x89, 0x34, 0xc4); // mov [r12+rax*8],rsi (pinned stamps/epoch)
                Patch(notRam, length);
            }
            else
            {
                Bytes(0x89, 0x83);
                Dword(JITx86_Gekko.QuantWordOffset);
            }
            int complete = LongJump();
            int slow = length;
            Patch(misalign4, slow); Patch(misalign2, slow);
            
            Patch(hardware, slow); Patch(wrongTag, slow);
            int gathered = -1;
            if (store && dynamicFault)
            {
                List<int> other = new();
                Bytes(0x8b, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset); // edx = EA
                PageIndexR9(); Bytes(0x4d, 0x01, 0xf1);         // r9 = store-map entry
                Bytes(0x41, 0x8b, 0x41, 24);
                Imm(0x25, unchecked((int)~Memory.TLB.FLAG_SLOW));
                Bytes(0x44, 0x39, 0xf8); other.Add(Near(0x85));
                Bytes(0x66, 0x41, 0x83, 0x79, 28, 1); other.Add(Near(0x85));
                Bytes(0x89, 0xd0);
                EmitFifoPhysicalCheck(other);
                Bytes(0x44, 0x8b, 0x83); Dword(JITx86_Gekko.QuantWidthOffset); // r8d = 1, 2, 4
                Bytes(0x8b, 0x93); Dword(JITx86_Gekko.QuantWordOffset);
                EmitGatherAppend(other);
                gathered = LongJump();
                foreach (int edge in other) Patch(edge, length);
            }
            Bytes(0x8b, 0x8b); Dword(JITx86_Gekko.MultipleAddressOffset); // RCX=address
            Bytes(0x8b, 0x93); Dword(JITx86_Gekko.QuantWidthOffset);
            Bytes(0xc1, 0xe2, 3); // width bytes -> bits
            if (store)
            {
                Bytes(0x44, 0x8b, 0x83); Dword(JITx86_Gekko.QuantWordOffset);
                // rcx=address, edx=widthbits, r8d=value
                unsafe { CallHost((long)(delegate* unmanaged[Cdecl]<uint, int, uint, int>)&JITx86_Gekko.QuantWriteSlow); }
            }
            else
            {
                Bytes(0x4c, 0x8b, 0xc3); // r8=ctx
                unsafe { CallHost((long)(delegate* unmanaged[Cdecl]<uint, int, nint, int>)&JITx86_Gekko.QuantReadSlow); }
            }
            Bytes(0x85, 0xc0);
            if (dynamicFault)
            {
                handlerFaultEdges.Add(Near(0x85));
            }
            else
            {
                int okay = Near(0x84);
                Bytes(0x89, 0x83); Dword(JITx86_Gekko.ErrorOffset);
                EmitCfgRetire(retiredBefore);
                ImmEax(unchecked((int)pc));
                ExitChain();
                Patch(okay, length);
            }
            RestoreRegisterBank();
            RestoreMemoryMappings();
            Patch(complete, length);
            if (gathered >= 0) Patch(gathered, length);
        }

        // HID2 bits a PSQ form requires, tested once per CFG section.
        private void EmitPsqGuard(uint hid2, uint pc, int retiredBefore)
        {
            uint proven = psqProven | (pairedSectionEnabled ? 0x20000000u : 0);
            if ((hid2 & ~proven) == 0) return;
            LoadSpecialEax(920);
            eaxSource = -1;
            Bytes(0xf7, 0xd0);                                      // not eax
            Imm(0xa9, unchecked((int)hid2));                        // test eax,mask
            int disabled = Near(0x85);                              // the fault is out of line
            DeferStub(disabled, () => EmitFloatingFault(Gekko.EXC_Program, pc, retiredBefore, program: true));
            psqProven |= hid2;
        }

        private int quantizedHost;
        private bool EmitQuantized(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            bool store, indexed, update, one;
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_PSQ_L: store = indexed = update = false; one = op.W != 0; break;
                case Assembly.OpIndexes.ASM_PSQ_LU: store = indexed = false; update = true; one = op.W != 0; break;
                case Assembly.OpIndexes.ASM_PSQ_LX: store = update = false; indexed = true; one = op.OE != 0; break;
                case Assembly.OpIndexes.ASM_PSQ_LUX: store = false; indexed = update = true; one = op.OE != 0; break;
                case Assembly.OpIndexes.ASM_PSQ_ST: store = true; indexed = update = false; one = op.W != 0; break;
                case Assembly.OpIndexes.ASM_PSQ_STU: store = update = true; indexed = false; one = op.W != 0; break;
                case Assembly.OpIndexes.ASM_PSQ_STX: store = indexed = true; update = false; one = op.OE != 0; break;
                case Assembly.OpIndexes.ASM_PSQ_STUX: store = indexed = update = true; one = op.OE != 0; break;
                default: return false;
            }
            EmitFpAccess(pc, retiredBefore, false);
            // HID2.PSE (and LSQE for the immediate forms) must be set; HID2 is
            // constant within a CFG section, so each mask is tested once.
            EmitPsqGuard(indexed ? 0x20000000u : 0xA0000000u, pc, retiredBefore);
            if (update && op.Ra == 0)
            {
                EmitFloatingFault(Gekko.EXC_Program, pc, retiredBefore, program: true);
                return true;
            }
            int gqrIndex = indexed ? ((op.FC >> 1) & 7) : op.GQR;
            uint gqrValue = GqrValues[gqrIndex];
            // Both the map and lane guards leave the same effective
            // address in EDX and share one quantized transfer.
            bool inRun = fpRunActive;
            splitPairEdge = -1;
            quantizedHost = -1;
            List<int> genericEdges = ((store ? gqrValue : gqrValue >> 16) & 7) >= 4
                ? EmitQuantizedIntegerFast(ref op, store, indexed, update, one, gqrIndex, gqrValue, inRun)
                : EmitQuantizedFloatFast(ref op, store, indexed, update, one, gqrIndex, pc);
            // GQR selects a non-float type, the access is misaligned, crosses a
            // page or misses the RAM map: the shared handler.
            int continuation = length;
            ulong metadata = SlowMetadata(pc, retiredBefore, gqrIndex | (one ? 8 : 0), op.Rd, store, update, op.Ra);
            int handler = store ? HandlerQuantizedStore : HandlerQuantizedLoad;
            int host = quantizedHost, target = op.Rd;
            DeferStub(genericEdges, () => EmitSlowStubReload(metadata, continuation, handler, host, target));
            if (splitPairEdge >= 0)
            {
                Assembly.ICacheEntry pair = op;
                DeferStub(splitPairEdge, () =>
                {
                    List<int> slow = EmitQuantizedIntegerFast(ref pair, store, indexed, update, one, gqrIndex, gqrValue, inRun, split: true);
                    ReloadHostFpr(host, target);
                    int back = LongJump(); Patch(back, continuation);
                    DeferStub(slow, () => EmitSlowStubReload(metadata, continuation, handler, host, target));
                });
            }
            return true;
        }
    }
}
