#nullable enable
using System.Collections.Generic;
using System.Linq;
using YARG.Core.Audio;

namespace YARG.Audio.BASS
{
    /// <summary>
    ///     Says which channels carry which stem while a song's stems travel side by side through the time stretch and
    ///     the read-ahead buffer. Each lane is a stereo pair: the first is shared by every stem that nobody plays,
    ///     and each live stem (one a player can mute or bend) gets its own.
    /// </summary>
    internal sealed class BassStemLayout
    {
        public const int CHANNELS_PER_LANE = 2;
        public const int SHARED_LANE       = 0;

        private readonly List<SongStem> _liveStems;

        public BassStemLayout(IEnumerable<SongStem> liveStems)
        {
            _liveStems = liveStems.Distinct().ToList();
        }

        public IReadOnlyList<SongStem> LiveStems => _liveStems;

        public int ChannelCount => (_liveStems.Count + 1) * CHANNELS_PER_LANE;

        public bool IsLive(SongStem stem) => _liveStems.Contains(stem);

        public int GetLane(SongStem stem) => IsLive(stem) ? _liveStems.IndexOf(stem) + 1 : SHARED_LANE;

        public int[] GetLaneChannels(int lane) =>
            Enumerable.Range(lane * CHANNELS_PER_LANE, CHANNELS_PER_LANE).ToArray();

        public float[,] BuildLaneMatrix(SongStem stem, float[,]? panning, int sourceChannels)
        {
            var matrix = new float[ChannelCount, sourceChannels];
            int firstChannel = GetLane(stem) * CHANNELS_PER_LANE;
            for (int side = 0; side < CHANNELS_PER_LANE; side++)
            {
                if (panning == null)
                {
                    matrix[firstChannel + side, sourceChannels == 1 ? 0 : side] = 1;
                    continue;
                }

                for (int source = 0; source < sourceChannels; source++)
                {
                    matrix[firstChannel + side, source] = panning[side, source];
                }
            }

            return matrix;
        }

        public static float[,] BuildPassThroughMatrix(int mixerChannels, int firstChannel, int channelCount)
        {
            var matrix = new float[mixerChannels, channelCount];
            for (int channel = 0; channel < channelCount; channel++)
            {
                matrix[firstChannel + channel, channel] = 1;
            }

            return matrix;
        }
    }
}
