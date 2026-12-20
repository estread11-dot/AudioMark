using System.IO;
using System.Net.Http;
using NAudio.Wave;
using SherpaOnnx;

namespace AudioMark.App;

/// <summary>Естественный голос (Piper, модель VITS) для sherpa-onnx. Работает локально, на процессоре.</summary>
public sealed record NeuralVoiceInfo(string Key, string Title, string Folder, string ModelFile, string Url, string License, string Speaker = "")
{
    private const string SileroUrl = "https://models.silero.ai/models/tts/ru/v5_ru.pt";
    private const string SileroLicense = "CC BY-NC 4.0 — только некоммерческое использование";

    /// <summary>Голос Silero: модель PyTorch, работает через установленный Python. Один файл на все пять голосов.</summary>
    public bool IsSilero => Speaker.Length > 0;
    public int SizeMb => IsSilero ? 145 : 64;
    public string Engine => IsSilero ? "Silero" : "Piper";

    public static readonly NeuralVoiceInfo[] All =
    [
        new("silero:xenia", "Ксения (женский)", "silero", "v5_ru.pt", SileroUrl, SileroLicense, "xenia"),
        new("silero:kseniya", "Ксения 2 (женский)", "silero", "v5_ru.pt", SileroUrl, SileroLicense, "kseniya"),
        new("silero:baya", "Бая (женский)", "silero", "v5_ru.pt", SileroUrl, SileroLicense, "baya"),
        new("silero:eugene", "Евгений (мужской)", "silero", "v5_ru.pt", SileroUrl, SileroLicense, "eugene"),
        new("silero:aidar", "Айдар (мужской)", "silero", "v5_ru.pt", SileroUrl, SileroLicense, "aidar"),
        new("piper:ruslan", "Руслан (мужской)", "vits-piper-ru_RU-ruslan-medium", "ru_RU-ruslan-medium.onnx",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/vits-piper-ru_RU-ruslan-medium.tar.bz2", "CC BY-NC-SA 4.0 — только некоммерческое использование"),
        new("piper:irina", "Ирина (женский)", "vits-piper-ru_RU-irina-medium", "ru_RU-irina-medium.onnx",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/vits-piper-ru_RU-irina-medium.tar.bz2", "см. MODEL_CARD в папке голоса"),
        new("piper:dmitri", "Дмитрий (мужской)", "vits-piper-ru_RU-dmitri-medium", "ru_RU-dmitri-medium.onnx",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/vits-piper-ru_RU-dmitri-medium.tar.bz2", "см. MODEL_CARD в папке голоса"),
        new("piper:denis", "Денис (мужской)", "vits-piper-ru_RU-denis-medium", "ru_RU-denis-medium.onnx",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/vits-piper-ru_RU-denis-medium.tar.bz2", "см. MODEL_CARD в папке голоса"),
    ];

    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioMark", "tts");
    public string Dir => Path.Combine(Root, Folder);
    public bool Installed => IsSilero ? File.Exists(Path.Combine(Dir, ModelFile)) : File.Exists(Path.Combine(Dir, ModelFile)) && File.Exists(Path.Combine(Dir, "tokens.txt")) && Directory.Exists(Path.Combine(Dir, "espeak-ng-data"));
    public static NeuralVoiceInfo? Find(string key) => All.FirstOrDefault(v => v.Key == key);

    /// <summary>Скачивает и распаковывает голос (по явной команде пользователя). Неполная загрузка не остаётся.</summary>
    public async Task DownloadAsync(IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Root);
        if (IsSilero && SileroEngine.FindPython() is null) throw new InvalidOperationException(SileroEngine.NoPythonMessage);
        Directory.CreateDirectory(Dir);
        string archive = IsSilero ? Path.Combine(Dir, ModelFile + ".part") : Path.Combine(Root, Folder + ".tar.bz2.part");
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var resp = await http.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? SizeMb * 1_000_000L;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = File.Create(archive))
            {
                var buf = new byte[1 << 18];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    done += n;
                    progress?.Report(Math.Min(0.97, (double)done / total));
                }
            }
            if (IsSilero)
            {
                File.Move(archive, Path.Combine(Dir, ModelFile), true);
                progress?.Report(1);
                return;
            }
            // распаковка системным tar (входит в Windows 10 и 11)
            var tar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe");
            var r = await AudioMark.Core.ProcessRunner.RunAsync(tar, ["-xjf", archive, "-C", Root], ct).ConfigureAwait(false);
            if (r.ExitCode != 0 || !Installed) throw new InvalidOperationException("Не удалось распаковать голос: " + AudioMark.Core.ProcessRunner.LastLines(r.StdErr, 2));
            progress?.Report(1);
        }
        finally
        {
            try { if (File.Exists(archive)) File.Delete(archive); } catch (IOException) { /* не критично */ }
        }
    }
}

