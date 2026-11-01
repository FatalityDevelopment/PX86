using PX86;
using System;
using System.IO;
using System.Linq;

namespace PX86.PS2Emulator.HWController
{
    internal static class Usb
    {
        internal static UsbKeyboard Keyboard => SIO2.KeyboardPad.UsbKeyboard;
        public static bool KeyboardInserted { get; private set; }
        internal static void RestoreKeyboardAttachment(bool connected) => KeyboardInserted = connected;
        public static bool HeadsetInserted { get; private set; }
        public static bool MassStorageInserted { get; private set; }
        public static string MassStoragePath { get; private set; } = "";

        public static void Configure(
            bool keyboardInserted = true,
            bool headsetInserted = false,
            bool massStorageInserted = false,
            string massStoragePath = "")
        {
            KeyboardInserted = keyboardInserted;
            HeadsetInserted = headsetInserted;
            MassStoragePath = NormalizeMassStoragePath(massStoragePath);
            MassStorageInserted = massStorageInserted || MassStoragePath.Length != 0;

            if (MassStorageInserted && MassStoragePath.Length == 0)
                MassStorageInserted = false;

            Ohci.RefreshRootHub();
        }

        public static bool IsRootPortConnected(int zeroBasedPort)
        {
            // Do not enumerate nonexistent devices. Audio/storage transports will
            // attach here when their implementations exist.
            return zeroBasedPort == 0 && KeyboardInserted;
        }

        public static string Summary()
        {
            string mass = MassStorageInserted
                ? $"inserted path=\"{MassStoragePath}\""
                : "not inserted";

            return $"USB keyboard={(KeyboardInserted ? "inserted" : "not inserted")}, " +
                   $"headset={(HeadsetInserted ? "requested (not implemented)" : "not inserted")}, " +
                   $"massStorage={mass} (not implemented)";
        }

        private static string NormalizeMassStoragePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return "";

            string fullPath = Path.GetFullPath(path.Trim('"'));

            bool exists = Directory.Exists(fullPath);
            bool driveRootExists = DriveInfo.GetDrives().Any(d =>
                string.Equals(
                    Path.GetFullPath(d.RootDirectory.FullName).TrimEnd('\\'),
                    fullPath.TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase));

            if (!exists && !driveRootExists)
                return "";

            return fullPath;
        }
    }
}
