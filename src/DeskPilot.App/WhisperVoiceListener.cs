using System.IO;
using System.Text;
using DeskPilot.Core;
using NAudio.Wave;
using Whisper.net;
using Whisper.net.Ggml;

namespace DeskPilot.App;

/// <summary>
/// Continuous local speech-to-text: captures the microphone, detects an utterance with a
/// small energy-based VAD, and transcribes it with whisper.cpp through Whisper.net.
/// The energy VAD follows Freefall's: an adaptive noise floor with a 12 dB margin,
/// a quiet steady-noise escape, pre-roll and a short silence hangover. After each
/// transcript the microphone keeps listening so a spoken "stop" can cancel the agent.
/// </summary>
public sealed class WhisperVoiceListener : IDisposable
{
    private const int SampleRate = 16000;
    private const int BitsPerSample = 16;
    private const int Channels = 1;
    private const int BufferMilliseconds = 100;
    private const int BytesPerSecond = SampleRate * Channels * (BitsPerSample / 8);

    // Energy VAD parameters (buffer counts are 100 ms each).
    // The mic meter maps -60..0 dBFS to 0..100%, so a quiet/low-gain microphone
    // showing 20-25% while speaking is still around -48..-45 dBFS. Keep the
    // absolute floor low and require only a small lift above room noise.
    private const double MarginDb = 6.0;        // speech must be this far above the noise floor
    private const double MinSpeechDb = -58.0;   // absolute floor for speech (low-gain mics)
    private const double NoiseEscapeDb = 10.0;  // steady sound this far below the loudest speech...
    private const double NoiseSteadyDb = 6.0;   // ...and within this range is treated as room noise
    private const int CalibrationBuffers = 4;   // 400 ms of room tone measured at startup
    private const int StartBuffers = 2;         // 200 ms of speech needed to open an utterance
    private const int HangoverBuffers = 5;      // 500 ms of silence closes it
    private const int NoiseEscapeBuffers = 12;  // 1.2 s of steady quiet sound closes it too
    private const int MaxUtteranceBuffers = 200; // 20 s safety cap
    private const int PreRollBuffers = 6;       // keep the 600 ms before speech starts

    private readonly object _gate = new();
    private readonly List<byte> _utterance = new();
    private readonly List<byte> _pushToTalk = new();
    private readonly Queue<byte[]> _preRoll = new();
    private bool _pushToTalkActive;

    private WhisperFactory? _factory;
    private WhisperProcessor? _processor;
    private WaveInEvent? _waveIn;

    private double _noiseFloorDb = -60.0;
    private int _calibratedBuffers;
    private double _peakDb = -120.0;
    private double _steadyLoDb;
    private double _steadyHiDb;
    private int _voicedBuffers;
    private int _silenceBuffers;
    private int _steadyBuffers;
    private int _utteranceBuffers;
    private bool _inSpeech;
    private volatile bool _paused = true;
    private volatile bool _suspended;
    private int _transcribing;
    private volatile bool _disposed;

    public event Action<string>? TranscriptReady;
    public event Action<int>? AudioLevelChanged;
    public event Action<string>? StatusChanged;
    public event Action<Exception>? Failed;

    public string ModelName { get; private set; } = "small.en";

    public async Task StartAsync(CancellationToken ct = default)
    {
        var (modelPath, ggmlType, modelName) = ResolveModel();
        ModelName = modelName;

        if (!File.Exists(modelPath))
            await DownloadModelAsync(modelPath, ggmlType, ct);

        StatusChanged?.Invoke("Loading speech model...");

        _factory = WhisperFactory.FromPath(modelPath);
        _processor = _factory.CreateBuilder()
            .WithLanguage("en")
            .WithThreads(Math.Clamp(Environment.ProcessorCount, 2, 8))
            .WithPrompt(ResolvePrompt())
            .Build();

        _waveIn = new WaveInEvent
        {
            WaveFormat = new WaveFormat(SampleRate, BitsPerSample, Channels),
            BufferMilliseconds = BufferMilliseconds,
            NumberOfBuffers = 4
        };
        _waveIn.DataAvailable += OnDataAvailable;
        _waveIn.RecordingStopped += OnRecordingStopped;
        _waveIn.StartRecording();

        _suspended = false;
        _paused = false;
        StatusChanged?.Invoke("Listening...");
    }

