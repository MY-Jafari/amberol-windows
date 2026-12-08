using System;
using System.IO;
using System.Threading.Tasks;
using System.Timers;
using NAudio.Wave;
using NAudio.Dsp;

namespace AmberolWpf.Services
{
    public class AudioEngine : IDisposable
    {
        public const double VolumeExponent = 2.0;

        private WaveOutEvent? _waveOut;
        private AudioFileReaderWrapper? _audioReader;
        private SpeedControlSampleProvider? _speedProvider;
        private ReplayGainSampleProvider? _replayGainProvider;
        private EqualizerSampleProvider? _eqProvider;
        private VolumeAndLimiterSampleProvider? _volumeProvider;

        private float _volume = 1.0f; // Perceptual slider position 0..1
        private bool _muted = false;
        private double _speed = 1.0;
        private bool _eqEnabled = false;
        private float[] _eqGains = new float[10];
        private ReplayGainMode _replayGainMode = ReplayGainMode.Track;
        private string? _currentTrackPath;

        private bool _isChangingTrack = false;
        private int _pauseGeneration = 0;
        private volatile bool _isPausePending = false;
        private System.Timers.Timer _positionTimer;

        // Tracks exact playback position from hardware output bytes
        private TimeSpan _positionAtSeek = TimeSpan.Zero;
        private long _waveOutBytesAtSeek = 0;

        public event EventHandler PlaybackFinished;
        public event EventHandler<TimeSpan> PositionChanged;

        private static AudioEngine _instance;
        public static AudioEngine Instance => _instance ??= new AudioEngine();

        private AudioEngine()
        {
            _positionTimer = new System.Timers.Timer(100); // 10 ticks per second
            _positionTimer.Elapsed += OnPositionTimerElapsed;
        }

        public bool IsPlaying => _waveOut?.PlaybackState == PlaybackState.Playing && !_isPausePending;

        public TimeSpan Position
        {
            get
            {
                if (_audioReader == null) return TimeSpan.Zero;
                if (_waveOut == null) return _audioReader.CurrentTime;
                try
                {
                    // GetPosition() returns actual bytes rendered by hardware — no buffer lag.
                    long currentBytes = _waveOut.GetPosition();
                    long deltaBytes = Math.Max(0, currentBytes - _waveOutBytesAtSeek);
                    var fmt = _eqProvider?.WaveFormat ?? _audioReader.WaveFormat;
                    if (fmt.AverageBytesPerSecond <= 0) return _audioReader.CurrentTime;
                    var pos = _positionAtSeek + TimeSpan.FromSeconds(deltaBytes / (double)fmt.AverageBytesPerSecond);
                    var total = _audioReader.TotalTime;
                    return pos > total ? total : pos;
                }
                catch
                {
                    return _audioReader.CurrentTime;
                }
            }
            set
            {
                if (_audioReader != null)
                {
                    _audioReader.CurrentTime = value;
                    _speedProvider?.Reset();
                    // Record offset so GetPosition() delta is relative to the seek point
                    _positionAtSeek = value;
                    _volumeProvider?.ResetEof();
                    if (_waveOut != null)
                        _waveOutBytesAtSeek = _waveOut.GetPosition();
                }
            }
        }

        public TimeSpan Duration => _audioReader?.TotalTime ?? TimeSpan.Zero;

        public float Volume
        {
            get => _volume;
            set
            {
                _volume = Math.Clamp(value, 0f, 1f);
                UpdateVolumeProviderTarget();
            }
        }

        public bool Muted
        {
            get => _muted;
            set
            {
                _muted = value;
                UpdateVolumeProviderTarget();
            }
        }

        public float EffectiveLinearGain => _muted ? 0f : MathF.Pow(_volume, (float)VolumeExponent);

        private void UpdateVolumeProviderTarget()
        {
            if (_volumeProvider != null)
            {
                _volumeProvider.SetTargetUserGain(EffectiveLinearGain);
            }
        }

        public double Speed
        {
            get => _speed;
            set
            {
                _speed = Math.Clamp(value, 0.5, 2.0);
                if (_speedProvider != null)
                {
                    _speedProvider.Speed = _speed;
                }
            }
        }

