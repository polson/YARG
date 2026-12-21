using System;
using System.Linq;
using NUnit.Framework;
using UnityEngine.TestTools;
using YARG.Core;
using YARG.Core.Game;
using static YARG.Tests.EditMode.OvershellSandbox;

namespace YARG.Tests.EditMode
{
    /// <summary>
    /// What players see the overshell do: joining, swapping profiles, readying, moving seats and
    /// losing microphones, plus random sessions that must never leave a card out of date.
    /// </summary>
    public class OvershellBehaviourTests
    {
        private const int STEPS_PER_SESSION = 45;

        private OvershellSandbox _sandbox;

        [SetUp]
        public void SetUp()
        {
            _sandbox = new OvershellSandbox();
        }

        [TearDown]
        public void TearDown() => _sandbox?.Dispose();

        [Test]
        public void JoiningPlayerPicksFreeProfile()
        {
            var gina = _sandbox.AddProfile("Gina", GameMode.FiveFretGuitar);
            _sandbox.OpenMenu();
            Call(_sandbox.Band, "ClickJoinSeat", 0);

            var card = _sandbox.Cards.Single();
            Assert.That(ScreenOf(card), Is.EqualTo("ProfilePicker"));
            _sandbox.Pick(card, "Profile", gina);

            Assert.That(NameOf(card), Is.EqualTo("Gina"));
            Assert.That(Get(card, "IsJoining"), Is.False);
            Assert.That(_sandbox.Players.Count, Is.EqualTo(1));
        }

        [Test]
        public void TakingSeatedProfileAsksFirstThenSwaps()
        {
            var vic = _sandbox.AddProfile("Vic", GameMode.Vocals);
            _sandbox.AddPlayer(vic);
            _sandbox.OpenMenu();
            var holder = _sandbox.CardOf(vic);
            Call(_sandbox.Band, "ClickJoinSeat", 1);
            var picker = _sandbox.Cards.Single(card => card != holder);

            _sandbox.Pick(picker, "Profile", vic);
            Assert.That(_sandbox.CardOf(vic), Is.SameAs(holder));
            Assert.That(Get(picker, "PendingProfileTake"), Is.SameAs(vic));

            _sandbox.Pick(picker, "Profile", vic);
            Assert.That(_sandbox.CardOf(vic), Is.SameAs(picker));
            Assert.That(Get(holder, "IsJoining"), Is.True);
            Assert.That(_sandbox.Cards.Count, Is.EqualTo(2));
        }

        [Test]
        public void HoveringAnotherRowCancelsTakingProfile()
        {
            var vic = _sandbox.AddProfile("Vic", GameMode.Vocals);
            _sandbox.AddPlayer(vic);
            _sandbox.OpenMenu();
            Call(_sandbox.Band, "ClickJoinSeat", 1);
            var picker = _sandbox.Cards.Single(card => (bool) Get(card, "IsJoining"));
            _sandbox.Pick(picker, "Profile", vic);

            _sandbox.Hover(picker, row: null, fromMouse: false);

            Assert.That(Get(picker, "PendingProfileTake"), Is.Null);
            Assert.That(_sandbox.IsStale(picker), Is.False);
        }

        [Test]
        public void LosingMicrophoneUnreadiesSinger()
        {
            var (vera, _) = OpenSongWithTwoSingers();
            Ready(vera);
            Call(Get(Get(vera, "Player"), "DeviceInfo"), "RemoveMicrophone", MicrophoneOf(vera));
            Call(_sandbox.Band, "RefreshMicrophones");

            Assert.That(Get(vera, "IsReady"), Is.False);
            Assert.That(_sandbox.Cards.Any(_sandbox.IsStale), Is.False);
            Assert.That(_sandbox.SongStarts, Is.Zero);
        }

        [Test]
        public void SongStartsOnceWhenEveryoneIsReady()
        {
            var (vera, vic) = OpenSongWithTwoSingers();
            Ready(vera);
            Assert.That(_sandbox.SongStarts, Is.Zero);

            Ready(vic);
            Assert.That(_sandbox.SongStarts, Is.EqualTo(1));
        }

        [Test]
        public void MovingSeatsReordersPlayersAndKeepsMoveRowSelected()
        {
            var singers = AddSingers("Vera", "Vic", "Val");
            _sandbox.OpenMenu();
            var card = _sandbox.CardOf(singers[0]);
            _sandbox.Act(card, "Expand");
            _sandbox.OpenScreen(card, "Settings");
            _sandbox.OpenScreen(card, "Position");
            _sandbox.Redraws.Clear();

            _sandbox.Pick(card, "MoveRight");
            Assert.That(PlayerNames(), Is.EqualTo(new[] { "Vic", "Vera", "Val" }));
            Assert.That(_sandbox.Redraws.Single(), Does.Contain("MoveRight"));

            _sandbox.Pick(card, "MoveRight");
            _sandbox.Redraws.Clear();
            _sandbox.Pick(card, "MoveRight");
            Assert.That(PlayerNames(), Is.EqualTo(new[] { "Vic", "Val", "Vera" }));
            Assert.That(_sandbox.Redraws.Single(), Does.Contain("MoveLeft"));
        }

