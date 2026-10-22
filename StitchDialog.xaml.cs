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
    private CancellationTokenSource? _cancellation;
    private string? _lastHtmlUrl;
    private bool _busy;

    /// <summary>Raised when Stitch answered; the window places the screens on the canvas.</summary>
    public event Action<StitchDialogResult>? Completed;

    public StitchDialog(StitchSettings settings, Func<byte[]?> captureCanvas, Func<bool> hasCanvasContent)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);

        _settings = settings;
        _settings.Normalize();
        _captureCanvas = captureCanvas;
        _hasCanvasContent = hasCanvasContent;

        DeviceDesktop.IsChecked = _settings.DeviceType == "DESKTOP";
        DeviceMobile.IsChecked = _settings.DeviceType == "MOBILE";
        DeviceTablet.IsChecked = _settings.DeviceType == "TABLET";

        UpdateModeHint();
    }

    private string DeviceType =>
        DeviceMobile.IsChecked == true ? "MOBILE"
        : DeviceTablet.IsChecked == true ? "TABLET"
        : "DESKTOP";

    /// <summary>True when the canvas is sent to Stitch together with the prompt.</summary>
    private bool UsesCanvas => !IgnoreCanvasCheck.IsChecked == true && _hasCanvasContent();

    private void UpdateModeHint()
    {
        if (IgnoreCanvasCheck.IsChecked == true)
        {
            ModeHintText.Text = "The canvas is ignored — Stitch creates the screen from the prompt only.";
            return;
        }

        ModeHintText.Text = _hasCanvasContent()
            ? "Your canvas is sent as a mockup — Stitch redesigns it following the prompt."
            : "The canvas is empty — Stitch creates the screen from the prompt only.";
    }

    private void IgnoreCanvasCheck_Changed(object sender, RoutedEventArgs e) => UpdateModeHint();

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

        await RunAsync(async (service, ct) =>
        {
            _settings.DeviceType = DeviceType;

            if (!withCanvas)
            {
                List<StitchScreen> generated = await service.GenerateAsync(prompt, ct);
                if (generated.Count == 0) throw new StitchException("Stitch did not return a screen.");
                RememberHtml(generated);
                Completed?.Invoke(new StitchDialogResult { Screens = generated });
                StatusText.Text = "The new screen is on the canvas.";
                return;
            }

            // The sketch goes up as a mockup; editing it is what turns the
            // rough layout into a real design.
            List<StitchScreen> uploaded = await service.UploadMockupAsync(png!, "YorteImpact mockup", ct);
            if (uploaded.Count == 0) throw new StitchException("Stitch did not accept the canvas.");

            List<StitchScreen> edited = await service.EditAsync(prompt, ct);
            if (edited.Count > 0) uploaded = edited;
            RememberHtml(uploaded);

            Completed?.Invoke(new StitchDialogResult
            {
                Screens = uploaded,
                IsRedesign = true,
                KeepCanvas = KeepCanvasCheck.IsChecked == true,
            });
            StatusText.Text = "Stitch redesigned the canvas.";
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
            List<StitchScreen> screens = await service.VariantsAsync(prompt, 3, ct);
            if (screens.Count == 0) throw new StitchException("Stitch did not return variants.");
            RememberHtml(screens);
            Completed?.Invoke(new StitchDialogResult { Screens = screens });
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
            var service = new StitchService(_settings);
            await action(service, token);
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

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _cancellation?.Cancel();
        base.OnClosing(e);
    }
}
