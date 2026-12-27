using System.Globalization;
using System.Xml.Linq;

namespace Jellyfin.Plugin.Magio.Streaming;

/// <summary>One audio or video track of a manifest, with a single quality already chosen.</summary>
internal sealed record DashTrack
{
    public required bool IsVideo { get; init; }

    public string? Language { get; init; }

    public string? Codecs { get; init; }

    public string? MimeType { get; init; }

    public string? FrameRate { get; init; }

    public string? SampleRate { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public long Bandwidth { get; init; }

    public required long Timescale { get; init; }

    /// <summary>Gets the listed segments as start and duration, in <see cref="Timescale"/> ticks.</summary>
    public required IReadOnlyList<(long Time, long Duration)> Segments { get; init; }

    public required string InitUrl { get; init; }

    /// <summary>Gets the absolute segment address with its $Time$ placeholder.</summary>
    public required string MediaUrl { get; init; }

    public decimal Start => (decimal)Segments[0].Time / Timescale;

    public decimal End => (decimal)(Segments[^1].Time + Segments[^1].Duration) / Timescale;
}

/// <summary>
/// The part of a DASH manifest that matters for playback. It is read from Magio's CDN and written back
/// out for FFmpeg with local segment addresses and a timeline that starts at zero.
/// </summary>
internal sealed class DashManifest
{
    private static readonly XNamespace _mpd = "urn:mpeg:dash:schema:mpd:2011";

    private DashManifest(bool isDynamic, bool isProtected, XElement root, IReadOnlyList<DashTrack> tracks)
    {
        IsDynamic = isDynamic;
        IsProtected = isProtected;
        Tracks = tracks;
        _root = root;
    }

    private readonly XElement _root;

    public bool IsDynamic { get; }

    /// <summary>Gets a value indicating whether the manifest announces DRM, which this plugin does not handle.</summary>
    public bool IsProtected { get; }

    /// <summary>Gets the tracks, video first.</summary>
    public IReadOnlyList<DashTrack> Tracks { get; }

    /// <summary>Gets a text that changes whenever the streams FFmpeg would find change.</summary>
    public string Signature => string.Join('|', Tracks.Select(t =>
        $"{t.Codecs},{t.Language},{t.Width}x{t.Height},{t.Bandwidth},{t.SampleRate}"));

    public static DashManifest Parse(string xml, string manifestUrl, int maxHeight)
    {
        var root = XElement.Parse(xml);
        if (root.Name.LocalName != "MPD")
        {
            throw new InvalidDataException("The stream is not a DASH manifest.");
        }

        var dynamic = (string?)root.Attribute("type") == "dynamic";
        var rootBase = Base(root, manifestUrl);
        var periods = Children(root, "Period").Select(p => ReadPeriod(p, Base(p, rootBase), maxHeight)).Where(p => p.Count > 0).ToList();

        // FFmpeg plays a single period: the current one when live, otherwise the programme itself.
        var tracks = dynamic ? periods.LastOrDefault() : periods.MaxBy(p => p[0].End - p[0].Start);
        if (tracks is null || !tracks[0].IsVideo)
        {
            throw new InvalidDataException("The manifest has no video track with a segment timeline.");
        }

        return new DashManifest(dynamic, root.Descendants().Any(e => e.Name.LocalName == "ContentProtection"), root, tracks);
    }

    /// <summary>Converts a point in seconds to ticks of a timescale.</summary>
    public static long ToTicks(decimal seconds, long timescale) => (long)Math.Round(seconds * timescale);

    /// <summary>Writes the manifest for FFmpeg.</summary>
    /// <param name="origin">The point, in seconds of Magio's timeline, that becomes zero.</param>
    /// <param name="live">Whether to follow the live edge. Archive streams always play from their start.</param>
    public string Render(decimal origin, bool live)
    {
        var dynamic = IsDynamic && live;
        var segments = dynamic ? TrimLive() : Tracks.Select(t => t.Segments).ToList();
        var root = new XElement(
            _mpd + "MPD",
            new XAttribute("profiles", "urn:mpeg:dash:profile:isoff-live:2011"),
            new XAttribute("type", dynamic ? "dynamic" : "static"),
            new XAttribute("minBufferTime", (string?)_root.Attribute("minBufferTime") ?? "PT2S"));
        if (dynamic)
        {
            foreach (var name in new[] { "availabilityStartTime", "publishTime", "minimumUpdatePeriod", "timeShiftBufferDepth", "suggestedPresentationDelay" })
            {
                root.Add(_root.Attribute(name));
            }
        }
        else
        {
            // Magio describes a programme that has only just ended as live; FFmpeg would then skip to its end.
            var duration = Tracks.Max(t => t.End) - origin;
            root.Add(new XAttribute("mediaPresentationDuration", string.Create(CultureInfo.InvariantCulture, $"PT{duration:0.###}S")));
        }

        var period = new XElement(_mpd + "Period", new XAttribute("id", "0"), new XAttribute("start", "PT0S"));
        root.Add(period);
        for (var i = 0; i < Tracks.Count; i++)
        {
            period.Add(RenderTrack(i, Tracks[i], segments[i], ToTicks(origin, Tracks[i].Timescale)));
        }

        return new XDocument(new XDeclaration("1.0", "utf-8", null), root).ToString(SaveOptions.DisableFormatting);
    }

