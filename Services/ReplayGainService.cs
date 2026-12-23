using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using TagLib;
using TagLib.Ogg;

namespace AmberolWpf.Services
{
    public enum ReplayGainMode
    {
        Off,
        Track,
        Album
    }

    /// <summary>
    /// Reads REPLAYGAIN_* and Opus R128_* tags via TagLibSharp and computes peak-safe linear gain.
    /// Results are cached per file until the file's size or modification time changes so
    /// switching modes or preloading the next track never re-opens the same tag file.
    /// </summary>
    public static class ReplayGainService
    {
        private readonly record struct CachedGain(long Length, long LastWriteUtcTicks, float Gain);
        private static readonly ConcurrentDictionary<string, CachedGain> Cache = new(StringComparer.OrdinalIgnoreCase);

        public static float ComputeLinearGain(string filePath, ReplayGainMode mode)
        {
            if (mode == ReplayGainMode.Off || string.IsNullOrWhiteSpace(filePath))
            {
                return 1.0f;
            }

            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists) return 1.0f;

                long length = info.Length;
                long ticks = info.LastWriteTimeUtc.Ticks;
                string key = ((int)mode).ToString(CultureInfo.InvariantCulture) + "|" + info.FullName;
                if (Cache.TryGetValue(key, out var cached) &&
                    cached.Length == length && cached.LastWriteUtcTicks == ticks)
                {
                    return cached.Gain;
                }

                float gain = ReadGain(filePath, mode);
                if (Cache.Count > 4096) Cache.Clear();
                Cache[key] = new CachedGain(length, ticks, gain);
                return gain;
            }
            catch
            {
                return 1.0f;
            }
        }

        private static float ReadGain(string filePath, ReplayGainMode mode)
        {
            try
            {
                using var tagFile = AudioTagReader.CreateTagFile(filePath);
                double gainDb = double.NaN;
                double peak = double.NaN;

                if (mode == ReplayGainMode.Album)
                {
                    gainDb = tagFile.Tag.ReplayGainAlbumGain;
                    peak = tagFile.Tag.ReplayGainAlbumPeak;
                }

                if (double.IsNaN(gainDb))
                {
                    gainDb = tagFile.Tag.ReplayGainTrackGain;
                    peak = tagFile.Tag.ReplayGainTrackPeak;
                }

                // Opus R128_*_GAIN fallback (Q7.8 fixed point relative to -23 LUFS -> +5 dB to match -18 LUFS)
                if (double.IsNaN(gainDb) && tagFile.GetTag(TagTypes.Xiph) is XiphComment xiph)
                {
                    string[] keys = mode == ReplayGainMode.Album
                        ? new[] { "R128_ALBUM_GAIN", "R128_TRACK_GAIN" }
                        : new[] { "R128_TRACK_GAIN" };

                    foreach (string key in keys)
                    {
                        string[] values = xiph.GetField(key);
                        if (values != null && values.Length > 0 &&
                            int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int q78))
                        {
                            gainDb = (q78 / 256.0) + 5.0;
                            break;
                        }
                    }
                }

                if (double.IsNaN(gainDb))
                {
                    return 1.0f;
                }

                float linear = MathF.Pow(10f, (float)(gainDb / 20.0));
                if (!double.IsNaN(peak) && peak > 0.0)
                {
                    float maxSafe = (float)(1.0 / peak);
                    if (linear > maxSafe)
                    {
                        linear = maxSafe;
                    }
                }

                return Math.Clamp(linear, 0.05f, 4.0f);
            }
            catch
            {
                return 1.0f;
            }
        }
    }
}
