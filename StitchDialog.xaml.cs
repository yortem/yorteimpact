using System.Windows;
using YorteImpact.Services;
using YorteImpact.Services.Stitch;

namespace YorteImpact;

/// <summary>Screens produced by the Stitch dialog, ready to be placed on the canvas.</summary>
public sealed class StitchDialogResult
{
    public List<StitchScreen> Screens { get; init; } = new();
    public bool IsFix { get; init; }
    public bool ClearNotes { get; init; }
}

/// <summary>
/// Sends a prompt to Stitch and hands the returned screenshot to the window.
/// The dialog stays open, so the canvas can be marked up while it is visible:
/// generate, draw notes on the screenshot, then send the annotated canvas back.
/// </summary>
public partial class StitchDialog : Window
{
    private readonly StitchSettings _settings;
    private readonly Func<byte[]?> _captureCanvas;
    private CancellationTokenSource? _cancellation;
    private bool _busy;

    /// <summary>Raised when Stitch answered; the window places the screens on the canvas.</summary>
    public event Action<StitchDialogResult>? Completed;

    public StitchDialog(StitchSettings settings, Func<byte[]?> captureCanvas)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);

        _settings = settings;
        _settings.Normalize();
        _captureCanvas = captureCanvas;

        DeviceDesktop.IsChecked = _settings.DeviceType == "DESKTOP";
        DeviceMobile.IsChecked = _settings.DeviceType == "MOBILE";
        DeviceTablet.IsChecked = _settings.DeviceType == "TABLET";
    }

    private string DeviceType =>
        DeviceMobile.IsChecked == true ? "MOBILE"
        : DeviceTablet.IsChecked == true ? "TABLET"
        : "DESKTOP";

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        string prompt = PromptBox.Text.Trim();
        if (prompt.Length == 0)
        {
            StatusText.Text = "Describe the screen you want.";
            return;
        }

        await RunAsync(async (service, ct) =>
        {
            _settings.DeviceType = DeviceType;
            List<StitchScreen> screens = await service.GenerateAsync(prompt, ct);
            if (screens.Count == 0) throw new StitchException("Stitch did not return a screen.");
            Completed?.Invoke(new StitchDialogResult { Screens = screens });
            StatusText.Text = "The screenshot is on the canvas — mark it up and send it back.";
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
            Completed?.Invoke(new StitchDialogResult { Screens = screens });
            StatusText.Text = "The variants are on the canvas.";
        });
    }

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        string instruction = InstructionBox.Text.Trim();
        byte[]? png = _captureCanvas();
        if (png == null || png.Length == 0)
        {
            StatusText.Text = "The canvas could not be captured. Try again.";
            return;
        }

        await RunAsync(async (service, ct) =>
        {
            List<StitchScreen> uploaded;
            bool edited = false;
            string note = "";

            try
            {
                uploaded = await service.UploadMockupAsync(png, "YorteImpact mockup", ct);
            }
            catch (StitchException)
            {
                // No upload tool on the server: fall back to a text-only edit
                // of the last screen.
                if (instruction.Length == 0) throw;
                uploaded = await service.EditAsync(instruction, ct);
                edited = true;
                note = " — Stitch has no upload tool, so the instruction went as text only.";
            }

            StitchScreen? screen = uploaded.FirstOrDefault(s => s.Id.Length > 0);
            if (screen == null) throw new StitchException("Stitch did not return a screen.");

            if (!edited && instruction.Length > 0)
            {
                List<StitchScreen> fixedScreens = await service.EditAsync(instruction, ct);
                if (fixedScreens.Count > 0) uploaded = fixedScreens;
            }

            Completed?.Invoke(new StitchDialogResult
            {
                Screens = uploaded,
                IsFix = true,
                ClearNotes = ClearNotesCheck.IsChecked == true,
            });
            StatusText.Text = "Stitch sent back a new screenshot." + note;
        });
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
        SetBusy(true, "Stitch עובד… זה יכול לקחת עד דקה.");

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
        UploadBtn.IsEnabled = !busy;
        if (message != null) StatusText.Text = message;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _cancellation?.Cancel();
        base.OnClosing(e);
    }
}
