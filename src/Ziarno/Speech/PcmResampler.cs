using System.Buffers.Binary;

namespace Ziarno;

/// <summary>
/// PCM16 sample rate conversion with a low-pass filter: windowed sinc with a Kaiser window (β = 8.6, 16 zero crossings per side), cutoff
/// at 0.9 of the lower Nyquist frequency. Linear interpolation would let tones above the new Nyquist frequency through as distortion
/// (aliasing) when downsampling (48 → 24 kHz) and attenuate the top of the band when upsampling. Used by <see cref="Narration"/> when
/// consecutive scenes come from models with different sample rates (failover to another provider during a script). It converts the whole
/// recording at once and keeps no state between chunks, so it is not suited to a live stream.
/// </summary>
internal static class PcmResampler
{
    private const int ZeroCrossings = 16;
    private const double KaiserBeta = 8.6;
    private const double Rolloff = 0.9;

    /// <summary>Above this many phases (rare rate pairs) the coefficients are computed on the fly instead of taken from a table.</summary>
    private const int MaxTablePhases = 4096;

    public static PcmAudio Resample(PcmAudio input, int targetSampleRate)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetSampleRate, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(input.SampleRate, 0);
        if (input.SampleRate == targetSampleRate)
        {
            return input;
        }

        var channels = Math.Max(1, input.Channels);
        var inFrames = input.Data.Length / (2 * channels);
        if (inFrames == 0)
        {
            return new PcmAudio([], targetSampleRate, channels);
        }

        var inRate = input.SampleRate;
        var gcd = Gcd(inRate, targetSampleRate);
        var phases = targetSampleRate / gcd;   // L: output positions between two input samples
        var step = inRate / gcd;               // M: how many input samples (in units of 1/L) each output sample advances
        var cutoff = Rolloff * Math.Min(1.0, (double)targetSampleRate / inRate); // in units of the input Nyquist frequency
        var halfWidth = (int)Math.Ceiling(ZeroCrossings / cutoff);   // how many input samples per side the filter covers
        var taps = 2 * halfWidth;
        var outFrames = (int)Math.Round((double)inFrames * targetSampleRate / inRate, MidpointRounding.AwayFromZero);

        var table = phases <= MaxTablePhases ? BuildTable(phases, taps, halfWidth, cutoff) : null;
        var inSamples = new float[channels][];
        for (var ch = 0; ch < channels; ch++)
        {
            inSamples[ch] = new float[inFrames];
        }

        var inSpan = input.Data.AsSpan();
        for (var i = 0; i < inFrames; i++)
        {
            for (var ch = 0; ch < channels; ch++)
            {
                inSamples[ch][i] = BinaryPrimitives.ReadInt16LittleEndian(inSpan.Slice(((i * channels) + ch) * 2, 2));
            }
        }

        var output = new byte[outFrames * 2 * channels];
        var outSpan = output.AsSpan();
        var coefficients = table is null ? new double[taps] : null;
        for (var o = 0; o < outFrames; o++)
        {
            // Output position in input samples: o·M/L = base + phase/L.
            var position = (long)o * step;
            var baseIndex = (int)(position / phases);
            var phase = (int)(position % phases);
            ReadOnlySpan<double> kernel;
            if (table is not null)
            {
                kernel = table.AsSpan(phase * taps, taps);
            }
            else
            {
                FillKernel(coefficients!, (double)phase / phases, halfWidth, cutoff);
                kernel = coefficients;
            }

            var first = baseIndex - halfWidth + 1;
            for (var ch = 0; ch < channels; ch++)
            {
                var samples = inSamples[ch];
                var sum = 0.0;
                for (var k = 0; k < taps; k++)
                {
                    var index = first + k;
                    if ((uint)index < (uint)inFrames)
                    {
                        sum += samples[index] * kernel[k];
                    }
                }

                var value = (short)Math.Clamp(Math.Round(sum), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(outSpan.Slice(((o * channels) + ch) * 2, 2), value);
            }
        }

        return new PcmAudio(output, targetSampleRate, channels);
    }

    private static double[] BuildTable(int phases, int taps, int halfWidth, double cutoff)
    {
        var table = new double[phases * taps];
        var row = new double[taps];
        for (var p = 0; p < phases; p++)
        {
            FillKernel(row, (double)p / phases, halfWidth, cutoff);
            row.CopyTo(table, p * taps);
        }

        return table;
    }

    /// <summary>
    /// Coefficients for the input samples <c>base − halfWidth + 1 … base + halfWidth</c> when the output lies at <c>base + fraction</c>.
    /// The sum of the coefficients is normalized to 1 (no change of volume or DC component).
    /// </summary>
    private static void FillKernel(double[] kernel, double fraction, int halfWidth, double cutoff)
    {
        var sum = 0.0;
        for (var k = 0; k < kernel.Length; k++)
        {
            var distance = (k - halfWidth + 1) - fraction;   // distance of the input sample from the output position
            var x = cutoff * distance;
            var sinc = Math.Abs(x) < 1e-12 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
            var ratio = distance / halfWidth;
            var window = Math.Abs(ratio) >= 1.0 ? 0.0 : BesselI0(KaiserBeta * Math.Sqrt(1.0 - (ratio * ratio))) / BesselI0(KaiserBeta);
            kernel[k] = cutoff * sinc * window;
            sum += kernel[k];
        }

        if (sum != 0.0)
        {
            for (var k = 0; k < kernel.Length; k++)
            {
                kernel[k] /= sum;
            }
        }
    }

    /// <summary>Modified Bessel function of the first kind, order 0 (power series, for the Kaiser window).</summary>
    private static double BesselI0(double x)
    {
        var sum = 1.0;
        var term = 1.0;
        var half = x / 2.0;
        for (var k = 1; k < 64; k++)
        {
            term *= half / k;
            var squared = term * term;
            sum += squared;
            if (squared < sum * 1e-16)
            {
                break;
            }
        }

        return sum;
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }
}
