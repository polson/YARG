using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Serialization;
using YARG.Core.Audio;
using YARG.Core.Game;
using YARG.Core.Song;

namespace YARG.Tests.EditMode
{
    /// <summary>
    /// Runs the real overshell band against the real player container without a scene. Saved data is
    /// redirected to a temporary folder and every shared list is put back afterwards. The game's
    /// scripts are in the predefined assembly, which a test assembly cannot reference, so they are
    /// reached through reflection.
    /// </summary>
    internal sealed class OvershellSandbox : IDisposable
    {
        private const BindingFlags ANY = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static;

        private static readonly Type Container = Production("YARG.Player.PlayerContainer");
        private static readonly Type Bindings = Production("YARG.Input.Bindings.BindingsContainer");
        private static readonly Type Watcher = Production("YARG.Input.MicrophoneWatcher");
        private static readonly Type Devices = Production("UnityEngine.InputSystem.InputSystem");
        private static readonly Type Paths = Production("YARG.Helpers.PathHelper");
        private static readonly Type Settings = Production("YARG.Settings.SettingsManager");
        private static readonly Type Memory = Production("YARG.Menu.Overshell.SeatMemory");
        private static readonly string[] SHARED_LISTS =
        {
            "_profiles", "_players", "_profilesById", "_playersByProfile", "_guestProfiles", "_unassignedProfiles",
        };

        private readonly List<Action> _undo = new();
        private readonly List<object> _devices = new();
        private readonly Dictionary<object, string> _drawn = new();
        private readonly object _rows;
        private readonly object _actions;

        public OvershellSandbox()
        {
            try
            {
                RedirectSavedData();
                EmptySharedLists();
                CallStatic(Memory, "ResetStatics");
                _undo.Add(() => CallStatic(Memory, "ResetStatics"));

                var game = Create("YARG.Menu.Overshell.Game");
                Band = Create("YARG.Menu.Overshell.Band", game);
                _rows = Create("YARG.Menu.Overshell.ScreenRows", game, Band);
                _actions = Create("YARG.Menu.Overshell.CardActions", Band);
                Listen(Container, "PlayerAdded", "AddExternalPlayer");
                Listen(Container, "PlayerRemoved", "RemoveExternalPlayer");
                Listen(Container, "PlayerOrderChanged", "SyncSeatsToPlayerOrder");
                ListenToBand("CardAdded", OnCardAdded);
                ListenToBand("CardsChanged", _ => OnCardsChanged());
            }
            catch
            {
                Undo();
                throw;
            }
        }

        public object Band { get; }
        public int SongStarts { get; private set; }
        public int CardsChangedCount { get; private set; }
        public List<string> Redraws { get; } = new();
        public IReadOnlyList<object> Cards => Items(Get(Get(Band, "Seating"), "CardsInSeatOrder"));
        public IReadOnlyList<object> Players => Items(Get(Container, "Players"));

        public static Type Production(string name) => AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType(name)).First(type => type != null);

        public static List<object> Items(object sequence) => ((IEnumerable) sequence).Cast<object>().ToList();

        public static object Get(object target, string name)
        {
            var type = target as Type ?? target.GetType();
            object instance = target is Type ? null : target;
            var property = type.GetProperty(name, ANY);
            return property != null ? property.GetValue(instance) : type.GetField(name, ANY).GetValue(instance);
        }

        public static object Call(object target, string method, params object[] args) =>
            Invoke(target.GetType(), target, method, args);

        public void Dispose()
        {
            Call(Band, "Close");
            foreach (var player in Players)
            {
                CallStatic(Container, "DisposePlayer", player);
            }

            foreach (var device in _devices)
            {
                CallStatic(Devices, "RemoveDevice", device);
            }

            Undo();
        }

        public void OpenMenu() => Call(Band, "Open", Get(Production("YARG.Menu.Overshell.SongChoice"), "NONE"), false);

        public void OpenSong(params SongEntry[] songs) => OpenSongs(isCareer: false, songs);

        public void OpenCareer(params SongEntry[] songs) => OpenSongs(isCareer: true, songs);

