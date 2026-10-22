using System.Net.Http;
using System.Text.Json.Nodes;

namespace YorteImpact.Services.Stitch;

/// <summary>One screen returned by Stitch.</summary>
public sealed record StitchScreen(string Id, string? Title, string? ImageUrl, string? HtmlUrl, string? ProjectId);

/// <summary>
/// High level calls against the Stitch tools: generate a screen, create
/// variants, edit a screen and upload a mockup. The tool answers are parsed
/// defensively — the payload shape is walked for screens, screenshot links and
/// HTML links instead of relying on one fixed schema.
/// </summary>
public sealed class StitchService
{
    private static readonly string[] UploadToolNames =
    {
        "upload_image",
        "upload_image_to_project",
        "upload",
    };

    private readonly StitchClient _client;
    private readonly StitchSettings _settings;

    public StitchService(StitchSettings settings)
    {
        _settings = settings;
        _settings.Normalize();
        _client = new StitchClient(_settings.ApiKey, _settings.EffectiveBaseUrl);
    }

    public async Task<IReadOnlyList<string>> ListToolsAsync(CancellationToken ct) =>
        await _client.GetToolsAsync(ct);

    /// <summary>Generate a new screen from a prompt.</summary>
    public async Task<List<StitchScreen>> GenerateAsync(string prompt, CancellationToken ct)
    {
        string projectId = await EnsureProjectAsync(ct);

        var args = new JsonObject
        {
            ["projectId"] = projectId,
            ["prompt"] = prompt,
            ["deviceType"] = _settings.DeviceType,
        };
        if (_settings.ModelId.Length > 0) args["modelId"] = _settings.ModelId;

        JsonNode? payload = await CallAsync("screen.generate", args, ct);
        List<StitchScreen> screens = await ResolveScreensAsync(payload, projectId, ct);
        Remember(screens, projectId);
        return screens;
    }

    /// <summary>Create design variants of the last generated screen.</summary>
    public async Task<List<StitchScreen>> VariantsAsync(string prompt, int count, CancellationToken ct)
    {
        if (_settings.ScreenId.Length == 0)
            throw new StitchException("Generate a screen before asking for variants.");

        string projectId = await EnsureProjectAsync(ct);

        var args = new JsonObject
        {
            ["projectId"] = projectId,
            ["selectedScreenIds"] = new JsonArray(_settings.ScreenId),
            ["prompt"] = prompt,
            ["variantOptions"] = new JsonObject
            {
                ["variantCount"] = Math.Clamp(count, 1, 5),
                ["creativeRange"] = "EXPLORE",
            },
        };

        JsonNode? payload = await CallAsync("screen.variants", args, ct);
        List<StitchScreen> screens = await ResolveScreensAsync(payload, projectId, ct);
        Remember(screens, projectId);
        return screens;
    }

    /// <summary>Edit the last screen with a prompt.</summary>
    public async Task<List<StitchScreen>> EditAsync(string prompt, CancellationToken ct)
    {
        if (_settings.ScreenId.Length == 0)
            throw new StitchException("Generate a screen before sending a fix instruction.");

        string projectId = await EnsureProjectAsync(ct);

        var args = new JsonObject
        {
            ["projectId"] = projectId,
            ["selectedScreenIds"] = new JsonArray(_settings.ScreenId),
            ["prompt"] = prompt,
        };

        JsonNode? payload = await CallAsync("screen.edit", args, ct);
        List<StitchScreen> screens = await ResolveScreensAsync(payload, projectId, ct);
        Remember(screens, projectId);
        return screens;
    }

    /// <summary>
    /// Upload a mockup (the annotated canvas) as a new screen. Returns the
    /// created screen, or null when the server exposes no upload tool.
    /// </summary>
    public async Task<List<StitchScreen>> UploadMockupAsync(byte[] png, string title, CancellationToken ct)
    {
        if (png.Length == 0) throw new StitchException("There is no image to upload.");

        string projectId = await EnsureProjectAsync(ct);
        string base64 = Convert.ToBase64String(png);

        var args = new JsonObject
        {
            ["projectId"] = projectId,
            ["title"] = title,
            ["fileName"] = "canvas.png",
            ["mimeType"] = "image/png",
            ["imageBase64"] = base64,
        };

        JsonNode? payload = await CallAsync("image.upload", args, ct);
        List<StitchScreen> screens = await ResolveScreensAsync(payload, projectId, ct);
        Remember(screens, projectId);
        return screens;
    }

