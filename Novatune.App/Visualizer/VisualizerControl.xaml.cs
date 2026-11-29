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
using System.Numerics;
using Windows.UI;

namespace Novatune.App.Visualizer;

public enum VizStyle
{
    Bars,
    Circular,
    Waveform,
    RadialBlob,
}

/// <summary>
/// Real-time visualizer: draws spectrum frames from the shared AudioCaptureService.
/// Runs only while IsPlaying and loaded; capture/analysis pause with the window.
/// </summary>
public sealed partial class VisualizerControl : UserControl
{
    private static readonly Color FallbackLow = Color.FromArgb(255, 0x5B, 0x21, 0xB6);
    private static readonly Color FallbackHigh = Color.FromArgb(255, 0x22, 0xD3, 0xEE);
    private static readonly CanvasStrokeStyle RoundStroke = new() { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round };

    private const float DisplayFall = 0.012f;
    private const float PeakFall = 0.007f;

    private readonly MediaViewModel _vm;
    private readonly AudioCaptureService _capture;
    private readonly SpectrumAnalyzer _analyzer = new();
    private readonly float[] _display = new float[SpectrumAnalyzer.BandCount];
    private readonly float[] _peaks = new float[SpectrumAnalyzer.BandCount];
    private float _rotation;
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
        ResetStyleState();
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
            case VizStyle.RadialBlob:
                DrawRadialBlob(args.DrawingSession, w, h, frame);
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
        for (int i = 0; i < SpectrumAnalyzer.BandCount; i++)
        {
            float v = _display[i];
            _peaks[i] = v > _peaks[i] ? v : MathF.Max(0f, _peaks[i] - PeakFall);
            if (v <= 0.004f && _peaks[i] <= 0.004f)
                continue;
            float barHeight = MathF.Max(2f, v * baseline);
            float x = i * slot + (slot - barWidth) / 2f;
            session.FillRoundedRectangle(x, baseline - barHeight, barWidth, barHeight, radius, radius, LerpColor(v));
            float refl = MathF.Min(barHeight * 0.30f, h - baseline);
            session.FillRoundedRectangle(x, baseline, barWidth, refl, radius, radius, WithAlpha(LerpColor(v), 60));
            if (_peaks[i] > 0.004f)
            {
                float capY = baseline - MathF.Max(2f, _peaks[i] * baseline) - 3f;
                session.FillRectangle(x, capY, barWidth, 2f, LerpColor(1f));
            }
        }
    }

    private void DrawCircular(CanvasDrawingSession session, float w, float h, SpectrumAnalyzer.Frame frame)
    {
        float cx = w / 2f, cy = h / 2f;
        float minDim = MathF.Min(w, h);
        float beat = frame.Beat;
        _rotation += 0.003f;
        float inner = minDim * (0.16f + beat * 0.015f);
        float maxLen = minDim * 0.26f;
        float step = 2f * MathF.PI / SpectrumAnalyzer.BandCount;
        float thickness = MathF.Max(2f, minDim * 0.014f);
        session.DrawEllipse(cx, cy, inner, inner, WithAlpha(LerpColor(0.5f), 110), 1f);
        for (int i = 0; i < SpectrumAnalyzer.BandCount; i++)
        {
            float v = _display[i];
            _peaks[i] = v > _peaks[i] ? v : MathF.Max(0f, _peaks[i] - PeakFall);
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
                session.FillCircle(cx + dx * pr, cy + dy * pr, thickness * 0.5f, LerpColor(1f));
            }
        }
    }

    private void DrawWaveform(CanvasDrawingSession session, float w, float h, SpectrumAnalyzer.Frame frame, float level)
    {
        float mid = h / 2f;
        // amplitude floor keeps the ribbon alive when quiet
        float amplitude = h * (0.08f + 0.30f * level);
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

    private void DrawRadialBlob(CanvasDrawingSession session, float w, float h, SpectrumAnalyzer.Frame frame)
    {
        float cx = w / 2f, cy = h / 2f;
        float minDim = MathF.Min(w, h);
        float beat = frame.Beat;
        _rotation += 0.002f;
        // mirrored bands keep the blob symmetric and seamless around the circle
        int n = SpectrumAnalyzer.BandCount * 2;
        float step = 2f * MathF.PI / n;
        float baseR = minDim * (0.22f + beat * 0.015f);
        float amp = minDim * 0.13f;

        var pts = new Vector2[n];
        float level = 0f;
        for (int k = 0; k < n; k++)
        {
            float v = _display[k < SpectrumAnalyzer.BandCount ? k : n - 1 - k];
            level += v;
            float r = baseR + v * amp;
            float angle = k * step + _rotation;
            pts[k] = new Vector2(cx + MathF.Cos(angle) * r, cy + MathF.Sin(angle) * r);
        }
        level = Math.Clamp(level / n * 1.6f, 0f, 1f);
        using var geo = SmoothClosedPath(session, pts);
        session.FillGeometry(geo, WithAlpha(LerpColor(level), 30));
        session.DrawGeometry(geo, WithAlpha(LerpColor(level), (byte) (25 + beat * 70)), 7f);
        session.DrawGeometry(geo, LerpColor(level), 2f);
    }

    private static CanvasGeometry SmoothClosedPath(CanvasDrawingSession session, Vector2[] pts)
    {
        using var pb = new CanvasPathBuilder(session);
        int n = pts.Length;
        pb.BeginFigure((pts[0].X + pts[1].X) / 2f, (pts[0].Y + pts[1].Y) / 2f);
        for (int i = 0; i < n; i++)
        {
            var c = pts[i];
            var m = pts[(i + 1) % n];
            pb.AddQuadraticBezier(c, new Vector2((c.X + m.X) / 2f, (c.Y + m.Y) / 2f));
        }
        pb.EndFigure(CanvasFigureLoop.Closed);
        return CanvasGeometry.CreatePath(pb);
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
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse(tag, out VizStyle style))
        {
            _style = style;
            ResetStyleState();
            Canvas.Invalidate();
        }
    }

    private void ResetStyleState()
    {
        Array.Clear(_peaks);
    }
}
