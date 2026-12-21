using System;
using System.Collections.Generic;
using YARG.Core.Audio;
using YARG.Core.Chart;
using YARG.Core;
using YARG.Core.Game;
using YARG.Menu.ProfileList;

namespace YARG.Menu.Overshell
{
    /// <summary>
    /// What players do to a card: picking a row, going back, clicking and hovering. Each action runs
    /// as one band change, so it only alters the card, the player and the band, and never decides
    /// which cards redraw.
    /// </summary>
    internal sealed class CardActions
    {
        private readonly Band _band;

        public CardActions(Band band)
        {
            _band = band;
        }

        public void Pick(Card card, RowPick pick, int stepDirection, bool toggleOn) =>
            _band.ChangeCard(card, () => ApplyPick(
                card: card,
                pick: pick,
                stepDirection: stepDirection,
                toggleOn: toggleOn));

        public void Back(Card card) => _band.ChangeCard(card, () => GoBack(card));

        public void ToggleExpanded(Card card)
        {
            if (card.IsJoining)
            {
                return;
            }

            if (card.IsExpanded)
            {
                Back(card);
            }
            else
            {
                Expand(card);
            }
        }

        public bool Expand(Card card)
        {
            if (!card.CanExpand)
            {
                return false;
            }

            _band.ChangeCard(card, card.Reopen);
            return true;
        }

        public void ClickCard(Card card, bool onHeader)
        {
            if (!_band.CanClickCards)
            {
                return;
            }

            var action = card.Screen == ScreenId.Main
                ? MainClickAction(card, onHeader)
                : SubScreenClickAction(card, onHeader);
            if (action != null)
            {
                _band.ChangeCard(card, action);
            }
        }

        public void HoverRow(Card card, RowKey? row, bool fromMouse)
        {
            var askedProfile = _band.PendingTakeFor(card);
            if (askedProfile != null && !IsOn(row, RowId.Profile, askedProfile))
            {
                _band.ChangeCard(card, card.StopAskingToTake);
            }

            var askedMic = card.PendingMicRemoval;
            if (card.IsOnMicrophonesScreen && askedMic != null && !IsOn(row, RowId.Microphone, askedMic))
            {
                _band.ChangeCard(card, card.StopAskingToRemove);
            }

            if (fromMouse)
            {
                _band.Seating.Focus(card);
            }
        }

        private static bool IsOn(RowKey? row, RowId id, object item) =>
            row.HasValue && row.Value.Equals(new RowKey(id, item));

        private void ApplyPick(Card card, RowPick pick, int stepDirection, bool toggleOn)
        {
            switch (pick.Kind)
            {
                case RowPickKind.Profile:
                    PickProfile(card, pick.Profile);
                    break;
                case RowPickKind.GuestProfile:
                    PickGuestProfile(card);
                    break;
                case RowPickKind.IgnoreDevice:
                    IgnoreDevice(card);
                    break;
                case RowPickKind.DropOut:
                    _band.DropOut(card);
                    break;
                case RowPickKind.OpenScreen:
                    OpenScreen(card, pick.Screen);
                    break;
                case RowPickKind.Done:
                    Done(card);
                    break;
                case RowPickKind.Ready:
                    _band.ToggleReady(card);
                    break;
                case RowPickKind.SitOut:
                    _band.SitOut(card);
                    break;
                case RowPickKind.Instrument:
                    _band.PickInstrument(card, pick.Instrument, chart: null);
                    break;
                case RowPickKind.VocalChart:
                    _band.PickInstrument(card, Instrument.PartyVocals, chart: pick.Chart);
                    break;
                case RowPickKind.Difficulty:
                    PickDifficulty(card, pick.Difficulty);
                    break;
                case RowPickKind.Modifier:
                    ToggleModifier(card, pick.Modifier, toggleOn);
                    break;
                case RowPickKind.Setting:
                    ToggleSetting(card, pick.Setting, toggleOn);
                    break;
                case RowPickKind.OpenLane:
                    PickOpenLane(card, pick.OpenLane);
                    break;
                case RowPickKind.MoveSeat:
                    MoveSeat(card, stepDirection != 0 ? stepDirection : pick.Direction);
                    break;
                case RowPickKind.Mode:
                    PickMode(card, pick.Mode);
                    break;
                case RowPickKind.Preset:
                    PickPreset(card, pick.Screen, pick.Preset);
                    break;
                case RowPickKind.Stepper:
                    StepStepper(card, pick.Stepper, stepDirection);
                    break;
                case RowPickKind.Mic:
                    PickMic(card, pick.Mic);
                    break;
            }
        }