        public static SongEntry Song(bool guitar = true, bool solo = true, bool harmony = true)
        {
            var type = typeof(SongEntry).Assembly.GetType("YARG.Core.Song.UnpackedIniEntry");
            var song = (SongEntry) FormatterServices.GetUninitializedObject(type);
            var parts = AvailableParts.Default;
            parts.FiveFretGuitar = guitar ? new PartValues { SubTracks = 0xFF, Intensity = 3 } : PartValues.Default;
            parts.LeadVocals = solo ? new PartValues { SubTracks = 0xFF, Intensity = 3 } : PartValues.Default;
            parts.HarmonyVocals = harmony ? new PartValues { SubTracks = 0xFF, Intensity = 3 } : PartValues.Default;
            typeof(SongEntry).GetField("_parts", ANY).SetValue(song, parts);
            return song;
        }

        public YargProfile AddProfile(string name, YARG.Core.GameMode mode, bool isBot = false)
        {
            var profile = new YargProfile
            {
                Name = name,
                GameMode = mode,
                IsBot = isBot,
                CurrentInstrument = InstrumentFor(mode),
                PreferredInstrument = InstrumentFor(mode),
            };
            CallStatic(Container, "AddProfile", profile);
            return profile;
        }

        public object AddPlayer(YargProfile profile)
        {
            if (profile.GameMode != YARG.Core.GameMode.Vocals && !profile.IsBot)
            {
                var deviceInfo = CallStatic(Bindings, "GetDeviceInfoForProfile", profile);
                Call(deviceInfo, "AddSessionController", AddController());
            }

            return CallStatic(Container, "CreatePlayerFromProfile", profile, false, false);
        }

        public object AddController()
        {
            var add = Devices.GetMethods(ANY).Single(method => method.Name == "AddDevice" &&
                !method.IsGenericMethod && method.GetParameters().Length == 3 &&
                method.GetParameters()[0].ParameterType == typeof(string));
            var device = add.Invoke(null, new object[] { "Gamepad", null, null });
            _devices.Add(device);
            return device;
        }

        public void ConnectMicrophones(int count)
        {
            var connected = Enumerable.Range(0, count)
                .Select(number => new InputDeviceInfo(number, $"Mic {number}", 0, 1))
                .ToList();
            Replace(Watcher, "_connected", connected);
        }

        public MicDevice GiveMicrophone(object player, string name)
        {
            var mic = new FakeMicrophone(name);
            Call(Get(player, "DeviceInfo"), "AddMicrophone", mic, false);
            return mic;
        }

        public object CardOf(YargProfile profile) =>
            Cards.FirstOrDefault(card => Get(Get(card, "Player"), "Profile") == profile);

        public object CardNamed(string name) => Cards.Single(card => NameOf(card) == name);

        public static string NameOf(object card) => ((YargProfile) Get(Get(card, "Player"), "Profile")).Name;

        public static string ScreenOf(object card) => Get(card, "Screen").ToString();

        public IReadOnlyList<object> RowsOf(object card) => Items(Get(Call(_rows, "For", card), "Rows"));

        public void Pick(object card, string rowId, object item = null, int step = 0, bool on = false)
        {
            var row = RowsOf(card).Single(shown => Matches(shown, rowId, item));
            if (!(bool) Get(row, "IsEnabled"))
            {
                throw new InvalidOperationException($"{rowId} is disabled on {NameOf(card)}");
            }

            PickRow(card, row, step, on);
        }

        public void PickRow(object card, object row, int step = 0, bool on = false) =>
            Act(card, "Pick", Get(row, "Pick"), step, on);

        public bool HasRow(object card, string rowId, object item = null) =>
            RowsOf(card).Any(shown => Matches(shown, rowId, item));

        public void OpenScreen(object card, string screen) => Pick(card, "Link", ScreenNamed(screen));

        public static object ScreenNamed(string screen) =>
            Enum.Parse(Production("YARG.Menu.Overshell.ScreenId"), screen);

        public void Hover(object card, object row, bool fromMouse) =>
            Act(card, "HoverRow", row == null ? null : Get(row, "Key"), fromMouse);

        public void Act(object card, string action, params object[] args) =>
            Call(_actions, action, new[] { card }.Concat(args).ToArray());

        public bool IsStale(object card) => _drawn.TryGetValue(card, out string drawn) && drawn != Describe(card);

        public string Describe(object card)
        {
            var content = Call(_rows, "For", card);
            var header = Get(content, "Header");
            var lines = new List<string>
            {
                $"{Get(header, "Heading")}|{Get(header, "IsReady")}|{Get(header, "IsSatOut")}",
            };
            lines.AddRange(Items(Get(content, "Rows")).Select(DescribeRow));
            return string.Join("\n    ", lines);
        }

