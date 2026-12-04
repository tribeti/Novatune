using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Novatune.App.ViewModels;
using System;
using System.ComponentModel;
using System.Diagnostics;
using Windows.UI;

namespace Novatune.App.Visualizer;

public enum VizStyle
{
    Bars,
    Circular,
    Waveform,
    None,
}

/// <summary>
/// Real-time visualizer: draws spectrum frames from the shared AudioCaptureService.
/// </summary>
public sealed partial class VisualizerControl : UserControl
{
    private static readonly Color FallbackLow = Color.FromArgb(255, 0x5B, 0x21, 0xB6);
    private static readonly Color FallbackHigh = Color.FromArgb(255, 0x22, 0xD3, 0xEE);
    private static readonly CanvasStrokeStyle RoundStroke = new() { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round };

    private const float DisplayFall = 0.012f;
    private const float PeakFall = 0.007f;
    private const float RotationStep = 0.003f;

    private readonly MediaViewModel _vm;
    private readonly AudioCaptureService _capture;
    private readonly SpectrumAnalyzer _analyzer = new();
    private readonly float[] _display = new float[SpectrumAnalyzer.BandCount];
    private readonly float[] _peaks = new float[SpectrumAnalyzer.BandCount];
    private float _rotation;
    private float _frameScale = 1f;
    private long _lastDrawTs;
    private VizStyle _style = VizStyle.Bars;
    private bool _playing;
    private bool _renderSubscribed;
    private Color _colorLow = FallbackLow;
    private Color _colorHigh = FallbackHigh;

