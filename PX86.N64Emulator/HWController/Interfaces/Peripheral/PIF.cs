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
        public bool ControllerPakEnabled;
        private readonly byte[] controllerPak = new byte[0x8000];
        private bool controllerPakDirty;
        private readonly string controllerPakPath = Path.Combine(AppContext.BaseDirectory,
            "Devices", "Consoles", "Nintendo 64", "ControllerPaks", "Port1.mpk");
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

        public bool LoadControllerPak()
        {
            Error = string.Empty;
            if (!File.Exists(controllerPakPath))
                return true;
            try
            {
                using FileStream file = new(controllerPakPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length != controllerPak.Length)
                {
                    Error = "N64 Controller Pak must contain 32768 bytes: " + controllerPakPath;
                    return false;
                }
                file.ReadExactly(controllerPak);
                controllerPakDirty = false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = ex.Message;
                return false;
            }
        }

        public bool FlushControllerPak()
        {
            if (!controllerPakDirty)
                return true;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(controllerPakPath)!);
                File.WriteAllBytes(controllerPakPath, controllerPak);
                controllerPakDirty = false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = ex.Message;
                return false;
            }
        }

        public void Dispose()
        {
            FlushControllerPak();
            if (pin.IsAllocated)
                pin.Free();
        }
    }
}
