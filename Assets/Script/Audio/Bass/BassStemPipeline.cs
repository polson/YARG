#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ManagedBass;
using YARG.Core.Audio;
using YARG.Core.Logging;
using YARG.Core.Song;
using YARG.Settings;

namespace YARG.Audio.BASS
{
    internal readonly struct StemAudioHandles
    {
        public readonly SongStem     Stem;
        public readonly int          SourceHandle;
        public readonly StreamHandle StreamHandles;
        public readonly StreamHandle ReverbHandles;

        public StemAudioHandles(SongStem stem, int sourceHandle, StreamHandle streamHandles,
            StreamHandle reverbHandles)
        {
            Stem = stem;
            SourceHandle = sourceHandle;
            StreamHandles = streamHandles;
            ReverbHandles = reverbHandles;
        }
    }

    /// <summary>
    ///     Builds and manages the first half of a song's audio chain: decoding audio files, placing each stem on its
    ///     lane, measuring loudness for normalization, and hosting the tempo stream that all lanes share.
    /// </summary>
    internal sealed class BassStemPipeline : IDisposable
    {
        private const int SAMPLE_RATE = 44100;

        private readonly object          _gainWriterLock = new();
        private readonly BassNormalizer? _normalizer;
        private readonly List<StemData>  _stemDatas = new();
        private          BassMixer       _mixer;
        private          BassTempoStream _tempoStream;
        private          Action<float>?  _gainWriter;
        private          bool            _disposed;
        private          bool            _normalizationEnabled;

        private BassStemPipeline(BassStemLayout layout, BassMixer mixer, BassTempoStream tempoStream,
            bool withNormalization)
        {
            Layout = layout;
            _mixer = mixer;
            _tempoStream = tempoStream;
            _normalizer = withNormalization ? new BassNormalizer(WriteGain) : null;
            _normalizationEnabled = withNormalization;
        }

        public BassStemLayout Layout { get; private set; }
        public int OutputHandle => _tempoStream.Handle;
        public float? NormalizationGain => _normalizer?.Gain;
        internal double CommandDelay => _tempoStream.CommandDelay;

        public static BassStemPipeline? Create(bool withNormalization)
        {
            var layout = new BassStemLayout(Array.Empty<SongStem>());
            return TryCreateStreams(layout, out var mixer, out var tempoStream)
                ? new BassStemPipeline(layout, mixer!, tempoStream!, withNormalization)
                : null;
        }

        private static bool TryCreateStreams(BassStemLayout layout, out BassMixer? mixer,
            out BassTempoStream? tempoStream)
        {
            tempoStream = null;
            mixer = BassMixer.Create(SAMPLE_RATE, layout.ChannelCount, BassFlags.Float | BassFlags.Decode);
            if (mixer == null)
            {
                return false;
            }

            try
            {
                tempoStream = BassTempoStream.Create(mixer.Handle, SettingsManager.Settings.CurrentTempoEngine);
                tempoStream?.Prime();
            }
            catch (BassX.BassOperationException exception)
            {
                YargLogger.LogError(exception.Message);
                tempoStream?.Dispose();
                tempoStream = null;
            }

            if (tempoStream != null)
            {
                return true;
            }

            mixer.Dispose();
            return false;
        }

        public bool SetLiveStems(IEnumerable<SongStem> stems)
        {
            var layout = new BassStemLayout(stems.Where(stem => _stemDatas.Any(data => data.Stem == stem)));
            if (_disposed || !TryCreateStreams(layout, out var mixer, out var tempoStream))
            {
                return false;
            }

            _mixer.RemoveAllChannels();
            _mixer.MoveSourcesTo(mixer!);
            _tempoStream.Dispose();
            _mixer.Dispose();
            _mixer = mixer!;
            _tempoStream = tempoStream!;
            Layout = layout;
            UpdateThreading();
            return RealignChannels(0);
        }

        public bool AddStems(Stream stream, IEnumerable<StemMixer.StemInfo> stemInfos,
            out List<StemAudioHandles> createdStems)
        {
            createdStems = new List<StemAudioHandles>();

            if (_disposed)
            {
                return false;
            }

            var stemInfoList = stemInfos as IReadOnlyCollection<StemMixer.StemInfo> ?? stemInfos.ToArray();
            if (_normalizationEnabled && !_normalizer!.AddStream(stream, stemInfoList.ToArray()))
            {
                YargLogger.LogError("Failed to add stream to normalizer. Disabling normalization.");
                StopNormalization();
            }

            var source = _mixer.CreateSource(stream);
            if (source == null)
            {
                return false;
            }

            if (!BuildStemData(source, stemInfoList, out var newStems))
            {
                source.Dispose();
                return false;
            }

            _stemDatas.AddRange(newStems);
            if (!RealignChannels(0))
            {
                _stemDatas.RemoveAll(data => data.Source == source);
                source.Dispose();
                RealignChannels(0);
                return false;
            }

            foreach (var data in newStems)
            {
                createdStems.Add(new StemAudioHandles(data.Stem, source.Handle, data.StreamHandles,
                    data.ReverbHandles));
            }

            UpdateThreading();
            return true;
        }

