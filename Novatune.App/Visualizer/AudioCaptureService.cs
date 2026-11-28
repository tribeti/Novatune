using System;
using System.Diagnostics;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Windows.Media.Devices;

namespace Novatune.App.Visualizer;

/// <summary>
/// Captures WASAPI loopback audio and downmixes it to mono floats.
/// Runs only when the visualizer wants audio (IsPlaying) and the window is visible.
/// MonoChunkAvailable fires on a NAudio worker thread: subscribers must inspect the
/// buffer synchronously and never touch UI from there.
/// </summary>
public sealed class AudioCaptureService
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly object _gate = new();
    private WasapiLoopbackCapture? _capture;
    private string? _activeDeviceId;
    private string? _deviceId;              // null = follow the system default render device
    private float[] _scratch = [];          // reused mono buffer between events
    private bool _requested;                // visualizer is playing + loaded
    private bool _windowVisible = true;

    /// <summary>(mono floats, frame count, sample rate) - the buffer is reused, do not retain it.</summary>
    public event Action<float[], int, int>? MonoChunkAvailable;

    public AudioCaptureService()
    {
        MediaDevice.DefaultAudioRenderDeviceChanged += OnSystemDefaultChanged;
    }

    private void OnSystemDefaultChanged(object sender, DefaultAudioRenderDeviceChangedEventArgs args)
    {
        if (args.Role != AudioDeviceRole.Default) return;
        bool restart;
        lock (_gate) restart = _deviceId is null && args.Id != _activeDeviceId;
        if (restart && IsWanted())
            RestartAfterDelay(300);
    }

    public void SetRequested(bool requested)
    {
        bool start;
        lock (_gate)
        {
            _requested = requested;
            start = requested && _windowVisible;
        }
        if (start) StartCapture(); else StopCapture();
    }

    public void SetWindowVisible(bool visible)
    {
        bool start;
        lock (_gate)
        {
            _windowVisible = visible;
            start = _requested && visible;
        }
        if (start) StartCapture(); else StopCapture();
    }

    /// <summary>null = follow the system default render device.</summary>
    public void SetDevice(string? deviceId)
    {
        bool changed;
        lock (_gate)
        {
            changed = deviceId != _deviceId;
            _deviceId = deviceId;
        }
        if (changed && IsWanted())
            RestartAfterDelay(300);
    }

    private bool IsWanted()
    {
        lock (_gate) return _requested && _windowVisible;
    }

    private void StartCapture()
    {
        WasapiLoopbackCapture capture;
        try
        {
            string? deviceId;
            lock (_gate)
            {
                if (_capture is not null) return;   // already capturing, or stopping (RecordingStopped retries)
                deviceId = _deviceId;
            }

            MMDevice device = deviceId is null
                ? _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : _enumerator.GetDevice(deviceId);

            capture = new WasapiLoopbackCapture(device);
            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;

            lock (_gate)
            {
                _capture = capture;
                _activeDeviceId = device.ID;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Visualizer capture init failed: {ex.Message}");
            return;
        }

        try
        {
            capture.StartRecording();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Visualizer capture start failed: {ex.Message}");
            lock (_gate)
            {
                if (ReferenceEquals(_capture, capture)) _capture = null;
            }
            capture.Dispose();
        }
    }

    private void StopCapture()
    {
        WasapiLoopbackCapture? capture;
        lock (_gate) capture = _capture;
        if (capture is null) return;

        // StopRecording is async (flag + thread join); do it off the UI thread.
        Task.Run(() =>
        {
            try { capture.StopRecording(); }
            catch (Exception ex) { Debug.WriteLine($"Visualizer capture stop failed: {ex.Message}"); }
        });
    }

    private void RestartAfterDelay(int delayMs)
    {
        StopCapture();
        _ = Task.Delay(delayMs).ContinueWith(_ =>
        {
            if (IsWanted()) StartCapture();
        });
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        var handler = MonoChunkAvailable;
        if (handler is null) return;

        var capture = (WasapiLoopbackCapture)sender!;
        var wf = capture.WaveFormat;
        if (wf.Encoding != WaveFormatEncoding.IeeeFloat) return;    // mix format is float; guard anyway

        int channels = wf.Channels;
        int frames = e.BytesRecorded / (4 * channels);
        if (frames <= 0) return;

        float[] mono;
        lock (_gate)
        {
            if (_scratch.Length < frames) _scratch = new float[frames];
            mono = _scratch;
        }

        var buffer = new WaveBuffer(e.Buffer);                      // overlays bytes as floats, no copy
        for (int f = 0; f < frames; f++)
        {
            float sum = 0f;
            int baseIndex = f * channels;
            for (int c = 0; c < channels; c++) sum += buffer.FloatBuffer[baseIndex + c];
            mono[f] = sum / channels;
        }

        handler(mono, frames, wf.SampleRate);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        WasapiLoopbackCapture? capture;
        lock (_gate)
        {
            capture = _capture;
            _capture = null;
        }
        if (capture is not null)
            Task.Run(capture.Dispose);

        if (e.Exception is not null)
            Debug.WriteLine($"Visualizer capture stopped: {e.Exception.Message}");

        if (!IsWanted()) return;
        if (e.Exception is not null)
            RestartAfterDelay(500);     // device invalidated etc. - retry on a fresh device
        else
            StartCapture();             // our start was skipped while the previous capture was stopping
    }

}
