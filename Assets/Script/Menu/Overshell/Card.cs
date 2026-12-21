using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine.InputSystem;
using YARG.Core;
using YARG.Core.Audio;
using YARG.Core.Game;
using YARG.Player;

namespace YARG.Menu.Overshell
{
    internal enum CardPhase
    {
        Joining,
        PickingInstrument,
        SittingOut,
        Playing,
    }

    internal enum CardReadiness
    {
        Open,
        Collapsed,
        Ready,
        SatOut,
    }

    internal enum CardMotion
    {
        None,
        FromTopEdge,
        SlideDownThenShow,
    }

    /// <summary>
    /// How a card's view should redraw after a change: whether only when it would look different,
    /// whether it now shows a different screen (which resets selection, stepper editing and scroll),
    /// which row to select if any, and which motion plays.
    /// </summary>
    internal readonly struct CardUpdate
    {
        public readonly bool OnlyIfDifferent;
        public readonly bool NewScreen;
        public readonly RowKey? SelectRow;
        public readonly CardMotion Motion;

        private CardUpdate(bool newScreen, RowKey? selectRow, CardMotion motion, bool onlyIfDifferent = false)
        {
            OnlyIfDifferent = onlyIfDifferent;
            NewScreen = newScreen;
            SelectRow = selectRow;
            Motion = motion;
        }

        public static CardUpdate RefreshIfDifferent() => new(
            newScreen: false,
            selectRow: null,
            motion: CardMotion.None,
            onlyIfDifferent: true);

        public static CardUpdate Refresh(RowKey? selectRow = null) => new(
            newScreen: false,
            selectRow: selectRow,
            motion: CardMotion.None);

        public static CardUpdate RefreshFromTop() => new(
            newScreen: false,
            selectRow: null,
            motion: CardMotion.FromTopEdge);

        public static CardUpdate NewScreenFromTop(RowKey? selectRow) => new(
            newScreen: true,
            selectRow: selectRow,
            motion: CardMotion.FromTopEdge);

        public static CardUpdate SlideDownThenRefresh() => new(
            newScreen: false,
            selectRow: null,
            motion: CardMotion.SlideDownThenShow);

        public static CardUpdate SlideDownThenNewScreen() => new(
            newScreen: true,
            selectRow: null,
            motion: CardMotion.SlideDownThenShow);
    }

    /// <summary>
    /// How a card starts or restarts: its phase and readiness, the options it collected (null keeps
    /// the ones it has).
    /// </summary>
    internal readonly struct CardStart
    {
        public readonly CardPhase Phase;
        public readonly CardReadiness Readiness;
        public readonly CardOptions Options;

        private CardStart(CardPhase phase, CardReadiness readiness, CardOptions options)
        {
            Phase = phase;
            Readiness = readiness;
            Options = options;
        }

        public static CardStart Collapsed() => new(
            phase: CardPhase.Playing,
            readiness: CardReadiness.Collapsed,
            options: null);

        public static CardStart Locked() => new(
            phase: CardPhase.SittingOut,
            readiness: CardReadiness.Open,
            options: null);

        public static CardStart Playing(CardOptions options) => new(
            phase: CardPhase.Playing,
            readiness: CardReadiness.Open,
            options: options);

        public static CardStart PickingInstrument() => new(
            phase: CardPhase.PickingInstrument,
            readiness: CardReadiness.Open,
            options: null);
    }

    /// <summary>
    /// One seated player's card: its phase and readiness (only a playing card can be collapsed or
    /// ready), the screens opened on top of its phase's home screen, the pending questions, and its
    /// collected options. It notes how its view should redraw as it changes, and the band publishes
    /// that once the whole change is done; selection and stepper editing belong to the view.
    /// </summary>
    internal sealed class Card
    {
        internal static readonly UnityEngine.Color WARNING_COLOR = new UnityEngine.Color32(0xFB, 0x44, 0x3F, 0xFF);
        internal static readonly UnityEngine.Color SITTING_OUT_COLOR = new UnityEngine.Color32(0xFF, 0x9F, 0x1A, 0xFF);