        public bool RealignChannels(double playbackDelay)
        {
            _mixer.RemoveAllChannels();

            var channels = new List<BassMixerChannel>(_stemDatas.Count * 2);

            foreach (var data in _stemDatas)
            {
                int sourceChannels = Bass.ChannelGetInfo(data.StreamHandles.Stream).Channels;
                var matrix = Layout.BuildLaneMatrix(data.Stem, data.Panning, sourceChannels);
                channels.Add(new BassMixerChannel(data.StreamHandles.Stream, matrix, playbackDelay));
                if (!Layout.IsLive(data.Stem))
                {
                    channels.Add(new BassMixerChannel(data.ReverbHandles.Stream, matrix, playbackDelay));
                }
            }

            bool added = _mixer.AddChannels(channels);
            _tempoStream.ResetPosition();
            return added;
        }

        public bool RemoveStem(SongStem stemToRemove)
        {
            bool removed = false;
            for (int i = _stemDatas.Count - 1; i >= 0; i--)
            {
                var data = _stemDatas[i];
                if (data.Stem == stemToRemove)
                {
                    _mixer.RemoveChannel(data.StreamHandles.Stream);
                    _mixer.RemoveChannel(data.ReverbHandles.Stream);
                    data.Source.Release(data.StreamHandles);
                    data.Source.Release(data.ReverbHandles);
                    _stemDatas.RemoveAt(i);
                    removed = true;
                }
            }

            if (removed)
            {
                UpdateThreading();
            }

            return removed;
        }

        public void SetSpeed(float speed, float pitch) => _tempoStream.SetSpeed(speed, pitch);

        public void SetAttributeWriter(Func<int, ChannelAttribute, float, bool>? writer) =>
            _tempoStream.SetAttributeWriter(writer);

        public void SetGainWriter(Action<float>? writer)
        {
            lock (_gainWriterLock)
            {
                _gainWriter = writer;
            }
        }

        private void WriteGain(float gain)
        {
            lock (_gainWriterLock)
            {
                _gainWriter?.Invoke(gain);
            }
        }

        public bool TryGetPositionSeconds(long positionBytes, out double seconds) =>
            _tempoStream.TryGetPositionSeconds(positionBytes, out seconds);

        public void SetDevice(int deviceId)
        {
            StopNormalization();
            _mixer.SetDevice(deviceId);
            _tempoStream.SetDevice(deviceId);
        }

        public void StopNormalization()
        {
            _normalizationEnabled = false;
            _normalizer?.Dispose();
        }

        public void ApplyNormalizationGain()
        {
            if (_normalizer != null)
            {
                WriteGain(_normalizer.Gain);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stemDatas.Clear();
            _normalizer?.Dispose();
            _tempoStream.Dispose();
            _mixer.Dispose();
        }

        private bool BuildStemData(BassMixerSource source, IEnumerable<StemMixer.StemInfo> stemInfos,
            out List<StemData> stemDatas)
        {
            stemDatas = new List<StemData>();

            foreach (var group in stemInfos.GroupBy(info => info.Stem))
            {
                var stem = group.Key;
                int[] indices = group.Where(info => info.Indices != null).SelectMany(info => info.Indices!).ToArray();

                var handles = source.CreateSplitPair(indices);
                if (handles == null)
                {
                    YargLogger.LogFormatError("Failed to load stem {0}: {1}!", stem, Bass.LastError);
                    continue;
                }

                var (streamHandle, reverbHandle) = handles.Value;
                float[,]? panning = BassHelpers.BuildVolumeMatrix(group, indices.Length);
                stemDatas.Add(new StemData(stem, source, panning, streamHandle, reverbHandle));
            }

            if (stemDatas.Count > 0)
            {
                return true;
            }

            YargLogger.LogError("Failed to load any stems!");
            return false;
        }

        private void UpdateThreading()
        {
            if (_stemDatas.Count == 0 || _stemDatas.Count > GlobalAudioHandler.MAX_THREADS)
            {
                return;
            }

            _mixer.SetProcessingThreads(_stemDatas.Count);
        }

        private readonly struct StemData
        {
            public readonly SongStem        Stem;
            public readonly BassMixerSource Source;
            public readonly float[,]?       Panning;
            public readonly StreamHandle    StreamHandles;
            public readonly StreamHandle    ReverbHandles;

            public StemData(SongStem stem, BassMixerSource source, float[,]? panning,
                StreamHandle streamHandles, StreamHandle reverbHandles)
            {
                Stem = stem;
                Source = source;
                Panning = panning;
                StreamHandles = streamHandles;
                ReverbHandles = reverbHandles;
            }
        }
    }
}