/// <summary>
/// Чтение текста естественным голосом. Фразы синтезируются по очереди в фоне и сразу уходят в звуковой буфер,
/// поэтому речь начинается после первой фразы, а не после всего текста. По числу проигранных отсчётов
/// определяется, какая фраза и какое слово звучат сейчас.
/// </summary>
public sealed class NeuralSpeaker : IDisposable
{
    /// <summary>Фраза для чтения: текст и какие слова отрезка она покрывает.</summary>
    public sealed record Phrase(string Text, int FirstWord, int[] WordLengths);

    private sealed record Chunk(long Start, long Length, Phrase Phrase);

    private static OfflineTts? _engine;
    private static string? _engineKey;
    private static readonly object EngineLock = new();

    private readonly List<Chunk> _chunks = new();
    private WaveOutEvent? _out;
    private BufferedWaveProvider? _buffer;
    private CancellationTokenSource? _cts;
    private volatile bool _generationDone;
    private int _sampleRate = 22050;
    private float _volume = 1f;

    public bool IsActive => _cts is not null;
    public bool Paused => _out?.PlaybackState == PlaybackState.Paused;
    public string? Error { get; private set; }

    /// <summary>Чтение закончено: все фразы синтезированы и проиграны.</summary>
    public bool Finished => IsActive && _generationDone && _buffer is { BufferedBytes: 0 };

    public float Volume
    {
        get => _volume;
        set { _volume = Math.Clamp(value, 0f, 1f); if (_out is not null) _out.Volume = _volume; }
    }

    private static OfflineTts Engine(NeuralVoiceInfo voice)
    {
        lock (EngineLock)
        {
            if (_engine is not null && _engineKey == voice.Key) return _engine;
            _engine?.Dispose();
            var config = new OfflineTtsConfig();
            config.Model.Vits.Model = Path.Combine(voice.Dir, voice.ModelFile);
            config.Model.Vits.Tokens = Path.Combine(voice.Dir, "tokens.txt");
            config.Model.Vits.DataDir = Path.Combine(voice.Dir, "espeak-ng-data");
            config.Model.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
            config.Model.Provider = "cpu";
            _engine = new OfflineTts(config);
            _engineKey = voice.Key;
            return _engine;
        }
    }

    /// <summary>Синтез одной фразы в отсчёты (для проверки и для воспроизведения).</summary>
    public static (float[] Samples, int SampleRate) Synthesize(NeuralVoiceInfo voice, string text, float speed)
    {
        if (voice.IsSilero) return SileroEngine.Synthesize(voice, text, speed);
        var audio = Engine(voice).Generate(text, speed, 0);
        return (audio.Samples, audio.SampleRate);
    }

    public void Start(NeuralVoiceInfo voice, IReadOnlyList<Phrase> phrases, float speed)
    {
        Stop();
        Error = null;
        _generationDone = false;
        lock (_chunks) _chunks.Clear();
        var cts = _cts = new CancellationTokenSource();
        Task.Run(() =>
        {
            try
            {
                long pos = 0;
                foreach (var phrase in phrases)
                {
                    if (cts.IsCancellationRequested) return;
                    var (samples, rate) = Synthesize(voice, phrase.Text, speed);
                    if (cts.IsCancellationRequested) return;
                    if (_buffer is null)
                    {
                        _sampleRate = rate;
                        _buffer = new BufferedWaveProvider(new WaveFormat(rate, 16, 1)) { BufferDuration = TimeSpan.FromSeconds(90), DiscardOnBufferOverflow = false, ReadFully = true };
                        _out = new WaveOutEvent { DesiredLatency = 150 };
                        _out.Init(_buffer);
                        _out.Volume = _volume;
                        _out.Play();
                    }
                    var bytes = new byte[samples.Length * 2];
                    for (int i = 0; i < samples.Length; i++)
                    {
                        short v = (short)(Math.Clamp(samples[i], -1f, 1f) * 32767);
                        bytes[2 * i] = (byte)v;
                        bytes[2 * i + 1] = (byte)(v >> 8);
                    }
                    // не забегаем далеко вперёд: буфер держит не больше ~40 секунд речи
                    while (!cts.IsCancellationRequested && _buffer.BufferedDuration.TotalSeconds > 40) Thread.Sleep(100);
                    if (cts.IsCancellationRequested) return;
                    lock (_chunks) _chunks.Add(new Chunk(pos, samples.Length, phrase));
                    _buffer.AddSamples(bytes, 0, bytes.Length);
                    pos += samples.Length;
                }
                _generationDone = true;
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                _generationDone = true;
            }
        });
    }

