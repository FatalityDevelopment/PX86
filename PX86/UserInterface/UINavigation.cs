using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PX86
{
    internal enum NavigationCommand { None, Up, Down, Left, Right, Select, Back, PageUp, PageDown, First, Last, NextArea, PreviousArea }

    [Flags]
    internal enum UITargetUse : byte
    {
        Pointer = 1,
        Navigation = 2,
        Both = Pointer | Navigation,
        // The target already draws its own mouse-over state.
        OwnHover = 4,
        // The page lights the target up itself, from UIPage.Highlight.
        PageDrawn = 8
    }

    // One selectable region of a page, in layout coordinates. Owner and Part identify it
    // across frames, so the focus survives scrolling and relayout.
    internal readonly struct UITarget
    {
        public readonly object Owner;
        public readonly int Part;
        public readonly UIRect Bounds;
        // The visible part of a scrolled region; the whole page when absent.
        public readonly UIRect? Clip;
        // The region directional movement measures from, when larger than the highlight.
        public readonly UIRect Area;
        // Regions sharing a column are stepped through row by row, wherever they sit in
        // it, and Up/Down stay inside it.
        public readonly UIRect? Column;
        public readonly UITargetUse Use;

        public UITarget(object owner, int part, UIRect bounds, UITargetUse use = UITargetUse.Both, UIRect? clip = null, UIRect? area = null, UIRect? column = null)
        {
            Owner = owner;
            Part = part;
            Bounds = bounds;
            Use = use;
            Clip = clip;
            Area = area ?? bounds;
            Column = column;
        }

        public bool Navigable => (Use & UITargetUse.Navigation) != 0;
        public (object Owner, int Part) Id => (Owner, Part);
        public bool Is((object Owner, int Part)? id) => id is { } value && Part == value.Part && ReferenceEquals(Owner, value.Owner);
    }

    // Keyboard/controller focus and the soft highlight for a page. It moves between the
    // regions a page reports and activates them as a click, so pages keep one input path.
    internal sealed class UINavigator
    {
        private static readonly long FadeTicks = Stopwatch.Frequency * 12 / 100;

        private readonly List<UITarget> targets = new();
        private readonly Dictionary<(UIPage Page, int Layer), (object Owner, int Part)> remembered = new();
        private UIPage? page;
        private int layer;
        private (object Owner, int Part)? focus;
        private UITarget? focused; // As last resolved, to stay near it when it goes away.
        private (object Owner, int Part)? pressed;
        private (object Owner, int Part)? lit;
        private long litSince;
        private float strength;
        private UITarget shown;
        private bool hasShown;
        private int pointerX = -1, pointerY = -1;

        // True while the keyboard or controller drives the page; moving the mouse ends it.
        public bool Active { get; private set; }
        public (object Owner, int Part)? Focus => focus;

        // Returns false for a repeated position: Windows also sends mouse moves
        // when the window under a still pointer changes.
        public bool PointerMoved(int x, int y)
        {
            if (x == pointerX && y == pointerY) return false;
            pointerX = x;
            pointerY = y;
            Active = false;
            return true;
        }

        public void PointerLeft() => pointerX = pointerY = -1;

        // Whether the pointer is over another region than the one shown.
        public bool PointerChanges(UIPage current, UIRenderContext canvas)
        {
            Collect(current);
            int index = AtPointer(canvas);
            return index < 0 ? lit != null : !targets[index].Is(lit);
        }

        // The pressed region keeps the highlight through a drag.
        public void PointerPressed(UIPage current, int x, int y, int width, int height)
        {
            PointerMoved(x, y);
            Active = false;
            Collect(current);
            int index = AtPointer(new UIRenderContext(IntPtr.Zero, width, height));
            pressed = index < 0 ? null : targets[index].Id;
        }

        public void PointerReleased() => pressed = null;

        public void Navigate(UIPage current, NavigationCommand command, int width, int height)
        {
            if (command == NavigationCommand.None) return;
            if (current.HasTextFocus)
            {
                // A controller cannot type: it finishes or cancels the edit and moves on.
                Active = true;
                current.OnNavigateText(command);
                if (command != NavigationCommand.Up && command != NavigationCommand.Down) return;
            }

            bool reveal = !Active;
            if (reveal)
            {
                // The first press shows where the focus is, starting from the mouse.
                UIRenderContext canvas = new(IntPtr.Zero, width, height);
                Collect(current);
                EnterLayer(current);
                int hovered = AtPointer(canvas);
                Active = true;
                if (hovered >= 0 && targets[hovered].Navigable) SetFocus(current, targets[hovered].Id);
                current.OnPointerHover(canvas, -1, -1);
            }
            if (command == NavigationCommand.Back)
            {
                if (!current.OnHostKeyDown(0x1B, false)) current.OnNavigateBack(focus?.Owner);
                return;
            }

            int index = ResolveFocus(current);
            if (index < 0 || reveal) return;
            if (current.OnNavigate(targets[index], command)) return;
            if (command == NavigationCommand.Select)
            {
                // Preparing the selection may have settled a scroll.
                index = ResolveFocus(current);
                if (index >= 0) Activate(current, targets[index], new UIRenderContext(IntPtr.Zero, width, height));
                return;
            }
            int next = Travel(index, command);
            if (next != index) SetFocus(current, targets[next].Id);
        }

        private int Travel(int from, NavigationCommand command)
        {
            switch (command)
            {
                case NavigationCommand.PageUp: return Repeat(from, NavigationCommand.Up, 6);
                case NavigationCommand.PageDown: return Repeat(from, NavigationCommand.Down, 6);
                case NavigationCommand.First: return Repeat(from, NavigationCommand.Up, int.MaxValue);
                case NavigationCommand.Last: return Repeat(from, NavigationCommand.Down, int.MaxValue);
                case NavigationCommand.NextArea:
                case NavigationCommand.PreviousArea:
                    // Pages with two columns: across to the other one.
                    int right = Repeat(from, NavigationCommand.Right, int.MaxValue);
                    return right != from ? right : Repeat(from, NavigationCommand.Left, 1);
                default: return Repeat(from, command, 1);
            }
        }

        private int Repeat(int from, NavigationCommand direction, int steps)
        {
            for (int next; steps > 0 && (next = Neighbor(from, direction)) >= 0; steps--) from = next;
            return from;
        }

        private static void Activate(UIPage current, UITarget target, UIRenderContext canvas)
        {
            if (target.Owner is UIControl control)
            {
                control.Click();
                return;
            }
            var bounds = canvas.GetBounds(target.Bounds);
            int x = (bounds.Left + bounds.Right) / 2, y = (bounds.Top + bounds.Bottom) / 2;
            if (current.OnOverlayPointerDown(canvas, x, y)) return;
            if (current.OnPointerDown(canvas, x, y)) current.OnPointerUp(canvas, x, y);
        }

        // Chooses the highlighted region for this frame, before the page is drawn.
        public void Prepare(UIPage current, UIRenderContext canvas)
        {
            int index;
            if (Active) index = ResolveFocus(current);
            else
            {
                Collect(current);
                index = pressed != null ? Find(pressed, UITargetUse.Pointer) : AtPointer(canvas);
            }
            hasShown = index >= 0;
            current.Highlight = null;
            if (!hasShown)
            {
                lit = null;
                return;
            }
            shown = targets[index];
            if (!shown.Is(lit))
            {
                lit = shown.Id;
                litSince = Stopwatch.GetTimestamp();
            }
            strength = current.WantsAnimation()
                ? Math.Clamp((Stopwatch.GetTimestamp() - litSince) / (float)FadeTicks, 0f, 1f) : 1f;
            current.Highlight = (shown.Id, strength, Active);
        }

        // A focused button shows its own mouse-over look.
        public bool IsFocused(UIControl control) => Active && hasShown && ReferenceEquals(shown.Owner, control);

        public void Draw(UIRenderContext canvas)
        {
            if (Active && shown.Owner is UIButton) return;
            if (!hasShown || (shown.Use & UITargetUse.PageDrawn) != 0 || (!Active && (shown.Use & UITargetUse.OwnHover) != 0)) return;
            canvas.DrawHighlight(shown.Bounds, shown.Clip, strength, Active);
        }

        private void Collect(UIPage current)
        {
            targets.Clear();
            current.CollectTargets(targets);
            if (current.NavigationModal || current.BlocksUnderlyingControls) return;
            foreach (UIControl control in current.Controls)
                if (control.Visible && control.Enabled && (control is UIButton || control is UIDropdown))
                    targets.Add(new UITarget(control, 0, control.Bounds, UITargetUse.Both | UITargetUse.OwnHover));
        }

        // A popup opens with a fresh focus; closing it returns to where the page was.
        private void EnterLayer(UIPage current)
        {
            int next = current.NavigationLayer;
            bool same = ReferenceEquals(page, current);
            if (same && layer == next) return;
            if (same && next > layer) remembered.Remove((current, next));
            page = current;
            layer = next;
            focus = null;
            focused = null;
            if (remembered.TryGetValue((current, next), out var previous) && Find(previous, UITargetUse.Navigation) >= 0)
                SetFocus(current, previous);
        }

        private int ResolveFocus(UIPage current)
        {
            Collect(current);
            int first = targets.FindIndex(target => target.Navigable);
            if (first < 0) return -1; // Between pages; keep the focus for when it settles.
            EnterLayer(current);
            if (current.TakeFocusRequest() is { } request) SetFocus(current, request);
            if (Find(focus, UITargetUse.Navigation) < 0)
            {
                int index = focused is { } lost ? Nearest(lost) : Find(current.DefaultFocus, UITargetUse.Navigation);
                SetFocus(current, targets[index < 0 ? first : index].Id);
            }
            // Taking the focus can scroll the region into view.
            Collect(current);
            int resolved = Find(focus, UITargetUse.Navigation);
            if (resolved >= 0) focused = targets[resolved];
            return resolved;
        }

        // Another part of the same control, else the closest region.
        private int Nearest(UITarget lost)
        {
            int best = -1;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < targets.Count; i++)
            {
                if (!targets[i].Navigable) continue;
                UIRect a = targets[i].Bounds, b = lost.Bounds;
                float distance = Math.Abs(a.X + a.Width / 2 - b.X - b.Width / 2) + Math.Abs(a.Y + a.Height / 2 - b.Y - b.Height / 2);
                if (!ReferenceEquals(targets[i].Owner, lost.Owner)) distance += 10000;
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                best = i;
            }
            return best;
        }

        private void SetFocus(UIPage current, (object Owner, int Part) id)
        {
            focus = id;
            remembered[(current, layer)] = id;
            current.OnNavigationFocus(id.Owner, id.Part);
        }

        private int Find((object Owner, int Part)? id, UITargetUse use) =>
            id == null ? -1 : targets.FindIndex(target => (target.Use & use) != 0 && target.Is(id));

        // Later regions are drawn over earlier ones.
        private int AtPointer(UIRenderContext canvas)
        {
            if (pointerX < 0 || pointerY < 0) return -1;
            for (int i = targets.Count - 1; i >= 0; i--)
                if ((targets[i].Use & UITargetUse.Pointer) != 0 && canvas.HitTest(targets[i].Bounds, pointerX, pointerY) &&
                    (targets[i].Clip is not { } clip || canvas.HitTest(clip, pointerX, pointerY)))
                    return i;
            return -1;
        }

        // Nearest region beyond the focus in a direction; one that lines up with it
        // wins over a closer one off to the side.
        private int Neighbor(int from, NavigationCommand command)
        {
            bool vertical = command is NavigationCommand.Up or NavigationCommand.Down;
            bool forward = command is NavigationCommand.Down or NavigationCommand.Right;
            var source = Extents(targets[from].Area, vertical, forward);
            UIRect column = targets[from].Column ?? targets[from].Area;
            int best = -1;
            float bestScore = float.MaxValue;
            for (int i = 0; i < targets.Count; i++)
            {
                if (i == from || !targets[i].Navigable) continue;
                var other = Extents(targets[i].Area, vertical, forward);
                if (other.Near < source.Far - 4) continue;
                float gap = Math.Max(0, other.Near - source.Far);
                UIRect otherColumn = targets[i].Column ?? targets[i].Area;
                float side = Math.Max(0, vertical
                    ? Math.Max(otherColumn.X - column.X - column.Width, column.X - otherColumn.X - otherColumn.Width)
                    : Math.Max(other.CrossStart - source.CrossEnd, source.CrossStart - other.CrossEnd));
                if (vertical && side > 0 && (targets[from].Column != null || targets[i].Column != null)) continue;
                float align = vertical ? Math.Abs(other.CrossStart - source.CrossStart)
                    : Math.Abs(other.CrossStart + other.CrossEnd - source.CrossStart - source.CrossEnd) / 2;
                float score = gap + side * (vertical ? 8 : 3) + align * 0.1f;
                if (score >= bestScore) continue;
                bestScore = score;
                best = i;
            }
            return best;
        }

        // Near and far edges, increasing along the movement, then the cross edges.
        private static (float Near, float Far, float CrossStart, float CrossEnd) Extents(UIRect r, bool vertical, bool forward)
        {
            float low = vertical ? r.Y : r.X, high = low + (vertical ? r.Height : r.Width);
            float cross = vertical ? r.X : r.Y, crossEnd = cross + (vertical ? r.Width : r.Height);
            return forward ? (low, high, cross, crossEnd) : (-high, -low, cross, crossEnd);
        }
    }

    public sealed partial class UserInterface
    {
        private readonly UINavigator navigator = new();
        private readonly Input.MenuInput menuInput = new();
        // The character message of a key that moved the focus is not text.
        private bool swallowCharacter;

        private void Navigate(NavigationCommand command)
        {
            if (command == NavigationCommand.None || !displayedVisible || exitActive || pointerCaptured || activePage == null) return;
            hoveredControl = -1;
            navigator.Navigate(activePage, command, surfaceWidth, surfaceHeight);
            RefreshPageAfterInput();
        }

        private bool NavigateByKey(int key, bool controlDown, bool repeat, bool altDown)
        {
            swallowCharacter = false;
            // The key that started a binding capture may still be held.
            if (activePage!.HasInputCapture) return repeat;
            if (activePage.HasTextFocus || controlDown || altDown) return false;
            NavigationCommand command = menuInput.FromKey(key);
            if (command == NavigationCommand.None) return false;
            swallowCharacter = true;
            if (!repeat || command is not (NavigationCommand.Select or NavigationCommand.Back)) Navigate(command);
            return true;
        }

        // Called once per menu frame.
        private void PollMenuController()
        {
            if (Window.ModalInputBlocked)
            {
                IntPtr dialog = Window.ExitDialog;
                NavigationCommand answer = menuInput.Poll(dialog == IntPtr.Zero);
                if (answer != NavigationCommand.None) AnswerExitDialog(dialog, answer);
                return;
            }
            Navigate(menuInput.Poll(activePage?.HasInputCapture == true));
        }

        // The exit confirmation is a native dialog: pass the controller on as its keys.
        private static void AnswerExitDialog(IntPtr dialog, NavigationCommand command)
        {
            const uint WM_KEYDOWN = 0x0100, WM_COMMAND = 0x0111;
            const int IDNO = 7;
            if (command == NavigationCommand.Back)
            {
                PostMessage(dialog, WM_COMMAND, (IntPtr)IDNO, IntPtr.Zero);
                return;
            }
            int key = command switch
            {
                NavigationCommand.Select => 0x0D,
                NavigationCommand.Left or NavigationCommand.Up => 0x25,
                _ => 0x27
            };
            IntPtr button = GetFocus();
            PostMessage(button == IntPtr.Zero ? dialog : button, WM_KEYDOWN, (IntPtr)key, IntPtr.Zero);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetFocus();

        [DllImport("user32.dll", EntryPoint = "PostMessageW")]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    }
}
