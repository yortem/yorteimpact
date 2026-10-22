using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace YorteImpact.Services.Stitch;

/// <summary>Error raised by the Stitch service.</summary>
public sealed class StitchException : Exception
{
    public StitchException(string message) : base(message) { }
    public StitchException(string message, Exception inner) : base(message, inner) { }

    /// <summary>True when the request ran out of time — the server may still be working.</summary>
    public bool IsTimeout { get; init; }

    /// <summary>True when Stitch answered "the service is currently unavailable".</summary>
    public bool IsServiceUnavailable { get; init; }
}

/// <summary>
/// Minimal MCP (Model Context Protocol) client over streamable HTTP, used to
/// call the Stitch tools server. Only the parts YorteImpact needs are here:
/// the initialize handshake, tool calls and the JSON/SSE response envelope.
/// </summary>
public sealed class StitchClient
{
    private const string ProtocolVersion = "2025-06-18";

    // Stitch can take minutes per screen; the official client waits five
    // minutes, and a redesign with an edit needs more.
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(600) };

    private readonly string _apiKey;
    private readonly string _endpoint;
    private bool _initialized;
    private string _protocolVersion = ProtocolVersion;
    private string? _sessionId;
    private IReadOnlyDictionary<string, IReadOnlyList<string>>? _toolArguments;
    private int _nextId = 1;

    public StitchClient(string apiKey, string baseUrl)
    {
        _apiKey = apiKey ?? "";
        string root = (baseUrl ?? "").Trim().TrimEnd('/');
        if (root.Length == 0) root = "https://stitch.googleapis.com";
        _endpoint = root.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase) ? root : root + "/mcp";
    }

    /// <summary>Call one MCP tool and return its payload (structured JSON when available).</summary>
    public async Task<JsonNode?> CallToolAsync(string tool, JsonObject arguments, CancellationToken ct)
    {
        await EnsureInitializedAsync(ct);

        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = _nextId++,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = tool,
                ["arguments"] = arguments,
            },
        };

        JsonNode? response = await SendAsync(message, ct);
        if (response == null) throw new StitchException("Stitch returned no answer.");

        if (response["error"] is JsonObject error)
        {
            string message2 = Text(error, "message") ?? "The Stitch call failed.";
            if (message2.Contains("not found in the list of tools", StringComparison.OrdinalIgnoreCase))
            {
                IReadOnlyList<string> names = await SafeListToolsAsync(ct);
                message2 = $"Stitch has no '{tool}' tool. Available: "
                    + (names.Count == 0 ? "none" : string.Join(", ", names));
            }
            throw new StitchException(message2);
        }

        JsonNode? result = response["result"];
        if (result is not JsonObject resultObject)
            throw new StitchException("Unrecognized Stitch answer.");

        if (resultObject["isError"]?.GetValue<bool>() == true)
            throw new StitchException(TextContent(resultObject) ?? "Stitch returned an error.");

        return Payload(resultObject);
    }

    /// <summary>The tool names, fetched once and then reused.</summary>
    public async Task<IReadOnlyList<string>> GetToolsAsync(CancellationToken ct) =>
        (await GetToolArgumentsAsync(ct)).Keys.ToList();

    /// <summary>
    /// The argument names every tool accepts, taken from the tool schemas.
    /// Used to send arguments under the names the server actually expects.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetToolArgumentsAsync(CancellationToken ct)
    {
        if (_toolArguments != null) return _toolArguments;

        await EnsureInitializedAsync(ct);

        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = _nextId++,
            ["method"] = "tools/list",
            ["params"] = new JsonObject(),
        };

        JsonNode? response = await SendAsync(message, ct);
        JsonNode? tools = response?["result"]?["tools"];

        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (tools is JsonArray array)
        {
            foreach (JsonNode? item in array)
            {
                if (item is not JsonObject tool) continue;
                string? name = Text(tool, "name");
                if (name == null) continue;

                var arguments = new List<string>();
                if (tool["inputSchema"] is JsonObject schema
                    && schema["properties"] is JsonObject properties)
                {
                    foreach (KeyValuePair<string, JsonNode?> property in properties)
                        arguments.Add(property.Key);
                }
                map[name] = arguments;
            }
        }

        _toolArguments = map;
        return map;
    }

    private async Task<IReadOnlyList<string>> SafeListToolsAsync(CancellationToken ct)
    {
        try
        {
            return await GetToolsAsync(ct);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// POST to the REST API (same host, /v1 prefix). Used for endpoints that
    /// have no MCP tool, such as uploading a mockup as a new screen.
    /// </summary>
    public async Task<JsonNode?> PostRestAsync(string path, JsonObject body, CancellationToken ct)
    {
        string root = _endpoint.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase)
            ? _endpoint[..^4]
            : _endpoint;
        string url = root.TrimEnd('/') + "/v1/" + path.TrimStart('/');

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("x-goog-api-key", _apiKey);

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StitchException("The Stitch request timed out.") { IsTimeout = true };
        }
        catch (HttpRequestException ex)
        {
            throw new StitchException("Could not reach Stitch. Check your internet connection.", ex);
        }

        using (response)
        {
            string text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                string detail = ExtractErrorDetail(text);
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    throw new StitchException(
                        "Stitch is busy right now (503)."
                        + (detail.Length > 0 ? " " + detail : ""))
                    {
                        IsServiceUnavailable = true,
                    };
                }
                if (response.StatusCode == HttpStatusCode.Unauthorized
                    && detail.Contains("API keys are not supported", StringComparison.OrdinalIgnoreCase))
                {
                    throw new StitchException(
                        "Stitch refused the upload because this endpoint needs an OAuth token, "
                        + "not an API key. Generate a screen from a prompt instead.");
                }
                throw new StitchException(
                    $"Stitch returned HTTP {(int)response.StatusCode}."
                    + (detail.Length > 0 ? " " + detail : ""));
            }

            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new StitchException("Malformed answer from Stitch.", ex);
            }
        }
    }

    // ---------------- protocol ----------------

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized) return;

        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = _nextId++,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "YorteImpact",
                    ["version"] = "0.1.0",
                },
            },
        };

        JsonNode? response = await SendAsync(message, ct);
        if (response?["error"] is JsonObject error)
            throw new StitchException(Text(error, "message") ?? "Stitch did not accept the connection.");

        // The server may negotiate a different protocol version.
        if (response?["result"]?["protocolVersion"] is JsonValue version
            && version.TryGetValue<string>(out string? negotiated)
            && negotiated.Length > 0)
        {
            _protocolVersion = negotiated;
        }

        _initialized = true;
        await NotifyAsync("notifications/initialized", ct);
    }

    private async Task NotifyAsync(string method, CancellationToken ct)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        await SendAsync(message, ct);
    }

    private async Task<JsonNode?> SendAsync(JsonObject message, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("x-goog-api-key", _apiKey);
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocolVersion);
        if (!string.IsNullOrEmpty(_sessionId))
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StitchException("The Stitch request timed out.") { IsTimeout = true };
        }
        catch (HttpRequestException ex)
        {
            throw new StitchException("Could not reach Stitch. Check your internet connection.", ex);
        }

        using (response)
        {
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
                _sessionId = sessionValues.FirstOrDefault();

            if (!response.IsSuccessStatusCode)
            {
                string body = await SafeReadAsync(response, ct);
                throw CreateHttpError(response.StatusCode, body);
            }

            string contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
                return await ReadEventStreamAsync(response, ct);

            string text = await response.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new StitchException("Malformed answer from Stitch.", ex);
            }
        }
    }

    /// <summary>Reads an SSE stream and returns the first complete JSON message.</summary>
    private static async Task<JsonNode?> ReadEventStreamAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!reader.EndOfStream)
        {
            string line = await reader.ReadLineAsync(ct) ?? "";
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            string payload = line[5..].Trim();
            if (payload.Length == 0) continue;

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(payload);
            }
            catch (JsonException)
            {
                continue;
            }

            if (node is JsonObject obj && (obj.ContainsKey("result") || obj.ContainsKey("error")))
                return node;
        }
        return null;
    }

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct);
        }
        catch
        {
            return "";
        }
    }

    // ---------------- payload helpers ----------------

    /// <summary>The tool payload: structured content when the server sends it, else the text block.</summary>
    private static JsonNode? Payload(JsonObject result)
    {
        if (result["structuredContent"] is JsonObject structured) return structured;

        string? text = TextContent(result);
        if (string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }

    private static string? TextContent(JsonObject result)
    {
        if (result["content"] is not JsonArray content) return null;

        var parts = new List<string>();
        foreach (JsonNode? item in content)
        {
            if (item is JsonObject block && Text(block, "text") is { } text)
                parts.Add(text);
        }
        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    private static string? Text(JsonObject node, string name) =>
        node.TryGetPropertyValue(name, out JsonNode? value) && value is JsonValue jsonValue
            && jsonValue.TryGetValue<string>(out string? text) ? text : null;

    private static StitchException CreateHttpError(HttpStatusCode status, string body)
    {
        string detail = ExtractErrorDetail(body);
        string message = status switch
        {
            HttpStatusCode.Unauthorized =>
                "The Stitch API key is wrong or missing access (401). Check the key in Settings.",
            HttpStatusCode.Forbidden =>
                "Stitch blocked the request (403). The key needs access to Stitch.",
            HttpStatusCode.NotFound =>
                "Stitch did not find the tool or the endpoint (404). Check the Base URL.",
            HttpStatusCode.TooManyRequests =>
                "Stitch rate limit reached (429). Try again in a moment.",
            HttpStatusCode.BadRequest =>
                "Stitch rejected the request (400). Check the prompt and the parameters.",
            HttpStatusCode.ServiceUnavailable =>
                "Stitch is busy right now (503). The work may still be running — give it a moment.",
            _ => (int)status >= 500
                ? "Temporary Stitch error (" + (int)status + "). Try again later."
                : "Stitch returned an error (" + (int)status + ").",
        };

        if (detail.Length > 0) message += " " + detail;
        return new StitchException(message)
        {
            IsServiceUnavailable = status == HttpStatusCode.ServiceUnavailable
                                   || detail.Contains("CURRENTLY UNAVAILABLE", StringComparison.OrdinalIgnoreCase),
        };
    }

    private static string ExtractErrorDetail(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("error", out JsonElement error)) return "";

            string detail;
            if (error.ValueKind == JsonValueKind.String)
            {
                detail = error.GetString() ?? "";
            }
            else if (error.ValueKind == JsonValueKind.Object
                     && error.TryGetProperty("message", out JsonElement message)
                     && message.ValueKind == JsonValueKind.String)
            {
                detail = message.GetString() ?? "";
            }
            else
            {
                detail = "";
            }

            detail = detail.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return detail.Length <= 240 ? detail : detail[..240] + "…";
        }
        catch
        {
            return "";
        }
    }
}
