using NAudio.Dsp;
using System;
using System.Diagnostics;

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
    private const int FftM = 11;                     // log2(FftSize)
    private const int Hop = 512;                     // analyze every 512 samples (~11 ms at 48 kHz)
    private const float MinFreq = 30f, MaxFreq = 16000f;
    private const float MinDb = -62f, DbRange = 54f; // dB window mapped to 0..1
    private const float HighBoostDb = 14f;           // tilt so highs are visible next to bass
    private const float FallPerAnalysis = 0.015f;    // bar fall speed between analyses
    private const float BeatThreshold = 0.32f;
    private const int BeatCooldownMs = 220;

    public sealed class Frame
    {
        public static readonly Frame Empty = new() { Bands = new float[BandCount], Wave = new float[WavePoints] };

        public required float[] Bands { get; init; }   // 0..1 per band
        public required float[] Wave { get; init; }    // raw mono samples, roughly -1..1
        public float Rms { get; init; }
        public float Beat { get; init; }               // 1 on a detected beat, decays toward 0
    }

    private readonly float[] _ring = new float[FftSize * 2];
    private int _ringStart, _ringCount;
    private int _pending;
    private int _sampleRate;
    private readonly Complex[] _fft = new Complex[FftSize];
    private readonly float[] _hann = new float[FftSize];
    private int[] _bandStart = [];                   // per-band fft bin edges
    private readonly float[] _bands = new float[BandCount];
    private readonly float[] _wave = new float[WavePoints];
    private float _beat, _prevBass;
    private long _lastBeatTicks;
    private volatile Frame _latest = Frame.Empty;

    public Frame Latest => _latest;

    public SpectrumAnalyzer()
    {
        for (int n = 0; n < FftSize; n++)
            _hann[n] = (float) FastFourierTransform.HannWindow(n, FftSize);
    }

    public void Push(float[] mono, int count, int sampleRate)
    {
        if (sampleRate <= 0 || count <= 0)
            return;
        if (_sampleRate != sampleRate)
        {
            _sampleRate = sampleRate;
            _bandStart = [];        // band edges depend on the sample rate
            _ringStart = 0;
            _ringCount = 0;         // drop PCM buffered at the old rate
            _pending = 0;
        }

        // write in Hop-sized steps so every Analyze sees a window advanced by one hop
        int offset = 0;
        while (offset < count)
        {
            int take = Math.Min(count - offset, Hop - _pending);
            Append(mono, offset, take);
            offset += take;
            _pending += take;
            if (_pending == Hop)
            {
                _pending = 0;
                Analyze();
            }
        }
    }

    private void Append(float[] mono, int offset, int count)
    {
        for (int i = 0; i < count; i++)
        {
            _ring[_ringStart] = mono[offset + i];
            _ringStart = (_ringStart + 1) % _ring.Length;
        }
        _ringCount = Math.Min(_ringCount + count, _ring.Length);
    }

    private void EnsureBands()
    {
        if (_bandStart.Length == BandCount + 1)
            return;

        var edges = new int[BandCount + 1];
        for (int b = 0; b <= BandCount; b++)
        {
            double freq = MinFreq * Math.Pow(MaxFreq / MinFreq, (double) b / BandCount);
            edges[b] = Math.Min(FftSize / 2, (int) (freq * FftSize / _sampleRate));
        }
        for (int b = 1; b <= BandCount; b++)
            if (edges[b] <= edges[b - 1])
                edges[b] = Math.Min(FftSize / 2, edges[b - 1] + 1); // one bin minimum, but never past nyquist

        Debug.Assert(edges[BandCount] <= FftSize / 2, "band mapping exceeds nyquist - check sample rate");
        _bandStart = edges;
    }

    private void Analyze()
    {
        if (_ringCount < FftSize)
            return;
        EnsureBands();

        int start = (_ringStart - FftSize + _ring.Length) % _ring.Length;
        for (int i = 0; i < FftSize; i++)
        {
            float sample = _ring[(start + i) % _ring.Length];
            _fft[i].X = sample * _hann[i];
            _fft[i].Y = 0f;
        }
        FastFourierTransform.FFT(true, FftM, _fft);

        for (int b = 0; b < BandCount; b++)
        {
            float peak = 0f;    // empty range (clamped duplicate band) just yields peak 0 and decays
            for (int bin = _bandStart[b]; bin < _bandStart[b + 1]; bin++)
            {
                float re = _fft[bin].X, im = _fft[bin].Y;
                float mag = MathF.Sqrt(re * re + im * im);
                if (mag > peak)
                    peak = mag;
            }
            float db = 20f * MathF.Log10(peak + 1e-8f) + HighBoostDb * b / BandCount;
            float v = Math.Clamp((db - MinDb) / DbRange, 0f, 1f);
            _bands[b] = v > _bands[b] ? v : Math.Max(0f, _bands[b] - FallPerAnalysis);
        }

        float sumSq = 0f;
        for (int i = 0; i < FftSize; i++)
        {
            float sample = _ring[(start + i) % _ring.Length];
            sumSq += sample * sample;
        }
        float rms = MathF.Sqrt(sumSq / FftSize);

        // beat: rising bass energy with a cooldown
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

        // waveform: WavePoints samples over the newest window
        int waveSpan = Math.Min(_ringCount, FftSize);
        float stride = waveSpan / (float) WavePoints;
        int waveStart = start + FftSize - waveSpan;
        for (int k = 0; k < WavePoints; k++)
        {
            int index = (waveStart + (int) (k * stride) + _ring.Length) % _ring.Length;
            _wave[k] = _ring[index];
        }

        _latest = new Frame
        {
            Bands = (float[]) _bands.Clone(),
            Wave = (float[]) _wave.Clone(),
            Rms = rms,
            Beat = _beat,
        };
    }
}
