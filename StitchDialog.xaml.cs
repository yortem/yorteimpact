using System.Windows;
using YorteImpact.Services;
using YorteImpact.Services.Stitch;

namespace YorteImpact;

/// <summary>Screens produced by the Stitch dialog, ready to be placed on the canvas.</summary>
public sealed class StitchDialogResult
{
    public List<StitchScreen> Screens { get; init; } = new();

    /// <summary>True when the canvas was sent as a mockup and the screen replaces it.</summary>
    public bool IsRedesign { get; init; }

    /// <summary>Keep the current canvas and place the new screen next to it.</summary>
    public bool KeepCanvas { get; init; }

    /// <summary>The Stitch project the screens live in.</summary>
    public string ProjectId { get; init; } = "";

    /// <summary>The last screen of that project, used by edits and variants.</summary>
    public string ScreenId { get; init; } = "";
}

/// <summary>
/// One prompt, one button. The canvas is sent as a mockup whenever it holds
/// something, so a rough sketch plus a prompt becomes a real design; an empty
/// canvas means the prompt alone. The flow stays visible in a hint line.
/// </summary>
public partial class StitchDialog : Window
{
    private readonly StitchSettings _settings;
    private readonly Func<byte[]?> _captureCanvas;
    private readonly Func<bool> _hasCanvasContent;
    private readonly string _projectTitle;
    private string _projectId;
    private string _screenId;
    private string? _lastHtmlUrl;
    private CancellationTokenSource? _cancellation;
    private bool _busy;

    /// <summary>Raised when Stitch answered; the window places the screens on the canvas.</summary>
    public event Action<StitchDialogResult>? Completed;

