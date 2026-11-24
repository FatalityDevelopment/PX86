using System;
using System.IO;

namespace PX86
{
    // Owns recording sessions and their file format. Console implementations
    // provide their own processor-specific SessionFrame subclasses and capture logic.
    public abstract class SessionRecorder
    {
        public enum ProcessorID : byte
        {
            EE = 0,
            VU0 = 1,
            VU1 = 2,
            IOP = 3,
            VR4300 = 4,
            RSP = 5,
            RDP = 6,
            SCPU = 7,
            SMP = 8,
            GSU = 9,
            NES = 10,
            GB = 11,
            GBC = 12,
            GBA = 13,
            Gekko = 14
        }

        public const int SAVEMODE_FULL_FRAME = 0;
        public const int SAVEMODE_CHANGES_ONLY = 1;
        public const int SAVEMODE_PATH_ONLY = 2;

        private readonly string CPUName;
        private readonly string SaveFolder;
        private readonly string SessionTimeStamp;
        private readonly int SessionLimit;
        protected readonly SessionFrame[] Frames;
        protected int FrameLimit => Frames.Length;
        public ProcessorID ID { get; }

        private int SessionCounter;
        private int CurrentFrame = -1;
        private int RecordedFrames;
        private bool FrameLooped;
        private bool isRecording;

        public bool LoopRecording;
        public bool IsRecording => isRecording;
        public string LastError { get; private set; } = string.Empty;

        protected SessionRecorder(ProcessorID id, string name, int frameLimit, int sessionLimit, string folder)
        {
            ID = id;
            CPUName = name;
            Frames = new SessionFrame[Math.Max(1, frameLimit)];
            SessionLimit = Math.Max(1, sessionLimit);
            SaveFolder = folder;
            SessionTimeStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        }

        protected virtual bool InInterrupt() => false;
        protected abstract void CaptureFrame(int index);

        public bool LimitReached() => SessionCounter >= SessionLimit;

        public void Reset()
        {
            isRecording = false;
            SessionCounter = 0;
            CurrentFrame = -1;
            RecordedFrames = 0;
            FrameLooped = false;
            LastError = string.Empty;
        }

        public void Start(bool loop, bool allowInterrupts = true)
        {
            if (isRecording || LimitReached()) return;
            if (!allowInterrupts && InInterrupt()) return;

            LoopRecording = loop;
            CurrentFrame = 0;
            RecordedFrames = 1;
            FrameLooped = false;
            LastError = string.Empty;
            isRecording = true;
            CaptureFrame(0);
        }

        public void Tick(int saveType = 0)
        {
            if (!isRecording || LimitReached()) return;

            if (RecordedFrames == FrameLimit && !LoopRecording)
            {
                Stop(saveType);
                return;
            }

            CurrentFrame = (CurrentFrame + 1) % FrameLimit;
            CaptureFrame(CurrentFrame);
            if (RecordedFrames < FrameLimit) RecordedFrames++;
            else FrameLooped = true;

            if (RecordedFrames == FrameLimit && !LoopRecording)
                Stop(saveType);
        }

        public void Stop(int saveType = 0, int saveMode = SAVEMODE_FULL_FRAME)
        {
            if (!isRecording) return;
            isRecording = false;
            if (LimitReached()) return;
            SessionCounter++;

            string ext = saveType == 0 ? "txt" : "srb";
            int number = 0;
            string filename;
            do
            {
                filename = Path.Combine(SaveFolder, $"{CPUName}_Session_{SessionTimeStamp}_Log_{number}.{ext}");
                number++;
            } while (File.Exists(filename));

            if (!SaveSession(saveType, saveMode, filename))
                Console.Error.WriteLine($"[SessionRecorder] {CPUName}: {LastError}");
        }

