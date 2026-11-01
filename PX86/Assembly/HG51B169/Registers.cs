using System;
namespace PX86 { public static unsafe partial class HG51B169 {
    private static readonly string[] RegNames = [ "A", "MH", "ML", "EXT_DTA", "ROM_DTA", "RAM_DTA", "RAM_PTR", "PRG_PAGE" ];
    private static readonly byte[] RegIds = [ 0, 1, 2, 3, 8, 12, 13, 14 ];
    public static int GetRegVal(string text) { for (int i = 0; i < RegNames.Length; i++) if (string.Equals(text, RegNames[i], StringComparison.OrdinalIgnoreCase)) return RegIds[i]; return -1; }
    public static string GetRegStr(int value) { for (int i = 0; i < RegIds.Length; i++) if (RegIds[i] == value) return RegNames[i]; return "?"; }
} }
