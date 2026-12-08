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
        private (List<Track> Queue, List<Track> Browsed, int Index)? _undoClearSnapshot;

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

            // Load saved settings & library session
            RestoreSession();
            InitializePlaylists();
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

            // Restore panel open states (applied in SourceInitialized)
            _restoredQueueOpen = db.GetSetting("queue_open", "false") == "true";
            _restoredLyricsOpen = db.GetSetting("lyrics_open", "false") == "true";

            // Restore saved queue & playback position (paused)
            double.TryParse(db.GetSetting("last_position_sec", "0"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _restoredPositionSec);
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
                        ApplyRestoredPositionVisuals(_queue[index]);
                    }
                }
                else
                {
                    ShowWelcomeScreen();
                }
            }
            else
            {
                string lastScannedFolder = db.GetSetting("last_scanned_folder", "");
                if (!string.IsNullOrEmpty(lastScannedFolder) && Directory.Exists(lastScannedFolder))
                {
                    LoadTracksFromCache();
                    if (int.TryParse(db.GetSetting("last_track_id", "0"), out int lastTrackId) && lastTrackId > 0)
                    {
                        int index = _queue.FindIndex(t => t.Id == lastTrackId);
                        if (index >= 0)
                        {
                            SelectTrack(index, playImmediately: false);
                            ApplyRestoredPositionVisuals(_queue[index]);
                        }
                    }
                }
                else
                {
                    ShowWelcomeScreen();
                }
            }
        }

        private void LoadTracksFromCache()
        {
            var tracks = Database.Instance.GetTracks();
            if (tracks.Count > 0)
            {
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

                _queue = tracks;
                _currentTrackIndex = 0;

                WelcomePanel.Visibility = Visibility.Collapsed;
                AlbumArtBorder.Visibility = Visibility.Visible;
                TrackInfoPanel.Visibility = Visibility.Visible;
                WaveformBar.Visibility = Visibility.Visible;
                TimeLabelsPanel.Visibility = Visibility.Visible;
                PlaybackControlsPanel.Visibility = Visibility.Visible;
                BottomToolbarPanel.Visibility = Visibility.Visible;

                // Force full garbage collection after database restoration/migration
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                SelectTrack(0, playImmediately: false);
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

        private void ScanFolder_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select Music Directory"
            };

            if (dialog.ShowDialog() == true)
            {
                string path = dialog.FolderName;
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                {
                    ScanAndCacheFolder(path);
                }
            }
        }

        private void ApplyRestoredPositionVisuals(Track track)
        {
            if (_restoredPositionSec > 0 && track.Duration > 0 && _restoredPositionSec < track.Duration)
            {
                WaveformBar.DurationSeconds = track.Duration;
                WaveformBar.Progress = _restoredPositionSec / track.Duration;
                CurrentTimeText.Text = FormatTime(_restoredPositionSec);
                RemainingTimeText.Text = "-" + FormatTime(Math.Max(0, track.Duration - _restoredPositionSec));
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

        private async System.Threading.Tasks.Task ProcessDroppedItemsAsync(string[] paths)
        {
            ScanProgressBar.Visibility = Visibility.Visible;
            int nextId = (_queue.Count > 0) ? (_queue.Max(t => t.Id) + 1) : 1;
            bool wasQueueEmpty = _queue.Count == 0;

            var newTracks = await System.Threading.Tasks.Task.Run(() =>
            {
                var result = new List<Track>();
                var extensions = new[] { ".mp3", ".wav", ".flac", ".ogg", ".opus", ".m4a", ".aac", ".wma" };
                var filesToProcess = new List<string>();

                foreach (var path in paths)
                {
                    if (Directory.Exists(path))
                    {
                        try
                        {
                            var dirFiles = Directory.GetFiles(path, "*.*", SearchOption.AllDirectories)
                                .Where(f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
                            filesToProcess.AddRange(dirFiles);
                        }
                        catch { }
                    }
                    else if (File.Exists(path) && extensions.Contains(Path.GetExtension(path).ToLowerInvariant()))
                    {
                        filesToProcess.Add(path);
                    }
                }

                int idCounter = nextId;
                foreach (var file in filesToProcess)
                {
                    try
                    {
                        using var tagFile = TagLib.File.Create(file);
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
                        result.Add(new Track
                        {
                            Id = idCounter++,
                            Path = file,
                            FileName = Path.GetFileName(file),
                            Title = title,
                            Artist = artist,
                            Album = album,
                            Duration = duration,
                            CoverArt = cachedCoverPath,
                            SizeBytes = fileInfo.Length,
                            ModifiedAt = new DateTimeOffset(fileInfo.LastWriteTimeUtc).ToUnixTimeSeconds(),
                            AddedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                        });
                    }
                    catch { }
                }

                return result;
            });

            ScanProgressBar.Visibility = Visibility.Collapsed;

            if (newTracks.Count == 0)
            {
                ShowToast("No supported audio files found");
                return;
            }

            _queue.AddRange(newTracks);
            Database.Instance.SaveTracks(_queue);
            InitializePlaylists();

            if (wasQueueEmpty)
            {
                WelcomePanel.Visibility = Visibility.Collapsed;
                AlbumArtBorder.Visibility = Visibility.Visible;
                TrackInfoPanel.Visibility = Visibility.Visible;
                WaveformBar.Visibility = Visibility.Visible;
                TimeLabelsPanel.Visibility = Visibility.Visible;
                PlaybackControlsPanel.Visibility = Visibility.Visible;
                BottomToolbarPanel.Visibility = Visibility.Visible;

                _browsedQueue = new List<Track>(_queue);
                RefreshQueueListUi();
                SelectTrack(0, playImmediately: true);
            }
            else
            {
                var selected = PlaylistsListBox.SelectedItem as Playlist;
                if (selected != null && selected.Id == 9999)
                {
                    _browsedQueue = Database.Instance.GetTracks();
                    RefreshQueueListUi();
                }
            }

            ShowToast($"Added {newTracks.Count} track(s) to queue");
        }

        private string SaveThumbnail(byte[] imgData, string trackPath)
        {
            try
            {
                string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(trackPath))).Substring(0, 16);
                string targetPath = Path.Combine(Database.Instance.CoversDir, $"{hash}.jpg");

                if (File.Exists(targetPath))
                {
                    return targetPath;
                }

                using (var ms = new MemoryStream(imgData))
                {
                    var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    if (decoder.Frames.Count == 0) return null;
                    var frame = decoder.Frames[0];

                    double scaleX = 48.0 / frame.PixelWidth;
                    double scaleY = 48.0 / frame.PixelHeight;
                    var scale = new ScaleTransform(scaleX, scaleY);
                    var resized = new TransformedBitmap(frame, scale);

                    var encoder = new JpegBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(resized));

                    using (var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write))
                    {
                        encoder.Save(fs);
                    }
                }

                return targetPath;
            }
            catch
            {
                return null;
            }
        }

        private void ScanAndCacheFolder(string folderPath)
        {
            var tracks = new List<Track>();
            var extensions = new[] { ".mp3", ".wav", ".flac", ".ogg", ".opus", ".m4a", ".aac", ".wma" };
            
            try
            {
                var files = Directory.GetFiles(folderPath, "*.*", SearchOption.AllDirectories)
                                     .Where(f => extensions.Contains(Path.GetExtension(f).ToLower()))
                                     .ToList();

                int id = 1;
                foreach (string file in files)
                {
                    try
                    {
                        using (var tagFile = TagLib.File.Create(file))
                        {
                            string title = tagFile.Tag.Title;
                            if (string.IsNullOrEmpty(title))
                            {
                                title = Path.GetFileNameWithoutExtension(file);
                            }

                            string artist = tagFile.Tag.FirstPerformer;
                            if (string.IsNullOrEmpty(artist)) artist = "Unknown Artist";

                            string album = tagFile.Tag.Album;
                            if (string.IsNullOrEmpty(album)) album = "Unknown Album";

                            double duration = tagFile.Properties.Duration.TotalSeconds;

                            // Cache cover art if exists
                            string cachedCoverPath = null;
                            if (tagFile.Tag.Pictures != null && tagFile.Tag.Pictures.Length > 0)
                            {
                                var picture = tagFile.Tag.Pictures[0];
                                byte[] imgData = picture.Data.Data;
                                cachedCoverPath = SaveThumbnail(imgData, file);
                            }

                            var fileInfo = new FileInfo(file);
                            long size = fileInfo.Length;
                            long modified = new DateTimeOffset(fileInfo.LastWriteTimeUtc).ToUnixTimeSeconds();
                            long added = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                            tracks.Add(new Track
                            {
                                Id = id++,
                                Path = file,
                                FileName = Path.GetFileName(file),
                                Title = title,
                                Artist = artist,
                                Album = album,
                                Duration = duration,
                                CoverArt = cachedCoverPath,
                                SizeBytes = size,
                                ModifiedAt = modified,
                                AddedAt = added
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Error scanning file {file}: {ex.Message}");
                    }
                }

                if (tracks.Count > 0)
                {
                    // Cache tracks
                    Database.Instance.SaveTracks(tracks);
                    Database.Instance.SetSetting("last_scanned_folder", folderPath);

                    _queue = tracks;
                    _currentTrackIndex = 0;

                    InitializePlaylists();

                    // Clean up massive allocation garbage from scanning files
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();

                    // Switch panels
                    WelcomePanel.Visibility = Visibility.Collapsed;
                    AlbumArtBorder.Visibility = Visibility.Visible;
                    TrackInfoPanel.Visibility = Visibility.Visible;
                    WaveformBar.Visibility = Visibility.Visible;
                    TimeLabelsPanel.Visibility = Visibility.Visible;
                    PlaybackControlsPanel.Visibility = Visibility.Visible;
                    BottomToolbarPanel.Visibility = Visibility.Visible;

                    // Play first song
                    SelectTrack(0, playImmediately: true);
                }
                else
                {
                    ShowCustomMessageBox("No audio files (.mp3, .wav, .flac, .ogg, .opus, .m4a, .aac, .wma) found in this folder.", "No Media Found", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                ShowCustomMessageBox("Failed to scan directory: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        #endregion

        #region Media Player Operations

        private void SelectTrack(int index, bool playImmediately)
        {
            if (_queue == null || _queue.Count == 0 || index < 0 || index >= _queue.Count) return;

            // Aggressively collect memory from the previous track
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            _currentTrackIndex = index;
            var track = _queue[_currentTrackIndex];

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
            WelcomePanel.Visibility = Visibility.Collapsed;
            AlbumArtBorder.Visibility = Visibility.Visible;
            TrackInfoPanel.Visibility = Visibility.Visible;
            WaveformBar.Visibility = Visibility.Visible;
            TimeLabelsPanel.Visibility = Visibility.Visible;
            PlaybackControlsPanel.Visibility = Visibility.Visible;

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
                _smtcService.SetPlaybackStatus(playImmediately);
            }

            if (playImmediately)
            {
                try
                {
                    AudioEngine.Instance.PlayTrack(track.Path);
                    UpdatePlayPauseVisual(isPlaying: true);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Playback error for '{track.Path}': {ex.Message}");
                    UpdatePlayPauseVisual(isPlaying: false);
                    _smtcService?.SetPlaybackStatus(false);
                    ShowToast($"Cannot play \"{track.Title}\"");
                }
            }
            else
            {
                AudioEngine.Instance.Stop();
                UpdatePlayPauseVisual(isPlaying: false);
            }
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

        private (BitmapImage? cover, BitmapImage? backdrop) LoadCoverPair(string trackPath)
        {
            try
            {
                using (var tagFile = TagLib.File.Create(trackPath))
                {
                    if (tagFile.Tag.Pictures != null && tagFile.Tag.Pictures.Length > 0)
                    {
                        byte[] imgData = tagFile.Tag.Pictures[0].Data.Data;
                        var cover = DecodeBitmap(imgData, 200);
                        var backdrop = DecodeBitmap(imgData, 48);
                        return (cover, backdrop);
                    }
                }
            }
            catch
            {
                // Fallback
            }
            return (null, null);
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
            var (coverBitmap, backdropBitmap) = LoadCoverPair(track.Path);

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
                    using (var tagFile = TagLib.File.Create(track.Path))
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
                    var rand = new Random();
                    int nextIdx = rand.Next(_queue.Count);
                    if (nextIdx == _currentTrackIndex)
                    {
                        nextIdx = (nextIdx + 1) % _queue.Count;
                    }
                    SelectTrack(nextIdx, playImmediately: true);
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
            int prevIdx = _currentTrackIndex - 1;
            if (prevIdx < 0) prevIdx = _queue.Count - 1;
            SelectTrack(prevIdx, playImmediately: true);
        }

        private void NextButton_Click(object sender, RoutedEventArgs e)
        {
            if (_queue.Count == 0) return;
            int nextIdx = (_currentTrackIndex + 1) % _queue.Count;
            SelectTrack(nextIdx, playImmediately: true);
        }

        private void FavoriteButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
            {
                var track = _queue[_currentTrackIndex];
                Database.Instance.ToggleTrackInPlaylist("Favorites", track.Id);
                
                // Update visual state
                bool isFav = Database.Instance.IsTrackInPlaylist("Favorites", track.Id);
                UpdateFavoriteStarVisual(isFav);

                // If we are currently viewing the "Favorites" playlist, refresh the queue
                if (PlaylistsListBox.SelectedItem is Playlist selected && selected.Name == "Favorites")
                {
                    var allTracks = Database.Instance.GetTracks();
                    var playlists = Database.Instance.GetPlaylists();
                    var updatedFav = playlists.Find(p => p.Name == "Favorites") ?? selected;
                    var trackIds = updatedFav.TrackIds ?? new List<int>();
                    _queue = allTracks.Where(t => trackIds.Contains(t.Id)).ToList();
                    QueueListBox.ItemsSource = null;
                    QueueListBox.ItemsSource = _queue;
                    PlayQueueHeaderTitle.Text = $"Play Queue ({_queue.Count})";
                }
            }
        }

        private void InitializePlaylists()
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

            PlaylistsListBox.ItemsSource = items;
            PlaylistsListBox.SelectedIndex = 0;
        }

        private void PlaylistsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PlaylistsListBox.SelectedItem is Playlist selectedPlaylist)
            {
                var allTracks = Database.Instance.GetTracks();
                
                if (selectedPlaylist.Id == 9999) // All Songs
                {
                    _browsedQueue = allTracks;
                }
                else
                {
                    // Refresh the playlist reference from database to get latest track IDs
                    var playlists = Database.Instance.GetPlaylists();
                    var currentPlaylist = playlists.Find(p => p.Id == selectedPlaylist.Id) ?? selectedPlaylist;
                    var trackIds = currentPlaylist.TrackIds ?? new List<int>();
                    _browsedQueue = allTracks.Where(t => trackIds.Contains(t.Id)).ToList();
                }

                QueueListBox.ItemsSource = null;
                QueueListBox.ItemsSource = _browsedQueue;

                PlayQueueHeaderTitle.Text = $"Play Queue ({_browsedQueue.Count})";
            }
        }

        private void PlayPlaylist_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            var playlist = (Playlist)button.Tag;
            if (playlist == null) return;

            var allTracks = Database.Instance.GetTracks();
            List<Track> playlistTracks;

            if (playlist.Id == 9999) // All Songs
            {
                playlistTracks = allTracks;
            }
            else
            {
                var playlists = Database.Instance.GetPlaylists();
                var currentPlaylist = playlists.Find(p => p.Id == playlist.Id) ?? playlist;
                var trackIds = currentPlaylist.TrackIds ?? new List<int>();
                playlistTracks = allTracks.Where(t => trackIds.Contains(t.Id)).ToList();
            }

            if (playlistTracks.Count > 0)
            {
                // Load into active queue and browsed queue
                _queue = playlistTracks;
                _browsedQueue = playlistTracks;
                QueueListBox.ItemsSource = null;
                QueueListBox.ItemsSource = _browsedQueue;
                PlayQueueHeaderTitle.Text = $"Play Queue ({_browsedQueue.Count})";

                // Play first song
                SelectTrack(0, playImmediately: true);
            }
            else
            {
                ShowCustomMessageBox("This playlist has no songs.", "Empty Playlist", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void OptionsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentTrackIndex < 0 || _currentTrackIndex >= _queue.Count) return;
            var track = _queue[_currentTrackIndex];

            var contextMenu = new ContextMenu();

            // Menu Item 1: Details
            var itemDetails = new MenuItem { Header = "Song Details" };
            itemDetails.Click += (s, ev) =>
            {
                ShowCustomMessageBox($"File: {track.FileName}\nPath: {track.Path}\nSize: {track.SizeBytes / (1024f * 1024f):F2} MB", "Song Details", MessageBoxButton.OK, MessageBoxImage.Information);
            };
            contextMenu.Items.Add(itemDetails);

         //   contextMenu.Items.Add(new Separator());

            // Menu Item 2: Add to Playlist
            var itemAddToPlaylist = new MenuItem { Header = "Add to Playlist" };

            // Option to Create a Playlist right from the context menu
            var itemCreatePlaylist = new MenuItem { Header = "Create Playlist" };
            itemCreatePlaylist.Click += (s, ev) =>
            {
                string name = PromptForPlaylistName();
                if (string.IsNullOrEmpty(name)) return;

                var freshPlaylists = Database.Instance.GetPlaylists();
                if (freshPlaylists.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    ShowCustomMessageBox($"A playlist named \"{name}\" already exists.", "Duplicate Playlist", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var newPlaylist = new Playlist
                {
                    Id = freshPlaylists.Count > 0 ? freshPlaylists.Max(p => p.Id) + 1 : 1,
                    Name = name,
                    CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    TrackIds = new List<int> { track.Id } // Add the song immediately
                };
                freshPlaylists.Add(newPlaylist);
                Database.Instance.SavePlaylists(freshPlaylists);

                InitializePlaylists();

                // Select the newly created playlist in the UI
                for (int i = 0; i < PlaylistsListBox.Items.Count; i++)
                {
                    if (PlaylistsListBox.Items[i] is Playlist pl && pl.Id == newPlaylist.Id)
                    {
                        PlaylistsListBox.SelectedIndex = i;
                        break;
                    }
                }
            };
            itemAddToPlaylist.Items.Add(itemCreatePlaylist);
            
            var playlists = Database.Instance.GetPlaylists();
            foreach (var p in playlists)
            {
                // Exclude "Library" and "Favorites" from addition list (Favorites has a dedicated star button)
                if (p.Name == "Library" || p.Name == "Favorites") continue;

                var playlistItem = new MenuItem { Header = p.Name, Tag = p };
                playlistItem.Click += (s, ev) =>
                {
                    var clickedMenu = (MenuItem)s;
                    var targetPlaylist = (Playlist)clickedMenu.Tag;
                    if (targetPlaylist != null)
                    {
                        // Reload playlists from database to avoid stale references
                        var freshPlaylists = Database.Instance.GetPlaylists();
                        var dbPlaylist = freshPlaylists.Find(x => x.Id == targetPlaylist.Id);
                        if (dbPlaylist != null)
                        {
                            if (!dbPlaylist.TrackIds.Contains(track.Id))
                            {
                                dbPlaylist.TrackIds.Add(track.Id);
                                dbPlaylist.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                                Database.Instance.SavePlaylists(freshPlaylists);
                                
                                // Refresh browsed list if we are currently looking at this playlist
                                if (PlaylistsListBox.SelectedItem is Playlist selected && selected.Id == dbPlaylist.Id)
                                {
                                    var allTracks = Database.Instance.GetTracks();
                                    _browsedQueue = allTracks.Where(t => dbPlaylist.TrackIds.Contains(t.Id)).ToList();
                                    QueueListBox.ItemsSource = null;
                                    QueueListBox.ItemsSource = _browsedQueue;
                                    PlayQueueHeaderTitle.Text = $"Play Queue ({_browsedQueue.Count})";
                                }
                            }
                        }
                    }
                };
                itemAddToPlaylist.Items.Add(playlistItem);
            }

            contextMenu.Items.Add(itemAddToPlaylist);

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

            var itemShortcuts = new MenuItem { Header = "Keyboard Shortcuts" };
            itemShortcuts.Click += (s, ev) => ShowKeyboardShortcutsDialog();
            contextMenu.Items.Add(itemShortcuts);

            // Open context menu near the button
            var button = (Button)sender;
            contextMenu.PlacementTarget = button;
            contextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            contextMenu.IsOpen = true;
        }

        private void CreatePlaylist_Click(object sender, RoutedEventArgs e)
        {
            string name = PromptForPlaylistName();
            if (string.IsNullOrEmpty(name)) return;

            var playlists = Database.Instance.GetPlaylists();
            if (playlists.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                ShowCustomMessageBox($"A playlist named \"{name}\" already exists.", "Duplicate Playlist", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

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
            var button = (Button)sender;
            var playlist = (Playlist)button.Tag;
            if (playlist == null || !playlist.CanDelete) return;

            var result = ShowCustomMessageBox($"Are you sure you want to delete the playlist \"{playlist.Name}\"?", "Delete Playlist", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result == MessageBoxResult.Yes)
            {
                var playlists = Database.Instance.GetPlaylists();
                var p = playlists.Find(x => x.Id == playlist.Id);
                if (p != null)
                {
                    playlists.Remove(p);
                    Database.Instance.SavePlaylists(playlists);
                    InitializePlaylists();
                }
            }
        }

        private string PromptForPlaylistName()
        {
            var dialog = CreateStyledDialogWindow("Create Playlist", 340, null, out var grid);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var titleTxt = new TextBlock
            {
                Text = "New Playlist Name",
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
                Margin = new Thickness(0, 0, 0, 18)
            };
            textBox.Loaded += (s, ev) => textBox.Focus();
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
                Content = "Create",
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

        private void RefreshFolder_Click(object sender, RoutedEventArgs e)
        {
            string lastScannedFolder = Database.Instance.GetSetting("last_scanned_folder", "");
            if (string.IsNullOrEmpty(lastScannedFolder) || !Directory.Exists(lastScannedFolder))
            {
                ShowCustomMessageBox("No folder has been opened yet. Please open a folder first.", "Refresh Folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var extensions = new[] { ".mp3", ".wav", ".flac", ".ogg", ".opus", ".m4a", ".aac", ".wma" };
            
            try
            {
                var files = Directory.GetFiles(lastScannedFolder, "*.*", SearchOption.AllDirectories)
                                     .Where(f => extensions.Contains(Path.GetExtension(f).ToLower()))
                                     .ToList();

                var existingTracks = Database.Instance.GetTracks();
                var existingPaths = new HashSet<string>(existingTracks.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
                var newFiles = files.Where(f => !existingPaths.Contains(f)).ToList();

                if (newFiles.Count == 0)
                {
                    ShowCustomMessageBox("No new songs found in the folder.", "Refresh Folder", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                int nextId = existingTracks.Count > 0 ? existingTracks.Max(t => t.Id) + 1 : 1;
                var newTracks = new List<Track>();

                foreach (string file in newFiles)
                {
                    try
                    {
                        using (var tagFile = TagLib.File.Create(file))
                        {
                            string title = tagFile.Tag.Title;
                            if (string.IsNullOrEmpty(title))
                            {
                                title = Path.GetFileNameWithoutExtension(file);
                            }

                            string artist = tagFile.Tag.FirstPerformer;
                            if (string.IsNullOrEmpty(artist)) artist = "Unknown Artist";

                            string album = tagFile.Tag.Album;
                            if (string.IsNullOrEmpty(album)) album = "Unknown Album";

                            double duration = tagFile.Properties.Duration.TotalSeconds;

                            // Cache cover art if exists
                            string cachedCoverPath = null;
                            if (tagFile.Tag.Pictures != null && tagFile.Tag.Pictures.Length > 0)
                            {
                                var picture = tagFile.Tag.Pictures[0];
                                byte[] imgData = picture.Data.Data;
                                cachedCoverPath = SaveThumbnail(imgData, file);
                            }

                            var fileInfo = new FileInfo(file);
                            long size = fileInfo.Length;
                            long modified = new DateTimeOffset(fileInfo.LastWriteTimeUtc).ToUnixTimeSeconds();
                            long added = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                            newTracks.Add(new Track
                            {
                                Id = nextId++,
                                Path = file,
                                FileName = Path.GetFileName(file),
                                Title = title,
                                Artist = artist,
                                Album = album,
                                Duration = duration,
                                CoverArt = cachedCoverPath,
                                SizeBytes = size,
                                ModifiedAt = modified,
                                AddedAt = added
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Error scanning file {file}: {ex.Message}");
                    }
                }

                if (newTracks.Count > 0)
                {
                    existingTracks.AddRange(newTracks);
                    Database.Instance.SaveTracks(existingTracks);

                    // Add new tracks to the active queue if they aren't already there
                    foreach (var track in newTracks)
                    {
                        if (!_queue.Any(t => t.Path.Equals(track.Path, StringComparison.OrdinalIgnoreCase)))
                        {
                            _queue.Add(track);
                        }
                    }

                    // If we are currently viewing the "All Songs" playlist, update _browsedQueue too
                    if (PlaylistsListBox.SelectedItem is Playlist p && p.Id == 9999)
                    {
                        foreach (var track in newTracks)
                        {
                            if (!_browsedQueue.Any(t => t.Path.Equals(track.Path, StringComparison.OrdinalIgnoreCase)))
                            {
                                _browsedQueue.Add(track);
                            }
                        }
                    }

                    // Refresh Queue UI
                    QueueListBox.ItemsSource = null;
                    QueueListBox.ItemsSource = _browsedQueue;
                    PlayQueueHeaderTitle.Text = $"Play Queue ({_browsedQueue.Count})";

                    // Clean up allocations from scanning files
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();

                    // If welcome screen was visible, transition to player UI
                    if (WelcomePanel.Visibility == Visibility.Visible)
                    {
                        WelcomePanel.Visibility = Visibility.Collapsed;
                        AlbumArtBorder.Visibility = Visibility.Visible;
                        TrackInfoPanel.Visibility = Visibility.Visible;
                        WaveformBar.Visibility = Visibility.Visible;
                        TimeLabelsPanel.Visibility = Visibility.Visible;
                        PlaybackControlsPanel.Visibility = Visibility.Visible;
                        BottomToolbarPanel.Visibility = Visibility.Visible;

                        _queue = existingTracks;
                        _currentTrackIndex = 0;
                        InitializePlaylists();
                        SelectTrack(0, playImmediately: true);
                    }

                    ShowCustomMessageBox($"Successfully added {newTracks.Count} new song(s) to the queue.", "Refresh Folder", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    ShowCustomMessageBox("No new songs could be read.", "Refresh Folder", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                ShowCustomMessageBox("Failed to refresh folder: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ClearCache_Click(object sender, RoutedEventArgs e)
        {
            var result = ShowCustomMessageBox("Are you sure you want to clear the track cache and local cover thumbnails? Your playlists will be preserved.", "Clear Cache", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result == MessageBoxResult.Yes)
            {
                // Stop playback
                AudioEngine.Instance.Stop();
                _currentTrackIndex = -1;
                
                // Clear active queues
                _queue = new List<Track>();
                _browsedQueue = new List<Track>();
                QueueListBox.ItemsSource = null;
                PlayQueueHeaderTitle.Text = "Play Queue (0)";

                // Clear tracks in database
                Database.Instance.SaveTracks(new List<Track>());
                
                // Clear settings
                Database.Instance.SetSetting("last_scanned_folder", "");
                Database.Instance.SetSetting("last_track_id", "");

                // Delete local thumbnail and waveform cache files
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
                ShowCustomMessageBox("Cache cleared successfully.", "Clear Cache", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void ShowWelcomeScreen()
        {
            WelcomePanel.Visibility = Visibility.Visible;
            AlbumArtBorder.Visibility = Visibility.Collapsed;
            TrackInfoPanel.Visibility = Visibility.Collapsed;
            WaveformBar.Visibility = Visibility.Collapsed;
            TimeLabelsPanel.Visibility = Visibility.Collapsed;
            PlaybackControlsPanel.Visibility = Visibility.Collapsed;

            // Hide bottom toolbar panels (Equalizer and Lyrics icons)
            BottomToolbarPanel.Visibility = Visibility.Collapsed;

            // Clear background and album art images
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
                if (_queue == _browsedQueue && _currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
                {
                    QueueListBox.SelectedItem = _queue[_currentTrackIndex];
                    QueueListBox.ScrollIntoView(_queue[_currentTrackIndex]);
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

            if (QueueListBox.SelectedItem is Track selectedTrack)
            {
                if (_queue != _browsedQueue)
                {
                    _queue = _browsedQueue;
                }

                int actualIndex = _queue.IndexOf(selectedTrack);
                if (actualIndex >= 0 && actualIndex != _currentTrackIndex)
                {
                    SelectTrack(actualIndex, playImmediately: true);
                }
            }
        }

        private void RemoveFromQueue_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            var track = (Track)button.Tag;
            if (track == null) return;

            int idx = _browsedQueue.IndexOf(track);
            if (idx < 0) return;

            var container = QueueListBox.ItemContainerGenerator.ContainerFromIndex(idx) as ListBoxItem;
            var dur = Motion.Duration(180);
            if (container != null && dur > TimeSpan.Zero)
            {
                var scale = new ScaleTransform(1.0, 1.0);
                container.RenderTransformOrigin = new Point(0.5, 0.0);
                container.RenderTransform = scale;

                var fadeAnim = new DoubleAnimation(1.0, 0.0, dur) { EasingFunction = Motion.EaseIn };
                var scaleAnim = new DoubleAnimation(1.0, 0.0, dur) { EasingFunction = Motion.EaseIn };
                fadeAnim.Completed += (s, ev) => CompleteRemoveFromQueue(track);

                container.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            }
            else
            {
                CompleteRemoveFromQueue(track);
            }
        }

        private void CompleteRemoveFromQueue(Track track)
        {
            int idx = _browsedQueue.IndexOf(track);
            if (idx >= 0)
            {
                _browsedQueue.RemoveAt(idx);
                
                // Persist removal to the database if viewing a specific playlist
                if (PlaylistsListBox.SelectedItem is Playlist selectedPlaylist && selectedPlaylist.Id != 9999)
                {
                    var playlists = Database.Instance.GetPlaylists();
                    var dbPlaylist = playlists.Find(p => p.Id == selectedPlaylist.Id);
                    if (dbPlaylist != null)
                    {
                        dbPlaylist.TrackIds.Remove(track.Id);
                        dbPlaylist.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        Database.Instance.SavePlaylists(playlists);
                    }
                }

                // If active playing queue is the same, also update it
                if (_queue == _browsedQueue)
                {
                    // Adjust current track index if necessary
                    if (idx < _currentTrackIndex)
                    {
                        _currentTrackIndex--;
                    }
                    else if (idx == _currentTrackIndex)
                    {
                        // Playing track was removed, play the next one if possible
                        if (_queue.Count > 0)
                        {
                            _currentTrackIndex = _currentTrackIndex % _queue.Count;
                            SelectTrack(_currentTrackIndex, playImmediately: AudioEngine.Instance.IsPlaying);
                        }
                        else
                        {
                            AudioEngine.Instance.Stop();
                            _currentTrackIndex = -1;
                            
                            // Show welcome screen
                            WelcomePanel.Visibility = Visibility.Visible;
                            AlbumArtBorder.Visibility = Visibility.Collapsed;
                            TrackInfoPanel.Visibility = Visibility.Collapsed;
                            WaveformBar.Visibility = Visibility.Collapsed;
                            TimeLabelsPanel.Visibility = Visibility.Collapsed;
                            PlaybackControlsPanel.Visibility = Visibility.Collapsed;
                        }
                    }
                }

                // Refresh queue items source
                RefreshQueueListUi();
            }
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
            ApplyShuffleRepeatVisuals();
        }

        private void RepeatButton_Click(object sender, RoutedEventArgs e)
        {
            _isRepeat = !_isRepeat;
            ApplyShuffleRepeatVisuals();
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

                if (_queue == _browsedQueue && _currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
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

            _undoClearSnapshot = (new List<Track>(_queue), new List<Track>(_browsedQueue), _currentTrackIndex);
            AudioEngine.Instance.Stop();
            _currentTrackIndex = -1;
            _queue.Clear();
            _browsedQueue.Clear();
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

            _queue = snap.Queue;
            _browsedQueue = snap.Browsed;
            RefreshQueueListUi();

            if (_queue.Count > 0)
            {
                int idx = Math.Clamp(snap.Index, 0, _queue.Count - 1);
                WelcomePanel.Visibility = Visibility.Collapsed;
                AlbumArtBorder.Visibility = Visibility.Visible;
                TrackInfoPanel.Visibility = Visibility.Visible;
                WaveformBar.Visibility = Visibility.Visible;
                TimeLabelsPanel.Visibility = Visibility.Visible;
                PlaybackControlsPanel.Visibility = Visibility.Visible;
                BottomToolbarPanel.Visibility = Visibility.Visible;
                SelectTrack(idx, playImmediately: false);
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

            Track? currentPlaying = (_queue == _browsedQueue && _currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
                ? _queue[_currentTrackIndex]
                : null;

            _browsedQueue.RemoveAt(oldIdx);
            _browsedQueue.Insert(targetIdx, draggedTrack);

            if (currentPlaying != null)
            {
                _currentTrackIndex = _queue.IndexOf(currentPlaying);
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

            var allTracks = Database.Instance.GetTracks();
            var playlistTracks = playlist.Id == 9999
                ? allTracks
                : allTracks.Where(t => playlist.TrackIds.Contains(t.Id)).ToList();

            if (playlistTracks.Count == 0) return;

            var menu = new ContextMenu();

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

            menu.IsOpen = true;
            e.Handled = true;
        }

        private void PlayTrackNext(Track track)
        {
            int insertIdx = (_currentTrackIndex >= 0 && _currentTrackIndex < _queue.Count)
                ? _currentTrackIndex + 1
                : 0;
            _queue.Insert(insertIdx, track);
            if (_browsedQueue == _queue)
            {
                RefreshQueueListUi();
            }
            ShowToast($"Playing \"{track.Title}\" next");
        }

        private void AddTracksToQueue(IEnumerable<Track> tracks)
        {
            var list = tracks.ToList();
            if (list.Count == 0) return;
            _queue.AddRange(list);
            if (_browsedQueue == _queue)
            {
                RefreshQueueListUi();
            }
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
