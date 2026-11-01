namespace PX86.SNESEmulator.SMP
{
    public unsafe partial class SMP
    {
        private bool branchTaken;

        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(runState->Count);
            writer.Write(runState->Opcode);
            writer.Write(runState->Stopped);
            writer.Write(runState->Waiting);
            writer.Write(branchTaken);
            writer.Write(Memory.RAM.CPU_REGISTERS_SMP);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            runState->Count = reader.ReadInt64();
            runState->Opcode = reader.ReadByte();
            runState->Stopped = reader.ReadBoolean();
            runState->Waiting = reader.ReadBoolean();
            branchTaken = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(Memory.RAM.CPU_REGISTERS_SMP);
            runState->GlobalIndex = GPr[PC].u16;
        }

        // SPC700 instruction cycles with conditional branches NOT taken.
        private static readonly byte[] InstructionCycles =
        [
            2,8,4,5,3,4,3,6,2,6,5,4,5,4,6,8,
            2,8,4,5,4,5,5,6,5,5,6,5,2,2,4,6,
            2,8,4,5,3,4,3,6,2,6,5,4,5,4,5,4,
            2,8,4,5,4,5,5,6,5,5,6,5,2,2,3,8,
            2,8,4,5,3,4,3,6,2,6,4,4,5,4,6,6,
            2,8,4,5,4,5,5,6,5,5,4,5,2,2,4,3,
            2,8,4,5,3,4,3,6,2,6,4,4,5,4,5,5,
            2,8,4,5,4,5,5,6,5,5,5,5,2,2,3,6,
            2,8,4,5,3,4,3,6,2,6,5,4,5,2,4,5,
            2,8,4,5,4,5,5,6,5,5,5,5,2,2,12,5,
            3,8,4,5,3,4,3,6,2,6,4,4,5,2,4,4,
            2,8,4,5,4,5,5,6,5,5,5,5,2,2,3,4,
            3,8,4,5,4,5,4,7,2,5,6,4,5,2,4,9,
            2,8,4,5,5,6,6,7,4,5,5,5,2,2,6,3,
            2,8,4,5,3,4,3,6,2,4,5,3,4,3,4,3,
            2,8,4,5,4,5,5,6,3,4,5,4,2,2,4,3
        ];

        private static bool ConditionalBranch(byte opcode) =>
            (opcode & 0x1F) == 0x10 || (opcode & 0x0F) == 3 ||
            opcode is 0x2E or 0x6E or 0xDE or 0xFE;
    }
}
