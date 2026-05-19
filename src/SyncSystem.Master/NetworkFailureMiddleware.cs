#if TESTING_ENABLED
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace SyncSystem.Master;

/// <summary>Action to apply when a rule matches.</summary>
public enum NetworkFailureAction
{
    Drop,
    DropAfterBytes,
    Delay,
    ReturnStatus,
}

/// <summary>A single failure-injection rule.</summary>
public sealed record NetworkFailureRule(
    Guid   RuleId,
    string PathPattern,
    NetworkFailureAction Action,
    long?  AfterBytes          = null,
    int?   DelayMs             = null,
    int?   Status              = null,
    int?   MatchCount          = null,
    string? RangeHeaderPattern = null);

/// <summary>
/// Singleton store for network-failure rules.
/// Injected into both <see cref="NetworkFailureMiddleware"/> and test endpoints.
/// </summary>
public sealed class NetworkFailureStore
{
    private readonly ConcurrentDictionary<Guid, NetworkFailureRule> _rules    = new();
    private readonly ConcurrentDictionary<Guid, int>               _hitCounts = new();

    public Guid AddRule(NetworkFailureRule rule)
    {
        _rules[rule.RuleId]     = rule;
        _hitCounts[rule.RuleId] = 0;
        return rule.RuleId;
    }

    public void RemoveRule(Guid ruleId)
    {
        _rules.TryRemove(ruleId, out _);
        _hitCounts.TryRemove(ruleId, out _);
    }

    public void ClearAllRules()
    {
        _rules.Clear();
        _hitCounts.Clear();
    }

    public IReadOnlyList<NetworkFailureRule> ListRules() => [.. _rules.Values];

    internal NetworkFailureRule? Match(string path, string? rangeHeader = null)
    {
        foreach (var rule in _rules.Values)
        {
            if (!GlobMatch(rule.PathPattern, path)) continue;

            // If the rule specifies a RangeHeaderPattern, only match when the request has a
            // Range header that matches the pattern.
            if (rule.RangeHeaderPattern is not null)
            {
                if (rangeHeader is null) continue;
                if (!GlobMatch(rule.RangeHeaderPattern, rangeHeader)) continue;
            }

            if (rule.MatchCount.HasValue)
            {
                var hits = _hitCounts.AddOrUpdate(rule.RuleId, 1, (_, old) => old + 1);
                if (hits > rule.MatchCount.Value) continue;
            }
            return rule;
        }
        return null;
    }

    private static bool GlobMatch(string pattern, string value)
    {
        var regexPart = Regex.Escape(pattern).Replace(@"\*", ".*");
        return Regex.IsMatch(value, $"^{regexPart}$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

/// <summary>
/// Convention-based middleware that applies <see cref="NetworkFailureRule"/>s.
/// The <see cref="NetworkFailureStore"/> singleton is injected by ASP.NET Core.
/// </summary>
public sealed class NetworkFailureMiddleware
{
    private readonly RequestDelegate     _next;
    private readonly NetworkFailureStore _store;

    public NetworkFailureMiddleware(RequestDelegate next, NetworkFailureStore store)
    {
        _next  = next;
        _store = store;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var path        = ctx.Request.Path.Value ?? "";
        var rangeHeader = ctx.Request.Headers.Range.ToString();
        var matched     = _store.Match(path, string.IsNullOrEmpty(rangeHeader) ? null : rangeHeader);

        if (matched is null) { await _next(ctx); return; }

        switch (matched.Action)
        {
            case NetworkFailureAction.Drop:
                ctx.Abort();
                return;

            case NetworkFailureAction.DropAfterBytes:
            {
                var afterBytes = matched.AfterBytes ?? 0;
                if (afterBytes <= 0) { ctx.Abort(); return; }

                var originalBody = ctx.Response.Body;
                await using var limitedBody = new LimitedWriteStream(originalBody, afterBytes, ctx);
                ctx.Response.Body = limitedBody;
                try   { await _next(ctx); }
                finally { ctx.Response.Body = originalBody; }
                return;
            }

            case NetworkFailureAction.Delay:
                await Task.Delay(matched.DelayMs ?? 1000, ctx.RequestAborted);
                await _next(ctx);
                return;

            case NetworkFailureAction.ReturnStatus:
            {
                var status = matched.Status ?? 503;
                ctx.Response.StatusCode = status;
                if (status == 503) ctx.Response.Headers["Retry-After"] = "300";
                await ctx.Response.WriteAsync($"Injected: HTTP {status}", ctx.RequestAborted);
                return;
            }

            default:
                await _next(ctx);
                return;
        }
    }

    private sealed class LimitedWriteStream : Stream
    {
        private readonly Stream      _inner;
        private readonly HttpContext _ctx;
        private long _remaining;

        public LimitedWriteStream(Stream inner, long limit, HttpContext ctx)
        {
            _inner     = inner;
            _remaining = limit;
            _ctx       = ctx;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (_remaining <= 0) { _ctx.Abort(); return; }
            var toWrite = (int)Math.Min(buffer.Length, _remaining);
            await _inner.WriteAsync(buffer[..toWrite], ct);
            _remaining -= toWrite;
            if (_remaining <= 0) _ctx.Abort();
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => await WriteAsync(buffer.AsMemory(offset, count), ct);

        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer, offset, count).GetAwaiter().GetResult();

        public override bool CanRead  => false;
        public override bool CanSeek  => false;
        public override bool CanWrite => true;
        public override long Length   => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() => _inner.Flush();
        public override int  Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
#endif