        [Test]
        public void PlayersAddedAndRemovedElsewhereGetAndLoseCards()
        {
            var singers = AddSingers("Vera");
            var vic = _sandbox.AddProfile("Vic", GameMode.Vocals);
            _sandbox.OpenMenu();

            var added = _sandbox.AddPlayer(vic);
            Assert.That(_sandbox.CardOf(vic), Is.Not.Null);

            Production("YARG.Player.PlayerContainer").GetMethod("DisposePlayer").Invoke(null, new[] { added });
            Assert.That(_sandbox.CardOf(vic), Is.Null);
            Assert.That(_sandbox.CardOf(singers[0]), Is.Not.Null);
        }

        [Test]
        public void HidingPutsAwayJoiningAndExpandedCards()
        {
            var singers = AddSingers("Vera");
            _sandbox.OpenMenu();
            var card = _sandbox.CardOf(singers[0]);
            _sandbox.Act(card, "Expand");
            Call(_sandbox.Band, "ClickJoinSeat", 1);

            Call(_sandbox.Band, "Hide");

            Assert.That(_sandbox.Cards, Is.EqualTo(new[] { card }));
            Assert.That(Get(card, "IsCollapsed"), Is.True);
        }

        [Test]
        public void ChangeMadeDuringAnotherRunsAfterIt()
        {
            _sandbox.OpenMenu();
            string order = "";
            Change(() =>
            {
                Change(() => order += "inner");
                order += "outer ";
            });

            Assert.That(order, Is.EqualTo("outer inner"));
        }

        [Test]
        public void FailedChangeDoesNotBlockLaterOnes()
        {
            _sandbox.OpenMenu();
            Assert.Throws<InvalidOperationException>(() => Change(() => throw new InvalidOperationException()));

            bool ran = false;
            Change(() => ran = true);

            Assert.That(ran, Is.True);
        }

        [Test]
        public void RandomSessionKeepsEveryCardCorrect([Range(0, 15)] int seed)
        {
            LogAssert.ignoreFailingMessages = true;
            var random = new Random(seed);
            var sandbox = _sandbox;
            sandbox.ConnectMicrophones(seed % 3);
            var profiles = new[]
            {
                sandbox.AddProfile("Gina", GameMode.FiveFretGuitar),
                sandbox.AddProfile("Gus", GameMode.FiveFretGuitar),
                sandbox.AddProfile("Vera", GameMode.Vocals),
                sandbox.AddProfile("Vic", GameMode.Vocals),
                sandbox.AddProfile("Val", GameMode.Vocals),
                sandbox.AddProfile("Bot", GameMode.FiveFretGuitar, isBot: true),
                sandbox.AddProfile("VoxBot", GameMode.Vocals, isBot: true),
            };
            foreach (var profile in profiles.Where(_ => random.Next(2) == 0))
            {
                var player = sandbox.AddPlayer(profile);
                if (profile.GameMode == GameMode.Vocals && random.Next(3) > 0)
                {
                    sandbox.GiveMicrophone(player, $"{profile.Name}Mic");
                }
            }

            bool isMenu = seed % 4 == 0;
            if (isMenu)
            {
                sandbox.OpenMenu();
            }
            else
            {
                var first = Song(guitar: seed % 5 != 1, solo: true, harmony: seed % 3 != 0);
                var second = Song(guitar: true, solo: seed % 7 != 0, harmony: seed % 2 == 0);
                if (seed % 8 == 3)
                {
                    sandbox.OpenCareer(first, second);
                }
                else
                {
                    sandbox.OpenSong(first, second);
                }
            }

            for (int step = 0; step < STEPS_PER_SESSION; step++)
            {
                string label = Step(sandbox, random, profiles, isMenu);
                AssertCorrect($"step {step}: {label}");
            }
        }

        private void AssertCorrect(string step)
        {
            var stale = _sandbox.Cards.Where(_sandbox.IsStale).Select(NameOf);
            Assert.That(stale, Is.Empty, $"Cards showing old content after {step}");

            var seatedPlayers = _sandbox.Cards.Select(card => Get(card, "Player")).Where(_sandbox.Players.Contains);
            Assert.That(seatedPlayers, Is.EqualTo(_sandbox.Players), $"Seats and players differ after {step}");

            var blockedReadySingers = _sandbox.Cards.Where(card => (bool) Get(card, "IsReady") &&
                ((YargProfile) Get(Get(card, "Player"), "Profile")).GameMode == GameMode.Vocals &&
                Call(_sandbox.Band, "BlockerFor", card) != null);
            Assert.That(blockedReadySingers.Select(NameOf), Is.Empty, $"Blocked singers still ready after {step}");
        }