        public ReplayGainMode ReplayGainMode
        {
            get => _replayGainMode;
            set
            {
                _replayGainMode = value;
                if (_replayGainProvider != null && !string.IsNullOrEmpty(_currentTrackPath))
                {
                    _replayGainProvider.Gain = ReplayGainService.ComputeLinearGain(_currentTrackPath, _replayGainMode);
                }
            }
        }

        public bool EqEnabled
        {
            get => _eqEnabled;
            set
            {
                _eqEnabled = value;
                if (_eqProvider != null)
                {
                    _eqProvider.Enabled = _eqEnabled;
                }
            }
        }

        public float[] EqGains
        {
            get => _eqGains;
            set
            {
                if (value != null && value.Length == 10)
                {
                    _eqGains = value;
                    if (_eqProvider != null)
                    {
                        for (int i = 0; i < 10; i++)
                        {
                            _eqProvider.SetGain(i, _eqGains[i]);
                        }
                    }
                }
            }
        }

        public void PlayTrack(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                throw new FileNotFoundException("Audio file not found", filePath);
            }

            _isChangingTrack = true;
            _pauseGeneration++;
            _isPausePending = false;
            FadeOutAndDisposeCurrent();

            try
            {
                _currentTrackPath = filePath;
                _audioReader = new AudioFileReaderWrapper(filePath)
                {
                    Volume = 1.0f
                };

                // Speed provider wraps AudioFileReader
                _speedProvider = new SpeedControlSampleProvider(_audioReader)
                {
                    Speed = _speed
                };

                // ReplayGain stage before EQ
                float rgGain = ReplayGainService.ComputeLinearGain(filePath, _replayGainMode);
                _replayGainProvider = new ReplayGainSampleProvider(_speedProvider, rgGain);

                // Equalizer provider wraps ReplayGain provider
                _eqProvider = new EqualizerSampleProvider(_replayGainProvider)
                {
                    Enabled = _eqEnabled
                };

                // Apply current gains to EQ provider
                for (int i = 0; i < 10; i++)
                {
                    _eqProvider.SetGain(i, _eqGains[i]);
                }

                // Soft limiter + 30ms smoothed volume + 80ms anti-pop fade-in
                _volumeProvider = new VolumeAndLimiterSampleProvider(_eqProvider, EffectiveLinearGain);
                _volumeProvider.BeginFadeIn(80);

                _waveOut = new WaveOutEvent();
                _waveOut.Init(_volumeProvider);
                _waveOut.PlaybackStopped += OnPlaybackStopped;
                _waveOut.Play();

                // Reset position tracking — GetPosition() starts at 0 on a new device
                _positionAtSeek = TimeSpan.Zero;
                _waveOutBytesAtSeek = 0;

                _isChangingTrack = false;
                _positionTimer.Start();
            }
            catch (Exception ex)
            {
                _isChangingTrack = false;
                Stop();
                throw new Exception("Failed to play track: " + ex.Message, ex);
            }
        }

        public void Play()
        {
            _pauseGeneration++;
            _isPausePending = false;
            if (_waveOut != null)
            {
                _volumeProvider?.BeginFadeIn(80);
                if (_waveOut.PlaybackState != PlaybackState.Playing)
                {
                    _waveOut.Play();
                    _positionTimer.Start();
                }
            }
        }

        public void Pause()
        {
            if (_waveOut == null || _waveOut.PlaybackState != PlaybackState.Playing) return;

            int gen = ++_pauseGeneration;
            _isPausePending = true;
            _positionTimer.Stop();
            _volumeProvider?.BeginFadeOut(60);

            var targetWaveOut = _waveOut;
            var syncCtx = System.Threading.SynchronizationContext.Current;
            _ = Task.Run(async () =>
            {
                await Task.Delay(65);
                if (gen == _pauseGeneration && _waveOut == targetWaveOut)
                {
                    if (syncCtx != null)
                    {
                        syncCtx.Post(_ =>
                        {
                            if (gen == _pauseGeneration && _waveOut == targetWaveOut && targetWaveOut.PlaybackState == PlaybackState.Playing)
                            {
                                try { targetWaveOut.Pause(); } catch { }
                            }
                        }, null);
                    }
                    else if (targetWaveOut.PlaybackState == PlaybackState.Playing)
                    {
                        try { targetWaveOut.Pause(); } catch { }
                    }
                }
            });
        }

