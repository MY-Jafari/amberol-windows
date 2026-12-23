using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using AmberolWpf.Models;
using AmberolWpf.Services;
using AmberolWpf.Helpers;
using Track = AmberolWpf.Models.Track;

namespace AmberolWpf.Views
{
    public partial class MainWindow : Window
    {
        private List<Track> _queue = new List<Track>();
        private List<Track> _browsedQueue = new List<Track>();
        private int _currentTrackIndex = -1;

        // Waveform computation cancellation
        private CancellationTokenSource? _waveformCts;
        private bool _isScrubbingWaveform;

        // Lyrics tracking
        private List<LrcLine> _lyricsLines = new List<LrcLine>();
        private int _lastActiveLyricIndex = -1;
        private List<TextBlock> _lyricTextBlocks = new List<TextBlock>();

        // UI state
        private bool _isLyricsPaneOpen = false;
        private bool _isQueuePaneOpen = false;
        private bool _isShuffle = false;
        private bool _isRepeat = false;
        private readonly List<int> _shuffleOrder = new();
        private int _shufflePos = -1;
        private List<int>? _pendingShuffleCycle;
        private int _lookaheadNextIndex = -1;
        private bool _gaplessEnabled = true;
        private double _crossfadeSeconds = 0.0;

        // Equalizer gain values (10 bands)
        private Slider[] _eqSliders = new Slider[10];
        private bool _updatingSlidersFromPreset = false;

        private SmtcService? _smtcService;
        private FpsCounter? _fpsCounter;

        private const double ColumnWidth = 400.0;
        private const double DefaultContentHeight = 640.0;
        private const double MinContentHeight = 560.0;
        private const double Win10ShadowMargin = 16.0;

        private readonly bool _useWin11Shell;
        private readonly double _shellPad;
        private int _panelAnimGeneration = 0;
        private bool _coverShowingA = false;
        private bool _backdropShowingA = false;
        private int _coverLoadGeneration = 0;

        private DispatcherTimer? _volumeSaveTimer;
        private DispatcherTimer? _volumeHudTimer;
        private bool _isUpdatingVolumeUi = false;
        private bool _isModalDialogOpen = false;

        // Phase 6: Toasts, session restore, queue search & drag-reorder
        private readonly Queue<(string Message, string? ActionText, Action? Action, int DurationMs)> _toastQueue = new();
        private bool _isToastVisible = false;
        private Action? _currentToastAction;
        private DispatcherTimer? _toastTimer;
        private DispatcherTimer? _sessionSaveTimer;
        private bool _restoredQueueOpen = false;
        private bool _restoredLyricsOpen = false;
        private double _restoredPositionSec = 0;
        private int _skippedMissingFilesCount = 0;
        private List<Track> _filteredQueue = new();
        private string _queueSearchFilter = "";
        private bool _isQueueRefreshing = false;
        private Point _queueDragStartPoint;
        private Track? _draggedQueueTrack;
        private (List<Track> Queue, List<Track> Browsed, int Index, int ActivePlaylistId)? _undoClearSnapshot;
        private bool _suppressPlaylistSelection;
        private bool _isLibraryScanning;
        private bool _isDroppingFiles;
        private int _activeQueuePlaylistId = 9999;

        public MainWindow()
        {
            _useWin11Shell = WindowShellHelper.IsWindows11OrGreater();
            _shellPad = _useWin11Shell ? 0.0 : Win10ShadowMargin;

            this.WindowStyle = WindowStyle.None;
            this.AllowsTransparency = !_useWin11Shell;
            this.Background = _useWin11Shell
                ? new SolidColorBrush(Color.FromRgb(0x12, 0x13, 0x1A))
                : Brushes.Transparent;
            this.ResizeMode = ResizeMode.CanResize;
            this.MinHeight = MinContentHeight + _shellPad * 2;
            this.Height = DefaultContentHeight + _shellPad * 2;
            if (_useWin11Shell)
            {
                this.Width = ColumnWidth;
                this.MinWidth = ColumnWidth;
                this.MaxWidth = ColumnWidth * 3;
            }
            else
            {
                double initialWidth = (ColumnWidth * 3) + _shellPad * 2;
                this.Width = initialWidth;
                this.MinWidth = initialWidth;
                this.MaxWidth = initialWidth;
            }

            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(0, 6, 0, 6),
                GlassFrameThickness = _useWin11Shell ? new Thickness(1) : new Thickness(0),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false
            });

            InitializeComponent();
            if (_useWin11Shell)
            {
                ColQueue.Width = new GridLength(0);
                ColLyrics.Width = new GridLength(0);
                ShellMarginGrid.Margin = new Thickness(0);
                Win10ShadowBorder.Visibility = Visibility.Collapsed;
            }
            else
            {
                ColQueue.Width = new GridLength(ColumnWidth);
                ColLyrics.Width = new GridLength(ColumnWidth);
                QueueColumnBorder.Visibility = Visibility.Hidden;
                LyricsColumnBorder.Visibility = Visibility.Hidden;
                ShellMarginGrid.Margin = new Thickness(_shellPad);
                Win10ShadowBorder.Visibility = Visibility.Visible;
            }

            _fpsCounter = new FpsCounter(this);
            
            // Set Window Icon
            try
            {
                this.Icon = new BitmapImage(new Uri("pack://application:,,,/icon.png"));
            }
            catch { }
            
            // Build Equalizer Sliders dynamically
            BuildEqualizerSliders();

            // Setup audio engine event handlers
            AudioEngine.Instance.PositionChanged += AudioEngine_PositionChanged;
            AudioEngine.Instance.PlaybackFinished += AudioEngine_PlaybackFinished;
            AudioEngine.Instance.TrackTransitioned += AudioEngine_TrackTransitioned;

            // Load saved settings & library session
            RestoreSession();
            InitializePlaylists(refreshBrowsedQueue: false);

            // If the saved sidebar selection differs from the playlist that owned
            // the restored playback queue, show the selected playlist in the queue
            // pane while keeping the restored active queue untouched.
            if (_queue.Count > 0)
            {
                var selectedPlaylist = GetSelectedPlaylist();
                if (selectedPlaylist.Id != _activeQueuePlaylistId)
                {
                    RefreshBrowsedQueueFromPlaylist(selectedPlaylist, refreshUi: true);
                }
                SyncQueueSelectionToCurrent();
            }
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            FlushVolumeSettings();
            SaveSessionState();
            SaveWindowPlacement();
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
            AudioEngine.Instance.PositionChanged -= AudioEngine_PositionChanged;
            AudioEngine.Instance.PlaybackFinished -= AudioEngine_PlaybackFinished;
            AudioEngine.Instance.TrackTransitioned -= AudioEngine_TrackTransitioned;

