using System.Collections.Generic;
using System.Linq;
using YARG.Core;
using YARG.Core.Extensions;
using YARG.Core.Game;

namespace YARG.Menu.Overshell
{
    /// <summary>
    /// The per-card and per-song option rules: which instruments a card may pick, which options it
    /// collects for its instrument, and which vocal charts every song can play. "Pickable"
    /// instruments may count on a microphone the player could still get; "playable" ones must work
    /// without one. Fixed to the songs one opening of the strip sets up.
    /// </summary>
    internal sealed class OptionRules
    {
        private readonly Game _game;

        public OptionRules(Game game, SongChoice songs)
        {
            _game = game;
            Songs = songs;
            var instruments = new List<Instrument>();
            if (songs.CurrentSong != null)
            {
                _game.CollectSongInstruments(songs.CurrentSong, songs.Songs, destination: instruments);
            }

            SongInstruments = instruments;
        }

        public SongChoice Songs { get; }
        public IReadOnlyList<Instrument> SongInstruments { get; }

        public CardOptions Collect(Card card)
        {
            var profile = card.Player.Profile;
            var modifiers = new List<Modifier>();
            var excusable = _game.CollectPossibleModifiers(profile, possible: modifiers);
            var difficulties = new List<Difficulty>();
            _game.CollectPossibleDifficulties(profile, Songs.Songs, possible: difficulties);
            return new CardOptions(difficulties, modifiers, excusable);
        }

        public bool IsPickable(Card card, Instrument instrument, bool playableOnly) =>
            _game.CanPickInstrument(
                song: Songs.CurrentSong,
                player: card.Player,
                instrument: instrument,
                canGetMicrophone: !playableOnly && CanGetMicrophone(card));

        public bool CanPlayChartEverySong(PartyVocalsChartPreference preference) =>
            _game.CanPlayVocalChart(Songs.Songs, _game.VocalChartForPreference(preference));

        public bool CanGetMicrophone(Card card) =>
            !card.Player.Profile.IsBot &&
            !card.Player.IsReplay &&
            _game.ConnectedMicrophones.Count > 0;

        public IReadOnlyList<Instrument> PickerOptions(Card card)
        {
            var mode = card.Player.Profile.GameMode;
            return SongInstruments
                .Where(instrument => IsPickable(card, instrument, playableOnly: false))
                .OrderBy(instrument => instrument.ToNativeGameMode() == mode ? 0 : 1)
                .ToList();
        }

        public bool HasPickableInstrument(Card card) => SongInstruments.Any(instrument => IsPickable(
            card: card,
            instrument: instrument,
            playableOnly: false));

        public bool HasPlayableInstrument(Card card) => SongInstruments.Any(instrument => IsPickable(
            card: card,
            instrument: instrument,
            playableOnly: true));

        public Instrument? AutoSelectedInstrument(Card card)
        {
            var profile = card.Player.Profile;
            var candidates = new[] { profile.PreferredInstrument, profile.CurrentInstrument };
            foreach (var candidate in candidates)
            {
                bool offered = SongInstruments.Contains(candidate);
                if (offered && IsPickable(card, instrument: candidate, playableOnly: false))
                {
                    profile.CurrentInstrument = candidate;
                    return candidate;
                }
            }

            return null;
        }
    }
}