        private YargProfile[] AddSingers(params string[] names) => names.Select(name =>
        {
            var profile = _sandbox.AddProfile(name, GameMode.Vocals);
            _sandbox.GiveMicrophone(_sandbox.AddPlayer(profile), $"{name}Mic");
            return profile;
        }).ToArray();

        private (object Vera, object Vic) OpenSongWithTwoSingers()
        {
            var singers = AddSingers("Vera", "Vic");
            _sandbox.OpenSong(Song());
            return (_sandbox.CardOf(singers[0]), _sandbox.CardOf(singers[1]));
        }

        private void Ready(object card)
        {
            if (ScreenOf(card) == "Instrument")
            {
                var row = _sandbox.RowsOf(card).First(shown => (bool) Get(shown, "IsEnabled") &&
                    Get(Get(shown, "Pick"), "Kind").ToString() == "VocalChart");
                _sandbox.PickRow(card, row);
            }

            _sandbox.Pick(card, "Ready");
            Assert.That(Get(card, "IsReady"), Is.True);
        }

        private static object MicrophoneOf(object card) =>
            Items(Get(Get(Get(card, "Player"), "DeviceInfo"), "Microphones")).Single();

        private string[] PlayerNames() => _sandbox.Players
            .Select(player => ((YargProfile) Get(player, "Profile")).Name)
            .ToArray();

        private void Change(Action action) => Call(_sandbox.Band, "Change", new Func<bool>(() =>
        {
            action();
            return true;
        }));

        private static string Step(OvershellSandbox sandbox, Random random, YargProfile[] profiles,
            bool isMenu)
        {
            int roll = random.Next(100);
            var cards = sandbox.Cards;
            if (cards.Count == 0 || roll < 6)
            {
                Call(sandbox.Band, "JoinDevice", sandbox.AddController());
                return "join controller";
            }

            if (roll < 10)
            {
                Call(sandbox.Band, "ClickJoinSeat", random.Next(5));
                return "click seat";
            }

            if (roll < 14)
            {
                var profile = profiles[random.Next(profiles.Length)];
                if (!sandbox.Players.Any(player => Get(player, "Profile") == profile))
                {
                    sandbox.AddPlayer(profile);
                    return $"add {profile.Name} elsewhere";
                }
            }

            if (roll < 17 && sandbox.Players.Count > 0)
            {
                var player = sandbox.Players[random.Next(sandbox.Players.Count)];
                Call(Get(sandbox.Band, "Game"), "ReturnTappedMics", player);
                Production("YARG.Player.PlayerContainer").GetMethod("DisposePlayer").Invoke(null, new[] { player });
                return "remove player elsewhere";
            }

            var card = cards[random.Next(cards.Count)];
            string name = NameOf(card);
            if (roll < 21)
            {
                var player = Get(card, "Player");
                var info = Get(player, "DeviceInfo");
                var mics = Items(Get(info, "Microphones"));
                if (mics.Count > 0)
                {
                    Call(info, "RemoveMicrophone", mics[0]);
                }
                else
                {
                    sandbox.GiveMicrophone(player, $"{name}Mic{random.Next(1000)}");
                }

                Call(sandbox.Band, "RefreshMicrophones");
                return $"toggle mic {name}";
            }

            if (roll < 23 && isMenu)
            {
                Call(sandbox.Band, "Hide");
                Call(sandbox.Band, "Unhide");
                return "hide and unhide";
            }

            if (roll < 31)
            {
                sandbox.Act(card, "Back");
                return $"back {name}";
            }

            if (roll < 35)
            {
                sandbox.Act(card, "ClickCard", random.Next(2) == 0);
                return $"click {name}";
            }

            if (roll < 38 && isMenu)
            {
                sandbox.Act(card, "ToggleExpanded");
                return $"start {name}";
            }

            var rows = sandbox.RowsOf(card).Where(row => (bool) Get(row, "IsEnabled") && Get(row, "Key") != null).ToList();
            if (rows.Count == 0)
            {
                sandbox.Act(card, isMenu ? "ToggleExpanded" : "Back");
                return $"reopen {name}";
            }

            var chosen = rows[random.Next(rows.Count)];
            string row = $"{Get(Get(chosen, "Key"), "Id")} {Get(chosen, "Body")}";
            if (roll < 44)
            {
                sandbox.Hover(card, chosen, fromMouse: random.Next(2) == 0);
                return $"hover {name} {row}";
            }

            int direction = random.Next(2) == 0 ? 1 : -1;
            string kind = Get(chosen, "Kind").ToString();
            sandbox.PickRow(card, chosen, kind == "Stepper" ? direction : 0, on: !(bool) Get(chosen, "ToggleOn"));
            if (sandbox.Cards.Contains(card) && random.Next(3) == 0)
            {
                sandbox.PickRow(card, chosen, kind == "Stepper" ? direction : 0, on: (bool) Get(chosen, "ToggleOn"));
                return $"pick twice {name} {row}";
            }

            return $"pick {name} {row}";
        }
    }
}
