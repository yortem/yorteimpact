using System.Net.Http;
using System.Text.Json.Nodes;

namespace YorteImpact.Services.Stitch;

/// <summary>What a screen should become when the canvas is sent to Stitch.</summary>
public enum StitchUploadMode
{
    /// <summary>The canvas is a picture — the edit restyles the picture itself.</summary>
    Image,

    /// <summary>The canvas becomes a design — the edit rebuilds it as a real screen.</summary>
    Design,
}

/// <summary>
/// One screen returned by Stitch. <see cref="Id"/> is the bare screen id (the
/// last segment of the resource name), <see cref="ResourceName"/> is the full
/// "projects/{project}/screens/{screen}" path the API expects.
/// </summary>
public sealed record StitchScreen(
    string Id,
    string ResourceName,
    string? Title,
    string? ImageUrl,
    string? HtmlUrl,
    string? ProjectId);

/// <summary>
/// High level calls against the Stitch tools: generate a screen, create
/// variants, edit a screen and upload a mockup.
///
/// The API contract:
/// - project id: bare id, without the "projects/" prefix.
/// - screen id: bare id, without the "screens/" prefix.
/// - get_screen takes the full resource name as "name".
/// - a screen carries "htmlCode.downloadUrl" and "screenshot.downloadUrl".
/// - generating returns many screens in one answer, inside outputComponents.
/// - uploading a mockup is a REST call, not a tool: screens:batchCreate.
/// </summary>
public sealed class StitchService
{
    private readonly StitchClient _client;
    private readonly StitchSettings _settings;
    private readonly string? _projectTitle;

    /// <summary>The Stitch project this service works in; created on first use.</summary>
    public string ProjectId { get; private set; } = "";

    /// <summary>The last screen of the project, used by edits and variants.</summary>
    public string ScreenId { get; private set; } = "";

    public StitchService(
        StitchSettings settings,
        string? projectId = null,
        string? projectTitle = null,
        string? screenId = null)
    {
        _settings = settings;
        _settings.Normalize();
        _client = new StitchClient(_settings.ApiKey, _settings.EffectiveBaseUrl);
        ProjectId = (projectId ?? "").Trim();
        ScreenId = (screenId ?? "").Trim();
        _projectTitle = string.IsNullOrWhiteSpace(projectTitle) ? "YorteImpact" : projectTitle.Trim();
    }

    public async Task<IReadOnlyList<string>> ListToolsAsync(CancellationToken ct) =>
        await _client.GetToolsAsync(ct);

    /// <summary>Generate a new screen from a prompt.</summary>
    public async Task<List<StitchScreen>> GenerateAsync(string prompt, CancellationToken ct)
    {
        string projectId = await EnsureProjectAsync(ct);
        var before = await SafeListScreenIdsAsync(projectId, ct);

        var args = new JsonObject
        {
            ["projectId"] = projectId,
            ["prompt"] = prompt,
            ["deviceType"] = _settings.DeviceType,
        };
        if (_settings.ModelId.Length > 0) args["modelId"] = _settings.ModelId;
        if (_settings.DesignSystemId.Length > 0) args["designSystem"] = _settings.DesignSystemId;

        JsonNode? payload;
        try
        {
            payload = await CallAsync("screen.generate", args, ct);
        }
        catch (StitchException ex) when (ex.IsTimeout || ex.IsServiceUnavailable)
        {
            // The server keeps working after a timeout or a busy answer — poll
            // for the new screen instead of failing.
            List<StitchScreen> fresh = await PollForNewScreensAsync(projectId, before, ct);
            if (fresh.Count > 0)
            {
                Remember(fresh, projectId);
                return fresh;
            }
            throw new StitchException(
                "Stitch did not answer in time. The screen may still appear in your Stitch project.",
                ex) { IsTimeout = ex.IsTimeout, IsServiceUnavailable = ex.IsServiceUnavailable };
        }

        List<StitchScreen> screens = ExtractScreens(payload, projectId);
        await FillMissingImagesAsync(screens, projectId, ct);
        Remember(screens, projectId);
        return screens;
    }

