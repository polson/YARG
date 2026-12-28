#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using ManagedBass;
using ManagedBass.Mix;
using YARG.Audio.BASS.Effects;
using YARG.Core.Audio;
using YARG.Core.Logging;

namespace YARG.Audio.BASS
{
    /// <summary>
    ///     The part of a song's mix that runs after the read-ahead buffer. Splits the buffered audio back into stems,
    ///     gives each live stem its own volume, whammy, and reverb, and mixes them down to stereo.
    ///     Because nothing here waits in the buffer, muting and whammy are heard almost immediately.
    /// </summary>
    internal sealed class BassStemOutput : IDisposable
    {
        private readonly BassMixer                            _outputMixer;
        private readonly BassMixer                            _stemMixer;
        private readonly int                                  _bufferedStream;
        private readonly Dictionary<SongStem, LiveStemStreams> _liveStems = new();
        private readonly List<StreamHandle>                   _splits    = new();
        private readonly List<BassMixerChannel>               _stemChannels   = new();
        private readonly List<BassMixerChannel>               _directChannels = new();
        private          BassGainDsp?                         _gainDsp;

        private BassStemOutput(BassMixer outputMixer, BassMixer stemMixer, int bufferedStream)
        {
            _outputMixer = outputMixer;
            _stemMixer = stemMixer;
            _bufferedStream = bufferedStream;
        }

        public int MixHandle => _stemMixer.Handle;

        public double DelaySeconds { get; private set; }

        public static BassStemOutput? Create(BassMixer outputMixer, int bufferedStream, BassStemLayout layout,
            int directChannelCount, bool withWhammyFx, float? normalizationGain)
        {
            var stemMixer = BassMixer.Create(outputMixer.SampleRate, BassStemLayout.CHANNELS_PER_LANE,
                BassFlags.Float | BassFlags.Decode | BassFlags.MixerNonStop);
            if (stemMixer == null)
            {
                return null;
            }

            var output = new BassStemOutput(outputMixer, stemMixer, bufferedStream);
            if (output.AddEffects(normalizationGain) &&
                output.CreateSplits(layout, directChannelCount, withWhammyFx) &&
                output.ConnectSplits() &&
                outputMixer.AddChannel(stemMixer.Handle, BassFlags.MixerChanNoRampin | BassFlags.MixerChanBuffer))
            {
                return output;
            }

            output.Dispose();
            return null;
        }

        public bool TryGetStem(SongStem stem, out LiveStemStreams streams) => _liveStems.TryGetValue(stem, out streams);

        public void SetGain(float gain) => _gainDsp?.SetGain(gain);

        public void Reset()
        {
            _stemMixer.RemoveAllChannels();
            _outputMixer.RemoveChannels(_directChannels.Select(channel => channel.Handle));
            BassX.Check(BassMix.SplitStreamReset(_bufferedStream), "reset buffered stem splits");
            ConnectSplits();
        }

        public void Dispose()
        {
            _gainDsp?.Dispose();
            foreach (var split in _splits)
            {
                split.Free();
            }

            _stemMixer.Dispose();
        }

        private bool AddEffects(float? normalizationGain)
        {
            if (BassHelpers.AddCompressorToChannel(_stemMixer.Handle) == 0)
            {
                YargLogger.LogError("Failed to set up compressor for stem mix!");
                return false;
            }

            if (normalizationGain.HasValue)
            {
                _gainDsp = BassGainDsp.Attach(_stemMixer.Handle, normalizationGain.Value);
            }

            return true;
        }

        private bool CreateSplits(BassStemLayout layout, int directChannelCount, bool withWhammyFx)
        {
            var shared = CreateSplit(layout.GetLaneChannels(BassStemLayout.SHARED_LANE));
            var direct = CreateSplit(Enumerable.Range(layout.ChannelCount, directChannelCount).ToArray());
            if (shared == null || direct == null)
            {
                return false;
            }

            foreach (var stem in layout.LiveStems)
            {
                int[] channels = layout.GetLaneChannels(layout.GetLane(stem));
                var stream = CreateSplit(channels);
                var reverb = CreateSplit(channels);
                if (stream == null || reverb == null)
                {
                    return false;
                }

                if (withWhammyFx && AudioHelpers.PitchBendAllowedStems.Contains(stem))
                {
                    AttachPitchShift(stream, reverb);
                }

                _liveStems[stem] = new LiveStemStreams(stream, reverb);
            }

            DelaySeconds = _splits.Max(split => split.PitchShift?.LatencySeconds ?? 0);
            _directChannels.Add(DelayToMatchWhammy(direct));
            _stemChannels.Add(DelayToMatchWhammy(shared));
            foreach (var streams in _liveStems.Values)
            {
                _stemChannels.Add(DelayToMatchWhammy(streams.Stream));
                _stemChannels.Add(DelayToMatchWhammy(streams.Reverb));
            }

            return true;
        }

        private StreamHandle? CreateSplit(int[] channels)
        {
            var split = BassMixerSource.CreateSplitStream(_bufferedStream, channels, BassFlags.Decode);
            if (split != null)
            {
                _splits.Add(split);
            }

            return split;
        }

        private BassMixerChannel DelayToMatchWhammy(StreamHandle split) =>
            new(split.Stream, delaySeconds: DelaySeconds - (split.PitchShift?.LatencySeconds ?? 0),
                flags: BassFlags.MixerChanNoRampin);

        private bool ConnectSplits() =>
            _stemMixer.AddChannels(_stemChannels) && _outputMixer.AddChannels(_directChannels);

        private static void AttachPitchShift(StreamHandle stream, StreamHandle reverb)
        {
            var streamShift = BassPitchShiftDsp.Attach(stream.Stream);
            var reverbShift = streamShift != null ? BassPitchShiftDsp.Attach(reverb.Stream) : null;
            if (streamShift == null || reverbShift == null)
            {
                YargLogger.LogError("Failed to set up whammy pitch shift. Whammy will not bend this stem.");
                streamShift?.Dispose();
                return;
            }

            stream.PitchShift = streamShift;
            reverb.PitchShift = reverbShift;
        }
    }

    internal readonly struct LiveStemStreams
    {
        public readonly StreamHandle Stream;
        public readonly StreamHandle Reverb;

        public LiveStemStreams(StreamHandle stream, StreamHandle reverb)
        {
            Stream = stream;
            Reverb = reverb;
        }
    }
}