        public string DescribeAll()
        {
            var lines = new List<string>
            {
                $"start={Get(Band, "CanStart")} confirm={Get(Band, "ConfirmEnabled")} starts={SongStarts}",
                "players=" + string.Join(",", Players.Select(player => ((YargProfile) Get(player, "Profile")).Name)),
            };
            foreach (var seat in Items(Get(Get(Band, "Seating"), "Seats")))
            {
                var card = Get(seat, "Card");
                lines.Add(card == null
                    ? "  -"
                    : $"  {NameOf(card)} {Get(card, "Phase")} {Get(card, "Readiness")} {ScreenOf(card)} " +
                      $"focus={Get(Get(Band, "Seating"), "FocusedCard") == card}\n    {Describe(card)}");
            }

            return string.Join("\n", lines);
        }

        private void Undo()
        {
            for (int i = _undo.Count - 1; i >= 0; i--)
            {
                _undo[i]();
            }
        }

        private static bool Matches(object row, string rowId, object item)
        {
            var key = Get(row, "Key");
            return key != null && Get(key, "Id").ToString() == rowId && Equals(Get(key, "Item"), item);
        }

        private static string DescribeRow(object row)
        {
            var key = Get(row, "Key");
            string item = key == null ? "" : $"{Get(key, "Id")}:{NameOfItem(Get(key, "Item"))}";
            var tag = Get(row, "SeatTag");
            string seat = tag == null ? "" : $"seat{Get(tag, "SeatNumber")}";
            var fields = new[]
            {
                "Kind", "Header", "Body", "BodyColor", "IsEnabled", "IsDefault", "IsCurrent", "StepperText", "ToggleOn",
            };
            return $"{item}|{seat}|{string.Join("|", fields.Select(field => Get(row, field)))}";
        }

        private static string NameOfItem(object item) => item switch
        {
            YargProfile profile => profile.Name,
            MicDevice mic => mic.DisplayName,
            _ => item?.ToString(),
        };

        private static YARG.Core.Instrument InstrumentFor(YARG.Core.GameMode mode) => mode == YARG.Core.GameMode.Vocals
            ? YARG.Core.Instrument.PartyVocals
            : YARG.Core.Instrument.FiveFretGuitar;

        private void OpenSongs(bool isCareer, SongEntry[] songs)
        {
            var choice = Create("YARG.Menu.Overshell.SongChoice", songs, songs[0], isCareer);
            Call(Band, "Open", choice, false);
        }

        private void OnCardAdded(object[] args)
        {
            var card = args[0];
            _drawn[card] = Describe(card);
            AddHandler(card, "Changed", OnCardChanged);
        }

        private void OnCardChanged(object[] args)
        {
            var card = args[0];
            var update = args[1];
            _drawn[card] = Describe(card);
            bool isPlain = !(bool) Get(update, "NewScreen") && Get(update, "Motion").ToString() == "None" &&
                Get(update, "SelectRow") == null;
            if (!isPlain)
            {
                var selected = Get(update, "SelectRow");
                string row = selected == null ? "" : $"{Get(selected, "Id")}:{NameOfItem(Get(selected, "Item"))}";
                Redraws.Add($"{NameOf(card)} new={Get(update, "NewScreen")} {Get(update, "Motion")} {row}");
            }
        }

        private void OnCardsChanged()
        {
            CardsChangedCount++;
            if (!(bool) Get(Band, "IsEverywhere") && (bool) Get(Band, "CanStart"))
            {
                SongStarts++;
            }
        }