        private void GoBack(Card card)
        {
            switch (card.Screen)
            {
                case ScreenId.ProfilePicker when _band.PendingTakeFor(card) != null:
                    card.StopAskingToTake();
                    break;
                case ScreenId.BotPicker when _band.PendingTakeFor(card) != null:
                    card.StopAskingToTake();
                    break;
                case ScreenId.ProfilePicker:
                    _band.DropOut(card);
                    break;
                case ScreenId.Instrument when card.IsAtHome:
                    _band.DropOut(card);
                    break;
                case ScreenId.Main:
                    BackFromMain(card);
                    break;
                case ScreenId.SittingOut:
                    OpenInstrumentPicker(card);
                    break;
                case ScreenId.Microphones:
                    BackFromMicrophones(card);
                    break;
                default:
                    card.PopScreen();
                    break;
            }
        }

        private Action MainClickAction(Card card, bool onHeader)
        {
            if (card.IsReady)
            {
                return () => _band.ToggleReady(card);
            }

            if (card.IsSatOut || card.CanExpand)
            {
                return card.Reopen;
            }

            return _band.IsEverywhere && onHeader ? () => Collapse(card) : null;
        }

        private Action SubScreenClickAction(Card card, bool onHeader)
        {
            if (!onHeader)
            {
                return null;
            }

            if (card.Screen == ScreenId.ProfilePicker)
            {
                return () => _band.DropOut(card);
            }

            return card.IsJoining ? () => GoBack(card) : () => Collapse(card);
        }

        private void Collapse(Card card)
        {
            if (_band.IsEverywhere && card.IsExpanded && !card.IsJoining)
            {
                card.Collapse();
            }
        }

        private void PickGuestProfile(Card card)
        {
            card.StopAskingToTake();
            _band.PickGuestProfile(card);
        }

        private void PickProfile(Card card, YargProfile target)
        {
            bool needsConfirming = _band.TakingDisruptsHolder(card, target) && card.PendingProfileTake != target;
            if (needsConfirming)
            {
                card.AskToTake(target);
                return;
            }

            card.StopAskingToTake();
            _band.PickProfile(card, target);
        }

        private void IgnoreDevice(Card card)
        {
            _band.IgnoreDevice(card);
            _band.Game.ShowToast(_band.Game.Text("Menu.DifficultySelect.Band.DeviceIgnored"));
        }

        private void OpenScreen(Card card, ScreenId screen)
        {
            if (screen == ScreenId.Instrument)
            {
                OpenInstrumentPicker(card);
                return;
            }

            card.ShowScreen(screen, openerRow: RowKey.LinkTo(screen));
        }

        private void OpenInstrumentPicker(Card card)
        {
            if (_band.IsInstrumentLocked(card))
            {
                return;
            }

            card.ClearReady();
            card.ShowScreen(ScreenId.Instrument, openerRow: RowKey.LinkTo(ScreenId.Instrument));
        }

        private void PickDifficulty(Card card, Difficulty difficulty)
        {
            _band.SetDifficulty(card, difficulty);
            card.ReturnHome(RowId.Ready);
        }

        private void ToggleModifier(Card card, Modifier modifier, bool on) => _band.EditProfile(
            card: card,
            edit: profile => SetModifier(
                game: _band.Game,
                profile: profile,
                possible: card.Options.Modifiers,
                modifier: modifier,
                on: on));

        private static void SetModifier(Game game, YargProfile profile, IReadOnlyList<Modifier> possible,
            Modifier modifier, bool on)
        {
            if (modifier == Modifier.RangeCompress)
            {
                game.SetNoRangeShifts(profile, possible, on);
            }
            else if (on)
            {
                profile.AddSingleModifier(modifier);
            }
            else
            {
                profile.RemoveModifiers(modifier);
            }
        }

        private void ToggleSetting(Card card, ProfileSetting setting, bool on) =>
            _band.EditProfile(card, edit: profile => SetSetting(profile, setting, on));

        private static void SetSetting(YargProfile profile, ProfileSetting setting, bool on)
        {
            switch (setting)
            {
                case ProfileSetting.MenuControl:
                    profile.CanControlMenus = on;
                    break;
                case ProfileSetting.LeftyFlip:
                    profile.LeftyFlip = on;
                    break;
            }
        }