        private enum Stage
        {
            Joining,
            PickingInstrument,
            SittingOut,
            PlayingOpen,
            PlayingCollapsed,
            PlayingReady,
            PlayingSatOut,
        }

        private readonly struct ScreenEntry
        {
            public readonly ScreenId Screen;
            public readonly RowKey? OpenedFrom;

            public ScreenEntry(ScreenId screen, RowKey? openedFrom)
            {
                Screen = screen;
                OpenedFrom = openedFrom;
            }
        }

        private readonly List<ScreenEntry> _opened = new();
        private Stage _stage;
        private InputDevice _joinDevice;
        private MicDevice _pendingMicRemoval;
        private CardUpdate? _redraw;

        public Card(YargPlayer player, InputDevice joinDevice)
        {
            Player = player;
            _joinDevice = joinDevice;
            _stage = joinDevice != null ? Stage.Joining : Stage.PlayingOpen;
        }

        public event Action<Card, CardUpdate> Changed;

        public YargPlayer Player { get; private set; }
        public InputDevice JoinDevice => _joinDevice;
        public CardOptions Options { get; private set; } = new();
        public RowKey? OpenerRow => IsAtHome ? null : _opened[^1].OpenedFrom;

        public MicDevice PendingMicRemoval =>
            Player.DeviceInfo.Microphones.Contains(_pendingMicRemoval) ? _pendingMicRemoval : null;

        public YargProfile PendingProfileTake { get; private set; }

        public CardPhase Phase => _stage switch
        {
            Stage.Joining => CardPhase.Joining,
            Stage.PickingInstrument => CardPhase.PickingInstrument,
            Stage.SittingOut => CardPhase.SittingOut,
            _ => CardPhase.Playing,
        };

        public CardReadiness Readiness => _stage switch
        {
            Stage.PlayingCollapsed => CardReadiness.Collapsed,
            Stage.PlayingReady => CardReadiness.Ready,
            Stage.PlayingSatOut => CardReadiness.SatOut,
            _ => CardReadiness.Open,
        };

        public ScreenId HomeScreen => Phase switch
        {
            CardPhase.Joining => ScreenId.ProfilePicker,
            CardPhase.PickingInstrument => ScreenId.Instrument,
            CardPhase.SittingOut => ScreenId.SittingOut,
            _ => ScreenId.Main,
        };

        public ScreenId Screen => IsAtHome ? HomeScreen : _opened[^1].Screen;
        public bool IsAtHome => _opened.Count == 0;
        public bool IsJoining => Phase == CardPhase.Joining;
        public bool HasChosenInstrument => Phase == CardPhase.Playing;
        public bool IsReady => Readiness == CardReadiness.Ready;
        public bool IsSatOut => Readiness == CardReadiness.SatOut;
        public bool IsCollapsed => Screen == ScreenId.Main && Readiness != CardReadiness.Open;
        public bool IsExpanded => !IsCollapsed;
        public bool CanExpand => Screen == ScreenId.Main && Readiness == CardReadiness.Collapsed;
        public bool IsOnMicrophonesScreen => Screen == ScreenId.Microphones;

        public bool IsControllerlessClickJoin =>
            IsJoining && JoinDevice == null && !Player.Profile.IsBot &&
            !Player.DeviceInfo.HasControllerAssigned;

        public bool UsesMicrophones =>
            Player.Profile.GameMode == GameMode.Vocals && !Player.Profile.IsBot && !Player.IsReplay;

        public bool IsAtTopLevel
        {
            get
            {
                bool phaseLeavesAtTopLevel = Phase switch
                {
                    CardPhase.Joining => false,
                    CardPhase.Playing => !IsReady && !IsSatOut,
                    _ => true,
                };
                return IsAtHome && phaseLeavesAtTopLevel;
            }
        }

        public void Start(CardStart start)
        {
            _stage = StageFor(start.Phase, start.Readiness);
            if (start.Options != null)
            {
                Options = start.Options;
            }

            DropQuestions();
            _opened.Clear();
        }

