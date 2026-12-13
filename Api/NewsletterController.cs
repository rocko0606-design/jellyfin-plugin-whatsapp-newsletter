using System.Net.Mime;
using Jellyfin.Plugin.WhatsAppNewsletter.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.WhatsAppNewsletter.Api;

[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("WhatsAppNewsletter")]
[Produces(MediaTypeNames.Application.Json)]
public class NewsletterController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;

    public NewsletterController(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
    }

    [HttpPost("TestConnection")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> TestConnection([FromBody] TestConnectionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.WahaUrl))
        {
            return BadRequest(new { success = false, message = "Bitte eine gültige WAHA-URL eingeben." });
        }

        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(8);

            var url = $"{request.WahaUrl.TrimEnd('/')}/api/sessions";
            var msg = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(request.WahaApiKey))
            {
                msg.Headers.Add("X-Api-Key", request.WahaApiKey.Trim());
            }

            var response = await client.SendAsync(msg);
            if (response.IsSuccessStatusCode)
            {
                return Ok(new { success = true, message = "Verbindung zu WAHA erfolgreich hergestellt!" });
            }

            return Ok(new
            {
                success = false,
                message = $"WAHA antwortete mit Status {(int)response.StatusCode} ({response.ReasonPhrase}). Prüfe den API-Key."
            });
        }
        catch (Exception ex)
        {
            return Ok(new { success = false, message = $"Verbindung fehlgeschlagen: {ex.Message}" });
        }
    }

    [HttpGet("Preview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetPreview()
    {
        var service = Plugin.Instance?.NewsletterService;
        if (service == null)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { message = "NewsletterService nicht aktiv." });
        }

        var preview = service.BuildPreview(includeRecentFallback: true);
        return Ok(new
        {
            text = preview.Text,
            primaryPosterItemId = preview.PrimaryPosterItemId,
            queuedCount = preview.QueuedCount,
            highlightCount = preview.HighlightCount
        });
    }

    [HttpPost("SendNow")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> SendNow()
    {
        var service = Plugin.Instance?.NewsletterService;
        if (service == null)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { success = false, message = "NewsletterService nicht aktiv." });
        }

        var (success, message) = await service.SendNewsletterAsync(includeRecentFallback: true);
        return Ok(new { success, message });
    }
}

public class TestConnectionRequest
{
    public string WahaUrl { get; set; } = string.Empty;
    public string WahaApiKey { get; set; } = string.Empty;
}