    public StitchDialog(
        StitchSettings settings,
        Func<byte[]?> captureCanvas,
        Func<bool> hasCanvasContent,
        string projectId,
        string projectTitle,
        string screenId)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);

        _settings = settings;
        _settings.Normalize();
        _captureCanvas = captureCanvas;
        _hasCanvasContent = hasCanvasContent;
        _projectId = (projectId ?? "").Trim();
        _screenId = (screenId ?? "").Trim();
        _projectTitle = string.IsNullOrWhiteSpace(projectTitle) ? "YorteImpact" : projectTitle.Trim();

        DeviceDesktop.IsChecked = _settings.DeviceType == "DESKTOP";
        DeviceMobile.IsChecked = _settings.DeviceType == "MOBILE";
        DeviceTablet.IsChecked = _settings.DeviceType == "TABLET";
        LangEnglish.IsChecked = _settings.Language != "Hebrew" && _settings.Language != "None";
        LangHebrew.IsChecked = _settings.Language == "Hebrew";
        LangNone.IsChecked = _settings.Language == "None";

        UpdateModeHint();
    }

    private string DeviceType =>
        DeviceMobile.IsChecked == true ? "MOBILE"
        : DeviceTablet.IsChecked == true ? "TABLET"
        : "DESKTOP";

    /// <summary>True when the canvas is sent to Stitch together with the prompt.</summary>
    private bool UsesCanvas => !IgnoreCanvasCheck.IsChecked == true && _hasCanvasContent();

    /// <summary>Design rebuilds the canvas as a screen; picture restyles the canvas image.</summary>
    private StitchUploadMode UploadMode =>
        ModeImage.IsChecked == true ? StitchUploadMode.Image : StitchUploadMode.Design;

    /// <summary>The language the text in the design should be written in.</summary>
    private string Language =>
        LangHebrew.IsChecked == true ? "Hebrew"
        : LangNone.IsChecked == true ? "None"
        : "English";

    /// <summary>
    /// The language instruction that is added to the prompt. Hebrew also asks
    /// for right-to-left, because the design is written as HTML.
    /// </summary>
    private static string LanguageInstruction(string language) => language switch
    {
        "Hebrew" =>
            "Write every piece of visible text in Hebrew. Set dir=\"rtl\" on the html element, "
            + "align the text to the right, keep the reading order right-to-left, and use logical "
            + "CSS properties (margin-inline, padding-inline, text-align: start) instead of "
            + "left and right. Make sure every Hebrew word is spelled correctly.",
        "None" =>
            "Do not include any text in the design at all — no headlines, no labels, no button "
            + "captions, no placeholders. Only shapes, images and layout.",
        _ => "Write every piece of visible text in English.",
    };

    private void Language_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        _settings.Language = Language;
    }

    private void UpdateModeHint()
    {
        // The XAML raises these events while it is still loading, so the
        // controls may not exist yet.
        if (ModeHintText == null || ProjectText == null || IgnoreCanvasCheck == null) return;

        string what = UploadMode == StitchUploadMode.Design
            ? "Stitch rebuilds the canvas as a real screen (HTML you can use)."
            : "Stitch builds one wide banner around your picture — the picture itself is not redrawn.";

        string where = IgnoreCanvasCheck.IsChecked == true
            ? "The canvas is ignored — the screen comes from the prompt alone."
            : _hasCanvasContent()
                ? "Your canvas is sent as a mockup."
                : "The canvas is empty — nothing is sent.";

        ModeHintText.Text = what + " " + where;
        ProjectText.Text = (_projectId.Length > 0
                ? $"Stitch project: {_projectTitle} (existing)"
                : $"Stitch project: {_projectTitle} (created on first use)")
            + "  ·  A banner comes out wide — keep the device on Desktop.";
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        UpdateModeHint();
    }

    private void IgnoreCanvasCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        UpdateModeHint();
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        string prompt = PromptBox.Text.Trim();
        if (prompt.Length == 0)
        {
            StatusText.Text = "Describe the screen you want.";
            return;
        }

        bool withCanvas = UsesCanvas;
        byte[]? png = withCanvas ? _captureCanvas() : null;
        if (withCanvas && (png == null || png.Length == 0))
        {
            StatusText.Text = "The canvas could not be captured. Try again.";
            return;
        }

        // The language choice is part of the request, not a separate step.
        string request = prompt + "\n\n" + LanguageInstruction(Language);

        // The mode shapes the request: a picture becomes one wide composition,
        // a design becomes a screen.
        if (withCanvas)
        {
            string shape = UploadMode == StitchUploadMode.Design
                ? "Rebuild the given canvas as a real screen (an HTML design)."
                : "Create ONE wide landscape banner composition (16:9) that uses the given picture "
                  + "as its main visual. Keep it to a single hero-style section: no navigation bar, "
                  + "no footer, no extra sections, no long scrolling page. Keep the picture "
                  + "recognizable, uncropped and in its original colors.";
            request = shape + "\n\n" + request;
        }

        await RunAsync(async (service, ct) =>
        {
            _settings.DeviceType = DeviceType;

            if (!withCanvas)
            {
                List<StitchScreen> generated = await service.GenerateAsync(request, ct);
                if (generated.Count == 0) throw new StitchException("Stitch did not return a screen.");
                RememberHtml(generated);
                Completed?.Invoke(new StitchDialogResult
                {
                    Screens = generated,
                    KeepCanvas = KeepCanvasCheck.IsChecked == true,
                    ProjectId = service.ProjectId,
                    ScreenId = service.ScreenId,
                });
                StatusText.Text = "The new screen is on the canvas.";
                return;
            }

            // The sketch goes up as a mockup; editing it is what turns the
            // rough layout into a real design.
            List<StitchScreen> uploaded = await service.UploadMockupAsync(
                png!, $"{_projectTitle} mockup", UploadMode, ct);
            if (uploaded.Count == 0) throw new StitchException("Stitch did not accept the canvas.");

            List<StitchScreen> edited = await service.EditAsync(request, ct);
            if (edited.Count > 0) uploaded = edited;
            RememberHtml(uploaded);

            Completed?.Invoke(new StitchDialogResult
            {
                Screens = uploaded,
                IsRedesign = true,
                KeepCanvas = KeepCanvasCheck.IsChecked == true,
                ProjectId = service.ProjectId,
                ScreenId = service.ScreenId,
            });
            StatusText.Text = UploadMode == StitchUploadMode.Design
                ? "Stitch rebuilt the canvas as a design."
                : "Stitch restyled the picture.";
        });
    }

    private async void Variants_Click(object sender, RoutedEventArgs e)
    {
        string prompt = PromptBox.Text.Trim();
        if (prompt.Length == 0)
        {
            StatusText.Text = "Describe the direction for the variants.";
            return;
        }

        await RunAsync(async (service, ct) =>
        {
            List<StitchScreen> screens = await service.VariantsAsync(
                prompt + "\n\n" + LanguageInstruction(Language), 3, ct);
            if (screens.Count == 0) throw new StitchException("Stitch did not return variants.");
            RememberHtml(screens);
            Completed?.Invoke(new StitchDialogResult
            {
                Screens = screens,
                ProjectId = service.ProjectId,
                ScreenId = service.ScreenId,
            });
            StatusText.Text = "The variants are on the canvas.";
        });
    }

    /// <summary>Keeps the link to the real design so it can be opened in a browser.</summary>
    private void RememberHtml(List<StitchScreen> screens)
    {
        string? url = screens.FirstOrDefault(s => s.HtmlUrl != null)?.HtmlUrl;
        if (string.IsNullOrEmpty(url)) return;
        _lastHtmlUrl = url;
        OpenHtmlBtn.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// The picture on the canvas is a preview; the real design is the HTML.
    /// Opening it in a browser shows it crisp, at any size.
    /// </summary>
    private void OpenHtml_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_lastHtmlUrl)) return;
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(_lastHtmlUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not open the browser: " + ex.Message;
        }
    }

    /// <summary>Runs one Stitch call with a busy state and a readable error.</summary>
    private async Task RunAsync(Func<StitchService, CancellationToken, Task> action)
    {
        if (_busy) return;
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            StatusText.Text = "No Stitch API key. Add one in Settings → Integrations.";
            return;
        }

        _busy = true;
        SetBusy(true, "Stitch is working… a redesign can take a few minutes.");

        _cancellation = new CancellationTokenSource();
        CancellationToken token = _cancellation.Token;

        try
        {
            var service = new StitchService(_settings, _projectId, _projectTitle, _screenId);
            await action(service, token);
            _projectId = service.ProjectId;
            _screenId = service.ScreenId;
            UpdateModeHint();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "The request was cancelled.";
        }
        catch (StitchException ex)
        {
            StatusText.Text = ex.Message;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Unexpected error: " + ex.Message;
        }
        finally
        {
            _cancellation?.Dispose();
            _cancellation = null;
            _busy = false;
            SetBusy(false, null);
        }
    }

    private void SetBusy(bool busy, string? message)
    {
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        GenerateBtn.IsEnabled = !busy;
        VariantsBtn.IsEnabled = !busy;
        if (message != null) StatusText.Text = message;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _cancellation?.Cancel();
        base.OnClosing(e);
    }
}
