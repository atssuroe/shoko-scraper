using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Services;
using ShokoScraper.Core.Fanart;
using ShokoScraper.Plugin.Fanart;
using ShokoScraper.Plugin.Sync;
using ShokoScraper.Plugin.Web;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

public class FanartContributorTests
{
    private const string Key = "personal-key-123";

    private const string TvJson = """
        {
          "tvbanner": [ { "id": "1", "url": "https://assets.fanart.tv/fanart/tv/9/tvbanner/b.jpg", "lang": "00", "likes": "7", "width": "1000", "height": "185", "copyright": "Unknown" } ],
          "hdtvlogo": [ { "id": "2", "url": "https://assets.fanart.tv/fanart/tv/9/hdtvlogo/l.png", "lang": "en", "likes": "1", "copyright": "Unknown" } ],
          "showbackground": [ { "id": "3", "url": "https://assets.fanart.tv/fanart/tv/9/showbackground/s.jpg", "lang": "", "likes": "0", "copyright": "Unknown" } ],
          "tvposter": [ { "id": "4", "url": "https://assets.fanart.tv/fanart/tv/9/tvposter/p.jpg", "lang": "ja", "likes": "0", "copyright": "Unknown" } ]
        }
        """;

    private readonly Handler _handler = new();
    private readonly Settings _settings = new();
    private readonly ListLogger _log = new();
    private readonly ManualTime _time = new();
    private readonly Mock<IImageManager> _images = new();
    private readonly FanartImageContributor _contributor;

    public FanartContributorTests()
    {
        _settings.Current.FanartPersonalKey = Key;
        _contributor = new FanartImageContributor(new FanartClient(new HttpClient(_handler), _time), _settings, _images.Object, _log, _time);
    }

    private static IMetadata Entity(MetadataSource source, MetadataEntityType type, string id)
    {
        var entity = new Mock<IMetadata>();
        entity.Setup(e => e.ID).Returns(new MetadataGuid(source, type, id));
        return entity.Object;
    }

    private static IMetadata TmdbShow(string id = "9") => Entity(MetadataSource.TMDB, MetadataEntityType.Series, id);

    [Fact]
    public void Registers_its_source_scope_and_template_url()
    {
        _images.Verify(images => images.RegisterTemplateUrl(FanartSource.Source, "https://assets.fanart.tv/fanart/{0}"), Times.Once);
        Assert.Equal("fanart-tv", _contributor.Source.Value);
        Assert.True(_contributor.Source.IsRegistered);
        Assert.True(_contributor.Scope.Contains(MetadataSource.TMDB, MetadataEntityType.Series));
        Assert.True(_contributor.Scope.Contains(MetadataSource.TMDB, MetadataEntityType.Movie));
        Assert.False(_contributor.Scope.Contains(MetadataSource.TMDB, MetadataEntityType.Season));
        Assert.Equal(1, _contributor.MaxConcurrentJobs);
    }

    [Fact]
    public void A_failing_template_registration_does_not_stop_start_up()
    {
        var images = new Mock<IImageManager>();
        images.Setup(i => i.RegisterTemplateUrl(It.IsAny<MetadataSource>(), It.IsAny<string>())).Throws<InvalidOperationException>();

        _ = new FanartImageContributor(new FanartClient(new HttpClient(_handler), _time), _settings, images.Object, _log, _time);

        Assert.Contains(_log.Lines, line => line.Level == LogLevel.Error);
    }

    [Fact]
    public async Task By_default_only_banners_are_offered()
    {
        _handler.Reply(HttpStatusCode.OK, TvJson);

        var candidates = await _contributor.GetImages(TmdbShow(), default);

        var banner = Assert.Single(candidates!);
        Assert.Equal("tv/9/tvbanner/b.jpg", banner.ResourceID);
        Assert.Equal(ImageEntityType.Banner, banner.ImageType);
        Assert.Null(banner.LanguageCode);
        Assert.Equal(7, banner.RatingVotes);
        Assert.Equal(1000, banner.Width);
        Assert.Equal(185, banner.Height);
        Assert.Null(banner.Rating);
        Assert.Equal("https://webservice.fanart.tv/v3.2/tv/9?source=tmdb", Assert.Single(_handler.Requests).ToString());
    }

    [Fact]
    public async Task Other_types_follow_the_settings()
    {
        _settings.Current.FanartBanners = false;
        _settings.Current.FanartLogos = true;
        _settings.Current.FanartBackdrops = true;
        _settings.Current.FanartPosters = true;
        _handler.Reply(HttpStatusCode.OK, TvJson);

        var candidates = await _contributor.GetImages(TmdbShow(), default);

        Assert.Equal([ImageEntityType.Logo, ImageEntityType.Backdrop, ImageEntityType.Primary], candidates!.Select(c => c.ImageType));
    }

    [Fact]
    public async Task Movies_are_looked_up_by_tmdb_id()
    {
        _handler.Reply(HttpStatusCode.OK, """{ "moviebanner": [ { "id": "1", "url": "https://assets.fanart.tv/fanart/movies/550/moviebanner/m.jpg", "lang": "en", "likes": "2" } ] }""");

        var candidates = await _contributor.GetImages(Entity(MetadataSource.TMDB, MetadataEntityType.Movie, "550"), default);

        Assert.Equal(ImageEntityType.Banner, Assert.Single(candidates!).ImageType);
        Assert.Equal("https://webservice.fanart.tv/v3.2/movies/550?source=tmdb", Assert.Single(_handler.Requests).ToString());
    }

    [Fact]
    public async Task Nothing_on_fanart_tv_is_an_empty_list()
    {
        _handler.Reply(HttpStatusCode.NotFound, """{ "error": "Not found" }""");

        Assert.Empty((await _contributor.GetImages(TmdbShow(), default))!);
    }

