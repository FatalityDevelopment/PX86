using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.HWController
{
    public unsafe partial class HWController
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(soundPhase);
            writer.Write(DevelopmentSwitchPort);
            sh2Master.DumpState(writer);
            sh2Slave.DumpState(writer);
            m68000.DumpState(writer);
            masterOnChip.DumpState(writer);
            slaveOnChip.DumpState(writer);
            scu.DumpState(writer);
            smpc.DumpState(writer);
            backupRAM.DumpState(writer);
            expansionRAM.DumpState(writer);
            vdp1.DumpState(writer);
            vdp2.DumpState(writer);
            cdBlock.DumpState(writer);
            scsp.DumpState(writer);
            smpc.DumpAcquisitionState(writer);
            writer.Write(m68000.BusBusyClocks);

        }

        internal void LoadState(BinaryReader reader, int version)
        {
            soundPhase = reader.ReadInt64();
            DevelopmentSwitchPort = reader.ReadBoolean();
            sh2Master.LoadState(reader, version);
            sh2Slave.LoadState(reader, version);
            m68000.LoadState(reader);
            masterOnChip.LoadState(reader);
            slaveOnChip.LoadState(reader);
            scu.LoadState(reader);
            smpc.LoadState(reader);
            backupRAM.LoadState(reader);
            expansionRAM.LoadState(reader);
            vdp1.LoadState(reader);
            vdp2.LoadState(reader);
            cdBlock.LoadState(reader);
            scsp.LoadState(reader);
            smpc.LoadAcquisitionState(reader);
            m68000.BusBusyClocks = reader.ReadInt32();
            if (m68000.BusBusyClocks < 0 || m68000.BusBusyClocks > 1024)
                throw new InvalidDataException("Invalid sound CPU bus state.");

        }
    }
}
