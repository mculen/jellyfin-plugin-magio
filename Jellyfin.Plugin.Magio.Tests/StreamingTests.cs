using System.Buffers.Binary;
using System.Net;
using System.Xml.Linq;
using Jellyfin.Plugin.Magio.Streaming;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Jellyfin.Plugin.Magio.Tests;

public class StreamingTests
{
    private const long VideoStart = 17950752063860000;
    private const long AudioStart = 86163609906976;

    // The segment pattern is the one magiogo-iptv-server recorded from Magio.
    private static string Mpd(string type = "dynamic", string extra = "") => $"""
        <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="{type}" minimumUpdatePeriod="PT10S"><Period>{extra}
        <AdaptationSet contentType="audio" lang="ads"><SegmentTemplate timescale="48000" initialization="Q($Bandwidth$)/Init(ads)" media="Q($Bandwidth$)/Fragments(ads=$Time$)?s=%2F">
        <SegmentTimeline><S t="{AudioStart}" d="480256"/><S d="479232"/><S d="480256" r="2"/><S d="479232"/></SegmentTimeline></SegmentTemplate><Representation id="x" bandwidth="64000"/></AdaptationSet>
        <AdaptationSet contentType="video"><SegmentTemplate timescale="10000000" initialization="Q($Bandwidth$)/Init(video)" media="Q($Bandwidth$)/Fragments(video=$Time$)">
        <SegmentTimeline><S t="{VideoStart}" d="100000000" r="5"/></SegmentTimeline></SegmentTemplate>
        <Representation id="lo" height="576" bandwidth="1000"/><Representation id="hi" height="1080" bandwidth="5000"/></AdaptationSet>
        <AdaptationSet contentType="audio" lang="slo"><SegmentTemplate timescale="48000" initialization="Q($Bandwidth$)/Init(a)" media="Q($Bandwidth$)/Fragments(a=$Time$)">
        <SegmentTimeline><S t="{AudioStart}" d="480256"/><S d="479232"/><S d="480256" r="2"/><S d="479232"/></SegmentTimeline></SegmentTemplate><Representation id="a" bandwidth="128000"/></AdaptationSet>
        </Period></MPD>
        """;

    private static IEnumerable<XElement> Find(XElement root, string name) => root.Descendants().Where(e => e.Name.LocalName == name);

    [Fact]
    public void Best_video_and_all_audio_are_kept_with_description_last()
    {
        var manifest = DashManifest.Parse(Mpd(), "https://cdn.test/x/live.isml/m.mpd?t=1", 0);
        Assert.Equal([1080, 0, 0], manifest.Tracks.Select(t => t.Height));
        Assert.Equal([null, "slo", "ads"], manifest.Tracks.Select(t => t.Language));
        Assert.Equal("https://cdn.test/x/live.isml/Q(5000)/Fragments(video=$Time$)", manifest.Tracks[0].MediaUrl);
        Assert.Equal("https://cdn.test/x/live.isml/Q(64000)/Fragments(ads=$Time$)?s=%2F", manifest.Tracks[2].MediaUrl);
        Assert.Equal(576, DashManifest.Parse(Mpd(), "https://cdn.test/m.mpd", 720).Tracks[0].Height);
    }

    [Fact]
    public void Live_timeline_is_trimmed_evenly_and_starts_near_zero()
    {
        var manifest = DashManifest.Parse(Mpd(), "https://cdn.test/m.mpd", 0);
        var origin = manifest.Tracks.Min(t => t.Start);
        var root = XElement.Parse(manifest.Render(origin, true));
        Assert.Equal("dynamic", (string?)root.Attribute("type"));
        var starts = Find(root, "SegmentTimeline").Select(t => (long)t.Elements().First().Attribute("t")!).ToList();
        Assert.All(Find(root, "SegmentTimeline"), t => Assert.Equal(4, t.Elements().Sum(s => 1 + ((int?)s.Attribute("r") ?? 0))));
        Assert.InRange(starts[0] / 10000000m, 19.9m, 20.2m);
        Assert.InRange(starts[1] / 48000m, 19.9m, 20.2m);
    }

    [Theory]
    [InlineData("static")]
    [InlineData("dynamic")]
    public void Archive_is_always_static_and_complete(string type)
    {
        var manifest = DashManifest.Parse(Mpd(type), "https://cdn.test/m.mpd", 0);
        var root = XElement.Parse(manifest.Render(manifest.Tracks.Min(t => t.Start), false));
        Assert.Equal("static", (string?)root.Attribute("type"));
        Assert.Null(root.Attribute("minimumUpdatePeriod"));
        Assert.StartsWith("PT60", (string?)root.Attribute("mediaPresentationDuration"));
        Assert.Equal("5", (string?)Find(root, "S").First().Attribute("r"));
    }

    [Theory]
    [InlineData("https://c.test/a/b/m.mpd?x=/y", "seg", "https://c.test/a/b/seg")]
    [InlineData("https://c.test/a/b/m.mpd", "../seg%2f1", "https://c.test/a/seg%2f1")]
    [InlineData("https://c.test/a/b/", "./s", "https://c.test/a/b/s")]
    [InlineData("https://c.test/a/b", "/s", "https://c.test/s")]
    [InlineData("https://c.test", "s", "https://c.test/s")]
    [InlineData("https://c.test/a", "//d.test/s", "https://d.test/s")]
    [InlineData("https://c.test/a", "http://d.test/s", "http://d.test/s")]
    public void Addresses_are_resolved_byte_for_byte(string baseUrl, string reference, string expected) =>
        Assert.Equal(expected, DashManifest.ResolveUrl(baseUrl, reference));