    /// <summary>Create design variants of the last generated screen.</summary>
    public async Task<List<StitchScreen>> VariantsAsync(string prompt, int count, CancellationToken ct)
    {
        if (ScreenId.Length == 0)
            throw new StitchException("Generate a screen before asking for variants.");

        string projectId = await EnsureProjectAsync(ct);

        var args = new JsonObject
        {
            ["projectId"] = projectId,
            ["selectedScreenIds"] = new JsonArray(ScreenId),
            ["prompt"] = prompt,
            ["variantOptions"] = new JsonObject
            {
                ["variantCount"] = Math.Clamp(count, 1, 5),
                ["creativeRange"] = "EXPLORE",
            },
        };

        JsonNode? payload = await CallAsync("screen.variants", args, ct);
        List<StitchScreen> screens = ExtractScreens(payload, projectId);
        await FillMissingImagesAsync(screens, projectId, ct);
        Remember(screens, projectId);
        return screens;
    }

    /// <summary>Edit the last screen with a prompt.</summary>
    public async Task<List<StitchScreen>> EditAsync(string prompt, CancellationToken ct)
    {
        if (ScreenId.Length == 0)
            throw new StitchException("Generate a screen before sending a fix instruction.");

        string projectId = await EnsureProjectAsync(ct);
        var before = await SafeListScreenIdsAsync(projectId, ct);

        var args = new JsonObject
        {
            ["projectId"] = projectId,
            ["selectedScreenIds"] = new JsonArray(ScreenId),
            ["prompt"] = prompt,
        };

        JsonNode? payload;
        try
        {
            payload = await CallAsync("screen.edit", args, ct);
        }
        catch (StitchException ex) when (ex.IsTimeout || ex.IsServiceUnavailable)
        {
            List<StitchScreen> fresh = await PollForNewScreensAsync(projectId, before, ct);
            if (fresh.Count > 0)
            {
                Remember(fresh, projectId);
                return fresh;
            }
            throw new StitchException(
                "Stitch did not answer in time. The screen may still appear in your Stitch project.",
                ex) { IsTimeout = ex.IsTimeout, IsServiceUnavailable = ex.IsServiceUnavailable };
        }

        List<StitchScreen> screens = ExtractScreens(payload, projectId);
        await FillMissingImagesAsync(screens, projectId, ct);
        Remember(screens, projectId);
        return screens;
    }

    /// <summary>
    /// Upload the annotated canvas as a new screen. This is a REST call
    /// (screens:batchCreate) — the MCP server has no upload tool.
    ///
    /// The screen type decides what Stitch does with it:
    /// - <see cref="StitchUploadMode.Image"/> — the canvas becomes a picture
    ///   and the edit restyles the picture itself.
    /// - <see cref="StitchUploadMode.Design"/> — the canvas is wrapped in a
    ///   minimal HTML document, so the edit rebuilds it as a real design.
    /// </summary>
    public async Task<List<StitchScreen>> UploadMockupAsync(
        byte[] png, string title, StitchUploadMode mode, CancellationToken ct)
    {
        if (png.Length == 0) throw new StitchException("There is no image to upload.");

        string projectId = await EnsureProjectAsync(ct);

        JsonObject screen = mode == StitchUploadMode.Design
            ? new JsonObject
            {
                ["screenType"] = "DOCUMENT",
                ["isCreatedByClient"] = true,
                ["title"] = title,
                ["htmlCode"] = new JsonObject
                {
                    ["fileContentBase64"] = Convert.ToBase64String(BuildHtmlShell(png)),
                    ["mimeType"] = "text/html",
                },
            }
            : new JsonObject
            {
                ["screenType"] = "IMAGE",
                ["isCreatedByClient"] = true,
                ["title"] = title,
                ["screenshot"] = new JsonObject
                {
                    ["fileContentBase64"] = Convert.ToBase64String(png),
                    ["mimeType"] = "image/png",
                },
            };

        var body = new JsonObject
        {
            ["parent"] = "projects/" + projectId,
            ["requests"] = new JsonArray(new JsonObject { ["screen"] = screen }),
            ["createScreenInstances"] = true,
        };

        JsonNode? payload;
        try
        {
            payload = await _client.PostRestAsync(
                $"projects/{projectId}/screens:batchCreate", body, ct);
        }
        catch (StitchException ex) when (ex.IsServiceUnavailable)
        {
            // A busy service usually clears in seconds — one more try.
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
            payload = await _client.PostRestAsync(
                $"projects/{projectId}/screens:batchCreate", body, ct);
        }

        List<StitchScreen> screens = ExtractScreens(payload, projectId);
        if (screens.Count == 0)
        {
            // The response may carry the screen under results[].screen.
            screens = ExtractScreens(payload?["results"], projectId);
        }
        Remember(screens, projectId);
        return screens;
    }

