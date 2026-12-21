namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed partial class CDBlock
    {
        private readonly short[] cdda = new short[588 * 2 * 4];
        private int cddaRead, cddaWrite, cddaCount;
        private void ResetCDDA() { cddaRead = cddaWrite = cddaCount = 0; }
        private bool IsAudioPosition()
        {
            foreach (var track in disc.Tracks)
                if (position - 150 >= track.FileStart && position - 150 < track.End) return track.Audio;
            return false;
        }
        private void QueueCDDA(ReadOnlySpan<byte> sector)
        {
            for (int i = 0; i < 2352; i += 2)
            {
                if (cddaCount == cdda.Length) { cddaRead = (cddaRead + 2) % cdda.Length; cddaCount -= 2; }
                cdda[cddaWrite] = (short)(sector[i] | sector[i + 1] << 8);
                cddaWrite = (cddaWrite + 1) % cdda.Length; cddaCount++;
            }
        }
        internal void ReadCDDA(out short left, out short right)
        {
            left = right = 0;
            if (cddaCount < 2) return;
            left = cdda[cddaRead]; right = cdda[(cddaRead + 1) % cdda.Length];
            cddaRead = (cddaRead + 2) % cdda.Length; cddaCount -= 2;
        }
    }
}
