using System.Runtime.InteropServices;

namespace PX86.N64Emulator.HWController
{
    // PIF RAM is available to SI/controller communication. Optional ROM backing
    // is retained, but normal cartridge startup does not require PIF firmware.
    public sealed unsafe partial class PIF : IDisposable
    {
        public const int ROMSize = 0x7c0;
        public const int RAMSize = 0x40;
        private readonly byte[] data = new byte[0x1000];
        private readonly Cartridge cartridge;
        private readonly GCHandle pin;
        public readonly byte* Memory;
        public readonly Controller controller = new();
        public string Error = string.Empty;
        public bool Loaded;

        public PIF(Cartridge gameCartridge)
        {
            cartridge = gameCartridge;
            pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            Memory = (byte*)pin.AddrOfPinnedObject();
        }

        public int Load(string path)
        {
            Loaded = false;
            Error = string.Empty;
            if (!File.Exists(path))
            {
                Error = "N64 PIF firmware is missing: " + path;
                return -2;
            }
            try
            {
                using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length != ROMSize)
                {
                    Error = "N64 PIF firmware must contain exactly 0x7C0 bytes.";
                    return -2;
                }
                file.ReadExactly(data.AsSpan(0, ROMSize));
                // Match the native-word backing convention of RDRAM and cartridge.
                for (int i = 0; i < ROMSize; i += 4)
                {
                    (data[i], data[i + 3]) = (data[i + 3], data[i]);
                    (data[i + 1], data[i + 2]) = (data[i + 2], data[i + 1]);
                }
                Loaded = true;
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = ex.Message;
                return -2;
            }
        }

        public void Reset()
        {
            Array.Clear(data, ROMSize, RAMSize);
            controller.Reset();
        }

        public byte ReadRAM(int address) => data[ROMSize + (address ^ 3)];
        public void WriteRAM(int address, byte value) => data[ROMSize + (address ^ 3)] = value;

        public void Dispose()
        {
            if (pin.IsAllocated)
                pin.Free();
        }
    }
}
