using System;
using System.Text;

namespace PX86
{
    public static unsafe partial class SPC700
    {
        

        

        

        public static unsafe string SelfTest()
        {
            byte[] TestBytes =
        [
            0x00, 0x01, 0x02, 0x9D, 0x03, 0xE6, 0xEE, 0x04, 0x2F, 0x05, 0x78, 0x58, 0x06, 0x07, 0x0A, 0x08,
            0x53, 0x09, 0x9C, 0x2C, 0x0A, 0xE5, 0x61, 0x0B, 0x2E, 0x0C, 0x77, 0xCB, 0x0D, 0x0E, 0x09, 0x35,
            0x0F, 0x10, 0x9B, 0x11, 0x12, 0x2D, 0x13, 0x76, 0x3E, 0x14, 0xBF, 0x15, 0x08, 0xA8, 0x16, 0x51,
            0xDD, 0x17, 0x9A, 0x18, 0xE3, 0x47, 0x19, 0x1A, 0x75, 0x1B, 0xBE, 0x1C, 0x1D, 0x1E, 0x99, 0x85,
            0x1F, 0xE2, 0xBA, 0x20, 0x21, 0x22, 0xBD, 0x23, 0x06, 0x8E, 0x24, 0x4F, 0x25, 0x98, 0xF8, 0x26,
            0x27, 0x2A, 0x28, 0x73, 0x29, 0xBC, 0xCC, 0x2A, 0x05, 0x01, 0x2B, 0x4E, 0x2C, 0x97, 0x6B, 0x2D,
            0x2E, 0x29, 0xD5, 0x2F, 0x72, 0x30, 0xBB, 0x31, 0x32, 0x4D, 0x33, 0x96, 0xDE, 0x34, 0xDF, 0x35,
            0x28, 0x48, 0x36, 0x71, 0x7D, 0x37, 0xBA, 0x38, 0x03, 0xE7, 0x39, 0x3A, 0x95, 0x3B, 0xDE, 0x3C,
            0x3D, 0x3E, 0xB9, 0x3F, 0x02, 0x5A, 0x40, 0x41, 0x42, 0xDD, 0x43, 0x26, 0x2E, 0x44, 0x6F, 0x45,
            0xB8, 0x98, 0x46, 0x47, 0x4A, 0x48, 0x93, 0x49, 0xDC, 0x6C, 0x4A, 0x25, 0xA1, 0x4B, 0x6E, 0x4C,
            0xB7, 0x0B, 0x4D, 0x4E, 0x49, 0x75, 0x4F, 0x92, 0x50, 0xDB, 0x51, 0x52, 0x6D, 0x53, 0xB6, 0x7E,
            0x54, 0xFF, 0x55, 0x48, 0xE8, 0x56, 0x91, 0x1D, 0x57, 0xDA, 0x58, 0x23, 0x87, 0x59, 0x5A, 0xB5,
            0x5B, 0xFE, 0x5C, 0x5D, 0x5E, 0xD9, 0xC5, 0x5F, 0x22, 0xFA, 0x60, 0x61, 0x62, 0xFD, 0x63, 0x46,
            0xCE, 0x64, 0x8F, 0x65, 0xD8, 0x38, 0x66, 0x67, 0x6A, 0x68, 0xB3, 0x69, 0xFC, 0x0C, 0x6A, 0x45,
            0x41, 0x6B, 0x8E, 0x6C, 0xD7, 0xAB, 0x6D, 0x6E, 0x69, 0x15, 0x6F, 0x70, 0xFB, 0x71, 0x72, 0x8D,
            0x73, 0xD6, 0x1E, 0x74, 0x1F, 0x75, 0x68, 0x88, 0x76, 0xB1, 0xBD, 0x77, 0xFA, 0x78, 0x43, 0x27,
            0x79, 0x7A, 0xD5, 0x7B, 0x1E, 0x7C, 0x7D, 0x7E, 0xF9, 0x7F, 0x80, 0x81, 0x82, 0x1D, 0x83, 0x66,
            0x6E, 0x84, 0xAF, 0x85, 0xF8, 0xD8, 0x86, 0x87, 0x8A, 0x88, 0xD3, 0x89, 0x1C, 0xAC, 0x8A, 0x65,
            0xE1, 0x8B, 0xAE, 0x8C, 0xF7, 0x4B, 0x8D, 0x40, 0x8E, 0x8F, 0xD2, 0xEA, 0x90, 0x1B, 0x91, 0x92,
            0xAD, 0x93, 0xF6, 0xBE, 0x94, 0x3F, 0x95, 0x88, 0x28, 0x96, 0xD1, 0x5D, 0x97, 0x1A, 0x98, 0x63,
            0xC7, 0x99, 0x9A, 0xF5, 0x9B, 0x3E, 0x9C, 0x9D, 0x9E, 0x9F, 0xA0, 0xA1, 0xA2, 0x3D, 0xA3, 0x86,
            0x0E, 0xA4, 0xCF, 0xA5, 0x18, 0x78, 0xA6, 0xA7, 0xAA, 0xA8, 0xF3, 0xA9, 0x3C, 0x4C, 0xAA, 0x85,
            0x81, 0xAB, 0xCE, 0xAC, 0x17, 0xEB, 0xAD, 0x60, 0xAE, 0xAF, 0xB0, 0x3B, 0xB1, 0xB2, 0xCD, 0xB3,
            0x16, 0x5E, 0xB4, 0x5F, 0xB5, 0xA8, 0xC8, 0xB6, 0xF1, 0xFD, 0xB7, 0x3A, 0xB8, 0x83, 0x67, 0xB9,
            0xBA, 0x15, 0xBB, 0x5E, 0xBC, 0xBD, 0xBE, 0xBF, 0xC0, 0xC1, 0xC2, 0x5D, 0xC3, 0xA6, 0xAE, 0xC4,
            0xEF, 0xC5, 0x38, 0x18, 0xC6, 0xC7, 0xCA, 0xC8, 0x13, 0xC9, 0x5C, 0xEC, 0xCA, 0xA5, 0x21, 0xCB,
            0xEE, 0xCC, 0x37, 0x8B, 0xCD, 0x80, 0xCE, 0xCF, 0xD0, 0x5B, 0xD1, 0xD2, 0xED, 0xD3, 0x36, 0xFE,
            0xD4, 0x7F, 0xD5, 0xC8, 0x68, 0xD6, 0x11, 0x9D, 0xD7, 0x5A, 0xD8, 0xA3, 0xD9, 0xEC, 0xDA, 0x35,
            0xDB, 0x7E, 0xDC, 0xDD, 0xDE, 0x59, 0x45, 0xDF, 0xE0, 0xE1, 0xE2, 0x7D, 0xE3, 0xC6, 0x4E, 0xE4,
            0x0F, 0xE5, 0x58, 0xB8, 0xE6, 0xE7, 0xEA, 0xE8, 0x33, 0xE9, 0x7C, 0x8C, 0xEA, 0xC5, 0xC1, 0xEB,
            0x0E, 0xEC, 0x57, 0x2B, 0xED, 0xEE, 0xEF, 0xF0, 0x7B, 0xF1, 0xF2, 0x0D, 0xF3, 0x56, 0x9E, 0xF4,
            0x9F, 0xF5, 0xE8, 0x08, 0xF6, 0x31, 0x3D, 0xF7, 0x7A, 0xF8, 0xC3, 0xF9, 0x0C, 0xFA, 0x55, 0x11,
            0xFB, 0x9E, 0xFC, 0xFD, 0xFE, 0x79, 0xFF, 0x00, 0x01, 0x02, 0xFF, 0x03, 0xFF, 0xFF, 0x04, 0xFF,
            0x05, 0xFF, 0xFF, 0x06, 0x07, 0xFF, 0x08, 0xFF, 0x09, 0xFF, 0xFF, 0x0A, 0xFF, 0xFF, 0x0B, 0xFF,
            0x0C, 0xFF, 0xFF, 0x0D, 0x0E, 0xFF, 0xFF, 0x0F, 0x10, 0xFF, 0x11, 0x12, 0xFF, 0x13, 0xFF, 0xFF,
            0x14, 0xFF, 0x15, 0xFF, 0xFF, 0x16, 0xFF, 0xFF, 0x17, 0xFF, 0x18, 0xFF, 0xFF, 0x19, 0x1A, 0xFF,
            0x1B, 0xFF, 0x1C, 0x1D, 0x1E, 0xFF, 0xFF, 0x1F, 0xFF, 0xFF, 0x20, 0x21, 0x22, 0xFF, 0x23, 0xFF,
            0xFF, 0x24, 0xFF, 0x25, 0xFF, 0xFF, 0x26, 0x27, 0xFF, 0x28, 0xFF, 0x29, 0xFF, 0xFF, 0x2A, 0xFF,
            0xFF, 0x2B, 0xFF, 0x2C, 0xFF, 0xFF, 0x2D, 0x2E, 0xFF, 0xFF, 0x2F, 0xFF, 0x30, 0xFF, 0x31, 0x32,
            0xFF, 0x33, 0xFF, 0xFF, 0x34, 0xFF, 0x35, 0xFF, 0xFF, 0x36, 0xFF, 0xFF, 0x37, 0xFF, 0x38, 0xFF,
            0xFF, 0x39, 0x3A, 0xFF, 0x3B, 0xFF, 0x3C, 0x3D, 0x3E, 0xFF, 0x3F, 0xFF, 0xFF, 0x40, 0x41, 0x42,
            0xFF, 0x43, 0xFF, 0xFF, 0x44, 0xFF, 0x45, 0xFF, 0xFF, 0x46, 0x47, 0xFF, 0x48, 0xFF, 0x49, 0xFF,
            0xFF, 0x4A, 0xFF, 0xFF, 0x4B, 0xFF, 0x4C, 0xFF, 0xFF, 0x4D, 0x4E, 0xFF, 0xFF, 0x4F, 0xFF, 0x50,
            0xFF, 0x51, 0x52, 0xFF, 0x53, 0xFF, 0xFF, 0x54, 0xFF, 0x55, 0xFF, 0xFF, 0x56, 0xFF, 0xFF, 0x57,
            0xFF, 0x58, 0xFF, 0xFF, 0x59, 0x5A, 0xFF, 0x5B, 0xFF, 0x5C, 0x5D, 0x5E, 0xFF, 0xFF, 0x5F, 0xFF,
            0xFF, 0x60, 0x61, 0x62, 0xFF, 0x63, 0xFF, 0xFF, 0x64, 0xFF, 0x65, 0xFF, 0xFF, 0x66, 0x67, 0xFF,
            0x68, 0xFF, 0x69, 0xFF, 0xFF, 0x6A, 0xFF, 0xFF, 0x6B, 0xFF, 0x6C, 0xFF, 0xFF, 0x6D, 0x6E, 0xFF,
            0xFF, 0x6F, 0x70, 0xFF, 0x71, 0x72, 0xFF, 0x73, 0xFF, 0xFF, 0x74, 0xFF, 0x75, 0xFF, 0xFF, 0x76,
            0xFF, 0xFF, 0x77, 0xFF, 0x78, 0xFF, 0xFF, 0x79, 0x7A, 0xFF, 0x7B, 0xFF, 0x7C, 0x7D, 0x7E, 0xFF,
            0x7F, 0x80, 0x81, 0x82, 0xFF, 0x83, 0xFF, 0xFF, 0x84, 0xFF, 0x85, 0xFF, 0xFF, 0x86, 0x87, 0xFF,
            0x88, 0xFF, 0x89, 0xFF, 0xFF, 0x8A, 0xFF, 0xFF, 0x8B, 0xFF, 0x8C, 0xFF, 0xFF, 0x8D, 0xFF, 0x8E,
            0x8F, 0xFF, 0xFF, 0x90, 0xFF, 0x91, 0x92, 0xFF, 0x93, 0xFF, 0xFF, 0x94, 0xFF, 0x95, 0xFF, 0xFF,
            0x96, 0xFF, 0xFF, 0x97, 0xFF, 0x98, 0xFF, 0xFF, 0x99, 0x9A, 0xFF, 0x9B, 0xFF, 0x9C, 0x9D, 0x9E,
            0x9F, 0xA0, 0xA1, 0xA2, 0xFF, 0xA3, 0xFF, 0xFF, 0xA4, 0xFF, 0xA5, 0xFF, 0xFF, 0xA6, 0xA7, 0xFF,
            0xA8, 0xFF, 0xA9, 0xFF, 0xFF, 0xAA, 0xFF, 0xFF, 0xAB, 0xFF, 0xAC, 0xFF, 0xFF, 0xAD, 0xFF, 0xAE,
            0xAF, 0xB0, 0xFF, 0xB1, 0xB2, 0xFF, 0xB3, 0xFF, 0xFF, 0xB4, 0xFF, 0xB5, 0xFF, 0xFF, 0xB6, 0xFF,
            0xFF, 0xB7, 0xFF, 0xB8, 0xFF, 0xFF, 0xB9, 0xBA, 0xFF, 0xBB, 0xFF, 0xBC, 0xBD, 0xBE, 0xBF, 0xC0,
            0xC1, 0xC2, 0xFF, 0xC3, 0xFF, 0xFF, 0xC4, 0xFF, 0xC5, 0xFF, 0xFF, 0xC6, 0xC7, 0xFF, 0xC8, 0xFF,
            0xC9, 0xFF, 0xFF, 0xCA, 0xFF, 0xFF, 0xCB, 0xFF, 0xCC, 0xFF, 0xFF, 0xCD, 0xFF, 0xCE, 0xCF, 0xD0,
            0xFF, 0xD1, 0xD2, 0xFF, 0xD3, 0xFF, 0xFF, 0xD4, 0xFF, 0xD5, 0xFF, 0xFF, 0xD6, 0xFF, 0xFF, 0xD7,
            0xFF, 0xD8, 0xFF, 0xD9, 0xFF, 0xDA, 0xFF, 0xDB, 0xFF, 0xDC, 0xDD, 0xDE, 0xFF, 0xFF, 0xDF, 0xE0,
            0xE1, 0xE2, 0xFF, 0xE3, 0xFF, 0xFF, 0xE4, 0xFF, 0xE5, 0xFF, 0xFF, 0xE6, 0xE7, 0xFF, 0xE8, 0xFF,
            0xE9, 0xFF, 0xFF, 0xEA, 0xFF, 0xFF, 0xEB, 0xFF, 0xEC, 0xFF, 0xFF, 0xED, 0xEE, 0xEF, 0xF0, 0xFF,
            0xF1, 0xF2, 0xFF, 0xF3, 0xFF, 0xFF, 0xF4, 0xFF, 0xF5, 0xFF, 0xFF, 0xF6, 0xFF, 0xFF, 0xF7, 0xFF,
            0xF8, 0xFF, 0xF9, 0xFF, 0xFA, 0xFF, 0xFF, 0xFB, 0xFF, 0xFC, 0xFD, 0xFE, 0xFF, 0xFF, 0x00, 0x01,
            0x02, 0x00, 0x03, 0x00, 0x00, 0x04, 0x00, 0x05, 0x00, 0x00, 0x06, 0x07, 0x00, 0x08, 0x00, 0x09,
            0x00, 0x00, 0x0A, 0x00, 0x00, 0x0B, 0x00, 0x0C, 0x00, 0x00, 0x0D, 0x0E, 0x00, 0x00, 0x0F, 0x10,
            0x00, 0x11, 0x12, 0x00, 0x13, 0x00, 0x00, 0x14, 0x00, 0x15, 0x00, 0x00, 0x16, 0x00, 0x00, 0x17,
            0x00, 0x18, 0x00, 0x00, 0x19, 0x1A, 0x00, 0x1B, 0x00, 0x1C, 0x1D, 0x1E, 0x00, 0x00, 0x1F, 0x00,
            0x00, 0x20, 0x21, 0x22, 0x00, 0x23, 0x00, 0x00, 0x24, 0x00, 0x25, 0x00, 0x00, 0x26, 0x27, 0x00,
            0x28, 0x00, 0x29, 0x00, 0x00, 0x2A, 0x00, 0x00, 0x2B, 0x00, 0x2C, 0x00, 0x00, 0x2D, 0x2E, 0x00,
            0x00, 0x2F, 0x00, 0x30, 0x00, 0x31, 0x32, 0x00, 0x33, 0x00, 0x00, 0x34, 0x00, 0x35, 0x00, 0x00,
            0x36, 0x00, 0x00, 0x37, 0x00, 0x38, 0x00, 0x00, 0x39, 0x3A, 0x00, 0x3B, 0x00, 0x3C, 0x3D, 0x3E,
            0x00, 0x3F, 0x00, 0x00, 0x40, 0x41, 0x42, 0x00, 0x43, 0x00, 0x00, 0x44, 0x00, 0x45, 0x00, 0x00,
            0x46, 0x47, 0x00, 0x48, 0x00, 0x49, 0x00, 0x00, 0x4A, 0x00, 0x00, 0x4B, 0x00, 0x4C, 0x00, 0x00,
            0x4D, 0x4E, 0x00, 0x00, 0x4F, 0x00, 0x50, 0x00, 0x51, 0x52, 0x00, 0x53, 0x00, 0x00, 0x54, 0x00,
            0x55, 0x00, 0x00, 0x56, 0x00, 0x00, 0x57, 0x00, 0x58, 0x00, 0x00, 0x59, 0x5A, 0x00, 0x5B, 0x00,
            0x5C, 0x5D, 0x5E, 0x00, 0x00, 0x5F, 0x00, 0x00, 0x60, 0x61, 0x62, 0x00, 0x63, 0x00, 0x00, 0x64,
            0x00, 0x65, 0x00, 0x00, 0x66, 0x67, 0x00, 0x68, 0x00, 0x69, 0x00, 0x00, 0x6A, 0x00, 0x00, 0x6B,
            0x00, 0x6C, 0x00, 0x00, 0x6D, 0x6E, 0x00, 0x00, 0x6F, 0x70, 0x00, 0x71, 0x72, 0x00, 0x73, 0x00,
            0x00, 0x74, 0x00, 0x75, 0x00, 0x00, 0x76, 0x00, 0x00, 0x77, 0x00, 0x78, 0x00, 0x00, 0x79, 0x7A,
            0x00, 0x7B, 0x00, 0x7C, 0x7D, 0x7E, 0x00, 0x7F, 0x80, 0x81, 0x82, 0x00, 0x83, 0x00, 0x00, 0x84,
            0x00, 0x85, 0x00, 0x00, 0x86, 0x87, 0x00, 0x88, 0x00, 0x89, 0x00, 0x00, 0x8A, 0x00, 0x00, 0x8B,
            0x00, 0x8C, 0x00, 0x00, 0x8D, 0x00, 0x8E, 0x8F, 0x00, 0x00, 0x90, 0x00, 0x91, 0x92, 0x00, 0x93,
            0x00, 0x00, 0x94, 0x00, 0x95, 0x00, 0x00, 0x96, 0x00, 0x00, 0x97, 0x00, 0x98, 0x00, 0x00, 0x99,
            0x9A, 0x00, 0x9B, 0x00, 0x9C, 0x9D, 0x9E, 0x9F, 0xA0, 0xA1, 0xA2, 0x00, 0xA3, 0x00, 0x00, 0xA4,
            0x00, 0xA5, 0x00, 0x00, 0xA6, 0xA7, 0x00, 0xA8, 0x00, 0xA9, 0x00, 0x00, 0xAA, 0x00, 0x00, 0xAB,
            0x00, 0xAC, 0x00, 0x00, 0xAD, 0x00, 0xAE, 0xAF, 0xB0, 0x00, 0xB1, 0xB2, 0x00, 0xB3, 0x00, 0x00,
            0xB4, 0x00, 0xB5, 0x00, 0x00, 0xB6, 0x00, 0x00, 0xB7, 0x00, 0xB8, 0x00, 0x00, 0xB9, 0xBA, 0x00,
            0xBB, 0x00, 0xBC, 0xBD, 0xBE, 0xBF, 0xC0, 0xC1, 0xC2, 0x00, 0xC3, 0x00, 0x00, 0xC4, 0x00, 0xC5,
            0x00, 0x00, 0xC6, 0xC7, 0x00, 0xC8, 0x00, 0xC9, 0x00, 0x00, 0xCA, 0x00, 0x00, 0xCB, 0x00, 0xCC,
            0x00, 0x00, 0xCD, 0x00, 0xCE, 0xCF, 0xD0, 0x00, 0xD1, 0xD2, 0x00, 0xD3, 0x00, 0x00, 0xD4, 0x00,
            0xD5, 0x00, 0x00, 0xD6, 0x00, 0x00, 0xD7, 0x00, 0xD8, 0x00, 0xD9, 0x00, 0xDA, 0x00, 0xDB, 0x00,
            0xDC, 0xDD, 0xDE, 0x00, 0x00, 0xDF, 0xE0, 0xE1, 0xE2, 0x00, 0xE3, 0x00, 0x00, 0xE4, 0x00, 0xE5,
            0x00, 0x00, 0xE6, 0xE7, 0x00, 0xE8, 0x00, 0xE9, 0x00, 0x00, 0xEA, 0x00, 0x00, 0xEB, 0x00, 0xEC,
            0x00, 0x00, 0xED, 0xEE, 0xEF, 0xF0, 0x00, 0xF1, 0xF2, 0x00, 0xF3, 0x00, 0x00, 0xF4, 0x00, 0xF5,
            0x00, 0x00, 0xF6, 0x00, 0x00, 0xF7, 0x00, 0xF8, 0x00, 0xF9, 0x00, 0xFA, 0x00, 0x00, 0xFB, 0x00,
            0xFC, 0xFD, 0xFE, 0x00, 0xFF,
        ];
            byte[] TestLengths =
        [
            1, 1, 2, 3, 2, 3, 1, 2, 2, 3, 3, 2, 3, 1, 3, 1, 2, 1, 2, 3, 2, 3, 3, 2, 3, 1, 2, 2, 1, 1, 3, 3,
            1, 1, 2, 3, 2, 3, 1, 2, 2, 3, 3, 2, 3, 1, 3, 2, 2, 1, 2, 3, 2, 3, 3, 2, 3, 1, 2, 2, 1, 1, 2, 3,
            1, 1, 2, 3, 2, 3, 1, 2, 2, 3, 3, 2, 3, 1, 3, 2, 2, 1, 2, 3, 2, 3, 3, 2, 3, 1, 2, 2, 1, 1, 3, 3,
            1, 1, 2, 3, 2, 3, 1, 2, 2, 3, 3, 2, 3, 1, 3, 1, 2, 1, 2, 3, 2, 3, 3, 2, 3, 1, 2, 2, 1, 1, 2, 1,
            1, 1, 2, 3, 2, 3, 1, 2, 2, 3, 3, 2, 3, 2, 1, 3, 2, 1, 2, 3, 2, 3, 3, 2, 3, 1, 2, 2, 1, 1, 1, 1,
            1, 1, 2, 3, 2, 3, 1, 2, 2, 3, 3, 2, 3, 2, 1, 1, 2, 1, 2, 3, 2, 3, 3, 2, 3, 1, 2, 2, 1, 1, 1, 1,
            1, 1, 2, 3, 2, 3, 1, 2, 2, 3, 3, 2, 3, 2, 1, 1, 2, 1, 2, 3, 2, 3, 3, 2, 2, 2, 2, 2, 1, 1, 3, 1,
            1, 1, 2, 3, 2, 3, 1, 2, 2, 3, 3, 2, 3, 1, 1, 1, 2, 1, 2, 3, 2, 3, 3, 2, 2, 2, 3, 2, 1, 1, 2, 1,
        ];
            string[] TestInstructions =
        [
            "nop", "tcall 0", "set1 $9d.0", "bbs $e6.0,-$12",
            "or a,$2f", "or a,$5878", "or a,(x)", "or a,($0a+x)",
            "or a,#$53", "or $2c,$9c", "or1 c,$01e5.3", "asl $2e",
            "asl $cb77", "push psw", "tset1 $3509", "brk",
            "bpl -$65", "tcall 1", "clr1 $2d.0", "bbc $76.0,+$3e",
            "or a,$bf+x", "or a,$a808+x", "or a,$dd51+y", "or a,($9a)+y",
            "or $47,#$e3", "or (x),(y)", "decw $75", "asl $be+x",
            "asl a", "dec x", "cmp x,$8599", "jmp ($bae2+x)",
            "clrp", "tcall 2", "set1 $bd.1", "bbs $06.1,-$72",
            "and a,$4f", "and a,$f898", "and a,(x)", "and a,($2a+x)",
            "and a,#$73", "and $cc,$bc", "or1 c,/$0105.0", "rol $4e",
            "rol $6b97", "push a", "cbne $29,-$2b", "bra +$72",
            "bmi -$45", "tcall 3", "clr1 $4d.1", "bbc $96.1,-$22",
            "and a,$df+x", "and a,$4828+x", "and a,$7d71+y", "and a,($ba)+y",
            "and $e7,#$03", "and (x),(y)", "incw $95", "rol $de+x",
            "rol a", "inc x", "cmp x,$b9", "call $5a02",
            "setp", "tcall 4", "set1 $dd.2", "bbs $26.2,+$2e",
            "eor a,$6f", "eor a,$98b8", "eor a,(x)", "eor a,($4a+x)",
            "eor a,#$93", "eor $6c,$dc", "and1 c,$0125.5", "lsr $6e",
            "lsr $0bb7", "push x", "tclr1 $7549", "pcall #$92",
            "bvc -$25", "tcall 5", "clr1 $6d.2", "bbc $b6.2,+$7e",
            "eor a,$ff+x", "eor a,$e848+x", "eor a,$1d91+y", "eor a,($da)+y",
            "eor $87,#$23", "eor (x),(y)", "cmpw ya,$b5", "lsr $fe+x",
            "lsr a", "mov x,a", "cmp y,$c5d9", "jmp $fa22",
            "clrc", "tcall 6", "set1 $fd.3", "bbs $46.3,-$32",
            "cmp a,$8f", "cmp a,$38d8", "cmp a,(x)", "cmp a,($6a+x)",
            "cmp a,#$b3", "cmp $0c,$fc", "and1 c,/$0145.2", "ror $8e",
            "ror $abd7", "push y", "dbnz $69,+$15", "ret",
            "bvs -$05", "tcall 7", "clr1 $8d.3", "bbc $d6.3,+$1e",
            "cmp a,$1f+x", "cmp a,$8868+x", "cmp a,$bdb1+y", "cmp a,($fa)+y",
            "cmp $27,#$43", "cmp (x),(y)", "addw ya,$d5", "ror $1e+x",
            "ror a", "mov a,x", "cmp y,$f9", "reti",
            "setc", "tcall 8", "set1 $1d.4", "bbs $66.4,+$6e",
            "adc a,$af", "adc a,$d8f8", "adc a,(x)", "adc a,($8a+x)",
            "adc a,#$d3", "adc $ac,$1c", "eor1 c,$0165.7", "dec $ae",
            "dec $4bf7", "mov y,#$40", "pop psw", "mov $ea,#$d2",
            "bcc +$1b", "tcall 9", "clr1 $ad.4", "bbc $f6.4,-$42",
            "adc a,$3f+x", "adc a,$2888+x", "adc a,$5dd1+y", "adc a,($1a)+y",
            "adc $c7,#$63", "adc (x),(y)", "subw ya,$f5", "dec $3e+x",
            "dec a", "mov x,sp", "div ya,x", "xcn a",
            "ei", "tcall 10", "set1 $3d.5", "bbs $86.5,+$0e",
            "sbc a,$cf", "sbc a,$7818", "sbc a,(x)", "sbc a,($aa+x)",
            "sbc a,#$f3", "sbc $4c,$3c", "mov1 c,$0185.4", "inc $ce",
            "inc $eb17", "cmp y,#$60", "pop a", "mov (x)+,a",
            "bcs +$3b", "tcall 11", "clr1 $cd.5", "bbc $16.5,+$5e",
            "sbc a,$5f+x", "sbc a,$c8a8+x", "sbc a,$fdf1+y", "sbc a,($3a)+y",
            "sbc $67,#$83", "sbc (x),(y)", "movw ya,$15", "inc $5e+x",
            "inc a", "mov sp,x", "das a", "mov a,(x)+",
            "di", "tcall 12", "set1 $5d.6", "bbs $a6.6,-$52",
            "mov $ef,a", "mov $1838,a", "mov (x),a", "mov ($ca+x),a",
            "cmp x,#$13", "mov $ec5c,x", "mov1 $01a5.1,c", "mov $ee,y",
            "mov $8b37,y", "mov x,#$80", "pop x", "mul ya",
            "bne +$5b", "tcall 13", "clr1 $ed.6", "bbc $36.6,-$02",
            "mov $7f+x,a", "mov $68c8+x,a", "mov $9d11+y,a", "mov ($5a)+y,a",
            "mov $a3,x", "mov $ec+y,x", "movw $35,ya", "mov $7e+x,y",
            "dec y", "mov a,y", "cbne $59+x,+$45", "daa a",
            "clrv", "tcall 14", "set1 $7d.7", "bbs $c6.7,+$4e",
            "mov a,$0f", "mov a,$b858", "mov a,(x)", "mov a,($ea+x)",
            "mov a,#$33", "mov x,$8c7c", "not1 $01c5.6", "mov y,$0e",
            "mov y,$2b57", "notc", "pop y", "sleep",
            "beq +$7b", "tcall 15", "clr1 $0d.7", "bbc $56.7,-$62",
            "mov a,$9f+x", "mov a,$08e8+x", "mov a,$3d31+y", "mov a,($7a)+y",
            "mov x,$c3", "mov x,$0c+y", "mov $11,$55", "mov y,$9e+x",
            "inc y", "mov y,a", "dbnz y,+$79", "stop",
            "nop", "tcall 0", "set1 $ff.0", "bbs $ff.0,-$01",
            "or a,$ff", "or a,$ffff", "or a,(x)", "or a,($ff+x)",
            "or a,#$ff", "or $ff,$ff", "or1 c,$1fff.7", "asl $ff",
            "asl $ffff", "push psw", "tset1 $ffff", "brk",
            "bpl -$01", "tcall 1", "clr1 $ff.0", "bbc $ff.0,-$01",
            "or a,$ff+x", "or a,$ffff+x", "or a,$ffff+y", "or a,($ff)+y",
            "or $ff,#$ff", "or (x),(y)", "decw $ff", "asl $ff+x",
            "asl a", "dec x", "cmp x,$ffff", "jmp ($ffff+x)",
            "clrp", "tcall 2", "set1 $ff.1", "bbs $ff.1,-$01",
            "and a,$ff", "and a,$ffff", "and a,(x)", "and a,($ff+x)",
            "and a,#$ff", "and $ff,$ff", "or1 c,/$1fff.7", "rol $ff",
            "rol $ffff", "push a", "cbne $ff,-$01", "bra -$01",
            "bmi -$01", "tcall 3", "clr1 $ff.1", "bbc $ff.1,-$01",
            "and a,$ff+x", "and a,$ffff+x", "and a,$ffff+y", "and a,($ff)+y",
            "and $ff,#$ff", "and (x),(y)", "incw $ff", "rol $ff+x",
            "rol a", "inc x", "cmp x,$ff", "call $ffff",
            "setp", "tcall 4", "set1 $ff.2", "bbs $ff.2,-$01",
            "eor a,$ff", "eor a,$ffff", "eor a,(x)", "eor a,($ff+x)",
            "eor a,#$ff", "eor $ff,$ff", "and1 c,$1fff.7", "lsr $ff",
            "lsr $ffff", "push x", "tclr1 $ffff", "pcall #$ff",
            "bvc -$01", "tcall 5", "clr1 $ff.2", "bbc $ff.2,-$01",
            "eor a,$ff+x", "eor a,$ffff+x", "eor a,$ffff+y", "eor a,($ff)+y",
            "eor $ff,#$ff", "eor (x),(y)", "cmpw ya,$ff", "lsr $ff+x",
            "lsr a", "mov x,a", "cmp y,$ffff", "jmp $ffff",
            "clrc", "tcall 6", "set1 $ff.3", "bbs $ff.3,-$01",
            "cmp a,$ff", "cmp a,$ffff", "cmp a,(x)", "cmp a,($ff+x)",
            "cmp a,#$ff", "cmp $ff,$ff", "and1 c,/$1fff.7", "ror $ff",
            "ror $ffff", "push y", "dbnz $ff,-$01", "ret",
            "bvs -$01", "tcall 7", "clr1 $ff.3", "bbc $ff.3,-$01",
            "cmp a,$ff+x", "cmp a,$ffff+x", "cmp a,$ffff+y", "cmp a,($ff)+y",
            "cmp $ff,#$ff", "cmp (x),(y)", "addw ya,$ff", "ror $ff+x",
            "ror a", "mov a,x", "cmp y,$ff", "reti",
            "setc", "tcall 8", "set1 $ff.4", "bbs $ff.4,-$01",
            "adc a,$ff", "adc a,$ffff", "adc a,(x)", "adc a,($ff+x)",
            "adc a,#$ff", "adc $ff,$ff", "eor1 c,$1fff.7", "dec $ff",
            "dec $ffff", "mov y,#$ff", "pop psw", "mov $ff,#$ff",
            "bcc -$01", "tcall 9", "clr1 $ff.4", "bbc $ff.4,-$01",
            "adc a,$ff+x", "adc a,$ffff+x", "adc a,$ffff+y", "adc a,($ff)+y",
            "adc $ff,#$ff", "adc (x),(y)", "subw ya,$ff", "dec $ff+x",
            "dec a", "mov x,sp", "div ya,x", "xcn a",
            "ei", "tcall 10", "set1 $ff.5", "bbs $ff.5,-$01",
            "sbc a,$ff", "sbc a,$ffff", "sbc a,(x)", "sbc a,($ff+x)",
            "sbc a,#$ff", "sbc $ff,$ff", "mov1 c,$1fff.7", "inc $ff",
            "inc $ffff", "cmp y,#$ff", "pop a", "mov (x)+,a",
            "bcs -$01", "tcall 11", "clr1 $ff.5", "bbc $ff.5,-$01",
            "sbc a,$ff+x", "sbc a,$ffff+x", "sbc a,$ffff+y", "sbc a,($ff)+y",
            "sbc $ff,#$ff", "sbc (x),(y)", "movw ya,$ff", "inc $ff+x",
            "inc a", "mov sp,x", "das a", "mov a,(x)+",
            "di", "tcall 12", "set1 $ff.6", "bbs $ff.6,-$01",
            "mov $ff,a", "mov $ffff,a", "mov (x),a", "mov ($ff+x),a",
            "cmp x,#$ff", "mov $ffff,x", "mov1 $1fff.7,c", "mov $ff,y",
            "mov $ffff,y", "mov x,#$ff", "pop x", "mul ya",
            "bne -$01", "tcall 13", "clr1 $ff.6", "bbc $ff.6,-$01",
            "mov $ff+x,a", "mov $ffff+x,a", "mov $ffff+y,a", "mov ($ff)+y,a",
            "mov $ff,x", "mov $ff+y,x", "movw $ff,ya", "mov $ff+x,y",
            "dec y", "mov a,y", "cbne $ff+x,-$01", "daa a",
            "clrv", "tcall 14", "set1 $ff.7", "bbs $ff.7,-$01",
            "mov a,$ff", "mov a,$ffff", "mov a,(x)", "mov a,($ff+x)",
            "mov a,#$ff", "mov x,$ffff", "not1 $1fff.7", "mov y,$ff",
            "mov y,$ffff", "notc", "pop y", "sleep",
            "beq -$01", "tcall 15", "clr1 $ff.7", "bbc $ff.7,-$01",
            "mov a,$ff+x", "mov a,$ffff+x", "mov a,$ffff+y", "mov a,($ff)+y",
            "mov x,$ff", "mov x,$ff+y", "mov $ff,$ff", "mov y,$ff+x",
            "inc y", "mov y,a", "dbnz y,-$01", "stop",
            "nop", "tcall 0", "set1 $00.0", "bbs $00.0,+$00",
            "or a,$00", "or a,$0000", "or a,(x)", "or a,($00+x)",
            "or a,#$00", "or $00,$00", "or1 c,$0000.0", "asl $00",
            "asl $0000", "push psw", "tset1 $0000", "brk",
            "bpl +$00", "tcall 1", "clr1 $00.0", "bbc $00.0,+$00",
            "or a,$00+x", "or a,$0000+x", "or a,$0000+y", "or a,($00)+y",
            "or $00,#$00", "or (x),(y)", "decw $00", "asl $00+x",
            "asl a", "dec x", "cmp x,$0000", "jmp ($0000+x)",
            "clrp", "tcall 2", "set1 $00.1", "bbs $00.1,+$00",
            "and a,$00", "and a,$0000", "and a,(x)", "and a,($00+x)",
            "and a,#$00", "and $00,$00", "or1 c,/$0000.0", "rol $00",
            "rol $0000", "push a", "cbne $00,+$00", "bra +$00",
            "bmi +$00", "tcall 3", "clr1 $00.1", "bbc $00.1,+$00",
            "and a,$00+x", "and a,$0000+x", "and a,$0000+y", "and a,($00)+y",
            "and $00,#$00", "and (x),(y)", "incw $00", "rol $00+x",
            "rol a", "inc x", "cmp x,$00", "call $0000",
            "setp", "tcall 4", "set1 $00.2", "bbs $00.2,+$00",
            "eor a,$00", "eor a,$0000", "eor a,(x)", "eor a,($00+x)",
            "eor a,#$00", "eor $00,$00", "and1 c,$0000.0", "lsr $00",
            "lsr $0000", "push x", "tclr1 $0000", "pcall #$00",
            "bvc +$00", "tcall 5", "clr1 $00.2", "bbc $00.2,+$00",
            "eor a,$00+x", "eor a,$0000+x", "eor a,$0000+y", "eor a,($00)+y",
            "eor $00,#$00", "eor (x),(y)", "cmpw ya,$00", "lsr $00+x",
            "lsr a", "mov x,a", "cmp y,$0000", "jmp $0000",
            "clrc", "tcall 6", "set1 $00.3", "bbs $00.3,+$00",
            "cmp a,$00", "cmp a,$0000", "cmp a,(x)", "cmp a,($00+x)",
            "cmp a,#$00", "cmp $00,$00", "and1 c,/$0000.0", "ror $00",
            "ror $0000", "push y", "dbnz $00,+$00", "ret",
            "bvs +$00", "tcall 7", "clr1 $00.3", "bbc $00.3,+$00",
            "cmp a,$00+x", "cmp a,$0000+x", "cmp a,$0000+y", "cmp a,($00)+y",
            "cmp $00,#$00", "cmp (x),(y)", "addw ya,$00", "ror $00+x",
            "ror a", "mov a,x", "cmp y,$00", "reti",
            "setc", "tcall 8", "set1 $00.4", "bbs $00.4,+$00",
            "adc a,$00", "adc a,$0000", "adc a,(x)", "adc a,($00+x)",
            "adc a,#$00", "adc $00,$00", "eor1 c,$0000.0", "dec $00",
            "dec $0000", "mov y,#$00", "pop psw", "mov $00,#$00",
            "bcc +$00", "tcall 9", "clr1 $00.4", "bbc $00.4,+$00",
            "adc a,$00+x", "adc a,$0000+x", "adc a,$0000+y", "adc a,($00)+y",
            "adc $00,#$00", "adc (x),(y)", "subw ya,$00", "dec $00+x",
            "dec a", "mov x,sp", "div ya,x", "xcn a",
            "ei", "tcall 10", "set1 $00.5", "bbs $00.5,+$00",
            "sbc a,$00", "sbc a,$0000", "sbc a,(x)", "sbc a,($00+x)",
            "sbc a,#$00", "sbc $00,$00", "mov1 c,$0000.0", "inc $00",
            "inc $0000", "cmp y,#$00", "pop a", "mov (x)+,a",
            "bcs +$00", "tcall 11", "clr1 $00.5", "bbc $00.5,+$00",
            "sbc a,$00+x", "sbc a,$0000+x", "sbc a,$0000+y", "sbc a,($00)+y",
            "sbc $00,#$00", "sbc (x),(y)", "movw ya,$00", "inc $00+x",
            "inc a", "mov sp,x", "das a", "mov a,(x)+",
            "di", "tcall 12", "set1 $00.6", "bbs $00.6,+$00",
            "mov $00,a", "mov $0000,a", "mov (x),a", "mov ($00+x),a",
            "cmp x,#$00", "mov $0000,x", "mov1 $0000.0,c", "mov $00,y",
            "mov $0000,y", "mov x,#$00", "pop x", "mul ya",
            "bne +$00", "tcall 13", "clr1 $00.6", "bbc $00.6,+$00",
            "mov $00+x,a", "mov $0000+x,a", "mov $0000+y,a", "mov ($00)+y,a",
            "mov $00,x", "mov $00+y,x", "movw $00,ya", "mov $00+x,y",
            "dec y", "mov a,y", "cbne $00+x,+$00", "daa a",
            "clrv", "tcall 14", "set1 $00.7", "bbs $00.7,+$00",
            "mov a,$00", "mov a,$0000", "mov a,(x)", "mov a,($00+x)",
            "mov a,#$00", "mov x,$0000", "not1 $0000.0", "mov y,$00",
            "mov y,$0000", "notc", "pop y", "sleep",
            "beq +$00", "tcall 15", "clr1 $00.7", "bbc $00.7,+$00",
            "mov a,$00+x", "mov a,$0000+x", "mov a,$0000+y", "mov a,($00)+y",
            "mov x,$00", "mov x,$00+y", "mov $00,$00", "mov y,$00+x",
            "inc y", "mov y,a", "dbnz y,+$00", "stop",
        ];
            StringBuilder report = new();
            if (TestLengths.Length != 256 || TestInstructions.Length != 768) return "SPC700: invalid test fixtures.";
            int offset = 0, disassemblyPassed = 0, assemblyPassed = 0, mismatches = 0;
            for (int i = 0; i < TestInstructions.Length; i++)
            {
                int opcode = i & 0xFF;
                int length = TestLengths[opcode];
                if (length < 1 || length > 3 || offset + length > TestBytes.Length || TestBytes[offset] != opcode)
                    return "SPC700: invalid test stream at case " + i + ".";
                uint value = 0;
                for (int b = 0; b < length; b++) value |= (uint)TestBytes[offset + b] << (b * 8);
                string expected = TestInstructions[i];
                string actual = Disassemble(TestBytes, offset);
                int index = Fetch(TestBytes[offset]);
                ICacheEntry cache = default;
                if (index < 0 || FetchRegs(TestBytes, offset, index, &cache) < 0 || cache.Width != length || cache.Index != index)
                {
                    mismatches++;
                    if (mismatches <= 25) report.AppendLine($"Decode @{offset:X4}: expected width {length}, index {index}, got width {cache.Width}, index {cache.Index}");
                }

                if (actual == expected) disassemblyPassed++;
                else
                {
                    mismatches++;
                    if (mismatches <= 25) report.AppendLine($"Disassembly @{offset:X4}: expected {expected}, got {actual}");
                }
                uint assembled = Assemble(expected);
                if (assembled == value) assemblyPassed++;
                else
                {
                    mismatches++;
                    if (mismatches <= 25) report.AppendLine($"Assembly @{offset:X4}: {expected} -> {assembled:X8}, expected {value:X8}");
                }
                offset += length;
            }
            if (offset != TestBytes.Length) return "SPC700: test stream length mismatch.";
            report.Append($"SPC700: 768 cases (all 256 opcodes x3), {disassemblyPassed} disassembly passed, {assemblyPassed} assembly passed, {mismatches} mismatches.");
            report.AppendLine();
            report.Append(RunBenchmark());
            return report.ToString();
        }