    [Fact]
    public void Manifests_without_a_timeline_are_refused()
    {
        const string Xml = """<MPD><Period><AdaptationSet contentType="video"><SegmentTemplate media="$Number$" initialization="i" duration="4"/><Representation id="1"/></AdaptationSet></Period></MPD>""";
        Assert.Throws<InvalidDataException>(() => DashManifest.Parse(Xml, "https://c.test/", 0));
    }

    [Fact]
    public async Task Timestamps_are_shifted_and_everything_else_is_untouched()
    {
        var segment = Join(Sidx(48000, 100000), Moof(1, 100000), Box("mdat", [1, 2, 3]), Moof(0, 98000), Box("mdat", [4]));
        var output = new MemoryStream();
        await Mp4Rebaser.CopyAsync(new Trickle(segment), output, 2, 48000, default);
        Assert.Equal(Join(Sidx(48000, 4000), Moof(1, 4000), Box("mdat", [1, 2, 3]), Moof(0, 2000), Box("mdat", [4])), output.ToArray());
    }

    [Fact]
    public void Timescale_is_read_from_the_initialization_segment()
    {
        var mdhd = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(12), 48000);
        var init = Join(Box("ftyp", [0, 0, 0, 0]), Box("moov", Join(Box("mvhd", new byte[100]), Box("trak", Join(Box("tkhd", new byte[80]), Box("mdia", Box("mdhd", mdhd)))))));
        Assert.Equal(48000, Mp4Rebaser.ReadTimescale(init));
        Assert.Equal(0, Mp4Rebaser.ReadTimescale([1, 2, 3]));
    }

    [Fact]
    public async Task Rejected_segment_renews_the_address_and_keeps_the_timeline()
    {
        var resolved = 0;
        var http = new FakeHttp((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/1/m.mpd" or "/2/m.mpd" => new(HttpStatusCode.OK) { Content = new StringContent(Mpd("static")) },
            var p when p.EndsWith("Init(video)", StringComparison.Ordinal) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Box("ftyp", [])) },
            var p when p.StartsWith("/1/", StringComparison.Ordinal) => new(HttpStatusCode.Forbidden),
            _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Moof(1, VideoStart + 100000000)) },
        });
        using var session = new StreamSession(
            _ => Task.FromResult($"https://cdn.test/{++resolved}/m.mpd"), false, 0, http, new FakeTimeProvider(), NullLogger.Instance);
        var before = await session.GetManifestAsync(default);
        var time = (long)Find(XElement.Parse(before.Xml), "S").First().Attribute("t")! + 100000000;
        using var segment = await session.OpenSegmentAsync(0, time, default);
        var output = new MemoryStream();
        await segment!.CopyToAsync(output, default);
        Assert.Equal(Moof(1, time), output.ToArray());
        Assert.Equal($"/2/Q(5000)/Fragments(video={VideoStart + 100000000})", http.Requests[^1].Url);
        Assert.Equal(2, resolved);
        Assert.Equal(before.Xml, (await session.GetManifestAsync(default)).Xml);
        Assert.Null(await session.OpenSegmentAsync(9, 0, default));
    }

    [Fact]
    public async Task Live_manifest_is_refreshed_from_the_same_address_with_a_fixed_zero_point()
    {
        var time = new FakeTimeProvider();
        var shift = 0L;
        var http = new FakeHttp((_, _) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(Mpd()
                .Replace($"{VideoStart}", $"{VideoStart + (shift * 100000000)}", StringComparison.Ordinal)
                .Replace($"{AudioStart}", $"{AudioStart + (shift * 480000)}", StringComparison.Ordinal)),
        });
        var resolved = 0;
        using var session = new StreamSession(_ => Task.FromResult($"https://cdn.test/{++resolved}.mpd"), true, 0, http, time, NullLogger.Instance);
        long First(string xml) => (long)Find(XElement.Parse(xml), "S").First().Attribute("t")!;
        var before = First((await session.GetManifestAsync(default)).Xml);
        shift = 1;
        Assert.Equal(before, First((await session.GetManifestAsync(default)).Xml));
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(before + 100000000, First((await session.GetManifestAsync(default)).Xml));
        Assert.Equal((1, 2), (resolved, http.Requests.Count));

        // Four segments are listed; the fifth has to wait for the next refresh.
        Assert.Null(await session.OpenSegmentAsync(0, before + (5 * 100000000), default));
        Assert.NotNull(await session.OpenSegmentAsync(0, before + (4 * 100000000), default));
    }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static byte[] Box(string type, byte[] body)
    {
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    private static byte[] Moof(byte version, long time)
    {
        var tfdt = new byte[version == 1 ? 12 : 8];
        tfdt[0] = version;
        if (version == 1)
        {
            BinaryPrimitives.WriteInt64BigEndian(tfdt.AsSpan(4), time);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(tfdt.AsSpan(4), (uint)time);
        }

        return Box("moof", Join(Box("mfhd", new byte[8]), Box("traf", Join(Box("tfhd", new byte[8]), Box("tfdt", tfdt), Box("trun", new byte[8])))));
    }

    private static byte[] Sidx(uint timescale, long time)
    {
        var sidx = new byte[32];
        sidx[0] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(sidx.AsSpan(8), timescale);
        BinaryPrimitives.WriteInt64BigEndian(sidx.AsSpan(12), time);
        return Box("sidx", sidx);
    }

    /// <summary>Delivers a few bytes at a time, like a slow network.</summary>
    private sealed class Trickle(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(5, buffer.Length)], cancellationToken);
    }
}
