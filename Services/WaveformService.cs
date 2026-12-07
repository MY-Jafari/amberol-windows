using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AmberolWpf.Services
{
    /// <summary>
    /// Computes and caches 256-bucket audio peak waveforms on a background thread.
    /// </summary>
    public sealed class WaveformService
    {
        public const int BucketCount = 256;

        private static WaveformService? _instance;
        public static WaveformService Instance => _instance ??= new WaveformService();

        private readonly string _cacheDir;

        private WaveformService()
        {
            _cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AmberolNet",
                "waveforms");
        }

        public Task<float[]?> GetPeaksAsync(string path, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return Task.FromResult<float[]?>(null);
            }

            return Task.Run(() => ComputeOrLoadPeaks(path, ct), ct);
        }

        public void ClearCache()
        {
            try
            {
                if (!Directory.Exists(_cacheDir)) return;
                foreach (var file in Directory.GetFiles(_cacheDir, "*.wf"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch { }
        }

        private float[]? ComputeOrLoadPeaks(string path, CancellationToken ct)
        {
            var prevPriority = Thread.CurrentThread.Priority;
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            }
            catch { }

            try
            {
                ct.ThrowIfCancellationRequested();

                string cachePath = GetCacheFilePath(path);
                if (TryLoadFromCache(cachePath, out float[]? cached))
                {
                    return cached;
                }

                ct.ThrowIfCancellationRequested();

                float[]? peaks = DecodePeaks(path, ct);
                if (peaks == null || ct.IsCancellationRequested)
                {
                    return null;
                }

                SaveToCache(cachePath, peaks);
                return peaks;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                try
                {
                    Thread.CurrentThread.Priority = prevPriority;
                }
                catch { }
            }
        }

        private float[]? DecodePeaks(string path, CancellationToken ct)
        {
            using var reader = new AudioFileReaderWrapper(path);
            int channels = Math.Max(1, reader.WaveFormat.Channels);
            int sampleRate = Math.Max(1, reader.WaveFormat.SampleRate);
            double totalSeconds = reader.TotalTime.TotalSeconds;

            if (totalSeconds <= 0)
            {
                return null;
            }

            long totalFrames = Math.Max(BucketCount, (long)(totalSeconds * sampleRate));
            double framesPerBucket = (double)totalFrames / BucketCount;

            var raw = new float[BucketCount];
            const int chunkFrames = 4096;
            var buffer = new float[chunkFrames * channels];

            // For very long files (> 10 minutes), sample a representative window per bucket via seeking
            bool useSubsampling = totalSeconds > 600 && reader.CanSeek;

            if (useSubsampling)
            {
                int windowFrames = Math.Min(chunkFrames, (int)Math.Max(512, framesPerBucket));
                for (int b = 0; b < BucketCount; b++)
                {
                    ct.ThrowIfCancellationRequested();

                    double bucketStartSec = (b / (double)BucketCount) * totalSeconds;
                    reader.CurrentTime = TimeSpan.FromSeconds(bucketStartSec);

                    int samplesToRead = windowFrames * channels;
                    int read = reader.Read(buffer, 0, samplesToRead);
                    if (read <= 0) continue;

                    int framesRead = read / channels;
                    double sumSq = 0;
                    float peak = 0;

                    for (int f = 0; f < framesRead; f++)
                    {
                        float mono = 0;
                        int baseIdx = f * channels;
                        for (int c = 0; c < channels; c++)
                        {
                            mono += buffer[baseIdx + c];
                        }
                        mono /= channels;

                        float abs = Math.Abs(mono);
                        if (abs > peak) peak = abs;
                        sumSq += mono * mono;
                    }

                    float rms = framesRead > 0 ? (float)Math.Sqrt(sumSq / framesRead) : 0f;
                    raw[b] = 0.6f * rms + 0.4f * peak;
                }
            }
            else
            {
                long frameIndex = 0;
                int currentBucket = 0;
                double sumSq = 0;
                float peak = 0;
                long bucketFrameCount = 0;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();

                    int read = reader.Read(buffer, 0, buffer.Length);
                    if (read <= 0) break;

                    int framesRead = read / channels;
                    for (int f = 0; f < framesRead; f++)
                    {
                        int targetBucket = Math.Min(BucketCount - 1, (int)(frameIndex / framesPerBucket));
                        while (currentBucket < targetBucket)
                        {
                            float rms = bucketFrameCount > 0 ? (float)Math.Sqrt(sumSq / bucketFrameCount) : 0f;
                            raw[currentBucket] = 0.6f * rms + 0.4f * peak;
                            currentBucket++;
                            sumSq = 0;
                            peak = 0;
                            bucketFrameCount = 0;
                        }

                        float mono = 0;
                        int baseIdx = f * channels;
                        for (int c = 0; c < channels; c++)
                        {
                            mono += buffer[baseIdx + c];
                        }
                        mono /= channels;

                        float abs = Math.Abs(mono);
                        if (abs > peak) peak = abs;
                        sumSq += mono * mono;
                        bucketFrameCount++;
                        frameIndex++;
                    }
                }

                if (currentBucket < BucketCount && bucketFrameCount > 0)
                {
                    float rms = (float)Math.Sqrt(sumSq / bucketFrameCount);
                    raw[currentBucket] = 0.6f * rms + 0.4f * peak;
                }
            }

            return Normalize(raw);
        }

        private static float[] Normalize(float[] raw)
        {
            var sorted = (float[])raw.Clone();
            Array.Sort(sorted);

            int p98Index = Math.Clamp((int)Math.Floor(0.98 * (sorted.Length - 1)), 0, sorted.Length - 1);
            float p98 = sorted[p98Index];
            if (p98 < 1e-6f)
            {
                return raw;
            }

            var result = new float[raw.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                float norm = Math.Clamp(raw[i] / p98, 0f, 1f);
                result[i] = MathF.Pow(norm, 0.7f);
            }

            return result;
        }

        private string GetCacheFilePath(string path)
        {
            var info = new FileInfo(path);
            string key = $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(key));
            string hex = Convert.ToHexString(hash).ToLowerInvariant();
            return Path.Combine(_cacheDir, hex + ".wf");
        }

        private static bool TryLoadFromCache(string cachePath, out float[]? peaks)
        {
            peaks = null;
            try
            {
                if (!File.Exists(cachePath)) return false;
                byte[] bytes = File.ReadAllBytes(cachePath);
                if (bytes.Length != BucketCount * sizeof(float)) return false;

                var result = new float[BucketCount];
                Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
                peaks = result;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void SaveToCache(string cachePath, float[] peaks)
        {
            try
            {
                Directory.CreateDirectory(_cacheDir);
                byte[] bytes = new byte[BucketCount * sizeof(float)];
                Buffer.BlockCopy(peaks, 0, bytes, 0, bytes.Length);
                File.WriteAllBytes(cachePath, bytes);
            }
            catch { }
        }
    }
}