    /// <summary>Номер слова отрезка, которое звучит сейчас (−1 — чтение ещё не началось).</summary>
    public int CurrentWord
    {
        get
        {
            if (_out is null) return -1;
            long played = _out.GetPosition() / 2;
            Chunk? cur = null;
            lock (_chunks)
            {
                foreach (var c in _chunks) { if (c.Start <= played) cur = c; else break; }
            }
            if (cur is null) return -1;
            // внутри фразы слово определяется по доле проигранного, пропорционально длине слов
            double frac = Math.Clamp((double)(played - cur.Start) / Math.Max(1, cur.Length), 0, 0.9999);
            var lens = cur.Phrase.WordLengths;
            double total = Math.Max(1, lens.Sum(l => l + 1)), acc = 0;
            for (int i = 0; i < lens.Length; i++)
            {
                acc += lens[i] + 1;
                if (frac * total < acc) return cur.Phrase.FirstWord + i;
            }
            return cur.Phrase.FirstWord + Math.Max(0, lens.Length - 1);
        }
    }

    public void Pause() => _out?.Pause();
    public void Resume() => _out?.Play();

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        var o = _out;
        _out = null;
        _buffer = null;
        if (o is not null)
        {
            try { o.Stop(); } catch (Exception) { /* устройство недоступно */ }
            o.Dispose();
        }
    }

    public void Dispose() => Stop();
}

/// <summary>
/// Голоса Silero. Модель распространяется только как пакет PyTorch, поэтому синтез идёт в отдельном процессе Python
/// (нужен установленный Python с пакетом torch). Процесс запускается один раз и держит модель в памяти:
/// на вход — строки JSON, на выход — отсчёты 16 бит.
/// </summary>
public static class SileroEngine
{
    public const int SampleRate = 48000;
    public const string NoPythonMessage = "Для голосов Silero нужен Python с пакетами PyTorch и SciPy (команда установки: pip install torch scipy). На этом компьютере он не найден.";

    private const string Script = """
import sys, json, struct, html
out = sys.stdout.buffer
def fail(msg):
    b = str(msg).encode('utf-8')
    out.write(struct.pack('<i', -1)); out.write(struct.pack('<i', len(b))); out.write(b); out.flush()
try:
    import torch
    torch.set_num_threads(max(1, min(6, (torch.get_num_threads() or 4))))
    model = torch.package.PackageImporter(sys.argv[1]).load_pickle('tts_models', 'model')
    model.to(torch.device('cpu'))
    out.write(struct.pack('<i', 0)); out.flush()
except Exception as e:
    fail(e); sys.exit(1)
for line in sys.stdin.buffer:
    line = line.decode('utf-8').strip()
    if not line: continue
    try:
        q = json.loads(line)
        rate = q.get('rate', 'medium')
        if rate == 'medium':
            a = model.apply_tts(text=q['text'], speaker=q['speaker'], sample_rate=48000)
        else:
            ssml = '<speak><prosody rate="' + rate + '">' + html.escape(q['text']) + '</prosody></speak>'
            a = model.apply_tts(ssml_text=ssml, speaker=q['speaker'], sample_rate=48000)
        pcm = (a.clamp(-1, 1) * 32767).to(torch.int16).numpy().tobytes()
        out.write(struct.pack('<i', len(pcm) // 2)); out.write(pcm); out.flush()
    except Exception as e:
        fail(e)
""";

    private static readonly object Gate = new();
    private static System.Diagnostics.Process? _proc;
    private static string? _python;
    private static bool _pythonChecked;

