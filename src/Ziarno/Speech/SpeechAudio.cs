using System.Buffers.Binary;
using System.Globalization;

namespace Ziarno;

/// <summary>16-bit PCM audio: samples, sample rate and channel count.</summary>
/// <param name="Data">Little-endian samples, interleaved channels.</param>
/// <param name="SampleRate">Sample rate in Hz.</param>
/// <param name="Channels">Number of channels (speech — 1).</param>
public sealed record PcmAudio(byte[] Data, int SampleRate, int Channels = 1)
{
    /// <summary>Duration of the recording.</summary>
    public TimeSpan Duration => SampleRate <= 0 || Channels <= 0
        ? TimeSpan.Zero
        : TimeSpan.FromSeconds(Data.Length / 2.0 / Channels / SampleRate);
}

/// <summary>
/// WAV and raw PCM without libraries: the WAV header, reading WAV (also with 0xFFFFFFFF sizes, as OpenAI sends in streaming mode, and with
/// extra chunks such as <c>LIST</c>), lossless concatenation of lines with a silent pause, and detection of the file format from its
/// header (transcription).
/// </summary>
public static class SpeechAudio
{
    /// <summary>Output sample rate of all synthesis providers in Ziarno (Azure <c>raw-24khz</c>, Gemini, OpenAI <c>pcm</c>).</summary>
    public const int DefaultSampleRate = 24_000;