    private static XElement RenderTrack(int index, DashTrack track, IReadOnlyList<(long Time, long Duration)> segments, long offset)
    {
        var timeline = new XElement(_mpd + "SegmentTimeline");
        for (var i = 0; i < segments.Count;)
        {
            var (time, duration) = segments[i];
            var repeat = 0;
            while (i + repeat + 1 < segments.Count
                && segments[i + repeat + 1].Duration == duration
                && segments[i + repeat + 1].Time == segments[i + repeat].Time + duration)
            {
                repeat++;
            }

            timeline.Add(new XElement(
                _mpd + "S",
                new XAttribute("t", time - offset),
                new XAttribute("d", duration),
                repeat > 0 ? new XAttribute("r", repeat) : null));
            i += repeat + 1;
        }

        // FFmpeg keeps these addresses for as long as it plays and only refreshes the timeline.
        return new XElement(
            _mpd + "AdaptationSet",
            new XAttribute("id", index),
            new XAttribute("contentType", track.IsVideo ? "video" : "audio"),
            Optional("mimeType", track.MimeType ?? (track.IsVideo ? "video/mp4" : "audio/mp4")),
            Optional("lang", track.Language),
            new XElement(
                _mpd + "SegmentTemplate",
                new XAttribute("timescale", track.Timescale),
                new XAttribute("initialization", $"{index}/init.mp4"),
                new XAttribute("media", $"{index}/$Time$.m4s"),
                timeline),
            new XElement(
                _mpd + "Representation",
                new XAttribute("id", index),
                new XAttribute("bandwidth", track.Bandwidth),
                Optional("codecs", track.Codecs),
                Optional("frameRate", track.FrameRate),
                Optional("audioSamplingRate", track.SampleRate),
                track.Width > 0 ? new XAttribute("width", track.Width) : null,
                track.Height > 0 ? new XAttribute("height", track.Height) : null));
    }

    private static XAttribute? Optional(string name, string? value) => string.IsNullOrEmpty(value) ? null : new XAttribute(name, value);

    /// <summary>
    /// Shortens live timelines to the same number of trailing segments, at most 45 seconds.
    /// FFmpeg starts 60 seconds before the end. With about 60 seconds listed, rounding makes it begin one
    /// segment later for video than for audio, so sound and picture drift apart by a whole segment.
    /// </summary>
    private List<IReadOnlyList<(long Time, long Duration)>> TrimLive()
    {
        var all = Tracks.Select(t => t.Segments).ToList();
        if (Tracks.Max(t => Seconds(t, t.Segments)) < 55)
        {
            return all;
        }

        var keep = Tracks.Min(t => t.Segments.Count);
        while (keep > 2 && Tracks.Any(t => Seconds(t, t.Segments.TakeLast(keep)) > 45))
        {
            keep--;
        }

        return Tracks.Select(t => (IReadOnlyList<(long, long)>)t.Segments.TakeLast(keep).ToList()).ToList();
    }

    private static decimal Seconds(DashTrack track, IEnumerable<(long Time, long Duration)> segments) =>
        (decimal)segments.Sum(s => s.Duration) / track.Timescale;

