using Microsoft.Win32.SafeHandles;

namespace PX86.XBOXEmulator.HWController
{
    // A battery-backed memory's file. While a game runs it is held open and only written to; the disk
    // is waited for when the console pauses or stops.
    internal sealed class BatteryFile
    {
        private SafeFileHandle? handle;

        internal void Open(string path)
        {
            Close();
            try { handle = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { handle = null; }
        }
        internal bool Write(ReadOnlySpan<byte> data)
        {
            if (handle == null) return false;
            try { RandomAccess.Write(handle, data, 0); return true; }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { return false; }
        }
        internal void Close() { handle?.Dispose(); handle = null; }

        internal static void Replace(string path, ReadOnlySpan<byte> data)
        {
            // Replace only after the new contents have been written successfully.
            string temporary = path + ".tmp";
            using (FileStream file = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            { file.Write(data); file.Flush(true); }
            File.Move(temporary, path, true);
        }
    }
}
