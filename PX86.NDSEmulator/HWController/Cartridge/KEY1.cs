using System;
using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Cartridge
    {
        private readonly uint[] key = new uint[0x412];

        private uint KeyFunction(uint value)
        {
            uint a = key[0x12 + (value >> 24)];
            uint b = key[0x112 + ((value >> 16) & 255)];
            uint c = key[0x212 + ((value >> 8) & 255)];
            uint d = key[0x312 + (value & 255)];
            return unchecked(((a + b) ^ c) + d);
        }

        private void Encrypt(ref uint lo, ref uint hi)
        {
            uint x = hi, y = lo;
            for (int i = 0; i < 16; i++)
            {
                uint z = key[i] ^ x;
                x = y ^ KeyFunction(z);
                y = z;
            }
            lo = x ^ key[16];
            hi = y ^ key[17];
        }

        private void Decrypt(ref uint lo, ref uint hi)
        {
            uint x = hi, y = lo;
            for (int i = 17; i >= 2; i--)
            {
                uint z = key[i] ^ x;
                x = y ^ KeyFunction(z);
                y = z;
            }
            lo = x ^ key[1];
            hi = y ^ key[0];
        }

        private void ApplyKey(uint* code)
        {
            Encrypt(ref code[1], ref code[2]);
            Encrypt(ref code[0], ref code[1]);
            for (int i = 0; i < 18; i++)
            {
                uint n = code[i & 1];
                key[i] ^= (n << 24) | ((n & 0xFF00) << 8) | ((n >> 8) & 0xFF00) | (n >> 24);
            }
            uint lo = 0, hi = 0;
            for (int i = 0; i < key.Length; i += 2)
            {
                Encrypt(ref lo, ref hi);
                key[i] = hi;
                key[i + 1] = lo;
            }
        }

        private void InitializeKey(int level)
        {
            uint id;
            fixed (byte* rom = ROM) id = *(uint*)(rom + 12);
            fixed (byte* bios = RAM.ARM7_BIOS)
            fixed (uint* destination = key)
                Buffer.MemoryCopy(bios + 0x30, destination, 0x1048, 0x1048);
            uint* code = stackalloc uint[3];
            code[0] = id;
            code[1] = id >> 1;
            code[2] = id << 1;
            ApplyKey(code);
            if (level >= 2) ApplyKey(code);
            code[1] <<= 1;
            code[2] >>= 1;
            if (level >= 3) ApplyKey(code);
        }

        private void PrepareSecureArea()
        {
            secureAreaSize = 0;
            if (ROMSize < 0x8000) return;
            // Decrypted dumps use the documented secure-area sentinel. Restore
            // the cartridge representation into a private buffer for BIOS boot.
            fixed (byte* rom = ROM)
            {
                uint* marker = (uint*)(rom + 0x4000);
                if (marker[0] != 0xE7FFDEFF || marker[1] != 0xE7FFDEFF) return;
                secureAreaSize = 0x800;
                fixed (byte* area = secureArea)
                {
                    Buffer.MemoryCopy(rom + 0x4000, area, 0x800, 0x800);
                    uint* words = (uint*)area;
                    words[0] = 0x72636E65; // encryObj, little-endian
                    words[1] = 0x6A624F79;
                    InitializeKey(3);
                    for (int i = 0; i < 0x200; i += 2) Encrypt(ref words[i], ref words[i + 1]);
                    InitializeKey(2);
                    Encrypt(ref words[0], ref words[1]);
                }
            }
        }
    }
}
