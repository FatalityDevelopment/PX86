using PX86;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal class LoadFile
    {
        private readonly FileIO fileIO;

        public LoadFile(FileIO fileIO)
        {
            this.fileIO = fileIO ?? throw new ArgumentNullException(nameof(fileIO));
        }

        public bool TryLoad(string path, out ReadOnlySpan<byte> data)
        {
            return fileIO.TryOpen(path, out data);
        }

        public bool TryLoadBytes(string path, out byte[] bytes)
        {
            bytes = null;

            if (!TryLoad(path, out ReadOnlySpan<byte> data))
                return false;

            bytes = data.ToArray();
            return true;
        }

        public bool TryLoadElf(string path, out ReadOnlySpan<byte> elfData)
        {
            if (!TryLoad(path, out elfData))
                return false;

            if (elfData.Length < 4)
            {
                elfData = default;
                return false;
            }

            if (elfData[0] != 0x7F || elfData[1] != 0x45 || elfData[2] != 0x4C || elfData[3] != 0x46)
            {
                elfData = default;
                return false;
            }

            return true;
        }
    }
}
