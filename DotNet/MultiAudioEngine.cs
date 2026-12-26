using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace GafelSound;

public sealed class MultiAudioEngine : IDisposable
{
    private const string LegacyConfigName = "gafelsound_config.json";
    private const int SpectrumBandCount = 24;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _configPath;
    private readonly Lock _lock = new();
    private readonly MMDeviceEnumerator _enumerator = new();

    private readonly Dictionary<string, AudioDeviceInfo> _devices = new();
    private readonly Dictionary<string, SecondaryOutput> _outputs = new();
    private Dictionary<string, DeviceStatePreference> _savedDeviceStates = new();

    private WasapiLoopbackCapture? _loopback;
    private WaveFormat? _captureFormat;
    private bool _disposed;

    // Live audio telemetry (lock-free smoothing for VU & spectrum UI)
    private readonly float[] _bands = new float[SpectrumBandCount];
    private float _peakLevel;
    private DateTime _lastAudioUtc = DateTime.MinValue;

    public bool Running { get; private set; }
    public int CaptureSampleRate => _captureFormat?.SampleRate ?? 48000;
    public AppSettings Settings { get; private set; } = new();

    public MultiAudioEngine()
    {
        var appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GafelSound");
        _configPath = Path.Combine(appDataDir, LegacyConfigName);

        LoadConfig();
        ScanDevices();
    }

    public void LoadConfig()
    {
        try
        {
            var pathToRead = File.Exists(_configPath)
                ? _configPath
                : Path.Combine(AppContext.BaseDirectory, LegacyConfigName);

            if (!File.Exists(pathToRead)) return;

            var json = File.ReadAllText(pathToRead);
            var wrapper = JsonSerializer.Deserialize<ConfigWrapper>(json);
            if (wrapper?.Settings != null)
            {
                Settings = wrapper.Settings;
                // Normalize buffer size to supported values
                if (Settings.BufferSize is not (256 or 512 or 1024))
                    Settings.BufferSize = 512;
                if (Settings.Theme is not ("dark" or "light"))
                    Settings.Theme = "dark";
            }
            if (wrapper?.DeviceStates != null)
            {
                _savedDeviceStates = wrapper.DeviceStates;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GafelSound] LoadConfig failed: {ex.Message}");
        }
    }

