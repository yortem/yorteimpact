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
        DeviceType = device is "MOBILE" or "TABLET" or "DESKTOP" ? device : "DESKTOP";
        ModelId = (ModelId ?? "").Trim();
        ProjectId = (ProjectId ?? "").Trim();
        ScreenId = (ScreenId ?? "").Trim();
    }

    public StitchSettings Clone() => new()
    {
        ApiKey = ApiKey,
        BaseUrl = BaseUrl,
        DeviceType = DeviceType,
        ModelId = ModelId,
        ProjectId = ProjectId,
        ScreenId = ScreenId,
    };
}
