using System.Net;
using Jellyfin.Plugin.Magio.Api;
using Jellyfin.Plugin.Magio.Streaming;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Magio.Controllers;

/// <summary>Serves Magio streams to the server's own FFmpeg, and the settings page's connection test.</summary>
[ApiController]
[Route("Magio")]
[ApiExplorerSettings(IgnoreApi = true)]
public class MagioController : ControllerBase
{
    private const string StreamRoute = "Stream/{service}/{id}/{token}/";

    private readonly StreamRegistry _streams;
    private readonly MagioService _magio;
    private readonly ILogger<MagioController> _logger;

    public MagioController(IServiceProvider services)
    {
        // The plugin's own types are internal, so they cannot appear in this public signature.
        _streams = services.GetRequiredService<StreamRegistry>();
        _magio = services.GetRequiredService<MagioService>();
        _logger = services.GetRequiredService<ILogger<MagioController>>();
    }

    /// <summary>Signs in with the saved settings and counts the channels.</summary>
    [HttpPost("Test")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> Test(CancellationToken cancellationToken)
    {
        try
        {
            var channels = await _magio.Client.GetChannelsAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new { Success = true, Channels = channels.Count, Archive = channels.Count(c => c.HasArchive) });
        }
        catch (MagioException ex)
        {
            return Ok(new { Success = false, Error = ex.Message });
        }
    }

    [HttpGet(StreamRoute + "manifest.mpd")]
    [HttpHead(StreamRoute + "manifest.mpd")]
    [AllowAnonymous]
    [ServerOnly]
    public Task<ActionResult> GetManifest(string service, string id, string token, CancellationToken cancellationToken) =>
        ServeAsync(service, id, token, async session =>
        {
            var (xml, _) = await session.GetManifestAsync(cancellationToken).ConfigureAwait(false);
            Response.Headers.CacheControl = "no-store";
            return Content(xml, "application/dash+xml");
        });

    [HttpGet(StreamRoute + "{track:int}/init.mp4")]
    [AllowAnonymous]
    [ServerOnly]
    public Task<ActionResult> GetInit(string service, string id, string token, int track, CancellationToken cancellationToken) =>
        ServeAsync(service, id, token, async session =>
            await session.GetInitAsync(track, cancellationToken).ConfigureAwait(false) is { } data ? File(data, "video/mp4") : NotFound());

    [HttpGet(StreamRoute + "{track:int}/{time:long}.m4s")]
    [AllowAnonymous]
    [ServerOnly]
    public Task<ActionResult> GetSegment(string service, string id, string token, int track, long time, CancellationToken cancellationToken) =>
        ServeAsync(service, id, token, async session =>
        {
            using var segment = await session.OpenSegmentAsync(track, time, cancellationToken).ConfigureAwait(false);
            if (segment is null)
            {
                // Not published yet. FFmpeg refreshes the manifest and asks again at once, so slow it down.
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                return NotFound();
            }

            if (segment.Status != HttpStatusCode.OK)
            {
                _logger.LogWarning("The Magio CDN answered {Status} for a segment", (int)segment.Status);
                return NotFound();
            }

            Response.ContentType = "video/mp4";
            Response.ContentLength = segment.Length;
            await segment.CopyToAsync(Response.Body, cancellationToken).ConfigureAwait(false);
            return new EmptyResult();
        });

    private async Task<ActionResult> ServeAsync(string service, string id, string token, Func<StreamSession, Task<ActionResult>> serve)
    {
        if (!Enum.TryParse<StreamService>(service, out var kind) || _streams.Find(kind, id, token) is not { } session)
        {
            return NotFound();
        }

        try
        {
            return await serve(session).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception ex) when (ex is MagioException or HttpRequestException or IOException or System.Xml.XmlException)
        {
            _logger.LogWarning("Magio stream {Service} {Id} failed: {Reason}", kind, id, ex.Message);
            if (Response.HasStarted)
            {
                // Break the connection so that FFmpeg does not take half a segment for a whole one.
                HttpContext.Abort();
                return new EmptyResult();
            }

            return StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>Refuses requests from other machines: only the FFmpeg next to this server reads these addresses.</summary>
    private sealed class ServerOnlyAttribute : ActionFilterAttribute
    {
        public override void OnActionExecuting(ActionExecutingContext context)
        {
            var connection = context.HttpContext.Connection;
            if (connection.RemoteIpAddress is { } remote
                && !IPAddress.IsLoopback(remote)
                && !Same(remote, connection.LocalIpAddress))
            {
                context.Result = new NotFoundResult();
            }
        }

        private static bool Same(IPAddress a, IPAddress? b) => b is not null && a.MapToIPv6().Equals(b.MapToIPv6());
    }
}
