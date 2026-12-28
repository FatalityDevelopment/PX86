using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PX86.GameDatabase;

namespace PX86.Menus
{
    // Executables found in a folder are not added like its games: they are listed, and the ticked ones are added.
    public sealed partial class MainMenu
    {
        private const int ProgramRows = 9, ProgramRowHeight = 17;
        private static readonly UIRect ProgramDialogBounds = new(60, 56, 520, 336);
        private static readonly UIRect ProgramAllBounds = new(80, 162, 200, 20);
        private static readonly UIRect ProgramListBounds = new(80, 186, 466, ProgramRows * ProgramRowHeight);
        private static readonly UIRect ProgramScrollBounds = new(552, 186, 14, ProgramRows * ProgramRowHeight);
        private static readonly object ProgramAllTarget = new(), ProgramTarget = new(), ProgramScrollTarget = new();

        private GameInfo[] programs = [];
        private string[] programNames = [];
        private readonly HashSet<int> tickedPrograms = [];
        private int programScroll;
        private bool draggingProgramScrollbar;

        private int LastProgramScroll => Math.Max(0, programs.Length - ProgramRows);

        // Which of the files found are asked about, and the folder their names are shown from.
        private Predicate<string>? askAbout;
        private string askFolder = string.Empty;

        private void HoldPrograms(List<GameInfo> found)
        {
            programs = askAbout is { } ask ? found.Where(game => game.MediaType == 1 && ask(game.FilePath)).ToArray() : [];
            if (programs.Length == 0) return;
            found.RemoveAll(programs.Contains);
            programs = programs.Where(program => Array.Exists(consoles, console => console.Enabled && console.ConsoleType == program.ConsoleType))
                .OrderBy(program => Array.FindIndex(consoles, console => console.ConsoleType == program.ConsoleType)).ToArray();
            programNames = Array.ConvertAll(programs, program => askFolder.Length == 0 ? program.FilePath : Path.GetRelativePath(askFolder, program.FilePath));
            tickedPrograms.Clear();
            tickedPrograms.UnionWith(Enumerable.Range(0, programs.Length));
            programScroll = 0;
        }

        private void ClosePrograms(bool add)
        {
            draggingProgramScrollbar = false;
            List<GameInfo> chosen = add ? programs.Where((_, index) => tickedPrograms.Contains(index)).ToList() : [];
            programs = [];
            programNames = [];
            if (chosen.Count == 0) return;
            StartImportCounts("Adding to library");
            QueueImports(chosen);
        }

        private UIRect ProgramRowBounds(int index) =>
            new(ProgramListBounds.X, ProgramListBounds.Y + (index - programScroll) * ProgramRowHeight, ProgramListBounds.Width, ProgramRowHeight);

        private (float Top, float Height) ProgramThumb()
        {
            float height = Math.Max(22, ProgramScrollBounds.Height * ProgramRows / programs.Length);
            return (ProgramScrollBounds.Y + (ProgramScrollBounds.Height - height) * programScroll / LastProgramScroll, height);
        }

        private void DrawPrograms(UIRenderContext canvas)
        {
            canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 125);
            canvas.BlurBackdrop(ProgramDialogBounds);
            canvas.Tint(ProgramDialogBounds, Background, 215);
            canvas.Tint(new UIRect(65, 62, 510, 38), SelectedPanel, 48);
            canvas.DrawLine(76, 106, 564, 106, Divider);
            canvas.DrawText("ADD GAMES", new UIRect(80, 68, 480, 30), 16, true, MainText);
            canvas.DrawText(AddedText(importedGameCount, existingGameCount), new UIRect(80, 112, 480, 20), 13, false, MainText, true);
            canvas.DrawText("These were detected as executable files, add them?", new UIRect(80, 136, 480, 20), 13, false, MainText, true);
            DrawCheckSquare(canvas, new UIRect(ProgramAllBounds.X + 4, ProgramAllBounds.Y + 4, 12, 12), tickedPrograms.Count == programs.Length);
            canvas.DrawText($"Select All ({tickedPrograms.Count} of {programs.Length} selected)", new UIRect(ProgramAllBounds.X + 24, ProgramAllBounds.Y, 176, ProgramAllBounds.Height), 11, false, SecondaryText, true);
            canvas.Tint(ProgramListBounds, Panel, 110);
            for (int i = programScroll; i < Math.Min(programs.Length, programScroll + ProgramRows); i++)
            {
                UIRect row = ProgramRowBounds(i);
                DrawCheckSquare(canvas, new UIRect(row.X + 4, row.Y + 3, 12, 12), tickedPrograms.Contains(i));
                canvas.DrawText(programNames[i], new UIRect(row.X + 24, row.Y, 324, row.Height), 11, false, MainText, true);
                canvas.DrawTextRight(consoles[Array.FindIndex(consoles, console => console.ConsoleType == programs[i].ConsoleType)].Name,
                    new UIRect(row.X + 354, row.Y, 106, row.Height), 10, false, MutedText);
            }
            if (LastProgramScroll > 0)
            {
                float x = ProgramScrollBounds.X + 7;
                var (top, height) = ProgramThumb();
                canvas.DrawLine(x, ProgramScrollBounds.Y, x, ProgramScrollBounds.Y + ProgramScrollBounds.Height, Divider, 3);
                canvas.Tint(new UIRect(x - 4, top, 8, height), Accent, 74);
                canvas.Fill(new UIRect(x - 1, top + 2, 3, height - 4), Accent, 2);
            }
            foreach (var (bounds, caption, choice) in DiscDialogButtons) DrawDialogButton(canvas, caption, bounds, discDialogHover == choice);
        }

