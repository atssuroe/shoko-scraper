using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ShokoScraper.Core.Fanart;

/// <summary>
///   Looks entries up on fanart.tv (artwork bible section 15). Keys travel only in request headers, so no URL, log
///   line or exception message can carry one. Answers are cached for a day per entry; a 429 pauses every lookup for
///   the time fanart.tv asks, doubling on repeats up to an hour. Thread-safe.
/// </summary>
public sealed class FanartClient
{
    /// <summary>fanart.tv's API host.</summary>
    public static readonly Uri BaseAddress = new("https://webservice.fanart.tv/");

    /// <summary>How long an answer is reused.</summary>
    public static readonly TimeSpan CacheTime = TimeSpan.FromHours(24);

    private static readonly TimeSpan MinimumPause = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaximumPause = TimeSpan.FromHours(1);
    private const int MaxCachedEntries = 5000;

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<(FanartKind, string), (DateTimeOffset Expires, FanartResult Result)> _cache = [];
    private FanartKeys? _cachedFor;
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;

    // fanart.tv refused the current keys (401/403): answered from here, without a request, until the keys change or
    // an hour passes (in case the refusal was fanart.tv's own passing trouble).
    private (DateTimeOffset Until, string? Detail)? _refused;

    /// <summary>How long a refusal of the keys is remembered.</summary>
    public static readonly TimeSpan RefusalTime = TimeSpan.FromHours(1);
    private TimeSpan _lastPause = TimeSpan.Zero;

    /// <summary>Creates the client.</summary>
    /// <param name="http">The HTTP client; its base address and timeout are not used or changed.</param>
    /// <param name="time">The clock.</param>
    public FanartClient(HttpClient http, TimeProvider time)
    {
        _http = http;
        _time = time;
    }

    /// <summary>A new <see cref="HttpClient"/> suited to this client: 30 s timeout, pooled connections recycled.</summary>
    public static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            AutomaticDecompression = DecompressionMethods.All,
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ShokoScraper (+https://github.com/atssuroe/shoko-scraper)");
        return http;
    }

    /// <summary>The request path for an entry, without host or keys.</summary>
    public static string PathFor(FanartKind kind, string tmdbId)
        => $"v3.2/{(kind == FanartKind.Tv ? "tv" : "movies")}/{Uri.EscapeDataString(tmdbId)}?source=tmdb";

    /// <summary>Looks one entry up by its TMDB ID.</summary>
    public async Task<FanartResult> GetAsync(FanartKind kind, string tmdbId, FanartKeys keys, CancellationToken cancellationToken)
    {
        if (!keys.HasAny)
            return FanartResult.Of(FanartOutcome.NoKey);
        if (string.IsNullOrWhiteSpace(tmdbId))
            return FanartResult.Of(FanartOutcome.Failed, "no TMDB ID");

        var now = _time.GetUtcNow();
        lock (_lock)
        {
            // New keys may see what the old ones could not (or nothing), so answers are not carried across a change.
            if (_cachedFor is null || _cachedFor != keys)
            {
                _cache.Clear();
                _refused = null;
                _cachedFor = keys;
            }

            if (_refused is { } refused && now < refused.Until)
                return FanartResult.Of(FanartOutcome.Unauthorized, refused.Detail);

            if (_cache.TryGetValue((kind, tmdbId), out var cached) && cached.Expires > now)
                return cached.Result;
            if (now < _pausedUntil)
                return FanartResult.Of(FanartOutcome.RateLimited, $"waiting until {_pausedUntil:u}");
        }

        var result = await SendAsync(kind, tmdbId, keys, cancellationToken).ConfigureAwait(false);

        lock (_lock)
        {
            if (result.Outcome == FanartOutcome.Unauthorized && _cachedFor == keys)
                _refused = (_time.GetUtcNow() + RefusalTime, result.Detail);
            if (result.Outcome is FanartOutcome.Found or FanartOutcome.NotFound && _cachedFor == keys)
            {
                if (_cache.Count >= MaxCachedEntries)
                    _cache.Clear();
                _cache[(kind, tmdbId)] = (_time.GetUtcNow() + CacheTime, result);
            }
        }

        return result;
    }

    private async Task<FanartResult> SendAsync(FanartKind kind, string tmdbId, FanartKeys keys, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, PathFor(kind, tmdbId)));
        if (!string.IsNullOrWhiteSpace(keys.PersonalKey))
            request.Headers.TryAddWithoutValidation("client-key", keys.PersonalKey.Trim());
        if (!string.IsNullOrWhiteSpace(keys.ProjectKey))
            request.Headers.TryAddWithoutValidation("api-key", keys.ProjectKey.Trim());
        request.Headers.Accept.ParseAdd("application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return FanartResult.Of(FanartOutcome.Failed, "timed out");
        }
        catch (HttpRequestException exception)
        {
            // The message names the host at most; the keys were never in the URL.
            return FanartResult.Of(FanartOutcome.Failed, exception.HttpRequestError.ToString());
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    lock (_lock)
                        _lastPause = TimeSpan.Zero;
                    try
                    {
                        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        return new FanartResult(FanartOutcome.Found, FanartParser.Parse(body, kind));
                    }
                    catch (JsonException)
                    {
                        return FanartResult.Of(FanartOutcome.Failed, "the answer was not JSON");
                    }

                case HttpStatusCode.NotFound:
                    return FanartResult.Of(FanartOutcome.NotFound);

                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    return FanartResult.Of(FanartOutcome.Unauthorized, $"HTTP {status}");

                case HttpStatusCode.TooManyRequests:
                    var asked = response.Headers.RetryAfter switch
                    {
                        { Delta: { } delta } => delta,
                        { Date: { } date } => date - _time.GetUtcNow(),
                        _ => TimeSpan.Zero,
                    };
                    TimeSpan pause;
                    lock (_lock)
                    {
                        pause = Clamp(Max(asked, _lastPause * 2));
                        _lastPause = pause;
                        _pausedUntil = _time.GetUtcNow() + pause;
                    }
                    return FanartResult.Of(FanartOutcome.RateLimited, $"HTTP 429; pausing {pause.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s");

                default:
                    return FanartResult.Of(FanartOutcome.Failed, $"HTTP {status}");
            }
        }
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Clamp(TimeSpan pause) => pause < MinimumPause ? MinimumPause : pause > MaximumPause ? MaximumPause : pause;
}