    /// <summary>Download the screenshot of a screen.</summary>
    public async Task<byte[]> DownloadAsync(string url, CancellationToken ct)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        using var response = await client.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
            throw new StitchException("The Stitch screenshot could not be downloaded.");
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    // ---------------- tool resolution ----------------

    /// <summary>
    /// Calls a tool by intent. The server's own tool names are used when they
    /// exist; otherwise the closest matching name is picked, so a renamed or
    /// restructured server still works.
    /// </summary>
    private async Task<JsonNode?> CallAsync(string kind, JsonObject args, CancellationToken ct)
    {
        string tool = await ResolveToolAsync(kind, ct);
        JsonObject adapted = await AdaptArgumentsAsync(tool, args, ct);
        try
        {
            return await _client.CallToolAsync(tool, adapted, ct);
        }
        catch (StitchException ex) when (LooksLikeBadArguments(ex.Message))
        {
            // The server may expect snake_case argument names.
            return await _client.CallToolAsync(tool, ToSnakeCase(adapted), ct);
        }
    }

    /// <summary>Renames arguments to the names the tool schema declares.</summary>
    private async Task<JsonObject> AdaptArgumentsAsync(string tool, JsonObject args, CancellationToken ct)
    {
        IReadOnlyDictionary<string, IReadOnlyList<string>> schemas =
            await _client.GetToolArgumentsAsync(ct);
        if (!schemas.TryGetValue(tool, out IReadOnlyList<string>? accepted) || accepted.Count == 0)
            return args;

        var result = new JsonObject();
        foreach (KeyValuePair<string, JsonNode?> pair in args)
        {
            string key = pair.Key;
            if (!accepted.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                foreach (string candidate in accepted)
                {
                    if (string.Equals(Normalize(candidate), Normalize(key), StringComparison.Ordinal))
                    {
                        key = candidate;
                        break;
                    }
                }
            }
            result[key] = pair.Value?.DeepClone();
        }
        return result;
    }

    private async Task<string> ResolveToolAsync(string kind, CancellationToken ct)
    {
        IReadOnlyList<string> tools = await _client.GetToolsAsync(ct);

        string[] preferred = kind switch
        {
            "project.create" => new[] { "create_project" },
            "screen.generate" => new[] { "generate_screen_from_text" },
            "screen.edit" => new[] { "edit_screens" },
            "screen.variants" => new[] { "generate_variants" },
            "screen.get" => new[] { "get_screen" },
            "image.upload" => new[] { "upload_image", "upload_image_to_project", "upload" },
            _ => Array.Empty<string>(),
        };

        foreach (string name in preferred)
        {
            foreach (string tool in tools)
            {
                if (string.Equals(tool, name, StringComparison.OrdinalIgnoreCase)) return tool;
            }
        }

        string? match = kind switch
        {
            "project.create" => Match(tools, t => Has(t, "project") && (Has(t, "create") || Has(t, "new"))),
            "screen.generate" => Match(tools, t => Has(t, "screen") && Has(t, "generate")),
            "screen.edit" => Match(tools, t => Has(t, "screen") && Has(t, "edit")),
            "screen.variants" => Match(tools, t => Has(t, "variant")),
            "screen.get" => Match(tools, t => Has(t, "screen") && Has(t, "get")
                                          && !Has(t, "image") && !Has(t, "html") && !Has(t, "code")),
            "image.upload" => Match(tools, t => Has(t, "upload")
                                          || (Has(t, "image") && (Has(t, "create") || Has(t, "add")))),
            _ => null,
        };

        if (match != null) return match;

        throw new StitchException(
            $"Stitch has no tool for {kind}. Available: "
            + (tools.Count == 0 ? "none" : string.Join(", ", tools)));
    }

    /// <summary>Shortest matching tool name wins, so a specific name beats a general one.</summary>
    private static string? Match(IEnumerable<string> tools, Func<string, bool> predicate)
    {
        string? best = null;
        foreach (string tool in tools)
        {
            if (!predicate(Normalize(tool))) continue;
            if (best == null || tool.Length < best.Length) best = tool;
        }
        return best;
    }

