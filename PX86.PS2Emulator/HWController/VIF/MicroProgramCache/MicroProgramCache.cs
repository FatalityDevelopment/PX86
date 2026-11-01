using PX86;
namespace PX86.PS2Emulator.HWController;

/// <summary>
/// Catalog for completed VIF MPG uploads and their compiled native pairs.
///
/// Program identity is based only on the uploaded microcode words. The
/// destination micro-memory address is metadata only and is intentionally
/// excluded from hashing/equality, so the same code uploaded at a different
/// address resolves to the same program id.
///
/// Native versions additionally match placement and chain lifetime because
/// emitted branches and chain helper addresses are not relocatable.
/// </summary>
internal sealed partial class VifMicroProgramCache
{
    private readonly record struct CacheRange(int Source, int Destination, int Count);

    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    private sealed class Entry
    {
        public int Id;
        public ulong Hash;
        public uint[] WordIndices;
        public uint[] Words;
        public uint StartByteAddress;
        public uint EndByteAddress;
        public List<NativeProgram>? NativePrograms;
        public List<NativeProgramVu0>? NativeProgramsVu0;
    }

    private readonly int vifId;
    private readonly bool[] touched;
    private readonly uint[] uploadedWords;
    private readonly int[] touchedIndices;
    private readonly List<Entry> entries = new List<Entry>(32);

    private int touchedCount;
    private uint pendingStartWordIndex = uint.MaxValue;
    private uint pendingEndWordIndex = uint.MaxValue;
    private int activeProgramId = -1;
    private uint activeProgramStartByteAddress = uint.MaxValue;
    private uint activeProgramEndByteAddress = uint.MaxValue;
    private int nextProgramId;

    public bool HasPendingUpload => touchedCount != 0;

    internal unsafe void CompleteUpload(uint[] code, uint startWord, uint wordCount)
    {

        // smartVU: the upload moves the unit to the image state it produced.
        if (vifId == 1 ? Vif.instance.vu1SmartVuMode : Vif.instance.vu0SmartVuMode)
            SmartVuCompleteUpload(code, startWord, wordCount);

        // smartV2: the programs this upload lands on are withdrawn; its pairs are the
        // program the next start runs.
        if (vifId == 1 && Vif.instance.vu1SmartV2Mode)
            SmartV2CompleteUpload(startWord, wordCount);
        if (vifId == 0 && Vif.instance.vu0SmartV2Mode)
            SmartV2Vu0CompleteUpload(startWord, wordCount);

        // The catalog below exists for the CD recompiler. VU1 outside mode 1 never reads
        // it, nor does VU0 outside the CD chain (its mode 2 still executes there).
        if (vifId == 1 ? !Vif.instance.vu1CdMode : !Vif.instance.vu0CdChainMode)
            return;

        // Key the whole completed command, including words that arrived before a
        // save-state restore or across DMA fragments. No partial upload is keyed.
        ClearPending();
        for (uint i = 0; i < wordCount; i++)
        {
            uint index = (startWord + i) & (uint)(code.Length - 1);
            RecordWrite(index, code[index]);
        }
        FinalizeUpload();
    }



    public VifMicroProgramCache(int vifId, int codeWordCount,
        PX86.PS2Emulator.VU.VU1.VU1? nativeVu = null, PX86.PS2Emulator.VU.VU0.VU0? nativeVu0 = null)
    {
        this.vifId = vifId;
        this.nativeVu = nativeVu;
        this.nativeVu0 = nativeVu0;
        touched = new bool[codeWordCount];
        uploadedWords = new uint[codeWordCount];
        touchedIndices = new int[codeWordCount];
    }

    public void RecordWrite(uint wordIndex, uint value)
    {
        int index = (int)wordIndex;
        if ((uint)index >= (uint)touched.Length)
            return;

        if (touchedCount == 0)
            pendingStartWordIndex = wordIndex;

        pendingEndWordIndex = wordIndex;

        if (!touched[index])
        {
            touched[index] = true;
            touchedIndices[touchedCount++] = index;
        }

        uploadedWords[index] = value;
    }

