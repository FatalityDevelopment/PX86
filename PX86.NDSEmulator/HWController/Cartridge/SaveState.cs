using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Cartridge
    {
        internal void WriteState(BinaryWriter w, CPUIO arm9, CPUIO arm7)
        {
            StateData.Write(w, key);
            w.Write(hostX);
            w.Write(hostY);
            w.Write(cardX);
            w.Write(cardY);
            w.Write(key2Active);
            w.Write(AuxControl);
            w.Write(AuxData);
            w.Write(auxPending);
            w.Write(operation);
            w.Write(phase);
            w.Write(auxCycles);
            w.Write(cyclesRemaining);
            w.Write(wordCycles);
            w.Write(ROMControl);
            w.Write(address);
            w.Write(remaining);
            w.Write(readBase);
            StateData.Write(w, Command);
            w.Write(interruptOwner == null ? 0 : interruptOwner == arm9 ? 1 : 2);
            w.Write(secureAreaSize);
            w.Write(secureArea.AsSpan(0, secureAreaSize));
            if (NANDBase != 0) WriteNANDState(w);
        }
        internal void ReadState(BinaryReader r, CPUIO arm9, CPUIO arm7)
        {
            StateData.Read(r, key);
            hostX = r.ReadUInt64();
            hostY = r.ReadUInt64();
            cardX = r.ReadUInt64();
            cardY = r.ReadUInt64();
            key2Active = r.ReadBoolean();
            AuxControl = r.ReadUInt16();
            AuxData = r.ReadByte();
            auxPending = r.ReadByte();
            operation = r.ReadByte();
            phase = r.ReadByte();
            auxCycles = r.ReadInt32();
            cyclesRemaining = r.ReadInt32();
            wordCycles = r.ReadInt32();
            ROMControl = r.ReadUInt32();
            address = r.ReadUInt32();
            remaining = r.ReadUInt32();
            readBase = r.ReadUInt32();
            StateData.Read(r, Command);
            interruptOwner = r.ReadInt32() switch { 0 => null, 1 => arm9, 2 => arm7, _ => throw new InvalidDataException("Invalid cartridge interrupt owner") };
            int size = r.ReadInt32();
            if (size != 0 && size != 0x800) throw new InvalidDataException("Invalid secure area size");
            secureAreaSize = size;
            r.BaseStream.ReadExactly(secureArea.AsSpan(0, size));
            if (NANDBase != 0) ReadNANDState(r);
            else ResetNAND();
        }
    }
}
