using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.Dsp;

namespace AmberolWpf.Services
{
    public sealed class TrackTransitionedEventArgs : EventArgs
    {
        public string FilePath { get; }
        public TrackTransitionedEventArgs(string filePath) => FilePath = filePath;
    }

    public class AudioEngine : IDisposable
    {
        public const double VolumeExponent = 2.0;

        private WaveOutEvent? _waveOut;
        private GaplessMixerSampleProvider? _mixer;
        private VolumeAndLimiterSampleProvider? _volumeProvider;
        private WaveFormat? _outputFormat;

        private float _volume = 1.0f; // Perceptual slider position 0..1
        private bool _muted = false;
        private double _speed = 1.0;
        private bool _eqEnabled = false;
        private float[] _eqGains = new float[10];
        private ReplayGainMode _replayGainMode = ReplayGainMode.Track;
        private bool _gaplessEnabled = true;
        private double _crossfadeSeconds = 0.0;

        private int _pauseGeneration = 0;
        private volatile bool _isPausePending = false;
        private System.Timers.Timer _positionTimer;

        // Background preloading state for gapless/crossfade.
        private readonly object _preloadLock = new object();
        private CancellationTokenSource? _preloadCts;
        private string? _pendingNextPath;

        // Tracks exact playback position from hardware output bytes
        private readonly object _positionLock = new object();
        private TimeSpan _positionAtSeek = TimeSpan.Zero;
        private long _waveOutBytesAtSeek = 0;

        public event EventHandler? PlaybackFinished;
        public event EventHandler<TrackTransitionedEventArgs>? TrackTransitioned;
        public event EventHandler<TimeSpan>? PositionChanged;

        private readonly record struct ChainSettings(
            double Speed,
            ReplayGainMode ReplayGainMode,
            bool EqEnabled,
            float[] EqGains);

        private static AudioEngine _instance;
        public static AudioEngine Instance => _instance ??= new AudioEngine();

        private AudioEngine()
        {
            _positionTimer = new System.Timers.Timer(100); // 10 ticks per second
            _positionTimer.Elapsed += OnPositionTimerElapsed;
        }

        public bool IsPlaying => _waveOut?.PlaybackState == PlaybackState.Playing && !_isPausePending;

        public string? CurrentFilePath => _mixer?.CurrentFilePath;

        public bool GaplessEnabled
        {
            get => _gaplessEnabled;
            set
            {
                _gaplessEnabled = value;
                if (_mixer != null) _mixer.GaplessEnabled = value;
            }
        }

        public double CrossfadeSeconds
        {
            get => _crossfadeSeconds;
            set
            {
                _crossfadeSeconds = Math.Clamp(value, 0.0, 12.0);
                if (_mixer != null) _mixer.CrossfadeSeconds = _crossfadeSeconds;
            }
        }

        public TimeSpan Position
        {
            get
            {
                var mixer = _mixer;
                if (mixer == null) return TimeSpan.Zero;
                if (_waveOut == null) return mixer.CurrentPosition;
                try
                {
                    // GetPosition() returns actual bytes rendered by hardware — no buffer lag.
                    long currentBytes = _waveOut.GetPosition();
                    long deltaBytes;
                    TimeSpan basePos;
                    lock (_positionLock)
                    {
                        deltaBytes = Math.Max(0, currentBytes - _waveOutBytesAtSeek);
                        basePos = _positionAtSeek;
                    }
                    var fmt = mixer.WaveFormat;
                    if (fmt.AverageBytesPerSecond <= 0) return mixer.CurrentPosition;
                    var pos = basePos + TimeSpan.FromSeconds(deltaBytes / (double)fmt.AverageBytesPerSecond);
                    var total = mixer.CurrentDuration;
                    return pos > total ? total : pos;
                }
                catch
                {
                    return mixer.CurrentPosition;
                }
            }
            set
            {
                var mixer = _mixer;
                if (mixer != null)
                {
                    mixer.Seek(value);
                    _volumeProvider?.ResetEof();
                    lock (_positionLock)
                    {
                        _positionAtSeek = value;
                        if (_waveOut != null)
                        {
                            try { _waveOutBytesAtSeek = _waveOut.GetPosition(); } catch { _waveOutBytesAtSeek = 0; }
                        }
                    }
                }
            }
        }