        private void RedirectSavedData()
        {
            string folder = Path.Combine(Path.GetTempPath(), $"yarg-overshell-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(folder);
            _undo.Add(() => Directory.Delete(folder, recursive: true));
            CallStatic(Paths, "Init");
            var path = Paths.GetProperty("PersistentDataPath", ANY);
            var realPath = path.GetValue(null);
            path.SetValue(null, folder);
            _undo.Add(() => path.SetValue(null, realPath));

            var settings = Settings.GetProperty("Settings", ANY);
            var realSettings = settings.GetValue(null);
            if (realSettings == null)
            {
                settings.SetValue(null, BareSettings(settings.PropertyType));
                _undo.Add(() => settings.SetValue(null, null));
            }

            Replace(Container, "_isInitialized", false);
            Replace(Production("YARG.Input.IgnoredDevices"), "_devices", null);
            Directory.CreateDirectory(Path.Combine(folder, "profiles"));
        }

        private static object BareSettings(Type type)
        {
            var bare = FormatterServices.GetUninitializedObject(type);
            foreach (string name in new[] { "OnlyShowPlayableSongs", "ShowRecommendedSongs" })
            {
                var property = type.GetProperty(name, ANY);
                var off = Activator.CreateInstance(property.PropertyType, false, null);
                type.GetField($"<{name}>k__BackingField", ANY).SetValue(bare, off);
            }

            return bare;
        }

        private void EmptySharedLists()
        {
            foreach (string name in SHARED_LISTS)
            {
                var list = Get(Container, name);
                var before = Items(list);
                Call(list, "Clear");
                _undo.Add(() =>
                {
                    Call(list, "Clear");
                    before.ForEach(item => AddTo(list, item));
                });
            }
        }

        private static void AddTo(object list, object item)
        {
            if (list is IDictionary dictionary)
            {
                dictionary.Add(Get(item, "Key"), Get(item, "Value"));
                return;
            }

            Call(list, "Add", item);
        }

        private void Replace(Type type, string field, object value)
        {
            var info = type.GetField(field, ANY);
            var before = info.GetValue(null);
            info.SetValue(null, value);
            _undo.Add(() => info.SetValue(null, before));
        }

        private void Listen(Type type, string eventName, string bandMethod)
        {
            var info = type.GetEvent(eventName, ANY);
            var handler = Delegate.CreateDelegate(info.EventHandlerType, Band, Band.GetType().GetMethod(bandMethod, ANY));
            info.AddEventHandler(null, handler);
            _undo.Add(() => info.RemoveEventHandler(null, handler));
        }

        private void ListenToBand(string eventName, Action<object[]> onRaised) => AddHandler(Band, eventName, onRaised);

        private static void AddHandler(object target, string eventName, Action<object[]> onRaised)
        {
            var info = target.GetType().GetEvent(eventName, ANY);
            var parameters = info.EventHandlerType.GetMethod("Invoke").GetParameters()
                .Select(parameter => Expression.Parameter(parameter.ParameterType))
                .ToArray();
            var boxed = Expression.NewArrayInit(
                typeof(object),
                parameters.Select(parameter => Expression.Convert(parameter, typeof(object))));
            var body = Expression.Invoke(Expression.Constant(onRaised), boxed);
            info.AddEventHandler(target, Expression.Lambda(info.EventHandlerType, body, parameters).Compile());
        }

        private static object Create(string type, params object[] args) =>
            Activator.CreateInstance(Production(type), ANY, binder: null, args, culture: null);

        private static object CallStatic(Type type, string method, params object[] args) =>
            Invoke(type, target: null, method, args);

        private static object Invoke(Type type, object target, string method, object[] args)
        {
            var match = type.GetMethods(ANY).Single(candidate => candidate.Name == method &&
                !candidate.IsGenericMethod && Accepts(candidate.GetParameters(), args));
            try
            {
                return match.Invoke(target, args);
            }
            catch (TargetInvocationException exception)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }

        private static bool Accepts(ParameterInfo[] parameters, object[] args) =>
            parameters.Length == args.Length &&
            parameters.Zip(args, (parameter, arg) => arg == null || parameter.ParameterType.IsInstanceOfType(arg) ||
                Nullable.GetUnderlyingType(parameter.ParameterType)?.IsInstanceOfType(arg) == true).All(fits => fits);

        private sealed class FakeMicrophone : MicDevice
        {
            public FakeMicrophone(string name) : base(name)
            {
                Id = new MicId(name, channel: 0);
            }

            public override MicId Id { get; }

            public override int Reset() => 0;

            public override bool DequeueOutputFrame(out MicOutputFrame frame)
            {
                frame = default;
                return false;
            }

            public override void ClearOutputQueue()
            {
            }

            public override void SetMonitoringLevel(float volume)
            {
            }

            public override void SetReverbLevel(float wet)
            {
            }

            public override MicBufferInfo? GetBufferInfo() => null;

            public override SerializedMic Serialize() => new(Id);
        }
    }
}
