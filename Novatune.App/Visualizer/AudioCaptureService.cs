using NAudio.CoreAudioApi;
using NAudio.Wave;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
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
    private const int InitialRetryDelayMs = 300;
    private const int MaxRetryDelayMs = 8000;

    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly Lock _gate = new();
    private WasapiRecorder? _capture;
    private MMDevice? _device;
    private bool _starting;
    private int _generation;
    private CancellationTokenSource? _retryCts;
    private int _retryDelayMs = InitialRetryDelayMs;
    private string? _activeDeviceId;
    private string? _deviceId;
    private float[] _scratch = [];
    private bool _requested;
    private bool _windowVisible = true;

    /// <summary>(mono floats, frame count, sample rate) - the buffer is reused, do not retain it.</summary>
    public event Action<float[], int, int>? MonoChunkAvailable;

    public AudioCaptureService()
    {
        MediaDevice.DefaultAudioRenderDeviceChanged += OnSystemDefaultChanged;
    }

    private void OnSystemDefaultChanged(object sender, DefaultAudioRenderDeviceChangedEventArgs args)
    {
        if (args.Role != AudioDeviceRole.Default)
            return;
        bool restart;
        lock (_gate)
        {
            restart = _deviceId is null && args.Id != _activeDeviceId;
            if (restart)
                _generation++;
        }
        if (restart && IsWanted())
            RestartAfterDelay(InitialRetryDelayMs);
    }

    public void SetRequested(bool requested)
    {
        bool start;
        lock (_gate)
        {
            _requested = requested;
            start = requested && _windowVisible;
        }
        if (start)
            StartCapture();
        else
            StopCapture();
    }

    public void SetWindowVisible(bool visible)
    {
        bool start;
        lock (_gate)
        {
            _windowVisible = visible;
            start = _requested && visible;
        }
        if (start)
            StartCapture();
        else
            StopCapture();
    }

    /// <summary>null = follow the system default render device.</summary>
    public void SetDevice(string? deviceId)
    {
        bool changed;
        lock (_gate)
        {
            changed = deviceId != _deviceId;
            _deviceId = deviceId;
            if (changed)
                _generation++;
        }
        if (changed && IsWanted())
            RestartAfterDelay(InitialRetryDelayMs);
    }

    /// <summary>
    /// Maps a WinRT DeviceInformation.Id (a device-interface path) to the IMMDevice endpoint
    /// ID string MMDeviceEnumerator.GetDevice expects. Endpoint IDs are opaque, so match by
    /// equality or containment against the enumerated render endpoints.
    /// </summary>
    public string? ResolveEndpointId(string deviceInformationId)
    {
        try
        {
            using var endpoints = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var endpoint in endpoints)
            {
                string id;
                try
                { id = endpoint.ID; }
                finally { endpoint.Dispose(); }
                if (string.Equals(id, deviceInformationId, StringComparison.OrdinalIgnoreCase) ||
                    deviceInformationId.Contains(id, StringComparison.OrdinalIgnoreCase))
                    return id;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Visualizer endpoint resolution failed: {ex.Message}");
        }
        return null;
    }

    private bool IsWanted()
    {
        lock (_gate)
            return _requested && _windowVisible;
    }

    private void StartCapture()
    {
        string? deviceId;
        int generation;
        lock (_gate)
        {
            if (_capture is not null || _starting)
                return;
            if (!(_requested && _windowVisible))
                return;
            _starting = true;
            deviceId = _deviceId;
            generation = _generation;
        }

        MMDevice? device = null;
        WasapiRecorder? capture = null;
        try
        {
            device = deviceId is null
                ? _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : _enumerator.GetDevice(deviceId);

            capture = new WasapiRecorderBuilder()
                .WithLoopbackCapture()
                .WithDevice(device)
                .Build();
            capture.DataAvailable += (buffer, _, _, _) => OnDataAvailable(capture.WaveFormat, buffer);
            capture.RecordingStopped += OnRecordingStopped;

            bool stale;
            lock (_gate)
            {
                // _generation bumps on every accepted device change
                stale = _generation != generation;
                if (stale)
                    _starting = false;
                else
                {
                    _capture = capture;
                    _device = device;
                    _activeDeviceId = device.ID;
                    _starting = false;
                }
            }
            if (stale)
            {
                capture.RecordingStopped -= OnRecordingStopped;
                capture.Dispose();
                device.Dispose();
                ScheduleRetry(InitialRetryDelayMs);
                return;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Visualizer capture init failed: {ex.Message}");
            lock (_gate)
                _starting = false;
            device?.Dispose();
            ScheduleRetryWithBackoff();
            return;
        }

        try
        {
            if (!IsWanted())
            {
                Untrack(capture);
                Task.Run(() => { capture.Dispose(); device.Dispose(); });
                if (IsWanted())
                    StartCapture();
                return;
            }
            capture.StartRecording();
            bool stale;
            lock (_gate)
            {
                _retryDelayMs = InitialRetryDelayMs;
                stale = _generation != generation;
            }
            if (!IsWanted())
                StopCapture();
            else if (stale)
                RestartAfterDelay(InitialRetryDelayMs);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Visualizer capture start failed: {ex.Message}");
            Untrack(capture);
            Task.Run(() => { capture.Dispose(); device.Dispose(); });
            ScheduleRetryWithBackoff();
        }
    }

    private void Untrack(WasapiRecorder capture)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_capture, capture))
            {
                _capture = null;
                _device = null;
            }
        }
    }

    private void StopCapture()
    {
        CancelPendingRetry();
        WasapiRecorder? capture;
        lock (_gate)
            capture = _capture;
        if (capture is null)
            return;

        Task.Run(() =>
        {
            try
            { capture.StopRecording(); }
            catch (Exception ex) { Debug.WriteLine($"Visualizer capture stop failed: {ex.Message}"); }
        });
    }

    private void RestartAfterDelay(int delayMs)
    {
        StopCapture();
        ScheduleRetry(delayMs);
    }

    private void ScheduleRetryWithBackoff()
    {
        int delayMs;
        lock (_gate)
        {
            _retryDelayMs = Math.Min(_retryDelayMs * 2, MaxRetryDelayMs);
            delayMs = _retryDelayMs;
        }
        ScheduleRetry(delayMs);
    }

    private void ScheduleRetry(int delayMs)
    {
        CancelPendingRetry();
        var cts = new CancellationTokenSource();
        lock (_gate)
            _retryCts = cts;
        _ = Task.Run(async () =>
        {
            try
            { await Task.Delay(delayMs, cts.Token); }
            // a disposed cts from a racing CancelPendingRetry must not kill the pending recovery
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            if (IsWanted())
                StartCapture();
        });
    }

    private void CancelPendingRetry()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        { cts = _retryCts; _retryCts = null; }
        if (cts is null)
            return;
        cts.Cancel();
        cts.Dispose();
    }

    private void OnDataAvailable(WaveFormat wf, ReadOnlySpan<byte> buffer)
    {
        var handler = MonoChunkAvailable;
        if (handler is null)
            return;

        bool isFloat32 =
            wf.Encoding == WaveFormatEncoding.IeeeFloat && wf.BitsPerSample == 32
            || wf.Encoding == WaveFormatEncoding.Extensible
                && wf is WaveFormatExtensible ext
                && ext.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT
                && wf.BitsPerSample == 32;
        if (!isFloat32)
            return;

        int channels = wf.Channels;
        int frames = buffer.Length / (4 * channels);
        if (frames <= 0)
            return;

        float[] mono;
        lock (_gate)
        {
            if (_scratch.Length < frames)
                _scratch = new float[frames];
            mono = _scratch;
        }

        var samples = MemoryMarshal.Cast<byte, float>(buffer);
        for (int f = 0; f < frames; f++)
        {
            float sum = 0f;
            int baseIndex = f * channels;
            for (int c = 0; c < channels; c++)
                sum += samples[baseIndex + c];
            mono[f] = sum / channels;
        }

        handler(mono, frames, wf.SampleRate);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        var capture = (WasapiRecorder) sender!;
        MMDevice? device = null;
        lock (_gate)
        {
            if (ReferenceEquals(_capture, capture))
            {
                _capture = null;
                device = _device;
                _device = null;
            }
        }
        Task.Run(() =>
        {
            capture.Dispose();
            device?.Dispose();
        });

        if (e.Exception is not null)
            Debug.WriteLine($"Visualizer capture stopped: {e.Exception.Message}");

        if (!IsWanted())
            return;
        if (e.Exception is not null)
            RestartAfterDelay(500);
        else
            StartCapture();
    }

}
