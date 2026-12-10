using System.Security.Claims;
using Client.Ai;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace Server.Controllers;

/// <summary>
/// The AI assistant's server half, and the only thing that ever holds a decrypted API key.
///
/// The browser never receives key material — not the key it just saved, not a masked form
/// of it beyond the last four characters. Every provider call is made from here with the
/// key attached server-side, so a key cannot leak through the network tab, a cached
/// response, or a copy of the .lf file.
///
/// Everything is scoped to the signed-in user by User.Identity.Name rather than by anything
/// the caller sends, so one account cannot read, spend or delete another's key.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AiController : ControllerBase
{
    private readonly AiKeyStore _keys;
    private readonly AiClient _client;

    public AiController(AiKeyStore keys, AiClient client)
    {
        _keys = keys;
        _client = client;
    }

    private string CurrentUser => User.FindFirstValue(ClaimTypes.Name) ?? "";

    /// <summary>Status for every provider. Never includes a key.</summary>
    [HttpGet("keys")]
    public async Task<IActionResult> GetKeys() => Ok(await _keys.GetStatusAsync(CurrentUser));

    [HttpPut("keys")]
    public async Task<IActionResult> SaveKey([FromBody] AiKeyRequest req)
    {
        var provider = (req.Provider ?? "").Trim().ToLowerInvariant();
        if (!AiProviders.IsKnown(provider)) return BadRequest(new { error = "Unknown provider." });

        var key = (req.ApiKey ?? "").Trim();
        var model = (req.Model ?? "").Trim();

        // An empty key with a model means "just change the model" — the settings dialog
        // sends that when the user edits the model box without re-pasting the key, which
        // it cannot do because it never had the key to begin with.
        if (key.Length == 0)
        {
            if (await _keys.SetModelAsync(CurrentUser, provider, model))
                return Ok(await _keys.GetStatusAsync(CurrentUser));
            return BadRequest(new { error = "No key saved for that provider yet — paste one first." });
        }

        if (key.Length < 16) return BadRequest(new { error = "That doesn't look like an API key." });

        await _keys.SaveAsync(CurrentUser, provider, key, model);
        return Ok(await _keys.GetStatusAsync(CurrentUser));
    }

    [HttpDelete("keys/{provider}")]
    public async Task<IActionResult> DeleteKey(string provider)
    {
        provider = (provider ?? "").Trim().ToLowerInvariant();
        if (!AiProviders.IsKnown(provider)) return BadRequest(new { error = "Unknown provider." });
        await _keys.DeleteAsync(CurrentUser, provider);
        return Ok(await _keys.GetStatusAsync(CurrentUser));
    }

    [HttpPost("ask")]
    public async Task<IActionResult> Ask([FromBody] AiAskRequest req, CancellationToken ct)
    {
        var provider = (req.Provider ?? "").Trim().ToLowerInvariant();
        if (!AiProviders.IsKnown(provider))
            return Ok(new AiAskResponse { Error = "Pick a provider in AI Settings first." });

        if (string.IsNullOrWhiteSpace(req.Question))
            return Ok(new AiAskResponse { Error = "Ask a question first." });

        var saved = await _keys.GetKeyAsync(CurrentUser, provider);
        if (saved == null)
            return Ok(new AiAskResponse
            {
                Error = $"No API key saved for {AiProviders.DisplayName(provider)}. Add one in AI Settings.",
            });

        var result = await _client.AskAsync(provider, saved.Value.Key, saved.Value.Model, req, ct);
        return Ok(result);
    }
}