    public void SaveConfig()
    {
        try
        {
            Dictionary<string, DeviceStatePreference> statesCopy;
            AppSettings settingsCopy;
            lock (_lock)
            {
                foreach (var dev in _devices.Values)
                {
                    _savedDeviceStates[dev.Id] = new DeviceStatePreference
                    {
                        Enabled = dev.Enabled,
                        Volume = dev.Volume,
                        Muted = dev.Muted
                    };
                }
                statesCopy = new Dictionary<string, DeviceStatePreference>(_savedDeviceStates);
                settingsCopy = new AppSettings
                {
                    Theme = Settings.Theme,
                    StartWithWindows = Settings.StartWithWindows,
                    MinimizeToTray = Settings.MinimizeToTray,
                    StartMinimized = Settings.StartMinimized,
                    BufferSize = Settings.BufferSize
                };
            }

            var dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(new ConfigWrapper
            {
                Settings = settingsCopy,
                DeviceStates = statesCopy
            }, JsonOptions);

            File.WriteAllText(_configPath, json);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GafelSound] SaveConfig failed: {ex.Message}");
        }
    }

    private static (string Type, string Icon) ClassifyDevice(string name)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("bluetooth") || n.Contains("hands-free") || n.Contains("airpods"))
            return ("Bluetooth", "bluetooth");
        if (n.Contains("headset") || n.Contains("headphone") || n.Contains("earphone") || n.Contains("buds"))
            return ("Headset", "headset");
        if (n.Contains("hdmi") || n.Contains("nvidia") || n.Contains("amd") || n.Contains("display") || n.Contains("monitor"))
            return ("HDMI", "display");
        if (n.Contains("usb") || n.Contains("dac"))
            return ("USB DAC", "usb");
        return ("Speakers", "speaker");
    }

    private static string FormatSampleRate(int sr)
    {
        return sr % 1000 == 0 ? $"{sr / 1000} kHz" : $"{sr / 1000.0:0.0} kHz";
    }

    public List<AudioDeviceInfo> ScanDevices()
    {
        List<AudioDeviceInfo> snapshot;
        lock (_lock)
        {
            var oldStates = _devices.ToDictionary(
                kv => kv.Key,
                kv => new DeviceStatePreference
                {
                    Enabled = kv.Value.Enabled,
                    Volume = kv.Value.Volume,
                    Muted = kv.Value.Muted
                });

            _devices.Clear();

            string? defaultId = null;
            try
            {
                using var def = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = def.ID;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GafelSound] GetDefaultAudioEndpoint failed: {ex.Message}");
            }

            try
            {
                foreach (var dev in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    using (dev)
                    {
                        var id = dev.ID;
                        var isDefault = id == defaultId;
                        var (dtype, icon) = ClassifyDevice(dev.FriendlyName);

                        int sr = 48000;
                        int ch = 2;
                        try
                        {
                            var fmt = dev.AudioClient.MixFormat;
                            if (fmt != null)
                            {
                                sr = fmt.SampleRate;
                                ch = Math.Max(1, fmt.Channels);
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[GafelSound] MixFormat unavailable for {dev.FriendlyName}: {ex.Message}");
                        }

                        var hasPref = oldStates.TryGetValue(id, out var prev)
                            || _savedDeviceStates.TryGetValue(id, out prev);

                        int volume = hasPref && prev != null ? Math.Clamp(prev.Volume, 0, 100) : 75;
                        bool muted = hasPref && prev != null && prev.Muted;
                        bool enabled = hasPref && prev != null ? prev.Enabled : isDefault;

                        // Read real live Windows volume & mute for the default endpoint
                        if (isDefault)
                        {
                            try
                            {
                                volume = (int)Math.Round(dev.AudioEndpointVolume.MasterVolumeLevelScalar * 100f);
                                muted = dev.AudioEndpointVolume.Mute;
                                if (!hasPref) enabled = true;
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"[GafelSound] AudioEndpointVolume read failed: {ex.Message}");
                            }
                        }

                        var chLabel = ch switch
                        {
                            1 => "Mono",
                            2 => "Stereo",
                            _ => $"{ch} ch"
                        };

                        _devices[id] = new AudioDeviceInfo
                        {
                            Id = id,
                            Name = dev.FriendlyName,
                            Desc = $"WASAPI · {dtype} Endpoint",
                            Type = dtype,
                            Icon = icon,
                            Status = "Connected",
                            IsDefault = isDefault,
                            SampleRate = sr,
                            Channels = ch,
                            Format = $"{FormatSampleRate(sr)} · {chLabel}",
                            Enabled = enabled,
                            Volume = volume,
                            Muted = muted
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GafelSound] EnumerateAudioEndPoints failed: {ex.Message}");
            }

            snapshot = _devices.Values
                .OrderByDescending(d => d.IsDefault)
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Keep live WASAPI secondary outputs synced with newly scanned devices
        if (Running)
            SyncSecondaryOutputs();

        return snapshot;
    }

    public List<AudioDeviceInfo> GetDevices()
    {
        lock (_lock)
        {
            return _devices.Values
                .OrderByDescending(d => d.IsDefault)
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public (float Peak, float[] Bands) GetAudioTelemetry()
    {
        var bandsCopy = new float[SpectrumBandCount];
        var idle = (DateTime.UtcNow - _lastAudioUtc).TotalMilliseconds > 180;
        lock (_bands)
        {
            if (idle || !Running)
            {
                _peakLevel *= 0.72f;
                if (_peakLevel < 0.005f) _peakLevel = 0f;
                for (int i = 0; i < SpectrumBandCount; i++)
                {
                    _bands[i] *= 0.72f;
                    if (_bands[i] < 0.005f) _bands[i] = 0f;
                    bandsCopy[i] = _bands[i];
                }
            }
            else
            {
                Array.Copy(_bands, bandsCopy, SpectrumBandCount);
            }
            return (_peakLevel, bandsCopy);
        }
    }

    public void StartEngine()
    {
        if (Running || _disposed) return;
        try
        {
            _loopback = new WasapiLoopbackCapture();
            _captureFormat = _loopback.WaveFormat;
            _loopback.DataAvailable += OnLoopbackDataAvailable;
            _loopback.RecordingStopped += OnLoopbackStopped;
            _loopback.StartRecording();
            Running = true;
            SyncSecondaryOutputs();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GafelSound] StartEngine failed: {ex.Message}");
            Running = false;
            try
            {
                if (_loopback != null)
                {
                    _loopback.DataAvailable -= OnLoopbackDataAvailable;
                    _loopback.RecordingStopped -= OnLoopbackStopped;
                    _loopback.Dispose();
                    _loopback = null;
                }
            }
            catch { }
        }
    }

    private void OnLoopbackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            Debug.WriteLine($"[GafelSound] Loopback stopped with error: {e.Exception.Message}");
            Running = false;
        }
    }

    public void StopEngine()
    {
        Running = false;
        WasapiLoopbackCapture? lb;
        lock (_lock)
        {
            lb = _loopback;
            _loopback = null;
        }

        if (lb != null)
        {
            lb.DataAvailable -= OnLoopbackDataAvailable;
            lb.RecordingStopped -= OnLoopbackStopped;
            try { lb.StopRecording(); } catch { }
            try { lb.Dispose(); } catch { }
        }

        CloseAllOutputs();
    }

    public void RestartEngine()
    {
        StopEngine();
        StartEngine();
    }

    private void CloseAllOutputs()
    {
        lock (_lock)
        {
            foreach (var o in _outputs.Values) o.Dispose();
            _outputs.Clear();
        }
    }

    private void SyncSecondaryOutputs()
    {
        if (_captureFormat == null || !Running) return;
        int sr = Math.Max(8000, _captureFormat.SampleRate);
        int latencyMs = Math.Clamp((int)Math.Ceiling(Settings.BufferSize * 1000.0 / sr) * 2, 20, 120);

        lock (_lock)
        {
            // Dispose outputs for disconnected/removed devices
            var staleIds = _outputs.Keys.Where(id => !_devices.ContainsKey(id)).ToList();
            foreach (var id in staleIds)
            {
                if (_outputs.Remove(id, out var stale))
                    stale.Dispose();
            }

            foreach (var dev in _devices.Values)
            {
                if (dev.IsDefault || !dev.Enabled)
                {
                    if (_outputs.Remove(dev.Id, out var existing))
                        existing.Dispose();
                    continue;
                }

                if (!_outputs.TryGetValue(dev.Id, out var current))
                {
                    try
                    {
                        var mmDev = _enumerator.GetDevice(dev.Id);
                        var output = new SecondaryOutput(mmDev, _captureFormat, latencyMs);
                        output.SetVolume(dev.Muted ? 0f : dev.Volume / 100f);
                        _outputs[dev.Id] = output;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[GafelSound] SecondaryOutput init failed for {dev.Name}: {ex.Message}");
                    }
                }
                else
                {
                    current.SetVolume(dev.Muted ? 0f : dev.Volume / 100f);
                }
            }
        }
    }

    private void OnLoopbackDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!Running || e.BytesRecorded == 0) return;

        UpdateTelemetry(e.Buffer, e.BytesRecorded, _captureFormat);

        lock (_lock)
        {
            foreach (var output in _outputs.Values)
            {
                try
                {
                    output.AddSamples(e.Buffer, 0, e.BytesRecorded);
                }
                catch { }
            }
        }
    }

    private void UpdateTelemetry(byte[] buffer, int bytesRecorded, WaveFormat? fmt)
    {
        if (fmt == null || fmt.Encoding != WaveFormatEncoding.IeeeFloat || bytesRecorded < 4)
            return;

        int totalFloats = bytesRecorded / 4;
        int chunkSize = Math.Max(1, totalFloats / SpectrumBandCount);
        float maxPeak = 0f;

        lock (_bands)
        {
            for (int b = 0; b < SpectrumBandCount; b++)
            {
                int start = b * chunkSize;
                int end = Math.Min(totalFloats, start + chunkSize);
                if (start >= end)
                {
                    _bands[b] *= 0.78f;
                    continue;
                }

                float sumSq = 0f;
                int count = 0;
                for (int i = start; i < end; i++)
                {
                    float sample = BitConverter.ToSingle(buffer, i * 4);
                    float abs = MathF.Abs(sample);
                    if (abs > maxPeak) maxPeak = abs;
                    sumSq += sample * sample;
                    count++;
                }

                float rms = count > 0 ? MathF.Sqrt(sumSq / count) : 0f;
                float scaled = Math.Clamp(rms * 2.8f, 0f, 1f);
                // Fast attack, smooth decay
                _bands[b] = scaled > _bands[b]
                    ? _bands[b] * 0.25f + scaled * 0.75f
                    : _bands[b] * 0.76f + scaled * 0.24f;
            }

            float clampedPeak = Math.Clamp(maxPeak, 0f, 1f);
            _peakLevel = clampedPeak > _peakLevel
                ? clampedPeak
                : _peakLevel * 0.80f + clampedPeak * 0.20f;
            _lastAudioUtc = DateTime.UtcNow;
        }
    }

    public void SetDeviceVolume(string devId, int volume)
    {
        int vol = Math.Clamp(volume, 0, 100);
        lock (_lock)
        {
            if (!_devices.TryGetValue(devId, out var dev)) return;
            dev.Volume = vol;

            if (dev.IsDefault)
                SetWindowsDefaultVolume(vol / 100f, null);
            else if (_outputs.TryGetValue(devId, out var output))
                output.SetVolume(dev.Muted ? 0f : vol / 100f);
        }
        SaveConfig();
    }

    public void SetDeviceMute(string devId, bool muted)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(devId, out var dev)) return;
            dev.Muted = muted;

            if (dev.IsDefault)
                SetWindowsDefaultVolume(null, muted || !dev.Enabled);
            else if (_outputs.TryGetValue(devId, out var output))
                output.SetVolume(muted ? 0f : dev.Volume / 100f);
        }
        SaveConfig();
    }

    public void SetDeviceEnabled(string devId, bool enabled)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(devId, out var dev)) return;
            dev.Enabled = enabled;

            if (dev.IsDefault)
                SetWindowsDefaultVolume(null, !enabled || dev.Muted);
        }
        SyncSecondaryOutputs();
        SaveConfig();
    }

    private void SetWindowsDefaultVolume(float? scalar, bool? mute)
    {
        try
        {
            using var dev = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (scalar.HasValue) dev.AudioEndpointVolume.MasterVolumeLevelScalar = scalar.Value;
            if (mute.HasValue) dev.AudioEndpointVolume.Mute = mute.Value;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GafelSound] SetWindowsDefaultVolume failed: {ex.Message}");
        }
    }

    public List<AudioAppInfo> GetActiveAudioApps()
    {
        var apps = new List<AudioAppInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var dev = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = dev.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                try
                {
                    int pid = (int)s.GetProcessID;
                    if (pid <= 0) continue;

                    bool isActive = s.State == AudioSessionState.AudioSessionStateActive;
                    using var proc = Process.GetProcessById(pid);
                    var pname = proc.ProcessName;
                    if (string.IsNullOrEmpty(pname) || !seen.Add(pname)) continue;

                    var lower = pname.ToLowerInvariant();
                    string icon = (lower.Contains("chrome") || lower.Contains("msedge") || lower.Contains("firefox") || lower.Contains("brave")) ? "browser"
                                : (lower.Contains("spotify") || lower.Contains("music") || lower.Contains("vlc") || lower.Contains("wmplayer")) ? "music"
                                : (lower.Contains("discord") || lower.Contains("telegram") || lower.Contains("teams") || lower.Contains("zoom") || lower.Contains("steam")) ? "game"
                                : "app";

                    apps.Add(new AudioAppInfo
                    {
                        Pid = pid,
                        Name = char.ToUpper(pname[0]) + pname[1..],
                        Process = pname + ".exe",
                        Icon = icon,
                        IsActive = isActive,
                        Status = isActive ? "Playing · Active Session" : "Idle · Session Ready"
                    });
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GafelSound] GetActiveAudioApps failed: {ex.Message}");
        }

        return apps
            .OrderByDescending(a => a.IsActive)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void SetStartupRegistry(bool enable)
    {
        const string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string appName = "GafelSoundAudioManager";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
            if (key == null) return;
            if (enable && !string.IsNullOrEmpty(Environment.ProcessPath))
                key.SetValue(appName, $"\"{Environment.ProcessPath}\"");
            else
                key.DeleteValue(appName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GafelSound] SetStartupRegistry failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopEngine();
        _enumerator.Dispose();
    }

    private sealed class SecondaryOutput : IDisposable
    {
        private readonly MMDevice _device;
        private readonly BufferedWaveProvider _buffer;
        private readonly VolumeSampleProvider _volumeProvider;
        private readonly WasapiOut _wasapiOut;

        public SecondaryOutput(MMDevice device, WaveFormat captureFormat, int latencyMs)
        {
            _device = device;
            _buffer = new BufferedWaveProvider(captureFormat)
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromMilliseconds(Math.Max(200, latencyMs * 4))
            };

            ISampleProvider pipeline = _buffer.ToSampleProvider();

            WaveFormat? targetFormat = null;
            try { targetFormat = device.AudioClient.MixFormat; } catch { }

            if (targetFormat != null)
            {
                // Safely downmix multi-channel (>2ch) loopback/source audio to stereo before matching target
                if (pipeline.WaveFormat.Channels > 2 && targetFormat.Channels <= 2)
                {
                    var mux = new MultiplexingSampleProvider(new[] { pipeline }, 2);
                    mux.ConnectInputToOutput(0, 0);
                    mux.ConnectInputToOutput(1, 1);
                    pipeline = mux;
                }

                if (pipeline.WaveFormat.Channels == 2 && targetFormat.Channels == 1)
                    pipeline = new StereoToMonoSampleProvider(pipeline);
                else if (pipeline.WaveFormat.Channels == 1 && targetFormat.Channels == 2)
                    pipeline = new MonoToStereoSampleProvider(pipeline);

                if (pipeline.WaveFormat.SampleRate != targetFormat.SampleRate)
                    pipeline = new WdlResamplingSampleProvider(pipeline, targetFormat.SampleRate);
            }

            _volumeProvider = new VolumeSampleProvider(pipeline) { Volume = 0.75f };

            _wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, true, latencyMs);
            _wasapiOut.Init(_volumeProvider);
            _wasapiOut.Play();
        }

        public void AddSamples(byte[] data, int offset, int count) => _buffer.AddSamples(data, offset, count);
        public void SetVolume(float volume) => _volumeProvider.Volume = Math.Clamp(volume, 0f, 1f);

        public void Dispose()
        {
            try { _wasapiOut.Stop(); } catch { }
            _wasapiOut.Dispose();
            _device.Dispose();
        }
    }
}