    private static string Normalize(string name)
    {
        var chars = new List<char>(name.Length);
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c)) chars.Add(char.ToLowerInvariant(c));
        }
        return new string(chars.ToArray());
    }

    private static bool Has(string normalized, string fragment) =>
        normalized.Contains(fragment, StringComparison.Ordinal);

    private static bool LooksLikeBadArguments(string message) =>
        message.Contains("invalid", StringComparison.OrdinalIgnoreCase)
        || message.Contains("unknown argument", StringComparison.OrdinalIgnoreCase)
        || message.Contains("required", StringComparison.OrdinalIgnoreCase)
        || message.Contains("400", StringComparison.Ordinal);

    /// <summary>Rewrites argument names to snake_case (projectId → project_id).</summary>
    private static JsonObject ToSnakeCase(JsonObject args)
    {
        var result = new JsonObject();
        foreach (KeyValuePair<string, JsonNode?> pair in args)
        {
            string key = ToSnakeCase(pair.Key);
            result[key] = pair.Value?.DeepClone();
        }
        return result;
    }

    private static string ToSnakeCase(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length + 4);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && name[i - 1] != '_') sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    // ---------------- project ----------------

    private async Task<string> EnsureProjectAsync(CancellationToken ct)
    {
        if (_settings.ProjectId.Length > 0) return _settings.ProjectId;

        var args = new JsonObject
        {
            ["title"] = "YorteImpact",
        };
        JsonNode? payload = await CallAsync("project.create", args, ct);

        string? id = FindFirstString(payload, "id") ?? FindFirstString(payload, "name");
        if (string.IsNullOrEmpty(id))
        {
            // The name is often the full resource path ("projects/123").
            id = FindProjectName(payload);
        }
        if (string.IsNullOrEmpty(id))
            throw new StitchException("Stitch returned no project id.");

        _settings.ProjectId = id!;
        return id!;
    }

    // ---------------- payload parsing ----------------

    private async Task<List<StitchScreen>> ResolveScreensAsync(
        JsonNode? payload, string projectId, CancellationToken ct)
    {
        List<StitchScreen> screens = ExtractScreens(payload, projectId);

        // Some answers only carry the screen id; the screenshot then has to be
        // fetched with a second call.
        var resolved = new List<StitchScreen>();
        foreach (StitchScreen screen in screens)
        {
            if (screen.ImageUrl != null)
            {
                resolved.Add(screen);
                continue;
            }

            string? url = await TryFetchScreenImageAsync(screen, projectId, ct);
            resolved.Add(url != null ? screen with { ImageUrl = url } : screen);
        }

        return resolved;
    }

    private async Task<string?> TryFetchScreenImageAsync(StitchScreen screen, string projectId, CancellationToken ct)
    {
        try
        {
            var args = new JsonObject
            {
                ["projectId"] = projectId,
                ["screenId"] = screen.Id,
            };
            JsonNode? payload = await CallAsync("screen.get", args, ct);
            return FindImageUrl(payload) ?? FindImageUrlInScreens(ExtractScreens(payload, projectId));
        }
        catch (StitchException)
        {
            return null;
        }
    }

    /// <summary>Walk the answer and collect every screen-like object.</summary>
    internal static List<StitchScreen> ExtractScreens(JsonNode? node, string? projectId)
    {
        var results = new List<StitchScreen>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Walk(node, projectId, results, seen);
        return results;
    }

    private static void Walk(
        JsonNode? node, string? projectId, List<StitchScreen> results, HashSet<string> seen)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                string? id = Text(obj, "id") ?? Text(obj, "name");
                string? image = FindImageUrl(obj);
                string? html = FindHtmlUrl(obj);

                if (id != null && (image != null || html != null) && seen.Add(id))
                {
                    results.Add(new StitchScreen(
                        id,
                        Text(obj, "title"),
                        image,
                        html,
                        projectId ?? ProjectOf(id)));
                }

                foreach (KeyValuePair<string, JsonNode?> child in obj)
                    Walk(child.Value, projectId, results, seen);
                break;
            }

            case JsonArray array:
                foreach (JsonNode? item in array)
                    Walk(item, projectId, results, seen);
                break;
        }
    }

    /// <summary>The most screenshot-like link inside the answer.</summary>
    internal static string? FindImageUrl(JsonNode? node)
    {
        string? best = null;
        int bestScore = 0;

        void Visit(JsonNode? current, string? key)
        {
            switch (current)
            {
                case JsonObject obj:
                    foreach (KeyValuePair<string, JsonNode?> child in obj)
                        Visit(child.Value, child.Key);
                    break;

                case JsonArray array:
                    foreach (JsonNode? item in array)
                        Visit(item, key);
                    break;

                case JsonValue value when value.TryGetValue<string>(out string? text):
                    if (!text.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;

                    int score = 0;
                    if (key != null
                        && (key.Contains("image", StringComparison.OrdinalIgnoreCase)
                            || key.Contains("screenshot", StringComparison.OrdinalIgnoreCase)))
                    {
                        score = 3;
                    }
                    else if (key != null
                             && (key.Contains("thumb", StringComparison.OrdinalIgnoreCase)
                                 || key.Contains("preview", StringComparison.OrdinalIgnoreCase)))
                    {
                        score = 1;
                    }
                    else if (text.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                             || text.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                             || text.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                             || text.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                    {
                        score = 2;
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = text;
                    }
                    break;
            }
        }

        Visit(node, null);
        return best;
    }

    private static string? FindImageUrlInScreens(IEnumerable<StitchScreen> screens)
    {
        foreach (StitchScreen screen in screens)
        {
            if (screen.ImageUrl != null) return screen.ImageUrl;
        }
        return null;
    }

    private static string? FindHtmlUrl(JsonNode? node)
    {
        string? found = null;

        void Visit(JsonNode? current, string? key)
        {
            switch (current)
            {
                case JsonObject obj:
                    if (obj["htmlCode"] is JsonObject htmlCode
                        && Text(htmlCode, "downloadUrl") is { } download)
                    {
                        found = download;
                        return;
                    }
                    foreach (KeyValuePair<string, JsonNode?> child in obj)
                    {
                        Visit(child.Value, child.Key);
                        if (found != null) return;
                    }
                    break;

                case JsonArray array:
                    foreach (JsonNode? item in array)
                    {
                        Visit(item, key);
                        if (found != null) return;
                    }
                    break;

                case JsonValue value when value.TryGetValue<string>(out string? text):
                    if (key != null && key.Contains("html", StringComparison.OrdinalIgnoreCase)
                        && text.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        found = text;
                    }
                    break;
            }
        }

        Visit(node, null);
        return found;
    }

    private static string? FindFirstString(JsonNode? node, string key)
    {
        switch (node)
        {
            case JsonObject obj:
                if (Text(obj, key) is { } direct) return direct;
                foreach (KeyValuePair<string, JsonNode?> child in obj)
                {
                    if (FindFirstString(child.Value, key) is { } nested) return nested;
                }
                break;

            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    if (FindFirstString(item, key) is { } nested) return nested;
                }
                break;
        }
        return null;
    }

    private static string? FindProjectName(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (Text(obj, "name") is { } name && name.StartsWith("projects/", StringComparison.Ordinal))
                    return name;
                foreach (KeyValuePair<string, JsonNode?> child in obj)
                {
                    if (FindProjectName(child.Value) is { } nested) return nested;
                }
                break;

            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    if (FindProjectName(item) is { } nested) return nested;
                }
                break;
        }
        return null;
    }

    private static string? Text(JsonObject node, string name) =>
        node.TryGetPropertyValue(name, out JsonNode? value) && value is JsonValue jsonValue
            && jsonValue.TryGetValue<string>(out string? text) ? text : null;

    private static string? ProjectOf(string screenId)
    {
        int slash = screenId.IndexOf('/');
        if (slash <= 0) return null;

        int second = screenId.IndexOf('/', slash + 1);
        if (second < 0) return screenId[..slash];
        return screenId[..second];
    }

    private static bool LooksLikeUnknownTool(string message) =>
        message.Contains("unknown tool", StringComparison.OrdinalIgnoreCase)
        || message.Contains("not found", StringComparison.OrdinalIgnoreCase)
        || message.Contains("404", StringComparison.OrdinalIgnoreCase);

    private void Remember(List<StitchScreen> screens, string projectId)
    {
        _settings.ProjectId = projectId;
        StitchScreen? first = screens.FirstOrDefault(s => s.ImageUrl != null) ?? screens.FirstOrDefault();
        if (first != null) _settings.ScreenId = first.Id;
    }
}
