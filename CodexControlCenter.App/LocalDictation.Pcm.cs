using System.Buffers.Binary;

namespace CodexControlCenter.App;

internal static class LocalDictationPcm
{
    // Trim long leading/trailing silence while retaining a margin around speech.
    internal static byte[] Prepare(byte[] pcm)
    {
        const int sampleRate = 16000;
        const int frameBytes = sampleRate / 50 * 2;
        const int paddingBytes = sampleRate * 2 / 2;
        var length = pcm.Length & ~1;
        if (length == 0) return [];
        var frames = (length + frameBytes - 1) / frameBytes;
        var energy = new double[frames];
        var peak = 0;
        for (var frame = 0; frame < frames; frame++)
        {
            var start = frame * frameBytes;
            var end = Math.Min(length, start + frameBytes);
            double sum = 0;
            for (var i = start; i < end; i += 2)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i, 2));
                peak = Math.Max(peak, Math.Abs((int)sample));
                sum += (double)sample * sample;
            }
            energy[frame] = Math.Sqrt(sum / ((end - start) / 2));
        }
        var maxEnergy = energy.Max();
        if (maxEnergy < 80 || peak < 160) return [];
        var threshold = Math.Max(80, maxEnergy * .08);
        var first = Array.FindIndex(energy, value => value >= threshold);
        var last = Array.FindLastIndex(energy, value => value >= threshold);
        if (first < 0 || last < first) return [];
        var from = Math.Max(0, first * frameBytes - paddingBytes);
        var to = Math.Min(length, (last + 1) * frameBytes + paddingBytes);
        var result = pcm.AsSpan(from, to - from).ToArray();
        // Boost quiet recordings conservatively without clipping peaks.
        var gain = Math.Min(1.8, 26000d / peak);
        if (gain > 1.05)
            for (var i = 0; i < result.Length; i += 2)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(result.AsSpan(i, 2));
                BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(i, 2), (short)(sample * gain));
            }
        return result;
    }
}
