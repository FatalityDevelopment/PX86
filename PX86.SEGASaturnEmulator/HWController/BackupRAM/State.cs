using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.HWController
{
    public partial class BackupRAM
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(Dirty);

        }

        internal void LoadState(BinaryReader reader)
        {
            Dirty = reader.ReadBoolean();
            Dirty = true;

        }
    }
}
