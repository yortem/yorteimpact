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

    /// <summary>Language of the text in the design: English, Hebrew or None.</summary>
    public string Language { get; set; } = "English";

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
        string language = (Language ?? "").Trim();
        Language = language is "Hebrew" or "None" ? language : "English";
    }

    public StitchSettings Clone() => new()
    {
        ApiKey = ApiKey,
        BaseUrl = BaseUrl,
        DeviceType = DeviceType,
        ModelId = ModelId,
        DesignSystemId = DesignSystemId,
        Language = Language,
    };
}