        private void PickOpenLane(Card card, OpenLaneDisplayType openLane)
        {
            _band.EditProfile(card, edit: profile => profile.OpenLaneDisplayType = openLane);
            card.PopScreen();
        }

        private void MoveSeat(Card card, int direction)
        {
            if (!_band.MoveSeat(card, direction))
            {
                return;
            }

            bool movedLeft = direction < 0;
            var sameWay = movedLeft ? RowId.MoveLeft : RowId.MoveRight;
            var otherWay = movedLeft ? RowId.MoveRight : RowId.MoveLeft;
            bool canKeepMoving = _band.Seating.CanMove(card, direction);
            card.Refresh(canKeepMoving ? sameWay : otherWay);
        }

        private void PickMode(Card card, GameMode mode)
        {
            _band.ChangeInputMode(card, mode);
            card.PopScreen();
        }

        private void PickPreset(Card card, ScreenId presetScreen, Guid preset)
        {
            _band.EditProfile(card, edit: profile => SetPreset(presetScreen, profile, preset));
            card.PopScreen();
        }

        private static void SetPreset(ScreenId presetScreen, YargProfile profile, Guid preset)
        {
            switch (presetScreen)
            {
                case ScreenId.EnginePreset:
                    profile.EnginePreset = preset;
                    break;
                case ScreenId.NoteTheme:
                    profile.ThemePreset = preset;
                    break;
                case ScreenId.HighwayPreset:
                    profile.HighwayPreset = preset;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(presetScreen), presetScreen, null);
            }
        }

        private void StepStepper(Card card, StepperKind stepper, int direction)
        {
            switch (stepper)
            {
                case StepperKind.BorderColor:
                    _band.Game.StepBorderColor(card.Player.Profile.Id, direction);
                    break;
                case StepperKind.NoteSpeed:
                    StepNoteSpeed(card, direction);
                    break;
                case StepperKind.TrackLength:
                    StepTrackLength(card, direction);
                    break;
            }
        }

        private void StepNoteSpeed(Card card, int direction)
        {
            _band.EditProfile(
                card: card,
                edit: profile => profile.NoteSpeed = SteppedValue(
                    current: profile.NoteSpeed,
                    direction: direction,
                    step: ProfileSettingsCatalog.NOTE_SPEED_STEP,
                    min: ProfileSettingsCatalog.NOTE_SPEED_MIN,
                    max: ProfileSettingsCatalog.NOTE_SPEED_MAX));
        }

        private void StepTrackLength(Card card, int direction)
        {
            _band.EditProfile(
                card: card,
                edit: profile => profile.HighwayLength = SteppedValue(
                    current: profile.HighwayLength,
                    direction: direction,
                    step: ProfileSettingsCatalog.HIGHWAY_LENGTH_STEP,
                    min: ProfileSettingsCatalog.HIGHWAY_LENGTH_STEP_MIN,
                    max: ProfileSettingsCatalog.HIGHWAY_LENGTH_MAX));
        }

        private static float SteppedValue(float current, int direction, float step, float min, float max)
        {
            float next = (float) Math.Round(current + direction * step, digits: 3);
            return Math.Clamp(next, min, max);
        }

        private void PickMic(Card card, MicDevice mic)
        {
            if (card.PendingMicRemoval != mic)
            {
                card.AskToRemove(mic);
                return;
            }

            card.StopAskingToRemove();
            _band.RemoveMicrophone(card, mic);
        }

        private void BackFromMain(Card card)
        {
            if (card.IsReady)
            {
                _band.ToggleReady(card);
            }
            else if (card.IsSatOut)
            {
                card.Reopen();
            }
            else
            {
                Collapse(card);
            }
        }

        private void BackFromMicrophones(Card card)
        {
            if (card.PendingMicRemoval != null)
            {
                card.StopAskingToRemove();
                return;
            }

            FinishMicSetupAndPop(card);
        }

        private void Done(Card card)
        {
            if (card.IsOnMicrophonesScreen)
            {
                FinishMicSetupAndPop(card);
                return;
            }

            card.PopScreen();
        }

        private void FinishMicSetupAndPop(Card card)
        {
            _band.FinishMicSetup(card);
            card.PopScreen();
        }
    }
}
