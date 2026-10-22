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
        await _client.ListToolsAsync(ct);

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

        JsonNode? payload = await _client.CallToolAsync("generate_screen_from_text", args, ct);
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

        JsonNode? payload = await _client.CallToolAsync("generate_variants", args, ct);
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

        JsonNode? payload = await _client.CallToolAsync("edit_screens", args, ct);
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

        StitchException? lastError = null;
        foreach (string tool in UploadToolNames)
        {
            var args = new JsonObject
            {
                ["projectId"] = projectId,
                ["title"] = title,
                ["fileName"] = "canvas.png",
                ["mimeType"] = "image/png",
                ["imageBase64"] = base64,
            };

            JsonNode? payload;
            try
            {
                payload = await _client.CallToolAsync(tool, args, ct);
            }
            catch (StitchException ex)
            {
                lastError = ex;
                if (!LooksLikeUnknownTool(ex.Message)) throw;
                continue;
            }

            List<StitchScreen> screens = await ResolveScreensAsync(payload, projectId, ct);
            Remember(screens, projectId);
            return screens;
        }

        throw lastError ?? new StitchException("Stitch exposes no tool for uploading an image.");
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

    // ---------------- project ----------------

    private async Task<string> EnsureProjectAsync(CancellationToken ct)
    {
        if (_settings.ProjectId.Length > 0) return _settings.ProjectId;

        var args = new JsonObject
        {
            ["title"] = "YorteImpact",
        };
        JsonNode? payload = await _client.CallToolAsync("create_project", args, ct);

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
            JsonNode? payload = await _client.CallToolAsync("get_screen", args, ct);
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
