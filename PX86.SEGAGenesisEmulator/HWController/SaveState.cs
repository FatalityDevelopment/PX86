using System.IO;
using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class HWController
    {
        internal void WriteAudioState(BinaryWriter w)
        {
            w.Write(audioRemainder);
        }

        internal void ReadAudioState(BinaryReader r)
        {
            audioRemainder = r.ReadInt64();
            audioSynchronizedCount = 0;
            if (audioRemainder < 0 || audioRemainder >= cpuio.MasterClock)
                throw new InvalidDataException("Invalid Genesis audio clock remainder.");
        }

        internal void WriteState(BinaryWriter w)
        {
            cartridge.WriteState(w);
            w.Write(new ReadOnlySpan<byte>(RAM.MainRAM, RAM.SIZE_MAIN_RAM));
            w.Write(new ReadOnlySpan<byte>(RAM.Z80_RAM, RAM.SIZE_Z80_RAM));
            m68000.WriteState(w);
            z80.WriteState(w);
            cpuio.WriteState(w);
            controller.WriteState(w);
            vdp.WriteState(w);
            psg.WriteState(w);
            ym2612.WriteState(w);
            w.Write(audioRemainder);
        }

        internal void ReadState(BinaryReader r)
        {
            const int version = SaveStates.SaveState.FormatVersion;
            cartridge.ReadState(r, version);
            r.BaseStream.ReadExactly(new Span<byte>(RAM.MainRAM, RAM.SIZE_MAIN_RAM));
            r.BaseStream.ReadExactly(new Span<byte>(RAM.Z80_RAM, RAM.SIZE_Z80_RAM));
            m68000.ReadState(r);
            z80.ReadState(r, version);
            cpuio.ReadState(r, cartridge.PAL, cartridge.Overseas);
            controller.ReadState(r);
            vdp.ReadState(r, cartridge.PAL, version);
            psg.ReadState(r);
            ym2612.ReadState(r, version);
            audioRemainder = r.ReadInt64();
            audioSynchronizedCount = 0;
        }
    }
}
