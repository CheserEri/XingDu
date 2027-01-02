namespace XingDu.ProtocolV2;

internal sealed class TokenBucketRateLimiter
{
    public const double DefaultRefillPerSecond = 4000;
    public const int DefaultBurstCapacity = 8000;

    private readonly object _gate = new();
    private readonly double _refillPerSecond;
    private readonly double _capacity;
    private readonly Func<long> _clockMs;
    private double _tokens;
    private long _lastRefillMs;

    public TokenBucketRateLimiter(
        double refillPerSecond = DefaultRefillPerSecond,
        int capacity = DefaultBurstCapacity,
        Func<long>? clockMs = null)
    {
        _refillPerSecond = refillPerSecond;
        _capacity = capacity;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _tokens = capacity;
        _lastRefillMs = _clockMs();
    }

    public bool TryConsume(int count = 1)
    {
        if (count <= 0 || count > _capacity) return false;
        lock (_gate)
        {
            long now = _clockMs();
            double elapsedMs = Math.Max(0L, now - _lastRefillMs);
            _tokens = Math.Min(_capacity, _tokens + elapsedMs * _refillPerSecond / 1000.0);
            _lastRefillMs = now;
            if (_tokens < count) return false;
            _tokens -= count;
            return true;
        }
    }
}

internal sealed class ThrottledWarningLogger
{
    private readonly object _gate = new();
    private Action<string> _sink;
    private readonly int _maxPerWindow;
    private readonly long _windowMs;
    private readonly Func<long> _clockMs;
    private long _windowStartMs;
    private int _emittedInWindow;
    private int _suppressedInWindow;

    public ThrottledWarningLogger(
        Action<string>? sink = null,
        int maxPerWindow = 5,
        long windowMs = 1000,
        Func<long>? clockMs = null)
    {
        _sink = sink ?? (message => Shared.XingDuLogger.Shared.Warn("PROTO", message));
        _maxPerWindow = maxPerWindow;
        _windowMs = windowMs;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _windowStartMs = _clockMs();
    }

    public void SetSinkForTests(Action<string>? sink)
    {
        lock (_gate)
        {
            _sink = sink ?? (message => Shared.XingDuLogger.Shared.Warn("PROTO", message));
        }
    }

    public void Warn(string tag, string detail)
    {
        string line = tag + ": " + detail;
        List<string>? pending = null;
        lock (_gate)
        {
            long now = _clockMs();
            if (now - _windowStartMs >= _windowMs)
            {
                if (_suppressedInWindow > 0)
                {
                    pending ??= new List<string>();
                    pending.Add($"suppressed warnings: count={_suppressedInWindow} window_ms={_windowMs}");
                }
                _windowStartMs = now;
                _emittedInWindow = 0;
                _suppressedInWindow = 0;
            }
            if (_emittedInWindow < _maxPerWindow)
            {
                _emittedInWindow++;
                pending ??= new List<string>();
                pending.Add(line);
            }
            else
            {
                _suppressedInWindow++;
            }
        }
        if (pending != null)
        {
            foreach (string item in pending) _sink(item);
        }
    }
}
