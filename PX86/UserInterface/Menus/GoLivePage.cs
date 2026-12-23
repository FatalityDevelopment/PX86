using PX86.Menus.ConsoleSettings;

namespace PX86.Menus
{
    // The confirmation before a stream starts. Without a login it asks for that first,
    // then for the title. Nothing is published until that is confirmed.
    internal sealed class GoLivePage : SettingsPage
    {
        private const string TitleKey = "golive_title", GameKey = "golive_game", TagsKey = "golive_extra_tags", NoGame = "No game";
        private readonly StreamRequests requests = new();
        private StreamPlatform platform = StreamPlatform.All[0];
        private StreamCategory[] games = [];
        private string playing = "";
        private Consoles console;
        private bool open, asked, ready, listed;

        private const int LiveHeight = 9, LoginHeight = 116, RowsHeight = 173, ListTop = 106, ListedGames = 4;
        // While a stream runs the page pauses or ends it instead.
        internal bool Live => GameConsole.Recorder.Streaming;
        private bool Setup => platform.SignedIn && ready && !Live;
        private (bool Live, bool Paused, GameplayRecorder.View View) shown;
        private static (bool, bool, GameplayRecorder.View) StreamState => (GameConsole.Recorder.Streaming, GameConsole.Recorder.Paused, GameConsole.Recorder.Showing);
        private static string Viewers => GameConsole.Recorder.Paused ? "Paused. Viewers see the PX86 screen, without sound." : GameConsole.Recorder.Showing switch
        {
            GameplayRecorder.View.Game => "Viewers see the game.",
            GameplayRecorder.View.Library => "Viewers see the library.",
            _ => "Viewers see the PX86 screen until a game runs."
        };
        private bool ChoosesGame => Setup && !listed && games.Length != 0;
        // Fits the rows, and the game list below them when there is one to choose from.
        protected override int ContentHeight => Live ? LiveHeight : ChoosesGame ? Math.Max(RowsHeight, ListTop + (games.Length + 1) * 25 + 4) :
            platform.SignedIn ? RowsHeight : LoginHeight;
        internal const int LayoutWidth = 484;
        internal int FooterTop => 46 + ContentHeight + 4;
        internal int LayoutHeight => FooterTop + 64;

        internal string Status => Live ? Viewers : requests.Status;
        internal string Caption => Live ? "Live on " + platform.Name : (platform.SignedIn ? "Go Live on " : "Log in to ") + platform.Name;
        internal string ConfirmLabel => Live ? GameConsole.Recorder.Paused ? "Resume Stream" : "Pause Stream" : platform.SignedIn ? "Go Live" : "Log In";
        internal string Channel => platform.Account;
        // Set once the platform is ready; the owner starts the stream and closes the page.
        internal StreamDestination? Destination { get; private set; }

        internal GoLivePage() : base(null, "Go Live")
        {
            Spacer(8, () => !Live);
            Dropdown(StreamPlatform.SettingKey, "Platform", StreamPlatform.Names[0], () => StreamPlatform.Names, () => !requests.Working, () => !Live);
            Toggle(StreamPlatform.SaveLoginKey, "Save Login", true, visible: () => !platform.SignedIn && !Live);
            Note("Your browser opens to approve PX86. Your password is never entered here.", () => !platform.SignedIn && !Live);
            TextField(TitleKey, "Title", visible: () => Setup);
            // The running game. It can only be changed when the platform lists no game by that name.
            Dropdown(GameKey, "Game", NoGame, () => [.. games.Select(g => g.Name), NoGame],
                () => ChoosesGame && !requests.Working, () => Setup);
            TextField(TagsKey, "Extra Tags", visible: () => Setup, limit: 300);
            Note(() => "Always added: " + string.Join(", ", StreamPlatform.FixedTags(console)), () => Setup);
        }

