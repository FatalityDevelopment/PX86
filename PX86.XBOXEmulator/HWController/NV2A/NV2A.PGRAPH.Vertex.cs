namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        // Kelvin index engine state and current vertex attributes (VAB).
        // IDX_STATE_A bit 24 is the polygon edge flag; bits 0..15 enable arrays.
        private uint kelvinIndexStateA, kelvinIndexStateB;
        private readonly uint[] kelvinVertexAttributes = new uint[16 * 4];
        private readonly uint[] kelvinXfInput = new uint[4];

        internal bool KelvinEdgeFlag => (kelvinIndexStateA & 0x01000000) != 0;
        internal uint KelvinVertexAttribute(uint attribute, uint component) => kelvinVertexAttributes[attribute * 4 + component];

        private void ResetKelvinVertexState()
        {
            kelvinIndexStateA = kelvinIndexStateB = 0;
            Array.Clear(kelvinVertexAttributes);
            for (int i = 3; i < kelvinVertexAttributes.Length; i += 4) kelvinVertexAttributes[i] = 0x3F800000;
            Array.Clear(kelvinXfInput);
        }

        private void SetKelvinVertexFormat(uint attribute, uint count)
        {
            uint mask = 1u << (int)attribute;
            kelvinIndexStateA = (kelvinIndexStateA & ~mask) | (count != 0 ? mask : 0u);
            uint words = 0;
            for (int i = 0; i < 16; i++)
            {
                uint format = kelvinVertexFormats[i];
                uint components = (format >> 4) & 15;
                if (components == 0) continue;
                words += (format & 15) switch
                {
                    0 or 4 or 6 => 1u,
                    1 or 5 => (components + 1) / 2,
                    _ => components
                };
            }
            kelvinIndexStateB = (kelvinIndexStateB & ~0xFCFCu) | ((words & 63) << 2);
        }

        private static uint KelvinFloatBits(float value) => *(uint*)&value;

        private void SetKelvinAttribute(uint attribute, uint component, uint data)
        {
            uint index = attribute * 4 + component;
            kelvinVertexAttributes[index] = data;
            if (component == 0)
            {
                kelvinVertexAttributes[index + 1] = 0;
                kelvinVertexAttributes[index + 2] = 0;
                kelvinVertexAttributes[index + 3] = 0x3F800000;
            }
            kelvinIndexStateB &= ~0xFC00u;
        }

        private int KelvinAttributeFloat(uint attribute, uint component, uint count, uint data)
        {
            SetKelvinAttribute(attribute, component, data);
            return attribute == 0 && component + 1 == count ? SubmitKelvinImmediate() : 0;
        }

        private int KelvinAttributeShort(uint attribute, uint component, uint count, uint data, bool normalized)
        {
            for (uint i = 0; i < 2 && component + i < count; i++)
            {
                short value = unchecked((short)(data >> (int)(16 * i)));
                float result = normalized ? (2 * value + 1) / 65535f : value;
                SetKelvinAttribute(attribute, component + i, KelvinFloatBits(result));
            }
            return attribute == 0 && component + 2 >= count ? SubmitKelvinImmediate() : 0;
        }

        private int KelvinAttributeByte(uint attribute, uint data)
        {
            for (uint component = 0; component < 4; component++)
            {
                uint value = (data >> (int)(component * 8)) & 255;
                SetKelvinAttribute(attribute, component, KelvinFloatBits(value / 255f));
            }
            return attribute == 0 ? SubmitKelvinImmediate() : 0;
        }

        private int KelvinVertexMethod(uint method, uint data)
        {
            switch (method)
            {
                case >= 0x1500 and < 0x150C:
                    return KelvinAttributeFloat(0, (method - 0x1500) / 4, 3, data);
                case >= 0x1518 and < 0x1528:
                    return KelvinAttributeFloat(0, (method - 0x1518) / 4, 4, data);
                case >= 0x1530 and < 0x153C:
                    return KelvinAttributeFloat(2, (method - 0x1530) / 4, 3, data);
                case >= 0x1540 and < 0x1548:
                    return KelvinAttributeShort(2, (method - 0x1540) / 2, 3, data, true);
                case >= 0x1550 and < 0x1560:
                    return KelvinAttributeFloat(3, (method - 0x1550) / 4, 4, data);
                case >= 0x1560 and < 0x156C:
                    return KelvinAttributeFloat(3, (method - 0x1560) / 4, 3, data);
                case 0x156C:
                    return KelvinAttributeByte(3, data);
                case >= 0x1570 and < 0x1580:
                    return KelvinAttributeFloat(4, (method - 0x1570) / 4, 4, data);
                case >= 0x1580 and < 0x158C:
                    return KelvinAttributeFloat(4, (method - 0x1580) / 4, 3, data);
                case 0x158C:
                    return KelvinAttributeByte(4, data);
                case >= 0x1590 and < 0x1598:
                    return KelvinAttributeFloat(9, (method - 0x1590) / 4, 2, data);
                case 0x1598:
                    return KelvinAttributeShort(9, 0, 2, data, false);
                case >= 0x15A0 and < 0x15B0:
                    return KelvinAttributeFloat(9, (method - 0x15A0) / 4, 4, data);
                case >= 0x15B0 and < 0x15B8:
                    return KelvinAttributeShort(9, (method - 0x15B0) / 2, 4, data, false);
                case >= 0x15B8 and < 0x15C0:
                    return KelvinAttributeFloat(10, (method - 0x15B8) / 4, 2, data);
                case 0x15C0:
                    return KelvinAttributeShort(10, 0, 2, data, false);
                case >= 0x15C8 and < 0x15D8:
                    return KelvinAttributeFloat(10, (method - 0x15C8) / 4, 4, data);
                case >= 0x15D8 and < 0x15E0:
                    return KelvinAttributeShort(10, (method - 0x15D8) / 2, 4, data, false);
                case >= 0x15E0 and < 0x15E8:
                    return KelvinAttributeFloat(11, (method - 0x15E0) / 4, 2, data);
                case 0x15E8:
                    return KelvinAttributeShort(11, 0, 2, data, false);
                case >= 0x15F0 and < 0x1600:
                    return KelvinAttributeFloat(11, (method - 0x15F0) / 4, 4, data);
                case >= 0x1600 and < 0x1608:
                    return KelvinAttributeShort(11, (method - 0x1600) / 2, 4, data, false);
                case >= 0x1608 and < 0x1610:
                    return KelvinAttributeFloat(12, (method - 0x1608) / 4, 2, data);
                case 0x1610:
                    return KelvinAttributeShort(12, 0, 2, data, false);
                case >= 0x1620 and < 0x1630:
                    return KelvinAttributeFloat(12, (method - 0x1620) / 4, 4, data);
                case >= 0x1630 and < 0x1638:
                    return KelvinAttributeShort(12, (method - 0x1630) / 2, 4, data, false);
                case 0x1698:
                    return KelvinAttributeFloat(5, 0, 1, data);
                case 0x169C:
                    return KelvinAttributeFloat(1, 0, 1, data);
                case >= 0x16A0 and < 0x16A8:
                    return KelvinAttributeFloat(1, (method - 0x16A0) / 4, 2, data);
                case >= 0x16B0 and < 0x16BC:
                    return KelvinAttributeFloat(1, (method - 0x16B0) / 4, 3, data);
                case >= 0x16C0 and < 0x16D0:
                    return KelvinAttributeFloat(1, (method - 0x16C0) / 4, 4, data);
                case 0x16BC:
                    if (data > 1) return -2;
                    kelvinIndexStateA = (kelvinIndexStateA & ~0x01000000u) | (data << 24);
                    kelvinIndexStateB &= ~0xFC00u;
                    return 0;
                case >= 0x16D0 and < 0x16E0:
                    graphConstants[0x3F * 4 + (method - 0x16D0) / 4] = data; constantsChanged = true;
                    return 0;
                case >= 0x16E0 and < 0x1710:
                    graphConstants[0x3C * 4 + (method - 0x16E0) / 4] = data; constantsChanged = true;
                    return 0;
                case 0x1710:
                case 0x1714:
                    if (data != 0) return -2;
                    kelvinIndexStateB &= ~0xFC00u;
                    return 0;
                case 0x1718:
                case 0x171C:
                    if (data != 0) return -2;
                    if (method == 0x171C && WaitForSurfaceWork((int)method)) return 1;
                    kelvinXfInput[2] = kelvinXfInput[3] = data;
                    return 0;
                case >= 0x1880 and < 0x1900:
                    return KelvinAttributeFloat((method - 0x1880) / 8, ((method - 0x1880) & 4) / 4, 2, data);
                case >= 0x1900 and < 0x1940:
                    return KelvinAttributeShort((method - 0x1900) / 4, 0, 2, data, false);
                case >= 0x1940 and < 0x1980:
                    return KelvinAttributeByte((method - 0x1940) / 4, data);
                case >= 0x1980 and < 0x1A00:
                    return KelvinAttributeShort((method - 0x1980) / 8, ((method - 0x1980) & 4) / 2, 4, data, false);
                case >= 0x1A00 and < 0x1B00:
                    return KelvinAttributeFloat((method - 0x1A00) / 16, ((method - 0x1A00) & 15) / 4, 4, data);
                default:
                    return -2;
            }
        }
    }
}
