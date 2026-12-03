using NAudio.Dsp;
using System;
using System.Threading;

namespace Novatune.App.Visualizer;

/// <summary>
/// Mono PCM chunks -> smoothed log-spaced spectrum + RMS/beat.
/// Push must come from one thread (the capture worker); Latest returns immutable
/// snapshots that are safe to read from the UI thread.
/// </summary>
public sealed class SpectrumAnalyzer
{
    public const int BandCount = 64;
    public const int WavePoints = 128;

    private const int FftSize = 2048;
    private const int FftM = 11;
    private const int Mask = FftSize - 1;
    private const int Hop = 512;
    private const float MinFreq = 30f, MaxFreq = 16000f;
    private const float MinDb = -62f, DbRange = 54f;
    private const float HighBoostDb = 14f;
    private const float FallPerAnalysis = 0.015f;
    private const float BeatThreshold = 0.32f;
    private const int BeatCooldownMs = 220;
    private const long StaleMs = 250;

    public sealed class Frame(float[] bands, float[] wave, float beat = 0f)
    {
        public float[] Bands { get; } = bands;
        public float[] Wave { get; } = wave;
        public float Beat { get; set; } = beat;

        public static readonly Frame Empty = new(new float[BandCount], new float[WavePoints]);
    }

    private readonly float[] _ring = new float[FftSize];
    private readonly Complex[] _fft = new Complex[FftSize];
    private readonly float[] _hann = new float[FftSize];
    private readonly float[] _bands = new float[BandCount];
    private int[] _bandStart = [];
    private int _ringStart, _ringCount, _pending, _sampleRate;
    private float _beat, _prevBass;
    private long _lastBeatTicks, _lastPush;
    private volatile Frame _latest = Frame.Empty;
    private readonly Frame[] _frames = [new Frame(new float[BandCount], new float[WavePoints]), new Frame(new float[BandCount], new float[WavePoints])];
    private int _frameFlip;

    public Frame Latest => Environment.TickCount64 - Volatile.Read(ref _lastPush) < StaleMs ? _latest : Frame.Empty;

    public SpectrumAnalyzer()
    {
        for (int n = 0; n < FftSize; n++)
            _hann[n] = (float) FastFourierTransform.HannWindow(n, FftSize);
    }

    public void Push(float[] mono, int count, int sampleRate)
    {
        if (sampleRate <= 0 || count <= 0)
            return;
        Volatile.Write(ref _lastPush, Environment.TickCount64);
        if (_sampleRate != sampleRate)
        {
            _sampleRate = sampleRate;
            _bandStart = [];
            _ringStart = _ringCount = _pending = 0;
        }

        for (int i = 0; i < count; i++)
        {
            _ring[_ringStart] = mono[i];
            _ringStart = (_ringStart + 1) & Mask;
            if (_ringCount < FftSize)
                _ringCount++;
            if (++_pending == Hop)
            {
                _pending = 0;
                Analyze();
            }
        }
    }

    private void EnsureBands()
    {
        if (_bandStart.Length != 0)
            return;

        var edges = new int[BandCount + 1];
        for (int b = 0; b <= BandCount; b++)
        {
            int edge = (int) (MinFreq * Math.Pow(MaxFreq / MinFreq, (double) b / BandCount) * FftSize / _sampleRate);
            edges[b] = Math.Min(FftSize / 2, b == 0 ? edge : Math.Max(edge, edges[b - 1] + 1));
        }
        _bandStart = edges;
    }

    private void Analyze()
    {
        if (_ringCount < FftSize)
            return;
        EnsureBands();

        for (int i = 0; i < FftSize; i++)
        {
            _fft[i].X = _ring[(_ringStart + i) & Mask] * _hann[i];
            _fft[i].Y = 0f;
        }
        FastFourierTransform.FFT(true, FftM, _fft);

        for (int b = 0; b < BandCount; b++)
        {
            float peak = 0f;
            for (int bin = _bandStart[b]; bin < _bandStart[b + 1]; bin++)
            {
                float re = _fft[bin].X, im = _fft[bin].Y;
                float power = re * re + im * im;
                if (power > peak)
                    peak = power;
            }
            float db = 10f * MathF.Log10(peak + 1e-16f) + HighBoostDb * b / BandCount;
            float v = Math.Clamp((db - MinDb) / DbRange, 0f, 1f);
            _bands[b] = v > _bands[b] ? v : Math.Max(0f, _bands[b] - FallPerAnalysis);
        }

        float bass = 0f;
        for (int b = 0; b < 8; b++)
            bass += _bands[b];
        bass /= 8f;
        long now = Environment.TickCount64;
        if (bass > BeatThreshold && bass > _prevBass + 0.05f && now - _lastBeatTicks > BeatCooldownMs)
        {
            _beat = 1f;
            _lastBeatTicks = now;
        }
        _prevBass = bass;
        _beat *= 0.9f;

        var frame = _frames[_frameFlip];
        _bands.CopyTo(frame.Bands, 0);
        var wave = frame.Wave;
        for (int k = 0; k < WavePoints; k++)
            wave[k] = _ring[(_ringStart + k * (FftSize / WavePoints)) & Mask];
        frame.Beat = _beat;
        _frameFlip ^= 1;
        _latest = frame;
    }
}