    /// <summary>
    /// Starts recording only while the push-to-talk button is held. Returns false
    /// when the listener is paused, suspended or already transcribing.
    /// </summary>
    public bool BeginPushToTalk()
    {
        lock (_gate)
        {
            if (_disposed || _suspended || _paused || Volatile.Read(ref _transcribing) != 0)
                return false;

            _pushToTalkActive = true;
            _pushToTalk.Clear();
            ResetCaptureState();
            StatusChanged?.Invoke("Listening — release the button to send");
            return true;
        }
    }

    /// <summary>Stops a push-to-talk recording and transcribes what was captured.</summary>
    public void EndPushToTalk()
    {
        byte[]? pcm = null;

        lock (_gate)
        {
            if (!_pushToTalkActive)
                return;

            _pushToTalkActive = false;
            if (_pushToTalk.Count >= BytesPerSecond / 4)
            {
                pcm = _pushToTalk.ToArray();
                _paused = true;
                Interlocked.Exchange(ref _transcribing, 1);
            }

            _pushToTalk.Clear();
            ResetCaptureState();
        }

        if (pcm is not null)
        {
            _ = Task.Run(() => TranscribeAsync(pcm));
        }
        else
        {
            StatusChanged?.Invoke("Hold the button while you speak.");
        }
    }

    /// <summary>Suspends capture until <see cref="Resume"/> (used by the kill switch).</summary>
    public void Pause()
    {
        _suspended = true;
        _paused = true;
        lock (_gate)
        {
            _pushToTalkActive = false;
            _pushToTalk.Clear();
            ResetCaptureState();
        }
    }

    public void Resume()
    {
        if (_disposed || _waveIn is null)
            return;

        lock (_gate)
        {
            _pushToTalkActive = false;
            _pushToTalk.Clear();
            ResetCaptureState();
            _calibratedBuffers = 0;
            _paused = false;
            _suspended = false;
        }
        Interlocked.Exchange(ref _transcribing, 0);
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_disposed || e.BytesRecorded <= 0)
            return;

        // Keep the level meter live even while whisper is transcribing.
        double rms = ComputeRms(e.Buffer, e.BytesRecorded);
        double db = rms <= 1e-6 ? -120.0 : 20.0 * Math.Log10(rms);
        int level = (int)Math.Clamp((db + 60.0) / 60.0 * 100.0, 0.0, 100.0);
        AudioLevelChanged?.Invoke(level);

        if (_paused || _suspended || Volatile.Read(ref _transcribing) != 0)
            return;

        byte[]? pcmToTranscribe = null;

        lock (_gate)
        {
            if (_paused || _suspended || _disposed)
                return;

            var chunk = e.Buffer.AsSpan(0, e.BytesRecorded).ToArray();

            // Push-to-talk bypasses the VAD entirely: every buffer between
            // button-down and button-up is part of the request.
            if (_pushToTalkActive)
            {
                if (_pushToTalk.Count < BytesPerSecond * 30)
                    _pushToTalk.AddRange(chunk);
                return;
            }

            // Measure the room for the first 400 ms so a mic that idles at
            // 20-25% doesn't immediately look like speech, then judge speech
            // relative to that measured floor.
            if (_calibratedBuffers < CalibrationBuffers)
            {
                _noiseFloorDb = _calibratedBuffers == 0
                    ? db
                    : 0.5 * _noiseFloorDb + 0.5 * db;
                _calibratedBuffers++;
                _preRoll.Enqueue(chunk);
                while (_preRoll.Count > PreRollBuffers)
                    _preRoll.Dequeue();
                return;
            }

            double thresholdDb = Math.Max(MinSpeechDb, _noiseFloorDb + MarginDb);
            bool voiced = db > thresholdDb;

            if (!_inSpeech)
            {
                _preRoll.Enqueue(chunk);
                while (_preRoll.Count > PreRollBuffers)
                    _preRoll.Dequeue();

                if (voiced)
                {
                    _voicedBuffers++;
                }
                else
                {
                    _voicedBuffers = 0;
                    _noiseFloorDb = Math.Clamp(0.95 * _noiseFloorDb + 0.05 * db, -75.0, -25.0);
                }

                if (_voicedBuffers >= StartBuffers)
                {
                    _inSpeech = true;
                    _silenceBuffers = 0;
                    _steadyBuffers = 0;
                    _peakDb = db;
                    _utteranceBuffers = 0;
                    _utterance.Clear();
                    foreach (var pre in _preRoll)
                    {
                        _utterance.AddRange(pre);
                        _utteranceBuffers++;
                    }
                    _preRoll.Clear();
                }
                return;
            }

            Append(chunk);
            _utteranceBuffers++;

            if (voiced)
            {
                _peakDb = Math.Max(_peakDb, db);
                _silenceBuffers = 0;
                UpdateSteady(db);
            }
            else
            {
                _silenceBuffers++;
            }

            bool escaped = _steadyBuffers >= NoiseEscapeBuffers;
            if (escaped)
            {
                // That steady sound is the room now: later speech must rise above it.
                _noiseFloorDb = Math.Max(_noiseFloorDb, Math.Min(_steadyHiDb, -25.0));
            }

            bool silenceReached = _silenceBuffers >= HangoverBuffers;
            bool tooLong = _utteranceBuffers >= MaxUtteranceBuffers;

            if (silenceReached || escaped || tooLong)
            {
                bool hasSpeech = _peakDb > Math.Max(MinSpeechDb, _noiseFloorDb + MarginDb - NoiseEscapeDb);
                if ((silenceReached || tooLong) && hasSpeech && _utteranceBuffers >= StartBuffers)
                {
                    pcmToTranscribe = _utterance.ToArray();
                    _paused = true;
                    Interlocked.Exchange(ref _transcribing, 1);
                }
                ResetCaptureState();
            }
        }

