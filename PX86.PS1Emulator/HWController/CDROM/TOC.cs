namespace PX86.PS1Emulator.HWController
{
    public sealed partial class CDROM
    {
        private bool ValidQPoint(byte point)
        {
            if (point is 0xA0 or 0xA1 or 0xA2) return true;
            return (point & 15) <= 9 && (point >> 4) <= 9 &&
                FromBcd(point) >= 1 && FromBcd(point) <= (cue?.Tracks.Count ?? 1);
        }

        private void ReadLeadInQ()
        {
            Array.Clear(response, 0, 11);
            int trackNumber = qPoint == 0xA1 ? (cue?.Tracks.Count ?? 1) :
                qPoint >= 0xA0 ? 1 : FromBcd(qPoint);
            bool audio = cue?.Tracks[trackNumber - 1].Audio == true;
            response[0] = audio ? (byte)0x01 : (byte)0x41;
            response[2] = qPoint;
            if (qPoint == 0xA0)
            {
                response[7] = 1;
                response[8] = discType;
            }
            else if (qPoint == 0xA1)
                response[7] = Bcd(trackNumber);
            else
            {
                int absolute = (qPoint == 0xA2 ? sectors : (cue?.Tracks[trackNumber - 1].Start ?? 0)) + 150;
                response[7] = Bcd(absolute / 4500);
                response[8] = Bcd(absolute / 75 % 60);
                response[9] = Bcd(absolute % 75);
            }
            responseCount = 11;
        }
    }
}
