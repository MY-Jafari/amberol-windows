using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AmberolWpf.Controls
{
    /// <summary>
    /// Single-pass DrawingContext waveform seek bar with drag-seeking, hover marker, and reveal animation.
    /// </summary>
    public class WaveformControl : FrameworkElement
    {
        private static readonly Brush DefaultActiveBrush;
        private static readonly Brush DefaultInactiveBrush;
        private static readonly Brush HoverLineBrush;

        static WaveformControl()
        {
            var active = new SolidColorBrush(Color.FromArgb(242, 255, 255, 255)); // 95% white
            active.Freeze();
            DefaultActiveBrush = active;

            var inactive = new SolidColorBrush(Color.FromArgb(61, 255, 255, 255)); // 24% white
            inactive.Freeze();
            DefaultInactiveBrush = inactive;

            var hoverLine = new SolidColorBrush(Color.FromArgb(115, 255, 255, 255)); // 45% white
            hoverLine.Freeze();
            HoverLineBrush = hoverLine;
        }

        public static readonly DependencyProperty PeaksProperty = DependencyProperty.Register(
            nameof(Peaks), typeof(float[]), typeof(WaveformControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnPeaksChanged));

        public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
            nameof(Progress), typeof(double), typeof(WaveformControl),
            new FrameworkPropertyMetadata(0.0, OnProgressChanged, CoerceUnitDouble));

        public static readonly DependencyProperty BarWidthProperty = DependencyProperty.Register(
            nameof(BarWidth), typeof(double), typeof(WaveformControl),
            new FrameworkPropertyMetadata(3.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty BarGapProperty = DependencyProperty.Register(
            nameof(BarGap), typeof(double), typeof(WaveformControl),
            new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ActiveBrushProperty = DependencyProperty.Register(
            nameof(ActiveBrush), typeof(Brush), typeof(WaveformControl),
            new FrameworkPropertyMetadata(DefaultActiveBrush, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty InactiveBrushProperty = DependencyProperty.Register(
            nameof(InactiveBrush), typeof(Brush), typeof(WaveformControl),
            new FrameworkPropertyMetadata(DefaultInactiveBrush, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty IsLoadingProperty = DependencyProperty.Register(
            nameof(IsLoading), typeof(bool), typeof(WaveformControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnIsLoadingChanged));

        public static readonly DependencyProperty RevealProgressProperty = DependencyProperty.Register(
            nameof(RevealProgress), typeof(double), typeof(WaveformControl),
            new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ShimmerPhaseProperty = DependencyProperty.Register(
            nameof(ShimmerPhase), typeof(double), typeof(WaveformControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty DurationSecondsProperty = DependencyProperty.Register(
            nameof(DurationSeconds), typeof(double), typeof(WaveformControl),
            new FrameworkPropertyMetadata(0.0));

        public float[]? Peaks
        {
            get => (float[]?)GetValue(PeaksProperty);
            set => SetValue(PeaksProperty, value);
        }

        public double Progress
        {
            get => (double)GetValue(ProgressProperty);
            set => SetValue(ProgressProperty, value);
        }

        public double BarWidth
        {
            get => (double)GetValue(BarWidthProperty);
            set => SetValue(BarWidthProperty, value);
        }

        public double BarGap
        {
            get => (double)GetValue(BarGapProperty);
            set => SetValue(BarGapProperty, value);
        }

        public Brush ActiveBrush
        {
            get => (Brush)GetValue(ActiveBrushProperty);
            set => SetValue(ActiveBrushProperty, value);
        }

        public Brush InactiveBrush
        {
            get => (Brush)GetValue(InactiveBrushProperty);
            set => SetValue(InactiveBrushProperty, value);
        }

        public bool IsLoading
        {
            get => (bool)GetValue(IsLoadingProperty);
            set => SetValue(IsLoadingProperty, value);
        }

        public double RevealProgress
        {
            get => (double)GetValue(RevealProgressProperty);
            set => SetValue(RevealProgressProperty, value);
        }

        public double ShimmerPhase
        {
            get => (double)GetValue(ShimmerPhaseProperty);
            set => SetValue(ShimmerPhaseProperty, value);
        }

        public double DurationSeconds
        {
            get => (double)GetValue(DurationSecondsProperty);
            set => SetValue(DurationSecondsProperty, value);
        }

        public event EventHandler<double>? SeekRequested;
        public event EventHandler<double>? SeekPreviewChanged;

        private int _lastPlayedBars = -1;
        private bool _isDragging;
        private double _dragProgress;
        private bool _isHovering;
        private double _hoverX;

        private Popup? _timePopup;
        private TextBlock? _timePopupText;

        public WaveformControl()
        {
            Cursor = Cursors.Hand;
            SnapsToDevicePixels = true;
            UseLayoutRounding = true;
        }

        private static object CoerceUnitDouble(DependencyObject d, object baseValue)
        {
            return Math.Clamp((double)baseValue, 0.0, 1.0);
        }

        private static void OnPeaksChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is WaveformControl control)
            {
                control._lastPlayedBars = -1;
                if (e.NewValue is float[])
                {
                    control.StopShimmerAnimation();
                    control.StartRevealAnimation();
                }
            }
        }

        private static void OnIsLoadingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is WaveformControl control)
            {
                if ((bool)e.NewValue && control.Peaks == null)
                {
                    control.StartShimmerAnimation();
                }
                else
                {
                    control.StopShimmerAnimation();
                }
            }
        }

        private static void OnProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is WaveformControl control && !control._isDragging)
            {
                int barCount = control.ComputeBarCount(control.ActualWidth);
                int playedBars = (int)Math.Round((double)e.NewValue * barCount);
                if (playedBars != control._lastPlayedBars)
                {
                    control._lastPlayedBars = playedBars;
                    control.InvalidateVisual();
                }
            }
        }

        private void StartRevealAnimation()
        {
            if (!SystemParameters.ClientAreaAnimation)
            {
                BeginAnimation(RevealProgressProperty, null);
                RevealProgress = 1.0;
                return;
            }

            var anim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(350))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            BeginAnimation(RevealProgressProperty, anim);
        }

        private void StartShimmerAnimation()
        {
            if (!SystemParameters.ClientAreaAnimation)
            {
                BeginAnimation(ShimmerPhaseProperty, null);
                ShimmerPhase = 0.0;
                return;
            }

            var anim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(1200))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            BeginAnimation(ShimmerPhaseProperty, anim);
        }

        private void StopShimmerAnimation()
        {
            BeginAnimation(ShimmerPhaseProperty, null);
        }

        private int ComputeBarCount(double width)
        {
            if (width <= 0) return 1;
            double bw = Math.Max(1.0, BarWidth);
            double gap = Math.Max(0.0, BarGap);
            return Math.Max(1, (int)Math.Floor((width + gap) / (bw + gap)));
        }

        protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters)
        {
            // Ensure transparent background areas still receive mouse events
            return new PointHitTestResult(this, hitTestParameters.HitPoint);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double width = ActualWidth;
            double height = ActualHeight;
            if (width <= 0 || height <= 0) return;

            double bw = Math.Max(1.0, BarWidth);
            double gap = Math.Max(0.0, BarGap);
            double step = bw + gap;
            int barCount = ComputeBarCount(width);

            double totalBarsWidth = barCount * bw + (barCount - 1) * gap;
            double startX = (width - totalBarsWidth) * 0.5;
            double radius = bw * 0.5;
            double maxBarHeight = Math.Max(4.0, height * 0.72);

            float[]? peaks = Peaks;
            double displayProgress = _isDragging ? _dragProgress : Progress;
            int playedBars = (int)Math.Round(displayProgress * barCount);
            _lastPlayedBars = playedBars;

            Brush active = ActiveBrush ?? DefaultActiveBrush;
            Brush inactive = InactiveBrush ?? DefaultInactiveBrush;
            double reveal = RevealProgress;
            bool loadingShimmer = peaks == null && IsLoading;
            double shimmer = ShimmerPhase;

            for (int i = 0; i < barCount; i++)
            {
                double amplitude;
                if (peaks != null && peaks.Length > 0)
                {
                    int startIdx = (i * peaks.Length) / barCount;
                    int endIdx = Math.Max(startIdx + 1, ((i + 1) * peaks.Length) / barCount);
                    float maxVal = 0f;
                    for (int p = startIdx; p < endIdx && p < peaks.Length; p++)
                    {
                        if (peaks[p] > maxVal) maxVal = peaks[p];
                    }

                    double targetHeight = Math.Max(4.0, maxVal * maxBarHeight);
                    double barReveal = Math.Clamp((reveal * 1.35) - (i / (double)barCount) * 0.35, 0.0, 1.0);
                    amplitude = 4.0 + (targetHeight - 4.0) * barReveal;
                }
                else if (loadingShimmer)
                {
                    double pos = i / (double)barCount;
                    double wave = 0.5 + 0.5 * Math.Sin((pos - shimmer) * Math.PI * 4.0);
                    amplitude = 4.0 + wave * 6.0;
                }
                else
                {
                    amplitude = 4.0;
                }

                double x = startX + i * step;
                double y = (height - amplitude) * 0.5;
                dc.DrawRoundedRectangle(i < playedBars ? active : inactive, null, new Rect(x, y, bw, amplitude), radius, radius);
            }

            if (_isHovering && DurationSeconds > 0 && !_isDragging)
            {
                double hx = Math.Clamp(_hoverX, 0.0, width - 1.0);
                dc.DrawRectangle(HoverLineBrush, null, new Rect(hx, height * 0.14, 1.0, height * 0.72));
            }
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (DurationSeconds <= 0 || ActualWidth <= 0) return;

            _isDragging = true;
            CaptureMouse();
            UpdateDragFromPoint(e.GetPosition(this));
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (ActualWidth <= 0) return;

            var pos = e.GetPosition(this);
            if (_isDragging)
            {
                UpdateDragFromPoint(pos);
            }
            else if (DurationSeconds > 0)
            {
                _isHovering = true;
                _hoverX = Math.Clamp(pos.X, 0.0, ActualWidth);
                double ratio = _hoverX / ActualWidth;
                ShowTimePopup(_hoverX, ratio * DurationSeconds);
                InvalidateVisual();
            }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!_isDragging) return;

            UpdateDragFromPoint(e.GetPosition(this));
            _isDragging = false;
            ReleaseMouseCapture();

            if (!_isHovering)
            {
                HideTimePopup();
            }

            SeekRequested?.Invoke(this, _dragProgress);
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            _isHovering = false;
            if (!_isDragging)
            {
                HideTimePopup();
                InvalidateVisual();
            }
        }

        private void UpdateDragFromPoint(Point pos)
        {
            double clampedX = Math.Clamp(pos.X, 0.0, ActualWidth);
            _dragProgress = clampedX / ActualWidth;
            SeekPreviewChanged?.Invoke(this, _dragProgress);
            ShowTimePopup(clampedX, _dragProgress * DurationSeconds);
            InvalidateVisual();
        }

        private void EnsureTimePopup()
        {
            if (_timePopup != null) return;

            _timePopupText = new TextBlock
            {
                Foreground = Brushes.White,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold
            };

            var bg = TryFindResource("SurfaceElevatedBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(242, 23, 25, 35));
            var borderBrush = TryFindResource("OutlineBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(38, 255, 255, 255));

            var border = new Border
            {
                Background = bg,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 4, 8, 4),
                IsHitTestVisible = false,
                Child = _timePopupText
            };

            _timePopup = new Popup
            {
                AllowsTransparency = true,
                Focusable = false,
                Placement = PlacementMode.Relative,
                PlacementTarget = this,
                StaysOpen = true,
                Child = border
            };
        }

        private void ShowTimePopup(double x, double seconds)
        {
            if (DurationSeconds <= 0)
            {
                HideTimePopup();
                return;
            }

            EnsureTimePopup();
            if (_timePopup == null || _timePopupText == null) return;

            int totalSec = (int)Math.Max(0, Math.Round(seconds));
            int mins = totalSec / 60;
            int secs = totalSec % 60;
            _timePopupText.Text = $"{mins}:{secs:D2}";

            _timePopup.HorizontalOffset = Math.Clamp(x - 20.0, -8.0, Math.Max(0, ActualWidth - 36.0));
            _timePopup.VerticalOffset = -30.0;
            if (!_timePopup.IsOpen)
            {
                _timePopup.IsOpen = true;
            }
        }

        private void HideTimePopup()
        {
            if (_timePopup != null && _timePopup.IsOpen)
            {
                _timePopup.IsOpen = false;
            }
        }
    }
}