        if (pcmToTranscribe is not null)
            _ = Task.Run(() => TranscribeAsync(pcmToTranscribe));
    }

    private void UpdateSteady(double db)
    {
        if (db > _peakDb - NoiseEscapeDb)
        {
            _steadyBuffers = 0;
            return;
        }

        double lo = _steadyBuffers > 0 ? Math.Min(_steadyLoDb, db) : db;
        double hi = _steadyBuffers > 0 ? Math.Max(_steadyHiDb, db) : db;
        if (_steadyBuffers > 0 && hi - lo <= NoiseSteadyDb)
        {
            _steadyLoDb = lo;
            _steadyHiDb = hi;
            _steadyBuffers++;
        }
        else
        {
            _steadyLoDb = db;
            _steadyHiDb = db;
            _steadyBuffers = 1;
        }
    }

    private void Append(byte[] buffer)
    {
        for (int i = 0; i < buffer.Length; i++)
            _utterance.Add(buffer[i]);
    }

    private void ResetCaptureState()
    {
        _inSpeech = false;
        _voicedBuffers = 0;
        _silenceBuffers = 0;
        _steadyBuffers = 0;
        _utteranceBuffers = 0;
        _peakDb = -120.0;
        _steadyLoDb = 0;
        _steadyHiDb = 0;
        _utterance.Clear();
        _preRoll.Clear();
    }

    private async Task TranscribeAsync(byte[] pcm)
    {
        try
        {
            if (_processor is null)
                return;

            var wav = BuildWav(pcm);
            var builder = new StringBuilder();
            using var stream = new MemoryStream(wav);
            await foreach (var result in _processor.ProcessAsync(stream))
                builder.Append(result.Text);

            var text = VoiceText.CleanTranscript(builder.ToString());
            Interlocked.Exchange(ref _transcribing, 0);

            if (_disposed || _suspended)
                return;

            if (text.Length == 0)
            {
                StatusChanged?.Invoke("Didn't catch that. Listening...");
                ResumeCaptureAfterTranscription();
                return;
            }

            // Keep listening while the agent works so the user can say "stop".
            ResumeCaptureAfterTranscription();
            TranscriptReady?.Invoke(text);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _transcribing, 0);
            if (_disposed || _suspended)
                return;
            ResumeCaptureAfterTranscription();
            Failed?.Invoke(ex);
        }
    }

    private void ResumeCaptureAfterTranscription()
    {
        if (_disposed || _suspended)
            return;

        lock (_gate)
        {
            ResetCaptureState();
            _paused = false;
        }
    }

    private async Task DownloadModelAsync(string modelPath, GgmlType type, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(modelPath)!;
        Directory.CreateDirectory(directory);
        var tempPath = modelPath + ".download";

        string sizeText = type switch
        {
            GgmlType.TinyEn => "75 MB",
            GgmlType.BaseEn => "142 MB",
            GgmlType.Small => "466 MB",
            GgmlType.MediumEn => "1.5 GB",
            _ => "466 MB"
        };
        StatusChanged?.Invoke($"First run: downloading speech model {ModelName} ({sizeText})...");

        try
        {
            using var modelStream = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(
                type,
                QuantizationType.NoQuantization,
                ct);

            long? total = modelStream.CanSeek ? modelStream.Length : null;
            using (var file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                long copied = 0;
                int lastBucket = -1;
                int read;
                while ((read = await modelStream.ReadAsync(buffer, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    copied += read;

                    if (total is > 0)
                    {
                        int percent = (int)Math.Clamp(copied * 100 / total.Value, 0, 100);
                        int bucket = percent / 5;
                        if (bucket != lastBucket)
                        {
                            lastBucket = bucket;
                            StatusChanged?.Invoke($"Downloading speech model {ModelName}: {percent}%");
                        }
                    }
                }
            }

            File.Move(tempPath, modelPath, overwrite: true);
            StatusChanged?.Invoke($"Speech model {ModelName} ready.");
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
            throw;
        }
    }

    private static string ResolvePrompt()
    {
        var custom = Environment.GetEnvironmentVariable("DESKPILOT_WHISPER_PROMPT");
        if (!string.IsNullOrWhiteSpace(custom))
            return custom.Trim();

        return "Indian English speaker. Desktop commands: " +
               "open Notepad, open Calculator, open Chrome, open WhatsApp Web, " +
               "send a message to Vivek, type hello world, scroll down, click, press Enter, " +
               "search on Google, open the browser, go back, new tab. " +
               "Names: Vivek, Priya, Ananya, Rahul, Amit, Sharma, Patel, Singh, Kumar.";
    }

    private (string Path, GgmlType Type, string Name) ResolveModel()
    {
        var explicitPath = Environment.GetEnvironmentVariable("DESKPILOT_WHISPER_MODEL");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var name = Path.GetFileName(explicitPath);
            return (explicitPath, GuessType(name), name);
        }

        var requested = (Environment.GetEnvironmentVariable("DESKPILOT_WHISPER_MODEL_SIZE") ?? "small.en").Trim();
        var (type, fileName) = requested.ToLowerInvariant() switch
        {
            "tiny.en" or "tiny-en" => (GgmlType.TinyEn, "ggml-tiny.en.bin"),
            "base.en" or "base-en" => (GgmlType.BaseEn, "ggml-base.en.bin"),
            "base" => (GgmlType.Base, "ggml-base.bin"),
            "small" => (GgmlType.Small, "ggml-small.bin"),
            "medium.en" or "medium-en" => (GgmlType.MediumEn, "ggml-medium.en.bin"),
            _ => (GgmlType.SmallEn, "ggml-small.en.bin"),
        };

        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeskPilot",
            "models");
        return (Path.Combine(dir, fileName), type, fileName.Replace("ggml-", "").Replace(".bin", ""));
    }

    private static GgmlType GuessType(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        if (lower.Contains("tiny"))
            return GgmlType.Tiny;
        if (lower.Contains("base"))
            return GgmlType.Base;
        if (lower.Contains("medium"))
            return GgmlType.Medium;
        if (lower.Contains("small.en"))
            return GgmlType.SmallEn;
        return GgmlType.Small;
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null && !_disposed)
            Failed?.Invoke(e.Exception);
    }

    private static double ComputeRms(byte[] buffer, int bytesRecorded)
    {
        int samples = bytesRecorded / 2;
        if (samples == 0)
            return 0;

        double sum = 0;
        int end = samples * 2;
        for (int i = 0; i < end; i += 2)
        {
            short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
            sum += sample * (double)sample;
        }

        return Math.Sqrt(sum / samples) / 32768.0;
    }

    private static byte[] BuildWav(byte[] pcm)
    {
        using var ms = new MemoryStream(44 + pcm.Length);
        using var writer = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + pcm.Length);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)Channels);
        writer.Write(SampleRate);
        writer.Write(BytesPerSecond);
        writer.Write((short)(Channels * BitsPerSample / 8));
        writer.Write((short)BitsPerSample);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(pcm.Length);
        writer.Write(pcm);
        writer.Flush();

        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _paused = true;
        _suspended = true;

        if (_waveIn is not null)
        {
            _waveIn.DataAvailable -= OnDataAvailable;
            _waveIn.RecordingStopped -= OnRecordingStopped;
            try
            {
                _waveIn.StopRecording();
            }
            catch
            {
                // Ignore devices that are already gone.
            }
            _waveIn.Dispose();
            _waveIn = null;
        }

        _processor?.Dispose();
        _processor = null;
        _factory?.Dispose();
        _factory = null;
    }
}