        public void AttachToProfile(YargPlayer player, InputDevice joinDevice)
        {
            Player = player;
            _joinDevice = joinDevice;
            _stage = Stage.Joining;
            Options = new CardOptions();
            DropQuestions();
            _opened.Clear();
        }

        public void ReplaceOptions(CardOptions options) => Options = options;

        public bool TryToggleReady(bool canReady)
        {
            if (IsReady)
            {
                Reopen();
                return true;
            }

            if (!canReady)
            {
                return false;
            }

            SetReadiness(CardReadiness.Ready);
            _redraw = CardUpdate.SlideDownThenRefresh();
            return true;
        }

        public bool TrySitOut(bool canSitOut)
        {
            bool isOpen = Phase == CardPhase.Playing && Readiness == CardReadiness.Open;
            if (!canSitOut || !isOpen)
            {
                return false;
            }

            SetReadiness(CardReadiness.SatOut);
            _redraw = CardUpdate.SlideDownThenRefresh();
            return true;
        }

        public void ClearReady()
        {
            if (IsReady)
            {
                SetReadiness(CardReadiness.Open);
            }
        }

        public void Reopen()
        {
            SetReadiness(CardReadiness.Open);
            _redraw = CardUpdate.RefreshFromTop();
        }

        public void Collapse()
        {
            _stage = Stage.PlayingCollapsed;
            DropQuestions();
            _opened.Clear();
            _redraw = CardUpdate.SlideDownThenNewScreen();
        }

        public void ShowScreen(ScreenId screen, RowKey? openerRow)
        {
            _opened.Add(new ScreenEntry(screen, openedFrom: openerRow));
            ShowNavigatedScreen(selectRow: null);
        }

        public void PopScreen()
        {
            var openedFrom = OpenerRow;
            if (!IsAtHome)
            {
                _opened.RemoveAt(_opened.Count - 1);
            }

            ShowNavigatedScreen(openedFrom);
        }

        public void ReturnHome(RowKey selectRow)
        {
            _opened.Clear();
            ShowNavigatedScreen(selectRow);
        }

        public void AskToTake(YargProfile profile) => PendingProfileTake = profile;

        public void AskToRemove(MicDevice mic) => _pendingMicRemoval = mic;

        public void StopAskingToTake() => PendingProfileTake = null;

        public void StopAskingToRemove() => _pendingMicRemoval = null;

        public void ResetScreen() => _redraw = CardUpdate.NewScreenFromTop(selectRow: null);

        public void Refresh(RowKey? selectRow = null) => _redraw = CardUpdate.Refresh(selectRow);

        public void RefreshUnlessRedrawing() => _redraw ??= CardUpdate.Refresh();

        public void PublishRedraw()
        {
            var update = _redraw ?? CardUpdate.RefreshIfDifferent();
            _redraw = null;
            Changed?.Invoke(this, update);
        }

        private void DropQuestions()
        {
            StopAskingToTake();
            StopAskingToRemove();
        }

        private void SetReadiness(CardReadiness readiness)
        {
            if (Phase == CardPhase.Playing)
            {
                _stage = StageFor(CardPhase.Playing, readiness);
            }
        }

        private void ShowNavigatedScreen(RowKey? selectRow)
        {
            bool isFolded = Readiness is CardReadiness.Collapsed or CardReadiness.SatOut;
            if (isFolded)
            {
                SetReadiness(CardReadiness.Open);
            }

            _redraw = CardUpdate.NewScreenFromTop(selectRow);
        }

        private static Stage StageFor(CardPhase phase, CardReadiness readiness) => phase switch
        {
            CardPhase.Joining => Stage.Joining,
            CardPhase.PickingInstrument => Stage.PickingInstrument,
            CardPhase.SittingOut => Stage.SittingOut,
            _ => readiness switch
            {
                CardReadiness.Collapsed => Stage.PlayingCollapsed,
                CardReadiness.Ready => Stage.PlayingReady,
                CardReadiness.SatOut => Stage.PlayingSatOut,
                _ => Stage.PlayingOpen,
            },
        };
    }
}