        private void PressPrograms(UIRenderContext canvas, int x, int y)
        {
            if (canvas.HitTest(ProgramAllBounds, x, y))
            {
                if (tickedPrograms.Count == programs.Length) tickedPrograms.Clear();
                else tickedPrograms.UnionWith(Enumerable.Range(0, programs.Length));
            }
            else if (LastProgramScroll > 0 && canvas.HitTest(ProgramScrollBounds, x, y))
            {
                draggingProgramScrollbar = true;
                ScrollProgramsTo(canvas, y);
            }
            else if (canvas.HitTest(ProgramListBounds, x, y))
            {
                int row = programScroll + (int)((canvas.ToVirtualY(y) - ProgramListBounds.Y) / ProgramRowHeight);
                if (row < programs.Length && !tickedPrograms.Remove(row)) tickedPrograms.Add(row);
            }
        }

        private void ScrollProgramsTo(UIRenderContext canvas, int y)
        {
            float height = ProgramThumb().Height;
            programScroll = Math.Clamp((int)Math.Round((canvas.ToVirtualY(y) - ProgramScrollBounds.Y - height / 2) * LastProgramScroll / (ProgramScrollBounds.Height - height)), 0, LastProgramScroll);
        }

        private void ScrollPrograms(int rows) => programScroll = Math.Clamp(programScroll + rows, 0, LastProgramScroll);

        private void ShowProgram(int index) => programScroll = Math.Clamp(Math.Clamp(programScroll, index - ProgramRows + 1, index), 0, LastProgramScroll);

        private void CollectProgramTargets(List<UITarget> targets)
        {
            targets.Add(new UITarget(ProgramAllTarget, 0, ProgramAllBounds));
            for (int i = 0; i < programs.Length; i++)
                targets.Add(new UITarget(ProgramTarget, i, ProgramRowBounds(i), clip: ProgramListBounds));
            if (LastProgramScroll > 0) targets.Add(new UITarget(ProgramScrollTarget, 0, ProgramScrollBounds, UITargetUse.Pointer | UITargetUse.OwnHover));
        }

        // The list can be long: Right and Left leave it from any row.
        private bool NavigatePrograms(UITarget focus, NavigationCommand command)
        {
            bool row = ReferenceEquals(focus.Owner, ProgramTarget);
            if (ReferenceEquals(focus.Owner, DiscDialogTarget) && command == NavigationCommand.Up) focusRequest = (ProgramTarget, Math.Min(programs.Length, programScroll + ProgramRows) - 1);
            else if (row && command == NavigationCommand.Right) focusRequest = (DiscDialogTarget, 1);
            else if (row && (command == NavigationCommand.Left || command == NavigationCommand.Up && focus.Part == 0)) focusRequest = (ProgramAllTarget, 0);
            else if (row && command == NavigationCommand.Up) focusRequest = (ProgramTarget, focus.Part - 1);
            else if (command == NavigationCommand.Down && ReferenceEquals(focus.Owner, ProgramAllTarget)) focusRequest = (ProgramTarget, programScroll);
            else if (row && command == NavigationCommand.Down) focusRequest = focus.Part + 1 < programs.Length ? (ProgramTarget, focus.Part + 1) : (DiscDialogTarget, 1);
            else return false;
            return true;
        }
    }
}