        public bool SaveSession(int type, int saveMode, string path)
        {
            if ((uint)type > 1 || (uint)saveMode > SAVEMODE_PATH_ONLY)
            {
                LastError = "Unsupported session file type or recording mode.";
                return false;
            }
            if (RecordedFrames == 0)
            {
                LastError = "No frames captured.";
                return false;
            }

            try
            {
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                int start = FrameLooped ? (CurrentFrame + 1) % FrameLimit : 0;
                SessionFrame? previous = null;

                if (type == 0)
                {
                    using StreamWriter writer = new(path, false);
                    for (int i = 0; i < RecordedFrames; i++)
                    {
                        SessionFrame current = Frames[(start + i) % FrameLimit];
                        writer.WriteLine(saveMode switch
                        {
                            SAVEMODE_CHANGES_ONLY when previous != null => current.ChangesString(previous),
                            SAVEMODE_PATH_ONLY => $"pc={current.Position:X};raw={current.MemoryValue:X16};",
                            _ => current.ToString()
                        });
                        previous = current;
                    }
                }
                else
                {
                    using FileStream file = new(path, FileMode.Create, FileAccess.Write);
                    using BinaryWriter writer = new(file);
                    writer.Write((byte)'.');
                    writer.Write((byte)'p');
                    writer.Write((byte)'x');
                    writer.Write((byte)'8');
                    writer.Write((byte)'6');
                    writer.Write((byte)1);
                    writer.Write((byte)ID);
                    writer.Write((byte)saveMode);
                    writer.Write((uint)RecordedFrames);

                    for (int i = 0; i < RecordedFrames; i++)
                    {
                        SessionFrame current = Frames[(start + i) % FrameLimit];
                        if (saveMode == SAVEMODE_PATH_ONLY) writer.Write(current.PathBytes());
                        else if (saveMode == SAVEMODE_CHANGES_ONLY && previous != null) writer.Write(current.ChangedBytes(previous));
                        else writer.Write(current.ToBytes());
                        previous = current;
                    }
                }

                LastError = string.Empty;
                return true;
            }
            catch (IOException ex) { LastError = ex.Message; return false; }
            catch (UnauthorizedAccessException ex) { LastError = ex.Message; return false; }
        }

        // Loading reconstructs recorded frames, not the guest processor's live state.
        public bool LoadSession(string path)
        {
            try
            {
                using FileStream file = new(path, FileMode.Open, FileAccess.Read);
                if (file.Length < 12)
                {
                    LastError = "Session header is incomplete.";
                    return false;
                }
                using BinaryReader reader = new(file);
                if (reader.ReadByte() != '.' || reader.ReadByte() != 'p' || reader.ReadByte() != 'x' ||
                    reader.ReadByte() != '8' || reader.ReadByte() != '6' || reader.ReadByte() != 1)
                {
                    LastError = "Not a PX86 session log.";
                    return false;
                }
                if (reader.ReadByte() != (byte)ID)
                {
                    LastError = "Session processor ID does not match the recorder.";
                    return false;
                }
                byte mode = reader.ReadByte();
                uint count = reader.ReadUInt32();
                if (mode > SAVEMODE_PATH_ONLY || count == 0 || count > (uint)FrameLimit)
                {
                    LastError = "Invalid session mode or frame count.";
                    return false;
                }

                for (int i = 0; i < (int)count; i++)
                {
                    SessionFrame current = Frames[i];
                    if (mode == SAVEMODE_PATH_ONLY) current.ReadPath(reader);
                    else if (mode == SAVEMODE_CHANGES_ONLY && i > 0) current.ReadChanges(reader, Frames[i - 1]);
                    else current.ReadFull(reader);
                }
                isRecording = false;
                CurrentFrame = (int)count - 1;
                RecordedFrames = (int)count;
                FrameLooped = false;
                LastError = string.Empty;
                return true;
            }
            catch (IOException ex) { LastError = ex.Message; return false; }
            catch (UnauthorizedAccessException ex) { LastError = ex.Message; return false; }
        }

        public bool LoadText(string path)
        {
            try
            {
                using StreamReader reader = new(path);
                int index = 0;
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (index == FrameLimit)
                    {
                        LastError = "Session exceeds the configured frame limit.";
                        return false;
                    }
                    if (index > 0) Frames[index].CopyFrame(Frames[index - 1]);
                    Frames[index].LoadFromString(line);
                    index++;
                }
                if (index == 0)
                {
                    LastError = "No frames found.";
                    return false;
                }
                isRecording = false;
                CurrentFrame = index - 1;
                RecordedFrames = index;
                FrameLooped = false;
                LastError = string.Empty;
                return true;
            }
            catch (IOException ex) { LastError = ex.Message; return false; }
            catch (UnauthorizedAccessException ex) { LastError = ex.Message; return false; }
        }
    }
}
