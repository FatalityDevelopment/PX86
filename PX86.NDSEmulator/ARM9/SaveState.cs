using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.ARM9
{
    public unsafe partial class ARM9
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(Halted);
            w.Write(BusStalled);
            w.Write(CP15Control);
            w.Write(CP15DTCM);
            w.Write(CP15ITCM);
            w.Write(CP15DataCache);
            w.Write(CP15InstructionCache);
            w.Write(CP15WriteBuffer);
            w.Write(CP15DataPermissions);
            w.Write(CP15InstructionPermissions);
            w.Write(CP15DataLockdown);
            w.Write(CP15InstructionLockdown);
            StateData.Write(w, CP15Regions);
            w.Write(runState->Count);
            w.Write(runState->Address);
            w.Write(runState->Opcode);
        }
        internal void ReadState(BinaryReader r)
        {
            Halted = r.ReadBoolean();
            BusStalled = r.ReadBoolean();
            CP15Control = r.ReadUInt32();
            CP15DTCM = r.ReadUInt32();
            CP15ITCM = r.ReadUInt32();
            CP15DataCache = r.ReadUInt32();
            CP15InstructionCache = r.ReadUInt32();
            CP15WriteBuffer = r.ReadUInt32();
            CP15DataPermissions = r.ReadUInt32();
            CP15InstructionPermissions = r.ReadUInt32();
            CP15DataLockdown = r.ReadUInt32();
            CP15InstructionLockdown = r.ReadUInt32();
            StateData.Read(r, CP15Regions);
            runState->Count = r.ReadInt64();
            runState->Address = r.ReadUInt32();
            runState->Opcode = r.ReadUInt32();
            int bank = (*CPSR & 31) switch { 0x11 => 1, 0x12 => 2, 0x13 => 3, 0x17 => 4, 0x1B => 5, _ => 0 };
            SPSR = bank == 0 ? null : banked + bank * 3 + 2;
            for (int i = 0; i < RegionCaches.Length; i++) { Array.Clear(RegionCaches[i]); Array.Clear(RegionXCaches[i]); Array.Clear(DecodedPages[i]); }
            CacheCounter = RecacheCounter = 0;
            LastError = string.Empty;
            tlb.ResetMappings();
            tlb.MapTCM(CP15Control, CP15DTCM, CP15ITCM);
        }
    }
}
