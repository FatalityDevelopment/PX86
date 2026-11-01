using System;

namespace PX86
{
    public static unsafe partial class SM5K
    {
        private static readonly string[] RegisterNames = ["A", "B", "BL", "BM", "C", "PC", "SB", "SR", "X", "XA"];
        public static int GetRegVal(string name) => name == null ? -1 : Array.BinarySearch(RegisterNames, name, StringComparer.OrdinalIgnoreCase);
        public static string GetRegStr(int value) => (uint)value < (uint)RegisterNames.Length ? RegisterNames[value] : "?";
    }
}