        private void FadeOutAndDisposeCurrent()
        {
            _positionTimer.Stop();

            var oldWaveOut = _waveOut;
            var oldReader = _audioReader;
            var oldVol = _volumeProvider;

            _waveOut = null;
            _audioReader = null;
            _speedProvider = null;
            _replayGainProvider = null;
            _eqProvider = null;
            _volumeProvider = null;

            if (oldWaveOut != null)
            {
                oldWaveOut.PlaybackStopped -= OnPlaybackStopped;
                if (oldWaveOut.PlaybackState == PlaybackState.Playing && oldVol != null)
                {
                    oldVol.BeginFadeOut(35);
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(40);
                        try { oldWaveOut.Stop(); } catch { }
                        try { oldWaveOut.Dispose(); } catch { }
                        try { oldReader?.Dispose(); } catch { }
                    });
                }
                else
                {
                    try { oldWaveOut.Stop(); } catch { }
                    try { oldWaveOut.Dispose(); } catch { }
                    try { oldReader?.Dispose(); } catch { }
                }
            }
            else
            {
                oldReader?.Dispose();
            }
        }

        public void Stop()
        {
            _pauseGeneration++;
            _isPausePending = false;
            _positionTimer.Stop();

            if (_waveOut != null)
            {
                _waveOut.PlaybackStopped -= OnPlaybackStopped;
                _waveOut.Stop();
                _waveOut.Dispose();
                _waveOut = null;
            }

            if (_audioReader != null)
            {
                _audioReader.Dispose();
                _audioReader = null;
            }

            _speedProvider = null;
            _replayGainProvider = null;
            _eqProvider = null;
            _volumeProvider = null;
        }

        private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
        {
            _positionTimer.Stop();

            // Ignore events from disposed/old WaveOut instances or during track transitions
            if (_isChangingTrack || sender != _waveOut) return;

            bool reachedEof = _volumeProvider?.EofReached == true;
            bool nearEnd = _audioReader != null && (_audioReader.TotalTime - _audioReader.CurrentTime).TotalSeconds < 5.0;

            if (reachedEof || nearEnd)
            {
                PlaybackFinished?.Invoke(this, EventArgs.Empty);
            }
        }

        private void OnPositionTimerElapsed(object sender, ElapsedEventArgs e)
        {
            if (IsPlaying && _audioReader != null)
            {
                // Fire with the accurate hardware position, not the buffered reader position
                PositionChanged?.Invoke(this, Position);
            }
        }

        public void Dispose()
        {
            Stop();
            _positionTimer?.Dispose();
        }
    }

    public class SpeedControlSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private double _playbackSpeed = 1.0;
        private readonly float[] _sourceBuffer;
        private int _sourceBufferLength;
        private double _currentSourceIndex = 0.0;

        public SpeedControlSampleProvider(ISampleProvider source)
        {
            _source = source;
            // 2 seconds buffer based on sample rate and channels
            _sourceBuffer = new float[source.WaveFormat.SampleRate * source.WaveFormat.Channels * 2];
        }

        public bool EofReached { get; private set; }

        public void ResetEof()
        {
            EofReached = false;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public double Speed
        {
            get => _playbackSpeed;
            set
            {
                if (value >= 0.5 && value <= 2.0)
                {
                    _playbackSpeed = value;
                }
            }
        }

        public void Reset()
        {
            _sourceBufferLength = 0;
            _currentSourceIndex = 0.0;
        }

        public double BufferDelaySeconds
        {
            get
            {
                int channels = _source.WaveFormat.Channels;
                int sampleRate = _source.WaveFormat.SampleRate;
                if (sampleRate <= 0 || channels <= 0) return 0.0;
                double remainingSamples = _sourceBufferLength - (_currentSourceIndex * channels);
                return Math.Max(0.0, remainingSamples / (sampleRate * channels));
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int channels = _source.WaveFormat.Channels;
            int framesNeeded = count / channels;
            int framesWritten = 0;

            while (framesWritten < framesNeeded)
            {
                int frameIndexNeeded = (int)Math.Floor(_currentSourceIndex);
                int sampleIndexNeeded = (frameIndexNeeded + 1) * channels;

                if (sampleIndexNeeded >= _sourceBufferLength)
                {
                    int unreadStartSample = frameIndexNeeded * channels;
                    int remainingSamples = _sourceBufferLength - unreadStartSample;
                    if (remainingSamples > 0 && unreadStartSample > 0)
                    {
                        Array.Copy(_sourceBuffer, unreadStartSample, _sourceBuffer, 0, remainingSamples);
                        _sourceBufferLength = remainingSamples;
                    }
                    else if (unreadStartSample >= _sourceBufferLength)
                    {
                        _sourceBufferLength = 0;
                    }

                    _currentSourceIndex -= frameIndexNeeded;

                    int readSpace = _sourceBuffer.Length - _sourceBufferLength;
                    int read = _source.Read(_sourceBuffer, _sourceBufferLength, readSpace);
                    if (read == 0 && _sourceBufferLength == 0)
                    {
                        break; // EOF
                    }
                    _sourceBufferLength += read;

                    frameIndexNeeded = (int)Math.Floor(_currentSourceIndex);
                    sampleIndexNeeded = (frameIndexNeeded + 1) * channels;

                    if (sampleIndexNeeded >= _sourceBufferLength)
                    {
                        break; // EOF
                    }
                }

                int index = (int)Math.Floor(_currentSourceIndex);
                double fraction = _currentSourceIndex - index;

                for (int ch = 0; ch < channels; ch++)
                {
                    float s1 = _sourceBuffer[index * channels + ch];
                    float s2 = _sourceBuffer[(index + 1) * channels + ch];
                    buffer[offset + framesWritten * channels + ch] = (float)(s1 + (s2 - s1) * fraction);
                }

                framesWritten++;
                _currentSourceIndex += _playbackSpeed;
            }

            return framesWritten * channels;
        }
    }

    public class EqualizerSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly BiQuadFilter[,] _filters; // [bandCount, channelCount]
        private readonly int _bands;
        private readonly int _channels;
        private readonly float[] _gains = new float[10];
        private bool _enabled;

        public EqualizerSampleProvider(ISampleProvider source)
        {
            _source = source;
            _channels = source.WaveFormat.Channels;
            _bands = 10;
            _filters = new BiQuadFilter[_bands, _channels];
            
            UpdateFilters();
        }

        public bool EofReached { get; private set; }

        public void ResetEof()
        {
            EofReached = false;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public bool Enabled
        {
            get => _enabled;
            set
            {
                _enabled = value;
                UpdateFilters();
            }
        }

        public void SetGain(int bandIndex, float gainDb)
        {
            if (bandIndex >= 0 && bandIndex < 10)
            {
                _gains[bandIndex] = gainDb;
                UpdateFilters();
            }
        }

        private void UpdateFilters()
        {
            double[] frequencies = { 62.5, 110, 250, 370, 650, 1200, 2130, 4550, 6850, 16000 };
            double q = 1.0;

            for (int band = 0; band < _bands; band++)
            {
                float gain = _enabled ? _gains[band] : 0.0f;
                double freq = frequencies[band];

                for (int channel = 0; channel < _channels; channel++)
                {
                    if (band == 0)
                    {
                        _filters[band, channel] = BiQuadFilter.LowShelf((float)_source.WaveFormat.SampleRate, (float)freq, (float)q, gain);
                    }
                    else if (band == _bands - 1)
                    {
                        _filters[band, channel] = BiQuadFilter.HighShelf((float)_source.WaveFormat.SampleRate, (float)freq, (float)q, gain);
                    }
                    else
                    {
                        _filters[band, channel] = BiQuadFilter.PeakingEQ((float)_source.WaveFormat.SampleRate, (float)freq, (float)q, gain);
                    }
                }
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int samplesRead = _source.Read(buffer, offset, count);
            if (!_enabled) return samplesRead;

            for (int i = 0; i < samplesRead; i++)
            {
                int channel = (offset + i) % _channels;
                float sample = buffer[offset + i];

                for (int band = 0; band < _bands; band++)
                {
                    var filter = _filters[band, channel];
                    if (filter != null)
                    {
                        sample = filter.Transform(sample);
                    }
                }

                buffer[offset + i] = sample;
            }

            return samplesRead;
        }
    }

    public class ReplayGainSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        public float Gain { get; set; }

        public ReplayGainSampleProvider(ISampleProvider source, float gain)
        {
            _source = source;
            Gain = gain;
        }

        public bool EofReached { get; private set; }

        public void ResetEof()
        {
            EofReached = false;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            int read = _source.Read(buffer, offset, count);
            float g = Gain;
            if (MathF.Abs(g - 1.0f) > 0.0001f)
            {
                for (int i = 0; i < read; i++)
                {
                    buffer[offset + i] *= g;
                }
            }
            return read;
        }
    }

    /// <summary>
    /// Applies a soft-knee output limiter after EQ, 30ms smoothed volume/mute gain,
    /// and 80ms anti-pop fade-in/fade-out envelopes.
    /// </summary>
    public class VolumeAndLimiterSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private readonly int _sampleRate;
        private readonly object _lock = new object();

        private float _currentUserGain;
        private float _targetUserGain;
        private float _userGainStep;

        private float _fadeGain = 1.0f;
        private float _fadeTarget = 1.0f;
        private float _fadeStep = 0.0f;

        public VolumeAndLimiterSampleProvider(ISampleProvider source, float initialUserGain)
        {
            _source = source;
            _channels = Math.Max(1, source.WaveFormat.Channels);
            _sampleRate = Math.Max(8000, source.WaveFormat.SampleRate);
            _currentUserGain = Math.Clamp(initialUserGain, 0f, 1f);
            _targetUserGain = _currentUserGain;
        }

        public bool EofReached { get; private set; }

        public void ResetEof()
        {
            EofReached = false;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public void SetTargetUserGain(float targetGain)
        {
            lock (_lock)
            {
                _targetUserGain = Math.Clamp(targetGain, 0f, 1f);
                int rampFrames = Math.Max(1, (int)(_sampleRate * 0.030)); // 30ms ramp
                _userGainStep = (_targetUserGain - _currentUserGain) / rampFrames;
            }
        }

        public void BeginFadeIn(int durationMs)
        {
            lock (_lock)
            {
                int frames = Math.Max(1, (_sampleRate * durationMs) / 1000);
                _fadeGain = 0f;
                _fadeTarget = 1f;
                _fadeStep = 1f / frames;
            }
        }

        public void BeginFadeOut(int durationMs)
        {
            lock (_lock)
            {
                int frames = Math.Max(1, (_sampleRate * durationMs) / 1000);
                _fadeTarget = 0f;
                _fadeStep = -Math.Max(0.0001f, _fadeGain) / frames;
            }
        }

        public static float SoftLimit(float x)
        {
            float ax = MathF.Abs(x);
            if (ax <= 0.85f) return x;
            float excess = ax - 0.85f;
            float limited = 0.85f + 0.15f * (excess / (excess + 0.15f));
            return x >= 0f ? limited : -limited;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int samplesRead = _source.Read(buffer, offset, count);
            if (samplesRead <= 0)
            {
                EofReached = true;
                return samplesRead;
            }

            float userGain;
            float targetUserGain;
            float userStep;
            float fadeGain;
            float fadeTarget;
            float fadeStep;

            lock (_lock)
            {
                userGain = _currentUserGain;
                targetUserGain = _targetUserGain;
                userStep = _userGainStep;
                fadeGain = _fadeGain;
                fadeTarget = _fadeTarget;
                fadeStep = _fadeStep;
            }

            int frames = samplesRead / _channels;
            for (int f = 0; f < frames; f++)
            {
                if (userGain != targetUserGain)
                {
                    userGain += userStep;
                    if ((userStep >= 0 && userGain >= targetUserGain) || (userStep < 0 && userGain <= targetUserGain))
                    {
                        userGain = targetUserGain;
                    }
                }

                if (fadeGain != fadeTarget)
                {
                    fadeGain += fadeStep;
                    if ((fadeStep >= 0 && fadeGain >= fadeTarget) || (fadeStep < 0 && fadeGain <= fadeTarget))
                    {
                        fadeGain = fadeTarget;
                    }
                }

                float totalGain = userGain * fadeGain;
                int baseIdx = offset + f * _channels;
                for (int c = 0; c < _channels; c++)
                {
                    float limited = SoftLimit(buffer[baseIdx + c]);
                    buffer[baseIdx + c] = limited * totalGain;
                }
            }

            lock (_lock)
            {
                _currentUserGain = userGain;
                _fadeGain = fadeGain;
            }

            return samplesRead;
        }
    }
}
