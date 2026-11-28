using System;
using System.ComponentModel;
using Microsoft.Graphics.Canvas;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Novatune.App.ViewModels;
using Windows.UI;

namespace Novatune.App.Visualizer;

public enum VizStyle
{
    Bars,
    Circular,
    Waveform,
}

/// <summary>
/// Real-time visualizer: draws spectrum frames from the shared AudioCaptureService.
/// Runs only while IsPlaying and loaded; capture/analysis pause with the window.
/// </summary>
public sealed partial class VisualizerControl : UserControl
{
    // color ramps with audio intensity (deep violet -> cyan)
    private static readonly Color ColorLow = Color.FromArgb(255, 0x5B, 0x21, 0xB6);
    private static readonly Color ColorHigh = Color.FromArgb(255, 0x22, 0xD3, 0xEE);

    private const float DisplayFall = 0.012f;       // bar fall per rendered frame
    private const float BarsHeightRatio = 0.85f;

    private readonly MediaViewModel _vm;
    private readonly AudioCaptureService _capture;
    private readonly SpectrumAnalyzer _analyzer = new();
    private readonly float[] _display = new float[SpectrumAnalyzer.BandCount];
    private VizStyle _style = VizStyle.Bars;
    private bool _playing;
    private bool _renderSubscribed;

    public VisualizerControl()
    {
        InitializeComponent();
        _vm = App.Current.Services.GetService<MediaViewModel>()!;
        _capture = App.Current.Services.GetService<AudioCaptureService>()!;
        _capture.MonoChunkAvailable += _analyzer.Push;
        _vm.PropertyChanged += VmPropertyChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _playing = _vm.IsPlaying;   // music may already be playing when we arrive
        UpdateCapture();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _capture.MonoChunkAvailable -= _analyzer.Push;
        _capture.SetRequested(false);
        UnsubscribeRendering();
        Array.Clear(_display);
    }

    private void VmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MediaViewModel.IsPlaying)) return;
        _playing = _vm.IsPlaying;
        UpdateCapture();
    }

    private void UpdateCapture()
    {
        bool want = _playing && IsLoaded;
        _capture.SetRequested(want);
        if (want && !_renderSubscribed)
        {
            CompositionTarget.Rendering += OnRendering;
            _renderSubscribed = true;
        }
        Canvas.Invalidate();
    }

    private void OnRendering(object? sender, object e)
    {
        Canvas.Invalidate();
        // music stopped: keep rendering while the bars fall, then stop the loop
        if (!_playing && IsDisplayIdle())
            UnsubscribeRendering();
    }

    private bool IsDisplayIdle()
    {
        foreach (float v in _display)
            if (v > 0.005f) return false;
        return true;
    }

    private void UnsubscribeRendering()
    {
        if (!_renderSubscribed) return;
        CompositionTarget.Rendering -= OnRendering;
        _renderSubscribed = false;
    }

    private void Canvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var frame = _analyzer.Latest;
        float w = (float)sender.ActualWidth, h = (float)sender.ActualHeight;
        if (w < 1f || h < 1f) return;

        for (int i = 0; i < SpectrumAnalyzer.BandCount; i++)
        {
            float target = _playing ? frame.Bands[i] : 0f;
            _display[i] = target > _display[i] ? target : MathF.Max(0f, _display[i] - DisplayFall);
        }

        switch (_style)
        {
            case VizStyle.Circular:
                DrawCircular(args.DrawingSession, w, h, frame);
                break;
            case VizStyle.Waveform:
                DrawWaveform(args.DrawingSession, w, h, frame);
                break;
            default:
                DrawBars(args.DrawingSession, w, h);
                break;
        }
    }

    private void DrawBars(CanvasDrawingSession session, float w, float h)
    {
        float slot = w / SpectrumAnalyzer.BandCount;
        float barWidth = slot * 0.66f;
        float usableHeight = h * BarsHeightRatio;
        for (int i = 0; i < SpectrumAnalyzer.BandCount; i++)
        {
            float v = _display[i];
            if (v <= 0.004f) continue;
            float barHeight = MathF.Max(2f, v * usableHeight);
            float x = i * slot + (slot - barWidth) / 2f;
            session.FillRectangle(x, h - barHeight, barWidth, barHeight, LerpColor(v));
        }
    }

    private void DrawCircular(CanvasDrawingSession session, float w, float h, SpectrumAnalyzer.Frame frame)
    {
        float cx = w / 2f, cy = h / 2f;
        float minDim = MathF.Min(w, h);
        float radius = minDim * (0.20f + frame.Beat * 0.03f);
        float maxLen = minDim * 0.24f;
        float step = 2f * MathF.PI / SpectrumAnalyzer.BandCount;
        for (int i = 0; i < SpectrumAnalyzer.BandCount; i++)
        {
            float v = _display[i];
            float len = 3f + v * maxLen;
            float angle = i * step - MathF.PI / 2f;
            float dirX = MathF.Cos(angle), dirY = MathF.Sin(angle);
            session.DrawLine(
                cx + dirX * radius, cy + dirY * radius,
                cx + dirX * (radius + len), cy + dirY * (radius + len),
                LerpColor(v), 3f);
        }
    }

    private void DrawWaveform(CanvasDrawingSession session, float w, float h, SpectrumAnalyzer.Frame frame)
    {
        float mid = h / 2f, amplitude = h * 0.35f;
        var wave = frame.Wave;
        float stepX = w / (SpectrumAnalyzer.WavePoints - 1);
        float px = 0f, py = mid - wave[0] * amplitude;
        for (int k = 1; k < SpectrumAnalyzer.WavePoints; k++)
        {
            float x = k * stepX, y = mid - wave[k] * amplitude;
            session.DrawLine(px, py, x, y, LerpColor(MathF.Min(1f, MathF.Abs(wave[k]) * 2f)), 2f);
            px = x;
            py = y;
        }
    }

    private static Color LerpColor(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            255,
            (byte)(ColorLow.R + (ColorHigh.R - ColorLow.R) * t),
            (byte)(ColorLow.G + (ColorHigh.G - ColorLow.G) * t),
            (byte)(ColorLow.B + (ColorHigh.B - ColorLow.B) * t));
    }

    private void Style_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string tag && Enum.TryParse(tag, out VizStyle style))
        {
            _style = style;
            Canvas.Invalidate();
        }
    }
}
