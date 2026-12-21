using PX86.SEGADreamcastEmulator.HWController;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.SaveStates
{
    // Save states of format 1: the whole machine as one stream, the memories and then every
    // module in turn.
    internal static unsafe class Format1
    {
        // What the state was saved with (format 2's media entry), or null.
        internal static byte[]? Media(byte[] stream)
        {
            using BinaryReader reader = new(new MemoryStream(stream, false));
            if (reader.ReadInt32() != 1) return null;
            reader.ReadString(); reader.ReadInt64(); reader.ReadBytes(32); reader.ReadString();
            return stream[4..(int)reader.BaseStream.Position];
        }

        internal static void Restore(HWController.HWController hw, byte[] stream)
        {
            using BinaryReader reader = new(new MemoryStream(stream, false));
            reader.BaseStream.Position = 4 + Media(stream)!.Length;
            reader.Get(RAM.CPU_REGISTERS_SH4);
            reader.Get(RAM.CPU_REGISTERS_ARM7);
            reader.BaseStream.ReadExactly(RAM.Bytes(RAM.MAIN_RAM));
            reader.BaseStream.ReadExactly(RAM.Bytes(RAM.PVR_VRAM));
            reader.BaseStream.ReadExactly(RAM.Bytes(RAM.AICA_RAM));
            reader.Get(RAM.FLASH);
            RestoreModules(hw, reader);
            if (reader.BaseStream.Position != reader.BaseStream.Length) throw new InvalidDataException("Invalid save-state length.");
        }

        internal static void RestoreModules(HWController.HWController hw, BinaryReader reader)
        {
            hw.sh4.ReadState(reader);
            hw.arm7.ReadState(reader);
            // The SH4's modules were one block, with the fields added later at its end.
            byte[] ccn = reader.ReadBytes(9116), ubc = reader.ReadBytes(25), bsc = reader.ReadBytes(54), cpg = reader.ReadBytes(14);
            byte[] dmac = reader.ReadBytes(68), intc = reader.ReadBytes(12), rtc = reader.ReadBytes(25), serial = reader.ReadBytes(20);
            byte[] timers = reader.ReadBytes(120), watchdogDue = reader.ReadBytes(8), rtcDue = reader.ReadBytes(12);
            byte[] userBreak = reader.ReadBytes(1), performance = reader.ReadBytes(36), timerControl = reader.ReadBytes(6);
            hw.ccn.LoadState([.. ccn, .. performance]);
            hw.ubc.LoadState([.. ubc, .. userBreak]);
            hw.bsc.LoadState(bsc);
            hw.cpg.LoadState([.. cpg, .. watchdogDue]);
            hw.dmac.LoadState(dmac);
            hw.intc.LoadState(intc);
            hw.rtc.LoadState([.. rtc, .. rtcDue]);
            hw.serial.LoadState(serial);
            hw.timers.LoadState([.. timers, .. timerControl]);
            hw.holly.ReadState(reader);
            hw.pvr.ReadState(reader);
            hw.maple.ReadState(reader);
            hw.gdrom.ReadState(reader);
            hw.aica.ReadState(reader);
            hw.aica.DropFinishedKeys();
            hw.flash.ReadState(reader);
            hw.StateLoaded();
        }
    }
}
