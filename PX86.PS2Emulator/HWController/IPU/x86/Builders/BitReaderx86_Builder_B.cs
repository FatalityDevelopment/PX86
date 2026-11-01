using PX86;
using PX86.PS2Emulator.HWController.X86;
using static PX86.PS2Emulator.HWController.X86.IPUX64Assembler;

namespace PX86.PS2Emulator.HWController
{
    internal static partial class BitReaderx86_Builder
    {
        internal static void EmitB(IPUX64Assembler a)
        {
            a.Align(16, 0x90);
            a.Label("?DecodeCursorEnsure@@YA_NPEAUDecodeCursor@@H@Z");
            a.I(Op.Push, O.Reg64(R.R14));
            a.I(Op.Push, O.Reg64(R.RSI));
            a.I(Op.Push, O.Reg64(R.RDI));
            a.I(Op.Push, O.Reg64(R.RBP));
            a.I(Op.Push, O.Reg64(R.RBX));
            a.I(Op.Sub, O.Reg64(R.RSP), O.Imm64(32L));
            a.I(Op.Cmp, O.Mem(8, R.RCX, 60), O.Imm64(0L));
            a.I(Op.Je, O.Lab(".LBB23_2"));
            a.Label(".LBB23_14");
            a.I(Op.Xor, O.Reg32(R.RDI), O.Reg32(R.RDI));
            a.Label(".LBB23_15");
            a.I(Op.Mov, O.Reg32(R.RAX), O.Reg32(R.RDI));
            a.I(Op.Add, O.Reg64(R.RSP), O.Imm64(32L));
            a.I(Op.Pop, O.Reg64(R.RBX));
            a.I(Op.Pop, O.Reg64(R.RBP));
            a.I(Op.Pop, O.Reg64(R.RDI));
            a.I(Op.Pop, O.Reg64(R.RSI));
            a.I(Op.Pop, O.Reg64(R.R14));
            a.I(Op.Ret);
            a.Label(".LBB23_2");
            a.I(Op.Mov, O.Reg64(R.RSI), O.Reg64(R.RCX));
            a.I(Op.Mov, O.Reg32(R.RAX), O.Mem(32, R.RCX, 12));
            a.I(Op.Mov, O.Reg32(R.RCX), O.Mem(32, R.RCX, 24));
            a.I(Op.Lea, O.Reg32(R.RBP), O.Mem(0, R.RDX, R.RAX, 1, 0));
            a.I(Op.Add, O.Reg32(R.RBP), O.Imm64(7L));
            a.I(Op.Sar, O.Reg32(R.RBP), O.Imm64(3L));
            a.I(Op.Sub, O.Reg32(R.RCX), O.Mem(32, R.RSI, 8));
            a.I(Op.Mov, O.Reg8(R.RDI), O.Imm64(1L));
            a.I(Op.Cmp, O.Reg32(R.RCX), O.Reg32(R.RBP));
            a.I(Op.Jge, O.Lab(".LBB23_15"));
            a.I(Op.Mov, O.Reg64(R.RBX), O.Mem(64, R.RSI, 0));
            a.I(Op.Xor, O.Reg32(R.R14), O.Reg32(R.R14));
            a.Align(16, 0x90);
            a.Label(".LBB23_4");
            a.I(Op.Cmp, O.Mem(32, R.RBX, 192), O.Imm64(0L));
            a.I(Op.Je, O.Lab(".LBB23_9"));
            a.I(Op.Mov, O.Reg32(R.RAX), O.Mem(32, R.RBX, 184));
            a.I(Op.Lea, O.Reg32(R.RCX), O.Mem(0, R.RAX, R.RAX, 1, 0));
            a.I(Op.Movsxd, O.Reg64(R.RCX), O.Reg32(R.RCX));
            a.I(Op.Mov, O.Reg64(R.RDX), O.Mem(64, R.RBX, R.RCX, 8, 200));
            a.I(Op.Lea, O.Reg32(R.RAX), O.MemIndex(0, R.RAX, 2, 1));
            a.I(Op.Cdqe);
            a.I(Op.Mov, O.Reg64(R.R8), O.Mem(64, R.RBX, R.RAX, 8, 200));
            a.I(Op.Mov, O.Mem(64, R.RBX, R.RAX, 8, 200), O.Imm64(0L));
            a.I(Op.Mov, O.Mem(64, R.RBX, R.RCX, 8, 200), O.Imm64(0L));
            a.I(Op.Mov, O.Reg32(R.RAX), O.Mem(32, R.RBX, 184));
            a.I(Op.Mov, O.Reg32(R.RCX), O.Mem(32, R.RBX, 192));
            a.I(Op.Inc, O.Reg32(R.RAX));
            a.I(Op.Cmp, O.Reg32(R.RAX), O.Imm64(8L));
            a.I(Op.Cmove, O.Reg32(R.RAX), O.Reg32(R.R14));
            a.I(Op.Mov, O.Mem(32, R.RBX, 184), O.Reg32(R.RAX));
            a.I(Op.Dec, O.Reg32(R.RCX));
            a.I(Op.Mov, O.Mem(32, R.RBX, 192), O.Reg32(R.RCX));
            a.I(Op.Cmp, O.Reg32(R.RCX), O.Imm64(1L));
            a.I(Op.Jg, O.Lab(".LBB23_7"));
            a.I(Op.Mov, O.Mem(8, R.RBX, 47), O.Imm64(1L));
            a.I(Op.Or, O.Mem(8, R.RBX, 42092), O.Imm64(2L));
            a.Label(".LBB23_7");
            a.I(Op.Mov, O.Reg64(R.RCX), O.Reg64(R.RBX));
            a.I(Op.Call, O.Lab("?ReaderAppendQword@@YA_NPEAUIPUState@@_K1@Z"));
            a.I(Op.Test, O.Reg8(R.RAX), O.Reg8(R.RAX));
            a.I(Op.Je, O.Lab(".LBB23_10"));
            a.I(Op.Mov, O.Reg32(R.RAX), O.Mem(32, R.RSI, 24));
            a.I(Op.Add, O.Reg32(R.RAX), O.Imm64(16L));
            a.I(Op.Mov, O.Mem(32, R.RSI, 24), O.Reg32(R.RAX));
            a.I(Op.Mov, O.Mem(32, R.RSI, 56), O.Imm64(0L));
            a.I(Op.Sub, O.Reg32(R.RAX), O.Mem(32, R.RSI, 8));
            a.I(Op.Cmp, O.Reg32(R.RAX), O.Reg32(R.RBP));
            a.I(Op.Jl, O.Lab(".LBB23_4"));
            a.I(Op.Jmp, O.Lab(".LBB23_15"));
            a.Label(".LBB23_9");
            a.I(Op.Mov, O.Mem(8, R.RBX, 47), O.Imm64(1L));
            a.I(Op.Or, O.Mem(8, R.RBX, 42092), O.Imm64(2L));
            a.Label(".LBB23_10");
            a.I(Op.Mov, O.Mem(8, R.RSI, 60), O.Imm64(1L));
            a.I(Op.Mov, O.Reg64(R.RAX), O.Mem(64, R.RSI, 0));
            a.I(Op.Mov, O.Reg64(R.RCX), O.Mem(64, R.RSI, 40));
            a.I(Op.Cmp, O.Mem(64, R.RAX, 536), O.Reg64(R.RCX));
            a.I(Op.Jge, O.Lab(".LBB23_12"));
            a.I(Op.Mov, O.Mem(64, R.RAX, 536), O.Reg64(R.RCX));
            a.Label(".LBB23_12");
            a.I(Op.Mov, O.Mem(8, R.RAX, 545), O.Imm64(1L));
            a.I(Op.Cmp, O.Mem(8, R.RAX, 547), O.Imm64(0L));
            a.I(Op.Je, O.Lab(".LBB23_14"));
            a.I(Op.Mov, O.Mem(8, R.RAX, 544), O.Imm64(1L));
            a.I(Op.Jmp, O.Lab(".LBB23_14"));
        }
    }
}
