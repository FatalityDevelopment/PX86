using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodeList = PX86.CodeListArchive.CodeList;

namespace PX86.Menus
{
    // Searching CheatArchives.net for a game's codes. An opened set shows them one by one; those
    // that are taken wait in a cart until a list is chosen for them.
    internal sealed partial class CheatCodesMenu
    {
        private readonly UITextBox searchBox = new(new UIRect(26, 44, 470, 24), false, 128);
        private readonly UIListPane gamePane = new(new UIRect(26, 92, 340, 308), 28);
        private static readonly UIRect SetsClosed = new(376, 92, 238, 308), SetsOpened = new(26, 62, 238, 84);
        private readonly UIListPane setPane = new(SetsClosed, 28);
        private readonly UIListPane openPane = new(new UIRect(26, 171, 238, 228), 19);
        private readonly UITextBox onText = new(new UIRect(274, 153, 166, 246), true, int.MaxValue, true), offText = new(new UIRect(448, 153, 166, 246), true, int.MaxValue, true);
        private readonly UIListPane cartPane = new(new UIRect(26, 62, 284, 312), 26), pickPane = new(new UIRect(320, 62, 294, 312), 22);
        private readonly List<(CheatArchives.Code Code, string From, CheatArchives.Game Game, string File, string Device)> cart = new();
        private readonly List<(string Heading, CheatArchives.Code? Code)> shown = new(); // The opened set.
        private readonly HashSet<CheatArchives.Code> ticked = new(ReferenceEqualityComparer.Instance);
        private CheatArchives.CodeSet? tickedSet;
        private bool newPicked;
        private long slideStart;
        private bool slideOpen;
        private List<CheatArchives.Game> found = new();
        private bool foundByDisc;
        private List<CheatArchives.CodeSet> sets = new();
        private readonly ConcurrentQueue<Action> answers = new();
        private CancellationTokenSource? asking;
        private bool Working => asking != null;

        private void ResetOnline()
        {
            StopAsking();
            found = new();
            sets = new();
            gamePane.Reset(0);
            setPane.Place(SetsClosed);
            setPane.Reset(0);
            slideStart = 0;
        }

        private CheatArchives.CodeSet? Set => setPane.Selected >= 0 && setPane.Selected < sets.Count ? sets[setPane.Selected] : null;
        private CheatArchives.Code? Shown => openPane.Selected >= 0 && openPane.Selected < shown.Count ? shown[openPane.Selected].Code : null;
        private CodeList? Picked => pickPane.Selected >= 0 && pickPane.Selected < rows.Count ? rows[pickPane.Selected].List : null;
        private bool InCart(CheatArchives.Code code) => cart.Exists(taken => ReferenceEquals(taken.Code, code));

        private const string OwnLibrary = CheatArchives.Site + " cannot be reached. These codes are from your own library.";

        private void StopAsking()
        {
            asking?.Cancel();
            asking = null;
        }

        private void OpenOnline()
        {
            view = View.Online;
            string title = Target is { } target ? TitleOf(target) : string.Empty;
            searchBox.SetText(CheatArchives.PlainTitle(title));
            if (title.Length != 0) Search(byDisc: true);
            else typing = searchBox;
        }

        private void Search(bool byDisc)
        {
            string wanted = searchBox.Text.Trim();
            string? file = byDisc && Target is { } target ? games.Find(known => CodeListArchive.SameFile(known.File, target.File)).File : null;
            Consoles type = this.type;
            string place = console;
            typing = null;
            view = View.Online;
            ResetOnline();
            Ask("Searching...", async cancel =>
            {
                try { return (await CheatArchives.Search(type, wanted, file, cancel).ConfigureAwait(false), false); }
                catch (CheatArchives.Unavailable) when (new CodeLibrary(type, place).Search(wanted, file) is { Count: > 0 } known) { return ((known, false), true); }
            }, answer =>
            {
                ((found, foundByDisc), bool own) = answer;
                gamePane.Reset(found.Count);
                status = found.Count == 0 ? "No game was found. Try a shorter title." : string.Empty;
                if (found.Count != 0) SelectGame(0);
                if (own) status = OwnLibrary;
            });
        }

        private void SelectGame(int index)
        {
            if (index == gamePane.Selected) return;
            StopAsking();
            gamePane.Select(index);
            sets = new();
            setPane.Reset(0);
            CheatArchives.Game picked = found[index];
            Consoles type = this.type;
            string place = console;
            Ask("Getting its codes...", async cancel =>
            {
                try { return (await CheatArchives.Codes(type, picked.Id, cancel).ConfigureAwait(false), false); }
                catch (CheatArchives.Unavailable) when (new CodeLibrary(type, place).Codes(picked.Id) is { } known) { return (known, true); }
            }, answer =>
            {
                (sets, bool own) = answer;
                setPane.Reset(sets.Count, sets.Count == 0 ? -1 : 0);
                status = sets.Count == 0 ? "This game has no codes for a running game." : own ? OwnLibrary : string.Empty;
            });
        }

        // The player's own copy of a game that was found, or empty: known by its disc, or by a title
        // that only one of the games found has.
        private string FileOf(CheatArchives.Game picked)
        {
            if (foundByDisc && Target is { } target) return target.File;
            if (found.FindAll(other => SameTitle(other.Title, picked.Title)).Count != 1) return string.Empty;
            var own = games.FindAll(known => SameTitle(CheatArchives.PlainTitle(known.Title), picked.Title));
            return own.Count == 1 ? own[0].File : string.Empty;
        }

