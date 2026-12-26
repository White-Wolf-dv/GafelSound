using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GafelSound;

public class MainForm : Form
{
    private readonly MultiAudioEngine _engine;
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer _telemetryTimer = new() { Interval = 65 };
    private readonly NotifyIcon _trayIcon;
    private readonly Icon? _appIcon;
    private bool _allowClose;
    private bool _webViewReady;

    public MainForm(MultiAudioEngine engine)
    {
        _engine = engine;
        Text = "GafelSound — Neural Audio Router";
        Size = new Size(1280, 840);
        MinimumSize = new Size(420, 520);
        StartPosition = FormStartPosition.CenterScreen;

        // Match initial window/WebView backdrop to prevent white flash on launch
        ApplyHostBackdrop(_engine.Settings.Theme);

        var icoPath = Path.Combine(AppContext.BaseDirectory, "Gafelsound.ico");
        if (File.Exists(icoPath))
        {
            _appIcon = new Icon(icoPath);
            Icon = _appIcon;
        }

        // System Tray integration wired to MinimizeToTray & StartMinimized settings
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Open GafelSound", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add("Mute / Unmute All", null, (_, _) => ToggleMuteAllFromTray());
        trayMenu.Items.Add("Windows Sound Mixer", null, (_, _) => OpenWindowsMixer());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Exit", null, (_, _) => ExitApplication());

        _trayIcon = new NotifyIcon
        {
            Text = "GafelSound — Audio Router",
            Icon = _appIcon ?? SystemIcons.Application,
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        Controls.Add(_webView);

        _telemetryTimer.Tick += OnTelemetryTick;

        Load += async (_, _) =>
        {
            if (_engine.Settings.StartMinimized)
            {
                WindowState = FormWindowState.Minimized;
                if (_engine.Settings.MinimizeToTray)
                    Hide();
            }
            await InitWebViewAsync();
        };

        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized && _engine.Settings.MinimizeToTray)
                Hide();
        };

