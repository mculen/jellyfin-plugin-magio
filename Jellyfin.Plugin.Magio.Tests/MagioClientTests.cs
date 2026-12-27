using System.Net;
using Jellyfin.Plugin.Magio.Api;
using Jellyfin.Plugin.Magio.Guide;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Jellyfin.Plugin.Magio.Tests;

public sealed class MagioClientTests : IDisposable
{
    private static readonly MagioSettings _settings = new("user", "p\"ss", "Jellyfin", "OTT_STB", "https://api.test");
    private readonly string _directory = Directory.CreateTempSubdirectory("magio-tests").FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-27T12:00:00Z")) { AutoAdvanceAmount = TimeSpan.FromSeconds(10) };

    public void Dispose() => Directory.Delete(_directory, true);

    private string Token(string name, double hours = 1) =>
        $$$"""{"success":true,"token":{"accessToken":"{{{name}}}","refreshToken":"r-{{{name}}}","type":"Bearer","expiresIn":{{{_time.Start.AddHours(hours).ToUnixTimeMilliseconds()}}}}}""";

    private MagioClient Client(FakeHttp http) => new(_settings, _directory, http, _time, NullLogger.Instance);

    private static string Path(HttpRequestMessage request) => request.RequestUri!.AbsolutePath;

    [Fact]
    public async Task Signs_in_once_and_reuses_the_saved_session_after_a_restart()
    {
        HttpResponseMessage Answer(HttpRequestMessage request, string body) => Path(request) switch
        {
            "/v2/auth/init" => FakeHttp.Json("""{"success":true,"token":{"accessToken":"anon","type":"Temporary"}}"""),
            "/v2/auth/login" => FakeHttp.Json(Token("one")),
            _ => FakeHttp.Json("""{"success":true,"url":"https://cdn.test/a.mpd"}"""),
        };
        var first = new FakeHttp(Answer);
        Assert.Equal("https://cdn.test/a.mpd", await Client(first).GetStreamUrlAsync(StreamService.Live, "4099", default));
        Assert.Equal(["/v2/auth/init", "/v2/auth/login", "/v2/television/stream-url"], first.Requests.Select(r => r.Url.Split('?')[0]));
        Assert.Equal("Temporary anon", first.Requests[1].Authorization);
        Assert.Equal("""{"loginOrNickname":"user","password":"p\u0022ss"}""", first.Requests[1].Body);
        Assert.Equal("Bearer one", first.Requests[2].Authorization);

        var second = new FakeHttp(Answer);
        await Client(second).GetStreamUrlAsync(StreamService.Archive, "77", default);
        Assert.Contains("service=ARCHIVE", Assert.Single(second.Requests).Url);
        Assert.DoesNotContain("p\"ss", File.ReadAllText(System.IO.Path.Combine(_directory, "session.json")));

        // A new password has to be tried, not hidden by the old session.
        MagioClient.ForgetSession(_directory);
        var third = new FakeHttp(Answer);
        await Client(third).GetStreamUrlAsync(StreamService.Live, "4099", default);
        Assert.Contains(third.Requests, r => r.Url.StartsWith("/v2/auth/login", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Expired_session_is_refreshed_without_registering_a_device()
    {
        StateFile.Write(System.IO.Path.Combine(_directory, "session.json"), new MagioClient.Session("old", "r-old", "Bearer", 1));
        var http = new FakeHttp((request, _) => Path(request) == "/v2/auth/tokens"
            ? FakeHttp.Json(Token("new"))
            : FakeHttp.Json("""{"success":true,"url":"u"}"""));
        await Client(http).GetStreamUrlAsync(StreamService.Live, "1", default);
        Assert.Equal("""{"refreshToken":"r-old"}""", http.Requests[0].Body);
        Assert.Equal("Bearer new", http.Requests[1].Authorization);
        Assert.Equal(2, http.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    public async Task Failed_refresh_signs_in_again_only_when_the_token_was_rejected(HttpStatusCode status, bool signsIn)
    {
        StateFile.Write(System.IO.Path.Combine(_directory, "session.json"), new MagioClient.Session("old", "r-old", "Bearer", 1));
        var http = new FakeHttp((request, _) => Path(request) switch
        {
            "/v2/auth/tokens" => FakeHttp.Json("{}", status),
            "/v2/auth/init" => FakeHttp.Json("""{"success":true,"token":{"accessToken":"anon","type":"Temporary"}}"""),
            "/v2/auth/login" => FakeHttp.Json(Token("new")),
            _ => FakeHttp.Json("""{"success":true,"items":[]}"""),
        });
        if (signsIn)
        {
            await Client(http).GetChannelsAsync(default);
        }
        else
        {
            await Assert.ThrowsAsync<MagioException>(() => Client(http).GetChannelsAsync(default));
        }

        Assert.Equal(signsIn, http.Requests.Any(r => r.Url.StartsWith("/v2/auth/login", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Wrong_password_is_reported_plainly()
    {
        var http = new FakeHttp((request, _) => Path(request) == "/v2/auth/init"
            ? FakeHttp.Json("""{"success":true,"token":{"accessToken":"anon","type":"Temporary"}}""")
            : FakeHttp.Json("""{"success":false,"errorCode":"INVALID_CREDENTIALS","errorMessage":"x"}"""));
        var error = await Assert.ThrowsAsync<MagioException>(() => Client(http).GetChannelsAsync(default));
        Assert.Equal("Magio rejected the user name or password.", error.Message);
        Assert.False(File.Exists(System.IO.Path.Combine(_directory, "session.json")));
    }

    [Fact]
    public async Task Revoked_token_is_renewed_and_the_request_repeated()
    {
        StateFile.Write(System.IO.Path.Combine(_directory, "session.json"), new MagioClient.Session("old", "r-old", "Bearer", _time.Start.AddHours(5).ToUnixTimeMilliseconds()));
        var http = new FakeHttp((request, _) => Path(request) == "/v2/auth/tokens" ? FakeHttp.Json(Token("new"))
            : request.Headers.Authorization!.Parameter == "old" ? FakeHttp.Json("{}", HttpStatusCode.Unauthorized)
            : FakeHttp.Json("""{"success":true,"url":"u"}"""));
        Assert.Equal("u", await Client(http).GetStreamUrlAsync(StreamService.Live, "1", default));
    }

    [Fact]
    public async Task Guide_is_paged_and_fetched_once_for_all_channels()
    {
        StateFile.Write(System.IO.Path.Combine(_directory, "session.json"), new MagioClient.Session("a", "r", "Bearer", _time.Start.AddDays(5).ToUnixTimeMilliseconds()));
        var start = _time.Start.AddHours(1).ToUnixTimeMilliseconds();
        var http = new FakeHttp((request, _) =>
        {
            var offset = request.RequestUri!.Query.Contains("offset=1", StringComparison.Ordinal) ? 1 : 0;
            return FakeHttp.Json($$$"""
                {"success":true,"totalCount":2,"items":[{"programs":[{"channel":{"id":{{{offset}}}},"scheduleId":{{{offset + 10}}},
                "startTimeUTC":{{{start}}},"endTimeUTC":{{{start + 60000}}},"program":{"title":"T{{{offset}}}"}}]}]}
                """);
        });
        var guide = new GuideStore(Client(http), _directory, _time, NullLogger.Instance);
        var now = _time.Start.UtcDateTime;
        Assert.Equal("T0", Assert.Single(await guide.GetAsync("0", now, now.AddHours(3), true, default)).Title);
        Assert.Equal("11", Assert.Single(await guide.GetAsync("1", now, now.AddHours(3), true, default)).ScheduleId);
        Assert.Empty(await guide.GetAsync("1", now.AddHours(2), now.AddHours(3), true, default));
        Assert.Equal(2, http.Requests.Count);

        // A restart reads the day from disk.
        var restarted = new GuideStore(Client(http), _directory, _time, NullLogger.Instance);
        Assert.Single(await restarted.GetAsync("0", now, now.AddHours(3), true, default));
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task Channel_list_survives_an_outage()
    {
        StateFile.Write(System.IO.Path.Combine(_directory, "session.json"), new MagioClient.Session("a", "r", "Bearer", _time.Start.AddDays(5).ToUnixTimeMilliseconds()));
        var up = true;
        var http = new FakeHttp((request, _) => !up ? FakeHttp.Json("{}", HttpStatusCode.BadGateway) : Path(request) == "/home/categories"
            ? FakeHttp.Json("""{"success":true,"categories":[{"id":1,"name":"Šport","channels":[{"channelId":5}]}]}""")
            : FakeHttp.Json("""{"success":true,"items":[{"channel":{"channelId":5,"name":"Arena","logoUrl":"l","hasArchive":true}}]}"""));
        var channels = new ChannelStore(Client(http), _directory, _time, NullLogger.Instance);
        Assert.Equal(new MagioChannel("5", 1, "Arena", "l", true, "Šport"), Assert.Single(await channels.GetAsync(true, default)));
        up = false;
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Single(await channels.GetAsync(true, default));
        Assert.True(http.Requests.Count > 2);
    }

    [Fact]
    public async Task Playback_does_not_queue_behind_a_long_cooldown_but_the_guide_does()
    {
        var time = new FakeTimeProvider();
        var gate = new ApiGate(time);
        gate.Cooldown(TimeSpan.FromSeconds(60), rateLimited: true, brief: false);
        await Assert.ThrowsAsync<MagioException>(() => gate.WaitAsync(false, TimeSpan.FromSeconds(8), default));

        gate = new ApiGate(time);
        gate.Cooldown(TimeSpan.FromSeconds(60), rateLimited: true, brief: true);
        var play = gate.WaitAsync(false, TimeSpan.FromSeconds(8), default);
        var guide = gate.WaitAsync(true, null, default);
        time.Advance(TimeSpan.FromSeconds(5));
        await play.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(guide.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(60));
        await guide.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