        private static bool SameTitle(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private void OpenSet()
        {
            view = View.Opened;
            typing = null;
            setPane.Place(SetsOpened);
            setPane.Select(setPane.Selected);
            ShowSet();
            Slide(true);
        }

        private void CloseSet()
        {
            view = View.Online;
            typing = null;
            setPane.Place(SetsClosed);
            setPane.Select(setPane.Selected);
            Slide(false);
        }

        private void SelectSet(int index)
        {
            if (index == setPane.Selected) return;
            setPane.Select(index);
            if (view == View.Opened) ShowSet();
        }

        private void ShowSet()
        {
            shown.Clear();
            if (tickedSet != Set) ticked.Clear();
            tickedSet = Set;
            string heading = string.Empty;
            foreach (CheatArchives.Code code in Set!.Codes)
            {
                if (code.Category != heading) shown.Add((heading = code.Category, null));
                shown.Add((string.Empty, code));
            }
            openPane.Reset(shown.Count);
            ShowCode(shown.FindIndex(row => row.Code != null));
        }

        private void ShowCode(int index)
        {
            openPane.Select(index);
            CheatArchives.Code? code = Shown;
            onText.SetText(code?.Text ?? string.Empty);
            offText.SetText(code?.Off ?? string.Empty);
            status = code?.Problem ?? string.Empty;
        }

        private bool CanTick((string Heading, CheatArchives.Code? Code) row) => row.Code != null && !InCart(row.Code);
        private bool AllTicked => ticked.Count != 0 && shown.TrueForAll(row => !CanTick(row) || ticked.Contains(row.Code!));

        // A code in the cart is taken out of it instead.
        private void Tick(int index)
        {
            ShowCode(index);
            if (Shown is not { } code) return;
            if (InCart(code)) cart.RemoveAll(taken => ReferenceEquals(taken.Code, code));
            else if (!ticked.Remove(code)) ticked.Add(code);
        }

        private void TickAll()
        {
            bool clear = AllTicked;
            ticked.Clear();
            if (clear) return;
            foreach (var row in shown)
                if (CanTick(row)) ticked.Add(row.Code!);
        }

        // Puts the checked codes in the cart, or the one shown when none is checked.
        private void TakeCodes()
        {
            if (ticked.Count == 0) ticked.Add(Shown!);
            CheatArchives.Game game = found[gamePane.Selected];
            string file = FileOf(game);
            foreach (CheatArchives.Code code in Set!.Codes)
                if (ticked.Contains(code)) cart.Add((code, From, game, file, Set.Device));
            ticked.Clear();
        }

        private string From => $"{found[gamePane.Selected].Title}, {Set!.Device}";

        // With codes in the cart, asks which list they are for.
        private void FinishOnline()
        {
            typing = null;
            if (view == View.Opened)
            {
                if (ticked.Count != 0) TakeCodes();
                CloseSet();
            }
            slideStart = 0;
            if (cart.Count == 0)
            {
                StepBack();
                return;
            }
            view = View.Pick;
            status = string.Empty;
            cartPane.Reset(cart.Count);
        }

        private void RemovePicked()
        {
            cart.RemoveAt(cartPane.Selected);
            cartPane.SetCount(cart.Count);
            if (cart.Count == 0) StepBack();
        }

        private void AddPicked(CodeList list)
        {
            int asked = cart.Count, before = list.Codes.Count;
            int count = archive.AddCodes(list, cart.ConvertAll(taken => (taken.Code.Category, taken.Code.Entry)));
            // Only what was added to a list is kept in the game's library, never a search result.
            CodeLibrary library = new(type, console);
            foreach (var game in cart.GroupBy(taken => taken.Game.Id)) library.Add(game.First().Game, game.First().File, [.. game.Select(taken => (taken.Device, taken.Code))]);
            cart.Clear();
            newPicked = false;
            CloseField();
            ResetOnline();
            view = View.Lists;
            ShowRows(list);
            if (ListChanged(Math.Min(before, list.Codes.Count - 1)))
                status = $"{(count == 1 ? "1 code" : $"{count} codes")} added to '{list.Name}'{(count == asked ? "" : $", {asked - count} already in it")}.";
        }

        private const int SlideTime = 180;

        private void Slide(bool open)
        {
            slideOpen = open;
            slideStart = Environment.TickCount64;
        }

        // How far the opened set has moved in: 0 to 1.
        private float Opening()
        {
            float t = slideStart == 0 ? 1 : Math.Min(1, (Environment.TickCount64 - slideStart) / (float)SlideTime);
            t = 1 - (1 - t) * (1 - t);
            return slideOpen || slideStart == 0 && view == View.Opened ? t : 1 - t;
        }

        // The answer is handed to the page's own thread, unless something else was asked meanwhile.
        private void Ask<T>(string doing, Func<CancellationToken, Task<T>> work, Action<T> done)
        {
            CancellationTokenSource source = asking = new();
            status = doing;
            _ = Task.Run(async () =>
            {
                Action answer;
                try
                {
                    T result = await work(source.Token).ConfigureAwait(false);
                    answer = () => done(result);
                }
                catch (OperationCanceledException) { return; }
                catch (CheatArchives.Unavailable ex)
                {
                    string message = ex.Message;
                    answer = () => status = message;
                }
                answers.Enqueue(() =>
                {
                    if (asking != source) return;
                    asking = null;
                    answer();
                });
            });
        }

        // True when something changed on screen.
        internal bool Poll()
        {
            bool changed = false;
            while (answers.TryDequeue(out Action? answer))
            {
                answer();
                changed = true;
            }
            if (slideStart != 0)
            {
                if (Environment.TickCount64 - slideStart >= SlideTime) slideStart = 0;
                changed = true;
            }
            return changed;
        }
    }
}
