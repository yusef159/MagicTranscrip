using NAudio.Dsp;

namespace VoiceTyper.Services;

internal sealed class MicrophoneSpectrum
{
    private const int FftOrder = 10;
    private const int FrameSize = 1 << FftOrder;
    private const int HopSize = FrameSize / 2;
    private static readonly int[] BandEdgesHz =
        [70, 90, 115, 140, 185, 235, 305, 375, 470, 590, 750, 940, 1200, 1500, 1900, 2400, 3050, 3850, 4900];

    private readonly float[] _samples = new float[FrameSize];
    private readonly float[] _window = new float[FrameSize];
    private readonly Complex[] _fft = new Complex[FrameSize];
    private readonly int[] _bandEdges;
    private readonly float[] _levels = new float[BandCount];
    private readonly object _levelsLock = new();
    private float _loudness;
    private int _sampleCount;

    public static int BandCount => BandEdgesHz.Length - 1;

    public MicrophoneSpectrum(int sampleRate)
    {
        _bandEdges = BandEdgesHz.Select(hz => (int)Math.Round(hz * (double)FrameSize / sampleRate)).ToArray();
        for (var i = 0; i < FrameSize; i++)
            _window[i] = (float)FastFourierTransform.HannWindow(i, FrameSize);
    }

    public void AddSamples(ReadOnlySpan<short> samples)
    {
        foreach (var sample in samples)
        {
            _samples[_sampleCount++] = sample / 32768f;
            if (_sampleCount < FrameSize)
                continue;

            AnalyzeFrame();
            // Overlap frames so the display updates about every 21 ms at 24 kHz.
            _samples.AsSpan(HopSize).CopyTo(_samples);
            _sampleCount = FrameSize - HopSize;
        }
    }

    public float CopyLevelsTo(Span<float> destination)
    {
        lock (_levelsLock)
        {
            _levels.AsSpan().CopyTo(destination);
            return _loudness;
        }
    }

    public void Reset()
    {
        _sampleCount = 0;
        lock (_levelsLock)
        {
            Array.Clear(_levels);
            _loudness = 0;
        }
    }

    private void AnalyzeFrame()
    {
        for (var i = 0; i < FrameSize; i++)
            _fft[i] = new Complex { X = _samples[i] * _window[i] };

        FastFourierTransform.FFT(true, FftOrder, _fft);

        Span<float> levels = stackalloc float[BandCount];
        var strongestBand = 0f;
        for (var band = 0; band < BandCount; band++)
        {
            var power = 0f;
            for (var bin = _bandEdges[band]; bin < _bandEdges[band + 1]; bin++)
            {
                var coefficient = _fft[bin];
                power += coefficient.X * coefficient.X + coefficient.Y * coefficient.Y;
            }

            levels[band] = power;
            strongestBand = Math.Max(strongestBand, power);
        }

        // Use the latest samples to drive overall height, even on low-gain microphones.
        var signalPower = 0f;
        for (var i = HopSize; i < FrameSize; i++)
            signalPower += _samples[i] * _samples[i];
        var decibels = 10 * MathF.Log10(signalPower / HopSize);
        var loudness = Math.Clamp((decibels + 78) / 60, 0, 1);

        if (strongestBand > 0)
        {
            for (var band = 0; band < BandCount; band++)
                levels[band] = MathF.Sqrt(levels[band] / strongestBand);
        }

        lock (_levelsLock)
        {
            levels.CopyTo(_levels);
            _loudness = loudness;
        }
    }
}
