using System.Buffers.Binary;
using System.Text;

namespace PX86
{
    public enum GameFileKind { Image, Cue, Gdi, Chd, Rvz, Executable }

    // How a game file is stored, by what is in it.
    public static class GameFile
    {
        private const int LargestSheet = 0x10000;

        public static GameFileKind KindOf(string path)
        {
            try
            {
                using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] buffer = new byte[(int)Math.Min(file.Length, LargestSheet)];
                ReadOnlySpan<byte> head = buffer.AsSpan(0, file.ReadAtLeast(buffer, buffer.Length, false));
                if (head.StartsWith("MComprHD"u8)) return GameFileKind.Chd;
                if (head.StartsWith("RVZ\u0001"u8)) return GameFileKind.Rvz;
                if (head.StartsWith("PS-X EXE"u8) || head.StartsWith("XBEH"u8) || head.StartsWith("\u007fELF"u8) || MediaIdentifier.IsDol(head, file.Length)) return GameFileKind.Executable;
                if (file.Length > LargestSheet || head.Contains((byte)0)) return GameFileKind.Image;
                string text = Encoding.UTF8.GetString(head);
                return MediaIdentifier.CueLine.IsMatch(text) ? GameFileKind.Cue : MediaIdentifier.GdiData.IsMatch(text) ? GameFileKind.Gdi : GameFileKind.Image;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return GameFileKind.Image; }
        }

        // A sector of a raw CD image starts with this; its mode says where the data is.
        internal static bool IsRawSector(ReadOnlySpan<byte> sector) => sector.Length >= 16 && BinaryPrimitives.ReadUInt32LittleEndian(sector) == 0xFFFFFF00 &&
            BinaryPrimitives.ReadUInt64LittleEndian(sector[4..]) == 0x00FFFFFFFFFFFFFF;
    }
}
