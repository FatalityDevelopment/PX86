using PX86;
using System;
using System.IO;

namespace PX86.PS2Emulator.HWController
{
    // What is plugged into the two root ports: the keyboard in the first, the storage stick in
    // the second.
    internal static class Usb
    {
        // A stick that takes another's place leaves the port empty for half a second, so that the
        // console sees it go and come.
        private const int ReplugFrames = 500;

        internal static UsbKeyboard Keyboard => SIO2.KeyboardPad.UsbKeyboard;
        public static bool KeyboardInserted { get; private set; }
        internal static void RestoreKeyboardAttachment(bool connected) => KeyboardInserted = connected;

        internal static readonly UsbStorage Storage = new();
        private static (string Path, bool Folder, long Size, bool ReadOnly) storageSetting = ("", false, 0, false);
        private static int replugFrames;

        // The device in a root port, null when the port is empty.
        internal static UsbDevice? Device(int port) => port == 0
            ? KeyboardInserted ? Keyboard : null
            : Storage.Medium != null && replugFrames == 0 ? Storage : null;

        // storageSize: what a folder reports; an image has its own.
        // live: the console is switched on. Otherwise the stick is opened when it is.
        public static void Configure(bool keyboardInserted, string storagePath, bool storageFolder, long storageSize, bool storageReadOnly, bool live)
        {
            KeyboardInserted = keyboardInserted;
            var setting = (storagePath, storageFolder, storageFolder ? storageSize : 0, storageReadOnly);
            if (setting != storageSetting)
            {
                CloseStorage();
                // The old stick leaves its port before the new one comes.
                Ohci.RefreshRootHub();
                storageSetting = setting;
                if (live) OpenStorage(Ohci.Running ? ReplugFrames : 0);
            }
            Ohci.RefreshRootHub();
        }

        // Plugs in what the settings name. The host's files are read anew each time.
        internal static void OpenStorage(int delay = 0)
        {
            CloseStorage();
            if (storageSetting.Path.Length == 0) return;
            try
            {
                StorageMedium medium = storageSetting.Folder ? new FolderMedium(storageSetting.Path, storageSetting.ReadOnly, storageSetting.Size)
                    : new ImageMedium(storageSetting.Path, storageSetting.ReadOnly);
                Storage.Insert(medium);
                replugFrames = delay;
                ConsoleOutput.PrintLine(ConsoleColor.Green, $"[USB] Storage: \"{medium.Path}\", {medium.Sectors >> 11} MB{(medium.ReadOnly ? ", write-protected" : "")}");
            }
            catch (DirectoryNotFoundException) { } // the default folder need not be there
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "[USB] Storage not connected: " + error.Message);
            }
        }

        // Everything the console wrote is in the host's files when this returns.
        internal static void CloseStorage()
        {
            Storage.Remove();
            replugFrames = 0;
        }

        internal static void Frame()
        {
            if (replugFrames != 0 && --replugFrames == 0) Ohci.RefreshRootHub();
            Storage.Frame();
        }

        // ---- Save states -------------------------------------------------------------------------
        // The contents stay on the host. A state made with the same contents goes on with the stick
        // where it was; after any change the stick is plugged in anew, since what the console
        // remembers of its file system no longer holds.
        internal static void SaveStorage(BinaryWriter writer)
        {
            Storage.FlushMedium();
            writer.Write(replugFrames);
            writer.Write(Storage.Medium?.Stamp ?? "");
            Storage.Save(writer);
        }

        internal static bool LoadStorage(BinaryReader? reader)
        {
            string stamp = "";
            replugFrames = 0;
            if (reader != null)
            {
                replugFrames = reader.ReadInt32();
                stamp = reader.ReadString();
                if (replugFrames is < 0 or > ReplugFrames || !Storage.Load(reader)) { replugFrames = 0; Storage.PowerOn(); return false; }
            }
            if (Storage.Medium == null || stamp == Storage.Medium.Stamp) return true;
            Storage.PowerOn();
            replugFrames = ReplugFrames;
            return true;
        }
    }
}