        // game: the title Discord shows for the running game.
        internal void Open(string game, Consoles running, Action changed)
        {
            Close();
            requests.Reset(changed);
            open = true;
            playing = game;
            console = running;
            LoadSettings(string.Empty);
            Set(TitleKey, "", false);
            Set(TagsKey, "", false);
            SelectPlatform();
        }

        internal void Close()
        {
            open = false;
            Destination = null;
            requests.Reset();
        }

        private void SelectPlatform()
        {
            platform = StreamPlatform.Selected;
            Set(StreamPlatform.SettingKey, platform.Name, false);
            asked = ready = false;
            if (!Live) requests.Restore(platform);
        }

        protected override void AfterChange(string key)
        {
            if (key == StreamPlatform.SaveLoginKey)
            {
                global::PX86.Settings.SetValue(key, Value(key));
                StreamPlatform.ApplySaveLogin();
            }
            else if (key == StreamPlatform.SettingKey && Value(key) != platform.Name)
            {
                global::PX86.Settings.SetValue(key, Value(key));
                Set(TitleKey, "", false);
                Set(TagsKey, "", false);
                SelectPlatform();
            }
        }

        internal bool CanConfirm => open && Live || open && !requests.Working &&
            (platform.SignedIn ? ready && Value(TitleKey).Trim().Length != 0 : platform.CanSignIn);

        internal void Confirm()
        {
            FinishSettingsEdit();
            if (!CanConfirm) return;
            if (Live) { GameConsole.Recorder.SetPaused(!GameConsole.Recorder.Paused); return; }
            StreamPlatform chosen = platform;
            if (!chosen.SignedIn) { requests.LogIn(chosen, () => asked = ready = false); return; }
            string title = Value(TitleKey).Trim();
            if (title.Length > chosen.TitleLimit) { requests.Status = $"The title can have at most {chosen.TitleLimit} characters."; return; }
            string[] tags;
            try { tags = chosen.AllTags(console, Value(TagsKey)); }
            catch (StreamPlatformException ex) { requests.Status = ex.Message; return; }
            StreamCategory game = Array.Find(games, g => g.Name == Value(GameKey));
            if (game.Id == null) game = new StreamCategory("", NoGame);
            requests.Start(chosen, "Setting up your stream...", async token =>
            {
                StreamDestination destination = await chosen.Prepare(title, game, tags, token).ConfigureAwait(false);
                return () => Destination = destination;
            });
        }

        // True when something changed on screen.
        internal bool Poll()
        {
            if (!open) return false;
            bool changed = requests.Poll() | shown != StreamState;
            shown = StreamState;
            if (Live || requests.Working || !platform.SignedIn || asked) return changed;
            asked = true;
            LoadChannel();
            return true;
        }

        // The channel's own title, and the running game as the platform lists it.
        private void LoadChannel()
        {
            StreamPlatform chosen = platform;
            string game = playing;
            requests.Start(chosen, "Getting your channel...", async token =>
            {
                StreamChannel channel = await chosen.CurrentChannel(token).ConfigureAwait(false);
                StreamCategory[] found = await chosen.FindCategories(game, token).ConfigureAwait(false);
                return () =>
                {
                    listed = found.Length != 0 && StreamPlatform.MatchKey(found[0].Name) == StreamPlatform.MatchKey(game);
                    games = [.. found.DistinctBy(g => g.Name).Take(ListedGames)];
                    // A wrong game is never chosen silently.
                    Set(GameKey, listed ? found[0].Name : NoGame, false);
                    // After logging in again, what was typed stays.
                    if (Value(TitleKey).Length == 0)
                    {
                        Set(TitleKey, channel.Title, false);
                        Set(TagsKey, string.Join(' ', StreamPlatform.ExtraTags(console, channel.Tags)), false);
                    }
                    ready = true;
                    requests.Status = listed || game.Length == 0 ? "" : chosen.Name + " lists no game named \"" + game + "\"." +
                        (found.Length == 0 ? "" : " Pick it under Game.");
                };
            });
        }
    }
}
