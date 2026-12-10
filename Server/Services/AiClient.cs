using System.Net;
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
/// Output is constrained by a real JSON schema, not just a "give me JSON" flag, so the shape
/// is enforced by the provider rather than hoped for: the operation name is an enum, so an
/// invented one cannot come back, and every field has a type. The schema is sent in each
/// provider's own dialect by <see cref="BuildSchema"/>.
///
/// But the user types the model name into a text box, and a model that predates structured
/// output rejects the schema outright, so every request has a second form with the schema
/// dropped and the request falls back to it on exactly that error (see
/// <see cref="IsSchemaRejection"/>). The fallback is the reason the tolerant parser below
/// stays: on the schema path the shape is guaranteed, on the fallback path it is not.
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
        // Split in two because Anthropic caches by prefix: the drawing is the same on every
        // question about it, the question is not. The other two providers get them joined.
        var drawing = BuildDrawingBlock(req);
        var question = BuildQuestionBlock(req);
        var user = $"{drawing}\n\n{question}";

        try
        {
            var raw = provider switch
            {
                AiProviders.OpenAi => await CallOpenAiAsync(apiKey, model, system, user, ct),
                AiProviders.Anthropic => await CallAnthropicAsync(apiKey, model, system, drawing, question, ct),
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
 - Fields that do not apply to an operation are left null, or omitted.

OPERATIONS
{{ops}}

OUTPUT
Reply with one JSON object and nothing else — no prose outside it, no markdown fence:
{"answer": "...", "edits": [{"op": "...", "sheet": "s0", ...}]}
""";
    }

    /// <summary>
    /// The stable half of the user turn. Identical for every question about the same drawing,
    /// which is what lets Anthropic serve it from cache instead of re-reading it each time.
    /// </summary>
    private static string BuildDrawingBlock(AiAskRequest req) => $"""
The user is currently looking at the sheet named "{req.ActiveSheet}". "this sheet" means
that one; a question with no sheet mentioned may still concern the whole document.

=== DRAWING ===
{req.Projection}
=== END DRAWING ===
""";

    private static string BuildQuestionBlock(AiAskRequest req) => $"QUESTION: {req.Question}";

    // ---------------------------------------------------------------- output schema

    private enum SchemaFlavour
    {
        /// <summary>OpenAI and Anthropic: unions allowed, every key required, no extra keys.</summary>
        Strict,
        /// <summary>Gemini's generateContent: plain JSON Schema, optional keys simply absent.</summary>
        Plain,
    }

    /// <summary>
    /// The response shape as JSON Schema, in one of two dialects.
    ///
    /// Strict mode (OpenAI's `strict: true`, and what Anthropic's docs show) requires every
    /// property to appear in "required" and every object to set additionalProperties:false,
    /// so an optional field is spelled as a nullable union rather than left out. Gemini's
    /// generateContent schema is a narrower OpenAPI subset, so there the universally safe
    /// subset is used instead — no unions, no additionalProperties — and optionality is
    /// expressed the plain JSON Schema way, by leaving the key out of "required".
    ///
    /// Either way "op" is an enum of the operations we can actually apply, which is a
    /// stronger guarantee than the prompt asking nicely: an invented operation can't come
    /// back at all, rather than being filtered out after the fact.
    /// </summary>
    private static Dictionary<string, object?> BuildSchema(SchemaFlavour flavour)
    {
        bool strict = flavour == SchemaFlavour.Strict;

        object Str() => strict ? new { type = new[] { "string", "null" } } : new { type = "string" };
        object Num() => strict ? new { type = new[] { "integer", "null" } } : new { type = "integer" };

        // Insertion order is the order the model sees, so the fields that matter lead.
        var editProps = new Dictionary<string, object?>
        {
            ["op"] = new { type = "string", @enum = AiEditOps.All },
            ["reason"] = new { type = "string" },
            ["sheet"] = Str(),
            ["node"] = Str(),
            ["cable"] = Str(),
            ["text"] = Str(),
            ["port"] = Num(),
            ["from"] = Str(),
            ["to"] = Str(),
            ["toNode"] = Str(),
            ["toPort"] = Num(),
            ["cableType"] = Str(),
        };

        var edit = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = editProps,
            // Strict mode has no notion of an optional key: everything is required and the
            // ones that don't apply come back null.
            ["required"] = strict ? editProps.Keys.ToArray() : new[] { "op", "reason" },
        };
        if (strict) edit["additionalProperties"] = false;

        var root = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["answer"] = new { type = "string" },
                ["edits"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["items"] = edit,
                },
            },
            ["required"] = new[] { "answer", "edits" },
        };
        if (strict) root["additionalProperties"] = false;
        return root;
    }

    // ---------------------------------------------------------------- providers

    private readonly record struct Raw(string Text, string? Error);

    private async Task<Raw> CallOpenAiAsync(string key, string model, string system, string user, CancellationToken ct)
    {
        var messages = new object[]
        {
            new { role = "system", content = system },
            new { role = "user", content = user },
        };

        Dictionary<string, object?> Body(object? format) => new()
        {
            ["model"] = model,
            ["messages"] = messages,
            ["response_format"] = format,
        };
        // No max_tokens and no temperature on purpose: newer models reject max_tokens (they
        // want max_completion_tokens) and reject any temperature but the default, and the
        // user picks the model here, so sending neither is what works across all of them.

        var withSchema = Body(new Dictionary<string, object?>
        {
            ["type"] = "json_schema",
            ["json_schema"] = new Dictionary<string, object?>
            {
                ["name"] = "loopback_answer",
                ["strict"] = true,
                ["schema"] = BuildSchema(SchemaFlavour.Strict),
            },
        });
        // json_object is the older, weaker flag: valid JSON but any shape. It is what every
        // chat model that supports structured output at all accepts, so it is the fallback.
        var plain = Body(new { type = "json_object" });

        var a = await SendAsync(
            "https://api.openai.com/v1/chat/completions",
            m => m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key),
            withSchema, plain, "OpenAI", ct);

        if (!a.Ok) return new Raw("", ProviderError("OpenAI", a.Code, a.Body));

        using var doc = JsonDocument.Parse(a.Body);
        var choice = doc.RootElement.GetProperty("choices")[0];
        if (choice.TryGetProperty("finish_reason", out var fr) && fr.GetString() == "length")
            return new Raw("", "OpenAI cut the answer short (token limit). Try a narrower question.");

        var message = choice.GetProperty("message");
        // A schema request can come back as a refusal instead of content.
        if (message.TryGetProperty("refusal", out var refusal) &&
            refusal.ValueKind == JsonValueKind.String && refusal.GetString() is { Length: > 0 } rf)
            return new Raw("", $"OpenAI declined to answer this one: {rf}");

        return new Raw(message.GetProperty("content").GetString() ?? "", null);
    }

    private async Task<Raw> CallAnthropicAsync(
        string key, string model, string system, string drawing, string question, CancellationToken ct)
    {
        // Required by this API. 8k is far more than an answer plus a page of edits, and
        // small enough that a non-streaming request stays inside the HTTP timeout.
        const int MaxTokens = 8000;

        // Thinking is deliberately not set: on current Claude models omitting it runs
        // adaptive thinking, and the models that removed budget_tokens reject the old shape.

        // Cached form. Caching is prefix-based and the render order is system then messages,
        // so a breakpoint at the end of the drawing covers the system prompt and the drawing
        // together, and the question — the only part that changes per ask — falls outside it.
        // The system prompt gets its own breakpoint as well so that it still hits when the
        // drawing changes. Both are well inside the four-breakpoint limit.
        var withSchema = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["max_tokens"] = MaxTokens,
            ["system"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "text",
                    ["text"] = system,
                    ["cache_control"] = new { type = "ephemeral" },
                },
            },
            ["messages"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["type"] = "text",
                            ["text"] = drawing,
                            ["cache_control"] = new { type = "ephemeral" },
                        },
                        new Dictionary<string, object?> { ["type"] = "text", ["text"] = question },
                    },
                },
            },
            ["output_config"] = new Dictionary<string, object?>
            {
                ["format"] = new Dictionary<string, object?>
                {
                    ["type"] = "json_schema",
                    ["schema"] = BuildSchema(SchemaFlavour.Strict),
                },
            },
        };

        // The fallback drops the schema AND the cache blocks, back to plain strings: it is
        // the request shape that was known to work before any of this was added, so a model
        // that rejects either field still answers.
        var plain = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["max_tokens"] = MaxTokens,
            ["system"] = system,
            ["messages"] = new object[] { new { role = "user", content = $"{drawing}\n\n{question}" } },
        };

        var a = await SendAsync(
            "https://api.anthropic.com/v1/messages",
            m =>
            {
                m.Headers.Add("x-api-key", key);
                m.Headers.Add("anthropic-version", "2023-06-01");
            },
            withSchema, plain, "Claude", ct);

        if (!a.Ok) return new Raw("", ProviderError("Claude", a.Code, a.Body));

        using var doc = JsonDocument.Parse(a.Body);
        var root = doc.RootElement;

        // Worth a log line: it is the only way to tell whether caching is actually paying,
        // and a silent cache miss on every call looks exactly like a working cache.
        if (root.TryGetProperty("usage", out var usage))
        {
            int read = usage.TryGetProperty("cache_read_input_tokens", out var r) ? r.GetInt32() : 0;
            int wrote = usage.TryGetProperty("cache_creation_input_tokens", out var w) ? w.GetInt32() : 0;
            if (read > 0 || wrote > 0)
                _log.LogInformation("Claude prompt cache: {Read} tokens read, {Wrote} written.", read, wrote);
        }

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
        Dictionary<string, object?> Body(object genConfig) => new()
        {
            ["systemInstruction"] = new { parts = new[] { new { text = system } } },
            ["contents"] = new object[] { new { role = "user", parts = new[] { new { text = user } } } },
            ["generationConfig"] = genConfig,
        };

        var withSchema = Body(new Dictionary<string, object?>
        {
            ["responseMimeType"] = "application/json",
            ["responseSchema"] = BuildSchema(SchemaFlavour.Plain),
        });
        var plain = Body(new { responseMimeType = "application/json" });

        // The model name goes in the path, so it is escaped — it comes from a text box.
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";

        var a = await SendAsync(
            url,
            // Header rather than ?key=, so the key never lands in a URL, a log line or a referrer.
            m => m.Headers.Add("x-goog-api-key", key),
            withSchema, plain, "Gemini", ct);

        if (!a.Ok) return new Raw("", ProviderError("Gemini", a.Code, a.Body));

        using var doc = JsonDocument.Parse(a.Body);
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

    // ---------------------------------------------------------------- sending

    private readonly record struct Attempt(bool Ok, HttpStatusCode Code, string Body, TimeSpan? RetryAfter);

    /// <summary>
    /// Posts <paramref name="body"/>, and on the two failures that are worth another go
    /// tries once more:
    ///
    ///  - the model rejected the output schema, so <paramref name="fallbackBody"/> (the same
    ///    request without it) is sent instead. The user types the model name, so this is a
    ///    normal thing to meet rather than a bug.
    ///  - a rate limit or a transient server error, which is retried after the provider's
    ///    own Retry-After.
    ///
    /// One retry each, not a loop: someone is sitting watching a spinner, and a provider that
    /// is down stays down for longer than they will wait.
    /// </summary>
    private async Task<Attempt> SendAsync(
        string url, Action<HttpRequestMessage> auth,
        object body, object fallbackBody, string provider, CancellationToken ct)
    {
        using var client = NewClient();

        var a = await PostWithRateLimitRetryAsync(client, url, auth, body, provider, ct);
        if (a.Ok || !IsSchemaRejection(a)) return a;

        _log.LogInformation(
            "{Provider} rejected the output schema ({Code}); retrying without it.", provider, (int)a.Code);
        return await PostWithRateLimitRetryAsync(client, url, auth, fallbackBody, provider, ct);
    }

    private async Task<Attempt> PostWithRateLimitRetryAsync(
        HttpClient client, string url, Action<HttpRequestMessage> auth,
        object body, string provider, CancellationToken ct)
    {
        var a = await PostOnceAsync(client, url, auth, body, ct);
        if (a.Ok || !IsTransient(a.Code)) return a;

        var wait = a.RetryAfter ?? TimeSpan.FromSeconds(2);
        // A long Retry-After is the provider saying "not for a while": waiting it out behind
        // a spinner is worse than saying so, and the message already explains a 429.
        if (wait > TimeSpan.FromSeconds(20)) return a;
        if (wait < TimeSpan.Zero) wait = TimeSpan.FromSeconds(2);

        _log.LogInformation(
            "{Provider} returned {Code}; retrying once in {Seconds:0.#}s.", provider, (int)a.Code, wait.TotalSeconds);
        await Task.Delay(wait, ct);
        return await PostOnceAsync(client, url, auth, body, ct);
    }

    private static async Task<Attempt> PostOnceAsync(
        HttpClient client, string url, Action<HttpRequestMessage> auth, object body, CancellationToken ct)
    {
        // A request message and its content are single-use, so each attempt builds its own.
        using var msg = new HttpRequestMessage(HttpMethod.Post, url);
        auth(msg);
        msg.Content = Json(body);

        using var res = await client.SendAsync(msg, ct);
        var text = await res.Content.ReadAsStringAsync(ct);

        var retry = res.Headers.RetryAfter?.Delta
                    ?? (res.Headers.RetryAfter?.Date is { } when
                        ? when - DateTimeOffset.UtcNow
                        : null);
        return new Attempt(res.IsSuccessStatusCode, res.StatusCode, text, retry);
    }

    /// <summary>Rate limits and the server-side blips, including Anthropic's 529 overloaded.</summary>
    private static bool IsTransient(HttpStatusCode code) =>
        (int)code is 429 or 500 or 502 or 503 or 504 or 529;

    /// <summary>
    /// Whether the failure looks like "I don't understand that schema" rather than something
    /// a retry can't help. Deliberately matched on the field names we added rather than on a
    /// provider's wording, which none of them promise to keep.
    /// </summary>
    private static bool IsSchemaRejection(Attempt a)
    {
        if ((int)a.Code is not (400 or 422)) return false;

        foreach (var marker in new[]
                 {
                     "response_format", "json_schema", "output_config",
                     "responseSchema", "response_schema", "cache_control", "schema",
                 })
        {
            if (a.Body.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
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
    private static string ProviderError(string name, HttpStatusCode code, string body)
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
    /// Turns the model's reply into an answer and a list of edits.
    ///
    /// On the schema path the shape is guaranteed and this is a straight read. It stays
    /// tolerant anyway — a markdown fence, prose either side of the object, a missing field —
    /// because of the fallback above: when a model rejects the schema the reply is only as
    /// well-formed as the prompt persuaded it to be. Never tolerant of a malformed edit,
    /// though, which is dropped rather than half-applied.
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
