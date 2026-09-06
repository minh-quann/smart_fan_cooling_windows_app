using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Diagnostics.Tracing.Session;

namespace SmartFanCooling.Services
{
    /// <summary>
    /// Monitors real game FPS by consuming ETW (Event Tracing for Windows) DXGI Present events.
    /// This tracks actual frame submissions from DirectX/Vulkan/OpenGL applications,
    /// unlike DwmGetCompositionTimingInfo which only measures the DWM compositor refresh rate.
    /// Requires Administrator privileges to create ETW sessions.
    /// </summary>
    public sealed class EtwFpsTracker : IDisposable
    {
        // ETW session name (must be unique system-wide)
        private const string SessionName = "SmartFanCoolingFpsSession";

        // Microsoft-Windows-DXGI provider GUID
        private static readonly Guid DxgiProviderGuid = Guid.Parse("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");

        // Microsoft-Windows-D3D9 provider GUID (for older DirectX 9 games)
        private static readonly Guid D3D9ProviderGuid = Guid.Parse("783ACA0A-790E-4D7F-8451-AA850511C6B9");

        // Per-process frame timestamp tracking
        private readonly ConcurrentDictionary<int, FrameData> _processFrames = new();

        // Background thread and cancellation
        private Thread? _etwThread;
        private TraceEventSession? _session;
        private volatile bool _isRunning;
        private volatile bool _isDisposed;

        // Singleton-like cached FPS result (updated every calculation cycle)
        private readonly ConcurrentDictionary<int, int> _fpsCache = new();

        // FPS calculation interval
        private readonly Timer _fpsCalcTimer;

        public EtwFpsTracker()
        {
            // Calculate FPS every 500ms for smooth updates
            _fpsCalcTimer = new Timer(CalculateAllFps, null, Timeout.Infinite, Timeout.Infinite);
        }

        /// <summary>
        /// Start the ETW tracing session on a background thread.
        /// Must be called from an elevated (Administrator) process.
        /// </summary>
        public void Start()
        {
            if (_isRunning || _isDisposed) return;

            _isRunning = true;

            // Clean up any orphaned session from a previous crash
            try
            {
                TraceEventSession.GetActiveSession(SessionName)?.Dispose();
            }
            catch { /* Ignore: session may not exist */ }

            _etwThread = new Thread(EtwWorker)
            {
                Name = "ETW-FPS-Tracker",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            _etwThread.Start();

            // Start periodic FPS calculation
            _fpsCalcTimer.Change(500, 500);
        }

        /// <summary>
        /// Stop the ETW tracing session.
        /// </summary>
        public void Stop()
        {
            _isRunning = false;
            _fpsCalcTimer.Change(Timeout.Infinite, Timeout.Infinite);

            try
            {
                _session?.Stop();
                _session?.Dispose();
            }
            catch { /* Ignore cleanup errors */ }

            _session = null;
            _processFrames.Clear();
            _fpsCache.Clear();
        }

        /// <summary>
        /// Get the current measured FPS for a specific process ID.
        /// Returns 0 if no data is available for that process.
        /// </summary>
        public int GetFps(int processId)
        {
            return _fpsCache.TryGetValue(processId, out int fps) ? fps : 0;
        }

        /// <summary>
        /// Get the highest FPS among all tracked processes (useful when foreground PID is unknown).
        /// </summary>
        public int GetHighestFps()
        {
            int max = 0;
            foreach (var kvp in _fpsCache)
            {
                if (kvp.Value > max)
                    max = kvp.Value;
            }
            return max;
        }

        /// <summary>
        /// Whether the ETW session is actively running.
        /// </summary>
        public bool IsRunning => _isRunning;

        /// <summary>
        /// ETW worker thread: creates the session and processes events.
        /// This method blocks until the session is stopped.
        /// </summary>
        private void EtwWorker()
        {
            try
            {
                _session = new TraceEventSession(SessionName);

                // Enable DXGI provider (covers DirectX 10/11/12, Vulkan via DXGI)
                _session.EnableProvider(DxgiProviderGuid);

                // Enable D3D9 provider (covers legacy DirectX 9 games)
                _session.EnableProvider(D3D9ProviderGuid);

                // Subscribe to all events and filter for Present events
                _session.Source.AllEvents += data =>
                {
                    if (!_isRunning) return;

                    // DXGI PresentStart = Event ID 42, D3D9 PresentStart = Event ID 1
                    bool isDxgiPresent = data.ProviderGuid == DxgiProviderGuid && (int)data.ID == 42;
                    bool isD3D9Present = data.ProviderGuid == D3D9ProviderGuid && (int)data.ID == 1;

                    if (isDxgiPresent || isD3D9Present)
                    {
                        int pid = data.ProcessID;
                        if (pid <= 0) return;

                        var frameData = _processFrames.GetOrAdd(pid, _ => new FrameData());
                        frameData.IncrementFrame();
                    }
                };

                // This blocks until session.Stop() is called
                _session.Source.Process();
            }
            catch (UnauthorizedAccessException)
            {
                // App is not running as Administrator — ETW requires elevation
                _isRunning = false;
            }
            catch (Exception)
            {
                // Other ETW errors (e.g., session limit reached)
                _isRunning = false;
            }
        }

        /// <summary>
        /// Timer callback: calculate FPS for all tracked processes.
        /// </summary>
        private void CalculateAllFps(object? state)
        {
            if (!_isRunning) return;

            var now = DateTime.UtcNow;
            var staleKeys = new System.Collections.Generic.List<int>();

            foreach (var kvp in _processFrames)
            {
                int pid = kvp.Key;
                var frameData = kvp.Value;

                int fps = frameData.CalculateFps(now);
                _fpsCache[pid] = fps;

                // Remove processes that haven't presented frames for > 5 seconds
                if (frameData.IsStale(now, TimeSpan.FromSeconds(5)))
                {
                    staleKeys.Add(pid);
                }
            }

            // Cleanup stale entries
            foreach (int key in staleKeys)
            {
                _processFrames.TryRemove(key, out _);
                _fpsCache.TryRemove(key, out _);
            }
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            Stop();
            _fpsCalcTimer.Dispose();
        }

        /// <summary>
        /// Thread-safe frame counter for a single process.
        /// Uses a sliding window approach for smooth FPS calculation.
        /// </summary>
        private sealed class FrameData
        {
            private long _frameCount;
            private long _lastFrameCount;
            private DateTime _lastCalcTime = DateTime.UtcNow;
            private DateTime _lastFrameTime = DateTime.UtcNow;
            private int _lastFps;

            public void IncrementFrame()
            {
                Interlocked.Increment(ref _frameCount);
                _lastFrameTime = DateTime.UtcNow;
            }

            public int CalculateFps(DateTime now)
            {
                double elapsed = (now - _lastCalcTime).TotalSeconds;

                // Only recalculate if enough time has passed (>= 250ms)
                if (elapsed < 0.25)
                    return _lastFps;

                long currentCount = Interlocked.Read(ref _frameCount);
                long delta = currentCount - _lastFrameCount;

                int fps = (int)Math.Round(delta / elapsed);
                fps = Math.Clamp(fps, 0, 1000);

                _lastFrameCount = currentCount;
                _lastCalcTime = now;
                _lastFps = fps;

                return fps;
            }

            public bool IsStale(DateTime now, TimeSpan timeout)
            {
                return (now - _lastFrameTime) > timeout;
            }
        }
    }
}
