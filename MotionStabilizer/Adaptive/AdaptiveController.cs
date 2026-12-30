using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using MotionStabilizer.Models;
using MotionStabilizer.Services;
using static MotionStabilizer.Services.Win32Interop;

namespace MotionStabilizer.Adaptive;

internal readonly record struct AdaptiveTarget(nint Window, nint Monitor, int X, int Y, int Width, int Height)
{
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref POINT point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();

    internal static bool Covers(MonitorInfo monitor, int x, int y, int w, int h) =>
        Math.Abs(x - monitor.X) <= 2 && Math.Abs(y - monitor.Y) <= 2 &&
        Math.Abs(w - monitor.Width) <= 2 && Math.Abs(h - monitor.Height) <= 2;

    internal bool StillFullscreen()
    {
        POINT origin = default;
        return GetForegroundWindow() == Window && GetClientRect(Window, out var rect) &&
            Math.Abs(rect.Right - Width) <= 2 && Math.Abs(rect.Bottom - Height) <= 2 &&
            ClientToScreen(Window, ref origin) && Math.Abs(origin.X - X) <= 2 && Math.Abs(origin.Y - Y) <= 2;
    }

    public static AdaptiveTarget Find(List<MonitorInfo> monitors)
    {
        nint window = GetForegroundWindow();
        if (window == 0 || !GetClientRect(window, out var rect)) return default;
        GetWindowThreadProcessId(window, out uint pid);
        GetWindowThreadProcessId(GetShellWindow(), out uint shell);
        if (pid == 0 || pid == shell || pid == Environment.ProcessId) return default;
        POINT origin = default;
        if (!ClientToScreen(window, ref origin)) return default;
        foreach (var m in monitors)
        {
            if (!Covers(m, origin.X, origin.Y, rect.Right, rect.Bottom)) continue;
            rect.Left = m.X;
            rect.Top = m.Y;
            rect.Right = m.X + m.Width;
            rect.Bottom = m.Y + m.Height;
            var monitor = MonitorFromRect(ref rect, 0);
            if (monitor != 0) return new(window, monitor, m.X, m.Y, m.Width, m.Height);
        }
        return default;
    }
}

