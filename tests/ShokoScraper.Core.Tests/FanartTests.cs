using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ShokoScraper.Core.Fanart;
using Xunit;

namespace ShokoScraper.Core.Tests;

/// <summary>Answers requests from a queue and records what was sent.</summary>
internal sealed class FakeFanartHandler : HttpMessageHandler
{
    public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Answers { get; } = new();

    public List<(Uri Uri, Dictionary<string, string> Headers)> Requests { get; } = [];

    public void Reply(HttpStatusCode status, string body = "", Action<HttpResponseMessage>? configure = null)
        => Answers.Enqueue(_ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
            configure?.Invoke(response);
            return response;
        });

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add((request.RequestUri!, request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase)));
        if (Answers.Count == 0)
            throw new InvalidOperationException("Unexpected request.");
        return Task.FromResult(Answers.Dequeue()(request));
    }
}

public class FanartParserTests
{
    // Shaped like fanart.tv's v3.2 TV answer: numbers as strings, "00" for no language.
    internal const string TvJson = """
        {
          "name": "Example Show",
          "thetvdb_id": "81189",
          "image_count": 7,
          "tvbanner": [
            { "id": "11", "url": "https://assets.fanart.tv/fanart/tv/81189/tvbanner/example-1.jpg", "lang": "en", "likes": "5", "width": "1000", "height": "185", "copyright": "Unknown" },
            { "id": "12", "url": "https://assets.fanart.tv/fanart/tv/81189/tvbanner/example-2.jpg", "lang": "00", "likes": "x", "copyright": "Unknown" }
          ],
          "hdtvlogo": [ { "id": "21", "url": "https://assets.fanart.tv/fanart/tv/81189/hdtvlogo/example.png", "lang": "ja", "likes": "2", "width": "800", "height": "310", "copyright": "Unknown" } ],
          "seasonposter": [ { "id": "31", "url": "https://assets.fanart.tv/fanart/tv/81189/seasonposter/s1.jpg", "lang": "en", "likes": "1", "season": "1", "copyright": "Unknown" } ],
          "showbackground": [
            { "id": "41", "url": "https://example.com/elsewhere.jpg", "lang": "", "likes": "0", "copyright": "Unknown" },
            { "id": "42", "url": "https://assets.fanart.tv/fanart/tv/81189/tvbanner/example-1.jpg", "lang": "", "likes": "0", "copyright": "Unknown" }
          ],
          "tvposter": "not an array"
        }
        """;

    [Fact]
    public void Maps_types_languages_and_numbers()
    {
        var images = FanartParser.Parse(TvJson, FanartKind.Tv);

        Assert.Equal(["11", "12", "21"], images.Select(image => image.Id));
        var first = images[0];
        Assert.Equal(new FanartImage("11", "tvbanner", FanartArt.Banner, "tv/81189/tvbanner/example-1.jpg", "en", 5, 1000, 185), first);
        Assert.Null(images[1].Language);   // "00" = no text
        Assert.Null(images[1].Likes);      // not a number
        Assert.Null(images[1].Width);      // v3.2 field missing
        Assert.Equal(FanartArt.Logo, images[2].Art);
        Assert.Equal("ja", images[2].Language);
    }

    [Fact]
    public void Skips_season_types_foreign_urls_and_repeats()
    {
        var images = FanartParser.Parse(TvJson, FanartKind.Tv);

        Assert.DoesNotContain(images, image => image.FanartType == "seasonposter");
        Assert.DoesNotContain(images, image => image.Id is "41" or "42");
    }

    [Fact]
    public void Movie_types_are_read_only_for_movies()
    {
        const string json = """{ "moviebanner": [ { "id": "1", "url": "https://assets.fanart.tv/fanart/movies/550/moviebanner/a.jpg", "lang": "en", "likes": "3" } ], "tvbanner": [ { "id": "2", "url": "https://assets.fanart.tv/fanart/tv/1/tvbanner/b.jpg", "lang": "en", "likes": "3" } ] }""";

        Assert.Equal(["1"], FanartParser.Parse(json, FanartKind.Movie).Select(image => image.Id));
        Assert.Equal(["2"], FanartParser.Parse(json, FanartKind.Tv).Select(image => image.Id));
    }

    [Theory]
    [InlineData("https://assets.fanart.tv/fanart/tv/1/tvbanner/a.jpg", "tv/1/tvbanner/a.jpg")]
    [InlineData("http://assets.fanart.tv/fanart/tv/1/tvbanner/a.jpg", "tv/1/tvbanner/a.jpg")]
    [InlineData("https://assets.fanart.tv/preview/tv/1/tvbanner/a.jpg", null)]
    [InlineData("https://assets.fanart.tv/fanart/../secret", null)]
    [InlineData("https://assets.fanart.tv/fanart/tv/1/a.jpg?x=1", null)]
    [InlineData("", null)]
    public void Resource_ids_come_only_from_full_size_asset_urls(string url, string? expected)
        => Assert.Equal(expected, FanartParser.ResourceIdOf(url));

