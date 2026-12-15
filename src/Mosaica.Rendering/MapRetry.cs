namespace Mosaica.Rendering;

// Only the style entry path opts in. One physical origin gate per loaded map.
internal interface IRetrySource
{
    MapRetry? Retry { get; }
}

internal sealed class MapRetry(TimeProvider? time = null)
{
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private readonly Dictionary<(string Scheme, string Host, int Port), (DateTimeOffset Until, int Consecutive)> _origins = new();
    private static readonly AsyncLocal<Attempt?> Current = new();

    internal DateTimeOffset Now => _clock.GetUtcNow();
    internal sealed class Attempt : IDisposable
    {
        private readonly Attempt? _previous = Current.Value;
        internal Attempt() => Current.Value = this;
        internal DateTimeOffset? Deferred;
        internal DateTimeOffset? RetryAt;
        internal bool TooLong;
        public void Dispose() => Current.Value = _previous;
    }

    internal static TimeSpan Backoff(int index) => TimeSpan.FromSeconds(1 << Math.Min(index, 2));

    // A deferral is not a failed send. The outer owner discards the transport
    // result, frees its permit and re-enters through its normal demand path.
    internal async Task<T> SendAsync<T>(Uri uri, Func<Task<T>> send) where T : HttpResponseMessage?
    {
        var attempt = Current.Value;
        if (attempt is null) return await send().ConfigureAwait(false);
        var origin = (uri.Scheme, uri.IdnHost.ToLowerInvariant(), uri.Port);
        lock (_origins)
        {
            if (_origins.TryGetValue(origin, out var gate) && gate.Until > Now)
            {
                attempt.Deferred = gate.Until;
                throw new HttpRequestException("Origin cooldown.");
            }
        }
        T response;
        try { response = await send().ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            throw new HttpRequestException("Map resource transmission failed.", ex);
        }
        if (response is null) return response;
        var status = (int)response.StatusCode;
        lock (_origins)
        {
            var now = Now;
            _origins.TryGetValue(origin, out var old);
            if (status is 408 or 429 or >= 500 and <= 599)
            {
                var hint = response.Headers.RetryAfter;
                DateTimeOffset? until = hint?.Date;
                if (hint?.Delta is { } delta && delta > TimeSpan.Zero)
                    until = delta >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delta;
                if (until > now)
                {
                    attempt.RetryAt = until;
                    attempt.TooLong = until - now > TimeSpan.FromSeconds(120);
                }
                if (status is 429 or 503)
                {
                    var deadline = attempt.RetryAt ?? now + Backoff(old.Consecutive);
                    _origins[origin] = (deadline > old.Until ? deadline : old.Until, Math.Min(old.Consecutive + 1, 2));
                }
            }
            else if (response.IsSuccessStatusCode && old.Until <= now) _origins.Remove(origin);
        }
        return response;
    }

    // A replacement generation joins the same reserved attempt. Share only immutable
    // source results; each consumer still owns its decoded resources and notifications.
    private sealed class Round(int number)
    {
        internal readonly int Number = number;
        private readonly CancellationTokenSource _stop = new();
        private CancellationTokenRegistration _registration;
        private CancellationToken? _current;
        private (Task Task, Attempt Attempt)? _first, _png;

        internal void Transfer(CancellationToken token)
        {
            lock (this)
            {
                _current = token;
                if (_registration.Unregister()) _registration = token.Register(_stop.Cancel);
            }
        }

        internal async Task<T> Join<T>(Attempt attempt, CancellationToken lifetime,
            Func<CancellationToken, Task<T>> fetch, bool png)
        {
            TaskCompletionSource<T>? start = null;
            (Task Task, Attempt Attempt) slot;
            lock (this)
            {
                var existing = png ? _png : _first;
                if (existing.HasValue) slot = existing.Value;
                else
                {
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    slot = (start.Task, attempt);
                    if (png) _png = slot;
                    else _first = slot;
                    _registration = (_current ?? lifetime).Register(_stop.Cancel);
                }
            }
            if (start is not null)
            {
                try
                {
                    T result;
                    try { result = await fetch(_stop.Token).ConfigureAwait(false); }
                    finally { lock (this) _registration.Unregister(); }
                    start.SetResult(result);
                }
                catch (Exception ex) { start.SetException(ex); }
            }
            try { return await ((Task<T>)slot.Task).ConfigureAwait(false); }
            finally
            {
                attempt.Deferred = slot.Attempt.Deferred;
                attempt.RetryAt = slot.Attempt.RetryAt;
                attempt.TooLong = slot.Attempt.TooLong;
            }
        }
    }

    internal sealed class Demand(MapRetry owner)
    {
        private Round _round = new(1);
        private CancellationTokenSource? _delay;
        internal DateTimeOffset Until { get; private set; }
        internal bool Exhausted { get; private set; }
        internal bool Deferred { get; private set; }
        internal bool Due => !Exhausted && owner.Now >= Until;
        internal Demand Copy(CancellationToken lifetime)
        {
            _round.Transfer(lifetime);
            return new(owner) { _round = _round, Until = Until, Exhausted = Exhausted, Deferred = Deferred };
        }

        internal Task<T> Fetch<T>(Attempt attempt, CancellationToken lifetime,
            Func<CancellationToken, Task<T>> fetch, bool png = false) =>
            _round.Join(attempt, lifetime, fetch, png);

        internal void CancelWait()
        {
            _delay?.Cancel();
            _delay?.Dispose();
            _delay = null;
        }

        internal void Resume(CancellationToken token, Action wake)
        {
            if (Exhausted) return;
            _delay?.Dispose();
            _delay = CancellationTokenSource.CreateLinkedTokenSource(token);
            _ = WakeAsync(_delay.Token, wake);
        }
        internal bool Schedule(Attempt attempt, CancellationToken token, Action wake)
        {
            int number = _round.Number;
            Deferred = attempt.Deferred.HasValue;
            if (attempt.Deferred is { } deferred) Until = deferred;
            else
            {
                if (number == 4 || attempt.TooLong) { Exhausted = true; _round = new(number); return false; }
                Until = attempt.RetryAt ?? owner.Now + Backoff(number - 1);
                number++;
            }
            _round = new(number);
            Resume(token, wake);
            return true;
        }

        private async Task WakeAsync(CancellationToken token, Action wake)
        {
            try
            {
                await Task.Yield();
                while (Until - owner.Now is var delay && delay > TimeSpan.Zero)
                    await Task.Delay(delay > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : delay,
                        owner._clock, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested) wake();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }
}
