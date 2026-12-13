using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ServoCalibration;

internal sealed class CameraWindow : Form
{
    private const string CameraPage = "https://drawing-robot.local/index.html";
    private const int MaximumFrameLength = 4 * 1024 * 1024;
    private readonly WebView2 browser = new() { Dock = DockStyle.Fill };
    private CameraShare? share;

    public CameraWindow()
    {
        Text = "Drawing Robot — Cameras";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1060, 680);
        MinimumSize = new Size(425, 450);
        Controls.Add(browser);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DrawingRobot", "CameraBrowser");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            if (IsDisposed) return;
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await browser.EnsureCoreWebView2Async(environment, options);
            if (IsDisposed) return;

            share = new CameraShare();
            var web = browser.CoreWebView2;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreDevToolsEnabled = false;
            web.SetVirtualHostNameToFolderMapping("drawing-robot.local",
                Path.Combine(AppContext.BaseDirectory, "Cameras"), CoreWebView2HostResourceAccessKind.Deny);
            web.NavigationStarting += (_, navigation) => navigation.Cancel = navigation.Uri != CameraPage;
            web.NavigationCompleted += (_, navigation) =>
            {
                if (!navigation.IsSuccess) ShowStartupError("Could not load the camera controls. Rebuild Drawing Robot and reopen Cameras.");
            };
            web.NewWindowRequested += (_, request) => request.Handled = true;
            web.PermissionRequested += OnPermissionRequested;
            web.WebMessageReceived += OnWebMessage;
            web.ProcessFailed += (_, _) => share?.Clear();
            web.Navigate(CameraPage);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowStartupError("Install the Microsoft Edge WebView2 Runtime and reopen Cameras.");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            ShowStartupError($"Could not open the camera window. {ex.Message}");
        }
    }

    private void ShowStartupError(string message)
    {
        if (IsDisposed) return;
        browser.Hide();
        Controls.Add(new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Text = message });
    }

    private static void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs request)
    {
        request.SavesInProfile = false;
        request.State = request.PermissionKind == CoreWebView2PermissionKind.Camera &&
            Uri.TryCreate(request.Uri, UriKind.Absolute, out var uri) &&
            uri.Scheme == "https" && uri.Host == "drawing-robot.local" && uri.IsDefaultPort
            ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
    }

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs message)
    {
        if (message.Source != CameraPage || share == null) return;
        using var json = JsonDocument.Parse(message.WebMessageAsJson);
        var data = json.RootElement;
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("action", out var action) ||
            action.ValueKind != JsonValueKind.String) return;

        switch (action.GetString())
        {
            case "find":
                await EnableDeviceDiscoveryAsync();
                break;
            case "clear":
                share.Clear();
                break;
            case "publish":
                if (!data.TryGetProperty("jpeg", out var jpeg) || jpeg.ValueKind != JsonValueKind.String) return;
                var encoded = jpeg.GetString()!;
                if (encoded.Length > MaximumFrameLength * 4 / 3 + 4) return;
                byte[] bytes;
                try { bytes = Convert.FromBase64String(encoded); }
                catch (FormatException) { return; }
                if (bytes.Length == 0 || bytes.Length > MaximumFrameLength) return;
                share.Publish(bytes);
                browser.CoreWebView2.PostWebMessageAsString("published");
                break;
        }
    }

    private async Task EnableDeviceDiscoveryAsync()
    {
        var web = browser.CoreWebView2;
        try
        {
            // Permit enumeration within the private, local camera page without opening the default camera.
            await web.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Camera, CameraPage,
                CoreWebView2PermissionState.Allow);
            if (!IsDisposed) web.PostWebMessageAsString("camera-access-ready");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            if (!IsDisposed) web.PostWebMessageAsString("camera-access-unavailable");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            share?.Dispose();
            share = null;
        }
        base.Dispose(disposing);
    }
}