    /// <summary>WAV file (16-bit PCM) from samples.</summary>
    public static byte[] ToWav(PcmAudio audio)
    {
        ArgumentNullException.ThrowIfNull(audio);
        var data = audio.Data;
        var wav = new byte[44 + data.Length];
        var span = wav.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 36 + data.Length);
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], (short)audio.Channels);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], audio.SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], audio.SampleRate * audio.Channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], (short)(audio.Channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], data.Length);
        data.CopyTo(span[44..]);
        return wav;
    }

    /// <summary>
    /// Samples from a WAV file (16-bit PCM). Chunks other than <c>fmt </c> and <c>data</c> are skipped; a <c>data</c> size of 0xFFFFFFFF or
    /// larger than the file means up to the end of the file. A format other than 16-bit PCM throws (Ziarno does not convert samples).
    /// </summary>
    public static PcmAudio ReadWav(ReadOnlySpan<byte> wav)
    {
        var (offset, length, rate, channels, _) = Locate(wav, onlyPcm16: true);
        return new PcmAudio(wav.Slice(offset, length).ToArray(), rate, channels);
    }

    /// <summary>Read WAV duration from headers even for 24-bit or 32-bit samples.</summary>
    internal static TimeSpan WavDuration(ReadOnlySpan<byte> wav)
    {
        var (_, length, _, _, bytesPerSecond) = Locate(wav, onlyPcm16: false);
        return TimeSpan.FromSeconds(length / (double)bytesPerSecond);
    }

    private static (int Offset, int Length, int Rate, int Channels, long BytesPerSecond) Locate(ReadOnlySpan<byte> wav, bool onlyPcm16)
    {
        if (wav.Length < 12 || !wav[..4].SequenceEqual("RIFF"u8) || !wav[8..12].SequenceEqual("WAVE"u8))
        {
            throw new FormatException("This is not a WAV file (no RIFF/WAVE header).");
        }

        int? rate = null;
        int channels = 1;
        var frame = 2;
        long bytesPerSecond = 0;
        var position = 12;
        while (position + 8 <= wav.Length)
        {
            var id = wav.Slice(position, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(wav.Slice(position + 4, 4));
            var body = position + 8;
            if (id.SequenceEqual("fmt "u8))
            {
                if (body + 16 > wav.Length)
                {
                    break;
                }

                var format = BinaryPrimitives.ReadInt16LittleEndian(wav.Slice(body, 2));
                channels = BinaryPrimitives.ReadInt16LittleEndian(wav.Slice(body + 2, 2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(wav.Slice(body + 4, 4));
                var bits = BinaryPrimitives.ReadInt16LittleEndian(wav.Slice(body + 14, 2));
                if (rate <= 0 || channels <= 0)
                {
                    throw new FormatException("WAV with a sample rate or channel count ≤ 0 (corrupted fmt header).");
                }

                if (onlyPcm16 && (format is not (1 or -2) || bits != 16))
                {
                    // -2 (0xFFFE) = WAVE_FORMAT_EXTENSIBLE; with 16 bits it is still plain PCM.
                    throw new FormatException($"WAV in format {format} / {bits} bit — Ziarno concatenates only 16-bit PCM.");
                }

                // Use sample width for PCM and float, and the declared byte rate for other encodings.
                var samples = format is 1 or 3 or -2 && bits >= 8 && bits % 8 == 0;
                frame = samples ? channels * (bits / 8) : 1;
                bytesPerSecond = samples ? (long)rate.Value * frame : BinaryPrimitives.ReadInt32LittleEndian(wav.Slice(body + 8, 4));
                if (bytesPerSecond <= 0)
                {
                    throw new FormatException("The WAV fmt header has no byte rate.");
                }
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (rate is null)
                {
                    throw new FormatException("WAV without an fmt chunk before the data.");
                }

                var available = wav.Length - body;
                var length = size > (uint)available ? available : (int)size;
                length -= length % frame;
                return (body, length, rate.Value, channels, bytesPerSecond);
            }

            if (size > (uint)(wav.Length - body))
            {
                break;
            }

            position = body + (int)size + (int)(size % 2);
        }

        throw new FormatException("WAV without a data chunk.");
    }

    /// <summary>
    /// Audio from a provider response as PCM: <c>audio/wav</c> (with a header) or raw <c>audio/pcm</c> / <c>audio/L16</c> with the sample
    /// rate from the <c>rate</c> parameter (default 24 kHz). Another type (mp3, opus) throws.
    /// </summary>
    public static PcmAudio ToPcm(ReadOnlySpan<byte> data, string? mediaType)
    {
        var type = (mediaType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        if (type is "audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave"
            || (type.Length == 0 && data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8)))
        {
            return ReadWav(data);
        }

        if (type is "audio/pcm" or "audio/l16" or "audio/raw" or "")
        {
            return new PcmAudio(data[..(data.Length - (data.Length % 2))].ToArray(), Rate(mediaType) ?? DefaultSampleRate);
        }

        throw new FormatException($"Audio '{mediaType}' is neither PCM nor WAV — it cannot be concatenated without a decoder.");
    }

    /// <summary>Raw PCM type with the sample rate, e.g. <c>audio/pcm;rate=24000</c>.</summary>
    public static string PcmMediaType(int sampleRate) => "audio/pcm;rate=" + sampleRate.ToString(CultureInfo.InvariantCulture);

    /// <summary>Sample rate from the <c>rate=</c> parameter of the type (e.g. <c>audio/L16;codec=pcm;rate=24000</c>).</summary>
    public static int? Rate(string? mediaType)
    {
        foreach (var part in (mediaType ?? "").Split(';').Skip(1))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2 && pair[0].Trim().Equals("rate", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(pair[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var rate) && rate is >= 8000 and <= 192_000)
            {
                return rate;
            }
        }

        return null;
    }

    /// <summary>
    /// Lossless concatenation of parts with a silent pause between them. All parts must have the same sample rate and channel count (one
    /// provider per recording); otherwise it throws instead of producing a sped-up or slowed-down voice.
    /// </summary>
    public static PcmAudio Concat(IReadOnlyList<PcmAudio> parts, TimeSpan pause)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count == 0)
        {
            throw new ArgumentException("There are no parts to concatenate.", nameof(parts));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(pause, TimeSpan.Zero);
        var first = parts[0];
        if (parts.Any(p => p.SampleRate != first.SampleRate || p.Channels != first.Channels))
        {
            throw new FormatException(
                "The parts of the recording have different sample rates or channel counts (" +
                string.Join(", ", parts.Select(p => $"{p.SampleRate} Hz/{p.Channels}").Distinct()) + ") — they cannot be concatenated without conversion.");
        }

        var silence = (int)(first.SampleRate * pause.TotalSeconds) * 2 * first.Channels;
        var total = parts.Sum(p => (long)p.Data.Length) + ((long)silence * (parts.Count - 1));
        var result = new byte[total];
        var offset = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                offset += silence;   // the array is zeroed; zeros are silence in 16-bit PCM
            }

            parts[i].Data.CopyTo(result, offset);
            offset += parts[i].Data.Length;
        }

        return new PcmAudio(result, first.SampleRate, first.Channels);
    }

    /// <summary>
    /// Audio file type from the header (for transcription when the caller gave only a stream): WAV, MP3, FLAC, OGG, WebM, MP4/M4A.
    /// Unrecognized — <c>application/octet-stream</c>.
    /// </summary>
    public static string SniffMediaType(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WAVE"u8))
        {
            return "audio/wav";
        }

        if (data.Length >= 4 && data[..4].SequenceEqual("fLaC"u8))
        {
            return "audio/flac";
        }

        if (data.Length >= 4 && data[..4].SequenceEqual("OggS"u8))
        {
            return "audio/ogg";
        }

        if (data.Length >= 4 && data[0] == 0x1A && data[1] == 0x45 && data[2] == 0xDF && data[3] == 0xA3)
        {
            return "audio/webm";
        }

        if (data.Length >= 8 && data[4..8].SequenceEqual("ftyp"u8))
        {
            return "audio/mp4";
        }

        if ((data.Length >= 3 && data[..3].SequenceEqual("ID3"u8)) || (data.Length >= 2 && data[0] == 0xFF && (data[1] & 0xE0) == 0xE0))
        {
            return "audio/mpeg";
        }

        return "application/octet-stream";
    }

    /// <summary>File extension for the type (file name in the multipart body; OpenAI recognizes the format by the extension).</summary>
    public static string Extension(string? mediaType) => (mediaType ?? "").Split(';')[0].Trim().ToLowerInvariant() switch
    {
        "audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave" => "wav",
        "audio/mpeg" or "audio/mp3" => "mp3",
        "audio/flac" or "audio/x-flac" => "flac",
        "audio/ogg" or "audio/opus" => "ogg",
        "audio/webm" or "video/webm" => "webm",
        "video/mp4" => "mp4",
        "audio/mp4" or "audio/m4a" or "audio/x-m4a" => "m4a",
        _ => "bin",
    };
}