    /// <summary>Wraps the canvas picture in a tiny HTML page, so the screen is a design.</summary>
    private static byte[] BuildHtmlShell(byte[] png)
    {
        string html = "<!DOCTYPE html>\n<html>\n<head>\n<meta charset=\"utf-8\">\n"
            + "<style>html,body{margin:0;padding:0;background:#fff}"
            + "img{display:block;width:100%;height:auto}</style>\n</head>\n<body>\n"
            + "<img src=\"data:image/png;base64," + Convert.ToBase64String(png) + "\" alt=\"\">\n"
            + "</body>\n</html>\n";
        return System.Text.Encoding.UTF8.GetBytes(html);
    }

    /// <summary>All screens of a project.</summary>
    public async Task<List<StitchScreen>> ListScreensAsync(string projectId, CancellationToken ct)
    {
        var args = new JsonObject { ["projectId"] = projectId };
        JsonNode? payload = await CallAsync("screen.list", args, ct);
        return ExtractScreens(payload, projectId);
    }

    /// <summary>
    /// Some answers carry the screen without its screenshot. The screen is then
    /// fetched on its own to get the download link.
    /// </summary>
    private async Task FillMissingImagesAsync(
        List<StitchScreen> screens, string projectId, CancellationToken ct)
    {
        foreach (StitchScreen screen in screens)
        {
            if (screen.ImageUrl != null) continue;

            try
            {
                var args = new JsonObject
                {
                    ["projectId"] = projectId,
                    ["screenId"] = screen.Id,
                    ["name"] = screen.ResourceName,
                };
                JsonNode? payload = await CallAsync("screen.get", args, ct);
                List<StitchScreen> fetched = ExtractScreens(payload, projectId);
                string? url = fetched.FirstOrDefault(s => s.ImageUrl != null)?.ImageUrl;
                if (url != null)
                {
                    int index = screens.IndexOf(screen);
                    screens[index] = screen with { ImageUrl = url };
                }
            }
            catch (StitchException)
            {
                // Keep the screen without a picture; the caller skips it.
            }
        }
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
        if (ProjectId.Length > 0) return ProjectId;

        var args = new JsonObject { ["title"] = _projectTitle };
        JsonNode? payload = await CallAsync("project.create", args, ct);

        // The answer is { "name": "projects/123", "title": ... }.
        string? name = FindFirstString(payload, "name") ?? FindFirstString(payload, "projectId");
        string id = StripProjectPrefix(name ?? "");
        if (id.Length == 0)
            throw new StitchException("Stitch returned no project id.");

        ProjectId = id;
        return id;
    }

