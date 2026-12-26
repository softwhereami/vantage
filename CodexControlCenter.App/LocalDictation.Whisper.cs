using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

internal sealed record WhisperDictation(string Executable, string Model, string Language)
{
    public static string Folder => Path.Combine(CodexPaths.AppData, "whisper");

    public static WhisperDictation? Find(string? preferredLanguage)
    {
        var executable = Path.Combine(Folder, "whisper-cli.exe");
        if (!File.Exists(executable)) return null;
        var english = FirstAvailable("ggml-small.en-q5_1.bin", "ggml-small.en.bin", "ggml-base.en.bin");
        var multilingual = FirstAvailable("ggml-small-q5_1.bin", "ggml-small.bin", "ggml-base.bin");
        if (preferredLanguage == "en" && english is not null) return new(executable, english, "en");
        if (multilingual is not null) return new(executable, multilingual, preferredLanguage ?? "auto");
        return preferredLanguage is null or "en" && english is not null ? new(executable, english, "en") : null;

        static string? FirstAvailable(params string[] filenames) =>
            filenames.Select(name => Path.Combine(Folder, name)).FirstOrDefault(File.Exists);
    }

    public async Task<string> TranscribeAsync(byte[] pcm, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (pcm.Length < DictationAudioCapture.SampleRate / 2) return "";
        pcm = LocalDictationPcm.Prepare(pcm);
        if (pcm.Length < DictationAudioCapture.SampleRate / 2) return "";
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(Executable)
            {
                WorkingDirectory = Path.GetDirectoryName(Executable)!, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            }
        };
        // With stdin, a named output base keeps Whisper’s stdout callback enabled without writing files.
        foreach (var argument in new[] { "-m", Model, "-f", "-", "-of", "dictation", "-np", "-nt", "-ng", "-t", Math.Clamp(Environment.ProcessorCount / 2, 2, 8).ToString(System.Globalization.CultureInfo.InvariantCulture), "-l", Language })
            process.StartInfo.ArgumentList.Add(argument);
        process.Start();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(WaveHeader(pcm.Length), deadline.Token);
                await process.StandardInput.BaseStream.WriteAsync(pcm, deadline.Token);
            }
            catch (IOException) when (process.HasExited)
            {
                // Whisper can exit before consuming audio when a model fails to load.
            }
            finally { process.StandardInput.Close(); }

            await process.WaitForExitAsync(deadline.Token);
            var transcript = await output;
            var diagnostics = await error;
            if (process.ExitCode != 0)
            {
                var detail = diagnostics.Split('\n').Select(line => line.Trim())
                    .LastOrDefault(line => line.Contains("error", StringComparison.OrdinalIgnoreCase));
                throw new InvalidOperationException(detail ?? $"Whisper could not transcribe this recording (exit code {process.ExitCode}).");
            }
            return transcript.Trim();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Whisper took too long to transcribe this recording.");
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            try { await Task.WhenAll(output, error); }
            catch (OperationCanceledException) { }
        }
    }

    internal static byte[] WaveHeader(int bytes)
    {
        var header = new byte[44];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), bytes + 36);
        "WAVEfmt "u8.CopyTo(header.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24), DictationAudioCapture.SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), 2 * DictationAudioCapture.SampleRate);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(34), 16);
        "data"u8.CopyTo(header.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40), bytes);
        return header;
    }
}