            _sessionSaveTimer?.Stop();
            _toastTimer?.Stop();
            _volumeSaveTimer?.Stop();
            _volumeHudTimer?.Stop();
            _waveformCts?.Cancel();
            _waveformCts?.Dispose();
            _fpsCounter?.Dispose();
            AudioEngine.Instance.Dispose();
            base.OnClosed(e);
        }

        private void GetVisibleHorizontalSpan(out double visibleLeftOffsetDip, out double visibleWidthDip)
        {
            if (_useWin11Shell)
            {
                visibleLeftOffsetDip = 0.0;
                visibleWidthDip = Math.Max(ColumnWidth, this.Width);
                return;
            }

            double qHidden = ColumnWidth * (1.0 - Math.Clamp(QueueExpandProgress, 0.0, 1.0));
            double lHidden = ColumnWidth * (1.0 - Math.Clamp(LyricsExpandProgress, 0.0, 1.0));
            visibleLeftOffsetDip = _shellPad + qHidden;
            visibleWidthDip = Math.Max(ColumnWidth, (ColumnWidth * 3) - qHidden - lHidden);
        }

        private Rect GetCurrentVisibleScreenRect()
        {
            GetVisibleHorizontalSpan(out double visLeftOffset, out double visWidth);
            double contentHeight = Math.Max(MinContentHeight, this.Height - _shellPad * 2);
            return new Rect(this.Left + visLeftOffset, this.Top + _shellPad, visWidth, contentHeight);
        }

        private double GetPlayerScreenLeft()
        {
            return _useWin11Shell
                ? this.Left + ColQueue.Width.Value
                : this.Left + _shellPad + ColumnWidth;
        }

        private void SaveWindowPlacement()
        {
            try
            {
                var db = Database.Instance;
                Rect bounds = this.WindowState == WindowState.Normal
                    ? new Rect(this.Left, this.Top, this.Width, this.Height)
                    : this.RestoreBounds;

                double contentHeight = Math.Max(MinContentHeight, bounds.Height - _shellPad * 2);
                double playerScreenLeft = _useWin11Shell
                    ? bounds.Left + ColQueue.Width.Value
                    : bounds.Left + _shellPad + ColumnWidth;

                db.SetSetting("player_left", playerScreenLeft.ToString(System.Globalization.CultureInfo.InvariantCulture));
                db.SetSetting("window_top", bounds.Top.ToString(System.Globalization.CultureInfo.InvariantCulture));
                db.SetSetting("window_height", contentHeight.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch { }
        }

        private void Window_SourceInitialized(object sender, EventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);

            if (_useWin11Shell)
            {
                WindowShellHelper.EnableWin11RoundedCorners(hwnd);
            }

            // Restore saved player column position and height, or center visible area on primary work area
            try
            {
                var db = Database.Instance;
                double contentHeight = DefaultContentHeight;
                if (double.TryParse(db.GetSetting("window_height", ""), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double savedHeight))
                {
                    contentHeight = Math.Max(MinContentHeight, savedHeight);
                }

                double targetHeight = contentHeight + _shellPad * 2;
                double visibleWidth = _useWin11Shell
                    ? ColumnWidth
                    : ColumnWidth + (_restoredQueueOpen ? ColumnWidth : 0.0) + (_restoredLyricsOpen ? ColumnWidth : 0.0);
                double visibleLeftOffset = _useWin11Shell
                    ? 0.0
                    : _shellPad + (_restoredQueueOpen ? 0.0 : ColumnWidth);

                bool hasSavedPlayerLeft = double.TryParse(
                    db.GetSetting("player_left", ""),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double savedPlayerLeft);

                if (!hasSavedPlayerLeft && double.TryParse(
                    db.GetSetting("window_left", ""),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double legacyWindowLeft))
                {
                    // Migrate legacy raw window_left to player column screen X
                    savedPlayerLeft = legacyWindowLeft + _shellPad + (_restoredQueueOpen ? ColumnWidth : 0.0);
                    hasSavedPlayerLeft = true;
                }

                bool restored = false;
                if (hasSavedPlayerLeft && double.TryParse(
                    db.GetSetting("window_top", ""),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double savedTop))
                {
                    double visibleLeft = savedPlayerLeft - (_restoredQueueOpen && !_useWin11Shell ? ColumnWidth : 0.0);
                    if (WindowShellHelper.IsRectOnAnyMonitor(this, visibleLeft, savedTop + _shellPad, visibleWidth, contentHeight))
                    {
                        var wa = WindowShellHelper.GetWorkAreaForWindow(this, visibleLeft, savedTop + _shellPad, visibleWidth, contentHeight);
                        this.Height = Math.Min(targetHeight, wa.Height);
                        double clampedVisibleLeft = Math.Max(wa.Left, Math.Min(visibleLeft, wa.Right - visibleWidth));
                        this.Left = clampedVisibleLeft - visibleLeftOffset;
                        this.Top = Math.Max(wa.Top, Math.Min(savedTop, wa.Bottom - this.Height));
                        restored = true;
                    }
                }

                if (!restored)
                {
                    var wa = SystemParameters.WorkArea;
                    this.Height = Math.Min(targetHeight, wa.Height);
                    double centeredVisibleLeft = wa.Left + (wa.Width - visibleWidth) / 2.0;
                    this.Left = centeredVisibleLeft - visibleLeftOffset;
                    this.Top = wa.Top + (wa.Height - this.Height) / 2.0;
                }
            }
            catch { }

            // Setup CompositionTarget.Rendering for smooth 60fps waveform render updates
            CompositionTarget.Rendering += OnCompositionTargetRendering;

            // Initialize Windows SMTC service
            try
            {
                _smtcService = new SmtcService();
                _smtcService.Initialize(hwnd);
                _smtcService.PlayPauseRequested += () => Dispatcher.Invoke(() => PlayPauseButton_Click(null, null));
                _smtcService.NextRequested += () => Dispatcher.Invoke(() => NextButton_Click(null, null));
                _smtcService.PreviousRequested += () => Dispatcher.Invoke(() => PreviousButton_Click(null, null));

                if (_currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
                {
                    var cur = _queue[_currentTrackIndex];
                    _smtcService.UpdateMetadata(cur.Title, cur.Artist, cur.Album, cur.CoverArt);
                    _smtcService.SetPlaybackStatus(false);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to initialize SMTC service: {ex.Message}");
            }

            // Restore open panels & start periodic session save timer
            if (_restoredQueueOpen || _restoredLyricsOpen)
            {
                SetPanelState(_restoredQueueOpen, _restoredLyricsOpen);
            }

            _sessionSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _sessionSaveTimer.Tick += (s, ev) =>
            {
                if (AudioEngine.Instance.IsPlaying)
                {
                    SaveSessionState();
                }
            };
            _sessionSaveTimer.Start();

            if (_skippedMissingFilesCount > 0)
            {
                ShowToast($"Skipped {_skippedMissingFilesCount} missing file(s)");
            }
        }

        private const int WM_NCHITTEST = 0x0084;
        private static readonly IntPtr HTTRANSPARENT = new IntPtr(-1);

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WindowShellHelper.WM_SYSCOMMAND &&
                (wParam.ToInt32() & 0xFFF0) == WindowShellHelper.SC_MAXIMIZE)
            {
                handled = true;
                return IntPtr.Zero;
            }

            if (msg == WM_NCHITTEST && !_useWin11Shell)
            {
                int rawX = unchecked((short)((long)lParam & 0xFFFF));
                var scale = WindowShellHelper.GetDpiScale(this);
                if (scale.X > 0)
                {
                    double relX = (rawX / scale.X) - this.Left;
                    GetVisibleHorizontalSpan(out double visLeft, out double visWidth);
                    if (relX < visLeft || relX > visLeft + visWidth)
                    {
                        handled = true;
                        return HTTRANSPARENT;
                    }
                }
            }

            return IntPtr.Zero;
        }

        private void ShellBorder_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateShellClipAndShadow();
        }

        private void UpdateShellClipAndShadow()
        {
            double w = ShellBorder.ActualWidth;
            double h = ShellBorder.ActualHeight;
            if (w <= 0 || h <= 0) return;

            double qHidden = ColQueue.Width.Value * (1.0 - Math.Clamp(QueueExpandProgress, 0.0, 1.0));
            double lHidden = ColLyrics.Width.Value * (1.0 - Math.Clamp(LyricsExpandProgress, 0.0, 1.0));

            double visibleW = Math.Max(1.0, w - qHidden - lHidden);
            if (!_useWin11Shell)
            {
                var clip = new RectangleGeometry(new Rect(qHidden, 0, visibleW, h), 12, 12);
                clip.Freeze();
                ShellBorder.Clip = clip;
                Win10ShadowBorder.Margin = new Thickness(qHidden, 0, lHidden, 0);
                DragDropContentGrid.Margin = new Thickness(qHidden + 20, 20, lHidden + 20, 20);
            }
        }

        private void CoverContainer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double maxSide = ColumnWidth - 48.0;
            double side = Math.Max(80.0, Math.Min(maxSide, Math.Min(CoverContainer.ActualWidth, CoverContainer.ActualHeight)));
            AlbumArtBorder.Width = side;
            AlbumArtBorder.Height = side;

            var clip = new RectangleGeometry(new Rect(0, 0, side, side), 12, 12);
            clip.Freeze();
            AlbumArtBorder.Clip = clip;
        }

        #region Session Restoration & Initialization

        private void RestoreSession()
        {
            var db = Database.Instance;

            // Restore volume and mute state
            if (double.TryParse(db.GetSetting("volume", "1.0"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vol))
            {
                AudioEngine.Instance.Volume = (float)Math.Clamp(vol, 0.0, 1.0);
            }
            bool muted = db.GetSetting("muted", "false") == "true";
            AudioEngine.Instance.Muted = muted;
            SyncVolumeUi();

            // Restore speed
            if (double.TryParse(db.GetSetting("speed", "1.00"), out double speed))
            {
                AudioEngine.Instance.Speed = speed;
                SpeedText.Text = $"Speed {speed:F2}x";
            }

            // Restore Equalizer settings
            bool eqEnabled = db.GetSetting("eq_enabled", "false") == "true";
            EqEnableToggle.IsChecked = eqEnabled;
            EqEnableToggle.Content = eqEnabled ? "On" : "Off";
            AudioEngine.Instance.EqEnabled = eqEnabled;

            string presetName = db.GetSetting("eq_preset", "Flat");
            string gainsStr = db.GetSetting("eq_gains", "0,0,0,0,0,0,0,0,0,0");
            float[] gains = gainsStr.Split(',').Select(s => float.TryParse(s, out float g) ? g : 0f).ToArray();
            
            if (gains.Length < 10)
            {
                Array.Resize(ref gains, 10);
            }
            AudioEngine.Instance.EqGains = gains;

            // Set preset selection in combo
            foreach (ComboBoxItem item in EqPresetComboBox.Items)
            {
                if (item.Content.ToString() == presetName)
                {
                    EqPresetComboBox.SelectedItem = item;
                    break;
                }
            }

            // Set Equalizer sliders
            _updatingSlidersFromPreset = true;
            for (int i = 0; i < 10; i++)
            {
                _eqSliders[i].Value = gains[i];
            }
            _updatingSlidersFromPreset = false;

            // Restore ReplayGain mode (default Track)
            string rgStr = db.GetSetting("replaygain_mode", "Track");
            if (Enum.TryParse<ReplayGainMode>(rgStr, true, out var rgMode))
            {
                AudioEngine.Instance.ReplayGainMode = rgMode;
            }
            else
            {
                AudioEngine.Instance.ReplayGainMode = ReplayGainMode.Track;
            }

            // Restore Shuffle & Repeat
            _isShuffle = db.GetSetting("shuffle", "false") == "true";
            _isRepeat = db.GetSetting("repeat", "false") == "true";
            ApplyShuffleRepeatVisuals();

            // Restore Gapless & Crossfade settings
            _gaplessEnabled = db.GetSetting("gapless", "true") == "true";
            if (double.TryParse(db.GetSetting("crossfade_seconds", "0"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double crossfadeSec))
            {
                _crossfadeSeconds = Math.Clamp(crossfadeSec, 0.0, 12.0);
            }
            else
            {
                _crossfadeSeconds = 0.0;
            }
            AudioEngine.Instance.GaplessEnabled = _gaplessEnabled;
            AudioEngine.Instance.CrossfadeSeconds = _crossfadeSeconds;

            // Restore panel open states (applied in SourceInitialized)
            _restoredQueueOpen = db.GetSetting("queue_open", "false") == "true";
            _restoredLyricsOpen = db.GetSetting("lyrics_open", "false") == "true";

            // Restore the playlist that owned the active queue, when it still exists.
            _activeQueuePlaylistId = 9999;
            if (int.TryParse(db.GetSetting("active_queue_playlist_id", "9999"), out int savedActivePlaylistId))
            {
                if (savedActivePlaylistId == 2)
                {
                    _activeQueuePlaylistId = 2;
                }
                else if (savedActivePlaylistId != 9999 &&
                         db.GetPlaylists().Any(p => p.Id == savedActivePlaylistId && p.CanDelete))
                {
                    _activeQueuePlaylistId = savedActivePlaylistId;
                }
            }

            // Restore saved queue & playback position (paused)
            double savedPositionSec = 0;
            double.TryParse(db.GetSetting("last_position_sec", "0"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out savedPositionSec);
            _restoredPositionSec = 0;
            string queueIdsStr = db.GetSetting("queue_track_ids", "");
            var allTracks = db.GetTracks();
            var trackById = allTracks.ToDictionary(t => t.Id);

            if (!string.IsNullOrWhiteSpace(queueIdsStr))
            {
                var restoredQueue = new List<Track>();
                foreach (var part in queueIdsStr.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (int.TryParse(part, out int id) && trackById.TryGetValue(id, out var t))
                    {
                        if (File.Exists(t.Path))
                        {
                            restoredQueue.Add(t);
                        }
                        else
                        {
                            _skippedMissingFilesCount++;
                        }
                    }
                }

                if (restoredQueue.Count > 0)
                {
                    _queue = restoredQueue;
                    _browsedQueue = new List<Track>(_queue);
                    RefreshQueueListUi();

                    if (int.TryParse(db.GetSetting("last_track_id", "0"), out int lastTrackId) && lastTrackId > 0)
                    {
                        int index = _queue.FindIndex(t => t.Id == lastTrackId);
                        if (index < 0) index = 0;
                        SelectTrack(index, playImmediately: false);
                        ApplyRestoredPosition(_queue[index], savedPositionSec);
                    }
                }
                else
                {
                    ShowWelcomeScreen();
                }
            }
            else
            {
                var folders = LibraryService.GetFolders();
                if (folders.Count > 0 && db.GetTracks().Count > 0)
                {
                    LoadTracksFromCache();
                    if (int.TryParse(db.GetSetting("last_track_id", "0"), out int lastTrackId) && lastTrackId > 0)
                    {
                        int index = _queue.FindIndex(t => t.Id == lastTrackId);
                        if (index >= 0)
                        {
                            SelectTrack(index, playImmediately: false);
                            ApplyRestoredPosition(_queue[index], savedPositionSec);
                        }
                    }
                }
                else
                {
                    ShowWelcomeScreen();
                }
            }

            // An empty restored queue cannot be owned by a real playlist.
            if (_queue.Count == 0)
            {
                _activeQueuePlaylistId = 9999;
            }
        }

        private void LoadTracksFromCache()
        {
            var tracks = Database.Instance.GetTracks();
            if (tracks.Count > 0)
            {
                // (metadata cache migration)
                bool dirty = false;
                foreach (var track in tracks)
                {
                    if (!string.IsNullOrEmpty(track.CoverArt) && track.CoverArt.StartsWith("data:image"))
                    {
                        try
                        {
                            string base64 = track.CoverArt.Substring(track.CoverArt.IndexOf(",") + 1);
                            byte[] bytes = Convert.FromBase64String(base64);
                            string path = SaveThumbnail(bytes, track.Path);
                            track.CoverArt = path;
                            dirty = true;
                        }
                        catch { }
                    }
                }
                if (dirty)
                {
                    Database.Instance.SaveTracks(tracks);
                }

                _activeQueuePlaylistId = 9999;
                _queue = tracks;
                _currentTrackIndex = 0;

                WelcomePanel.Visibility = Visibility.Collapsed;
                AlbumArtBorder.Visibility = Visibility.Visible;
                TrackInfoPanel.Visibility = Visibility.Visible;
                WaveformBar.Visibility = Visibility.Visible;
                TimeLabelsPanel.Visibility = Visibility.Visible;
                PlaybackControlsPanel.Visibility = Visibility.Visible;
                BottomToolbarPanel.Visibility = Visibility.Visible;

                _browsedQueue = new List<Track>(_queue);
                RefreshQueueListUi();
                if (!_isShuffle) ResetShuffleOrder();

                SelectTrack(0, playImmediately: false);
            }
            else
            {
                ShowWelcomeScreen();
            }
        }

        #endregion

        #region Title Bar & Window Management

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                this.DragMove();
            }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            this.WindowState = WindowState.Minimized;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            AudioEngine.Instance.Stop();
            Application.Current.Shutdown();
        }

        #endregion

        #region Equalizer UI Builders

        private void BuildEqualizerSliders()
        {
            string[] bands = { "62", "110", "250", "370", "650", "1.2k", "2.1k", "4.5k", "6.8k", "16k" };
            SlidersGrid.Children.Clear();

            for (int i = 0; i < 10; i++)
            {
                var colDef = SlidersGrid.ColumnDefinitions[i];
                
                var stack = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    HorizontalAlignment = HorizontalAlignment.Center
                };

                // Vertical slider
                var slider = new Slider
                {
                    Orientation = Orientation.Vertical,
                    Height = 120, // More compact
                    Minimum = -15,
                    Maximum = 15,
                    Value = 0,
                    TickFrequency = 1,
                    IsSnapToTickEnabled = false,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Tag = i // Store band index
                };
                if (TryFindResource("EqSliderStyle") is Style style)
                {
                    slider.Style = style;
                }
                
                slider.ValueChanged += Slider_ValueChanged;
                _eqSliders[i] = slider;

                // Frequency label
                var label = new TextBlock
                {
                    Text = bands[i],
                    Foreground = new SolidColorBrush(Color.FromArgb(178, 255, 255, 255)),
                    FontSize = 9.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 8, 0, 0),
                    FontWeight = FontWeights.SemiBold
                };

                stack.Children.Add(slider);
                stack.Children.Add(label);

                Grid.SetColumn(stack, i);
                SlidersGrid.Children.Add(stack);
            }
        }

        private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingSlidersFromPreset) return;

            var slider = (Slider)sender;
            int bandIdx = (int)slider.Tag;
            float val = (float)slider.Value;

            // Apply value to audio engine by cloning the array
            float[] gains = AudioEngine.Instance.EqGains.ToArray();
            gains[bandIdx] = val;
            AudioEngine.Instance.EqGains = gains;

            // Update database settings
            Database.Instance.SetSetting("eq_gains", string.Join(",", gains.Select(g => g.ToString("F1"))));

            // Switch preset selection to "Custom"
            _updatingSlidersFromPreset = true;
            EqPresetComboBox.SelectedIndex = 6; // Custom is the last item (Index 6)
            Database.Instance.SetSetting("eq_preset", "Custom");
            _updatingSlidersFromPreset = false;
        }

        private void EqEnableToggle_Click(object sender, RoutedEventArgs e)
        {
            bool isChecked = EqEnableToggle.IsChecked == true;
            AudioEngine.Instance.EqEnabled = isChecked;
            Database.Instance.SetSetting("eq_enabled", isChecked ? "true" : "false");
            EqEnableToggle.Content = isChecked ? "On" : "Off";
        }

        private void EqPresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingSlidersFromPreset) return;

            var combo = (ComboBox)sender;
            var selectedItem = (ComboBoxItem)combo.SelectedItem;
            if (selectedItem == null) return;

            string preset = selectedItem.Content.ToString();
            if (preset == "Custom") return;

            float[] gains = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

            switch (preset)
            {
                case "Flat":
                    gains = new float[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                    break;
                case "Bass":
                    gains = new float[] { 6, 5, 4, 2, 0, 0, 0, 0, 0, 0 };
                    break;
                case "Vocal":
                    gains = new float[] { -2, -1, 1, 3, 4, 4, 3, 1, -1, -2 };
                    break;
                case "Pop":
                    gains = new float[] { -1, 2, 5, 6, 4, -1, -2, -2, -1, -1 };
                    break;
                case "Classical":
                    gains = new float[] { 5, 3, 2, 2, 0, 0, 0, 2, 4, 5 };
                    break;
                case "Rock":
                    gains = new float[] { 4, 3, -1, -2, -1, 2, 4, 5, 5, 5 };
                    break;
            }

            AudioEngine.Instance.EqGains = gains;
            Database.Instance.SetSetting("eq_preset", preset);
            Database.Instance.SetSetting("eq_gains", string.Join(",", gains.Select(g => g.ToString("F1"))));

            // Update UI sliders
            _updatingSlidersFromPreset = true;
            for (int i = 0; i < 10; i++)
            {
                _eqSliders[i].Value = gains[i];
            }
            _updatingSlidersFromPreset = false;
        }

        #endregion

        #region Folder Scanning (TagLibSharp Integration)

        private async void ScanFolder_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Add Music Folders",
                Multiselect = true
            };

            if (dialog.ShowDialog() == true)
            {
                var picked = dialog.FolderNames?.Length > 0
                    ? dialog.FolderNames.ToList()
                    : new List<string> { dialog.FolderName };
                await AddLibraryFoldersAsync(picked);
            }
        }

        private async System.Threading.Tasks.Task AddLibraryFoldersAsync(IEnumerable<string> folders)
        {
            if (_isLibraryScanning || _isDroppingFiles)
            {
                ShowToast(_isDroppingFiles ? "File import is in progress" : "A library scan is already in progress");
                return;
            }

            var normalized = folders
                .Select(LibraryService.NormalizeFolder)
                .Where(f => !string.IsNullOrEmpty(f))
                .Select(f => f!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (normalized.Count == 0) return;

            var existingFolders = LibraryService.GetFolders();
            var added = LibraryService.AddFolders(normalized);
            await ScanLibraryAsync(showSummary: false, scanAllFolders: true);
            if (added.Count == 0)
            {
                ShowToast(existingFolders.Count > 0 ? "Folder already in library — refreshed" : "Folder already in library");
            }
        }

        private void ManageFolders_Click(object sender, RoutedEventArgs e)
        {
            var dialog = CreateStyledDialogWindow("Library Folders", 460, null, out var grid);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new TextBlock
            {
                Text = "Music Folders",
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                FontSize = 16,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 6)
            };
            Grid.SetRow(header, 0);
            grid.Children.Add(header);

            var hint = new TextBlock
            {
                Text = "Songs from all folders are combined into one library. Removing a folder removes its songs from the library (playlists are kept).",
                Foreground = (Brush)FindResource("TextSecondaryBrush"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            };
            Grid.SetRow(hint, 1);
            grid.Children.Add(hint);

            var listPanel = new StackPanel();
            var scroll = new ScrollViewer
            {
                MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = listPanel,
                Margin = new Thickness(0, 0, 0, 12)
            };
            Grid.SetRow(scroll, 2);
            grid.Children.Add(scroll);

            void RebuildFolderRows()
            {
                listPanel.Children.Clear();
                var folders = LibraryService.GetFolders();
                if (folders.Count == 0)
                {
                    listPanel.Children.Add(new TextBlock
                    {
                        Text = "No folders added yet.",
                        Foreground = (Brush)FindResource("TextSecondaryBrush"),
                        FontSize = 12.5,
                        Margin = new Thickness(2, 8, 2, 8)
                    });
                    return;
                }

                foreach (var folder in folders)
                {
                    var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var pathText = new TextBlock
                    {
                        Text = Directory.Exists(folder) ? folder : folder + "  (not found)",
                        Foreground = Directory.Exists(folder)
                            ? (Brush)FindResource("TextPrimaryBrush")
                            : (Brush)FindResource("TextSecondaryBrush"),
                        FontSize = 12,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0),
                        ToolTip = folder
                    };
                    Grid.SetColumn(pathText, 0);
                    row.Children.Add(pathText);

                    var removeBtn = new Button
                    {
                        Content = "Remove",
                        Style = (Style)FindResource("TextButtonStyle"),
                        Height = 26,
                        Padding = new Thickness(10, 0, 10, 0),
                        Tag = folder
                    };
                    removeBtn.Click += (s, ev) =>
                    {
                        if (s is Button b && b.Tag is string targetFolder)
                        {
                            RemoveLibraryFolder(targetFolder);
                            RebuildFolderRows();
                        }
                    };
                    Grid.SetColumn(removeBtn, 1);
                    row.Children.Add(removeBtn);

                    listPanel.Children.Add(row);
                }
            }

            RebuildFolderRows();

            var buttonGrid = new Grid();
            buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var addBtn = new Button
            {
                Content = "Add Folder...",
                Style = (Style)FindResource("AccentTextButtonStyle"),
                Height = 36,
                Padding = new Thickness(14, 0, 14, 0)
            };
            addBtn.Click += (s, ev) =>
            {
                dialog.DialogResult = true;
                dialog.Close();
            };
            Grid.SetColumn(addBtn, 0);
            buttonGrid.Children.Add(addBtn);

            var closeBtn = new Button
            {
                Content = "Close",
                Style = (Style)FindResource("TextButtonStyle"),
                Height = 36,
                Padding = new Thickness(14, 0, 14, 0),
                IsCancel = true
            };
            closeBtn.Click += (s, ev) => { dialog.DialogResult = false; dialog.Close(); };
            Grid.SetColumn(closeBtn, 2);
            buttonGrid.Children.Add(closeBtn);

            Grid.SetRow(buttonGrid, 3);
            grid.Children.Add(buttonGrid);

            _isModalDialogOpen = true;
            bool addRequested;
            try
            {
                addRequested = dialog.ShowDialog() == true;
                IList<string> pendingFolders = new List<string>();
                if (addRequested)
                {
                    var picker = new Microsoft.Win32.OpenFolderDialog
                    {
                        Title = "Add Music Folders",
                        Multiselect = true
                    };
                    if (picker.ShowDialog() == true)
                    {
                        pendingFolders = picker.FolderNames?.Length > 0
                            ? picker.FolderNames
                            : new[] { picker.FolderName };
                    }
                }
                if (pendingFolders.Count > 0)
                {
                    // Close modal state first, then scan on the UI thread.
                    _isModalDialogOpen = false;
                    _ = AddLibraryFoldersAsync(pendingFolders);
                }
            }
            finally
            {
                _isModalDialogOpen = false;
            }
        }

        private void ApplyRestoredPosition(Track track, double savedPositionSec)
        {
            _restoredPositionSec = 0;
            if (savedPositionSec > 0 && track.Duration > 0 && savedPositionSec < track.Duration)
            {
                _restoredPositionSec = savedPositionSec;
                WaveformBar.DurationSeconds = track.Duration;
                WaveformBar.Progress = savedPositionSec / track.Duration;
                CurrentTimeText.Text = FormatTime(savedPositionSec);
                RemainingTimeText.Text = "-" + FormatTime(Math.Max(0, track.Duration - savedPositionSec));
            }
        }

        private void SaveSessionState()
        {
            try
            {
                var db = Database.Instance;
                db.SetSetting("queue_track_ids", string.Join(",", _queue.Select(t => t.Id)));
                int curId = (_currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count) ? _queue[_currentTrackIndex].Id : 0;
                db.SetSetting("last_track_id", curId.ToString());
                double posSec = AudioEngine.Instance.Duration.TotalSeconds > 0
                    ? AudioEngine.Instance.Position.TotalSeconds
                    : _restoredPositionSec;
                db.SetSetting("last_position_sec", posSec.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
                db.SetSetting("shuffle", _isShuffle ? "true" : "false");
                db.SetSetting("repeat", _isRepeat ? "true" : "false");
                db.SetSetting("queue_open", _isQueuePaneOpen ? "true" : "false");
                db.SetSetting("lyrics_open", _isLyricsPaneOpen ? "true" : "false");
                db.SetSetting("replaygain_mode", AudioEngine.Instance.ReplayGainMode.ToString());
                db.SetSetting("active_queue_playlist_id", _activeQueuePlaylistId.ToString());
                db.SetSetting("selected_playlist_id", GetSelectedPlaylist().Id.ToString());
            }
            catch { }
        }

        private bool IsPointInVisibleArea(Point windowRelativePoint)
        {
            if (_useWin11Shell) return true;
            GetVisibleHorizontalSpan(out double visLeft, out double visWidth);
            return windowRelativePoint.X >= visLeft && windowRelativePoint.X <= visLeft + visWidth;
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            if (!IsPointInVisibleArea(e.GetPosition(this)))
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                ShowDragDropOverlay(false);
                return;
            }

            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
                ShowDragDropOverlay(true);
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
        }

        private void Window_DragLeave(object sender, DragEventArgs e)
        {
            ShowDragDropOverlay(false);
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            ShowDragDropOverlay(false);
            if (!IsPointInVisibleArea(e.GetPosition(this)))
            {
                e.Handled = true;
                return;
            }

            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                string[] filesAndFolders = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (filesAndFolders != null && filesAndFolders.Length > 0)
                {
                    _ = ProcessDroppedItemsAsync(filesAndFolders);
                }
            }
        }

        private void ShowDragDropOverlay(bool show)
        {
            if (show)
            {
                if (DragDropOverlay.Visibility != Visibility.Visible)
                {
                    DragDropOverlay.Visibility = Visibility.Visible;
                    Motion.AnimateOpacity(DragDropOverlay, 1.0, Motion.QuickDuration, Motion.EaseOut);
                }
            }
            else
            {
                if (DragDropOverlay.Visibility == Visibility.Visible)
                {
                    Motion.AnimateOpacity(DragDropOverlay, 0.0, Motion.QuickDuration, Motion.EaseIn, () =>
                    {
                        if (DragDropOverlay.Opacity < 0.01)
                        {
                            DragDropOverlay.Visibility = Visibility.Collapsed;
                        }
                    });
                }
            }
        }

        private Track? CreateTrackFromFile(string file, int id, long addedAt, out string? error)
        {
            try
            {
                using var tagFile = AudioTagReader.CreateTagFile(file);
                string title = string.IsNullOrEmpty(tagFile.Tag.Title)
                    ? Path.GetFileNameWithoutExtension(file)
                    : tagFile.Tag.Title;
                string artist = string.IsNullOrEmpty(tagFile.Tag.FirstPerformer)
                    ? "Unknown Artist"
                    : tagFile.Tag.FirstPerformer;
                string album = string.IsNullOrEmpty(tagFile.Tag.Album)
                    ? "Unknown Album"
                    : tagFile.Tag.Album;
                double duration = tagFile.Properties.Duration.TotalSeconds;

                string? cachedCoverPath = null;
                if (tagFile.Tag.Pictures != null && tagFile.Tag.Pictures.Length > 0)
                {
                    cachedCoverPath = SaveThumbnail(tagFile.Tag.Pictures[0].Data.Data, file);
                }

                var fileInfo = new FileInfo(file);
                error = null;
                return new Track
                {
                    Id = id,
                    Path = file,
                    FileName = Path.GetFileName(file),
                    Title = title,
                    Artist = artist,
                    Album = album,
                    Duration = duration,
                    CoverArt = cachedCoverPath,
                    SizeBytes = fileInfo.Length,
                    ModifiedAt = new DateTimeOffset(fileInfo.LastWriteTimeUtc).ToUnixTimeSeconds(),
                    AddedAt = addedAt
                };
            }
            catch (Exception tagEx)
            {
                // Broken tag boxes can stop TagLib from parsing metadata; if the audio
                // itself is decodable, still include it with filename-based metadata.
                try
                {
                    using var probe = new AudioFileReaderWrapper(file);
                    double duration = probe.TotalTime.TotalSeconds;
                    if (duration <= 0)
                    {
                        throw new InvalidDataException("Audio file has no readable duration.");
                    }

                    var fileInfo = new FileInfo(file);
                    error = null;
                    return new Track
                    {
                        Id = id,
                        Path = file,
                        FileName = Path.GetFileName(file),
                        Title = Path.GetFileNameWithoutExtension(file),
                        Artist = "Unknown Artist",
                        Album = "Unknown Album",
                        Duration = duration,
                        CoverArt = null,
                        SizeBytes = fileInfo.Length,
                        ModifiedAt = new DateTimeOffset(fileInfo.LastWriteTimeUtc).ToUnixTimeSeconds(),
                        AddedAt = addedAt
                    };
                }
                catch (Exception audioEx)
                {
                    error = $"{tagEx.Message} | {audioEx.Message}";
                    System.Diagnostics.Debug.WriteLine($"Error scanning file {file}: {error}");
                    return null;
                }
            }
        }

        private static string PathKey(string path)
        {
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }

        private static int GetNextTrackId(IEnumerable<Track> tracks, Dictionary<string, int> idMap)
        {
            int max = 0;
            foreach (var track in tracks)
            {
                if (track.Id > max) max = track.Id;
            }
            foreach (var id in idMap.Values)
            {
                if (id > max) max = id;
            }
            return max + 1;
        }

        private static Dictionary<string, int> BuildTrackIdMap(IEnumerable<Track>? existingTracks = null)
        {
            var idMap = Database.Instance.GetTrackIdMap();
            if (existingTracks != null)
            {
                foreach (var track in existingTracks)
                {
                    if (track.Id > 0 && !string.IsNullOrWhiteSpace(track.Path))
                    {
                        idMap[PathKey(track.Path)] = track.Id;
                    }
                }
            }
            return idMap;
        }

        private async System.Threading.Tasks.Task ProcessDroppedItemsAsync(string[] paths)
        {
            if (_isLibraryScanning || _isDroppingFiles)
            {
                ShowToast(_isLibraryScanning ? "A library scan is already in progress" : "Files are already being imported");
                return;
            }

            _isDroppingFiles = true;
            ScanProgressBar.Visibility = Visibility.Visible;
            try
            {
            var existingLibrary = Database.Instance.GetTracks();
            var existingPaths = new HashSet<string>(existingLibrary.Select(t => PathKey(t.Path)), StringComparer.OrdinalIgnoreCase);
            var idMap = BuildTrackIdMap(existingLibrary);
            int nextId = GetNextTrackId(existingLibrary, idMap);
            foreach (var queued in _queue)
            {
                if (queued.Id >= nextId) nextId = queued.Id + 1;
                if (!string.IsNullOrWhiteSpace(queued.Path) && !idMap.ContainsKey(PathKey(queued.Path)))
                {
                    idMap[PathKey(queued.Path)] = queued.Id;
                }
            }
            bool wasQueueEmpty = _queue.Count == 0;
            var queuePaths = new HashSet<string>(_queue.Select(t => PathKey(t.Path)), StringComparer.OrdinalIgnoreCase);

            var (newTracks, failedFiles, skippedDuplicates) = await System.Threading.Tasks.Task.Run(() =>
            {
                var result = new List<Track>();
                var failed = new List<string>();
                var filesToProcess = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int duplicateCount = 0;

                foreach (var path in paths)
                {
                    if (Directory.Exists(path))
                    {
                        try
                        {
                            foreach (var dirFile in Directory.GetFiles(path, "*.*", SearchOption.AllDirectories)
                                         .Where(AudioTagReader.IsSupportedExtension))
                            {
                                string key = PathKey(dirFile);
                                if (existingPaths.Contains(key) || queuePaths.Contains(key))
                                {
                                    duplicateCount++;
                                    continue;
                                }
                                if (seen.Add(key)) filesToProcess.Add(dirFile);
                            }
                        }
                        catch { }
                    }
                    else if (File.Exists(path) && AudioTagReader.IsSupportedExtension(path))
                    {
                        string key = PathKey(path);
                        if (existingPaths.Contains(key) || queuePaths.Contains(key))
                        {
                            duplicateCount++;
                            continue;
                        }
                        if (seen.Add(key)) filesToProcess.Add(path);
                    }
                }

                int idCounter = nextId;
                long addedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (var file in filesToProcess)
                {
                    string key = PathKey(file);
                    int id;
                    if (!idMap.TryGetValue(key, out id) || id <= 0)
                    {
                        id = idCounter++;
                        idMap[key] = id;
                    }

                    var track = CreateTrackFromFile(file, id, addedAt, out _);
                    if (track != null)
                    {
                        result.Add(track);
                    }
                    else
                    {
                        failed.Add(Path.GetFileName(file));
                    }
                }

                return (result, failed, duplicateCount);
            });

            ScanProgressBar.Visibility = Visibility.Collapsed;

            if (newTracks.Count == 0)
            {
                ShowToast(failedFiles.Count > 0
                    ? $"{failedFiles.Count} file(s) could not be read"
                    : skippedDuplicates > 0 ? "File(s) already in the library" : "No supported audio files found");
                return;
            }

            Database.Instance.SaveTrackIdMap(idMap);
            existingLibrary.AddRange(newTracks);
            Database.Instance.SaveTracks(existingLibrary);

            // Only the All Songs queue absorbs imported tracks; a real playlist's
            // queue must stay untouched unless the user explicitly adds to it.
            bool allSongsQueue = _activeQueuePlaylistId == 9999;
            if (allSongsQueue)
            {
                if (wasQueueEmpty)
                {
                    _queue = new List<Track>(existingLibrary);
                }
                else
                {
                    _queue.AddRange(newTracks);
                }
            }

            // Keep the All Songs view in sync with imported tracks.
            var selectedPlaylist = GetSelectedPlaylist();
            if (selectedPlaylist.Id == 9999)
            {
                _browsedQueue = allSongsQueue
                    ? new List<Track>(_queue)
                    : new List<Track>(existingLibrary);
            }
            RefreshQueueListUi();

            if (wasQueueEmpty && _queue.Count > 0 && allSongsQueue && selectedPlaylist.Id == 9999)
            {
                WelcomePanel.Visibility = Visibility.Collapsed;
                AlbumArtBorder.Visibility = Visibility.Visible;
                TrackInfoPanel.Visibility = Visibility.Visible;
                WaveformBar.Visibility = Visibility.Visible;
                TimeLabelsPanel.Visibility = Visibility.Visible;
                PlaybackControlsPanel.Visibility = Visibility.Visible;
                BottomToolbarPanel.Visibility = Visibility.Visible;

                SelectTrack(0, playImmediately: true);
            }
            else
            {
                UpdateAudioEngineNextTrack();
            }

            ShowToast(allSongsQueue
                ? $"Added {newTracks.Count} track(s) to queue"
                : $"Added {newTracks.Count} track(s) to library");
            if (failedFiles.Count > 0)
            {
                ShowToast($"{failedFiles.Count} file(s) could not be read");
            }
            }
            finally
            {
                _isDroppingFiles = false;
                ScanProgressBar.Visibility = Visibility.Collapsed;
            }
        }

        private static string CoverHash(string trackPath) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(trackPath))).Substring(0, 16);

        private string GetCoverCachePath(string trackPath) =>
            Path.Combine(Database.Instance.CoversDir, CoverHash(trackPath) + "_cover.jpg");

        private string SaveThumbnail(byte[] imgData, string trackPath)
        {
            try
            {
                string hash = CoverHash(trackPath);
                string targetPath = Path.Combine(Database.Instance.CoversDir, $"{hash}.jpg");
                string coverPath = Path.Combine(Database.Instance.CoversDir, $"{hash}_cover.jpg");

                if (File.Exists(targetPath) && File.Exists(coverPath))
                {
                    return targetPath;
                }

                using var ms = new MemoryStream(imgData);
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0) return null;
                var frame = decoder.Frames[0];

                if (!File.Exists(targetPath))
                {
                    SaveResizedJpeg(frame, targetPath, 48.0);
                }
                if (!File.Exists(coverPath))
                {
                    SaveResizedJpeg(frame, coverPath, 256.0);
                }

                return targetPath;
            }
            catch
            {
                return null;
            }
        }

        private static void SaveResizedJpeg(BitmapFrame frame, string targetPath, double pixelWidth)
        {
            double scale = pixelWidth / Math.Max(1, frame.PixelWidth);
            var transform = new ScaleTransform(scale, scale);
            var resized = new TransformedBitmap(frame, transform);

            var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
            encoder.Frames.Add(BitmapFrame.Create(resized));

            string tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    encoder.Save(fs);
                }
                File.Move(tempPath, targetPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        private async System.Threading.Tasks.Task ScanLibraryAsync(bool showSummary, bool scanAllFolders = true)
        {
            if (_isLibraryScanning || _isDroppingFiles)
            {
                if (showSummary)
                {
                    ShowToast(_isDroppingFiles ? "File import is in progress" : "A library scan is already in progress");
                }
                return;
            }

            var folders = LibraryService.GetFolders();
            if (folders.Count == 0)
            {
                if (showSummary)
                {
                    ShowCustomMessageBox("No folders have been added yet. Use Add Folder to add music folders.", "Refresh Library", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                return;
            }

            _isLibraryScanning = true;
            ScanProgressBar.Visibility = Visibility.Visible;

            var existingTracks = Database.Instance.GetTracks();
            var existingByPath = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in existingTracks)
            {
                string key = PathKey(t.Path);
                if (!existingByPath.ContainsKey(key)) existingByPath[key] = t;
            }
            var existingKeys = new HashSet<string>(existingByPath.Keys, StringComparer.OrdinalIgnoreCase);
            var idMap = BuildTrackIdMap(existingTracks);
            int nextId = GetNextTrackId(existingTracks, idMap);
            bool wasQueueEmpty = _queue.Count == 0;

            try
            {
                var result = await System.Threading.Tasks.Task.Run(() =>
                {
                    var changed = new List<Track>();
                    var failed = new List<string>();
                    var missingFolders = new List<string>();
                    var pruned = new List<Track>();
                    int added = 0;
                    int updated = 0;

                    var files = LibraryService.EnumerateAudioFiles(folders, missingFolders);
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                    var existingManagedFolders = folders.Where(Directory.Exists).ToList();
                    foreach (var old in existingTracks)
                    {
                        bool insideManaged = existingManagedFolders.Any(f => LibraryService.IsPathInsideFolder(old.Path, f));
                        if (insideManaged)
                        {
                            bool exists = false;
                            try { exists = File.Exists(old.Path); } catch { }
                            if (!exists) pruned.Add(old);
                        }
                    }

                    foreach (var file in files)
                    {
                        string key = PathKey(file);
                        existingByPath.TryGetValue(key, out var oldTrack);

                        FileInfo? info = null;
                        try { info = new FileInfo(file); } catch { }
                        long modified = info != null && info.Exists
                            ? new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds()
                            : 0;
                        long size = info != null && info.Exists ? info.Length : -1;

                        if (oldTrack != null && info != null && info.Exists &&
                            oldTrack.ModifiedAt == modified && oldTrack.SizeBytes == size)
                        {
                            // Unchanged file: keep existing cached metadata and stable ID.
                            if (!idMap.ContainsKey(key)) idMap[key] = oldTrack.Id;
                            continue;
                        }

                        int id;
                        if (oldTrack != null)
                        {
                            id = oldTrack.Id;
                        }
                        else if (idMap.TryGetValue(key, out int mapped) && mapped > 0)
                        {
                            id = mapped;
                        }
                        else
                        {
                            id = nextId++;
                            idMap[key] = id;
                        }
                        idMap[key] = id;

                        long addedAt = oldTrack != null ? oldTrack.AddedAt : now;
                        var track = CreateTrackFromFile(file, id, addedAt, out string? error);
                        if (track != null)
                        {
                            track.LastPlayedAt = oldTrack?.LastPlayedAt;
                            changed.Add(track);
                            if (oldTrack != null) updated++;
                            else added++;
                        }
                        else
                        {
                            failed.Add(Path.GetFileName(file));
                            Console.WriteLine($"Error scanning file {file}: {error}");
                        }
                    }

                    return (changed, added, updated, failed, missingFolders, pruned);
                });

                // Persist the path -> ID registry even across Clear Cache / rescans.
                Database.Instance.SaveTrackIdMap(idMap);

                var changedByKey = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
                foreach (var track in result.changed)
                {
                    changedByKey[PathKey(track.Path)] = track;
                }

                if (result.pruned.Count > 0)
                {
                    var prunedKeys = new HashSet<string>(result.pruned.Select(t => PathKey(t.Path)), StringComparer.OrdinalIgnoreCase);
                    existingTracks.RemoveAll(t => prunedKeys.Contains(PathKey(t.Path)));

                    Track? currentTrack = (_currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
                        ? _queue[_currentTrackIndex]
                        : null;
                    bool currentPruned = currentTrack != null && prunedKeys.Contains(PathKey(currentTrack.Path));
                    bool wasPlaying = AudioEngine.Instance.IsPlaying;
                    int oldIndex = _currentTrackIndex;
                    int removedFromQueue = _queue.RemoveAll(t => prunedKeys.Contains(PathKey(t.Path)));
                    if (_queue.Count == 0) _activeQueuePlaylistId = 9999;

                    if (currentPruned)
                    {
                        AudioEngine.Instance.Stop();
                        _smtcService?.SetPlaybackStatus(false);
                        _currentTrackIndex = -1;
                        if (_queue.Count > 0)
                        {
                            SelectTrack(Math.Clamp(oldIndex, 0, _queue.Count - 1), playImmediately: wasPlaying);
                        }
                        else
                        {
                            ShowWelcomeScreen();
                        }
                    }
                    else if (currentTrack != null && removedFromQueue > 0)
                    {
                        _currentTrackIndex = _queue.IndexOf(currentTrack);
                    }

                    ResetShuffleOrder();
                    if (_isShuffle && _currentTrackIndex >= 0)
                    {
                        SyncShuffleOrderWithTrack(_currentTrackIndex);
                    }
                    UpdateAudioEngineNextTrack();
                }

                foreach (var track in result.changed)
                {
                    string key = PathKey(track.Path);
                    int idx = existingTracks.FindIndex(t => PathKey(t.Path).Equals(key, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0) existingTracks[idx] = track;
                    else existingTracks.Add(track);
                }

                if (result.added > 0 || result.updated > 0 || result.pruned.Count > 0)
                {
                    Database.Instance.SaveTracks(existingTracks);
                }

                var newTracks = result.changed
                    .Where(t => !existingKeys.Contains(PathKey(t.Path)))
                    .ToList();

                for (int i = 0; i < _queue.Count; i++)
                {
                    if (changedByKey.TryGetValue(PathKey(_queue[i].Path), out var updatedTrack))
                    {
                        _queue[i] = updatedTrack;
                    }
                }

                if (wasQueueEmpty && existingTracks.Count > 0 && _activeQueuePlaylistId == 9999)
                {
                    _queue = new List<Track>(existingTracks);
                }
                else if (_activeQueuePlaylistId == 9999 && newTracks.Count > 0)
                {
                    var queueKeys = new HashSet<string>(_queue.Select(t => PathKey(t.Path)), StringComparer.OrdinalIgnoreCase);
                    foreach (var track in newTracks)
                    {
                        if (queueKeys.Add(PathKey(track.Path))) _queue.Add(track);
                    }
                }

                RefreshBrowsedQueueFromPlaylist(GetSelectedPlaylist(), refreshUi: false);
                RefreshQueueListUi();

                // Only auto-start when the All Songs queue was actually populated and
                // its list is what the user is looking at; never hijack an empty real
                // playlist queue or start playback hidden behind another playlist view.
                if (wasQueueEmpty && _queue.Count > 0 && _activeQueuePlaylistId == 9999 &&
                    GetSelectedPlaylist().Id == 9999)
                {
                    WelcomePanel.Visibility = Visibility.Collapsed;
                    AlbumArtBorder.Visibility = Visibility.Visible;
                    TrackInfoPanel.Visibility = Visibility.Visible;
                    WaveformBar.Visibility = Visibility.Visible;
                    TimeLabelsPanel.Visibility = Visibility.Visible;
                    PlaybackControlsPanel.Visibility = Visibility.Visible;
                    BottomToolbarPanel.Visibility = Visibility.Visible;

                    SelectTrack(0, playImmediately: true);
                }

                string summary;
                if (result.added > 0 || result.updated > 0 || result.pruned.Count > 0)
                {
                    summary = $"Library updated: {result.added} new song(s) added";
                    if (result.updated > 0) summary += $", {result.updated} updated";
                    if (result.pruned.Count > 0) summary += $", {result.pruned.Count} removed";
                    summary += ".";
                }
                else
                {
                    summary = "No new songs found in the library folders.";
                }

                if (result.failed.Count > 0)
                {
                    summary += $"\n{result.failed.Count} file(s) could not be read.";
                }
                if (result.missingFolders.Count > 0)
                {
                    summary += $"\n{result.missingFolders.Count} folder(s) were not found.";
                }

                if (showSummary)
                {
                    ShowCustomMessageBox(summary, "Refresh Library", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    if (result.added > 0 || result.updated > 0 || result.pruned.Count > 0) ShowToast(summary.Split('\n')[0]);
                    if (result.failed.Count > 0) ShowToast($"{result.failed.Count} file(s) could not be read");
                }
            }
            catch (Exception ex)
            {
                if (showSummary)
                    ShowCustomMessageBox("Failed to scan library: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                else
                    ShowToast("Failed to scan library");
            }
            finally
            {
                ScanProgressBar.Visibility = Visibility.Collapsed;
                _isLibraryScanning = false;
            }
        }

        private void RemoveLibraryFolder(string folder)
        {
            if (_isLibraryScanning || _isDroppingFiles)
            {
                ShowToast(_isDroppingFiles ? "File import is in progress" : "A library scan is already in progress");
                return;
            }

            LibraryService.RemoveFolder(folder);
            var remainingFolders = LibraryService.GetFolders();
            bool IsRemovedPath(string path)
            {
                return LibraryService.IsPathInsideFolder(path, folder) &&
                       !remainingFolders.Any(f => LibraryService.IsPathInsideFolder(path, f));
            }

            var tracks = Database.Instance.GetTracks();
            // Make sure removed paths keep their IDs so re-adding the folder later
            // reconnects songs to their playlists/Favorites.
            var trackIdMap = BuildTrackIdMap(tracks);
            Database.Instance.SaveTrackIdMap(trackIdMap);

            int before = tracks.Count;
            tracks.RemoveAll(t => IsRemovedPath(t.Path));
            if (tracks.Count != before)
            {
                Database.Instance.SaveTracks(tracks);
            }

            var currentTrack = (_currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
                ? _queue[_currentTrackIndex]
                : null;
            int oldIndex = _currentTrackIndex;
            bool currentRemoved = currentTrack != null && IsRemovedPath(currentTrack.Path);
            bool wasPlaying = AudioEngine.Instance.IsPlaying;

            int removedFromQueue = _queue.RemoveAll(t => IsRemovedPath(t.Path));
            if (_queue.Count == 0) _activeQueuePlaylistId = 9999;
            if (removedFromQueue > 0)
            {
                if (currentRemoved)
                {
                    AudioEngine.Instance.Stop();
                    _smtcService?.SetPlaybackStatus(false);
                    _currentTrackIndex = -1;
                    if (_queue.Count > 0)
                    {
                        SelectTrack(Math.Clamp(oldIndex, 0, _queue.Count - 1), playImmediately: wasPlaying);
                    }
                    else
                    {
                        ShowWelcomeScreen();
                    }
                }
                else if (currentTrack != null)
                {
                    _currentTrackIndex = _queue.IndexOf(currentTrack);
                }
            }

            ResetShuffleOrder();
            RefreshBrowsedQueueFromPlaylist(GetSelectedPlaylist(), refreshUi: false);
            RefreshQueueListUi();
            UpdateAudioEngineNextTrack();
            SyncQueueSelectionToCurrent();
            ShowToast("Folder removed from library");
        }

        #endregion

        #region Media Player Operations

        private void SelectTrack(int index, bool playImmediately)
        {
            if (_queue == null || _queue.Count == 0 || index < 0 || index >= _queue.Count) return;

            _currentTrackIndex = index;
            SyncShuffleOrderWithTrack(index);
            var track = _queue[_currentTrackIndex];

            ApplyTrackUi(track, playImmediately);

            if (playImmediately)
            {
                _restoredPositionSec = 0;
                try
                {
                    AudioEngine.Instance.PlayTrack(track.Path);
                    UpdatePlayPauseVisual(isPlaying: true);
                    UpdateAudioEngineNextTrack();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Playback error for '{track.Path}': {ex.Message}");
                    UpdatePlayPauseVisual(isPlaying: false);
                    _smtcService?.SetPlaybackStatus(false);
                    ShowToast($"Cannot play \"{track.Title}\"");
                    UpdateAudioEngineNextTrack();
                }
            }
            else
            {
                _restoredPositionSec = 0;
                AudioEngine.Instance.Stop();
                UpdatePlayPauseVisual(isPlaying: false);
                UpdateAudioEngineNextTrack();
            }
            SyncQueueSelectionToCurrent();
        }

        private void ApplyTrackUi(Track track, bool isPlaying)
        {
            // Update details & marquee
            TrackTitleText.Text = track.Title;
            TrackArtistText.Text = track.Artist;
            TrackAlbumText.Text = string.IsNullOrWhiteSpace(track.Album) ? "" : track.Album;
            UpdateMarquee();
            RemainingTimeText.Text = FormatTime(track.Duration);
            CurrentTimeText.Text = "0:00";

            // Update Quality badge
            UpdateQualityBadge(track);

            // Save last played session
            Database.Instance.SetSetting("last_track_id", track.Id.ToString());

            // Ensure player controls are visible and welcome screen is collapsed
            ShowPlayerPanels();

            // Update Favorite star visual state
            bool isFav = Database.Instance.IsTrackInPlaylist("Favorites", track.Id);
            UpdateFavoriteStarVisual(isFav);

            // Compute real waveform peaks in background
            _ = LoadWaveformAsync(track);

            // Update Backdrop colors
            UpdateBackdrop(track);

            // Load Lyrics
            LoadLyrics(track);

            // Update Windows SMTC metadata and status
            if (_smtcService != null)
            {
                _smtcService.UpdateMetadata(track.Title, track.Artist, track.Album, track.CoverArt);
                _smtcService.SetPlaybackStatus(isPlaying);
            }
        }

        /// <summary>
        /// Raised by the audio engine when it has seamlessly moved from the current
        /// track into the preloaded next track (gapless or crossfade).
        /// </summary>
        private void AudioEngine_TrackTransitioned(object? sender, TrackTransitionedEventArgs e)
        {
            var transitionedPath = e.FilePath;
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                if (_queue.Count == 0) return;

                // Ignore stale queued callbacks if playback has already moved on
                // (manual track change, stop, new queue, etc.).
                string enginePath = AudioEngine.Instance.CurrentFilePath ?? "";
                if (!string.Equals(PathKey(enginePath), PathKey(transitionedPath), StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                int nextIdx = -1;
                if (_lookaheadNextIndex >= 0 && _lookaheadNextIndex < _queue.Count &&
                    string.Equals(PathKey(_queue[_lookaheadNextIndex].Path), PathKey(transitionedPath), StringComparison.OrdinalIgnoreCase))
                {
                    nextIdx = _lookaheadNextIndex;
                }
                else
                {
                    nextIdx = _queue.FindIndex(t =>
                        string.Equals(PathKey(t.Path), PathKey(transitionedPath), StringComparison.OrdinalIgnoreCase));
                }

                if (nextIdx < 0 || nextIdx >= _queue.Count) return;
                _lookaheadNextIndex = -1;

                if (_isShuffle && _queue.Count > 1 && !_isRepeat)
                {
                    CommitShuffleTo(nextIdx);
                }
                else if (_isShuffle)
                {
                    SyncShuffleOrderWithTrack(nextIdx);
                }

                _currentTrackIndex = nextIdx;
                var track = _queue[nextIdx];
                _restoredPositionSec = 0;
                ApplyTrackUi(track, isPlaying: true);
                UpdatePlayPauseVisual(isPlaying: true);
                UpdateAudioEngineNextTrack();
                SyncQueueSelectionToCurrent();
            }));
        }

        private void SyncQueueSelectionToCurrent()
        {
            if (_currentTrackIndex < 0 || _currentTrackIndex >= _queue.Count) return;
            if (_activeQueuePlaylistId != GetSelectedPlaylist().Id) return;

            var currentTrack = _queue[_currentTrackIndex];
            if (!_filteredQueue.Contains(currentTrack)) return;
            if (Equals(QueueListBox.SelectedItem, currentTrack)) return;

            bool previous = _isQueueRefreshing;
            _isQueueRefreshing = true;
            try
            {
                QueueListBox.SelectedItem = currentTrack;
                QueueListBox.ScrollIntoView(currentTrack);
            }
            catch { }
            finally
            {
                _isQueueRefreshing = previous;
            }
        }

        private int PeekNextIndex()
        {
            if (_queue.Count == 0) return -1;
            if (_isRepeat) return _currentTrackIndex;
            if (_isShuffle && _queue.Count > 1)
            {
                return PeekNextShuffleIndex();
            }
            if (_currentTrackIndex < 0) return 0;
            return (_currentTrackIndex + 1) % _queue.Count;
        }

        private void UpdateAudioEngineNextTrack()
        {
            var engine = AudioEngine.Instance;
            bool lookaheadEnabled = engine.GaplessEnabled || engine.CrossfadeSeconds > 0;
            if (!lookaheadEnabled || _queue.Count == 0 || _currentTrackIndex < 0 || _currentTrackIndex >= _queue.Count)
            {
                _lookaheadNextIndex = -1;
                engine.SetNextTrack(null);
                return;
            }

            int nextIdx = PeekNextIndex();
            if (nextIdx < 0 || nextIdx >= _queue.Count)
            {
                _lookaheadNextIndex = -1;
                engine.SetNextTrack(null);
                return;
            }

            var nextTrack = _queue[nextIdx];
            if (engine.SetNextTrack(nextTrack.Path))
            {
                _lookaheadNextIndex = nextIdx;
            }
            else
            {
                _lookaheadNextIndex = -1;
            }
        }

        private void InvalidateLookahead()
        {
            _lookaheadNextIndex = -1;
            AudioEngine.Instance.SetNextTrack(null);
        }

        private void UpdateQualityBadge(Track track)
        {
            string ext = Path.GetExtension(track.Path).ToUpper().Replace(".", "");
            if (track.SizeBytes > 0 && track.Duration > 0)
            {
                int kbps = (int)Math.Round((track.SizeBytes * 8) / (track.Duration * 1000));
                QualityBadgeText.Text = $"{ext} • {kbps} kbps";
            }
            else
            {
                QualityBadgeText.Text = ext;
            }
        }

        private (BitmapImage? cover, BitmapImage? backdrop) LoadCoverPair(Track track)
        {
            // Runs on a worker thread: only touches files/decoders, never UI elements.
            byte[]? imgData = null;
            try
            {
                string coverCache = GetCoverCachePath(track.Path);
                if (File.Exists(coverCache))
                {
                    imgData = File.ReadAllBytes(coverCache);
                }
            }
            catch { }

            if (imgData == null)
            {
                try
                {
                    using var tagFile = AudioTagReader.CreateTagFile(track.Path);
                    if (tagFile.Tag.Pictures != null && tagFile.Tag.Pictures.Length > 0)
                    {
                        imgData = tagFile.Tag.Pictures[0].Data.Data;
                        SaveThumbnail(imgData, track.Path);
                    }
                }
                catch
                {
                    // Fall back to the cached thumbnail below.
                }
            }

            if (imgData == null)
            {
                try
                {
                    if (!string.IsNullOrEmpty(track.CoverArt) && File.Exists(track.CoverArt))
                    {
                        imgData = File.ReadAllBytes(track.CoverArt);
                    }
                }
                catch
                {
                    // No artwork available.
                }
            }

            if (imgData == null) return (null, null);

            try
            {
                return (DecodeBitmap(imgData, 200), DecodeBitmap(imgData, 48));
            }
            catch
            {
                return (null, null);
            }
        }

        private static BitmapImage DecodeBitmap(byte[] imgData, int decodePixelWidth)
        {
            using var ms = new MemoryStream(imgData);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = decodePixelWidth;
            bitmap.StreamSource = ms;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }

        private void UpdateBackdrop(Track track)
        {
            int generation = ++_coverLoadGeneration;
            _ = LoadAndApplyBackdropAsync(track, generation);
        }

        private async System.Threading.Tasks.Task LoadAndApplyBackdropAsync(Track track, int generation)
        {
            var (coverBitmap, backdropBitmap) = await System.Threading.Tasks.Task.Run(() => LoadCoverPair(track));
            if (generation != _coverLoadGeneration) return;

            UpdateAccentColor(ColorExtractor.ExtractAccentColor(coverBitmap));
            CrossfadeCoverArt(coverBitmap);
            CrossfadeBackdropImage(backdropBitmap);

            if (coverBitmap != null)
            {
                var colors = ColorExtractor.ExtractColors(coverBitmap);
                if (colors.Count >= 4)
                {
                    var dur = Motion.ColorDuration;
                    Motion.AnimateColor(LinearStop0, colors[0], dur);
                    Motion.AnimateColor(LinearStop1, colors[2], dur);
                    Motion.AnimateColor(Radial1Stop0, colors[1], dur);
                    Motion.AnimateColor(Radial2Stop0, colors[3], dur);
                    return;
                }
            }

            // Fallback dark gradient
            var fallbackDur = Motion.ColorDuration;
            Motion.AnimateColor(LinearStop0, Color.FromRgb(12, 18, 30), fallbackDur);
            Motion.AnimateColor(LinearStop1, Color.FromRgb(24, 38, 56), fallbackDur);
            Motion.AnimateColor(Radial1Stop0, Color.FromArgb(77, 30, 60, 45), fallbackDur);
            Motion.AnimateColor(Radial2Stop0, Color.FromArgb(61, 40, 25, 55), fallbackDur);
        }

        private void CrossfadeCoverArt(BitmapImage? nextBitmap)
        {
            var incoming = _coverShowingA ? AlbumArtImageB : AlbumArtImageA;
            var outgoing = _coverShowingA ? AlbumArtImageA : AlbumArtImageB;
            _coverShowingA = !_coverShowingA;

            var dur = Motion.EnterDuration;
            incoming.Source = nextBitmap;

            if (nextBitmap != null)
            {
                if (dur == TimeSpan.Zero)
                {
                    incoming.Opacity = 1.0;
                    outgoing.Opacity = 0.0;
                    outgoing.Source = null;
                    return;
                }

                var scale = (ScaleTransform)incoming.RenderTransform;
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.98, 1.0, dur) { EasingFunction = Motion.EaseOut });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.98, 1.0, dur) { EasingFunction = Motion.EaseOut });
                Motion.AnimateOpacity(incoming, 1.0, dur, Motion.EaseOut);
            }
            else
            {
                Motion.AnimateOpacity(incoming, 0.0, dur, Motion.EaseOut);
            }

            Motion.AnimateOpacity(outgoing, 0.0, dur, Motion.EaseIn, () =>
            {
                if (outgoing.Opacity < 0.01)
                {
                    outgoing.Source = null;
                }
            });
        }

        private void CrossfadeBackdropImage(BitmapImage? nextBackdrop)
        {
            var incoming = _backdropShowingA ? BackdropImageB : BackdropImageA;
            var outgoing = _backdropShowingA ? BackdropImageA : BackdropImageB;
            _backdropShowingA = !_backdropShowingA;

            var dur = Motion.ColorDuration;
            incoming.Source = nextBackdrop;

            double targetOpacity = nextBackdrop != null ? 0.32 : 0.0;
            Motion.AnimateOpacity(incoming, targetOpacity, dur, Motion.EaseInOut);
            Motion.AnimateOpacity(outgoing, 0.0, dur, Motion.EaseInOut, () =>
            {
                if (outgoing.Opacity < 0.01)
                {
                    outgoing.Source = null;
                }
            });
        }

        private void UpdateAccentColor(Color accentColor)
        {
            if (Application.Current?.Resources["AccentBrush"] is SolidColorBrush accentBrush)
            {
                Motion.AnimateColor(accentBrush, accentColor, Motion.ColorDuration);
            }
        }

        private void UpdatePlayPauseVisual(bool isPlaying)
        {
            var dur = Motion.Duration(150);
            var showPath = isPlaying ? PauseIconPath : PlayIconPath;
            var hidePath = isPlaying ? PlayIconPath : PauseIconPath;

            var showScale = (ScaleTransform)showPath.RenderTransform;
            var hideScale = (ScaleTransform)hidePath.RenderTransform;

            if (dur == TimeSpan.Zero)
            {
                showPath.Opacity = 1.0;
                showScale.ScaleX = 1.0;
                showScale.ScaleY = 1.0;
                hidePath.Opacity = 0.0;
                hideScale.ScaleX = 0.85;
                hideScale.ScaleY = 0.85;
                return;
            }

            Motion.AnimateOpacity(showPath, 1.0, dur, Motion.EaseOut);
            showScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.85, 1.0, dur) { EasingFunction = Motion.EaseOut });
            showScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.85, 1.0, dur) { EasingFunction = Motion.EaseOut });

            Motion.AnimateOpacity(hidePath, 0.0, dur, Motion.EaseIn);
            hideScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.85, dur) { EasingFunction = Motion.EaseIn });
            hideScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.85, dur) { EasingFunction = Motion.EaseIn });
        }

        private void UpdateFavoriteStarVisual(bool isFav)
        {
            FavoriteStarPath.Data = (Geometry)FindResource(isFav ? "IconStarFilled" : "IconStarOutline");
            FavoriteStarPath.Fill = isFav ? Brushes.White : Brushes.Transparent;
            FavoriteStarPath.StrokeThickness = isFav ? 0 : 1.5;
        }

        private Window CreateStyledDialogWindow(string title, double width, double? height, out Grid contentGrid)
        {
            var dialog = new Window
            {
                Title = title,
                Width = width + 32,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Owner = this,
                ResizeMode = ResizeMode.NoResize,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };

            dialog.Loaded += (s, ev) =>
            {
                Rect visibleRect = GetCurrentVisibleScreenRect();
                Rect wa = WindowShellHelper.GetWorkAreaForWindow(this, visibleRect.Left, visibleRect.Top, visibleRect.Width, visibleRect.Height);
                double dlgW = dialog.ActualWidth > 0 ? dialog.ActualWidth : dialog.Width;
                double dlgH = dialog.ActualHeight > 0 ? dialog.ActualHeight : dialog.Height;
                double left = visibleRect.Left + (visibleRect.Width - dlgW) / 2.0;
                double top = visibleRect.Top + (visibleRect.Height - dlgH) / 2.0;
                dialog.Left = Math.Max(wa.Left, Math.Min(left, wa.Right - dlgW));
                dialog.Top = Math.Max(wa.Top, Math.Min(top, wa.Bottom - dlgH));
            };

            if (height.HasValue)
            {
                dialog.Height = height.Value + 32;
            }
            else
            {
                dialog.SizeToContent = SizeToContent.Height;
            }

            var outerGrid = new Grid { Margin = new Thickness(16), Background = Brushes.Transparent };

            var shadowBorder = new Border
            {
                CornerRadius = new CornerRadius(16),
                Background = (Brush)FindResource("SurfaceBrush"),
                IsHitTestVisible = false,
                CacheMode = new BitmapCache(),
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 24,
                    Color = Colors.Black,
                    Opacity = 0.5,
                    ShadowDepth = 6,
                    Direction = 270
                }
            };
            outerGrid.Children.Add(shadowBorder);

            var cardBorder = new Border
            {
                Background = (Brush)FindResource("SurfaceElevatedBrush"),
                BorderBrush = (Brush)FindResource("OutlineBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1, 1)
            };

            contentGrid = new Grid { Margin = new Thickness(24) };
            cardBorder.Child = contentGrid;
            outerGrid.Children.Add(cardBorder);
            dialog.Content = outerGrid;

            if (!Motion.IsReducedMotion)
            {
                outerGrid.Opacity = 0;
                var scale = (ScaleTransform)cardBorder.RenderTransform;
                scale.ScaleX = 0.96;
                scale.ScaleY = 0.96;

                dialog.Loaded += (s, e) =>
                {
                    var dur = Motion.DialogEnterDuration;
                    outerGrid.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = Motion.EaseOut });
                    scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = Motion.EaseOut });
                    scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = Motion.EaseOut });
                };
            }

            return dialog;
        }

        #endregion

        #region Synced Waveform Rendering (single-pass DrawingContext + background decode)

        private async System.Threading.Tasks.Task LoadWaveformAsync(Track track)
        {
            _waveformCts?.Cancel();
            _waveformCts?.Dispose();
            _waveformCts = new CancellationTokenSource();
            var ct = _waveformCts.Token;

            WaveformBar.Peaks = null;
            WaveformBar.IsLoading = true;
            WaveformBar.DurationSeconds = track.Duration;
            WaveformBar.Progress = 0;

            float[]? peaks = await WaveformService.Instance.GetPeaksAsync(track.Path, ct);
            if (ct.IsCancellationRequested) return;

            WaveformBar.IsLoading = false;
            WaveformBar.Peaks = peaks;
        }

        private void OnCompositionTargetRendering(object sender, EventArgs e)
        {
            // Read Position ONCE per frame and share across lyrics, waveform, and time labels
            TimeSpan position = AudioEngine.Instance.Position;

            if (AudioEngine.Instance.IsPlaying)
            {
                SyncLyricsProgress(position);
            }

            if (WaveformBar.Visibility != Visibility.Visible) return;

            double totSec = AudioEngine.Instance.Duration.TotalSeconds;
            if (totSec > 0)
            {
                WaveformBar.DurationSeconds = totSec;
                if (!_isScrubbingWaveform)
                {
                    double curSec = position.TotalSeconds;
                    WaveformBar.Progress = Math.Clamp(curSec / totSec, 0.0, 1.0);
                    CurrentTimeText.Text = FormatTime(curSec);
                    RemainingTimeText.Text = "-" + FormatTime(Math.Max(0, totSec - curSec));
                }
            }
        }

        private void WaveformBar_SeekPreviewChanged(object? sender, double ratio)
        {
            double totSec = AudioEngine.Instance.Duration.TotalSeconds;
            if (totSec <= 0) return;

            _isScrubbingWaveform = true;
            double targetSeconds = Math.Clamp(ratio, 0.0, 1.0) * totSec;
            CurrentTimeText.Text = FormatTime(targetSeconds);
            RemainingTimeText.Text = "-" + FormatTime(Math.Max(0, totSec - targetSeconds));
        }

        private void WaveformBar_SeekRequested(object? sender, double ratio)
        {
            _isScrubbingWaveform = false;
            if (_queue == null || _queue.Count == 0) return;

            double totSec = AudioEngine.Instance.Duration.TotalSeconds;
            if (totSec <= 0) return;

            double targetSeconds = Math.Clamp(ratio, 0.0, 1.0) * totSec;
            AudioEngine.Instance.Position = TimeSpan.FromSeconds(targetSeconds);
            WaveformBar.Progress = Math.Clamp(ratio, 0.0, 1.0);
            CurrentTimeText.Text = FormatTime(targetSeconds);
            RemainingTimeText.Text = "-" + FormatTime(Math.Max(0, totSec - targetSeconds));
        }

        #endregion

        #region Synced Lyrics Integration

        private void LoadLyrics(Track track)
        {
            _lyricsLines.Clear();
            LyricsStackPanel.Children.Clear();
            _lyricTextBlocks.Clear();
            _lastActiveLyricIndex = -1;

            string lrcText = null;

            // 1. Try sidecar .lrc file
            string dir = Path.GetDirectoryName(track.Path);
            string name = Path.GetFileNameWithoutExtension(track.Path);
            string sidecarLrc = Path.Combine(dir, name + ".lrc");

            if (File.Exists(sidecarLrc))
            {
                try
                {
                    lrcText = File.ReadAllText(sidecarLrc, Encoding.UTF8);
                }
                catch { }
            }

            // 2. Try embedded tag lyrics
            if (string.IsNullOrEmpty(lrcText))
            {
                try
                {
                    using (var tagFile = AudioTagReader.CreateTagFile(track.Path))
                    {
                        lrcText = tagFile.Tag.Lyrics;
                    }
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(lrcText))
            {
                _lyricsLines = LrcParser.Parse(lrcText);
            }

            if (_lyricsLines.Count > 0)
            {
                NoLyricsPlaceholder.Visibility = Visibility.Collapsed;

                // Create UI TextBlocks for each lyric line
                for (int i = 0; i < _lyricsLines.Count; i++)
                {
                    var line = _lyricsLines[i];
                    var textBlock = new TextBlock
                    {
                        Foreground = Brushes.White,
                        Opacity = 0.40,
                        FontSize = 18, // Uniform font size for identical wrapping across states
                        FontWeight = FontWeights.Normal,
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 280, 
                        Margin = new Thickness(0, 10, 0, 10),
                        Cursor = Cursors.Hand,
                        Tag = i
                    };

                    textBlock.Text = line.Text;

                    // Clicking a line seeks player to that time
                    textBlock.MouseLeftButtonDown += LyricLine_MouseLeftButtonDown;
                    
                    LyricsStackPanel.Children.Add(textBlock);
                    _lyricTextBlocks.Add(textBlock);
                }
            }
            else
            {
                NoLyricsPlaceholder.Visibility = Visibility.Visible;
                NoLyricsPlaceholder.Text = "No lyrics found.\nAdd a .lrc file in the same directory.";
                LyricsStackPanel.Children.Add(NoLyricsPlaceholder);
            }
        }

        private void LyricLine_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var textBlock = (TextBlock)sender;
            int index = (int)textBlock.Tag;
            if (index >= 0 && index < _lyricsLines.Count)
            {
                var line = _lyricsLines[index];
                AudioEngine.Instance.Position = line.Time;
                CurrentTimeText.Text = FormatTime(line.Time.TotalSeconds);
            }
        }

        private void SyncLyricsProgress(TimeSpan currentPosition)
        {
            if (_lyricsLines.Count == 0 || _lyricTextBlocks.Count == 0) return;

            int activeIndex = LrcParser.GetActiveLineIndex(_lyricsLines, currentPosition);
            if (activeIndex != _lastActiveLyricIndex)
            {
                // Reset old active line
                if (_lastActiveLyricIndex >= 0 && _lastActiveLyricIndex < _lyricTextBlocks.Count)
                {
                    var oldBlock = _lyricTextBlocks[_lastActiveLyricIndex];
                    AnimateLyricLine(oldBlock, active: false);
                    oldBlock.Effect = null;
                }

                // Highlight new active line
                if (activeIndex >= 0 && activeIndex < _lyricTextBlocks.Count)
                {
                    var newBlock = _lyricTextBlocks[activeIndex];
                    AnimateLyricLine(newBlock, active: true);

                    // Smoothly scroll active line to center of scroll view
                    ScrollLyricToCenter(newBlock);
                }

                _lastActiveLyricIndex = activeIndex;
            }
        }

        private void AnimateLyricLine(TextBlock textBlock, bool active)
        {
            var dur = Motion.Duration(220);
            if (textBlock.RenderTransform is not ScaleTransform scale)
            {
                scale = new ScaleTransform(1.0, 1.0);
                textBlock.RenderTransformOrigin = new Point(0.0, 0.5);
                textBlock.RenderTransform = scale;
            }

            double targetOpacity = active ? 1.0 : 0.40;
            double targetScale = active ? 1.04 : 0.96;

            Motion.AnimateOpacity(textBlock, targetOpacity, dur, Motion.EaseOut);
            if (dur == TimeSpan.Zero)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = targetScale;
                scale.ScaleY = targetScale;
            }
            else
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = Motion.EaseOut });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = Motion.EaseOut });
            }

            textBlock.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        }

        private void ScrollLyricToCenter(TextBlock activeBlock)
        {
            try
            {
                // Calculate position relative to the StackPanel container
                var relativePoint = activeBlock.TransformToAncestor(LyricsStackPanel).Transform(new Point(0, 0));
                double blockY = relativePoint.Y;

                double viewportHeight = LyricsScrollViewer.ActualHeight;
                if (viewportHeight <= 0) viewportHeight = 350; // Fallback estimate

                // Center in ScrollViewer
                double scrollOffset = blockY + LyricsStackPanel.Margin.Top - (viewportHeight / 2) + (activeBlock.ActualHeight / 2);
                scrollOffset = Math.Max(0, scrollOffset);

                var dur = Motion.Duration(350);
                if (dur == TimeSpan.Zero)
                {
                    LyricsScrollViewer.ScrollToVerticalOffset(scrollOffset);
                    return;
                }

                // Smooth scroll animation
                var storyboard = new Storyboard();
                var animation = new DoubleAnimation
                {
                    To = scrollOffset,
                    Duration = dur,
                    EasingFunction = Motion.EaseOut
                };
                Storyboard.SetTarget(animation, LyricsScrollViewer);
                Storyboard.SetTargetProperty(animation, new PropertyPath(ScrollViewerBehavior.VerticalOffsetProperty));
                storyboard.Children.Add(animation);
                storyboard.Begin();
            }
            catch { }
        }

        private void LoadLrcManually_Click(object sender, RoutedEventArgs e)
        {
            if (_currentTrackIndex < 0 || _currentTrackIndex >= _queue.Count) return;
            var track = _queue[_currentTrackIndex];

            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "LRC Lyrics Files (*.lrc)|*.lrc|Text Files (*.txt)|*.txt",
                Title = "Select Lyrics File"
            };

            if (dialog.ShowDialog() == true)
            {
                try
                {
                    string text = File.ReadAllText(dialog.FileName, Encoding.UTF8);
                    
                    // Copy selected LRC file to the music sidecar destination
                    string musicDir = Path.GetDirectoryName(track.Path);
                    string musicName = Path.GetFileNameWithoutExtension(track.Path);
                    string targetLrc = Path.Combine(musicDir, musicName + ".lrc");

                    if (dialog.FileName != targetLrc)
                    {
                        File.Copy(dialog.FileName, targetLrc, overwrite: true);
                    }

                    LoadLyrics(track);
                }
                catch (Exception ex)
                {
                    ShowCustomMessageBox("Failed to load lyrics: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        #endregion

        #region User Event Handlers

        private void AudioEngine_PositionChanged(object sender, TimeSpan currentPosition)
        {
            Dispatcher.Invoke(() =>
            {
                // currentPosition is now hardware-accurate (from WaveOutEvent.GetPosition())
                double seconds = currentPosition.TotalSeconds;
                CurrentTimeText.Text = FormatTime(seconds);

                double tot = AudioEngine.Instance.Duration.TotalSeconds;
                if (tot > 0)
                {
                    double remaining = Math.Max(0, tot - seconds);
                    RemainingTimeText.Text = "-" + FormatTime(remaining);
                }

                // Sync lyrics with the same accurate position
                SyncLyricsProgress(currentPosition);
            });
        }

        private void ResetShuffleOrder()
        {
            _shuffleOrder.Clear();
            _shufflePos = -1;
            _pendingShuffleCycle = null;
        }

        private List<int> BuildShuffledCycle(int avoidFirstIndex)
        {
            var order = new List<int>(_queue.Count);
            for (int i = 0; i < _queue.Count; i++) order.Add(i);
            for (int i = order.Count - 1; i > 0; i--)
            {
                int j = Random.Shared.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }
            if (order.Count > 1 && order[0] == avoidFirstIndex)
            {
                int swapWith = Random.Shared.Next(1, order.Count);
                (order[0], order[swapWith]) = (order[swapWith], order[0]);
            }
            return order;
        }

        private void BuildShuffleOrder()
        {
            _shuffleOrder.Clear();
            _pendingShuffleCycle = null;
            for (int i = 0; i < _queue.Count; i++)
            {
                _shuffleOrder.Add(i);
            }
            for (int i = _shuffleOrder.Count - 1; i > 0; i--)
            {
                int j = Random.Shared.Next(i + 1);
                (_shuffleOrder[i], _shuffleOrder[j]) = (_shuffleOrder[j], _shuffleOrder[i]);
            }

            _shufflePos = 0;
            if (_currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
            {
                int currentPos = _shuffleOrder.IndexOf(_currentTrackIndex);
                if (currentPos > 0)
                {
                    (_shuffleOrder[0], _shuffleOrder[currentPos]) = (_shuffleOrder[currentPos], _shuffleOrder[0]);
                }
            }
        }

        private void SyncShuffleOrderWithTrack(int index)
        {
            if (!_isShuffle) return;
            if (_shuffleOrder.Count != _queue.Count || _shufflePos < 0 || _shufflePos >= _shuffleOrder.Count)
            {
                BuildShuffleOrder();
                return;
            }

            int pos = _shuffleOrder.IndexOf(index);
            if (pos >= 0 && pos != _shufflePos && _shuffleOrder[_shufflePos] != index)
            {
                // Manual selection from the queue list: continue the shuffled cycle from that slot.
                _shufflePos = pos;
                _pendingShuffleCycle = null;
            }
        }

        private int PeekNextShuffleIndex()
        {
            if (_queue.Count == 0) return -1;
            if (_shuffleOrder.Count != _queue.Count || _shufflePos < 0 || _shufflePos >= _shuffleOrder.Count)
            {
                BuildShuffleOrder();
                if (_shuffleOrder.Count == 0) return -1;
                if (_shuffleOrder.Count == 1) return _shuffleOrder[0];
                return _shufflePos + 1 < _shuffleOrder.Count ? _shuffleOrder[_shufflePos + 1] : _shuffleOrder[0];
            }

            if (_shufflePos + 1 < _shuffleOrder.Count)
            {
                return _shuffleOrder[_shufflePos + 1];
            }

            // Preview the next shuffled cycle without committing it; it is applied
            // when the transition actually happens.
            if (_pendingShuffleCycle == null || _pendingShuffleCycle.Count != _queue.Count)
            {
                _pendingShuffleCycle = BuildShuffledCycle(_shuffleOrder[_shufflePos]);
            }
            return _pendingShuffleCycle[0];
        }

        private void CommitShuffleTo(int index)
        {
            if (!_isShuffle || _queue.Count == 0) return;
            if (_shuffleOrder.Count != _queue.Count || _shufflePos < 0 || _shufflePos >= _shuffleOrder.Count)
            {
                BuildShuffleOrder();
                SyncShuffleOrderWithTrack(index);
                return;
            }

            if (_shufflePos + 1 < _shuffleOrder.Count && _shuffleOrder[_shufflePos + 1] == index)
            {
                _shufflePos++;
                return;
            }

            if (_shufflePos + 1 >= _shuffleOrder.Count &&
                _pendingShuffleCycle != null &&
                _pendingShuffleCycle.Count == _queue.Count &&
                _pendingShuffleCycle[0] == index)
            {
                _shuffleOrder.Clear();
                _shuffleOrder.AddRange(_pendingShuffleCycle);
                _pendingShuffleCycle = null;
                _shufflePos = 0;
                return;
            }

            SyncShuffleOrderWithTrack(index);
        }

        private int GetNextShuffleIndex()
        {
            if (_queue.Count == 0) return -1;
            if (_shuffleOrder.Count != _queue.Count || _shufflePos < 0 || _shufflePos >= _shuffleOrder.Count)
            {
                bool hadCurrent = _currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count;
                BuildShuffleOrder();
                if (_shuffleOrder.Count == 0) return -1;
                if (_shuffleOrder.Count == 1) return _shuffleOrder[0];
                // BuildShuffleOrder places the current track at position 0; Next must move past it.
                _shufflePos = hadCurrent ? 1 : 0;
                return _shuffleOrder[_shufflePos];
            }

            if (_shufflePos + 1 < _shuffleOrder.Count)
            {
                _shufflePos++;
                return _shuffleOrder[_shufflePos];
            }

            // New shuffled cycle: play every track once, avoiding immediate repeats across cycles.
            int lastIndex = _shuffleOrder[_shufflePos];
            var nextCycle = _pendingShuffleCycle;
            if (nextCycle == null || nextCycle.Count != _queue.Count)
            {
                nextCycle = BuildShuffledCycle(lastIndex);
            }
            _pendingShuffleCycle = null;
            _shuffleOrder.Clear();
            _shuffleOrder.AddRange(nextCycle);
            _shufflePos = 0;
            return _shuffleOrder.Count > 0 ? _shuffleOrder[0] : -1;
        }

        private int GetPreviousShuffleIndex()
        {
            if (_queue.Count == 0) return -1;
            if (_shuffleOrder.Count != _queue.Count || _shufflePos < 0 || _shufflePos >= _shuffleOrder.Count)
            {
                BuildShuffleOrder();
                return _shuffleOrder.Count > 0 ? _shuffleOrder[0] : -1;
            }

            if (_shufflePos > 0)
            {
                _shufflePos--;
                return _shuffleOrder[_shufflePos];
            }

            _shufflePos = _shuffleOrder.Count - 1;
            return _shuffleOrder[_shufflePos];
        }

        private void AudioEngine_PlaybackFinished(object sender, EventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                if (_queue == null || _queue.Count == 0) return;

                if (_isRepeat)
                {
                    SelectTrack(_currentTrackIndex, playImmediately: true);
                }
                else if (_isShuffle && _queue.Count > 1)
                {
                    int nextIdx = GetNextShuffleIndex();
                    if (nextIdx >= 0) SelectTrack(nextIdx, playImmediately: true);
                }
                else
                {
                    int nextIdx = (_currentTrackIndex + 1) % _queue.Count;
                    SelectTrack(nextIdx, playImmediately: true);
                }
            });
        }

        private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (_queue.Count == 0) return;

            if (AudioEngine.Instance.IsPlaying)
            {
                AudioEngine.Instance.Pause();
                UpdatePlayPauseVisual(isPlaying: false);
                _smtcService?.SetPlaybackStatus(false);
            }
            else
            {
                if (_currentTrackIndex < 0)
                {
                    SelectTrack(0, playImmediately: true);
                }
                else if (AudioEngine.Instance.Duration == TimeSpan.Zero)
                {
                    double resumeAt = _restoredPositionSec;
                    _restoredPositionSec = 0;
                    SelectTrack(_currentTrackIndex, playImmediately: true);
                    if (resumeAt > 0 && AudioEngine.Instance.Duration.TotalSeconds > resumeAt)
                    {
                        AudioEngine.Instance.Position = TimeSpan.FromSeconds(resumeAt);
                    }
                }
                else
                {
                    AudioEngine.Instance.Play();
                    UpdatePlayPauseVisual(isPlaying: true);
                    _smtcService?.SetPlaybackStatus(true);
                }
            }
        }

        private void PreviousButton_Click(object sender, RoutedEventArgs e)
        {
            if (_queue.Count == 0) return;
            int prevIdx = _isShuffle && _queue.Count > 1
                ? GetPreviousShuffleIndex()
                : (_currentTrackIndex - 1 + _queue.Count) % _queue.Count;
            if (prevIdx >= 0) SelectTrack(prevIdx, playImmediately: true);
        }

        private void NextButton_Click(object sender, RoutedEventArgs e)
        {
            if (_queue.Count == 0) return;
            int nextIdx = _isShuffle && _queue.Count > 1
                ? GetNextShuffleIndex()
                : (_currentTrackIndex + 1) % _queue.Count;
            if (nextIdx >= 0) SelectTrack(nextIdx, playImmediately: true);
        }

        private Playlist GetSelectedPlaylist()
        {
            return PlaylistsListBox.SelectedItem as Playlist
                ?? new Playlist { Id = 9999, Name = "All Songs" };
        }

        private static bool IsReservedPlaylistName(string name)
        {
            return name.Equals("All Songs", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("Favorites", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("Library", StringComparison.OrdinalIgnoreCase);
        }

        private bool ValidateNewPlaylistName(string name, int? ignoreId = null)
        {
            if (IsReservedPlaylistName(name))
            {
                ShowCustomMessageBox($"\"{name}\" is a reserved playlist name.", "Invalid Playlist Name", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            var playlists = Database.Instance.GetPlaylists();
            if (playlists.Any(p => p.Id != ignoreId && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                ShowCustomMessageBox($"A playlist named \"{name}\" already exists.", "Duplicate Playlist", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            return true;
        }

        private List<Track> GetPlaylistTracks(Playlist playlist, List<Track>? allTracks = null)
        {
            allTracks ??= Database.Instance.GetTracks();
            if (playlist.Id == 9999)
            {
                return new List<Track>(allTracks);
            }

            var fresh = Database.Instance.GetPlaylists().Find(p => p.Id == playlist.Id) ?? playlist;
            var byId = new Dictionary<int, Track>();
            foreach (var track in allTracks)
            {
                byId[track.Id] = track;
            }

            var result = new List<Track>();
            var seen = new HashSet<int>();
            foreach (int id in fresh.TrackIds ?? new List<int>())
            {
                if (seen.Add(id) && byId.TryGetValue(id, out var track))
                {
                    result.Add(track);
                }
            }
            return result;
        }

        private void RefreshBrowsedQueueFromPlaylist(Playlist? playlist = null, bool refreshUi = true)
        {
            playlist ??= GetSelectedPlaylist();
            // The playlist that owns the active play queue shows the live queue
            // (including Play Next / Add to Queue items); other lists show their
            // stored playlist contents.
            _browsedQueue = playlist.Id == _activeQueuePlaylistId
                ? new List<Track>(_queue)
                : GetPlaylistTracks(playlist);
            if (refreshUi)
            {
                RefreshQueueListUi();
            }
        }

        private void FavoriteButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentTrackIndex < 0 || _currentTrackIndex >= _queue.Count) return;

            var track = _queue[_currentTrackIndex];
            Database.Instance.ToggleTrackInPlaylist("Favorites", track.Id);

            bool isFav = Database.Instance.IsTrackInPlaylist("Favorites", track.Id);
            UpdateFavoriteStarVisual(isFav);

            var selectedPlaylist = GetSelectedPlaylist();
            bool favoritesView = selectedPlaylist.Id == 2;

            // If the active playback queue is Favorites, update it without interrupting
            // the currently playing song when it is un-favorited.
            if (_activeQueuePlaylistId == 2)
            {
                var favPlaylist = Database.Instance.GetPlaylists().Find(p => p.Name == "Favorites")
                    ?? new Playlist { Id = 2, Name = "Favorites" };
                var newQueue = GetPlaylistTracks(favPlaylist, Database.Instance.GetTracks());
                var current = _queue[_currentTrackIndex];
                int newIdx = newQueue.IndexOf(current);
                if (newIdx >= 0)
                {
                    _queue = newQueue;
                    _currentTrackIndex = newIdx;
                }
                else
                {
                    int insertAt = Math.Clamp(_currentTrackIndex, 0, newQueue.Count);
                    newQueue.Insert(insertAt, current);
                    _queue = newQueue;
                    _currentTrackIndex = insertAt;
                }
                SyncShuffleOrderWithTrack(_currentTrackIndex);
                UpdateAudioEngineNextTrack();
            }

            // Keep the browsed list (and active search filter) in sync when viewing Favorites.
            if (favoritesView)
            {
                RefreshBrowsedQueueFromPlaylist(selectedPlaylist, refreshUi: true);
            }
            else if (_activeQueuePlaylistId == 2)
            {
                RefreshQueueListUi();
            }
        }

        private void InitializePlaylists(bool refreshBrowsedQueue = true)
        {
            var playlists = Database.Instance.GetPlaylists();
            var items = new List<Playlist>();

            // Virtual playlist for All Songs
            items.Add(new Playlist
            {
                Id = 9999,
                Name = "All Songs"
            });

            // Make sure Favorites is initialized in DB
            var favPlaylist = playlists.Find(p => p.Name == "Favorites");
            if (favPlaylist == null)
            {
                favPlaylist = new Playlist
                {
                    Id = 2,
                    Name = "Favorites",
                    TrackIds = new List<int>()
                };
                playlists.Add(favPlaylist);
                Database.Instance.SavePlaylists(playlists);
            }
            items.Add(favPlaylist);

            // Add any other user playlists
            foreach (var p in playlists)
            {
                if (p.Name != "Favorites" && p.Name != "Library")
                {
                    items.Add(p);
                }
            }

            int selectedId = (PlaylistsListBox.SelectedItem as Playlist)?.Id ?? 9999;
            if (PlaylistsListBox.SelectedItem == null &&
                int.TryParse(Database.Instance.GetSetting("selected_playlist_id", ""), out int savedSelectedId))
            {
                selectedId = savedSelectedId;
            }
            _suppressPlaylistSelection = true;
            try
            {
                PlaylistsListBox.ItemsSource = items;
                int selectIndex = items.FindIndex(p => p.Id == selectedId);
                PlaylistsListBox.SelectedIndex = selectIndex >= 0 ? selectIndex : 0;
            }
            finally
            {
                _suppressPlaylistSelection = false;
            }

            if (refreshBrowsedQueue && _queue != null)
            {
                RefreshBrowsedQueueFromPlaylist(GetSelectedPlaylist(), refreshUi: true);
            }
        }

        private void PlaylistsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressPlaylistSelection) return;
            if (PlaylistsListBox.SelectedItem is not Playlist selectedPlaylist) return;

            Database.Instance.SetSetting("selected_playlist_id", selectedPlaylist.Id.ToString());
            RefreshBrowsedQueueFromPlaylist(selectedPlaylist, refreshUi: true);

            // When nothing is actively loaded, browsing a playlist also makes it the
            // active play queue so Next / auto-advance use what is shown. If a track is
            // already loaded (even paused or restored from a previous session), keep the
            // active queue intact and only change the browsed list.
            bool hasLoadedTrack = _currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count;
            if (_queue.Count == 0 || (!hasLoadedTrack && !AudioEngine.Instance.IsPlaying))
            {
                _queue = new List<Track>(_browsedQueue);
                _activeQueuePlaylistId = selectedPlaylist.Id;
                _currentTrackIndex = -1;
                ResetShuffleOrder();
                UpdateAudioEngineNextTrack();
            }
        }

        private void PlayPlaylist(Playlist playlist)
        {
            if (playlist == null) return;
            var tracks = GetPlaylistTracks(playlist);
            if (tracks.Count == 0)
            {
                ShowCustomMessageBox("This playlist has no songs.", "Empty Playlist", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Select the playlist in the sidebar without letting the selection handler
            // activate a queue behind our back.
            _suppressPlaylistSelection = true;
            try
            {
                for (int i = 0; i < PlaylistsListBox.Items.Count; i++)
                {
                    if (PlaylistsListBox.Items[i] is Playlist p && p.Id == playlist.Id)
                    {
                        PlaylistsListBox.SelectedIndex = i;
                        break;
                    }
                }
            }
            finally
            {
                _suppressPlaylistSelection = false;
            }

            Database.Instance.SetSetting("selected_playlist_id", playlist.Id.ToString());
            _browsedQueue = new List<Track>(tracks);
            _queue = new List<Track>(tracks);
            _activeQueuePlaylistId = playlist.Id;
            _currentTrackIndex = -1;
            ResetShuffleOrder();
            RefreshQueueListUi();
            ShowPlayerPanels();
            SelectTrack(0, playImmediately: true);
        }

        private void PlayPlaylist_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is Playlist playlist)
            {
                PlayPlaylist(playlist);
            }
        }

        private void DeletePlaylistWithConfirm(Playlist playlist)
        {
            if (playlist == null || !playlist.CanDelete) return;

            var result = ShowCustomMessageBox($"Are you sure you want to delete the playlist \"{playlist.Name}\"?", "Delete Playlist", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes) return;

            var playlists = Database.Instance.GetPlaylists();
            var dbPlaylist = playlists.Find(x => x.Id == playlist.Id) ?? playlists.Find(x => x.Name == playlist.Name);
            if (dbPlaylist == null || !dbPlaylist.CanDelete) return;

            bool wasActiveQueue = _activeQueuePlaylistId == dbPlaylist.Id;
            bool wasPlaying = AudioEngine.Instance.IsPlaying;
            int oldIndex = _currentTrackIndex;
            Track? currentTrack = (_currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
                ? _queue[_currentTrackIndex]
                : null;

            playlists.Remove(dbPlaylist);
            Database.Instance.SavePlaylists(playlists);

            InitializePlaylists();

            if (wasActiveQueue)
            {
                // The deleted playlist owned the playback queue: switch to the newly
                // selected list and keep playing the same song if it is still there.
                _activeQueuePlaylistId = GetSelectedPlaylist().Id;
                _queue = new List<Track>(_browsedQueue);
                _currentTrackIndex = currentTrack != null ? _queue.FindIndex(t => t.Id == currentTrack.Id) : -1;

                if (_currentTrackIndex >= 0)
                {
                    ResetShuffleOrder();
                    if (_isShuffle) SyncShuffleOrderWithTrack(_currentTrackIndex);
                    UpdateAudioEngineNextTrack();
                    RefreshQueueListUi();
                }
                else if (_queue.Count > 0)
                {
                    int target = Math.Clamp(oldIndex, 0, _queue.Count - 1);
                    _currentTrackIndex = -1;
                    ResetShuffleOrder();
                    RefreshQueueListUi();
                    SelectTrack(target, playImmediately: wasPlaying);
                }
                else
                {
                    _currentTrackIndex = -1;
                    AudioEngine.Instance.Stop();
                    _smtcService?.SetPlaybackStatus(false);
                    ResetShuffleOrder();
                    InvalidateLookahead();
                    RefreshQueueListUi();
                    ShowWelcomeScreen();
                }
            }

            if (_queue.Count == 0) _activeQueuePlaylistId = 9999;
            Database.Instance.SetSetting("selected_playlist_id", GetSelectedPlaylist().Id.ToString());
            ShowToast($"Deleted playlist \"{dbPlaylist.Name}\"");
        }

        private void ShowPlayerPanels()
        {
            WelcomePanel.Visibility = Visibility.Collapsed;
            AlbumArtBorder.Visibility = Visibility.Visible;
            TrackInfoPanel.Visibility = Visibility.Visible;
            WaveformBar.Visibility = Visibility.Visible;
            TimeLabelsPanel.Visibility = Visibility.Visible;
            PlaybackControlsPanel.Visibility = Visibility.Visible;
            BottomToolbarPanel.Visibility = Visibility.Visible;
        }

        private void AddTrackToPlaylist(int playlistId, Track track)
        {
            if (playlistId == 9999) return;
            var freshPlaylists = Database.Instance.GetPlaylists();
            var dbPlaylist = freshPlaylists.Find(x => x.Id == playlistId);
            if (dbPlaylist == null) return;

            if (dbPlaylist.TrackIds.Contains(track.Id))
            {
                ShowToast($"Already in \"{dbPlaylist.Name}\"");
                return;
            }

            dbPlaylist.TrackIds.Add(track.Id);
            dbPlaylist.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Database.Instance.SavePlaylists(freshPlaylists);

            if (_activeQueuePlaylistId == playlistId && !_queue.Any(t => t.Id == track.Id))
            {
                _queue.Add(track);
                ResetShuffleOrder();
                if (_isShuffle && _currentTrackIndex >= 0) SyncShuffleOrderWithTrack(_currentTrackIndex);
                UpdateAudioEngineNextTrack();
            }

            if (GetSelectedPlaylist().Id == playlistId)
            {
                RefreshBrowsedQueueFromPlaylist(GetSelectedPlaylist(), refreshUi: true);
            }

            ShowToast($"Added \"{track.Title}\" to \"{dbPlaylist.Name}\"");
        }

        private void RemoveTrackFromPlaylist(int playlistId, Track track)
        {
            if (playlistId == 9999) return;
            var freshPlaylists = Database.Instance.GetPlaylists();
            var dbPlaylist = freshPlaylists.Find(x => x.Id == playlistId);
            if (dbPlaylist != null && dbPlaylist.TrackIds.Remove(track.Id))
            {
                dbPlaylist.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Database.Instance.SavePlaylists(freshPlaylists);
            }

            if (_activeQueuePlaylistId == playlistId)
            {
                RemoveTrackFromActiveQueue(track);
            }

            if (GetSelectedPlaylist().Id == playlistId)
            {
                RefreshBrowsedQueueFromPlaylist(GetSelectedPlaylist(), refreshUi: true);
            }
            else
            {
                RefreshQueueListUi();
            }
        }

        private void RemoveTrackFromActiveQueue(Track track)
        {
            int idx = _queue.IndexOf(track);
            if (idx < 0) return;

            bool wasPlaying = AudioEngine.Instance.IsPlaying;
            _queue.RemoveAt(idx);
            if (idx < _currentTrackIndex)
            {
                _currentTrackIndex--;
            }
            else if (idx == _currentTrackIndex)
            {
                _currentTrackIndex = -1;
                if (_queue.Count > 0)
                {
                    int nextIdx = Math.Min(idx, _queue.Count - 1);
                    ResetShuffleOrder();
                    SelectTrack(nextIdx, playImmediately: wasPlaying);
                }
                else
                {
                    AudioEngine.Instance.Stop();
                    _smtcService?.SetPlaybackStatus(false);
                    ShowWelcomeScreen();
                }
            }

            if (_queue.Count == 0) _activeQueuePlaylistId = 9999;
            ResetShuffleOrder();
            if (_isShuffle && _currentTrackIndex >= 0) SyncShuffleOrderWithTrack(_currentTrackIndex);
            UpdateAudioEngineNextTrack();
            if (GetSelectedPlaylist().Id == _activeQueuePlaylistId)
            {
                _browsedQueue = new List<Track>(_queue);
            }
            RefreshQueueListUi();
        }

        private void RenamePlaylist(Playlist playlist)
        {
            if (playlist == null || playlist.Id == 9999 || playlist.Id == 2) return;
            string? newName = PromptForPlaylistName("Rename Playlist", "Playlist Name", "Rename", playlist.Name);
            if (string.IsNullOrWhiteSpace(newName) || newName.Equals(playlist.Name, StringComparison.Ordinal)) return;
            if (!ValidateNewPlaylistName(newName, playlist.Id)) return;

            var playlists = Database.Instance.GetPlaylists();
            var dbPlaylist = playlists.Find(p => p.Id == playlist.Id);
            if (dbPlaylist == null) return;
            dbPlaylist.Name = newName;
            dbPlaylist.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Database.Instance.SavePlaylists(playlists);
            InitializePlaylists();
            ShowToast($"Renamed playlist to \"{newName}\"");
        }

        private void RenamePlaylist_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is Playlist playlist)
            {
                RenamePlaylist(playlist);
            }
        }

        private void OptionsButton_Click(object sender, RoutedEventArgs e)
        {
            Track? track = (_currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
                ? _queue[_currentTrackIndex]
                : null;

            var contextMenu = new ContextMenu();

            if (track != null)
            {
                // Menu Item 1: Details
                var itemDetails = new MenuItem { Header = "Song Details" };
                itemDetails.Click += (s, ev) =>
                {
                    ShowCustomMessageBox($"File: {track.FileName}\nPath: {track.Path}\nSize: {track.SizeBytes / (1024f * 1024f):F2} MB", "Song Details", MessageBoxButton.OK, MessageBoxImage.Information);
                };
                contextMenu.Items.Add(itemDetails);

                // Menu Item 2: Add to Playlist
                var itemAddToPlaylist = new MenuItem { Header = "Add to Playlist" };

                // Option to create a playlist right from the context menu
                var itemCreatePlaylist = new MenuItem { Header = "New Playlist..." };
                itemCreatePlaylist.Click += (s, ev) => CreateNewPlaylistWithTrack(track);
                itemAddToPlaylist.Items.Add(itemCreatePlaylist);
                itemAddToPlaylist.Items.Add(new Separator());

                var playlists = Database.Instance.GetPlaylists();
                foreach (var p in playlists)
                {
                    if (p.Name == "Library") continue;

                    var playlistItem = new MenuItem { Header = p.Name, Tag = p };
                    playlistItem.Click += (s, ev) =>
                    {
                        if ((MenuItem)s is MenuItem mi && mi.Tag is Playlist targetPlaylist)
                        {
                            AddTrackToPlaylist(targetPlaylist.Id, track);
                        }
                    };
                    itemAddToPlaylist.Items.Add(playlistItem);
                }

                contextMenu.Items.Add(itemAddToPlaylist);

                var selectedPlaylist = GetSelectedPlaylist();
                if (selectedPlaylist.Id != 9999 && selectedPlaylist.Id != 2)
                {
                    var itemRemoveFromPlaylist = new MenuItem { Header = $"Remove from \"{selectedPlaylist.Name}\"" };
                    itemRemoveFromPlaylist.Click += (s, ev) => RemoveTrackFromPlaylist(selectedPlaylist.Id, track);
                    contextMenu.Items.Add(itemRemoveFromPlaylist);
                }

                contextMenu.Items.Add(new Separator());
            }

            // Playback transitions: Gapless + Crossfade
            var itemGapless = new MenuItem
            {
                Header = "Gapless Playback",
                IsCheckable = true,
                IsChecked = _gaplessEnabled
            };
            itemGapless.Click += (s, ev) =>
            {
                _gaplessEnabled = !_gaplessEnabled;
                AudioEngine.Instance.GaplessEnabled = _gaplessEnabled;
                Database.Instance.SetSetting("gapless", _gaplessEnabled ? "true" : "false");
                UpdateAudioEngineNextTrack();
                ShowToast(_gaplessEnabled ? "Gapless playback on" : "Gapless playback off");
            };
            contextMenu.Items.Add(itemGapless);

            var itemCrossfade = new MenuItem { Header = "Crossfade" };
            double[] crossfadeOptions = { 0, 1, 2, 3, 5, 8 };
            foreach (double seconds in crossfadeOptions)
            {
                double captured = seconds;
                var cfItem = new MenuItem
                {
                    Header = captured <= 0 ? "Off" : $"{captured:0.#} seconds",
                    IsCheckable = true,
                    IsChecked = Math.Abs(_crossfadeSeconds - captured) < 0.01
                };
                cfItem.Click += (s, ev) =>
                {
                    _crossfadeSeconds = captured;
                    AudioEngine.Instance.CrossfadeSeconds = captured;
                    Database.Instance.SetSetting("crossfade_seconds", captured.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    UpdateAudioEngineNextTrack();
                    ShowToast(captured <= 0 ? "Crossfade off" : $"Crossfade: {captured:0.#}s");
                };
                itemCrossfade.Items.Add(cfItem);
            }
            contextMenu.Items.Add(itemCrossfade);

            // Menu Item 3: ReplayGain Mode submenu
            var itemReplayGain = new MenuItem { Header = "ReplayGain" };
            foreach (ReplayGainMode mode in Enum.GetValues(typeof(ReplayGainMode)))
            {
                var rgItem = new MenuItem
                {
                    Header = mode.ToString(),
                    IsCheckable = true,
                    IsChecked = AudioEngine.Instance.ReplayGainMode == mode
                };
                rgItem.Click += (s, ev) =>
                {
                    AudioEngine.Instance.ReplayGainMode = mode;
                    Database.Instance.SetSetting("replaygain_mode", mode.ToString());
                    ShowToast($"ReplayGain: {mode}");
                };
                itemReplayGain.Items.Add(rgItem);
            }
            contextMenu.Items.Add(itemReplayGain);
            contextMenu.Items.Add(new Separator());

            var itemManageFolders = new MenuItem { Header = "Manage Music Folders..." };
            itemManageFolders.Click += (s, ev) => ManageFolders_Click(s, ev);
            contextMenu.Items.Add(itemManageFolders);

            var itemShortcuts = new MenuItem { Header = "Keyboard Shortcuts" };
            itemShortcuts.Click += (s, ev) => ShowKeyboardShortcutsDialog();
            contextMenu.Items.Add(itemShortcuts);

            // Open context menu near the button
            if (sender is Button button)
            {
                contextMenu.PlacementTarget = button;
                contextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            }
            contextMenu.IsOpen = true;
        }

        private void CreatePlaylist_Click(object sender, RoutedEventArgs e)
        {
            string name = PromptForPlaylistName();
            if (string.IsNullOrEmpty(name)) return;
            if (!ValidateNewPlaylistName(name)) return;

            var playlists = Database.Instance.GetPlaylists();

            var newPlaylist = new Playlist
            {
                Id = playlists.Count > 0 ? playlists.Max(p => p.Id) + 1 : 1,
                Name = name,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                TrackIds = new List<int>()
            };
            playlists.Add(newPlaylist);
            Database.Instance.SavePlaylists(playlists);

            InitializePlaylists();
            
            // Select the newly created playlist
            for (int i = 0; i < PlaylistsListBox.Items.Count; i++)
            {
                if (PlaylistsListBox.Items[i] is Playlist p && p.Id == newPlaylist.Id)
                {
                    PlaylistsListBox.SelectedIndex = i;
                    break;
                }
            }
        }

        private void DeletePlaylist_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is Playlist playlist)
            {
                DeletePlaylistWithConfirm(playlist);
            }
        }

        private string PromptForPlaylistName()
            => PromptForPlaylistName("Create Playlist", "New Playlist Name", "Create", "");

        private string PromptForPlaylistName(string title, string label, string confirmText, string initialText)
        {
            var dialog = CreateStyledDialogWindow(title, 340, null, out var grid);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var titleTxt = new TextBlock
            {
                Text = label,
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 12)
            };
            Grid.SetRow(titleTxt, 0);
            grid.Children.Add(titleTxt);

            var textBox = new TextBox
            {
                Style = (Style)FindResource("AmberolTextBoxStyle"),
                Text = initialText,
                Margin = new Thickness(0, 0, 0, 18)
            };
            textBox.Loaded += (s, ev) => { textBox.Focus(); textBox.SelectAll(); };
            Grid.SetRow(textBox, 1);
            grid.Children.Add(textBox);

            var buttonGrid = new Grid();
            buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var btnCancel = new Button
            {
                Content = "Cancel",
                Style = (Style)FindResource("TextButtonStyle"),
                Height = 36,
                IsCancel = true
            };
            btnCancel.Click += (s, ev) => { dialog.DialogResult = false; dialog.Close(); };
            Grid.SetColumn(btnCancel, 0);
            buttonGrid.Children.Add(btnCancel);

            var btnCreate = new Button
            {
                Content = confirmText,
                Style = (Style)FindResource("AccentTextButtonStyle"),
                Height = 36,
                IsDefault = true
            };
            btnCreate.Click += (s, ev) => { dialog.DialogResult = true; dialog.Close(); };
            Grid.SetColumn(btnCreate, 2);
            buttonGrid.Children.Add(btnCreate);

            Grid.SetRow(buttonGrid, 2);
            grid.Children.Add(buttonGrid);

            _isModalDialogOpen = true;
            try
            {
                if (dialog.ShowDialog() == true)
                {
                    return textBox.Text.Trim();
                }
            }
            finally
            {
                _isModalDialogOpen = false;
            }
            return null;
        }

        private MessageBoxResult ShowCustomMessageBox(string message, string title, MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None)
        {
            var dialog = CreateStyledDialogWindow(title, 360, null, out var grid);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Title
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Message
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Buttons

            var titleTxt = new TextBlock
            {
                Text = title,
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 12),
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetRow(titleTxt, 0);
            grid.Children.Add(titleTxt);

            var msgTxt = new TextBlock
            {
                Text = message,
                Foreground = (Brush)FindResource("TextSecondaryBrush"),
                FontSize = 13,
                LineHeight = 19,
                Margin = new Thickness(0, 0, 0, 20),
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetRow(msgTxt, 1);
            grid.Children.Add(msgTxt);

            var buttonGrid = new Grid();
            var result = MessageBoxResult.None;

            if (buttons == MessageBoxButton.YesNo)
            {
                buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
                buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var btnNo = new Button
                {
                    Content = "No",
                    Style = (Style)FindResource("TextButtonStyle"),
                    Height = 36,
                    IsCancel = true
                };
                btnNo.Click += (s, ev) => { result = MessageBoxResult.No; dialog.DialogResult = false; dialog.Close(); };
                Grid.SetColumn(btnNo, 0);
                buttonGrid.Children.Add(btnNo);

                var btnYes = new Button
                {
                    Content = "Yes",
                    Style = (Style)FindResource("AccentTextButtonStyle"),
                    Height = 36,
                    IsDefault = true
                };
                btnYes.Click += (s, ev) => { result = MessageBoxResult.Yes; dialog.DialogResult = true; dialog.Close(); };
                Grid.SetColumn(btnYes, 2);
                buttonGrid.Children.Add(btnYes);
            }
            else
            {
                buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var btnOk = new Button
                {
                    Content = "OK",
                    Style = (Style)FindResource("AccentTextButtonStyle"),
                    Height = 36,
                    IsDefault = true
                };
                btnOk.Click += (s, ev) => { result = MessageBoxResult.OK; dialog.DialogResult = true; dialog.Close(); };
                Grid.SetColumn(btnOk, 0);
                buttonGrid.Children.Add(btnOk);
            }

            Grid.SetRow(buttonGrid, 2);
            grid.Children.Add(buttonGrid);

            _isModalDialogOpen = true;
            try
            {
                dialog.ShowDialog();
            }
            finally
            {
                _isModalDialogOpen = false;
            }
            return result;
        }

        private async void RefreshFolder_Click(object sender, RoutedEventArgs e)
        {
            await ScanLibraryAsync(showSummary: true);
        }

        private void ClearCache_Click(object sender, RoutedEventArgs e)
        {
            if (_isLibraryScanning || _isDroppingFiles)
            {
                ShowToast(_isDroppingFiles ? "File import is in progress" : "A library scan is already in progress");
                return;
            }

            var result = ShowCustomMessageBox("Are you sure you want to clear the track cache and local cover thumbnails? Your music folders and playlists will be preserved.", "Clear Cache", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result == MessageBoxResult.Yes)
            {
                _waveformCts?.Cancel();
                // Stop playback
                AudioEngine.Instance.Stop();
                _currentTrackIndex = -1;
                _lookaheadNextIndex = -1;
                _restoredPositionSec = 0;
                
                // Clear active queues
                _queue = new List<Track>();
                _browsedQueue = new List<Track>();
                _filteredQueue = new List<Track>();
                _activeQueuePlaylistId = 9999;
                _undoClearSnapshot = null;
                ResetShuffleOrder();
                QueueListBox.ItemsSource = null;
                PlayQueueHeaderTitle.Text = "Play Queue (0)";

                // Clear cached tracks only. Keep folder configuration and the path -> ID
                // registry so Refresh Library can reconnect songs to existing playlists.
                Database.Instance.SaveTrackIdMap(BuildTrackIdMap(Database.Instance.GetTracks()));
                Database.Instance.SaveTracks(new List<Track>());
                Database.Instance.SetSetting("last_track_id", "");
                Database.Instance.SetSetting("queue_track_ids", "");
                Database.Instance.SetSetting("last_position_sec", "0");
                Database.Instance.SetSetting("active_queue_playlist_id", "9999");

                // Delete local thumbnail, high-res cover and waveform cache files
                try
                {
                    string coverCacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmberolNet", "covers");
                    if (Directory.Exists(coverCacheDir))
                    {
                        var files = Directory.GetFiles(coverCacheDir);
                        foreach (var file in files)
                        {
                            try { File.Delete(file); } catch { }
                        }
                    }
                    WaveformService.Instance.ClearCache();
                }
                catch { }

                // Refresh playlists to sync UI state
                InitializePlaylists();

                // Show welcome screen
                ShowWelcomeScreen();
                ShowCustomMessageBox("Cache cleared successfully. Use Refresh Library to scan your folders again.", "Clear Cache", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void ShowWelcomeScreen()
        {
            _restoredPositionSec = 0;
            WelcomePanel.Visibility = Visibility.Visible;
            AlbumArtBorder.Visibility = Visibility.Collapsed;
            TrackInfoPanel.Visibility = Visibility.Collapsed;
            WaveformBar.Visibility = Visibility.Collapsed;
            TimeLabelsPanel.Visibility = Visibility.Collapsed;
            PlaybackControlsPanel.Visibility = Visibility.Collapsed;

            // Hide bottom toolbar panels (Equalizer and Lyrics icons)
            BottomToolbarPanel.Visibility = Visibility.Collapsed;

            // Clear background and album art images
            _coverLoadGeneration++;
            CrossfadeBackdropImage(null);
            CrossfadeCoverArt(null);
            UpdateAccentColor(ColorExtractor.DefaultAccentColor);

            // Collapse sidebars
            SetPanelState(false, false);
        }

        #endregion

        #region Sliding Panes & Sizing Animations

        private void LyricsToggleButton_Click(object sender, RoutedEventArgs e)
        {
            SetPanelState(_isQueuePaneOpen, !_isLyricsPaneOpen);
        }

        private void CloseLyrics_Click(object sender, RoutedEventArgs e)
        {
            SetPanelState(_isQueuePaneOpen, false);
        }

        private void QueueToggleButton_Click(object sender, RoutedEventArgs e)
        {
            bool nextQueueState = !_isQueuePaneOpen;
            if (nextQueueState)
            {
                if (QueueListBox.ItemsSource == null)
                {
                    RefreshQueueListUi();
                }
            if (_currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
            {
                var currentTrack = _queue[_currentTrackIndex];
                if (_filteredQueue.Contains(currentTrack))
                {
                    _isQueueRefreshing = true;
                    try
                    {
                        QueueListBox.SelectedItem = currentTrack;
                        QueueListBox.ScrollIntoView(currentTrack);
                    }
                    finally
                    {
                        _isQueueRefreshing = false;
                    }
                }
            }
            }
            
            SetPanelState(nextQueueState, _isLyricsPaneOpen);
        }

        public static readonly DependencyProperty QueueExpandProgressProperty =
            DependencyProperty.Register(nameof(QueueExpandProgress), typeof(double), typeof(MainWindow),
                new PropertyMetadata(0.0, OnPanelExpandProgressChanged));

        public static readonly DependencyProperty LyricsExpandProgressProperty =
            DependencyProperty.Register(nameof(LyricsExpandProgress), typeof(double), typeof(MainWindow),
                new PropertyMetadata(0.0, OnPanelExpandProgressChanged));

        public double QueueExpandProgress
        {
            get => (double)GetValue(QueueExpandProgressProperty);
            set => SetValue(QueueExpandProgressProperty, value);
        }

        public double LyricsExpandProgress
        {
            get => (double)GetValue(LyricsExpandProgressProperty);
            set => SetValue(LyricsExpandProgressProperty, value);
        }

        private static void OnPanelExpandProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MainWindow win)
            {
                win.UpdatePanelLayoutFromProgress();
            }
        }

        private void UpdatePanelLayoutFromProgress()
        {
            double qProg = Math.Clamp(QueueExpandProgress, 0.0, 1.0);
            double lProg = Math.Clamp(LyricsExpandProgress, 0.0, 1.0);
            QueuePane.Opacity = qProg;
            LyricsPane.Opacity = lProg;

            if (!_useWin11Shell)
            {
                QueueColumnBorder.Visibility = (qProg > 0.001 || _isQueuePaneOpen) ? Visibility.Visible : Visibility.Hidden;
                LyricsColumnBorder.Visibility = (lProg > 0.001 || _isLyricsPaneOpen) ? Visibility.Visible : Visibility.Hidden;
            }

            UpdateShellClipAndShadow();
        }

        private void SetPanelState(bool queueOpen, bool lyricsOpen)
        {
            _isQueuePaneOpen = queueOpen;
            _isLyricsPaneOpen = lyricsOpen;

            int generation = ++_panelAnimGeneration;
            Rect visibleRect = GetCurrentVisibleScreenRect();
            Rect workArea = WindowShellHelper.GetWorkAreaForWindow(this, visibleRect.Left, visibleRect.Top, visibleRect.Width, visibleRect.Height);

            if (_useWin11Shell)
            {
                double currentLeftCol = ColQueue.Width.Value;
                double playerScreenLeft = this.Left + currentLeftCol;

                if (queueOpen && ColQueue.Width.Value < ColumnWidth)
                {
                    ColQueue.Width = new GridLength(ColumnWidth);
                }
                if (lyricsOpen && ColLyrics.Width.Value < ColumnWidth)
                {
                    ColLyrics.Width = new GridLength(ColumnWidth);
                }

                double activeWinW = ColumnWidth + ColQueue.Width.Value + ColLyrics.Width.Value + _shellPad * 2;
                double activeLeft = Math.Max(workArea.Left, playerScreenLeft - ColQueue.Width.Value);
                if (activeLeft + activeWinW > workArea.Right)
                {
                    activeLeft = Math.Max(workArea.Left, workArea.Right - activeWinW);
                }

                this.MinWidth = ColumnWidth + _shellPad * 2;
                this.MaxWidth = ColumnWidth * 3 + _shellPad * 2;
                WindowShellHelper.SetWindowBoundsAtomic(this, activeLeft, this.Top, activeWinW, this.Height);
            }
            else
            {
                if (queueOpen)
                {
                    QueueColumnBorder.Visibility = Visibility.Visible;
                }
                if (lyricsOpen)
                {
                    LyricsColumnBorder.Visibility = Visibility.Visible;
                }

                // Keep window size fixed; move horizontally ONLY if an opening drawer would extend off-screen.
                double playerLeft = GetPlayerScreenLeft();
                double targetVisLeft = playerLeft - (queueOpen ? ColumnWidth : 0.0);
                double targetVisRight = playerLeft + ColumnWidth + (lyricsOpen ? ColumnWidth : 0.0);
                double shiftX = 0.0;

                if (lyricsOpen && targetVisRight > workArea.Right)
                {
                    shiftX -= (targetVisRight - workArea.Right);
                }
                if (queueOpen && (targetVisLeft + shiftX) < workArea.Left)
                {
                    shiftX += (workArea.Left - (targetVisLeft + shiftX));
                }

                if (Math.Abs(shiftX) > 0.5)
                {
                    this.Left += shiftX;
                }
            }

            TimeSpan dur = Motion.Duration(220);
            double targetQ = queueOpen ? 1.0 : 0.0;
            double targetL = lyricsOpen ? 1.0 : 0.0;

            if (dur == TimeSpan.Zero)
            {
                BeginAnimation(QueueExpandProgressProperty, null);
                BeginAnimation(LyricsExpandProgressProperty, null);
                QueueExpandProgress = targetQ;
                LyricsExpandProgress = targetL;
                FinishPanelCollapseAndLock();
                return;
            }

            UpdateShellClipAndShadow();

            var qAnim = new DoubleAnimation(QueueExpandProgress, targetQ, dur)
            {
                EasingFunction = queueOpen ? Motion.EaseOut : Motion.EaseInOut
            };
            var lAnim = new DoubleAnimation(LyricsExpandProgress, targetL, dur)
            {
                EasingFunction = lyricsOpen ? Motion.EaseOut : Motion.EaseInOut
            };

            qAnim.Completed += (s, e) =>
            {
                if (generation == _panelAnimGeneration)
                {
                    FinishPanelCollapseAndLock();
                }
            };

            BeginAnimation(QueueExpandProgressProperty, qAnim);
            BeginAnimation(LyricsExpandProgressProperty, lAnim);
        }

        private void FinishPanelCollapseAndLock()
        {
            if (_useWin11Shell)
            {
                double playerScreenLeft = this.Left + ColQueue.Width.Value;
                if (!_isQueuePaneOpen) ColQueue.Width = new GridLength(0);
                if (!_isLyricsPaneOpen) ColLyrics.Width = new GridLength(0);

                double targetLeft = playerScreenLeft - ColQueue.Width.Value;
                double targetWidth = ColumnWidth + ColQueue.Width.Value + ColLyrics.Width.Value + _shellPad * 2;
                WindowShellHelper.SetWindowBoundsAtomic(this, targetLeft, this.Top, targetWidth, this.Height);
            }
            else
            {
                if (!_isQueuePaneOpen)
                {
                    QueueColumnBorder.Visibility = Visibility.Hidden;
                }
                if (!_isLyricsPaneOpen)
                {
                    LyricsColumnBorder.Visibility = Visibility.Hidden;
                }
            }

            UpdateShellClipAndShadow();
        }

        private void SpeedDecrease_Click(object sender, RoutedEventArgs e)
        {
            double newSpeed = AudioEngine.Instance.Speed - 0.10;
            UpdateSpeed(newSpeed);
        }

        private void SpeedIncrease_Click(object sender, RoutedEventArgs e)
        {
            double newSpeed = AudioEngine.Instance.Speed + 0.10;
            UpdateSpeed(newSpeed);
        }

        private void UpdateSpeed(double speedVal)
        {
            speedVal = Math.Round(speedVal, 1);
            speedVal = Math.Clamp(speedVal, 0.5, 2.0);

            AudioEngine.Instance.Speed = speedVal;
            SpeedText.Text = $"Speed {speedVal:F2}x";

            Database.Instance.SetSetting("speed", speedVal.ToString("F2"));
        }

        #endregion

        #region Equalizer Dialog Toggle

        private void EqualizerButton_Click(object sender, RoutedEventArgs e)
        {
            EqDialogOverlay.Visibility = Visibility.Visible;
            var dur = Motion.DialogEnterDuration;
            Motion.AnimateOpacity(EqDialogOverlay, 1.0, dur, Motion.EaseOut);

            var scale = (ScaleTransform)EqCardBorder.RenderTransform;
            if (dur == TimeSpan.Zero)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = 1.0;
                scale.ScaleY = 1.0;
            }
            else
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = Motion.EaseOut });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = Motion.EaseOut });
            }
        }

        private void CloseEq_Click(object sender, RoutedEventArgs e)
        {
            var dur = Motion.DialogExitDuration;
            var scale = (ScaleTransform)EqCardBorder.RenderTransform;
            if (dur > TimeSpan.Zero)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = Motion.EaseIn });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = Motion.EaseIn });
            }

            Motion.AnimateOpacity(EqDialogOverlay, 0.0, dur, Motion.EaseIn, () =>
            {
                EqDialogOverlay.Visibility = Visibility.Collapsed;
            });
        }

        private void EqOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            CloseEq_Click(null, null);
        }

        private void EqBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true; // Stop event bubbling
        }

        #endregion

        #region Play Queue Event Handlers & List Updates

        private void QueueListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isQueueRefreshing) return;
            if (QueueListBox.SelectedItem is not Track selectedTrack) return;

            var selectedPlaylist = GetSelectedPlaylist();

            // Selecting a song from the browsed list makes that list the active queue.
            _queue = new List<Track>(_browsedQueue);
            _activeQueuePlaylistId = selectedPlaylist.Id;
            _currentTrackIndex = -1;
            ResetShuffleOrder();
            _lookaheadNextIndex = -1;

            int actualIndex = _queue.IndexOf(selectedTrack);
            if (actualIndex >= 0)
            {
                SelectTrack(actualIndex, playImmediately: true);
            }
        }

        private void RemoveFromQueue_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            var track = (Track)button.Tag;
            if (track == null) return;

            int idx = _browsedQueue.IndexOf(track);
            if (idx < 0) return;
            var selectedPlaylist = GetSelectedPlaylist();

            int visualIdx = QueueListBox.Items.IndexOf(track);
            var container = visualIdx >= 0
                ? QueueListBox.ItemContainerGenerator.ContainerFromIndex(visualIdx) as ListBoxItem
                : null;
            var dur = Motion.Duration(180);
            if (container != null && dur > TimeSpan.Zero)
            {
                var scale = new ScaleTransform(1.0, 1.0);
                container.RenderTransformOrigin = new Point(0.5, 0.0);
                container.RenderTransform = scale;

                var fadeAnim = new DoubleAnimation(1.0, 0.0, dur) { EasingFunction = Motion.EaseIn };
                var scaleAnim = new DoubleAnimation(1.0, 0.0, dur) { EasingFunction = Motion.EaseIn };
                fadeAnim.Completed += (s, ev) => CompleteRemoveFromQueue(track, selectedPlaylist);

                container.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            }
            else
            {
                CompleteRemoveFromQueue(track, selectedPlaylist);
            }
        }

        private void CompleteRemoveFromQueue(Track track, Playlist selectedPlaylist)
        {
            if (selectedPlaylist == null) return;

            if (GetSelectedPlaylist().Id == selectedPlaylist.Id)
            {
                int idx = _browsedQueue.IndexOf(track);
                if (idx >= 0) _browsedQueue.RemoveAt(idx);
            }

            // Persist removal to the database for real playlists (custom + Favorites).
            if (selectedPlaylist.Id != 9999)
            {
                var playlists = Database.Instance.GetPlaylists();
                var dbPlaylist = playlists.Find(p => p.Id == selectedPlaylist.Id);
                if (dbPlaylist != null && dbPlaylist.TrackIds.Remove(track.Id))
                {
                    dbPlaylist.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    Database.Instance.SavePlaylists(playlists);
                }
            }

            // If the active queue came from this same list, remove it there as well.
            if (_activeQueuePlaylistId == selectedPlaylist.Id)
            {
                RemoveTrackFromActiveQueue(track);
            }
            RefreshQueueListUi();
        }

        private void ApplyShuffleRepeatVisuals()
        {
            ShuffleButton.ToolTip = _isShuffle ? "Shuffle On" : "Shuffle Off";
            var shufflePath = (System.Windows.Shapes.Path)ShuffleButton.Content;
            shufflePath.Fill = _isShuffle ? (Brush)FindResource("AccentBrush") : Brushes.White;
            Motion.AnimateOpacity(shufflePath, _isShuffle ? 1.0 : 0.4, Motion.QuickDuration, Motion.EaseOut);

            RepeatButton.ToolTip = _isRepeat ? "Repeat On" : "Repeat Off";
            var repeatPath = (System.Windows.Shapes.Path)RepeatButton.Content;
            repeatPath.Fill = _isRepeat ? (Brush)FindResource("AccentBrush") : Brushes.White;
            Motion.AnimateOpacity(repeatPath, _isRepeat ? 1.0 : 0.4, Motion.QuickDuration, Motion.EaseOut);
        }

        private void ShuffleButton_Click(object sender, RoutedEventArgs e)
        {
            _isShuffle = !_isShuffle;
            Database.Instance.SetSetting("shuffle", _isShuffle ? "true" : "false");
            ResetShuffleOrder();
            ApplyShuffleRepeatVisuals();
            UpdateAudioEngineNextTrack();
        }

        private void RepeatButton_Click(object sender, RoutedEventArgs e)
        {
            _isRepeat = !_isRepeat;
            Database.Instance.SetSetting("repeat", _isRepeat ? "true" : "false");
            ApplyShuffleRepeatVisuals();
            UpdateAudioEngineNextTrack();
        }

        #endregion

        #region Phase 6: Toasts, Marquee, Queue Search / Clear / Drag-Reorder / Context Actions

        public void ShowToast(string message, string? actionText = null, Action? action = null, int durationMs = 3000)
        {
            _toastQueue.Enqueue((message, actionText, action, durationMs));
            if (!_isToastVisible)
            {
                ShowNextToast();
            }
        }

        private void ShowNextToast()
        {
            if (_toastQueue.Count == 0)
            {
                _isToastVisible = false;
                return;
            }

            _isToastVisible = true;
            var (message, actionText, action, durationMs) = _toastQueue.Dequeue();
            _currentToastAction = action;

            ToastMessageText.Text = message;
            if (!string.IsNullOrEmpty(actionText) && action != null)
            {
                ToastActionButton.Content = actionText;
                ToastActionButton.Visibility = Visibility.Visible;
            }
            else
            {
                ToastActionButton.Visibility = Visibility.Collapsed;
            }

            ToastBorder.Visibility = Visibility.Visible;
            Motion.AnimateOpacity(ToastBorder, 1.0, Motion.QuickDuration, Motion.EaseOut);

            if (_toastTimer == null)
            {
                _toastTimer = new DispatcherTimer();
                _toastTimer.Tick += (s, e) =>
                {
                    _toastTimer.Stop();
                    DismissCurrentToast();
                };
            }
            _toastTimer.Stop();
            _toastTimer.Interval = TimeSpan.FromMilliseconds(durationMs);
            _toastTimer.Start();
        }

        private void DismissCurrentToast()
        {
            _currentToastAction = null;
            Motion.AnimateOpacity(ToastBorder, 0.0, Motion.ExitDuration, Motion.EaseIn, () =>
            {
                if (ToastBorder.Opacity < 0.01)
                {
                    ToastBorder.Visibility = Visibility.Collapsed;
                    ShowNextToast();
                }
            });
        }

        private void ToastActionButton_Click(object sender, RoutedEventArgs e)
        {
            _toastTimer?.Stop();
            var action = _currentToastAction;
            _currentToastAction = null;
            action?.Invoke();
            DismissCurrentToast();
        }

        private void MarqueeHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateMarquee();
        }

        private void UpdateMarquee()
        {
            ApplyMarqueeToText(TrackTitleText, TitleClipHost);
            ApplyMarqueeToText(TrackArtistText, ArtistClipHost);
        }

        private static void ApplyMarqueeToText(TextBlock textBlock, FrameworkElement host)
        {
            if (textBlock.RenderTransform is not TranslateTransform tx)
            {
                tx = new TranslateTransform();
                textBlock.RenderTransform = tx;
            }

            tx.BeginAnimation(TranslateTransform.XProperty, null);
            tx.X = 0;

            if (Motion.IsReducedMotion || host.ActualWidth <= 0 || string.IsNullOrEmpty(textBlock.Text))
            {
                return;
            }

            textBlock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double overflow = textBlock.DesiredSize.Width - host.ActualWidth;
            if (overflow <= 4)
            {
                return;
            }

            double scrollSeconds = Math.Max(2.0, overflow / 28.0);
            var anim = new DoubleAnimationUsingKeyFrames
            {
                RepeatBehavior = RepeatBehavior.Forever,
                AutoReverse = true
            };
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.0))));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.0 + scrollSeconds))));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(4.0 + scrollSeconds))));

            tx.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        private void RefreshQueueListUi()
        {
            _isQueueRefreshing = true;
            try
            {
                string filter = _queueSearchFilter.Trim();
                if (string.IsNullOrEmpty(filter))
                {
                    _filteredQueue = new List<Track>(_browsedQueue);
                }
                else
                {
                    _filteredQueue = _browsedQueue.Where(t =>
                        (!string.IsNullOrEmpty(t.Title) && t.Title.Contains(filter, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(t.Artist) && t.Artist.Contains(filter, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(t.Album) && t.Album.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                        .ToList();
                }

                QueueListBox.ItemsSource = null;
                QueueListBox.ItemsSource = _filteredQueue;

                if (_activeQueuePlaylistId == GetSelectedPlaylist().Id && _currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
                {
                    var currentTrack = _queue[_currentTrackIndex];
                    if (_filteredQueue.Contains(currentTrack))
                    {
                        QueueListBox.SelectedItem = currentTrack;
                    }
                }

                PlayQueueHeaderTitle.Text = string.IsNullOrEmpty(filter)
                    ? $"PLAY QUEUE ({_browsedQueue.Count})"
                    : $"PLAY QUEUE ({_filteredQueue.Count}/{_browsedQueue.Count})";
            }
            finally
            {
                _isQueueRefreshing = false;
            }
        }

        private void QueueSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _queueSearchFilter = QueueSearchBox.Text ?? "";
            bool hasText = !string.IsNullOrEmpty(_queueSearchFilter);
            QueueSearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
            ClearQueueSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            RefreshQueueListUi();
        }

        private void QueueSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (!string.IsNullOrEmpty(QueueSearchBox.Text))
                {
                    QueueSearchBox.Text = "";
                    e.Handled = true;
                }
            }
        }

        private void ClearQueueSearchButton_Click(object sender, RoutedEventArgs e)
        {
            QueueSearchBox.Text = "";
            QueueSearchBox.Focus();
        }

        private void ClearQueueButton_Click(object sender, RoutedEventArgs e)
        {
            if (_browsedQueue.Count == 0 && _queue.Count == 0) return;

            _undoClearSnapshot = (
                new List<Track>(_queue),
                new List<Track>(_browsedQueue),
                _currentTrackIndex,
                _queue.Count > 0 ? _activeQueuePlaylistId : 9999);
            AudioEngine.Instance.Stop();
            _currentTrackIndex = -1;
            _lookaheadNextIndex = -1;
            _queue = new List<Track>();
            _browsedQueue = new List<Track>();
            _filteredQueue = new List<Track>();
            _activeQueuePlaylistId = 9999;
            ResetShuffleOrder();
            _smtcService?.SetPlaybackStatus(false);

            RefreshQueueListUi();
            ShowWelcomeScreen();
            ShowToast("Queue cleared", "Undo", RestoreClearedQueue, 5000);
        }

        private void RestoreClearedQueue()
        {
            if (_undoClearSnapshot == null) return;
            var snap = _undoClearSnapshot.Value;
            _undoClearSnapshot = null;

            _queue = new List<Track>(snap.Queue);
            _browsedQueue = new List<Track>(snap.Browsed);
            _activeQueuePlaylistId = snap.ActivePlaylistId;
            _currentTrackIndex = snap.Queue.Count > 0 ? Math.Clamp(snap.Index, 0, snap.Queue.Count - 1) : -1;
            ResetShuffleOrder();
            RefreshQueueListUi();

            if (_queue.Count > 0)
            {
                ShowPlayerPanels();
                SelectTrack(_currentTrackIndex, playImmediately: false);
            }
        }

        private void QueueListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _queueDragStartPoint = e.GetPosition(QueueListBox);
            _draggedQueueTrack = null;

            if (!string.IsNullOrWhiteSpace(_queueSearchFilter)) return;

            if (e.OriginalSource is DependencyObject dep)
            {
                // Don't start drag when clicking a button (e.g. Remove button)
                if (FindVisualParent<Button>(dep) != null) return;
                var item = FindVisualParent<ListBoxItem>(dep);
                if (item?.DataContext is Track t)
                {
                    _draggedQueueTrack = t;
                }
            }
        }

        private void QueueListBox_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _draggedQueueTrack == null) return;
            if (!string.IsNullOrWhiteSpace(_queueSearchFilter)) return;

            Point pos = e.GetPosition(QueueListBox);
            Vector diff = _queueDragStartPoint - pos;
            if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
            {
                var track = _draggedQueueTrack;
                _draggedQueueTrack = null;
                var data = new DataObject(typeof(Track), track);
                DragDrop.DoDragDrop(QueueListBox, data, DragDropEffects.Move);
                QueueDropIndicator.Visibility = Visibility.Collapsed;
            }
        }

        private void QueueListBox_DragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(typeof(Track)) || !string.IsNullOrWhiteSpace(_queueSearchFilter))
            {
                e.Effects = DragDropEffects.None;
                QueueDropIndicator.Visibility = Visibility.Collapsed;
                return;
            }

            e.Effects = DragDropEffects.Move;
            e.Handled = true;

            int targetIdx = GetDropTargetIndex(e.GetPosition(QueueListBox));
            if (targetIdx >= 0 && targetIdx < QueueListBox.Items.Count)
            {
                if (QueueListBox.ItemContainerGenerator.ContainerFromIndex(targetIdx) is ListBoxItem container)
                {
                    Point p = container.TranslatePoint(new Point(0, 0), QueueListBox);
                    QueueDropIndicator.Margin = new Thickness(8, Math.Max(0, p.Y), 8, 0);
                    QueueDropIndicator.Visibility = Visibility.Visible;
                }
            }
            else if (QueueListBox.Items.Count > 0)
            {
                if (QueueListBox.ItemContainerGenerator.ContainerFromIndex(QueueListBox.Items.Count - 1) is ListBoxItem last)
                {
                    Point p = last.TranslatePoint(new Point(0, last.ActualHeight), QueueListBox);
                    QueueDropIndicator.Margin = new Thickness(8, Math.Max(0, p.Y), 8, 0);
                    QueueDropIndicator.Visibility = Visibility.Visible;
                }
            }
        }

        private void QueueListBox_Drop(object sender, DragEventArgs e)
        {
            QueueDropIndicator.Visibility = Visibility.Collapsed;
            if (!e.Data.GetDataPresent(typeof(Track)) || !string.IsNullOrWhiteSpace(_queueSearchFilter)) return;
            if (e.Data.GetData(typeof(Track)) is not Track draggedTrack) return;

            int oldIdx = _browsedQueue.IndexOf(draggedTrack);
            if (oldIdx < 0) return;

            int targetIdx = GetDropTargetIndex(e.GetPosition(QueueListBox));
            if (targetIdx < 0) targetIdx = _browsedQueue.Count;
            if (targetIdx > oldIdx) targetIdx--;
            targetIdx = Math.Clamp(targetIdx, 0, _browsedQueue.Count - 1);
            if (targetIdx == oldIdx) return;

            var selectedPlaylist = GetSelectedPlaylist();
            bool reordersActiveQueue = _activeQueuePlaylistId == selectedPlaylist.Id;
            Track? currentPlaying = reordersActiveQueue && _currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count
                ? _queue[_currentTrackIndex]
                : null;

            _browsedQueue.RemoveAt(oldIdx);
            _browsedQueue.Insert(targetIdx, draggedTrack);

            // Persist the order of real playlists (custom playlists and Favorites).
            // Only tracks that actually belong to the playlist are saved, so temporary
            // Play Next / Add to Queue items never leak into the playlist on reorder.
            if (selectedPlaylist.Id != 9999)
            {
                var playlists = Database.Instance.GetPlaylists();
                var dbPlaylist = playlists.Find(p => p.Id == selectedPlaylist.Id);
                if (dbPlaylist != null)
                {
                    var savedIds = dbPlaylist.TrackIds ?? new List<int>();
                    var playlistIds = new HashSet<int>(savedIds);
                    var ordered = new List<int>();
                    var present = new HashSet<int>();
                    foreach (var t in _browsedQueue)
                    {
                        if (playlistIds.Contains(t.Id) && present.Add(t.Id))
                        {
                            ordered.Add(t.Id);
                        }
                    }
                    // Keep references to library tracks that are temporarily unavailable.
                    foreach (int id in savedIds)
                    {
                        if (!present.Contains(id) && playlistIds.Contains(id))
                        {
                            present.Add(id);
                            ordered.Add(id);
                        }
                    }
                    dbPlaylist.TrackIds = ordered;
                    dbPlaylist.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    Database.Instance.SavePlaylists(playlists);
                }
            }

            // Mirror the reorder into the active queue when it comes from this same list.
            // Browsing and reordering an unrelated playlist must not disturb playback,
            // shuffle order, or lookahead preloading.
            if (reordersActiveQueue)
            {
                if (oldIdx < _queue.Count && Equals(_queue[oldIdx], draggedTrack))
                {
                    int oldCurrentIdx = _currentTrackIndex;
                    _queue.RemoveAt(oldIdx);
                    _queue.Insert(Math.Clamp(targetIdx, 0, _queue.Count), draggedTrack);
                    if (oldCurrentIdx == oldIdx)
                    {
                        _currentTrackIndex = targetIdx;
                    }
                    else if (oldCurrentIdx >= 0)
                    {
                        if (oldIdx < oldCurrentIdx && targetIdx >= oldCurrentIdx) _currentTrackIndex = oldCurrentIdx - 1;
                        else if (oldIdx > oldCurrentIdx && targetIdx <= oldCurrentIdx) _currentTrackIndex = oldCurrentIdx + 1;
                    }
                }
                else
                {
                    // Queue drifted from the viewed list: fall back to identity lookup.
                    int qOld = _queue.IndexOf(draggedTrack);
                    if (qOld >= 0)
                    {
                        _queue.RemoveAt(qOld);
                        _queue.Insert(Math.Clamp(targetIdx, 0, _queue.Count), draggedTrack);
                        if (currentPlaying != null)
                        {
                            _currentTrackIndex = _queue.IndexOf(currentPlaying);
                        }
                    }
                }

                ResetShuffleOrder();
                if (_isShuffle && _currentTrackIndex >= 0)
                {
                    SyncShuffleOrderWithTrack(_currentTrackIndex);
                }
                UpdateAudioEngineNextTrack();
            }

            RefreshQueueListUi();
            e.Handled = true;
        }

        private int GetDropTargetIndex(Point pos)
        {
            for (int i = 0; i < QueueListBox.Items.Count; i++)
            {
                if (QueueListBox.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem container)
                {
                    Point topLeft = container.TranslatePoint(new Point(0, 0), QueueListBox);
                    double midY = topLeft.Y + container.ActualHeight * 0.5;
                    if (pos.Y < midY)
                    {
                        return i;
                    }
                }
            }
            return QueueListBox.Items.Count;
        }

        private void CreateNewPlaylistWithTrack(Track track)
        {
            string? name = PromptForPlaylistName();
            if (string.IsNullOrEmpty(name)) return;
            if (!ValidateNewPlaylistName(name)) return;

            var playlists = Database.Instance.GetPlaylists();

            var newPlaylist = new Playlist
            {
                Id = playlists.Count > 0 ? playlists.Max(p => p.Id) + 1 : 1,
                Name = name,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                TrackIds = new List<int> { track.Id }
            };
            playlists.Add(newPlaylist);
            Database.Instance.SavePlaylists(playlists);
            InitializePlaylists();
            SelectPlaylistById(newPlaylist.Id);
            ShowToast($"Created \"{name}\" with \"{track.Title}\"");
        }

        private void SelectPlaylistById(int playlistId)
        {
            for (int i = 0; i < PlaylistsListBox.Items.Count; i++)
            {
                if (PlaylistsListBox.Items[i] is Playlist p && p.Id == playlistId)
                {
                    PlaylistsListBox.SelectedIndex = i;
                    return;
                }
            }
        }

        private void QueueListBox_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is not DependencyObject dep) return;
            var item = FindVisualParent<ListBoxItem>(dep);
            if (item?.DataContext is not Track track) return;

            var menu = new ContextMenu();

            var playNext = new MenuItem { Header = "Play Next" };
            playNext.Click += (s, ev) => PlayTrackNext(track);
            menu.Items.Add(playNext);

            var addToQueue = new MenuItem { Header = "Add to Queue" };
            addToQueue.Click += (s, ev) => AddTracksToQueue(new[] { track });
            menu.Items.Add(addToQueue);

            var addToPlaylist = new MenuItem { Header = "Add to Playlist" };
            foreach (var p in Database.Instance.GetPlaylists())
            {
                if (p.Name == "Library") continue;
                var plItem = new MenuItem { Header = p.Name };
                plItem.Click += (s, ev) => AddTrackToPlaylist(p.Id, track);
                addToPlaylist.Items.Add(plItem);
            }
            addToPlaylist.Items.Add(new Separator());
            var newPlItem = new MenuItem { Header = "New Playlist..." };
            newPlItem.Click += (s, ev) => CreateNewPlaylistWithTrack(track);
            addToPlaylist.Items.Add(newPlItem);
            menu.Items.Add(addToPlaylist);

            var selectedPlaylist = GetSelectedPlaylist();
            if (selectedPlaylist.Id != 9999)
            {
                var removeFromPlaylist = new MenuItem { Header = "Remove from This Playlist" };
                removeFromPlaylist.Click += (s, ev) => RemoveTrackFromPlaylist(selectedPlaylist.Id, track);
                menu.Items.Add(removeFromPlaylist);
            }

            menu.Items.Add(new Separator());

            var details = new MenuItem { Header = "Song Details" };
            details.Click += (s, ev) =>
            {
                ShowCustomMessageBox($"File: {track.FileName}\nPath: {track.Path}\nSize: {track.SizeBytes / (1024f * 1024f):F2} MB", "Song Details", MessageBoxButton.OK, MessageBoxImage.Information);
            };
            menu.Items.Add(details);

            menu.IsOpen = true;
            e.Handled = true;
        }

        private void PlaylistsListBox_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is not DependencyObject dep) return;
            var item = FindVisualParent<ListBoxItem>(dep);
            if (item?.DataContext is not Playlist playlist) return;

            var playlistTracks = GetPlaylistTracks(playlist);
            var menu = new ContextMenu();

            if (playlistTracks.Count > 0)
            {
                var play = new MenuItem { Header = "Play" };
                play.Click += (s, ev) => PlayPlaylist(playlist);
                menu.Items.Add(play);

                var playNext = new MenuItem { Header = "Play Next" };
                playNext.Click += (s, ev) =>
                {
                    for (int i = playlistTracks.Count - 1; i >= 0; i--)
                    {
                        PlayTrackNext(playlistTracks[i]);
                    }
                };
                menu.Items.Add(playNext);

                var addToQueue = new MenuItem { Header = "Add to Queue" };
                addToQueue.Click += (s, ev) => AddTracksToQueue(playlistTracks);
                menu.Items.Add(addToQueue);
            }

            if (playlist.CanDelete)
            {
                menu.Items.Add(new Separator());
                var rename = new MenuItem { Header = "Rename..." };
                rename.Click += (s, ev) => RenamePlaylist(playlist);
                menu.Items.Add(rename);

                var delete = new MenuItem { Header = "Delete Playlist" };
                delete.Click += (s, ev) => DeletePlaylistWithConfirm(playlist);
                menu.Items.Add(delete);
            }

            if (menu.Items.Count == 0) return;
            menu.IsOpen = true;
            e.Handled = true;
        }

        private void PlayTrackNext(Track track)
        {
            if (track == null) return;
            int insertIdx = (_currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
                ? _currentTrackIndex + 1
                : 0;
            insertIdx = Math.Min(insertIdx, _queue.Count);

            bool hadShuffleOrder = _isShuffle &&
                _shuffleOrder.Count == _queue.Count &&
                _shufflePos >= 0 && _shufflePos < _shuffleOrder.Count;

            _queue.Insert(insertIdx, track);

            if (_isShuffle)
            {
                if (hadShuffleOrder)
                {
                    // Shift existing positions to account for the queue insertion and
                    // place the new track right after the current shuffle position.
                    for (int i = 0; i < _shuffleOrder.Count; i++)
                    {
                        if (_shuffleOrder[i] >= insertIdx) _shuffleOrder[i]++;
                    }
                    int insertPos = Math.Min(_shufflePos + 1, _shuffleOrder.Count);
                    _shuffleOrder.Insert(insertPos, insertIdx);
                    _pendingShuffleCycle = null;
                }
                else
                {
                    ResetShuffleOrder();
                }
            }

            if (_activeQueuePlaylistId == GetSelectedPlaylist().Id)
            {
                _browsedQueue = new List<Track>(_queue);
                RefreshQueueListUi();
            }
            UpdateAudioEngineNextTrack();
            ShowToast($"Playing \"{track.Title}\" next");
        }

        private void AddTracksToQueue(IEnumerable<Track> tracks)
        {
            var list = tracks.ToList();
            if (list.Count == 0) return;

            int oldCount = _queue.Count;
            bool hadShuffleOrder = _isShuffle &&
                _shuffleOrder.Count == oldCount &&
                _shufflePos >= 0 && _shufflePos < _shuffleOrder.Count;

            _queue.AddRange(list);

            if (_isShuffle)
            {
                if (hadShuffleOrder)
                {
                    // Append new tracks to the end of the current shuffled cycle.
                    for (int i = oldCount; i < _queue.Count; i++)
                    {
                        _shuffleOrder.Add(i);
                    }
                    _pendingShuffleCycle = null;
                }
                else
                {
                    ResetShuffleOrder();
                }
            }

            if (_activeQueuePlaylistId == GetSelectedPlaylist().Id)
            {
                _browsedQueue = new List<Track>(_queue);
                RefreshQueueListUi();
            }
            UpdateAudioEngineNextTrack();
            ShowToast(list.Count == 1 ? $"Added \"{list[0].Title}\" to queue" : $"Added {list.Count} tracks to queue");
        }

        private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
        {
            while (child != null)
            {
                if (child is T match) return match;
                child = VisualTreeHelper.GetParent(child);
            }
            return null;
        }

        #endregion

        #region Volume Control & Keyboard Shortcuts

        private void VolumeMuteButton_Click(object sender, RoutedEventArgs e)
        {
            ToggleMute();
        }

        private void VolumeButton_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            double step = e.Delta > 0 ? 0.05 : -0.05;
            AdjustVolumeBy(step, showHud: true);
            e.Handled = true;
        }

        private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsInitialized || _isUpdatingVolumeUi) return;

            float pos = (float)Math.Clamp(e.NewValue, 0.0, 1.0);
            if (pos > 0f && AudioEngine.Instance.Muted)
            {
                AudioEngine.Instance.Muted = false;
            }
            AudioEngine.Instance.Volume = pos;
            SyncVolumeUi();
            ScheduleVolumeSave();
        }

        private void ToggleMute()
        {
            AudioEngine.Instance.Muted = !AudioEngine.Instance.Muted;
            SyncVolumeUi();
            ScheduleVolumeSave();
        }

        private void AdjustVolumeBy(double delta, bool showHud)
        {
            double next = Math.Clamp(AudioEngine.Instance.Volume + delta, 0.0, 1.0);
            if (delta > 0 && AudioEngine.Instance.Muted)
            {
                AudioEngine.Instance.Muted = false;
            }
            AudioEngine.Instance.Volume = (float)next;
            SyncVolumeUi();
            ScheduleVolumeSave();
            if (showHud)
            {
                ShowVolumeHud();
            }
        }

        private void SyncVolumeUi()
        {
            if (VolumeSlider == null || VolumeIconPath == null || VolumeHudIconPath == null || VolumeHudText == null)
            {
                return;
            }

            _isUpdatingVolumeUi = true;
            try
            {
                double pos = AudioEngine.Instance.Volume;
                bool muted = AudioEngine.Instance.Muted || pos <= 0.001;

                VolumeSlider.Value = pos;
                int pct = (int)Math.Round(pos * 100);

                string iconKey = muted
                    ? "IconVolumeMuted"
                    : (pos <= 0.33 ? "IconVolumeLow" : (pos <= 0.66 ? "IconVolumeMedium" : "IconVolumeHigh"));

                if (TryFindResource(iconKey) is Geometry geom)
                {
                    VolumeIconPath.Data = geom;
                    VolumeHudIconPath.Data = geom;
                }
                VolumeHudText.Text = muted ? "Muted" : $"{pct}%";
            }
            finally
            {
                _isUpdatingVolumeUi = false;
            }
        }

        private void ScheduleVolumeSave()
        {
            if (_volumeSaveTimer == null)
            {
                _volumeSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                _volumeSaveTimer.Tick += (s, e) =>
                {
                    _volumeSaveTimer.Stop();
                    FlushVolumeSettings();
                };
            }
            _volumeSaveTimer.Stop();
            _volumeSaveTimer.Start();
        }

        private void FlushVolumeSettings()
        {
            try
            {
                _volumeSaveTimer?.Stop();
                var db = Database.Instance;
                db.SetSetting("volume", AudioEngine.Instance.Volume.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
                db.SetSetting("muted", AudioEngine.Instance.Muted ? "true" : "false");
            }
            catch { }
        }

        private void ShowVolumeHud()
        {
            VolumeHudBorder.Visibility = Visibility.Visible;
            Motion.AnimateOpacity(VolumeHudBorder, 1.0, Motion.QuickDuration, Motion.EaseOut);

            if (_volumeHudTimer == null)
            {
                _volumeHudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
                _volumeHudTimer.Tick += (s, e) =>
                {
                    _volumeHudTimer.Stop();
                    Motion.AnimateOpacity(VolumeHudBorder, 0.0, Motion.ExitDuration, Motion.EaseIn, () =>
                    {
                        if (VolumeHudBorder.Opacity < 0.01)
                        {
                            VolumeHudBorder.Visibility = Visibility.Collapsed;
                        }
                    });
                };
            }
            _volumeHudTimer.Stop();
            _volumeHudTimer.Start();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_isModalDialogOpen) return;
            if (Keyboard.FocusedElement is TextBoxBase || Keyboard.FocusedElement is PasswordBox) return;

            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            bool inList = QueueListBox.IsKeyboardFocusWithin || PlaylistsListBox.IsKeyboardFocusWithin;

            if (e.Key == Key.Escape)
            {
                if (EqDialogOverlay.Visibility == Visibility.Visible)
                {
                    CloseEq_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (_isQueuePaneOpen || _isLyricsPaneOpen)
                {
                    SetPanelState(false, false);
                    e.Handled = true;
                }
                return;
            }

            if (e.Key == Key.F1 || (e.Key == Key.OemQuestion && shift))
            {
                ShowKeyboardShortcutsDialog();
                e.Handled = true;
                return;
            }

            if (ctrl && e.Key == Key.O)
            {
                ScanFolder_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }

            // Do not hijack arrow keys or Space/Enter while a list has keyboard focus
            if (inList && (e.Key == Key.Up || e.Key == Key.Down || e.Key == Key.Left || e.Key == Key.Right || e.Key == Key.Space || e.Key == Key.Enter))
            {
                return;
            }

            switch (e.Key)
            {
                case Key.Space:
                    PlayPauseButton_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    break;
                case Key.Left:
                    if (ctrl) PreviousButton_Click(this, new RoutedEventArgs());
                    else SeekBySeconds(shift ? -30.0 : -5.0);
                    e.Handled = true;
                    break;
                case Key.Right:
                    if (ctrl) NextButton_Click(this, new RoutedEventArgs());
                    else SeekBySeconds(shift ? 30.0 : 5.0);
                    e.Handled = true;
                    break;
                case Key.Up:
                    AdjustVolumeBy(0.05, showHud: true);
                    e.Handled = true;
                    break;
                case Key.Down:
                    AdjustVolumeBy(-0.05, showHud: true);
                    e.Handled = true;
                    break;
                case Key.M:
                    ToggleMute();
                    ShowVolumeHud();
                    e.Handled = true;
                    break;
                case Key.S:
                    ShuffleButton_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    break;
                case Key.R:
                    RepeatButton_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    break;
                case Key.L:
                    LyricsToggleButton_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    break;
                case Key.Q:
                    QueueToggleButton_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    break;
                case Key.E:
                    if (EqDialogOverlay.Visibility == Visibility.Visible)
                        CloseEq_Click(this, new RoutedEventArgs());
                    else
                        EqualizerButton_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    break;
            }
        }

        private void SeekBySeconds(double deltaSeconds)
        {
            double duration = AudioEngine.Instance.Duration.TotalSeconds;
            if (duration <= 0) return;

            double target = Math.Clamp(AudioEngine.Instance.Position.TotalSeconds + deltaSeconds, 0.0, duration);
            AudioEngine.Instance.Position = TimeSpan.FromSeconds(target);
            WaveformBar.Progress = target / duration;
            CurrentTimeText.Text = FormatTime(target);
            RemainingTimeText.Text = "-" + FormatTime(Math.Max(0, duration - target));
        }

        private void ShowKeyboardShortcutsDialog()
        {
            var dialog = CreateStyledDialogWindow("Keyboard Shortcuts", 420, null, out var grid);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var titleTxt = new TextBlock
            {
                Text = "Keyboard Shortcuts",
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                FontSize = 16,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 14)
            };
            Grid.SetRow(titleTxt, 0);
            grid.Children.Add(titleTxt);

            var shortcuts = new (string Keys, string Action)[]
            {
                ("Space", "Play / Pause"),
                ("Left / Right", "Seek -5s / +5s"),
                ("Shift + Left / Right", "Seek -30s / +30s"),
                ("Ctrl + Left / Right", "Previous / Next track"),
                ("Up / Down", "Volume +5% / -5%"),
                ("M", "Mute / Unmute"),
                ("S", "Toggle Shuffle"),
                ("R", "Toggle Repeat"),
                ("Q", "Toggle Play Queue"),
                ("L", "Toggle Lyrics"),
                ("E", "Toggle Equalizer"),
                ("Ctrl + O", "Open Folder"),
                ("F1 / ?", "Keyboard Shortcuts"),
                ("Esc", "Close popover, overlay, or panels")
            };

            var listPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
            foreach (var (keys, action) in shortcuts)
            {
                var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var keyBadge = new Border
                {
                    Background = (Brush)FindResource("HoverBrush"),
                    BorderBrush = (Brush)FindResource("SubtleOutlineBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 3, 8, 3),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                keyBadge.Child = new TextBlock
                {
                    Text = keys,
                    Foreground = (Brush)FindResource("TextPrimaryBrush"),
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold
                };
                Grid.SetColumn(keyBadge, 0);
                row.Children.Add(keyBadge);

                var actionTxt = new TextBlock
                {
                    Text = action,
                    Foreground = (Brush)FindResource("TextSecondaryBrush"),
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(actionTxt, 1);
                row.Children.Add(actionTxt);

                listPanel.Children.Add(row);
            }
            Grid.SetRow(listPanel, 1);
            grid.Children.Add(listPanel);

            var btnClose = new Button
            {
                Content = "Close",
                Style = (Style)FindResource("AccentTextButtonStyle"),
                Height = 36,
                IsDefault = true,
                IsCancel = true
            };
            btnClose.Click += (s, ev) => dialog.Close();
            Grid.SetRow(btnClose, 2);
            grid.Children.Add(btnClose);

            _isModalDialogOpen = true;
            try
            {
                dialog.ShowDialog();
            }
            finally
            {
                _isModalDialogOpen = false;
            }
        }

        #endregion

        #region Utilities

        private string FormatTime(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
                return "0:00";

            int min = (int)(seconds / 60);
            int sec = (int)(seconds % 60);
            return $"{min}:{sec:D2}";
        }

        #endregion
    }
}
