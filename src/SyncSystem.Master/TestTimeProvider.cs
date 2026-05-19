#if TESTING_ENABLED
namespace SyncSystem.Master;

/// <summary>
/// Controllable TimeProvider for integration tests.
/// Time can be frozen at a fixed point or set to advance from a baseline.
/// </summary>
public sealed class TestTimeProvider : TimeProvider
{
    private DateTimeOffset _setTime;
    private DateTime _realSetAt;
    private bool _advancing;
    private readonly object _lock = new();

    public TestTimeProvider()
    {
        // Start at current real time
        _setTime = DateTimeOffset.UtcNow;
        _realSetAt = DateTime.UtcNow;
        _advancing = false;
    }

    public void Set(DateTimeOffset time, bool advancing = false)
    {
        lock (_lock)
        {
            _setTime = time;
            _realSetAt = DateTime.UtcNow;
            _advancing = advancing;
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            if (!_advancing) return _setTime;
            var elapsed = DateTime.UtcNow - _realSetAt;
            return _setTime + elapsed;
        }
    }

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
}
#endif
