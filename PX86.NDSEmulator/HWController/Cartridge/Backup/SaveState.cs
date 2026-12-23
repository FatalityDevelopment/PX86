using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Backup
    {
        internal void MarkRestored()
        {
            // A chip of other hardware than the file in its place is kept in memory alone.
            Path = sessionFile == null ? StoragePath(romDataPath, DeviceType) : sessionType == DeviceType ? sessionFile : string.Empty;
            Selection = "Save state";
            Dirty = dataSize != 0;
        }

        internal bool MatchesCartridgeNAND(uint nandBase) => nandBase == 0
            ? dataSize == 0 || addressBytes != 0
            : addressBytes == 0 && dataSize == 0x07A00000 - nandBase;

        internal void WriteState(BinaryWriter w)
        {
            w.Write(Data.Length);
            w.Write(Data);
            StateData.Write(w, page);
            StateData.Write(w, written);
            w.Write(Dirty);
            w.Write(flash);
            w.Write(fram);
            w.Write(small);
            w.Write(selected);
            w.Write(asleep);
            w.Write(writeEnable);
            w.Write(changed);
            w.Write(addressBytes);
            w.Write(pageSize);
            w.Write(position);
            w.Write(address);
            w.Write(pageBase);
            w.Write(busyCycles);
            w.Write(writeCount);
            w.Write(command);
            w.Write(protection);
            w.Write(pendingStatus);
        }
        internal void ReadState(BinaryReader r)
        {
            // Versions 1 and 2 already serialize capacity and complete device geometry.
            // Allocate/reuse the recorded size, not the currently selected size.
            int size = r.ReadInt32();
            if (size is not (0 or 512 or 8192 or 32768 or 65536 or 131072 or 262144 or 524288 or 1048576 or 2097152 or 8388608 or 16777216) ||
                r.BaseStream.Length - r.BaseStream.Position != size + page.Length + written.Length + 8 + 7 * 4 + 3)
                throw new InvalidDataException("Invalid cartridge backup state size");
            if (storage.Length < size) storage = new byte[size];
            dataSize = size;
            r.BaseStream.ReadExactly(Data);
            StateData.Read(r, page);
            StateData.Read(r, written);
            Dirty = r.ReadBoolean();
            flash = r.ReadBoolean();
            fram = r.ReadBoolean();
            small = r.ReadBoolean();
            selected = r.ReadBoolean();
            asleep = r.ReadBoolean();
            writeEnable = r.ReadBoolean();
            changed = r.ReadBoolean();
            addressBytes = r.ReadInt32();
            pageSize = r.ReadInt32();
            position = r.ReadInt32();
            address = r.ReadInt32();
            pageBase = r.ReadInt32();
            busyCycles = r.ReadInt32();
            writeCount = r.ReadInt32();
            command = r.ReadByte();
            protection = r.ReadByte();
            pendingStatus = r.ReadByte();
            bool valid = dataSize == 0
                ? !flash && !fram && !small && ((addressBytes == 0 && pageSize == 0) || (addressBytes == 2 && pageSize == 128))
                : addressBytes == 0
                    ? !flash && !fram && !small && pageSize == 0 && dataSize is (8388608 or 16777216)
                    : Capacity(DeviceType) == dataSize && !(flash && fram) && small == (dataSize == 512) &&
                      addressBytes == (small ? 1 : dataSize <= 65536 ? 2 : 3) &&
                      pageSize == (flash ? 256 : small ? 16 : dataSize == 8192 ? 32 : 128);
            if (!valid || position < 0 || busyCycles < 0 || writeCount < 0 ||
                (dataSize != 0 && (address < 0 || address >= dataSize || pageBase < 0 || pageBase >= dataSize)))
                throw new InvalidDataException("Invalid cartridge backup geometry");
            Error = string.Empty;
        }
    }
}