    private static List<DashTrack> ReadPeriod(XElement period, string periodBase, int maxHeight)
    {
        var tracks = new List<DashTrack>();
        foreach (var set in Children(period, "AdaptationSet"))
        {
            var representations = Children(set, "Representation").ToList();
            var kind = $"{(string?)set.Attribute("contentType")} {(string?)set.Attribute("mimeType")} {(string?)representations.FirstOrDefault()?.Attribute("mimeType")}";
            var video = kind.Contains("video", StringComparison.OrdinalIgnoreCase);
            if (representations.Count == 0 || (!video && !kind.Contains("audio", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (ReadTrack(period, set, Choose(representations, video ? maxHeight : 0), Base(set, periodBase), video) is { } track)
            {
                tracks.Add(track);
            }
        }

        // Only one video track is of any use; described audio goes last so that it is never the default.
        var best = tracks.Where(t => t.IsVideo).OrderByDescending(t => maxHeight <= 0 || t.Height <= maxHeight).ThenByDescending(t => t.Height).ThenByDescending(t => t.Bandwidth).Take(1);
        return [.. best, .. tracks.Where(t => !t.IsVideo).OrderBy(t => t.Language == "ads")];
    }

    private static XElement Choose(List<XElement> representations, int maxHeight)
    {
        var allowed = representations.Where(r => maxHeight <= 0 || Number(r, "height") <= maxHeight).ToList();
        return allowed.Count > 0
            ? allowed.OrderByDescending(r => Number(r, "height")).ThenByDescending(r => Number(r, "bandwidth")).First()
            : representations.OrderBy(r => Number(r, "height")).ThenBy(r => Number(r, "bandwidth")).First();
    }

    private static DashTrack? ReadTrack(XElement period, XElement set, XElement representation, string setBase, bool video)
    {
        // Attributes and the timeline may each sit at any level; the innermost one wins.
        var templates = new[] { representation, set, period }.SelectMany(e => Children(e, "SegmentTemplate")).ToList();
        string? Template(string name) => templates.Select(t => (string?)t.Attribute(name)).FirstOrDefault(v => v is not null);
        string? Attribute(string name) => (string?)representation.Attribute(name) ?? (string?)set.Attribute(name);

        var timeline = templates.SelectMany(t => Children(t, "SegmentTimeline")).FirstOrDefault();
        if (timeline is null
            || Template("media") is not { } media
            || Template("initialization") is not { } init
            || !media.Contains("$Time$", StringComparison.Ordinal))
        {
            return null;
        }

        var segments = new List<(long, long)>();
        long next = 0;
        foreach (var s in Children(timeline, "S"))
        {
            next = (long?)s.Attribute("t") ?? next;
            var duration = (long)s.Attribute("d")!;
            var repeat = (int?)s.Attribute("r") ?? 0;
            if (repeat < 0 || duration <= 0)
            {
                throw new InvalidDataException("The manifest uses an open-ended segment timeline.");
            }

            for (var i = 0; i <= repeat; i++)
            {
                segments.Add((next, duration));
                next += duration;
            }
        }

        if (segments.Count == 0)
        {
            return null;
        }

        var baseUrl = Base(representation, setBase);
        string Fill(string template) => ResolveUrl(baseUrl, template
            .Replace("$RepresentationID$", (string?)representation.Attribute("id"), StringComparison.Ordinal)
            .Replace("$Bandwidth$", (string?)representation.Attribute("bandwidth"), StringComparison.Ordinal));

        return new DashTrack
        {
            IsVideo = video,
            Language = ((string?)set.Attribute("lang"))?.ToLowerInvariant(),
            Codecs = Attribute("codecs"),
            MimeType = Attribute("mimeType"),
            FrameRate = Attribute("frameRate"),
            SampleRate = Attribute("audioSamplingRate"),
            Width = (int)Number(representation, "width"),
            Height = (int)Number(representation, "height"),
            Bandwidth = Number(representation, "bandwidth"),
            Timescale = long.TryParse(Template("timescale"), CultureInfo.InvariantCulture, out var timescale) && timescale > 0 ? timescale : 1,
            Segments = segments,
            InitUrl = Fill(init),
            MediaUrl = Fill(media),
        };
    }

    private static IEnumerable<XElement> Children(XElement element, string name) => element.Elements().Where(e => e.Name.LocalName == name);

    private static long Number(XElement element, string name) =>
        long.TryParse((string?)element.Attribute(name), CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static string Base(XElement element, string inherited) =>
        Children(element, "BaseURL").FirstOrDefault()?.Value.Trim() is { Length: > 0 } url ? ResolveUrl(inherited, url) : inherited;

    /// <summary>Resolves a reference without re-encoding it: CDN addresses may be signed byte for byte.</summary>
    internal static string ResolveUrl(string baseUrl, string reference)
    {
        if (reference.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || reference.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return reference;
        }

        var scheme = baseUrl.IndexOf("://", StringComparison.Ordinal);
        if (reference.StartsWith("//", StringComparison.Ordinal))
        {
            return baseUrl[..(scheme + 1)] + reference;
        }

        var end = baseUrl.IndexOfAny(['?', '#']);
        var path = end < 0 ? baseUrl : baseUrl[..end];
        var root = path.IndexOf('/', scheme + 3);
        var origin = root < 0 ? path : path[..root];
        if (reference.StartsWith('/'))
        {
            return origin + reference;
        }

        var folder = root < 0 ? "/" : path[root..(path.LastIndexOf('/') + 1)];
        while (true)
        {
            if (reference.StartsWith("./", StringComparison.Ordinal))
            {
                reference = reference[2..];
            }
            else if (reference.StartsWith("../", StringComparison.Ordinal))
            {
                reference = reference[3..];
                folder = folder.Length > 1 ? folder[..(folder.LastIndexOf('/', folder.Length - 2) + 1)] : folder;
            }
            else
            {
                return origin + folder + reference;
            }
        }
    }
}
