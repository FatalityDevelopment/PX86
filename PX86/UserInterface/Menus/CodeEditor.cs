using System;
using System.Collections.Generic;
using Code = PX86.CodeListArchive.Code;

namespace PX86.Menus
{
    // The fields of one code: its name, the ON code and an optional OFF code.
    internal sealed class CodeEditor(UIRect name, UIRect on, UIRect off)
    {
        internal readonly UITextBox Name = new(name, false, CodeListArchive.MaxCodeName);
        internal readonly UITextBox On = new(on, true, 1024 * 1024), Off = new(off, true, 1024 * 1024);

        internal void Load(Code? code)
        {
            Name.SetText(code?.Name ?? string.Empty);
            On.SetText(code?.Text ?? string.Empty);
            Off.SetText(code?.Off ?? string.Empty);
        }

        internal UITextBox After(UITextBox field) => field == Name ? On : field == On ? Off : Name;

        // The code as typed, in place of the one at `edited` or as a new one. Null when it is not
        // valid, with the cursor of the field at fault on the problem.
        internal Code? Read(Consoles type, List<Code> codes, int edited, out UITextBox field, out string problem)
        {
            string name = CheatText.Name(Name.Text), text = On.Text.TrimEnd('\n', ' '), off = Off.Text.TrimEnd('\n', ' ');
            field = Name;
            problem = string.Empty;
            int same = codes.FindIndex(code => string.Equals(code.Name, name, StringComparison.OrdinalIgnoreCase));
            if (name.Length == 0) problem = "Enter a name for the code.";
            else if (same >= 0 && same != edited) problem = $"There is already a code named '{codes[same].Name}'.";
            else if (text.Length == 0 && off.Length != 0)
            {
                field = On;
                problem = "Enter the ON code too.";
            }
            if (problem.Length != 0) return null;
            foreach (UITextBox box in (UITextBox[])[On, Off])
            {
                string lines = box == On ? text : off;
                int blank = lines.Length == 0 ? -1 : PatchFile.BlankLine(lines);
                if (blank < 0) continue;
                field = box;
                box.GoToLine(blank);
                problem = $"Line {blank + 1} of the {(box == On ? "ON" : "OFF")} code is blank. Remove it before saving.";
                return null;
            }
            Code? before = edited < 0 ? null : codes[edited];
            Code read = new(name, CheatText.ToEngine(type, text), off.Length == 0 ? off : CheatText.ToEngine(type, off), before?.Author);
            read.On = before?.On == true && read.CanRun;
            return read;
        }
    }
}
