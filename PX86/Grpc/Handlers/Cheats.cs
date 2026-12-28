using System.Globalization;
using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Cheats a debugger gives the console's cheat engine, on top of the game's own patches. They last
// while the game does: the patch file and the player's selection are never changed.
internal static partial class Cdp
{
    private static readonly object cheatLock = new();
    private static readonly List<(V1.Cheat Cheat, List<string> Codes)> cheats = new();
    private static Owner cheatsOf;
    private static string? cheatsFile; // The game file the console asked for them with.

    private static void RegisterCheats()
    {
        Handle<V1.ListCheatsRequest, V1.ListCheatsReply>("Cheats/List", Locked<V1.ListCheatsRequest, V1.ListCheatsReply>(ListCheats));
        Handle<V1.AddCheatRequest, V1.AddCheatReply>("Cheats/Add", Locked<V1.AddCheatRequest, V1.AddCheatReply>(AddCheat));
        Handle<V1.RemoveCheatRequest, V1.RemoveCheatReply>("Cheats/Remove", Locked<V1.RemoveCheatRequest, V1.RemoveCheatReply>(RemoveCheat));
        Handle<V1.SetCheatEnabledRequest, V1.SetCheatEnabledReply>("Cheats/SetEnabled",
            Locked<V1.SetCheatEnabledRequest, V1.SetCheatEnabledReply>(SetCheatEnabled));
    }

    // For PatchFile.Selected: the ones that are on, a block of codes each.
    internal static void AppendCheats(string gameFile, List<PatchFile.Entry> entries)
    {
        lock (cheatLock)
        {
            if (cheats.Count == 0) return;
            cheatsFile ??= gameFile;
            if (!cheatsOf.Active || cheatsFile != gameFile) { cheats.Clear(); return; }
            foreach (var (cheat, codes) in cheats)
                if (cheat.Enabled)
                    foreach (string code in codes) entries.Add(new PatchFile.Entry { Name = cheat.Name, Code = code });
        }
    }

    private static V1.ListCheatsReply ListCheats(CdpContext context, V1.ListCheatsRequest request, CancellationToken cancel)
    {
        var reply = new V1.ListCheatsReply();
        lock (cheatLock)
            if (cheatsOf.Active) reply.Cheats.AddRange(cheats.Select(c => CheatRecord(c.Cheat)));
        return reply;
    }

    private static V1.Cheat CheatRecord(V1.Cheat cheat) =>
        new() { Id = cheat.Id, Name = cheat.Name, Format = cheat.Format, Code = cheat.Code, Enabled = cheat.Enabled };

    // Taken whole or, with a line the engine cannot run, not at all. One with the same id is replaced.
    private static V1.AddCheatReply AddCheat(CdpContext context, V1.AddCheatRequest request, CancellationToken cancel)
    {
        if (request.Cheat is not { } given || given.Name.Length + given.Id.Length == 0) throw RpcError.Invalid("A cheat needs a name");
        string[] formats = context.Target.CheatFormats;
        V1.Cheat cheat = CheatRecord(given);
        if (cheat.Format.Length == 0) cheat.Format = formats[0];
        if (!formats.Contains(cheat.Format))
            throw new RpcError(12, $"This console applies {string.Join(" and ", formats)} codes; convert '{cheat.Format}' to one first");
        // The id is the name unless the client gave one: clients replace a cheat by its name.
        if (cheat.Id.Length == 0) cheat.Id = cheat.Name;
        if (cheat.Name.Length == 0) cheat.Name = cheat.Id;

        var reply = new V1.AddCheatReply();
        List<string> codes = ReadCodes(cheat.Code, cheat.Format, reply.Errors);
        if (reply.Errors.Count != 0) return reply;
        if (codes.Count == 0) throw RpcError.Invalid("The cheat has no codes");
        lock (cheatLock)
        {
            if (!cheatsOf.Active)
            {
                cheats.Clear();
                cheatsOf = Owner.Of(context);
            }
            if (cheats.Count == 0) cheatsFile = null;
            int index = cheats.FindIndex(c => c.Cheat.Id == cheat.Id);
            if (index < 0) cheats.Add((cheat, codes));
            else cheats[index] = (cheat, codes);
        }
        context.Console.ApplyPatches();
        reply.Cheat = CheatRecord(cheat);
        return reply;
    }

