using System.ComponentModel.DataAnnotations;
using Jellyfin.Plugin.LiveSubtitles.Apps;
using Jellyfin.Plugin.LiveSubtitles.Listening;
using Jellyfin.Plugin.LiveSubtitles.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.LiveSubtitles.Api;

[ApiController]
[Authorize]
[Route("LiveSubtitles")]
public class LiveSubtitlesController(Listener listener, ModelStore models, Translator translator, ILibraryManager library, AppText text, KeptStore kept, IMediaSourceManager sources, Wanted wanted, Synced synced) : ControllerBase
{
    private const string Admin = "RequiresElevation";

    /// <summary>What a player is showing. ItemId is empty for a channel.</summary>
    public sealed record ListenBody(Guid? ItemId, string? SourceId, int? AudioIndex, string? PlaySession, [Range(0, 1e6)] double At);

    /// <summary>Gets the signed-in user, or null for an API key.</summary>
    private Guid? UserId => Wanted.UserOf(User);

    private string? Device => User.FindFirst("Jellyfin-DeviceId")?.Value;

    /// <summary>Gets whose player this is.</summary>
    private string Owner => $"{UserId}/{Device}";

    [AllowAnonymous]
    [HttpGet("client.js")]
    public ActionResult Client()
    {
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream(typeof(Plugin).Namespace + ".Web.client.js");
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        return File(stream, "application/javascript; charset=utf-8");
    }

    /// <summary>Where the player offers them.</summary>
    [HttpGet("Listen")]
    public ActionResult Options()
    {
        Response.Headers.CacheControl = "no-store";
        var settings = Plugin.Instance?.Configuration;
        return Ok(new { LiveTv = settings?.LiveTv == true && SpeechEngine.Supported, Videos = settings?.Videos == true && SpeechEngine.Supported });
    }

    /// <summary>Whether a movie or episode has no subtitles in the language that this person wants. Only then the player offers these.</summary>
    [HttpGet("Missing/{id}")]
    public ActionResult Missing([FromRoute] Guid id, [FromQuery] string? source, [FromQuery] int? audio)
    {
        Response.Headers.CacheControl = "no-store";
        if (UserId is not { } user || id == Guid.Empty || library.GetItemById<BaseItem>(id, user) is not Video video)
        {
            return NotFound();
        }

        var all = sources.GetStaticMediaSources(video, false);
        var version = all.FirstOrDefault(s => string.Equals(s.Id, source, StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault();
        return version is null ? NotFound() : Ok(wanted.For(user, version, audio) is var choice ? new { Missing = choice.Offer, choice.Into } : null);
    }

    /// <summary>Starts making subtitles from the sound of what this player shows.</summary>
    [HttpPost("Listen")]
    public ActionResult Start([FromBody] ListenBody body)
    {
        var settings = Plugin.Instance?.Configuration;
        if (UserId is not { } user || !SpeechEngine.Supported || (body.ItemId is null ? settings?.LiveTv : settings?.Videos) != true)
        {
            return StatusCode(403);
        }

        var video = body.ItemId is { } id && id != Guid.Empty && library.GetItemById<BaseItem>(id, user) is Video { IsFileProtocol: true, IsShortcut: false, VideoType: VideoType.VideoFile } found ? found : null;
        if (!double.IsFinite(body.At) || (body.ItemId is not null && video is null))
        {
            return NotFound();
        }

        return listener.Start(Owner, Device, body.PlaySession, video, body.SourceId, body.AudioIndex, body.At, wanted.Language(user)) is { } started
            ? Ok(Show(started, 0))
            : NotFound();
    }

    /// <summary>The subtitles that were made since the last time.</summary>
    [HttpGet("Listen/{id}")]
    public ActionResult Heard([FromRoute] Guid id, [FromQuery, Range(0, int.MaxValue)] int after, [FromQuery, Range(0, 1e6)] double at, [FromQuery] bool paused)
    {
        Response.Headers.CacheControl = "no-store";
        if (!double.IsFinite(at) || listener.Find(id, Owner) is not { } viewer)
        {
            return NotFound();
        }

        viewer.Tell(at, paused);
        return Ok(Show(viewer, after));
    }

    [HttpPost("Listen/{id}/Stop")]
    public ActionResult Stop([FromRoute] Guid id)
    {
        listener.Find(id, Owner)?.Stop.Cancel();
        return NoContent();
    }

    /// <summary>The pieces of text for an app that takes them so. See <see cref="AppText"/>.</summary>
    [HttpGet("Text/{source}/{track:int}/subtitles.m3u8")]
    public async Task<ActionResult> List([FromRoute] string source, [FromRoute] int track)
    {
        Response.Headers.CacheControl = "no-store";
        return UserId is { } user && await text.ListAsync(Device, user, source, track, User.FindFirst("Jellyfin-Token")?.Value ?? string.Empty, HttpContext.RequestAborted).ConfigureAwait(false) is { } list
            ? Content(list, "application/vnd.apple.mpegurl")
            : NotFound();
    }

    [HttpGet("Text/{source}/{track:int}/live-{number:int}.vtt")]
    public async Task Piece([FromRoute] string source, [FromRoute] int track, [FromRoute] int number)
    {
        Response.Headers.CacheControl = "no-store";
        if (UserId is not { } user || !text.Has(Device, source, track))
        {
            Response.StatusCode = 404;
            return;
        }

        Response.ContentType = "text/vtt; charset=utf-8";
        try
        {
            await text.WriteAsync(Device, user, source, track, number, Response.Body, HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // The app went somewhere else in the video.
        }
    }

    /// <summary>What the settings page shows.</summary>
    [Authorize(Policy = Admin)]
    [HttpGet("Admin/Status")]
    public ActionResult Status()
    {
        Response.Headers.CacheControl = "no-store";
        var model = ModelStore.Chosen;
        var (count, bytes) = kept.Size();
        return Ok(new
        {
            SpeechEngine.Supported,
            Model = new { model.Id, model.Megabytes, Ready = ModelStore.Find(model) is not null, Shared = ModelStore.IsShared(model), models.Progress, models.Error },
            Translation = new { Translator.Supported, Translator.On, Translator.Megabytes, Translator.Ready, translator.Progress, translator.Error, Translator.Crashed },
            Gpu = new { GpuChoice.Problem, None = SpeechEngine.NoGpu, Found = SpeechEngine.GpuFound },
            Kept = new { Count = count, Bytes = bytes },
            Synced = synced.Count,
            listener.Count,
            Load = Math.Round(listener.Load * 100)
        });
    }

    /// <summary>Downloads the speech model now, instead of when the first person needs it.</summary>
    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Model")]
    public ActionResult Download()
    {
        if (models.Progress is null)
        {
            models.Start(ModelStore.Chosen);
        }

        return NoContent();
    }

    /// <summary>Downloads the translation model now. Also lets it be tried again after a crash.</summary>
    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Translation")]
    public ActionResult DownloadTranslation()
    {
        Translator.Reset();
        translator.Start();
        return NoContent();
    }

    /// <summary>Deletes everything that was kept.</summary>
    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Kept/Clear")]
    public ActionResult Clear()
    {
        kept.Clear();
        return NoContent();
    }

    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Gpu/Reset")]
    public ActionResult ResetGpu()
    {
        GpuChoice.Reset();
        return NoContent();
    }

    private static object Show(Viewer viewer, int after) => new
    {
        viewer.Id,
        viewer.State,
        viewer.Message,
        viewer.Edge,
        viewer.Behind,
        Lines = viewer.After(after)
    };
}