    public void FinalizeUpload()
    {
        if (touchedCount == 0)
            return;

        // Canonicalize the uploaded code by micro-memory order. Addresses are
        // used only to establish word order and dump metadata; they are NOT
        // part of program identity.
        Array.Sort(touchedIndices, 0, touchedCount);

        uint uploadStartByteAddress = pendingStartWordIndex << 2;
        uint uploadEndByteAddress = pendingEndWordIndex << 2;

        ulong hash = ComputeCodeHash();
        Entry entry = FindByCode(hash);

        if (entry == null)
        {
            int id = nextProgramId++;
            entry = CreateEntry(id, hash);
            entries.Add(entry);
            activeProgramId = id;
            activeProgramStartByteAddress = uploadStartByteAddress;
            activeProgramEndByteAddress = uploadEndByteAddress;

        }
        else
        {
            activeProgramId = entry.Id;
            activeProgramStartByteAddress = uploadStartByteAddress;
            activeProgramEndByteAddress = uploadEndByteAddress;
        }

        PublishNative(entry);
        PublishNativeVu0(entry);
        ClearPending();
    }

    public void ResetPendingUpload()
    {
        ClearPending();
    }

    public void ResetCatalog()
    {
        ClearPending();
        entries.Clear();
        residentProgram = null;
        residentProgramVu0 = null;
        activeProgramId = -1;
        activeProgramStartByteAddress = uint.MaxValue;
        activeProgramEndByteAddress = uint.MaxValue;
        nextProgramId = 0;
        SmartVuResetCatalog();
        SmartV2ResetCatalog();
        SmartV2Vu0ResetCatalog();
    }

    public void OnStateLoad()
    {
        // The save-state loader restores VU micro memory separately. Keep the
        // discovered catalog, but do not claim that the pre-load upload is
        // still the currently selected program.
        ClearPending();
        residentProgram = null;
        residentProgramVu0 = null;
        activeProgramId = -1;
        activeProgramStartByteAddress = uint.MaxValue;
        activeProgramEndByteAddress = uint.MaxValue;
    }

    private ulong ComputeCodeHash()
    {
        ulong hash = FnvOffset;
        hash = Mix(hash, (uint)touchedCount);

        for (int i = 0; i < touchedCount; i++)
        {
            int index = touchedIndices[i];
            hash = Mix(hash, uploadedWords[index]);
        }

        return hash;
    }

    private Entry FindByCode(ulong hash)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            Entry entry = entries[i];
            if (entry.Hash != hash || entry.Words.Length != touchedCount)
                continue;

            bool same = true;
            for (int j = 0; j < touchedCount; j++)
            {
                int index = touchedIndices[j];
                if (entry.Words[j] != uploadedWords[index])
                {
                    same = false;
                    break;
                }
            }

            if (same)
                return entry;
        }

        return null;
    }

    private Entry CreateEntry(int id, ulong hash)
    {
        uint[] indices = new uint[touchedCount];
        uint[] words = new uint[touchedCount];

        for (int i = 0; i < touchedCount; i++)
        {
            int index = touchedIndices[i];
            indices[i] = (uint)index;
            words[i] = uploadedWords[index];
        }

        uint startByteAddress = indices[0] << 2;
        uint endByteAddress = indices[indices.Length - 1] << 2;

        return new Entry
        {
            Id = id,
            Hash = hash,
            WordIndices = indices,
            Words = words,
            StartByteAddress = startByteAddress,
            EndByteAddress = endByteAddress
        };
    }

    private string GetDumpDirectory()
    {
        return Path.Combine("dumps", $"microVU{vifId}");
    }


    private void ClearPending()
    {
        for (int i = 0; i < touchedCount; i++)
            touched[touchedIndices[i]] = false;

        touchedCount = 0;
        pendingStartWordIndex = uint.MaxValue;
        pendingEndWordIndex = uint.MaxValue;
    }

    private static ulong Mix(ulong hash, uint value)
    {
        hash ^= value;
        return hash * FnvPrime;
    }
}