internal sealed class MotionFeed
{
    private const double StaleSeconds = 0.17;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private long _lastFrame;
    private double _strength;
    public volatile bool Ready;
    public volatile bool Finished;
    public bool Failed { get; private set; }
    private readonly Action<MotionFeed> _changed;
    public double Strength => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastFrame)).TotalSeconds < StaleSeconds
        ? Volatile.Read(ref _strength) : 0;

    internal static bool NeedsWake(bool ready, double before, double after, double seconds) =>
        !ready || (after > 0 && (before == 0 || seconds >= StaleSeconds));

    public MotionFeed(AdaptiveTarget target, Action<MotionFeed> changed)
    {
        _changed = changed;
        _worker = Task.Factory.StartNew(() => Sample(target), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Sample(AdaptiveTarget target)
    {
        var flow = new MotionEstimator();
        var pixels = new byte[MotionEstimator.Width * MotionEstimator.Height];
        try
        {
            using var source = new DesktopSampler(target.Monitor);
            long previous = 0;
            var wake = _stop.Token.WaitHandle;
            while (!_stop.IsCancellationRequested && target.StillFullscreen())
            {
                long start = Stopwatch.GetTimestamp();
                if (source.TrySample(pixels))
                {
                    long sample = source.SampleTime;
                    var seconds = previous == 0 ? 0.066 : Stopwatch.GetElapsedTime(previous, sample).TotalSeconds;
                    if (seconds > 0.25) flow.Reset();
                    double strength = flow.Update(pixels, seconds);
                    bool wakeUi = NeedsWake(Ready, _strength, strength, seconds);
                    Volatile.Write(ref _strength, strength);
                    Interlocked.Exchange(ref _lastFrame, sample);
                    previous = sample;
                    Ready = true;
                    if (wakeUi) _changed(this);
                }
                if (wake.WaitOne(Math.Max(1, 66 - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds))) break;
            }
        }
        catch (Exception ex)
        {
            Failed = true;
            Debug.WriteLine(ex);
        }
        finally
        {
            flow.Reset();
            Array.Clear(pixels);
            Finished = true;
            if (!_stop.IsCancellationRequested) _changed(this);
        }
    }

    public void Stop()
    {
        _stop.Cancel();
        _ = _worker.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }
}

internal sealed class AdaptiveController : IDisposable
{
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private List<MonitorInfo> _monitors = [];
    private AdaptiveTarget _target;
    private MotionFeed? _feed;
    private AdaptiveLayer? _layer;
    private OverlayConfig _settings = new();
    private long _previous;
    private long _retryAfter;
    private long _nextTargetCheck;
    private double _level;
    private string _status = "";

    public AdaptiveController() => _timer.Tick += (_, _) => Tick();

    private void Wake(MotionFeed source)
    {
        _timer.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (_timer.IsEnabled && _feed == source) Tick();
        });
    }

    private void Status(string key)
    {
        if (_status == key) return;
        _status = key;
        AdaptiveStatus.Set(key);
    }

    public void Configure(OverlayConfig settings, string monitor)
    {
        if (!settings.IsVisible || settings.Shape != OverlayShape.Adaptive)
        {
            Dispose();
            return;
        }
        _settings = settings;
        _monitors = GetTargetMonitors(monitor);
        _nextTargetCheck = 0;
        Tick();
        _timer.Start();
    }

    private void Tick()
    {
        var target = _target;
        if (Environment.TickCount64 >= _nextTargetCheck || _feed?.Finished == true ||
            target.Window != GetForegroundWindow())
        {
            target = AdaptiveTarget.Find(_monitors);
            _nextTargetCheck = Environment.TickCount64 + 250;
        }
        long now = Stopwatch.GetTimestamp();
        if (_target != target)
        {
            Release();
            _target = target;
            _retryAfter = 0;
        }
        if (target == default || Environment.TickCount64 < _retryAfter)
        {
            Status(target == default ? "Adaptive_Waiting" : "Adaptive_Unavailable");
            Interval(300);
            return;
        }

        try
        {
            if (_feed?.Finished == true)
            {
                if (_feed.Failed)
                {
                    Retry();
                    return;
                }
                Release();
            }
            _feed ??= new MotionFeed(target, Wake);
            Status(_feed.Ready ? "Adaptive_Active" : "Adaptive_Waiting");
            double dt = _previous == 0 ? 0 : Stopwatch.GetElapsedTime(_previous, now).TotalSeconds;
            _previous = now;
            _level = Advance(_level, _feed.Strength * _settings.AdaptiveSensitivity,
                _level == 0 ? Math.Min(dt, 0.032) : dt);
            if (_level > 0)
                _layer ??= new AdaptiveLayer(target);
            _layer?.Update(_settings, _level);
            Interval(_level > 0 ? 32 : 300);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            Retry();
        }
    }

    internal static double Advance(double level, double target, double seconds)
    {
        target = Math.Clamp(target, 0, 1);
        double step = Math.Clamp(seconds, 0, 0.1) / (target > level ? 0.15 : 0.50);
        return level + Math.Clamp(target - level, -step, step);
    }

    private void Interval(int ms)
    {
        if (_timer.Interval.TotalMilliseconds != ms) _timer.Interval = TimeSpan.FromMilliseconds(ms);
    }

    private void Retry()
    {
        Release();
        _retryAfter = Environment.TickCount64 + 4000;
        Status("Adaptive_Unavailable");
        Interval(300);
    }

    private void Release()
    {
        _feed?.Stop();
        _feed = null;
        _layer?.Dispose();
        _layer = null;
        _previous = 0;
        _level = 0;
    }

    public void Dispose()
    {
        _timer.Stop();
        Release();
        _target = default;
        _nextTargetCheck = 0;
        _retryAfter = 0;
        Status("Adaptive_Off");
    }
}
