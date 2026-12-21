namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SMPC
    {
        private const uint RetainedMagic = 0x43504D53u; // SMPC
        private const byte RetainedVersion = 1;
        private const int RetainedSize = 18;
        private string retainedFile = string.Empty;
        private bool retainedDirty;
        public string PersistenceError { get; private set; } = string.Empty;

        public int LoadRetained(string directory)
        {
            retainedFile = Path.Combine(directory, "SMPC.bin");
            PersistenceError = string.Empty;
            try
            {
                if (!File.Exists(retainedFile))
                {
                    Array.Clear(SMEM);
                    clockSet = false;
                    clockOffset = TimeSpan.Zero;
                    retainedDirty = false;
                    return 0;
                }

                using FileStream file = new(retainedFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                using BinaryReader reader = new(file);
                if (file.Length != RetainedSize || reader.ReadUInt32() != RetainedMagic || reader.ReadByte() != RetainedVersion)
                {
                    PersistenceError = "Invalid Saturn SMPC retained state: " + retainedFile;
                    return -2;
                }
                byte valid = reader.ReadByte();
                long ticks = reader.ReadInt64();
                if (valid > 1 || ticks < -DateTime.MaxValue.Ticks || ticks > DateTime.MaxValue.Ticks)
                {
                    PersistenceError = "Invalid Saturn SMPC RTC state: " + retainedFile;
                    return -2;
                }
                byte[] memory = reader.ReadBytes(SMEM.Length);
                if (memory.Length != SMEM.Length)
                {
                    PersistenceError = "Incomplete Saturn SMPC retained state: " + retainedFile;
                    return -2;
                }
                memory.CopyTo(SMEM, 0);
                clockSet = valid != 0;
                clockOffset = TimeSpan.FromTicks(ticks);
                retainedDirty = false;
                return 0;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                PersistenceError = "Saturn SMPC load failed: " + failure.Message;
                return -2;
            }
        }

        public int SaveRetained()
        {
            if (!retainedDirty) return 0;
            PersistenceError = string.Empty;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(retainedFile)!);
                string temporary = retainedFile + ".tmp";
                using (FileStream file = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    using BinaryWriter writer = new(file);
                    writer.Write(RetainedMagic);
                    writer.Write(RetainedVersion);
                    writer.Write((byte)(clockSet ? 1 : 0));
                    writer.Write(clockOffset.Ticks);
                    writer.Write(SMEM);
                    writer.Flush();
                    file.Flush(true);
                }
                File.Move(temporary, retainedFile, true);
                retainedDirty = false;
                return 0;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                PersistenceError = "Saturn SMPC save failed: " + failure.Message;
                return -2;
            }
        }
    }
}