    /// <summary>Python, в котором есть torch и scipy (ищется в PATH; заглушка Магазина Windows пропускается).</summary>
    public static string? FindPython()
    {
        lock (Gate)
        {
            if (_pythonChecked) return _python;
            _pythonChecked = true;
            var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var d in dirs)
            {
                if (d.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
                string exe;
                try { exe = Path.Combine(d, "python.exe"); if (!File.Exists(exe)) continue; }
                catch (ArgumentException) { continue; }
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    // без «-I»: torch часто установлен в пользовательскую папку пакетов, которую изолированный режим отключает
                    psi.WorkingDirectory = Environment.SystemDirectory;
                    psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("import torch, scipy");
                    using var p = System.Diagnostics.Process.Start(psi)!;
                    p.StandardOutput.ReadToEndAsync(); p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(60000)) { try { p.Kill(); } catch (Exception) { /* уже завершён */ } continue; }
                    if (p.ExitCode == 0) return _python = exe;
                }
                catch (Exception) { /* этот Python не запускается — пробуем следующий */ }
            }
            return null;
        }
    }

    private static string RateName(float speed) => speed < 0.7f ? "x-slow" : speed < 0.95f ? "slow" : speed <= 1.1f ? "medium" : speed <= 1.5f ? "fast" : "x-fast";

    private static void ReadExact(Stream s, byte[] buf, int count)
    {
        int got = 0;
        while (got < count)
        {
            int n = s.Read(buf, got, count - got);
            if (n <= 0) throw new InvalidOperationException("Процесс Silero завершился: " + (_proc is { HasExited: true } ? "код " + _proc.ExitCode : "нет данных"));
            got += n;
        }
    }

    /// <summary>Читает ответ процесса: число отсчётов (или −1 и текст ошибки).</summary>
    private static short[] ReadReply(Stream s)
    {
        var head = new byte[4];
        ReadExact(s, head, 4);
        int n = BitConverter.ToInt32(head, 0);
        if (n < 0)
        {
            ReadExact(s, head, 4);
            var msg = new byte[Math.Clamp(BitConverter.ToInt32(head, 0), 0, 1 << 16)];
            ReadExact(s, msg, msg.Length);
            throw new InvalidOperationException("Silero: " + System.Text.Encoding.UTF8.GetString(msg));
        }
        var raw = new byte[n * 2];
        ReadExact(s, raw, raw.Length);
        var pcm = new short[n];
        Buffer.BlockCopy(raw, 0, pcm, 0, raw.Length);
        return pcm;
    }

    public static (float[] Samples, int SampleRate) Synthesize(NeuralVoiceInfo voice, string text, float speed)
    {
        string python = FindPython() ?? throw new InvalidOperationException(NoPythonMessage);
        lock (Gate)
        {
            try
            {
                if (_proc is null || _proc.HasExited)
                {
                    _proc?.Dispose();
                    string script = Path.Combine(voice.Dir, "silero_tts.py");
                    File.WriteAllText(script, Script, new System.Text.UTF8Encoding(false));
                    var psi = new System.Diagnostics.ProcessStartInfo(python) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    psi.WorkingDirectory = voice.Dir;
                    psi.ArgumentList.Add(script); psi.ArgumentList.Add(Path.Combine(voice.Dir, voice.ModelFile));
                    _proc = System.Diagnostics.Process.Start(psi)!;
                    _proc.ErrorDataReceived += (_, _) => { };
                    _proc.BeginErrorReadLine();
                    ReadReply(_proc.StandardOutput.BaseStream); // модель загружена
                }
                string line = System.Text.Json.JsonSerializer.Serialize(new { text, speaker = voice.Speaker, rate = RateName(speed) }) + "\n";
                var bytes = System.Text.Encoding.UTF8.GetBytes(line);
                _proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                _proc.StandardInput.BaseStream.Flush();
                var pcm = ReadReply(_proc.StandardOutput.BaseStream);
                var samples = new float[pcm.Length];
                for (int i = 0; i < pcm.Length; i++) samples[i] = pcm[i] / 32768f;
                return (samples, SampleRate);
            }
            catch (IOException ex)
            {
                Shutdown();
                throw new InvalidOperationException("Процесс Silero недоступен: " + ex.Message);
            }
        }
    }

    /// <summary>Завершает вспомогательный процесс (при закрытии плеера).</summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            var p = _proc;
            _proc = null;
            if (p is null) return;
            try { if (!p.HasExited) p.Kill(); } catch (Exception) { /* уже завершён */ }
            p.Dispose();
        }
    }
}
