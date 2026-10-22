namespace YorteImpact.Services.Stitch;

/// <summary>
/// Connection settings for the Stitch design generator. Persisted in
/// <c>settings.json</c>; the API key is encrypted on save (see
/// <see cref="YorteImpact.Services.Ai.AiKeyProtector"/>).
/// </summary>
public sealed class StitchSettings
{
    public const string DefaultBaseUrl = "https://stitch.googleapis.com";

    public string ApiKey { get; set; } = "";
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>DESKTOP, MOBILE or TABLET.</summary>
    public string DeviceType { get; set; } = "DESKTOP";

    /// <summary>Optional model id; empty lets the server pick.</summary>
    public string ModelId { get; set; } = "";

    /// <summary>Optional design system asset id ("assets/123").</summary>
    public string DesignSystemId { get; set; } = "";

    /// <summary>Project the generated screens belong to; created on first use.</summary>
    public string ProjectId { get; set; } = "";

    /// <summary>Last screen id, so a follow-up edit or variant targets it.</summary>
    public string ScreenId { get; set; } = "";

    public string EffectiveBaseUrl
    {
        get
        {
            string root = (BaseUrl ?? "").Trim().TrimEnd('/');
            return root.Length == 0 ? DefaultBaseUrl : root;
        }
    }

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl)) BaseUrl = DefaultBaseUrl;
        string device = (DeviceType ?? "").Trim().ToUpperInvariant();
        DeviceType = device is "MOBILE" or "TABLET" or "DESKTOP" or "AGNOSTIC" ? device : "DESKTOP";
        ModelId = (ModelId ?? "").Trim().ToUpperInvariant();
        DesignSystemId = (DesignSystemId ?? "").Trim();
        ProjectId = StripProjectPrefix((ProjectId ?? "").Trim());
        ScreenId = StripScreenPrefix((ScreenId ?? "").Trim());
    }

    private static string StripProjectPrefix(string value) =>
        value.StartsWith("projects/", StringComparison.Ordinal) ? value["projects/".Length..] : value;

    private static string StripScreenPrefix(string value)
    {
        const string marker = "/screens/";
        int index = value.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0) return value;
        return value[(index + marker.Length)..];
    }

    public StitchSettings Clone() => new()
    {
        ApiKey = ApiKey,
        BaseUrl = BaseUrl,
        DeviceType = DeviceType,
        ModelId = ModelId,
        DesignSystemId = DesignSystemId,
        ProjectId = ProjectId,
        ScreenId = ScreenId,
    };
}