    public static TheoryData<string> NotAsked => ["no key", "turned off", "anidb series", "tmdb season"];

    [Theory]
    [MemberData(nameof(NotAsked))]
    public async Task Says_nothing_and_asks_nothing_when_it_has_no_business(string why)
    {
        var entity = TmdbShow();
        switch (why)
        {
            case "no key": _settings.Current.FanartPersonalKey = ""; break;
            case "turned off": _settings.Current.FanartEnabled = false; break;
            case "anidb series": entity = Entity(MetadataSource.AniDB, MetadataEntityType.Series, "9"); break;
            case "tmdb season": entity = Entity(MetadataSource.TMDB, MetadataEntityType.Season, "9"); break;
        }

        Assert.Null(await _contributor.GetImages(entity, default));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task A_refused_key_leaves_linked_images_alone_and_warns_once_a_day()
    {
        for (var i = 0; i < 3; i++)
            _handler.Reply(HttpStatusCode.Unauthorized, """{ "error": "API key required" }""");

        Assert.Null(await _contributor.GetImages(TmdbShow("1"), default));
        Assert.Null(await _contributor.GetImages(TmdbShow("2"), default));
        Assert.Single(_log.Lines, line => line.Level == LogLevel.Warning);

        _time.Advance(TimeSpan.FromHours(25));
        Assert.Null(await _contributor.GetImages(TmdbShow("3"), default));
        Assert.Equal(2, _log.Lines.Count(line => line.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task Failures_leave_linked_images_alone()
    {
        _handler.Reply(HttpStatusCode.BadGateway);
        _handler.Reply(HttpStatusCode.TooManyRequests);

        Assert.Null(await _contributor.GetImages(TmdbShow("1"), default));
        Assert.Null(await _contributor.GetImages(TmdbShow("2"), default));
    }

    [Fact]
    public async Task The_key_never_reaches_a_log_line()
    {
        _handler.Reply(HttpStatusCode.Unauthorized);
        _handler.Reply(HttpStatusCode.InternalServerError);
        _handler.Reply(HttpStatusCode.OK, TvJson);

        await _contributor.GetImages(TmdbShow("1"), default);
        await _contributor.GetImages(TmdbShow("2"), default);
        await _contributor.GetImages(TmdbShow("3"), default);

        Assert.NotEmpty(_log.Lines);
        Assert.All(_log.Lines, line => Assert.DoesNotContain(Key, line.Text));
    }

    [Fact]
    public void Settings_go_out_masked_and_a_mask_coming_back_keeps_the_stored_key()
    {
        var stored = new ShokoScraperConfig { FanartPersonalKey = Key, FanartProjectKey = "" };

        var sent = ShokoScraperApiController.MaskSecrets(new ShokoScraperConfig { FanartPersonalKey = Key, FanartProjectKey = "" });
        Assert.Equal(ConfigurationSecrets.Sentinel, sent.FanartPersonalKey);
        Assert.Equal("", sent.FanartProjectKey);

        ShokoScraperApiController.RestoreSecrets(sent, stored);
        Assert.Equal(Key, sent.FanartPersonalKey);

        var replaced = new ShokoScraperConfig { FanartPersonalKey = "  new-key  ", FanartProjectKey = ConfigurationSecrets.Sentinel };
        ShokoScraperApiController.RestoreSecrets(replaced, stored);
        Assert.Equal("new-key", replaced.FanartPersonalKey);
        Assert.Equal("", replaced.FanartProjectKey);

        var removed = new ShokoScraperConfig { FanartPersonalKey = "" };
        ShokoScraperApiController.RestoreSecrets(removed, stored);
        Assert.Equal("", removed.FanartPersonalKey);
    }

    [Fact]
    public void The_keys_are_marked_secret_for_shoko_too()
        => Assert.True(ConfigurationSecrets.ContainsSecrets(typeof(ShokoScraperConfig)));

    [Fact]
    public void Fanart_settings_do_not_re_render_sidecars()
    {
        foreach (var name in new[] { nameof(ShokoScraperConfig.FanartPersonalKey), nameof(ShokoScraperConfig.FanartBanners), nameof(ShokoScraperConfig.FanartEnabled) })
            Assert.Contains(name, ShokoScraperConfig.NoOutputEffect);
        Assert.DoesNotContain(nameof(ShokoScraperConfig.WriteNfo), ShokoScraperConfig.NoOutputEffect);
    }

    [Fact]
    public async Task The_fetch_action_refuses_without_a_key_and_queues_tmdb_images_with_one()
    {
        var refresh = new Mock<IMetadataRefreshService>();
        var action = new FetchFanartImagesAction(refresh.Object, _settings);

        Assert.Null(await action.Validate(default));
        _settings.Current.FanartPersonalKey = "";
        Assert.NotNull(await action.Validate(default));

        await action.Execute(new Progress<decimal>(), default);
        refresh.Verify(r => r.DownloadAllImages(MetadataSource.TMDB, false, It.IsAny<IProgress<decimal>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class Settings : ISidecarSettings
    {
        public ShokoScraperConfig Current { get; } = new();
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _answers = new();

        public List<Uri> Requests { get; } = [];

        public void Reply(HttpStatusCode status, string body = "") => _answers.Enqueue(new HttpResponseMessage(status) { Content = new StringContent(body) });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(_answers.Count > 0 ? _answers.Dequeue() : throw new InvalidOperationException("Unexpected request."));
        }
    }

    private sealed class ListLogger : ILogger<FanartImageContributor>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception) + (exception?.ToString() ?? "")));
    }
}
