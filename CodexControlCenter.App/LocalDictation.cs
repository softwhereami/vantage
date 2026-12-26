using System.Diagnostics;
using System.Globalization;
using System.Speech.Recognition;
using System.Windows.Threading;

namespace CodexControlCenter.App;

public enum LocalDictationEngine { Automatic, Whisper, Windows }

// Both providers run locally. Whisper receives a WAV stream through stdin.
public sealed class LocalDictation : IDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Action<string> _onText;
    private readonly Action<string?> _onStopped;
    private readonly Action<int>? _onLevel;
    private readonly Action? _onTranscribing;
    private SpeechRecognitionEngine? _engine;
    private WhisperRun? _whisper;
    private long _lastLevel;

    private sealed record WhisperRun(DictationAudioCapture Capture, CancellationTokenSource Cancellation);

    public LocalDictation(Action<string> onText, Action<string?> onStopped, Action<int>? onLevel = null,
        Action? onTranscribing = null)
    {
        _onText = onText;
        _onStopped = onStopped;
        _onLevel = onLevel;
        _onTranscribing = onTranscribing;
    }

    public static string WhisperFolder => WhisperDictation.Folder;
    public static bool IsWhisperInstalled => WhisperDictation.Find(null) is not null;

    public static IReadOnlyList<CultureInfo> WindowsLanguages
    {
        get
        {
            try { return WindowsRecognizers().Select(recognizer => recognizer.Culture).Distinct().ToArray(); }
            catch { return []; }
        }
    }

    public static bool IsAvailable => IsWhisperInstalled || WindowsLanguages.Count != 0;
    public bool IsListening => _engine is not null || _whisper is not null;
    public string EngineLabel { get; private set; } = "";

    public void Start(LocalDictationEngine provider = LocalDictationEngine.Automatic, string? preferredLanguage = null)
    {
        _dispatcher.VerifyAccess();
        if (IsListening) throw new InvalidOperationException("Dictation is already active.");
        Interlocked.Exchange(ref _lastLevel, 0);
        if (provider != LocalDictationEngine.Windows)
        {
            var setup = WhisperDictation.Find(preferredLanguage);
            if (setup is not null)
            {
                try
                {
                    StartWhisper(setup);
                    return;
                }
                catch (InvalidOperationException) when (provider == LocalDictationEngine.Automatic && WindowsLanguages.Count != 0)
                {
                    // A driver may support the Windows recognizer's native format but not 16 kHz input.
                }
            }
            else if (provider == LocalDictationEngine.Whisper)
            {
                throw new InvalidOperationException("Install whisper-cli.exe and a model for the chosen language in the local Whisper folder.");
            }
        }

        StartWindows(preferredLanguage);
    }

    private void StartWindows(string? preferredLanguage)
    {
        var recognizer = FindInstalledRecognizer(preferredLanguage)
            ?? throw new InvalidOperationException(preferredLanguage is null
                ? "No Microsoft desktop speech recognizer is installed. Install a Windows speech language or use local Whisper."
                : "The selected language needs a matching Windows speech language or a multilingual Whisper model.");
        var next = new SpeechRecognitionEngine(recognizer);
        try
        {
            next.LoadGrammar(new DictationGrammar());
            next.SpeechRecognized += (_, e) =>
            {
                var text = e.Result.Text;
                _dispatcher.BeginInvoke(() => { if (_engine == next) _onText(text); });
            };
            next.AudioLevelUpdated += (_, e) => PublishLevel(e.AudioLevel, () => _engine == next);
            next.RecognizeCompleted += (_, e) => _dispatcher.BeginInvoke(() =>
            {
                if (_engine != next) return;
                _engine = null;
                next.Dispose();
                _onStopped(e.Error?.Message);
            });
            next.SetInputToDefaultAudioDevice();
            _engine = next;
            EngineLabel = $"Windows speech · {recognizer.Culture.NativeName}";
            next.RecognizeAsync(RecognizeMode.Multiple);
        }
        catch
        {
            _engine = null;
            next.Dispose();
            throw;
        }
    }

    private void StartWhisper(WhisperDictation setup)
    {
        DictationAudioCapture? capture = null;
        capture = new DictationAudioCapture(level => PublishLevel(level, () => ReferenceEquals(_whisper?.Capture, capture)));
        var run = new WhisperRun(capture, new CancellationTokenSource());
        _whisper = run;
        EngineLabel = setup.Language switch
        {
            "en" => "Whisper · English",
            "hu" => "Whisper · Hungarian",
            "sr" => "Whisper · Serbian",
            "auto" => "Whisper · automatic language",
            _ => $"Whisper · {setup.Language}"
        };
        _ = FinishWhisperAsync(setup, run);
    }

    private async Task FinishWhisperAsync(WhisperDictation setup, WhisperRun run)
    {
        var token = run.Cancellation.Token;
        string? transcript = null;
        string? error = null;
        try
        {
            var audio = await run.Capture.Completed.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await _dispatcher.InvokeAsync(() => { if (_whisper == run) _onTranscribing?.Invoke(); },
                DispatcherPriority.Background, token);
            transcript = await setup.TranscribeAsync(audio, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _dispatcher.HasShutdownStarted) { }
        catch (Exception ex) { error = ex.Message; }
        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (_whisper != run) return;
                _whisper = null;
                if (!string.IsNullOrWhiteSpace(transcript)) _onText(transcript);
                _onStopped(error);
            });
        }
        catch (OperationCanceledException) when (_dispatcher.HasShutdownStarted) { }
        finally { run.Cancellation.Dispose(); }
    }

    private void PublishLevel(int level, Func<bool> active)
    {
        if (_onLevel is null) return;
        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref _lastLevel);
        if (previous != 0 && Stopwatch.GetElapsedTime(previous, now) < TimeSpan.FromMilliseconds(40)) return;
        if (Interlocked.CompareExchange(ref _lastLevel, now, previous) != previous) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (active()) _onLevel(level); });
    }

    private static IEnumerable<RecognizerInfo> WindowsRecognizers() => SpeechRecognitionEngine.InstalledRecognizers()
        .Where(recognizer => recognizer.Id.StartsWith("MS-", StringComparison.OrdinalIgnoreCase) &&
            recognizer.Id.EndsWith("-DESK", StringComparison.OrdinalIgnoreCase));

    private static RecognizerInfo? FindInstalledRecognizer(string? preferredLanguage)
    {
        var ui = CultureInfo.CurrentUICulture;
        var current = CultureInfo.CurrentCulture;
        var installed = WindowsRecognizers();
        if (preferredLanguage is not null)
            installed = installed.Where(item => item.Culture.Name.Equals(preferredLanguage, StringComparison.OrdinalIgnoreCase) ||
                item.Culture.TwoLetterISOLanguageName.Equals(preferredLanguage, StringComparison.OrdinalIgnoreCase));
        return installed.OrderByDescending(item =>
            item.Culture.Name.Equals(preferredLanguage, StringComparison.OrdinalIgnoreCase) ? 6 :
            item.Culture.Equals(ui) ? 5 :
            item.Culture.Equals(current) ? 4 :
            item.Culture.TwoLetterISOLanguageName == ui.TwoLetterISOLanguageName ? 3 :
            item.Culture.TwoLetterISOLanguageName == current.TwoLetterISOLanguageName ? 2 :
            item.Culture.TwoLetterISOLanguageName == "en" ? 1 : 0).FirstOrDefault();
    }

    public void Stop()
    {
        _dispatcher.VerifyAccess();
        _engine?.RecognizeAsyncStop();
        _whisper?.Capture.Stop();
    }

    public void Dispose()
    {
        _dispatcher.VerifyAccess();
        var current = _engine;
        _engine = null;
        current?.Dispose();

        var whisper = _whisper;
        _whisper = null;
        if (whisper is null) return;
        whisper.Cancellation.Cancel();
        whisper.Capture.Stop();
    }
}
