using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace AmberolWpf.Helpers
{
    /// <summary>
    /// Counts CompositionTarget.Rendering ticks per second and updates the window title
    /// when compiled in DEBUG or when AMBEROL_FPS=1 is set.
    /// </summary>
    public sealed class FpsCounter : IDisposable
    {
        private readonly Window _window;
        private readonly string _baseTitle;
        private readonly Stopwatch _stopwatch = new Stopwatch();
        private int _frameCount;
        private bool _attached;

        public static bool IsEnabled
        {
            get
            {
#if DEBUG
                return true;
#else
                return string.Equals(
                    Environment.GetEnvironmentVariable("AMBEROL_FPS"),
                    "1",
                    StringComparison.Ordinal);
#endif
            }
        }

        public double CurrentFps { get; private set; }

        public FpsCounter(Window window)
        {
            _window = window;
            _baseTitle = string.IsNullOrEmpty(window.Title) ? "Amberol" : window.Title;

            if (IsEnabled)
            {
                _stopwatch.Start();
                CompositionTarget.Rendering += OnRendering;
                _attached = true;
            }
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            _frameCount++;
            double elapsedSeconds = _stopwatch.Elapsed.TotalSeconds;
            if (elapsedSeconds >= 1.0)
            {
                CurrentFps = _frameCount / elapsedSeconds;
                _window.Title = $"{_baseTitle} ({CurrentFps:F1} FPS)";
                _frameCount = 0;
                _stopwatch.Restart();
            }
        }

        public void Dispose()
        {
            if (_attached)
            {
                CompositionTarget.Rendering -= OnRendering;
                _attached = false;
                _stopwatch.Stop();
            }
        }
    }
}