    private async Task<HashSet<string>> SafeListScreenIdsAsync(string projectId, CancellationToken ct)
    {
        try
        {
            List<StitchScreen> screens = await ListScreensAsync(projectId, ct);
            return new HashSet<string>(screens.Select(s => s.Id), StringComparer.Ordinal);
        }
        catch (StitchException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    /// <summary>After a timeout the server may still be working — poll for new screens.</summary>
    private async Task<List<StitchScreen>> PollForNewScreensAsync(
        string projectId, HashSet<string> before, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            List<StitchScreen> screens = await ListScreensAsync(projectId, ct);
            List<StitchScreen> fresh = screens.Where(s => !before.Contains(s.Id)).ToList();
            if (fresh.Count > 0) return fresh;
        }
        return new List<StitchScreen>();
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
            "screen.list" => new[] { "list_screens" },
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
            "screen.list" => Match(tools, t => Has(t, "screen") && Has(t, "list")),
            _ => null,
        };

        if (match != null) return match;

        throw new StitchException(
            $"Stitch has no tool for {kind}. Available: "
            + (tools.Count == 0 ? "none" : string.Join(", ", tools)));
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
            result[ToSnakeCase(pair.Key)] = pair.Value?.DeepClone();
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

    // ---------------- payload parsing ----------------

    /// <summary>
    /// Collect every screen in the answer. A screen is an object with a
    /// resource name plus a screenshot or an HTML download link.
    /// </summary>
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
                string? resource = Text(obj, "name") ?? Text(obj, "resourceName");
                string? image = ScreenshotUrl(obj);
                string? html = HtmlUrl(obj);

                if (resource != null && (image != null || html != null) && seen.Add(resource))
                {
                    results.Add(new StitchScreen(
                        ScreenIdOf(resource),
                        resource,
                        Text(obj, "title"),
                        image,
                        html,
                        projectId ?? ProjectOf(resource)));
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

    /// <summary>The screenshot link of a screen ("screenshot.downloadUrl").</summary>
    private static string? ScreenshotUrl(JsonObject screen)
    {
        if (screen["screenshot"] is JsonObject shot
            && Text(shot, "downloadUrl") is { } direct)
            return direct;

        foreach (KeyValuePair<string, JsonNode?> child in screen)
        {
            if (!child.Key.Contains("screenshot", StringComparison.OrdinalIgnoreCase)
                && !child.Key.Contains("image", StringComparison.OrdinalIgnoreCase))
                continue;
            if (child.Value is JsonObject inner
                && Text(inner, "downloadUrl") is { } url)
                return url;
            if (child.Value is JsonValue value && value.TryGetValue<string>(out string? link)
                && link.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                return link;
        }
        return null;
    }

    /// <summary>The HTML link of a screen ("htmlCode.downloadUrl").</summary>
    private static string? HtmlUrl(JsonObject screen)
    {
        if (screen["htmlCode"] is JsonObject code
            && Text(code, "downloadUrl") is { } direct)
            return direct;

        foreach (KeyValuePair<string, JsonNode?> child in screen)
        {
            if (!child.Key.Contains("html", StringComparison.OrdinalIgnoreCase)) continue;
            if (child.Value is JsonObject inner
                && Text(inner, "downloadUrl") is { } url)
                return url;
        }
        return null;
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

    private static string? Text(JsonObject node, string name) =>
        node.TryGetPropertyValue(name, out JsonNode? value) && value is JsonValue jsonValue
            && jsonValue.TryGetValue<string>(out string? text) ? text : null;

    /// <summary>The bare project id out of "projects/{id}".</summary>
    private static string StripProjectPrefix(string name) =>
        name.StartsWith("projects/", StringComparison.Ordinal) ? name["projects/".Length..] : name;

    /// <summary>The bare screen id out of "projects/{p}/screens/{s}".</summary>
    private static string ScreenIdOf(string resourceName)
    {
        int slash = resourceName.LastIndexOf('/');
        return slash >= 0 && slash < resourceName.Length - 1 ? resourceName[(slash + 1)..] : resourceName;
    }

    private static string? ProjectOf(string resourceName)
    {
        const string marker = "/screens/";
        int index = resourceName.IndexOf(marker, StringComparison.Ordinal);
        if (index <= 0) return null;
        return StripProjectPrefix(resourceName[..index]);
    }

    private void Remember(List<StitchScreen> screens, string projectId)
    {
        ProjectId = projectId;
        StitchScreen? first = screens.FirstOrDefault(s => s.ImageUrl != null) ?? screens.FirstOrDefault();
        if (first != null) ScreenId = first.Id;
    }
}
