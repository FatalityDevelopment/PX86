using System.Text;
using PX86.XBOXEmulator.HWController;
using PX86.XBOXEmulator.CPU;

namespace PX86.XBOXEmulator
{
    public sealed unsafe partial class Program
    {
        // Only invoked on Pause, while the console thread owns all guest state.
        private void ReadDebugState()
        {
            StringBuilder output = new();
            output.AppendLine(cpu.ReadDebugRegisters());
            output.AppendLine($"Last exception vector={cpu.LastExceptionVector:X2} PC={cpu.LastExceptionPC:X8}");
            output.Append("Exception entries:");
            for (int i = 0; i < cpu.ExceptionCounts.Length; i++)
                if (cpu.ExceptionCounts[i] != 0) output.Append($" {i:X2}:{cpu.ExceptionCounts[i]}");
            output.AppendLine();
            output.AppendLine(cpu.ReadPageFaults());
            output.AppendLine($"IA32 compiles {JITx86_x86ia32.BlockCompiles}/{JITx86_x86ia32.TransientCompiles} context {JITx86_x86ia32.ContextUnpublishes} mapping {JITx86_x86ia32.MappingUnpublishes} translation {JITx86_x86ia32.TranslationEvents} mode {JITx86_x86ia32.ModeEvents} invlpg {JITx86_x86ia32.PageInvalidations}");
            output.AppendLine($"IA32 repeated heads={JITx86_x86ia32.RepeatedHeadCompiles} reused={JITx86_x86ia32.CFGReuses} ops={JITx86_x86ia32.EmittedInstructions} sections={JITx86_x86ia32.EmittedSections} single sections={JITx86_x86ia32.SingleInstructionSections} largest={JITx86_x86ia32.LargestSection}");
            output.AppendLine(JITx86_x86ia32.ReadCodeWrites());
            var pic = hw.pic;
            output.AppendLine($"PIC master base={pic.Master.Vector:X2} IRR={pic.Master.Request:X2} ISR={pic.Master.InService:X2} IMR={pic.Master.Mask:X2} ELCR={pic.Master.Level:X2} pins={pic.Master.Pins:X2}");
            output.AppendLine($"PIC slave  base={pic.Slave.Vector:X2} IRR={pic.Slave.Request:X2} ISR={pic.Slave.InService:X2} IMR={pic.Slave.Mask:X2} ELCR={pic.Slave.Level:X2} pins={pic.Slave.Pins:X2}");
            output.Append("Hardware IRQ deliveries:");
            for (int i = 0; i < pic.DeliveredInterrupts.Length; i++) output.Append($" {i}:{pic.DeliveredInterrupts[i]}");
            output.AppendLine();
            output.AppendLine(hw.pit.ReadDebugState());
            output.AppendLine(hw.rtc.ReadDebugState());
            output.AppendLine(hw.lpc.ReadDebugState());
            output.AppendLine(hw.smbus.ReadDebugState());
            output.AppendLine(hw.gpu.ReadDebugState());
            output.AppendLine(hw.ide.ReadDebugState());
            output.AppendLine(hw.usb0.ReadDebugState());
            output.AppendLine(hw.usb1.ReadDebugState());
            // One file on the existing Pause path, no periodic log or hot-path
            // sample counters. Inspect physical FIFO/BDL addresses and PCM peaks.
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "XboxAudioState.txt");
                // The Pause path has stopped WASAPI. Inspect actual PCM already
                // submitted to the shared ring, including frames the host consumed.
                var audio = GameConsole.Audio;
                var state = audio.NativeState;
                int count = (int)Math.Min(state->PushedStereoFrames, (uint)AudioSystem.CapacityFrames);
                int nonzero = 0, peak = 0;
                int first = unchecked(state->WriteFrame - count);
                for (int i = 0; i < count; i++)
                {
                    int sample = audio.Samples[unchecked(first + i) & AudioSystem.FrameMask];
                    int left = (short)sample, right = (short)(sample >> 16);
                    if ((left | right) != 0) nonzero++;
                    peak = Math.Max(peak, Math.Max(Math.Abs(left), Math.Abs(right)));
                }
                string host = $"Host WASAPI pushed={state->PushedStereoFrames} read={state->ReadFrame} write={state->WriteFrame} dropped={state->DroppedStereoFrames} trimmed={audio.DroppedPCMFrames} underruns={audio.UnderrunEvents} volume={audio.Volume} mute={audio.Muted} result={audio.Result}\n" +
                    $"Host PCM history nonzero={nonzero}/{count} peak={peak}";
                // Export the existing pre-volume ring history, in chronological order.
                // No new audio buffer, recording thread, or runtime sample copy.
                using (var wav = new BinaryWriter(File.Create(Path.Combine(AppContext.BaseDirectory, "XboxAudioPCM.wav"))))
                {
                    wav.Write("RIFF"u8); wav.Write(36 + count * 4);
                    wav.Write("WAVEfmt "u8); wav.Write(16); wav.Write((short)1); wav.Write((short)2);
                    wav.Write(48000); wav.Write(192000); wav.Write((short)4); wav.Write((short)16);
                    wav.Write("data"u8); wav.Write(count * 4);
                    for (int i = 0; i < count; i++) wav.Write(audio.Samples[unchecked(first + i) & AudioSystem.FrameMask]);
                }
                File.WriteAllText(path, hw.apu.ReadAudioState() + "\n" + hw.ac97.ReadAudioState() + "\n" + host);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            // A raw byte window preserves backward branches and every instruction
            // boundary even if a disassembly starts at the middle of an opcode.
            output.AppendLine("Code (linear guest addresses):");
            uint start = cpu.PC & 0xFFFFFF80u;
            if (start >= 0x80) start -= 0x80;
            for (int row = 0; row < 24; row++)
            {
                uint address = unchecked(start + (uint)(row * 16));
                output.Append($"{address:X8}: ");
                for (int i = 0; i < 16; i++)
                {
                    int result = cpu.memory.ReadDebug(unchecked(address + (uint)i), out byte data);
                    output.Append(result == 0 ? $"{data:X2} " : "?? ");
                }
                output.AppendLine();
            }
            output.AppendLine("Disassembly (from stopped PC):");
            uint pc = cpu.PC;
            byte* bytes = stackalloc byte[15];
            for (int i = 0; i < 20; i++)
            {
                int count = 0;
                while (count < 15 && cpu.memory.ReadDebug(unchecked(pc + (uint)count), out bytes[count]) == 0) count++;
                if (count == 0) break;
                string instruction = x86ia32.Disassemble(bytes, count, pc, cpu.Code32, cpu.Code32, out int width);
                if (width <= 0) { output.AppendLine($"{pc:X8}: {bytes[0]:X2} {instruction}"); break; }
                output.AppendLine($"{pc:X8}: {Convert.ToHexString(new ReadOnlySpan<byte>(bytes, width)),-30} {instruction}");
                pc = cpu.NextPC(pc, width);
            }
            ConsoleOutput.PrintLine(ConsoleColor.Yellow, output.ToString());
        }
    }
}
