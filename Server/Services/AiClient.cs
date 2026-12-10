using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Client.Ai;

namespace Server.Services;

/// <summary>
/// Talks to OpenAI, Anthropic and Google over plain HTTP.
///
/// Three providers, one shape: build a system prompt, send the question plus a projection
/// of the drawing, get back a JSON object with an answer and a list of proposed edits.
/// Written against the HTTP APIs rather than three SDKs deliberately — the Server project
/// otherwise carries exactly one package reference, and each provider here is about twenty
/// lines of request building. The cost is that we own the request shape; the benefit is one
/// code path, one place to fix, and no dependency to keep current for a feature whose
/// providers all speak JSON over POST anyway.
///
/// Structured output is requested natively where the provider has a flag that is safe
/// across model versions (OpenAI's json_object, Gemini's responseMimeType) and asked for in
/// the prompt everywhere. Parsing is defensive regardless: the model is allowed to be
/// imperfect, but the user's drawing is not allowed to be damaged by it, so anything that
/// doesn't parse is reported rather than guessed at.
/// </summary>
public class AiClient
{
    private readonly IHttpClientFactory _http;
    private readonly ILogger<AiClient> _log;

    public AiClient(IHttpClientFactory http, ILogger<AiClient> log)
    {
        _http = http;
        _log = log;
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public async Task<AiAskResponse> AskAsync(
        string provider, string apiKey, string model, AiAskRequest req, CancellationToken ct)
    {
        var system = BuildSystemPrompt();
        var user = BuildUserPrompt(req);

        try
        {
            var raw = provider switch
            {
                AiProviders.OpenAi => await CallOpenAiAsync(apiKey, model, system, user, ct),
                AiProviders.Anthropic => await CallAnthropicAsync(apiKey, model, system, user, ct),
                AiProviders.Gemini => await CallGeminiAsync(apiKey, model, system, user, ct),
                _ => throw new InvalidOperationException($"Unknown provider '{provider}'."),
            };

            if (raw.Error != null)
                return new AiAskResponse { Error = raw.Error, Model = model };

            return ParseAnswer(raw.Text, model);
        }
        catch (TaskCanceledException)
        {
            return new AiAskResponse
            {
                Error = "The provider took too long to answer. Try a shorter question, or a faster model.",
                Model = model,
            };
        }
        catch (Exception ex)
        {
            // Log the detail, show the user something useful. The exception text can carry a
            // URL but never the key — it is only ever set as a header, never in a message.
            _log.LogError(ex, "AI request to {Provider} failed.", provider);
            return new AiAskResponse { Error = $"Couldn't reach {AiProviders.DisplayName(provider)}: {ex.Message}", Model = model };
        }
    }

    // ---------------------------------------------------------------- prompts

    private static string BuildSystemPrompt()
    {
        var ops = string.Join("\n", new[]
        {
            "  set_device_label     sheet,node,from,to",
            "  set_device_category  sheet,node,from,to",
            "  set_port_name        sheet,node,port,from,to",
            "  set_port_type        sheet,node,port,from,to",
            "  set_cable_label      sheet,cable,from,to",
            "  set_cable_type       sheet,cable,from,to   (to must be an existing cable type)",
            "  set_text             sheet,text,from,to",
            "  set_sheet_name       sheet,from,to",
            "  delete_cable         sheet,cable,from      (from = its current label)",
            "  delete_device        sheet,node,from       (from = its current label)",
            "  add_cable            sheet,node,port,toNode,toPort,cableType,to  (to = the new label)",
        });

        return $$"""
You are an assistant inside Loopback, an AV/IT signal-flow drawing tool. You are given a
compact projection of the user's drawing and a question about it.

THE PROJECTION FORMAT
  SHEET s0 "name"                          a tab in the document
  D s0.n4 "LABEL" Manufacturer|Model [Category]    a device; s0.n4 is its handle
    p2 "Port name" Type/Direction          a port; p2 is its index on that device
  C s0.c9 "CABLE-LABEL" CableType n4.p2->n7.p0     a connection; s0.c9 is its handle
  T s0.t1 "text"                           a text annotation
  CABLETYPES name|prefix|partNumber|jacketColour   the document's cable types

ANSWERING
Answer the question directly and briefly, in plain prose. Refer to things by their label
("AMP-1", "D-14"), never by handle — handles are internal. You may be asked to find
problems, explain a signal path, count things, or just look something up.

PROPOSING CHANGES
When the user asks for something to be changed, return edits. Rules:
 - Use the handles exactly as they appear in the projection.
 - "from" must be the value currently in the projection. It is checked before applying, and
   an edit whose "from" does not match is discarded. Never guess it.
 - One edit per thing changed. Do not bundle.
 - "reason" is one short line shown to the user next to a checkbox. Always fill it.
 - Propose ONLY what was asked for. If asked to fix spelling, do not also renumber cables.
 - If nothing needs changing, return an empty edits array and say so in the answer.
 - Deleting is destructive and the user must opt in; only ever propose it when explicitly
   asked to remove something.

OPERATIONS
{{ops}}

OUTPUT
Reply with one JSON object and nothing else — no prose outside it, no markdown fence:
{"answer": "...", "edits": [{"op": "...", "sheet": "s0", ...}]}
""";
    }

    private static string BuildUserPrompt(AiAskRequest req) => $"""
The user is currently looking at the sheet named "{req.ActiveSheet}". "this sheet" means
that one; a question with no sheet mentioned may still concern the whole document.

=== DRAWING ===
{req.Projection}
=== END DRAWING ===

QUESTION: {req.Question}
""";

    // ---------------------------------------------------------------- providers

    private readonly record struct Raw(string Text, string? Error);

    private async Task<Raw> CallOpenAiAsync(string key, string model, string system, string user, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = user },
            },
            // json_object rather than a json_schema: it is accepted by every chat model that
            // supports structured output at all, where a schema is rejected by some. The
            // prompt already pins the shape and the parser validates it.
            ["response_format"] = new { type = "json_object" },
        };
        // No max_tokens and no temperature on purpose: newer models reject max_tokens (they
        // want max_completion_tokens) and reject any temperature but the default, and the
        // user picks the model here, so sending neither is what works across all of them.

        using var client = NewClient();
        using var msg = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions");
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        msg.Content = Json(body);

        using var res = await client.SendAsync(msg, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) return new Raw("", ProviderError("OpenAI", res.StatusCode, text));

        using var doc = JsonDocument.Parse(text);
        var choice = doc.RootElement.GetProperty("choices")[0];
        if (choice.TryGetProperty("finish_reason", out var fr) && fr.GetString() == "length")
            return new Raw("", "OpenAI cut the answer short (token limit). Try a narrower question.");
        return new Raw(choice.GetProperty("message").GetProperty("content").GetString() ?? "", null);
    }

    private async Task<Raw> CallAnthropicAsync(string key, string model, string system, string user, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            // Required by this API. 8k is far more than an answer plus a page of edits, and
            // small enough that a non-streaming request stays inside the HTTP timeout.
            ["max_tokens"] = 8000,
            ["system"] = system,
            ["messages"] = new object[] { new { role = "user", content = user } },
        };
        // Thinking is deliberately not set: on current Claude models omitting it runs
        // adaptive thinking, and the models that removed budget_tokens reject the old shape.

        using var client = NewClient();
        using var msg = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        msg.Headers.Add("x-api-key", key);
        msg.Headers.Add("anthropic-version", "2023-06-01");
        msg.Content = Json(body);

        using var res = await client.SendAsync(msg, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) return new Raw("", ProviderError("Claude", res.StatusCode, text));

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;

        // A safety classifier can decline with HTTP 200, so stop_reason is checked before
        // the content is read rather than after it comes back empty.
        if (root.TryGetProperty("stop_reason", out var sr))
        {
            var reason = sr.GetString();
            if (reason == "refusal")
                return new Raw("", "Claude declined to answer this one. Rephrasing usually clears it.");
            if (reason == "max_tokens")
                return new Raw("", "Claude cut the answer short (token limit). Try a narrower question.");
        }

        // Several content blocks can come back (thinking blocks among them); the answer is
        // whatever text blocks there are, joined.
        var sb = new StringBuilder();
        foreach (var block in root.GetProperty("content").EnumerateArray())
            if (block.TryGetProperty("type", out var t) && t.GetString() == "text")
                sb.Append(block.GetProperty("text").GetString());
        return new Raw(sb.ToString(), null);
    }

    private async Task<Raw> CallGeminiAsync(string key, string model, string system, string user, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["systemInstruction"] = new { parts = new[] { new { text = system } } },
            ["contents"] = new object[] { new { role = "user", parts = new[] { new { text = user } } } },
            ["generationConfig"] = new { responseMimeType = "application/json" },
        };

        using var client = NewClient();
        // The model name goes in the path, so it is escaped — it comes from a text box.
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
        using var msg = new HttpRequestMessage(HttpMethod.Post, url);
        // Header rather than ?key=, so the key never lands in a URL, a log line or a referrer.
        msg.Headers.Add("x-goog-api-key", key);
        msg.Content = Json(body);

        using var res = await client.SendAsync(msg, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) return new Raw("", ProviderError("Gemini", res.StatusCode, text));

        using var doc = JsonDocument.Parse(text);
        if (!doc.RootElement.TryGetProperty("candidates", out var cands) || cands.GetArrayLength() == 0)
            return new Raw("", "Gemini returned no answer — usually its safety filter. Try rephrasing.");

        var cand = cands[0];
        if (cand.TryGetProperty("finishReason", out var fin) &&
            fin.GetString() is { } f && f != "STOP")
            return new Raw("", $"Gemini stopped early ({f}). Try a narrower question.");

        var sb = new StringBuilder();
        foreach (var part in cand.GetProperty("content").GetProperty("parts").EnumerateArray())
            if (part.TryGetProperty("text", out var pt)) sb.Append(pt.GetString());
        return new Raw(sb.ToString(), null);
    }

    private HttpClient NewClient()
    {
        var c = _http.CreateClient("ai");
        // Well past the default 100s: a large drawing plus a thinking model is slow, and a
        // timeout the user reads as "broken" is worse than waiting.
        c.Timeout = TimeSpan.FromMinutes(3);
        return c;
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    /// <summary>
    /// A readable line from a provider's error body. The common cases — a bad key, no
    /// credit, a model that doesn't exist — all arrive as a message field, and saying which
    /// is much more use than "400 Bad Request".
    /// </summary>
    private static string ProviderError(string name, System.Net.HttpStatusCode code, string body)
    {
        string? detail = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err))
                detail = err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m)
                    ? m.GetString()
                    : err.GetRawText();
            else if (root.TryGetProperty("message", out var m2))
                detail = m2.GetString();
        }
        catch { /* not JSON — fall through to the status code */ }

        var hint = (int)code switch
        {
            401 or 403 => " Check the API key in AI Settings.",
            404 => " Check the model name in AI Settings.",
            429 => " Rate limited, or the account is out of credit.",
            _ => "",
        };
        return $"{name} returned {(int)code}: {detail ?? body[..Math.Min(body.Length, 300)]}{hint}";
    }

    // ---------------------------------------------------------------- parsing

    /// <summary>
    /// Turns the model's reply into an answer and a list of edits. Tolerant of a markdown
    /// fence and of prose either side of the object, because the providers differ in how
    /// strictly they honour "JSON only" — but never tolerant of a malformed edit, which is
    /// dropped rather than half-applied.
    /// </summary>
    private AiAskResponse ParseAnswer(string text, string model)
    {
        var json = ExtractJsonObject(text);
        if (json == null)
            return new AiAskResponse
            {
                // Not an error state exactly: a model that ignored the format but answered
                // the question is still useful, so the prose is shown and edits are skipped.
                Answer = text.Trim(),
                Model = model,
            };

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var res = new AiAskResponse
            {
                Answer = root.TryGetProperty("answer", out var a) ? a.GetString() ?? "" : "",
                Model = model,
            };

            if (root.TryGetProperty("edits", out var edits) && edits.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in edits.EnumerateArray())
                {
                    AiEdit? edit = null;
                    try { edit = e.Deserialize<AiEdit>(JsonOpts); }
                    catch (JsonException) { /* one bad edit must not lose the rest */ }
                    if (edit == null || !AiEditOps.All.Contains(edit.Op)) continue;
                    res.Edits.Add(edit);
                }
            }

            if (res.Answer.Length == 0 && res.Edits.Count == 0)
                res.Answer = text.Trim();
            return res;
        }
        catch (JsonException)
        {
            return new AiAskResponse { Answer = text.Trim(), Model = model };
        }
    }

    /// <summary>
    /// The outermost {...} in the text, brace-matched so a nested object doesn't end it
    /// early. Quote- and escape-aware, since labels legitimately contain braces and quotes.
    /// </summary>
    private static string? ExtractJsonObject(string text)
    {
        int start = text.IndexOf('{');
        if (start < 0) return null;

        int depth = 0;
        bool inString = false, escape = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (escape) { escape = false; continue; }
            if (c == '\\' && inString) { escape = true; continue; }
            if (c == '"') { inString = !inString; continue; }
            if (inString) continue;
            if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return text[start..(i + 1)];
        }
        return null;
    }
}