        private static volatile int BenchmarkSink;

        private static string FormatRate(double value)
        {
            if (value >= 1000000000.0) return (value / 1000000000.0).ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "B/s";
            if (value >= 1000000.0) return (value / 1000000.0).ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "M/s";
            if (value >= 1000.0) return (value / 1000.0).ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "K/s";
            return value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "/s";
        }

        private static unsafe string RunBenchmark()
        {
            const int SampleCount = 32768;
            const int Stride = 8;
            byte[] execRAM = new byte[SampleCount * Stride + 1];
            int[] offsets = new int[SampleCount];
            Random random = new Random(0x5C700);
            random.NextBytes(execRAM);


            int truncatedOffset = execRAM.Length - 1;
            bool hasTruncated = false;
            for (int opcode = 0; opcode < 256; opcode++)
            {
                execRAM[truncatedOffset] = (byte)opcode;
                int index = Fetch(execRAM[truncatedOffset]);
                ICacheEntry entry = default;
                if (index >= 0 && FetchRegs(execRAM, truncatedOffset, index, &entry) < 0)
                {
                    hasTruncated = true;
                    break;
                }
            }
            if (!hasTruncated) return "Benchmark: failed to produce a truncated instruction.";

            for (int i = 0; i < SampleCount; i++)
            {
                int position = i * Stride;
                byte opcode = (byte)random.Next(256);
                execRAM[position] = opcode;
                offsets[i] = (i & 7) == 0 ? truncatedOffset : position;
            }
            for (int i = SampleCount - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                int tmp = offsets[i];
                offsets[i] = offsets[j];
                offsets[j] = tmp;
            }

            int invalidFetch = 0, invalidRegs = 0, checksum = 0;
            ICacheEntry cache = default;
            for (int i = 0; i < SampleCount; i++)
            {
                int offset = offsets[i];
                int index = Fetch(execRAM[offset]);
                if (index < 0) invalidFetch++;
                else if (FetchRegs(execRAM, offset, index, &cache) < 0) invalidRegs++;
                checksum = unchecked(checksum + index);
            }
            BenchmarkSink = checksum;

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            long limit = start + 5L * System.Diagnostics.Stopwatch.Frequency;
            long operations = 0;
            checksum = 0;
            do
            {
                for (int i = 0; i < SampleCount; i++)
                {
                    int offset = offsets[i];
                    checksum = unchecked(checksum + Fetch(execRAM[offset]));
                }
                operations += SampleCount;
            } while (System.Diagnostics.Stopwatch.GetTimestamp() < limit);
            double fetchRate = operations * (double)System.Diagnostics.Stopwatch.Frequency / (System.Diagnostics.Stopwatch.GetTimestamp() - start);
            BenchmarkSink = checksum;

            start = System.Diagnostics.Stopwatch.GetTimestamp();
            limit = start + 5L * System.Diagnostics.Stopwatch.Frequency;
            operations = 0;
            checksum = 0;
            cache = default;
            do
            {
                for (int i = 0; i < SampleCount; i++)
                {
                    int offset = offsets[i];
                    int index = Fetch(execRAM[offset]);
                    if (index < 0) checksum = unchecked(checksum + index);
                    else
                    {
                        int count = FetchRegs(execRAM, offset, index, &cache);
                        if (count < 0) checksum = unchecked(checksum + count);
                        else checksum = unchecked(checksum + index + cache.Index + cache.Form + cache.Width + (int)cache.Reg0 + (int)cache.Reg1 + (int)cache.Reg2 + (int)cache.Reg3);
                    }
                }
                operations += SampleCount;
            } while (System.Diagnostics.Stopwatch.GetTimestamp() < limit);
            double decodeRate = operations * (double)System.Diagnostics.Stopwatch.Frequency / (System.Diagnostics.Stopwatch.GetTimestamp() - start);
            BenchmarkSink = checksum;

            return $"Benchmark: {SampleCount} prefilled mixed cases ({SampleCount - invalidFetch - invalidRegs} valid, {invalidFetch} invalid opcode/prefix, {invalidRegs} truncated), 5s per test.\nFetch: {FormatRate(fetchRate)}\nFetch+FetchRegs: {FormatRate(decodeRate)}";
        }
    }
}
