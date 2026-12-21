using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;
using DiscordRPC;

namespace PX86
{
    public class DiscordRichPresence
    {
        private DiscordRpcClient client;
        private DateTime startTime;

        // Tracks the actively running client ID to avoid redundant re-initializations
        private string currentClientId = "";

        // Application IDs are owned by the PX86 Discord module, not the console backends.
        private const string BASE_APP_ID = "1553142585051320481";
        private const string N64_APP_ID = "1565950510064865320";
        private const string SNES_APP_ID = "1565950781528604672";
        private const string NES_APP_ID = "1565951046960947312";
        private const string NDS_APP_ID = "1565952249346134016";
        private const string GB_APP_ID = "1565951172458713219";
        private const string GBC_APP_ID = "1565951324267225158";
        private const string GBA_APP_ID = "1565951631240200232";
        private const string PS1_APP_ID = "1565951889252556860";
        private const string PS2_APP_ID = "1562246818618937465";
        private const string GC_APP_ID = "1571275086604795964";
        private const string XBOX_APP_ID = "1581833868443656224";
        private const string GENESIS_APP_ID = "1581835714474152020";
        private const string SATURN_APP_ID = "1581838825812918435";
        private const string DREAMCAST_APP_ID = "1581839073377784052";

        /// <summary>
        /// Initializes immediately on construction to layout your basic main menu state.
        /// </summary>
        public DiscordRichPresence()
        {
            InitializeClient(BASE_APP_ID);

            startTime = DateTime.UtcNow;

            client.SetPresence(new RichPresence()
            {
                Details = "Main Menu",
                State = "Selecting Game",
                Timestamps = new Timestamps() { Start = startTime },
                Assets = new Assets() { LargeImageKey = "px86", LargeImageText = "PX86" }
            });
        }

        /// <summary>
        /// Explicit update routine called by the emulator loop when a game module finishes booting up.
        /// </summary>
        /// <param name="console">The target system string layout flag (e.g., "PS2", "XBox").</param>
        /// <param name="gameSerial">Exact GameDB ID or legacy title lookup key for artwork.</param>
        /// <param name="gameTitle">The clean human-readable name of the targeted video game title.</param>
        /// <param name="gameState">The active game or match state.</param>
        /// <param name="artworkUrl">An HTTPS image URL supplied by PX86 after GameDB resolution, not fetched by this class.</param>
        public void UpdateGamePresence(string console, string gameSerial, string gameTitle, string gameState, string artworkUrl = "", bool hasArtwork = true)
        {
            // The UI supplies the console identifier. Only this module selects Discord application IDs.
            string targetClientId = console switch
            {
                "N64" => N64_APP_ID,
                "SNES" => SNES_APP_ID,
                "NES" => NES_APP_ID,
                "NDS" => NDS_APP_ID,
                "GB" => GB_APP_ID,
                "GBC" => GBC_APP_ID,
                "GBA" => GBA_APP_ID,
                "PS1" => PS1_APP_ID,
                "PS2" or "Playstation 2" or "PlayStation 2" => PS2_APP_ID,
                "GC" or "GameCube" => GC_APP_ID,
                "XBOX" => XBOX_APP_ID,
                "GENESIS" => GENESIS_APP_ID,
                "SATURN" => SATURN_APP_ID,
                "DREAMCAST" => DREAMCAST_APP_ID,
                _ => BASE_APP_ID
            };

            // Swap out the underlying client network connection if moving to a new platform profile
            if (client == null || currentClientId != targetClientId || !client.IsInitialized)
            {
                InitializeClient(targetClientId);
            }

            startTime = DateTime.UtcNow;

            var presence = new RichPresence()
            {
                Details = gameTitle, // Line 2: Game Title right below the bold header
                State = gameState,   // Line 3: Detailed live match/menu state
                Timestamps = new Timestamps() { Start = startTime },
                Assets = new Assets() { LargeImageKey = "px86", LargeImageText = "PX86" }
            };

            // Public Discord image URL. The server validates console and resolves
            // the numeric GameDB ID exactly; older entries use a normalized title key.
            if (hasArtwork && string.IsNullOrEmpty(artworkUrl) && !string.IsNullOrWhiteSpace(gameSerial))
            {
                string key = console == "PS1" ? gameSerial : ArtworkLookupKey(gameSerial);
                if (key.Length > 0)
                    artworkUrl = "https://boxart.gamedb.fatalitygaming.net/?console=" +
                        Uri.EscapeDataString(console) + "&game=" + Uri.EscapeDataString(key);
            }

            if (hasArtwork && !string.IsNullOrWhiteSpace(artworkUrl) && Uri.TryCreate(artworkUrl, UriKind.Absolute, out Uri imageUri) && imageUri.Scheme == Uri.UriSchemeHttps)
            {
                presence.Assets = new Assets()
                {
                    LargeImageKey = artworkUrl,
                    LargeImageText = $"Playing {gameTitle}"
                };
            }

            client.SetPresence(presence);
        }

        // The public box-art endpoint expects GameDB lookup keys, not escaped
        // display titles or ROM filenames. Exact database IDs remain unchanged.
        private static string ArtworkLookupKey(string value)
        {
            if (value.StartsWith("id:", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("art:", StringComparison.OrdinalIgnoreCase)) return value;

            // Legacy Games.gdb entries may contain No-Intro region suffixes or
            // the local modified-title marker. Those are not part of the title.
            string title = Regex.Replace(value,
                @"[\(\[]\s*(?:USA|Europe|World|Japan|Australia|Korea|Asia|Canada|Brazil|France|Germany|Spain|Italy|UK|EU|NTSC|PAL|U|E|J|W)(?:\s*[,/+\-]\s*(?:USA|Europe|World|Japan|Australia|Korea|Asia|Canada|Brazil|France|Germany|Spain|Italy|UK|EU|NTSC|PAL|U|E|J|W))*\s*[\)\]]",
                " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            title = Regex.Replace(title, @"\s*\(M\)\s*$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            string decomposed = title.Normalize(NormalizationForm.FormKD);
            var key = new StringBuilder(decomposed.Length);
            foreach (char character in decomposed)
            {
                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(character);
                if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark) continue;
                if (char.IsLetterOrDigit(character)) key.Append(char.ToLowerInvariant(character));
            }
            return key.ToString();
        }

        /// <summary>
        /// Clears the active game state and returns the presence layout back to the main menu structure.
        /// </summary>
        public void StopGamePresence()
        {
            if (client == null || currentClientId != BASE_APP_ID || !client.IsInitialized)
            {
                InitializeClient(BASE_APP_ID);
            }

            startTime = DateTime.UtcNow;

            client.SetPresence(new RichPresence()
            {
                Details = "Main Menu",
                State = "Selecting Game",
                Timestamps = new Timestamps() { Start = startTime },
                Assets = new Assets() { LargeImageKey = "px86", LargeImageText = "PX86" }
            });
        }

        /// <summary>
        /// Instantly disconnects the active RPC pipeline and cleanly clears your status from the profile block completely.
        /// </summary>
        public void StopDiscordPresence()
        {
            if (client == null) return;

            if (client.IsInitialized) client.ClearPresence();
            client.Dispose();
            client = null;
            currentClientId = "";
        }

        /// <summary>
        /// Helper to cleanly tear down old socket hooks and switch pipeline attachments safely.
        /// </summary>
        private void InitializeClient(string clientId)
        {
            if (client != null)
            {
                if (client.IsInitialized) client.ClearPresence();
                client.Dispose();
            }

            currentClientId = clientId;
            client = new DiscordRpcClient(currentClientId);
            client.Initialize();
        }
    }
}