    [Fact]
    public void Resource_ids_over_128_characters_are_refused()
    {
        var name = new string('a', 129 - "tv/1/tvbanner/".Length);
        Assert.Null(FanartParser.ResourceIdOf(FanartParser.AssetPrefix + "tv/1/tvbanner/" + name));
        Assert.NotNull(FanartParser.ResourceIdOf(FanartParser.AssetPrefix + "tv/1/tvbanner/" + name[1..]));
    }

    [Fact]
    public void A_body_that_is_not_an_object_throws()
        => Assert.ThrowsAny<JsonException>(() => FanartParser.Parse("[]", FanartKind.Tv));

    [Fact]
    public void The_template_completes_a_resource_id_into_the_asset_url()
        => Assert.Equal("https://assets.fanart.tv/fanart/tv/1/tvbanner/a.jpg", string.Format(FanartParser.TemplateUrl, "tv/1/tvbanner/a.jpg"));
}

public class FanartClientTests
{
    private const string PersonalKey = "personal-key-123";
    private const string ProjectKey = "project-key-456";
    private static readonly FanartKeys Keys = new(PersonalKey, null);

    private readonly FakeFanartHandler _handler = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));
    private readonly FanartClient _client;

    public FanartClientTests() => _client = new FanartClient(new HttpClient(_handler), _clock);

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Refused_keys_are_not_sent_again_until_they_change_or_an_hour_passes(HttpStatusCode refusal)
    {
        _handler.Reply(refusal, "");

        var first = await _client.GetAsync(FanartKind.Tv, "1399", Keys, default);
        var second = await _client.GetAsync(FanartKind.Tv, "1400", Keys, default);
        var third = await _client.GetAsync(FanartKind.Movie, "550", Keys, default);

        Assert.All([first, second, third], result => Assert.Equal(FanartOutcome.Unauthorized, result.Outcome));
        Assert.Single(_handler.Requests);

        _handler.Reply(HttpStatusCode.OK, "{}");
        await _client.GetAsync(FanartKind.Tv, "1399", new FanartKeys("fixed-key-789", null), default);
        Assert.Equal(2, _handler.Requests.Count);                               // new keys are tried at once

        _handler.Reply(refusal, "");
        await _client.GetAsync(FanartKind.Tv, "1399", Keys, default);          // back to the refused keys: refused again
        _clock.Advance(FanartClient.RefusalTime);
        _handler.Reply(HttpStatusCode.OK, "{}");
        await _client.GetAsync(FanartKind.Tv, "1401", Keys, default);
        Assert.Equal(4, _handler.Requests.Count);                               // an hour later: asked again
    }

    [Fact]
    public async Task Asks_by_tmdb_id_with_the_keys_in_headers_only()
    {
        _handler.Reply(HttpStatusCode.OK, FanartParserTests.TvJson);
        _handler.Reply(HttpStatusCode.OK, "{}");

        var tv = await _client.GetAsync(FanartKind.Tv, "1399", new FanartKeys(PersonalKey, ProjectKey), default);
        await _client.GetAsync(FanartKind.Movie, "550", Keys, default);

        Assert.Equal(FanartOutcome.Found, tv.Outcome);
        Assert.Equal(3, tv.Images.Count);
        var (uri, headers) = _handler.Requests[0];
        Assert.Equal("https://webservice.fanart.tv/v3.2/tv/1399?source=tmdb", uri.ToString());
        Assert.Equal(PersonalKey, headers["client-key"]);
        Assert.Equal(ProjectKey, headers["api-key"]);
        Assert.Equal("https://webservice.fanart.tv/v3.2/movies/550?source=tmdb", _handler.Requests[1].Uri.ToString());
        Assert.False(_handler.Requests[1].Headers.ContainsKey("api-key"));
        Assert.All(_handler.Requests, request => Assert.DoesNotContain("key", request.Uri.Query, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task No_key_means_no_request()
    {
        var result = await _client.GetAsync(FanartKind.Tv, "1", new FanartKeys(" ", ""), default);

        Assert.Equal(FanartOutcome.NoKey, result.Outcome);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, FanartOutcome.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized, FanartOutcome.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, FanartOutcome.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError, FanartOutcome.Failed)]
    [InlineData(HttpStatusCode.BadRequest, FanartOutcome.Failed)]
    public async Task Statuses_map_to_outcomes(HttpStatusCode status, FanartOutcome expected)
    {
        _handler.Reply(status, """{ "error": "nope" }""");

        var result = await _client.GetAsync(FanartKind.Tv, "1", Keys, default);

        Assert.Equal(expected, result.Outcome);
        Assert.Empty(result.Images);
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_a_failure()
    {
        _handler.Reply(HttpStatusCode.OK, "<html>");

        Assert.Equal(FanartOutcome.Failed, (await _client.GetAsync(FanartKind.Tv, "1", Keys, default)).Outcome);
    }

    [Fact]
    public async Task Network_errors_and_timeouts_are_failures_without_the_key()
    {
        _handler.Answers.Enqueue(_ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "host not found"));
        _handler.Answers.Enqueue(_ => throw new TaskCanceledException("timeout"));

        var dns = await _client.GetAsync(FanartKind.Tv, "1", Keys, default);
        var timeout = await _client.GetAsync(FanartKind.Tv, "2", Keys, default);

        Assert.Equal(FanartOutcome.Failed, dns.Outcome);
        Assert.Equal(FanartOutcome.Failed, timeout.Outcome);
        Assert.DoesNotContain(PersonalKey, dns.Detail ?? "");
        Assert.Equal("timed out", timeout.Detail);
    }

    [Fact]
    public async Task Cancellation_is_not_swallowed()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        _handler.Answers.Enqueue(_ => throw new TaskCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _client.GetAsync(FanartKind.Tv, "1", Keys, cancel.Token));
    }

    [Fact]
    public async Task Answers_are_cached_for_a_day_and_dropped_when_the_keys_change()
    {
        _handler.Reply(HttpStatusCode.OK, FanartParserTests.TvJson);
        _handler.Reply(HttpStatusCode.NotFound);
        _handler.Reply(HttpStatusCode.OK, "{}");

        await _client.GetAsync(FanartKind.Tv, "1", Keys, default);
        var cached = await _client.GetAsync(FanartKind.Tv, "1", Keys, default);
        Assert.Single(_handler.Requests);
        Assert.Equal(3, cached.Images.Count);

        await _client.GetAsync(FanartKind.Tv, "1", new FanartKeys("another-key", null), default);
        Assert.Equal(2, _handler.Requests.Count);

        _clock.Advance(FanartClient.CacheTime + TimeSpan.FromSeconds(1));
        await _client.GetAsync(FanartKind.Tv, "1", new FanartKeys("another-key", null), default);
        Assert.Equal(3, _handler.Requests.Count);
    }

    [Fact]
    public async Task Failures_are_not_cached()
    {
        _handler.Reply(HttpStatusCode.InternalServerError);
        _handler.Reply(HttpStatusCode.OK, "{}");

        await _client.GetAsync(FanartKind.Tv, "1", Keys, default);
        var retry = await _client.GetAsync(FanartKind.Tv, "1", Keys, default);

        Assert.Equal(FanartOutcome.Found, retry.Outcome);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task A_429_pauses_every_lookup_for_retry_after_and_doubles_on_repeats()
    {
        _handler.Reply(HttpStatusCode.TooManyRequests, """{ "error": "Rate limit exceeded" }""", response => response.Headers.RetryAfter = new(TimeSpan.FromSeconds(120)));

        Assert.Equal(FanartOutcome.RateLimited, (await _client.GetAsync(FanartKind.Tv, "1", Keys, default)).Outcome);

        // Paused: another entry is not even asked for.
        Assert.Equal(FanartOutcome.RateLimited, (await _client.GetAsync(FanartKind.Movie, "2", Keys, default)).Outcome);
        Assert.Single(_handler.Requests);

        // After the pause a second 429 with a shorter Retry-After still doubles the pause.
        _clock.Advance(TimeSpan.FromSeconds(121));
        _handler.Reply(HttpStatusCode.TooManyRequests, "", response => response.Headers.RetryAfter = new(TimeSpan.FromSeconds(1)));
        var second = await _client.GetAsync(FanartKind.Tv, "1", Keys, default);
        Assert.Equal("HTTP 429; pausing 240 s", second.Detail);

        _clock.Advance(TimeSpan.FromSeconds(241));
        _handler.Reply(HttpStatusCode.OK, "{}");
        Assert.Equal(FanartOutcome.Found, (await _client.GetAsync(FanartKind.Tv, "1", Keys, default)).Outcome);
    }

    [Fact]
    public async Task A_429_without_retry_after_still_pauses_and_the_pause_is_capped_at_an_hour()
    {
        _handler.Reply(HttpStatusCode.TooManyRequests);
        Assert.Equal("HTTP 429; pausing 30 s", (await _client.GetAsync(FanartKind.Tv, "1", Keys, default)).Detail);

        _clock.Advance(TimeSpan.FromMinutes(1));
        _handler.Reply(HttpStatusCode.TooManyRequests, "", response => response.Headers.RetryAfter = new(TimeSpan.FromHours(5)));
        Assert.Equal("HTTP 429; pausing 3600 s", (await _client.GetAsync(FanartKind.Tv, "1", Keys, default)).Detail);
    }

    [Fact]
    public void Keys_never_print()
        => Assert.DoesNotContain(PersonalKey, new FanartKeys(PersonalKey, ProjectKey).ToString());

    [Fact]
    public void Ids_are_escaped_into_the_path()
        => Assert.Equal("v3.2/tv/a%2Fb?source=tmdb", FanartClient.PathFor(FanartKind.Tv, "a/b"));
}