        public TimeSpan Duration => _mixer?.CurrentDuration ?? TimeSpan.Zero;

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
                _mixer?.SetSpeed(_speed);
            }
        }

        public ReplayGainMode ReplayGainMode
        {
            get => _replayGainMode;
            set
            {
                _replayGainMode = value;
                _mixer?.SetReplayGainMode(_replayGainMode);
            }
        }

        public bool EqEnabled
        {
            get => _eqEnabled;
            set
            {
                _eqEnabled = value;
                _mixer?.SetEq(_eqEnabled, _eqGains);
            }
        }

        public float[] EqGains
        {
            get => _eqGains;
            set
            {
                if (value != null && value.Length == 10)
                {
                    _eqGains = (float[])value.Clone();
                    _mixer?.SetEq(_eqEnabled, _eqGains);
                }
            }
        }

        private ChainSettings SnapshotSettings() =>
            new ChainSettings(_speed, _replayGainMode, _eqEnabled, (float[])_eqGains.Clone());

        private static void ApplySettingsToChain(AudioTrackChain chain, ChainSettings settings)
        {
            chain.Speed.Speed = settings.Speed;
            chain.ReplayGain.Gain = ReplayGainService.ComputeLinearGain(chain.FilePath, settings.ReplayGainMode);
            chain.Eq.Enabled = settings.EqEnabled;
            for (int i = 0; i < 10; i++)
            {
                chain.Eq.SetGain(i, settings.EqGains[i]);
            }
        }

        private AudioTrackChain BuildChain(AudioFileReaderWrapper reader, string filePath, WaveFormat outputFormat, ChainSettings settings)
        {
            ISampleProvider chain = reader;
            if (reader.WaveFormat.Channels != outputFormat.Channels)
            {
                chain = new ChannelFormatSampleProvider(chain, outputFormat.Channels);
            }
            if (chain.WaveFormat.SampleRate != outputFormat.SampleRate)
            {
                chain = new WdlResamplingSampleProvider(chain, outputFormat.SampleRate);
            }

            var speedProvider = new SpeedControlSampleProvider(chain)
            {
                Speed = settings.Speed
            };

            float rgGain = ReplayGainService.ComputeLinearGain(filePath, settings.ReplayGainMode);
            var replayGainProvider = new ReplayGainSampleProvider(speedProvider, rgGain);
            var eqProvider = new EqualizerSampleProvider(replayGainProvider)
            {
                Enabled = settings.EqEnabled
            };
            for (int i = 0; i < 10; i++)
            {
                eqProvider.SetGain(i, settings.EqGains[i]);
            }

            return new AudioTrackChain
            {
                FilePath = filePath,
                Reader = reader,
                Speed = speedProvider,
                ReplayGain = replayGainProvider,
                Eq = eqProvider
            };
        }

        private AudioTrackChain CreateChain(string filePath, WaveFormat outputFormat, ChainSettings settings)
        {
            var reader = new AudioFileReaderWrapper(filePath)
            {
                Volume = 1.0f
            };
            try
            {
                return BuildChain(reader, filePath, outputFormat, settings);
            }
            catch
            {
                try { reader.Dispose(); } catch { }
                throw;
            }
        }

        public void PlayTrack(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                throw new FileNotFoundException("Audio file not found", filePath);
            }

            _pauseGeneration++;
            _isPausePending = false;
            CancelPendingPreload();
            FadeOutAndDisposeCurrent();

            AudioFileReaderWrapper? primaryReader = null;
            GaplessMixerSampleProvider? mixer = null;
            try
            {
                primaryReader = new AudioFileReaderWrapper(filePath)
                {
                    Volume = 1.0f
                };
                var outputFormat = WaveFormat.CreateIeeeFloatWaveFormat(primaryReader.WaveFormat.SampleRate, 2);
                var chain = BuildChain(primaryReader, filePath, outputFormat, SnapshotSettings());

                mixer = new GaplessMixerSampleProvider(outputFormat, chain)
                {
                    GaplessEnabled = _gaplessEnabled,
                    CrossfadeSeconds = _crossfadeSeconds
                };
                _outputFormat = outputFormat;
                _mixer = mixer;
                mixer.TrackTransitioned += OnMixerTrackTransitioned;

                // Soft limiter + 30ms smoothed volume + 80ms anti-pop fade-in
                _volumeProvider = new VolumeAndLimiterSampleProvider(mixer, EffectiveLinearGain);
                _volumeProvider.BeginFadeIn(80);

                _waveOut = new WaveOutEvent();
                _waveOut.Init(_volumeProvider);
                _waveOut.PlaybackStopped += OnPlaybackStopped;
                _waveOut.Play();

                lock (_positionLock)
                {
                    _positionAtSeek = TimeSpan.Zero;
                    _waveOutBytesAtSeek = 0;
                }

                _positionTimer.Start();
            }
            catch (Exception ex)
            {
                try { mixer?.Dispose(); } catch { }
                try { primaryReader?.Dispose(); } catch { }
                Stop();
                throw new Exception("Failed to play track: " + ex.Message, ex);
            }
        }

        private void CancelPendingPreload()
        {
            lock (_preloadLock)
            {
                CancelPendingPreloadLocked();
            }
        }

        private void CancelPendingPreloadLocked()
        {
            _preloadCts?.Cancel();
            _preloadCts = null;
            _pendingNextPath = null;
        }

        /// <summary>
        /// Starts preloading the next track in the background so the engine can
        /// transition gaplessly or crossfade into it without reopening the device.
        /// Pass null to clear the preloaded track.
        /// </summary>
        public bool SetNextTrack(string? filePath)
        {
            var mixer = _mixer;
            var outputFormat = _outputFormat;
            if (mixer == null || outputFormat == null)
            {
                CancelPendingPreload();
                return false;
            }

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                lock (_preloadLock)
                {
                    CancelPendingPreloadLocked();
                    if (ReferenceEquals(_mixer, mixer)) mixer.SetNext(null);
                }
                return false;
            }

            CancellationTokenSource cts;
            lock (_preloadLock)
            {
                if (string.Equals(mixer.NextFilePath, filePath, StringComparison.OrdinalIgnoreCase))
                {
                    CancelPendingPreloadLocked();
                    return true;
                }

                if (_preloadCts != null &&
                    string.Equals(_pendingNextPath, filePath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                CancelPendingPreloadLocked();
                // Drop any previously preloaded track immediately. Otherwise a short
                // current track could transition into the stale next track before the
                // new background preload completes.
                if (ReferenceEquals(_mixer, mixer))
                {
                    mixer.SetNext(null);
                }
                cts = new CancellationTokenSource();
                _preloadCts = cts;
                _pendingNextPath = filePath;
            }

            var token = cts.Token;
            var settings = SnapshotSettings();
            _ = Task.Run(() =>
            {
                AudioTrackChain? chain = null;
                try
                {
                    if (token.IsCancellationRequested) return;

                    chain = CreateChain(filePath, outputFormat, settings);
                    if (token.IsCancellationRequested) return;

                    lock (_preloadLock)
                    {
                        if (!ReferenceEquals(_preloadCts, cts) ||
                            token.IsCancellationRequested ||
                            !string.Equals(_pendingNextPath, filePath, StringComparison.OrdinalIgnoreCase) ||
                            !ReferenceEquals(_mixer, mixer))
                        {
                            return;
                        }

                        _preloadCts = null;
                        _pendingNextPath = null;

                        // Pick up any speed / EQ / ReplayGain change made while decoding.
                        ApplySettingsToChain(chain, SnapshotSettings());
                        mixer.SetNext(chain);
                        chain = null;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to preload next track '{filePath}': {ex.Message}");
                    lock (_preloadLock)
                    {
                        if (ReferenceEquals(_preloadCts, cts))
                        {
                            _preloadCts = null;
                            _pendingNextPath = null;
                            if (ReferenceEquals(_mixer, mixer)) mixer.SetNext(null);
                        }
                    }
                }
                finally
                {
                    try { chain?.Dispose(); } catch { }
                }
            });

            return true;
        }

        private void OnMixerTrackTransitioned(object? sender, TrackTransitionedEventArgs e)
        {
            if (!ReferenceEquals(sender, _mixer)) return;

            lock (_positionLock)
            {
                _positionAtSeek = TimeSpan.Zero;
                try { _waveOutBytesAtSeek = _waveOut?.GetPosition() ?? 0; }
                catch { _waveOutBytesAtSeek = 0; }
            }
            try { _volumeProvider?.ResetEof(); } catch { }
            TrackTransitioned?.Invoke(this, e);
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
            var oldMixer = _mixer;
            var oldVol = _volumeProvider;

            _waveOut = null;
            _mixer = null;
            _volumeProvider = null;
            _outputFormat = null;

            if (oldMixer != null)
            {
                oldMixer.TrackTransitioned -= OnMixerTrackTransitioned;
            }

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
                        try { oldMixer?.Dispose(); } catch { }
                    });
                }
                else
                {
                    try { oldWaveOut.Stop(); } catch { }
                    try { oldWaveOut.Dispose(); } catch { }
                    try { oldMixer?.Dispose(); } catch { }
                }
            }
            else
            {
                try { oldMixer?.Dispose(); } catch { }
            }
        }

        public void Stop()
        {
            _pauseGeneration++;
            _isPausePending = false;
            CancelPendingPreload();
            _positionTimer.Stop();

            var oldWaveOut = _waveOut;
            var oldMixer = _mixer;
            _waveOut = null;
            _mixer = null;
            _volumeProvider = null;
            _outputFormat = null;

            if (oldWaveOut != null)
            {
                oldWaveOut.PlaybackStopped -= OnPlaybackStopped;
                try { oldWaveOut.Stop(); } catch { }
                try { oldWaveOut.Dispose(); } catch { }
            }

            if (oldMixer != null)
            {
                oldMixer.TrackTransitioned -= OnMixerTrackTransitioned;
                try { oldMixer.Dispose(); } catch { }
            }

            lock (_positionLock)
            {
                _positionAtSeek = TimeSpan.Zero;
                _waveOutBytesAtSeek = 0;
            }
        }

        private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
        {
            // Ignore events from disposed/old WaveOut instances before touching
            // state belonging to the current output.
            if (!ReferenceEquals(sender, _waveOut)) return;

            _positionTimer.Stop();

            bool reachedEof = _volumeProvider?.EofReached == true;
            bool atEnd = false;
            bool nearEnd = false;
            if (!reachedEof)
            {
                try { atEnd = _mixer?.IsAtEnd == true; } catch { }
            }
            try { nearEnd = _mixer?.IsNearEnd(1.5) == true; } catch { }

            if (e.Exception != null)
            {
                System.Diagnostics.Debug.WriteLine("Playback stopped with error: " + e.Exception.Message);
                // Decoders sometimes throw while reporting the final frames of a file.
                // Treat that as a normal track end so the queue can advance, but do not
                // auto-advance on mid-track/device errors.
                if (reachedEof || atEnd || nearEnd)
                {
                    PlaybackFinished?.Invoke(this, EventArgs.Empty);
                }
                return;
            }

            if (reachedEof || atEnd || nearEnd)
            {
                PlaybackFinished?.Invoke(this, EventArgs.Empty);
            }
        }

        private void OnPositionTimerElapsed(object sender, ElapsedEventArgs e)
        {
            if (IsPlaying && _mixer != null)
            {
                try
                {
                    // Fire with the accurate hardware position, not the buffered reader position
                    PositionChanged?.Invoke(this, Position);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            Stop();
            _positionTimer?.Dispose();
        }
    }

    public sealed class AudioTrackChain : IDisposable
    {
        private int _disposed;
        public string FilePath { get; init; } = "";
        public AudioFileReaderWrapper Reader { get; init; } = null!;
        public SpeedControlSampleProvider Speed { get; init; } = null!;
        public ReplayGainSampleProvider ReplayGain { get; init; } = null!;
        public EqualizerSampleProvider Eq { get; init; } = null!;

        public ISampleProvider Output => Eq;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Reader.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Converts any channel layout to the requested channel count so that all
    /// tracks in the playback chain share one output format and can be mixed.
    /// </summary>
    public class ChannelFormatSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _sourceChannels;
        private readonly int _targetChannels;
        private float[] _temp = Array.Empty<float>();

        public ChannelFormatSampleProvider(ISampleProvider source, int targetChannels)
        {
            _source = source;
            _sourceChannels = Math.Max(1, source.WaveFormat.Channels);
            _targetChannels = Math.Max(1, targetChannels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, _targetChannels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            if (_sourceChannels == _targetChannels) return _source.Read(buffer, offset, count);

            int framesRequested = count / _targetChannels;
            if (framesRequested <= 0) return 0;
            int sourceSamplesRequested = framesRequested * _sourceChannels;
            if (_temp.Length < sourceSamplesRequested)
            {
                _temp = new float[sourceSamplesRequested];
            }

            int read = _source.Read(_temp, 0, sourceSamplesRequested);
            if (read <= 0) return 0;

            int frames = read / _sourceChannels;
            for (int f = 0; f < frames; f++)
            {
                int srcBase = f * _sourceChannels;
                int dstBase = offset + f * _targetChannels;
                if (_sourceChannels == 1)
                {
                    float sample = _temp[srcBase];
                    for (int c = 0; c < _targetChannels; c++)
                    {
                        buffer[dstBase + c] = sample;
                    }
                }
                else if (_targetChannels == 1)
                {
                    float sum = 0f;
                    for (int c = 0; c < _sourceChannels; c++)
                    {
                        sum += _temp[srcBase + c];
                    }
                    buffer[dstBase] = sum / _sourceChannels;
                }
                else
                {
                    for (int c = 0; c < _targetChannels; c++)
                    {
                        buffer[dstBase + c] = c < _sourceChannels ? _temp[srcBase + c] : 0f;
                    }
                }
            }

            return frames * _targetChannels;
        }
    }

    /// <summary>
    /// Single-device playback mixer that supports gapless transitions and
    /// equal-power crossfades between the current and preloaded next track.
    /// </summary>
    public sealed class GaplessMixerSampleProvider : ISampleProvider, IDisposable
    {
        private readonly WaveFormat _format;
        private readonly int _channels;
        private readonly int _sampleRate;
        private readonly object _sync = new object();

        private AudioTrackChain? _current;
        private AudioTrackChain? _previous;
        private AudioTrackChain? _next;

        private bool _gaplessEnabled = true;
        private double _crossfadeSeconds = 0.0;
        private bool _isFading = false;
        private bool _currentFadeIn = false;
        private long _fadeFramesTotal = 0;
        private long _fadeFramesDone = 0;
        private float[] _mixBuffer = Array.Empty<float>();
        private bool _disposed = false;

        public event EventHandler<TrackTransitionedEventArgs>? TrackTransitioned;

        public GaplessMixerSampleProvider(WaveFormat format, AudioTrackChain primary)
        {
            _format = format;
            _channels = Math.Max(1, format.Channels);
            _sampleRate = Math.Max(8000, format.SampleRate);
            _current = primary;
        }

        public WaveFormat WaveFormat => _format;

        public string CurrentFilePath
        {
            get { lock (_sync) return _current?.FilePath ?? ""; }
        }

        public bool GaplessEnabled
        {
            get { lock (_sync) return _gaplessEnabled; }
            set { lock (_sync) _gaplessEnabled = value; }
        }

        public double CrossfadeSeconds
        {
            get { lock (_sync) return _crossfadeSeconds; }
            set { lock (_sync) _crossfadeSeconds = Math.Clamp(value, 0.0, 12.0); }
        }

        public string? NextFilePath
        {
            get { lock (_sync) return _next?.FilePath; }
        }

        public TimeSpan CurrentDuration
        {
            get
            {
                lock (_sync)
                {
                    try { return _current?.Reader.TotalTime ?? TimeSpan.Zero; }
                    catch { return TimeSpan.Zero; }
                }
            }
        }

        public TimeSpan CurrentPosition
        {
            get
            {
                lock (_sync)
                {
                    try { return _current?.Reader.CurrentTime ?? TimeSpan.Zero; }
                    catch { return TimeSpan.Zero; }
                }
            }
        }

        public bool IsAtEnd
        {
            get
            {
                lock (_sync)
                {
                    if (_current == null) return true;
                    if (_next != null && (_gaplessEnabled || _crossfadeSeconds > 0)) return false;
                    return RemainingOutputSeconds(_current) <= 0.05;
                }
            }
        }

        /// <summary>
        /// True when the active track is within <paramref name="toleranceSeconds"/> of its end,
        /// even if a next track is preloaded. Used to recover from decoder errors near EOF.
        /// </summary>
        public bool IsNearEnd(double toleranceSeconds = 1.5)
        {
            lock (_sync)
            {
                if (_current == null) return true;
                return RemainingOutputSeconds(_current) <= Math.Max(0.05, toleranceSeconds);
            }
        }

        public void SetNext(AudioTrackChain? chain)
        {
            AudioTrackChain? toDispose = null;
            lock (_sync)
            {
                if (_disposed)
                {
                    toDispose = chain;
                }
                else if (chain != null && _next != null &&
                    string.Equals(_next.FilePath, chain.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    // Same track is already preloaded.
                    toDispose = chain;
                }
                else
                {
                    toDispose = _next;
                    _next = chain;
                }
            }
            try { toDispose?.Dispose(); } catch { }
        }

        public void SetSpeed(double speed)
        {
            lock (_sync)
            {
                if (_current != null) _current.Speed.Speed = speed;
                if (_previous != null) _previous.Speed.Speed = speed;
                if (_next != null) _next.Speed.Speed = speed;
            }
        }

        public void SetReplayGainMode(ReplayGainMode mode)
        {
            lock (_sync)
            {
                ApplyReplayGain(_current, mode);
                ApplyReplayGain(_previous, mode);
                ApplyReplayGain(_next, mode);
            }
        }

        private static void ApplyReplayGain(AudioTrackChain? chain, ReplayGainMode mode)
        {
            if (chain == null) return;
            try
            {
                chain.ReplayGain.Gain = ReplayGainService.ComputeLinearGain(chain.FilePath, mode);
            }
            catch { }
        }

        public void SetEq(bool enabled, float[] gains)
        {
            lock (_sync)
            {
                ApplyEq(_current, enabled, gains);
                ApplyEq(_previous, enabled, gains);
                ApplyEq(_next, enabled, gains);
            }
        }

        private static void ApplyEq(AudioTrackChain? chain, bool enabled, float[] gains)
        {
            if (chain == null) return;
            chain.Eq.Enabled = enabled;
            for (int i = 0; i < 10 && i < gains.Length; i++)
            {
                chain.Eq.SetGain(i, gains[i]);
            }
        }

        public void Seek(TimeSpan position)
        {
            AudioTrackChain? disposePrev = null;
            lock (_sync)
            {
                if (_current == null) return;
                try { _current.Reader.CurrentTime = position; } catch { }
                _current.Speed.Reset(position.TotalSeconds);
                if (_isFading)
                {
                    _isFading = false;
                    _currentFadeIn = false;
                    _fadeFramesTotal = 0;
                    _fadeFramesDone = 0;
                    disposePrev = _previous;
                    _previous = null;
                }
            }
            try { disposePrev?.Dispose(); } catch { }
        }

        private double RemainingOutputSeconds(AudioTrackChain chain)
        {
            try
            {
                double total = chain.Reader.TotalTime.TotalSeconds;
                double consumed = chain.Speed.ConsumedSourceSeconds;
                double remainingSource = Math.Max(0.0, total - consumed);
                double speed = Math.Max(0.1, chain.Speed.Speed);
                return remainingSource / speed;
            }
            catch
            {
                return 0.0;
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            if (count <= 0) return 0;

            AudioTrackChain? toDispose = null;
            int result = 0;

            string? transitionedFilePath = null;

            lock (_sync)
            {
                if (_disposed || _current == null) return 0;

                // Trigger a crossfade when the current track enters its final N seconds.
                if (!_isFading && _next != null && _crossfadeSeconds > 0 &&
                    RemainingOutputSeconds(_current) <= _crossfadeSeconds)
                {
                    transitionedFilePath = _next.FilePath;
                    StartCrossfadeLocked();
                }

                int read = _current.Output.Read(buffer, offset, count);

                if (read == 0)
                {
                    // Current track ended: promote the preloaded next track seamlessly.
                    if (TryPromoteNextLocked())
                    {
                        transitionedFilePath = _current!.FilePath;
                        read = _current.Output.Read(buffer, offset, count);
                    }

                    if (read == 0)
                    {
                        result = 0;
                        // Nothing to mix; fall through to dispose/event handling below.
                    }
                }

                if (_isFading && _previous != null && read > 0)
                {
                    if (_mixBuffer.Length < read)
                    {
                        _mixBuffer = new float[read];
                    }

                    int prevRead = 0;
                    try { prevRead = _previous.Output.Read(_mixBuffer, 0, read); }
                    catch { prevRead = 0; }

                    int frames = read / _channels;
                    bool currentFadeIn = _currentFadeIn;
                    for (int f = 0; f < frames; f++)
                    {
                        double t = _fadeFramesTotal <= 0
                            ? 1.0
                            : Math.Clamp((double)(_fadeFramesDone + f) / _fadeFramesTotal, 0.0, 1.0);
                        float curGain = currentFadeIn ? (float)Math.Sin(t * Math.PI * 0.5) : 1f;
                        float prevGain = (float)Math.Cos(t * Math.PI * 0.5);

                        int dstBase = offset + f * _channels;
                        int srcBase = f * _channels;
                        for (int c = 0; c < _channels; c++)
                        {
                            float prevSample = (srcBase + c) < prevRead ? _mixBuffer[srcBase + c] : 0f;
                            buffer[dstBase + c] = buffer[dstBase + c] * curGain + prevSample * prevGain;
                        }
                    }

                    _fadeFramesDone += frames;
                    if (_fadeFramesDone >= _fadeFramesTotal)
                    {
                        _isFading = false;
                        _currentFadeIn = false;
                        _fadeFramesTotal = 0;
                        _fadeFramesDone = 0;
                        toDispose = _previous;
                        _previous = null;
                    }
                }

                result = read;
            }

            try { toDispose?.Dispose(); } catch { }
            if (transitionedFilePath != null)
            {
                try { TrackTransitioned?.Invoke(this, new TrackTransitionedEventArgs(transitionedFilePath)); } catch { }
            }
            return result;
        }

        private void StartCrossfadeLocked()
        {
            if (_next == null || _current == null) return;
            // Fit the fade inside the time the outgoing track has left so it never
            // ends abruptly partway through a long crossfade.
            double fadeSeconds = Math.Min(_crossfadeSeconds, RemainingOutputSeconds(_current));
            fadeSeconds = Math.Max(0.05, fadeSeconds);
            _previous = _current;
            _current = _next;
            _next = null;
            _currentFadeIn = true;
            _isFading = true;
            _fadeFramesTotal = Math.Max(1, (long)Math.Round(fadeSeconds * _sampleRate));
            _fadeFramesDone = 0;
        }

        private bool TryPromoteNextLocked()
        {
            if (_next == null || _current == null) return false;
            if (!_gaplessEnabled && _crossfadeSeconds <= 0) return false;
            _current = _next;
            _next = null;
            _currentFadeIn = false;
            return true;
        }

        public void Dispose()
        {
            AudioTrackChain? current;
            AudioTrackChain? previous;
            AudioTrackChain? next;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                current = _current;
                previous = _previous;
                next = _next;
                _current = null;
                _previous = null;
                _next = null;
            }
            try { current?.Dispose(); } catch { }
            try { previous?.Dispose(); } catch { }
            try { next?.Dispose(); } catch { }
        }
    }

    public class SpeedControlSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private double _playbackSpeed = 1.0;
        private readonly float[] _sourceBuffer;
        private int _sourceBufferLength;
        private double _currentSourceIndex = 0.0;
        private double _consumedSourceFrames = 0.0;

        public SpeedControlSampleProvider(ISampleProvider source)
        {
            _source = source;
            // 2 seconds buffer based on sample rate and channels
            _sourceBuffer = new float[source.WaveFormat.SampleRate * source.WaveFormat.Channels * 2];
        }

        public bool EofReached { get; private set; }

        /// <summary>
        /// Content time (in seconds at 1x) delivered to the next stage so far.
        /// </summary>
        public double ConsumedSourceSeconds
        {
            get
            {
                int sampleRate = _source.WaveFormat.SampleRate;
                if (sampleRate <= 0) return 0.0;
                return _consumedSourceFrames / sampleRate;
            }
        }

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
            Reset(0.0);
        }

        public void Reset(double sourceSeconds)
        {
            _sourceBufferLength = 0;
            _currentSourceIndex = 0.0;
            _consumedSourceFrames = Math.Max(0.0, sourceSeconds) * _source.WaveFormat.SampleRate;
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
                _consumedSourceFrames += _playbackSpeed;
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
