using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Novatune.App.ViewModels;
using System;
using System.ComponentModel;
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
    private static readonly Color FallbackLow = Color.FromArgb(255, 0x5B, 0x21, 0xB6);
    private static readonly Color FallbackHigh = Color.FromArgb(255, 0x22, 0xD3, 0xEE);

    private const float DisplayFall = 0.012f;
    private const float BarsHeightRatio = 0.85f;

    private readonly MediaViewModel _vm;
    private readonly AudioCaptureService _capture;
    private readonly SpectrumAnalyzer _analyzer = new();
    private readonly float[] _display = new float[SpectrumAnalyzer.BandCount];
    private VizStyle _style = VizStyle.Bars;
    private bool _playing;
    private bool _renderSubscribed;
    private Color _colorLow = FallbackLow;
    private Color _colorHigh = FallbackHigh;

    public VisualizerControl()
    {
        InitializeComponent();
        _vm = App.Current.Services.GetService<MediaViewModel>()!;
        _capture = App.Current.Services.GetService<AudioCaptureService>()!;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _capture.MonoChunkAvailable -= _analyzer.Push;
        _capture.MonoChunkAvailable += _analyzer.Push;
        _vm.PropertyChanged -= VmPropertyChanged;
        _vm.PropertyChanged += VmPropertyChanged;
        RefreshPalette();
        ActualThemeChanged -= OnActualThemeChanged;
        ActualThemeChanged += OnActualThemeChanged;
        _playing = _vm.IsPlaying;
        UpdateCapture();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _capture.MonoChunkAvailable -= _analyzer.Push;
        _vm.PropertyChanged -= VmPropertyChanged;
        ActualThemeChanged -= OnActualThemeChanged;
        _capture.SetRequested(false);
        UnsubscribeRendering();
        Array.Clear(_display);
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) => RefreshPalette();

    private void RefreshPalette()
    {
        bool light = ActualTheme == ElementTheme.Light;
        _colorLow = ReadThemeColor(light ? "VizColorLowLight" : "VizColorLow") ?? FallbackLow;
        _colorHigh = ReadThemeColor(light ? "VizColorHighLight" : "VizColorHigh") ?? FallbackHigh;
    }

    private static Color? ReadThemeColor(string key) => App.Current.Resources.TryGetValue(key, out var value) && value is Color c ? c : null;

    private void VmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MediaViewModel.IsPlaying))
            return;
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
        if (!_playing && IsDisplayIdle())
            UnsubscribeRendering();
    }

    private bool IsDisplayIdle()
    {
        foreach (float v in _display)
            if (v > 0.005f)
                return false;
        return true;
    }

    private void UnsubscribeRendering()
    {
        if (!_renderSubscribed)
            return;
        CompositionTarget.Rendering -= OnRendering;
        _renderSubscribed = false;
    }

    private void Canvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var frame = _analyzer.Latest;
        float w = (float) sender.ActualWidth, h = (float) sender.ActualHeight;
        if (w < 1f || h < 1f)
            return;

        float level = 0f;
        for (int i = 0; i < SpectrumAnalyzer.BandCount; i++)
        {
            float target = _playing ? frame.Bands[i] : 0f;
            _display[i] = target > _display[i] ? target : MathF.Max(0f, _display[i] - DisplayFall);
            if (_display[i] > level)
                level = _display[i];
        }

        switch (_style)
        {
            case VizStyle.Circular:
                DrawCircular(args.DrawingSession, w, h, frame);
                break;
            case VizStyle.Waveform:
                DrawWaveform(args.DrawingSession, w, h, frame, level);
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
            if (v <= 0.004f)
                continue;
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

    private void DrawWaveform(CanvasDrawingSession session, float w, float h, SpectrumAnalyzer.Frame frame, float level)
    {
        float mid = h / 2f, amplitude = h * 0.35f * level;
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

    private Color LerpColor(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            255,
            (byte) (_colorLow.R + (_colorHigh.R - _colorLow.R) * t),
            (byte) (_colorLow.G + (_colorHigh.G - _colorLow.G) * t),
            (byte) (_colorLow.B + (_colorHigh.B - _colorLow.B) * t));
    }

    private void Style_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse(tag, out VizStyle style))
        {
            _style = style;
            Canvas.Invalidate();
        }
    }
}