    private static V1.RemoveCheatReply RemoveCheat(CdpContext context, V1.RemoveCheatRequest request, CancellationToken cancel)
    {
        lock (cheatLock) cheats.RemoveAt(CheatIndex(request.Id));
        context.Console.ApplyPatches();
        return new V1.RemoveCheatReply();
    }

    private static V1.SetCheatEnabledReply SetCheatEnabled(CdpContext context, V1.SetCheatEnabledRequest request, CancellationToken cancel)
    {
        lock (cheatLock) cheats[CheatIndex(request.Id)].Cheat.Enabled = request.Enabled;
        context.Console.ApplyPatches();
        return new V1.SetCheatEnabledReply();
    }

    private static int CheatIndex(string id)
    {
        int index = cheatsOf.Active ? cheats.FindIndex(c => c.Cheat.Id == id) : -1;
        return index >= 0 ? index : throw new RpcError(5, "Unknown cheat");
    }

    // A cheat's text as the engine's code lines, a block for each cheat in it: a blank line ends one,
    // and its first line may be its name. The lines that cannot be run go to `errors`, from 1.
    internal static List<string> ReadCodes(string text, string format, Dictionary<uint, string> errors)
    {
        List<string> blocks = new();
        List<(uint Address, uint Data, uint Line)> block = new();
        bool named = false;
        uint number = 0;
        void Finish()
        {
            if (block.Count != 0) blocks.Add(EngineCodes(block, format, errors));
            block.Clear();
            named = false;
        }
        foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            number++;
            int comment = raw.IndexOf("//", StringComparison.Ordinal);
            string line = (comment < 0 ? raw : raw[..comment]).Trim();
            if (line.Length == 0)
            {
                if (comment < 0) Finish();
                continue;
            }
            string[] words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 2 && words[0].Length == 8 && words[1].Length == 8 &&
                uint.TryParse(words[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint address) &&
                uint.TryParse(words[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint data))
                block.Add((address, data, number));
            // A name, unless it reads as a mistyped code.
            else if (block.Count == 0 && !named && !(words.Length > 1 && words.All(w => w.All(char.IsAsciiHexDigit)) && line.Any(char.IsAsciiDigit)))
                named = true;
            else
                errors[number] = "Not a code (AAAAAAAA DDDDDDDD)";
        }
        Finish();
        return blocks;
    }

    private static string EngineCodes(List<(uint Address, uint Data, uint Line)> block, string format, Dictionary<uint, string> errors)
    {
        string[] lines = block.Select(c => $"{c.Address:X8} {c.Data:X8}").ToArray();
        for (int i = 0; i < block.Count;)
        {
            var (address, data, line) = block[i];
            uint type = address >> 28;
            // The lines of this code: those after the first hold its values, not commands.
            ulong length = 1;
            if (type is 4 or 5 or 8 || type == 3 && ((address >> 20) & 0xF) is 4 or 5) length = 2;
            else if (type == 6 && i + 1 < block.Count)
                length = block[i + 1].Address >> 24 == 0
                    ? 2 + (ulong)(Math.Max(block[i + 1].Address & 0xFFFF, 1) >> 1)  // levels, their offsets two to a line
                    : ((ulong)data + 3) / 2 + 1;                                    // steps, a word each, and the last one's value
            else if (type == 6) length = 2;
            if (length > (ulong)(block.Count - i))
            {
                errors[line] = "The code's last lines are missing";
                break;
            }
            if (type == 0xB) errors[line] = "The engine has no timer codes (type B)";
            // xbox-raw differs in two types: C is a frame timer, and E counts in 12 bits and marks
            // 8-bit compares in its second word.
            else if (format == "xbox-raw" && type == 0xC) errors[line] = "The engine has no timer codes (xbox-raw type C)";
            else if (format == "xbox-raw" && type == 0xE)
            {
                if ((address & 0x0F000000) != 0) errors[line] = "A compare covers at most 255 lines";
                else if (data >> 31 != 0) lines[i] = $"{address | 0x01000000:X8} {data & 0x7FFFFFFF:X8}";
            }
            i += (int)length;
        }
        return string.Join('\n', lines);
    }
}