        FormClosing += OnFormClosing;
    }

    private void ApplyHostBackdrop(string theme)
    {
        var bg = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase)
            ? Color.FromArgb(236, 238, 230)
            : Color.FromArgb(7, 8, 13);
        BackColor = bg;
        _webView.DefaultBackgroundColor = bg;
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void ToggleMuteAllFromTray()
    {
        var devices = _engine.GetDevices().Where(d => d.Enabled).ToList();
        if (devices.Count == 0) return;
        bool nextMute = !devices.All(d => d.Muted);
        foreach (var d in devices)
            _engine.SetDeviceMute(d.Id, nextMute);

        if (_webViewReady)
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "devices_updated",
                devices = _engine.GetDevices()
            });
            _webView.CoreWebView2?.PostWebMessageAsJson(payload);
        }
    }

    private void ExitApplication()
    {
        _allowClose = true;
        Close();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_allowClose && _engine.Settings.MinimizeToTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _telemetryTimer.Stop();
        _telemetryTimer.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _engine.SaveConfig();
        _engine.StopEngine();
        _appIcon?.Dispose();
    }

    private async Task InitWebViewAsync()
    {
        await _webView.EnsureCoreWebView2Async();
        _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

        const string bridgeScript = """
            (() => {
              let reqId = 0;
              const pending = new Map();
              window.chrome.webview.addEventListener('message', e => {
                const msg = e.data;
                if (!msg || typeof msg !== 'object') return;
                if (msg.type === 'audio_level') {
                  window.dispatchEvent(new CustomEvent('gafelsound-level', { detail: msg }));
                  return;
                }
                if (msg.type === 'devices_updated') {
                  window.dispatchEvent(new CustomEvent('gafelsound-devices', { detail: msg.devices }));
                  return;
                }
                const { id, result, error } = msg;
                if (pending.has(id)) {
                  const entry = pending.get(id);
                  pending.delete(id);
                  if (error) entry.reject(new Error(error));
                  else entry.resolve(result);
                }
              });
              const call = (method, args = []) => new Promise((resolve, reject) => {
                const id = ++reqId;
                pending.set(id, { resolve, reject });
                window.chrome.webview.postMessage({ id, method, args });
              });
              window.pywebview = {
                api: new Proxy({}, {
                  get: (_, prop) => (...args) => call(prop, args)
                })
              };
              window.addEventListener('DOMContentLoaded', () => {
                window.dispatchEvent(new Event('pywebviewready'));
              });
            })();
            """;

        await _webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(bridgeScript);

        var htmlPath = Path.Combine(AppContext.BaseDirectory, "ui.html");
        if (!File.Exists(htmlPath))
        {
            MessageBox.Show($"UI file not found:\n{htmlPath}", "GafelSound", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        _webView.CoreWebView2.NavigationCompleted += (_, _) =>
        {
            _webViewReady = true;
            _telemetryTimer.Start();
        };
        _webView.Source = new Uri(htmlPath);
    }

    private void OnTelemetryTick(object? sender, EventArgs e)
    {
        if (!_webViewReady || !Visible || WindowState == FormWindowState.Minimized) return;
        try
        {
            var (peak, bands) = _engine.GetAudioTelemetry();
            var payload = JsonSerializer.Serialize(new
            {
                type = "audio_level",
                peak,
                bands
            });
            _webView.CoreWebView2?.PostWebMessageAsJson(payload);
        }
        catch { }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        int id = 0;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            id = root.GetProperty("id").GetInt32();
            string method = root.GetProperty("method").GetString() ?? "";
            var args = root.GetProperty("args");

            object? result = method switch
            {
                "get_initial_state" => new
                {
                    devices = _engine.GetDevices(),
                    apps = _engine.GetActiveAudioApps(),
                    settings = _engine.Settings,
                    engine_running = _engine.Running,
                    sample_rate = _engine.CaptureSampleRate
                },
                "refresh_devices" => _engine.ScanDevices(),
                "refresh_apps" => _engine.GetActiveAudioApps(),
                "set_volume" => Execute(() => _engine.SetDeviceVolume(args[0].GetString() ?? "", args[1].GetInt32())),
                "toggle_mute" => Execute(() => _engine.SetDeviceMute(args[0].GetString() ?? "", args[1].GetBoolean())),
                "toggle_enable" => Execute(() => _engine.SetDeviceEnabled(args[0].GetString() ?? "", args[1].GetBoolean())),
                "update_setting" => UpdateSetting(args[0].GetString() ?? "", args[1]),
                "open_windows_mixer" => Execute(OpenWindowsMixer),
                _ => new { ok = false, reason = "unknown_method" }
            };

            var responseJson = JsonSerializer.Serialize(new { id, result });
            _webView.CoreWebView2.PostWebMessageAsJson(responseJson);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GafelSound] WebMessage error: {ex.Message}");
            if (id > 0)
            {
                var errJson = JsonSerializer.Serialize(new { id, error = ex.Message });
                _webView.CoreWebView2?.PostWebMessageAsJson(errJson);
            }
        }
    }

    private static void OpenWindowsMixer()
    {
        Process.Start(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true });
    }

    private static object Execute(Action action)
    {
        action();
        return new { ok = true };
    }

    private object UpdateSetting(string key, JsonElement value)
    {
        switch (key)
        {
            case "theme":
                var nextTheme = value.GetString() == "light" ? "light" : "dark";
                _engine.Settings.Theme = nextTheme;
                ApplyHostBackdrop(nextTheme);
                break;
            case "buffer_size":
                var buf = value.GetInt32();
                if (buf is 256 or 512 or 1024)
                {
                    _engine.Settings.BufferSize = buf;
                    _engine.RestartEngine();
                }
                break;
            case "start_with_windows":
                _engine.Settings.StartWithWindows = value.GetBoolean();
                _engine.SetStartupRegistry(_engine.Settings.StartWithWindows);
                break;
            case "minimize_to_tray":
                _engine.Settings.MinimizeToTray = value.GetBoolean();
                break;
            case "start_minimized":
                _engine.Settings.StartMinimized = value.GetBoolean();
                break;
        }
        _engine.SaveConfig();
        return new
        {
            ok = true,
            engine_running = _engine.Running,
            sample_rate = _engine.CaptureSampleRate
        };
    }
}
