namespace PX86.GameDatabase
{
    // A resolved media file. A null console is reserved for executables whose
    // target system cannot be determined from the file alone.
    public sealed class GameInfo
    {
        public byte? ConsoleType { get; init; }
        public string Console { get; init; } = string.Empty;
        public byte MediaType { get; init; }
        public string FilePath { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string LookupTitle { get; init; } = string.Empty;
        public string Serial { get; init; } = string.Empty;
        public string Region { get; init; } = string.Empty;
        public string Hash { get; init; } = string.Empty;
        public string[] Hashes { get; init; } = [];
        public long DatabaseId { get; init; }
        public byte[] Artwork { get; init; } = [];
    }
}