    private bool Running => _playing && _style != VizStyle.None;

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
        Canvas.Draw -= Canvas_Draw;
        Canvas.Draw += Canvas_Draw;
        _capture.MonoChunkAvailable -= _analyzer.Push;
        _capture.MonoChunkAvailable += _analyzer.Push;
        _capture.WindowVisibleChanged -= OnWindowVisibleChanged;
        _capture.WindowVisibleChanged += OnWindowVisibleChanged;
        _vm.PropertyChanged -= VmPropertyChanged;
        _vm.PropertyChanged += VmPropertyChanged;
        ActualThemeChanged -= OnActualThemeChanged;
        ActualThemeChanged += OnActualThemeChanged;
        RefreshPalette();
        _playing = _vm.IsPlaying;
        UpdateCapture();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _capture.MonoChunkAvailable -= _analyzer.Push;
        _capture.WindowVisibleChanged -= OnWindowVisibleChanged;
        _vm.PropertyChanged -= VmPropertyChanged;
        ActualThemeChanged -= OnActualThemeChanged;
        Canvas.Draw -= Canvas_Draw;
        _capture.SetRequested(false);
        UnsubscribeRendering();
        Array.Clear(_display);
        Array.Clear(_peaks);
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
        bool want = Running && IsLoaded;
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
        if (!_capture.WindowVisible)
        {
            UnsubscribeRendering();
            return;
        }
        if (!Running && IsDisplayIdle())
            UnsubscribeRendering();
    }

    private void OnWindowVisibleChanged(bool visible)
    {
        if (visible)
            UpdateCapture();
        else
            UnsubscribeRendering();
    }

    private bool IsDisplayIdle()
    {
        foreach (float v in _display)
            if (v > 0.005f)
                return false;
        foreach (float v in _peaks)
            if (v > 0.004f)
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
        float w = (float) sender.ActualWidth, h = (float) sender.ActualHeight;
        if (w < 1f || h < 1f)
            return;

        long ts = Stopwatch.GetTimestamp();
        _frameScale = _lastDrawTs == 0 ? 1f : (float) Math.Clamp(Stopwatch.GetElapsedTime(_lastDrawTs, ts).TotalSeconds * 60.0, 0.0, 4.0);
        _lastDrawTs = ts;

        var frame = _analyzer.Latest;
        float fall = DisplayFall * _frameScale, level = 0f;
        bool running = Running;
        for (int i = 0; i < SpectrumAnalyzer.BandCount; i++)
        {
            float target = running ? frame.Bands[i] : 0f;
            _display[i] = target > _display[i] ? target : MathF.Max(0f, _display[i] - fall);
            if (_display[i] > level)
                level = _display[i];
        }

        switch (_style)
        {
            case VizStyle.None:
                break;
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
        float baseline = h * 0.8f;
        float radius = MathF.Min(barWidth / 2f, 4f);
        float peakFall = PeakFall * _frameScale;
        for (int i = 0; i < SpectrumAnalyzer.BandCount; i++)
        {
            float v = _display[i];
            _peaks[i] = v > _peaks[i] ? v : MathF.Max(0f, _peaks[i] - peakFall);
            if (v <= 0.004f && _peaks[i] <= 0.004f)
                continue;
            float barHeight = MathF.Max(2f, v * baseline);
            float x = i * slot + (slot - barWidth) / 2f;
            var c = LerpColor(v);
            session.FillRoundedRectangle(x, baseline - barHeight, barWidth, barHeight, radius, radius, c);
            float refl = MathF.Min(barHeight * 0.30f, h - baseline);
            session.FillRoundedRectangle(x, baseline, barWidth, refl, radius, radius, WithAlpha(c, 60));
            if (_peaks[i] > 0.004f)
            {
                float capY = baseline - MathF.Max(2f, _peaks[i] * baseline) - 3f;
                session.FillRectangle(x, capY, barWidth, 2f, _colorHigh);
            }
        }
    }

    private void DrawCircular(CanvasDrawingSession session, float w, float h, SpectrumAnalyzer.Frame frame)
    {
        float cx = w / 2f, cy = h / 2f;
        float minDim = MathF.Min(w, h);
        _rotation += RotationStep * _frameScale;
        float inner = minDim * (0.16f + frame.Beat * 0.015f);
        float maxLen = minDim * 0.26f;
        float step = 2f * MathF.PI / SpectrumAnalyzer.BandCount;
        float thickness = MathF.Max(2f, minDim * 0.014f);
        float peakFall = PeakFall * _frameScale;
        session.DrawEllipse(cx, cy, inner, inner, WithAlpha(LerpColor(0.5f), 110), 1f);
        for (int i = 0; i < SpectrumAnalyzer.BandCount; i++)
        {
            float v = _display[i];
            _peaks[i] = v > _peaks[i] ? v : MathF.Max(0f, _peaks[i] - peakFall);
            float len = MathF.Max(2f, v * maxLen);
            float angle = i * step + _rotation - MathF.PI / 2f;
            float dx = MathF.Cos(angle), dy = MathF.Sin(angle);
            float x0 = cx + dx * inner, y0 = cy + dy * inner;
            float x1 = cx + dx * (inner + len), y1 = cy + dy * (inner + len);
            var c = LerpColor(v);
            session.DrawLine(x0, y0, x1, y1, WithAlpha(c, 55), thickness * 2.6f, RoundStroke);
            session.DrawLine(x0, y0, x1, y1, c, thickness, RoundStroke);
            if (_peaks[i] > 0.004f)
            {
                float pr = inner + MathF.Max(3f, _peaks[i] * maxLen) + thickness;
                session.FillCircle(cx + dx * pr, cy + dy * pr, thickness * 0.5f, _colorHigh);
            }
        }
    }

    private void DrawWaveform(CanvasDrawingSession session, float w, float h, SpectrumAnalyzer.Frame frame, float level)
    {
        float mid = h / 2f;
        float amplitude = h * (_playing ? 0.08f + 0.30f * level : 0f);
        if (amplitude < 0.5f)
        {
            session.DrawLine(0f, mid, w, mid, WithAlpha(LerpColor(0f), 70), 1f);
            return;
        }
        var wave = frame.Wave;
        float stepX = w / (SpectrumAnalyzer.WavePoints - 1);
        using var pb = new CanvasPathBuilder(session);
        pb.BeginFigure(0f, mid - wave[0] * amplitude);
        for (int k = 1; k < SpectrumAnalyzer.WavePoints; k++)
            pb.AddLine(k * stepX, mid - wave[k] * amplitude);
        for (int k = SpectrumAnalyzer.WavePoints - 1; k >= 0; k--)
            pb.AddLine(k * stepX, mid + wave[k] * amplitude);
        pb.EndFigure(CanvasFigureLoop.Closed);
        using var geo = CanvasGeometry.CreatePath(pb);
        var c = LerpColor(Math.Clamp(level * 1.4f, 0f, 1f));
        session.FillGeometry(geo, WithAlpha(c, 35));
        session.DrawGeometry(geo, WithAlpha(c, 45), 6f);
        session.DrawGeometry(geo, c, 2f);
        session.DrawLine(0f, mid, w, mid, WithAlpha(c, 70), 1f);
    }

    private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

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
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse(tag, out VizStyle style))
            return;
        _style = style;
        Array.Clear(_peaks);
        UpdateCapture();
    }
}