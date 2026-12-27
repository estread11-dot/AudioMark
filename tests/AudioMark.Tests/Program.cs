// Автотесты ядра AudioMark на синтетических материалах (личные записи не используются).
// Запуск: dotnet run -c Release --project tests/AudioMark.Tests [-- --perf]
using System.Diagnostics;
using System.Text;
using AudioMark.Core;
using AudioMark.Core.Telegram;
using AudioMark.Tests;

Console.OutputEncoding = Encoding.UTF8;
bool perf = args.Contains("--perf");
string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
string data = Path.Combine(root, "tests", "data");
string outDir = Path.Combine(data, "out");
Directory.CreateDirectory(data);
if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
Directory.CreateDirectory(outDir);
AudioCache.Root = Path.Combine(data, "cache");

int ytArg = Array.IndexOf(args, "--yt");
if (ytArg >= 0)
{
    // Проверка получения сведений по ссылке (только метаданные, без скачивания).
    Console.WriteLine("  в PATH для yt-dlp нет ссылок-переходов: " + !YtDlp.SafePath().Split(';').Any(p => new DirectoryInfo(p).Attributes.HasFlag(FileAttributes.ReparsePoint)) +
                      "; папка Codex исключена: " + !YtDlp.SafePath().Contains("Codex", StringComparison.OrdinalIgnoreCase));
    var yi = await YtDlp.FetchInfoAsync(args[ytArg + 1], default);
    Console.WriteLine($"{yi.Title} · {yi.Uploader} · {TimeFmt.Hms(yi.Duration)}");
    foreach (var f in yi.AudioFormats.Take(6)) Console.WriteLine("  " + f);
    Console.WriteLine($"  авторские: {yi.AuthorSubLang ?? "нет"}; автоматические: {yi.AutoSubLang ?? "нет"}; перевод: {yi.AutoIsTranslation}");
    Console.WriteLine("  " + yi.SubtitleSummary);
    return 0;
}

if (args.Contains("--lms"))
{
    // Проверка автоматического включения сервера LM Studio и списка его моделей.
    var swL = Stopwatch.StartNew();
    Console.WriteLine($"lms.exe: {LocalAi.LmsPath ?? "не найден"}; сервер до запуска: {await LocalAi.IsLmStudioRunningAsync(default)} ({swL.ElapsedMilliseconds} мс)");
    swL.Restart();
    bool up = await LocalAi.StartLmStudioAsync(default);
    Console.WriteLine($"сервер включён: {up} за {swL.Elapsed.TotalSeconds:0.0} с");
    swL.Restart();
    var all = await LocalAi.ListModelsAsync(default);
    Console.WriteLine($"список моделей за {swL.ElapsedMilliseconds} мс:");
    foreach (var m in all) Console.WriteLine("  " + m);
    return 0;
}
int wlArg = Array.IndexOf(args, "--wordlib");
if (wlArg >= 0)
{
    // Сквозная проверка времени слов: запись + расшифровка с пословным временем → экспорт отрезка → папка для плеера.
    string wavW = args[wlArg + 1], subW = args[wlArg + 2], outW = args[wlArg + 3];
    AudioCache.Root = Path.Combine(Path.GetDirectoryName(wavW)!, "cache");
    using var dW = await Document.ImportAsync(wavW, subW, SubtitleKind.Manual, null, default);
    Console.WriteLine($"реплик: {dW.State.Cues.Length}, со временем слов: {dW.State.Cues.Count(c => c.Words is not null)}");
    if (Directory.Exists(outW)) Directory.Delete(outW, true);
    int rW = dW.SampleRate;
    var planW2 = FragmentSaver.Plan(dW.State, rW, 9L * rW, 45L * rW, "Вопрос про холодный душ", "Встреча с подписчиками", outW, outW, new EncodeSettings(), new TextOptions { Txt = true, Vtt = true }, SubtitleKind.Manual, sourceUrl: "https://www.youtube.com/watch?v=aqz-KE-bpKQ");
    await FragmentSaver.SaveAsync(planW2, dW.State, dW.Pcm, new EncodeSettings(), null, null, default);
    var libW = TrackLibrary.Scan([outW]);
    Console.WriteLine($"в библиотеке: {libW.Count}; точное время слов: {libW[0].HasWordTimings}; первые слова: {string.Join(" ", libW[0].Cues.SelectMany(c => c.WordsOrEstimate()).Take(6).Select(w => $"{w.Text}@{w.Time:0.00}"))}");
    return 0;
}
int rrArg = Array.IndexOf(args, "--asr-range");
if (rrArg >= 0)
{
    // Сквозная проверка: распознаётся только участок записи, текст со временем слов ложится на этот участок проекта.
    string wavR = args[rrArg + 1];
    double fromR = double.Parse(args[rrArg + 2], System.Globalization.CultureInfo.InvariantCulture), toR = double.Parse(args[rrArg + 3], System.Globalization.CultureInfo.InvariantCulture);
    AudioCache.Root = Path.Combine(Path.GetTempPath(), "audiomark-asr-range-cache");
    string exeR = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "AudioMark.App", "bin", "Debug", "net10.0-windows", "transcriber", Transcriber.ExeName);
    if (File.Exists(exeR)) Transcriber.ExeOverride = Path.GetFullPath(exeR);
    using var dR = await Document.ImportAsync(wavR, null, SubtitleKind.None, null, default);
    int rR = dR.SampleRate;
    long aR = (long)(fromR * rR), bR = Math.Min(dR.State.Length, (long)(toR * rR));
    var swR = System.Diagnostics.Stopwatch.StartNew();
    var rawR = await dR.RecognizeRangeAsync(dR.State, aR, bR, Transcriber.Engines[0], null, default);
    dR.ApplyRecognized(aR, bR, rawR);
    Console.WriteLine($"участок {fromR}–{toR} с распознан за {swR.Elapsed.TotalSeconds:0.0} с; реплик: {dR.State.Cues.Length}; все в участке: {dR.State.Cues.All(c => c.Start >= aR && c.End <= bR)}; у всех время слов: {dR.State.Cues.All(c => c.Words is { Count: > 0 })}");
    foreach (var c in dR.State.Cues) Console.WriteLine($"  {TimeFmt.HmsMs(dR.ToSec(c.Start))} {c.Text}  [{string.Join(" ", c.Words!.Take(3).Select(w => $"{w.Text}@{dR.ToSec(c.Start + w.Offset):0.00}"))} …]");
    dR.Undo();
    Console.WriteLine($"после Ctrl+Z реплик: {dR.State.Cues.Length}");
    return 0;
}
int asrArg = Array.IndexOf(args, "--asr");
if (asrArg >= 0)
{
    // Проверка распознавания речи: --asr <звуковой файл> [parakeet|gigaam [папка компонентов]]
    string rootA = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    Transcriber.ExeOverride = Path.Combine(rootA, "build", "Debug", "transcriber", Transcriber.ExeName);
    if (args.Length > asrArg + 3)
    {
        Transcriber.SpeechRoot = args[asrArg + 3];
        using var httpA = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        var engA = Transcriber.Engines.First(e => e.Key == args[asrArg + 2]);
        await SpeechSetup.InstallAsync([engA.Key == "gigaam" ? SpeechSetup.GigaAmModel : SpeechSetup.ParakeetModel], Transcriber.SpeechRoot, httpA, null, default);
    }
    var eng = Transcriber.Engines.First(e => e.Key == (args.Length > asrArg + 2 ? args[asrArg + 2] : "parakeet"));
    Console.WriteLine($"Движок: {eng.Key}; не хватает: {(Transcriber.Missing(eng) is { Count: > 0 } ms ? string.Join("; ", ms) : "ничего")}");
    Console.WriteLine($"  модель: {Transcriber.ModelDir(eng)}\n  библиотеки: {Transcriber.RuntimeDir}\n  cuBLAS: {Transcriber.CublasDir}");
    var infoA = await MediaInfo.ProbeAsync(args[asrArg + 1]);
    string outA = Path.Combine(Path.GetDirectoryName(args[asrArg + 1])!, Path.GetFileNameWithoutExtension(args[asrArg + 1]) + $".{eng.Key}.srt");
    var swA = Stopwatch.StartNew();
    string lastA = "";
    int nA = await Transcriber.TranscribeAsync(infoA, eng, outA, Path.Combine(Path.GetDirectoryName(args[asrArg + 1])!, "asr-work"),
        new SyncProgress2(p => { if (p.Message is not null && p.Message != lastA && !p.Message.StartsWith("Распознавание речи:")) { lastA = p.Message; Console.WriteLine("  · " + p.Message); } }), default);
    Console.WriteLine($"Готово за {swA.Elapsed.TotalSeconds:0.0} с (запись {TimeFmt.Hms(infoA.Duration)}): {nA} фраз");
    foreach (var c in SubtitleParser.ParseFile(outA).Take(12)) Console.WriteLine($"  {TimeFmt.HmsMs(c.Start)} – {TimeFmt.HmsMs(c.End)}  {c.Text}");
    return 0;
}
int aiArg = Array.IndexOf(args, "--ai");
if (aiArg >= 0)
{
    // Проверка локальной модели на выдуманной расшифровке «вопрос — ответ» в стиле автосубтитров.
    string[] blocks =
    [
        "всем добрый вечер друзья начинаем нашу встречу сегодня у нас накопилось много вопросов от подписчиков я постараюсь ответить на большинство из них времени у нас около часа так что давайте не будем тянуть и сразу перейдём к делу",
        "итак первый вопрос пишет андрей как вы считаете стоит ли начинать утро с холодного душа или это больше вредит чем помогает ну смотрите андрей тут всё зависит от того как вы себя чувствуете если сердце здоровое то контраст вполне полезен он бодрит и тренирует сосуды но начинать нужно постепенно не с ледяной воды а просто чуть прохладнее чем обычно и я бы не советовал делать это сразу после сна дайте телу проснуться минут десять пятнадцать кстати я сам пробовал несколько лет назад и первое время было тяжело но потом привык а вот если есть проблемы с давлением тогда сначала к врачу это важно",
        "хорошо идём дальше следующий вопрос от марины она спрашивает как заставить себя читать книги каждый день если вечером нет сил марина тут не надо себя заставлять это главная ошибка когда мы превращаем чтение в обязанность оно перестаёт радовать попробуйте читать по десять минут утром за кофе или в транспорте небольшими порциями и выбирайте то что действительно интересно а не то что надо например я долго не мог читать философию пока не нашёл автора который пишет живым языком и ещё один приём положите книгу туда где обычно лежит телефон это работает удивительно хорошо",
        "так теперь вопрос который задавали сразу несколько человек что делать если совсем пропала мотивация к работе ну это большая тема давайте по порядку во первых мотивация это не то что есть или нет она приходит и уходит и это нормально во вторых часто за потерей мотивации стоит усталость а не лень попробуйте вспомнить когда вы последний раз отдыхали по настоящему без телефона без мыслей о делах и в третьих иногда пропадает смысл тогда стоит честно спросить себя а туда ли я иду вот у меня был период когда я полгода не мог заставить себя писать и оказалось что я просто занимался не своим делом",
        "переходим к следующему вопросу игорь пишет посоветуйте как научиться говорить на публике без страха игорь страх никуда не денется и это хорошая новость потому что он даёт энергию задача не убрать страх а научиться с ним работать начните с малого выступайте перед двумя тремя друзьями потом перед десятью и обязательно записывайте себя на видео это неприятно но очень полезно вы увидите что выглядите гораздо увереннее чем чувствуете себя внутри",
        "и последний на сегодня вопрос от светланы как вы относитесь к тому чтобы вести дневник светлана я отношусь к этому очень хорошо сам веду уже много лет дневник помогает разгрузить голову и увидеть свои мысли со стороны не нужно писать красиво пишите как есть три строчки в день уже достаточно главное регулярность ну что друзья на этом всё спасибо за ваши вопросы увидимся через неделю всем пока"
    ];
    var cuesAi = new List<Cue>();
    var truth = new List<double>();
    int rate = 44100, cid = 1;
    double tt = 0;
    foreach (var blk in blocks)
    {
        truth.Add(tt);
        var words = blk.Split(' ');
        for (int i = 0; i < words.Length; i += 6)
        {
            var part = string.Join(' ', words.Skip(i).Take(6));
            double d = Math.Max(1.6, part.Length * 0.065);
            cuesAi.Add(new Cue(cid++, (long)(tt * rate), (long)((tt + d) * rate), part));
            tt += d;
        }
        tt += 1.2;
    }
    var stAi = EditState.Create((long)(tt * rate), cuesAi);
    var models = await LocalAi.ListModelsAsync(default);
    Console.WriteLine("Локальные модели: " + (models.Count == 0 ? "ни один сервер не запущен" : string.Join("; ", models)));
    var modelAi = (args.Length > aiArg + 1 ? models.FirstOrDefault(m => m.Name.Contains(args[aiArg + 1], StringComparison.OrdinalIgnoreCase)) : null) ?? models.FirstOrDefault();
    if (modelAi is null) { Console.WriteLine("Нет доступной модели."); return 1; }
    Console.WriteLine($"Модель: {modelAi}; текст: {TimeFmt.Hms(tt)}, реплик {cuesAi.Count}, строк {AiSegmenter.BuildLines(stAi, rate, 0, stAi.Length).Count}");
    Console.WriteLine("Настоящие начала вопросов: " + string.Join(", ", truth.Skip(1).Select(x => TimeFmt.Hms(x))));
    var swAi = Stopwatch.StartNew();
    var found = await AiSegmenter.FindQuestionsAsync(stAi, rate, 0, stAi.Length, modelAi, null, default);
    Console.WriteLine($"Найдено отрезков: {found.Count} за {swAi.Elapsed.TotalSeconds:0.0} с");
    foreach (var g in found) Console.WriteLine($"  {TimeFmt.Hms((double)g.Start / rate)} – {TimeFmt.Hms((double)g.End / rate)}  {g.Title}");
    int hit = truth.Skip(1).Count(x => found.Any(g => Math.Abs((double)g.Start / rate - x) <= 15));
    Console.WriteLine($"Совпало начал вопросов (±15 с): {hit} из {truth.Count - 1}; лишних: {found.Count(g => g.Title != "Вступление" && !truth.Skip(1).Any(x => Math.Abs((double)g.Start / rate - x) <= 15))}");
    return 0;
}

int passed = 0, failed = 0;
void Check(bool cond, string name, string? detail = null)
{
    if (cond) { passed++; Console.WriteLine($"  [OK]   {name}"); }
    else { failed++; Console.WriteLine($"  [FAIL] {name}{(detail is null ? "" : " — " + detail)}"); }
}
void Section(string s) => Console.WriteLine("\n== " + s);

async Task Gen(string path, string lavfi, string codecArgs)
{
    if (File.Exists(path)) return;
    Console.WriteLine("  генерация " + Path.GetFileName(path) + " …");
    var a = new List<string> { "-y", "-v", "error", "-f", "lavfi", "-i", lavfi };
    a.AddRange(codecArgs.Split(' '));
    a.Add(path);
    var r = await ProcessRunner.RunAsync(Tools.Ffmpeg, a, default);
    if (r.ExitCode != 0) throw new Exception("ffmpeg: " + r.StdErr);
}

string Speechy(int seconds, int rate) =>
    $"aevalsrc='0.45*sin(2*PI*(150+40*sin(2*PI*t/7))*t)*(0.55+0.45*sin(2*PI*0.4*t))*gt(sin(2*PI*t/11)\\,-0.6)':s={rate}:d={seconds}";

void WriteSrt(string path, int seconds, int step = 5)
{
    if (File.Exists(path)) return;
    var sb = new StringBuilder();
    int n = 1;
    for (int t = 0; t + step <= seconds; t += step, n++)
    {
        sb.Append(n).Append('\n');
        sb.Append(TimeFmt.HmsMs(t, ',')).Append(" --> ").Append(TimeFmt.HmsMs(t + step - 0.5, ',')).Append('\n');
        sb.Append($"Реплика {n}: лектор говорит о теме номер {n}, время {TimeFmt.Hms(t)}").Append("\n\n");
    }
    File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
}

// ---------- материалы ----------
Section("Тестовые материалы");
string lecture = Path.Combine(data, "Тестовая лекция.m4a");
await Gen(lecture, Speechy(3540, 44100), "-ac 1 -c:a aac -b:a 64k");
WriteSrt(Path.ChangeExtension(lecture, ".srt"), 3540);
string pauseFile = Path.Combine(data, "Пауза.wav");
await Gen(pauseFile, Speechy(300, 22050) + ",volume=enable='between(t,60,200)':volume=0", "-ac 1 -c:a pcm_s16le");
Console.WriteLine("  ffmpeg: " + Tools.Ffmpeg);

// ---------- разбор субтитров ----------
Section("Разбор SRT/VTT");
{
    var srt = SubtitleParser.Parse("1\r\n00:00:01,000 --> 00:00:03,500\r\nПривет, <i>мир</i>\r\nвторая строка\r\n\r\n2\r\n00:01:00,000 --> 00:01:02,000\r\nДалее\r\n");
    Check(srt.Count == 2 && srt[0].Text == "Привет, мир вторая строка" && Math.Abs(srt[0].End - 3.5) < 1e-9 && srt[1].Start == 60, "SRT: время и текст");
    var vtt = SubtitleParser.Parse("WEBVTT\nKind: captions\nLanguage: ru\n\n00:00:00.160 --> 00:00:02.389 align:start position:0%\n \nдобрый<00:00:00.480><c> день</c><00:00:01.000><c> коллеги</c>\n\n00:00:02.389 --> 00:00:02.399 align:start position:0%\nдобрый день коллеги\n \n\n00:00:02.399 --> 00:00:05.000 align:start position:0%\nдобрый день коллеги\nсегодня<00:00:03.000><c> поговорим</c>\n\n");
    Check(vtt.Count == 2 && vtt[0].Text == "добрый день коллеги" && vtt[1].Text == "сегодня поговорим", "VTT: бегущие автосубтитры YouTube без повторов",
        string.Join(" | ", vtt.Select(v => v.Text)));
    Check(TimeFmt.TryParse("47:11", out var t1) && t1 == 2831 && TimeFmt.TryParse("00:48:25", out var t2) && t2 == 2905, "Разбор времени 47:11 и 00:48:25");
}

// ---------- импорт ----------
Section("Импорт M4A + одноимённый SRT");
var sw = Stopwatch.StartNew();
var doc = await Document.ImportAsync(lecture, null, SubtitleKind.None, null, default);
Console.WriteLine($"  импорт 59-мин M4A: {sw.ElapsedMilliseconds} мс; {doc.Audio.Info.Describe()}; {TimeFmt.Hms(doc.Pcm.Duration)}");
int R = doc.SampleRate;
Check(Math.Abs(doc.Pcm.Duration - 3540) < 0.1, "Длительность импортированного звука ≈ 59:00", doc.Pcm.Duration.ToString("0.000"));
Check(doc.State.Cues.Length == 708 && doc.SubtitleKind == SubtitleKind.Manual, "Субтитры найдены автоматически рядом с аудио", doc.State.Cues.Length.ToString());
Check(doc.Peaks.Min[0].Length == (doc.Pcm.Frames + 255) / 256, "Пирамида пиков построена");
var original = doc.State;

// ---------- 1 ----------
Section("1. Удаление 10 секунд сдвигает последующие субтитры ровно на 10 секунд");
{
    long a = 100L * R, b = 110L * R;
    var before = doc.State;
    doc.Apply(EditEngine.Delete(doc.State, a, b), "Удаление");
    var after = doc.State;
    Check(after.Length == before.Length - 10L * R, "Звук стал короче ровно на 10 с");
    bool ok = true;
    foreach (var c in before.Cues.Where(c => c.Start >= b))
    {
        var n = after.Cues.FirstOrDefault(x => x.Id == c.Id);
        if (n is null || n.Start != c.Start - 10L * R || n.End != c.End - 10L * R || n.Text != c.Text) { ok = false; break; }
    }
    Check(ok, "Все последующие реплики сдвинуты ровно на 10 с (с точностью до отсчёта)");
    Check(before.Cues.Where(c => c.End <= a).All(c => after.Cues.Contains(c)), "Предыдущие реплики не изменились");
    Check(!after.Cues.Any(c => c.Text.StartsWith("Реплика 21:") || c.Text.StartsWith("Реплика 22:")), "Текст вырезанного участка удалён");
    Check(after.TimelineToSource(a) == b, "Звук после разреза продолжается с 110-й секунды оригинала");

    // ---------- 4 ----------
    Section("4. Ctrl+Z восстанавливает обе дорожки");
    doc.Undo();
    Check(ReferenceEquals(doc.State, before) && doc.State.Length == before.Length && doc.State.Cues.SequenceEqual(before.Cues), "Одна отмена вернула и звук, и текст");
    doc.Redo();
    Check(ReferenceEquals(doc.State, after), "Повтор возвращает правку");
    doc.Undo();
}

// ---------- 2 ----------
Section("2. Копирование и вставка переносят звук и текст вместе");
{
    long a = 200L * R, b = 215L * R, pos = 1000L * R;
    var clip = EditEngine.Extract(doc.State, a, b);
    Check(clip.Length == 15L * R && clip.Cues.Length == 3 && clip.Segments.Length == 1 && clip.Segments[0].SrcStart == a, "Клип содержит 15 с звука и 3 реплики");
    var before = doc.State;
    doc.Apply(EditEngine.Insert(doc.State, pos, clip), "Вставка");
    var st = doc.State;
    Check(st.Length == before.Length + 15L * R, "Длина увеличилась на 15 с");
    var pasted = st.CuesOverlapping(pos, pos + 15L * R).ToList();
    Check(pasted.Count == 3 && pasted[0].Start == pos && pasted[0].Text.StartsWith("Реплика 41:") && pasted[2].Text.StartsWith("Реплика 43:"), "Текст вставлен с пересчитанными таймкодами");
    Check(st.TimelineToSource(pos) == a && st.TimelineToSource(pos + 15L * R - 1) == b - 1 && st.TimelineToSource(pos + 15L * R) == pos, "Вставленный звук ссылается на тот же участок оригинала");
    var later = before.Cues.First(c => c.Start >= pos);
    Check(st.Cues.First(c => c.Id == later.Id).Start == later.Start + 15L * R, "Последующие реплики сдвинуты на длину вставки");
    var buf1 = new byte[R * doc.Pcm.BytesPerFrame];
    var buf2 = new byte[buf1.Length];
    doc.Pcm.CopyRaw(a, R, buf1);
    doc.Pcm.CopyRaw(st.TimelineToSource(pos), R, buf2);
    Check(buf1.AsSpan().SequenceEqual(buf2), "Отсчёты вставленного звука идентичны скопированным");
    doc.Undo();
}

// ---------- 3 ----------
Section("3. Разрез внутри реплики помечает её для ручной корректировки");
{
    long mid = 302L * R; // реплика 61: 300.0–304.5
    var st = EditEngine.Split(doc.State, mid);
    var parts = st.CuesOverlapping(300L * R, 305L * R).ToList();
    Check(parts.Count == 2 && parts.All(p => p.NeedsReview) && parts[0].End == mid && parts[1].Start == mid && parts[0].Text == parts[1].Text, "Ножницы: две части, обе помечены, текст не выдуман");
    var st2 = EditEngine.Delete(doc.State, 302L * R, 307L * R); // 61 обрезана справа, 62 (305–309.5) обрезана слева
    var c61 = st2.Cues.First(c => c.Text.StartsWith("Реплика 61:"));
    var c62 = st2.Cues.First(c => c.Text.StartsWith("Реплика 62:"));
    Check(c61.NeedsReview && c61.End == 302L * R && c62.NeedsReview && c62.Start == 302L * R, "Вырезание: граничные реплики помечены и обрезаны по времени");
    var st3 = EditEngine.UpdateCue(st2, c61.Id, c61.Start, c61.End, "Исправленный текст", false);
    var fixedCue = st3.Cues.First(c => c.Id == c61.Id);
    Check(fixedCue.Text == "Исправленный текст" && !fixedCue.NeedsReview, "Текст и пометку можно исправить вручную");
    Check(!doc.State.Cues.Any(c => c.NeedsReview), "Исходное состояние не затронуто (неразрушающий монтаж)");
}

// ---------- 5 ----------
Section("5. Длинная пауза не создаёт автоматически новый трек");
{
    using var pd = await Document.ImportAsync(pauseFile, null, SubtitleKind.None, null, default);
    Check(pd.State.Markers.Length == 0 && pd.State.GetTracks().Count == 0 && pd.State.Segments.Length == 1, "140 с тишины: ни одного отрезка программа сама не создаёт");
    Check(pd.SubtitleKind == SubtitleKind.None && pd.State.Cues.Length == 0, "Нет субтитров — редактирование звука не блокируется, текст не выдумывается");
    int pr = pd.SampleRate;
    var s = EditEngine.AddRegion(pd.State, 100L * pr, 150L * pr, "Вторая часть");
    var tr = s.GetTracks();
    Check(tr.Count == 1 && tr[0].Start == 100L * pr && tr[0].End == 150L * pr && tr[0].Name == "Вторая часть", "Две метки дают ровно один отрезок; остальная лекция в список не попадает");
    Check(s.Length == pd.State.Length && s.Segments.SequenceEqual(pd.State.Segments), "Метки ничего не удаляют и не разрезают");
    var id = s.Markers[0].Id;
    s = EditEngine.MoveRegionEdge(s, id, true, 160L * pr);
    s = EditEngine.MoveRegionEdge(s, id, false, 95L * pr);
    s = EditEngine.RenameTrack(s, id, "Ответы");
    Check(s.GetTracks()[0] is { Name: "Ответы" } t0 && t0.Start == 95L * pr && t0.End == 160L * pr, "Метки начала и конца можно передвинуть, отрезок — переименовать");
    var s2 = EditEngine.AddRegion(s, 200L * pr, 220L * pr);
    Check(s2.GetTracks().Count == 2 && s2.GetTracks()[1].Name == "Отрезок 2", "Следующая пара меток даёт второй отрезок");
    var s3 = EditEngine.Delete(s2, 120L * pr, 130L * pr);
    Check(s3.GetTracks()[0].End == 150L * pr && s3.GetTracks()[1].Start == 190L * pr, "После вырезания метки остаются на своём звуке");
    Check(EditEngine.Delete(s2, 190L * pr, 230L * pr).GetTracks().Count == 1, "Отрезок, целиком попавший в вырезанное, исчезает");
    var (up, _) = EditEngine.UpgradeLegacyMarkers([new Marker(1, 50L * pr, "Б"), new Marker(2, 120L * pr, "В")], "Трек 1", pd.State.Length, 3);
    Check(up.Count == 2 && up[0].End == 120L * pr && up[1].End == pd.State.Length, "Проект старой версии: границы превращаются в отрезки");
    Check(EditEngine.RemoveMarker(s, id).GetTracks().Count == 0, "Отрезок можно удалить (звук при этом не удаляется)");}

var enc = new EncodeSettings();
var txt = new TextOptions { Txt = true, Srt = true, Vtt = true };
string audioDir = Path.Combine(outDir, "Аудио"), textDir = Path.Combine(outDir, "Текст");

// ---------- 6 ----------
Section("6. Фрагмент 00:47:11–00:48:25: 74 секунды, одинаковые имена, текст");
{
    long a = 2831L * R, b = 2905L * R;
    var plan = FragmentSaver.Plan(doc.State, R, a, b, "Вопросы слушателей", doc.Title, audioDir, textDir, enc, txt, doc.SubtitleKind);
    Check(Path.GetFileName(plan.AudioPath) == "Вопросы слушателей [00-47-11–00-48-25].m4a", "Имя аудио", Path.GetFileName(plan.AudioPath));
    Check(Path.GetFileName(plan.TextFiles[0].Path) == "Вопросы слушателей [00-47-11–00-48-25].txt", "Имя текста");
    Check(!plan.AllPaths.Any(p => Path.GetFileName(p).Contains(':')), "В именах нет двоеточий");
    var before = doc.State;
    await FragmentSaver.SaveAsync(plan, doc.State, doc.Pcm, enc, null, null, default);
    Check(ReferenceEquals(before, doc.State), "«Сохранить фрагмент» не изменяет лекцию");
    var info = await MediaInfo.ProbeAsync(plan.AudioPath);
    Check(Math.Abs(info.Duration - 74) < 0.06 && info.Codec == "aac" && info.Channels == 1, "Аудио: AAC моно, длительность 74 с", info.Duration.ToString("0.000"));
    Check(info.BitRate is > 30000 and < 80000, $"Предустановка моно: цель 64 кбит/с, фактически {info.BitRate / 1000} кбит/с (синтетический сигнал сжимается сильнее речи)");
    var content = File.ReadAllText(plan.TextFiles[0].Path);
    Check(content.Contains("Исходная лекция: Тестовая лекция") && content.Contains("Фрагмент: Вопросы слушателей") &&
          content.Contains("Исходный диапазон: 00:47:11–00:48:25") && content.Contains("Длительность: 00:01:14"), "TXT: заголовок с названием, диапазоном и длительностью");
    Check(content.Contains("Реплика 568:") && content.Contains("Реплика 581:") && !content.Contains("Реплика 566:") && !content.Contains("Реплика 582:"), "TXT: текст именно выбранного участка");
    var srtCues = SubtitleParser.ParseFile(plan.TextFiles[1].Path);
    Check(srtCues.Count > 10 && srtCues[0].Start < 5 && srtCues[^1].End <= 74.001, "SRT фрагмента: отсчёт от начала фрагмента");
    var tagProbe = await ProcessRunner.RunAsync(Tools.Ffprobe, ["-v", "error", "-show_entries", "format_tags", "-of", "default=nw=1", plan.AudioPath], default);
    Check(tagProbe.StdOut.Contains("Вопросы слушателей") && tagProbe.StdOut.Contains("00:47:11"), "Аудиотеги: название и исходный диапазон");
    Check(plan.ExistingFiles().Count == 4, "Существующие файлы обнаруживаются (для запроса на перезапись)");
}

// ---------- 7 ----------
Section("7. После других монтажных операций исходные таймкоды остаются достоверными");
{
    doc.Apply(EditEngine.Delete(doc.State, 300L * R, 900L * R), "Удаление 10 минут");   // 05:00–15:00
    doc.Apply(EditEngine.Delete(doc.State, 60L * R, 90L * R), "Удаление 30 секунд");     // ещё −30 с
    long shift = 630L * R;
    var plan = FragmentSaver.Plan(doc.State, R, 2831L * R - shift, 2905L * R - shift, "Вопросы слушателей", doc.Title, audioDir, textDir, enc, txt, doc.SubtitleKind);
    Check(Path.GetFileName(plan.AudioPath) == "Вопросы слушателей [00-47-11–00-48-25].m4a", "Тот же материал на новой позиции даёт ОРИГИНАЛЬНЫЙ диапазон", Path.GetFileName(plan.AudioPath));
    Check(plan.TextFiles[0].Content.Contains("Реплика 568:"), "Текст соответствует оригинальному участку");

    // составной фрагмент: захватывает разрез 05:00|15:00
    long cut = 300L * R - 30L * R; // позиция стыка на монтажной шкале
    var plan2 = FragmentSaver.Plan(doc.State, R, cut - 20L * R, cut + 40L * R, "Составной", doc.Title, audioDir, textDir, enc, txt, doc.SubtitleKind);
    var t = plan2.TextFiles[0].Content;
    Check(t.Contains("несмежных участков") && t.Contains("00:04:40–00:05:00") && t.Contains("00:15:00–00:15:40") && t.Contains("Длительность: 00:01:00"),
        "Составной фрагмент: перечислены реальные диапазоны, а не один непрерывный");
    Check(Path.GetFileName(plan2.AudioPath).Contains("2 уч."), "Имя составного фрагмента помечено числом участков", Path.GetFileName(plan2.AudioPath));
}

// ---------- 7б ----------
Section("7б. Субтитры, импортированные ПОСЛЕ монтажа, ложатся на свой звук");
{
    // к этому моменту вырезаны 05:00–15:00 и 01:00–01:30 оригинала
    var edited = doc.State;
    int n = doc.ImportSubtitles(Path.ChangeExtension(lecture, ".srt"));
    var st = doc.State;
    var c568 = st.Cues.First(c => c.Text.StartsWith("Реплика 568:")); // оригинал 47:15
    Check(st.TimelineToSource(c568.Start) == 2835L * R && c568.Start == (2835L - 630) * R, "Реплика стоит на том же звуке, что и в оригинале (со сдвигом на вырезанное)");
    Check(!st.Cues.Any(c => c.Text.StartsWith("Реплика 100:")) && !st.Cues.Any(c => c.Text.StartsWith("Реплика 15:")), "Реплики вырезанных участков не появляются");
    Check(st.Cues.All(c => c.End <= st.Length && c.End > c.Start) && n == st.Cues.Length, "Все реплики в пределах монтажа", n.ToString());
    doc.Undo();
    Check(ReferenceEquals(doc.State, edited), "Импорт субтитров отменяется одним Ctrl+Z");
}

// ---------- 7в ----------
Section("7в. Защищённый файл отрезка .amtrack: звук, текст и ссылка в одном зашифрованном файле");
{
    var before = doc.State;
    var zopt = new TextOptions { Txt = true, Zip = true };
    var plan = FragmentSaver.Plan(doc.State, R, 2000L * R, 2030L * R, "Пакет", doc.Title, audioDir, textDir, enc, zopt, doc.SubtitleKind);
    await FragmentSaver.SaveAsync(plan, doc.State, doc.Pcm, enc, null, null, default);
    Check(plan.ZipPath!.EndsWith("Пакет [00-43-50–00-44-20].amtrack") && File.Exists(plan.ZipPath) && !File.Exists(plan.AudioPath) && plan.TextFiles.Count == 0 &&
          Directory.GetFiles(audioDir, "Пакет [*").Length == 1 && Directory.GetFiles(textDir, "Пакет [*").Length == 0 && ReferenceEquals(before, doc.State),
        "Сохранён один файл .amtrack; отдельных звука и текста рядом нет; лекция не изменена", string.Join(", ", Directory.GetFiles(audioDir, "Пакет*").Select(Path.GetFileName)));
    var rawFile = File.ReadAllBytes(plan.ZipPath);
    string rawText = System.Text.Encoding.UTF8.GetString(rawFile);
    bool opensAsZip = true;
    try { using var z = System.IO.Compression.ZipFile.OpenRead(plan.ZipPath); } catch (InvalidDataException) { opensAsZip = false; }
    Check(!opensAsZip && !rawText.Contains("Реплика") && !rawText.Contains("ftyp") && !rawText.Contains("\"title\""), "Файл не открывается как архив; текста и заголовка звука в открытом виде в нём нет");
    using (var js = System.Text.Json.JsonDocument.Parse(TrackPackage.ReadMeta(plan.ZipPath)))
    {
        var root0 = js.RootElement;
        Check(root0.GetProperty("title").GetString() == "Пакет" && root0.GetProperty("durationSec").GetDouble() == 30 && root0.GetProperty("cues").GetArrayLength() >= 5 &&
              root0.GetProperty("sourceRanges").GetArrayLength() == 1 && root0.GetProperty("cues")[0].GetProperty("text").GetString()!.StartsWith("Реплика"), "Программа читает описание: название, длительность, исходный диапазон и реплики с таймкодами");
    }
    string pkAudio = Path.Combine(outDir, "из пакета.m4a");
    TrackPackage.ExtractAudio(plan.ZipPath, pkAudio);
    Check(Math.Abs((await MediaInfo.ProbeAsync(pkAudio)).Duration - 30) < 0.1, "Звук из файла расшифровывается и воспроизводим");
    var broken = (byte[])rawFile.Clone();
    broken[^100] ^= 0x55;
    string brokenPath = Path.Combine(outDir, "испорченный.amtrack");
    File.WriteAllBytes(brokenPath, broken);
    bool rejected = false;
    try { TrackPackage.ExtractAudio(brokenPath, pkAudio + ".x"); } catch (InvalidDataException) { rejected = true; }
    Check(rejected && TrackLibrary.TryReadPackage(Path.Combine(textDir, "нет.amtrack")) is null, "Изменённый файл отвергается, а не воспроизводится с мусором");
    var pk = doc.Peaks;
    Check(pk.Rms[0].Length == pk.Min[0].Length && pk.Rms[0].Max() > 1000 && Enumerable.Range(0, pk.Rms[0].Length).All(i => pk.Rms[0][i] <= Math.Max(Math.Abs((int)pk.Min[0][i]), Math.Abs((int)pk.Max[0][i])) + 1) && pk.GlobalPeak > 5000, "В кеше волны есть слой средней громкости (не превышает пик)");
}

// ---------- 7в2 ----------
Section("7в2. Пароль на .amtrack: без него файл не открывается, с ним — открывается полностью");
{
    string made = TrackPassword.New();
    Check(made.Replace("-", "").Length == 30 && made != TrackPassword.New() && TrackPassword.Problem(made) is null && TrackPassword.Problem("коротко") is not null
          && TrackPassword.Problem(new string('я', 200)) is null && TrackPassword.Problem(new string('я', 300)) is not null, "Создаётся случайный пароль из 30 знаков; годится и свой, до 256 знаков", made.Length.ToString());

    string lockDir = Path.Combine(outDir, "С паролем"), copyDir = Path.Combine(outDir, "С паролем у слушателя");
    const string own = "Мой длинный пароль ёй 2026";
    var salt = TrackKey.NewSalt();
    var swKey = Stopwatch.StartNew();
    var key = TrackKey.Derive(own, salt);
    long keyMs = swKey.ElapsedMilliseconds;
    var plan = FragmentSaver.Plan(doc.State, R, 2000L * R, 2030L * R, "Секретный", doc.Title, lockDir, lockDir, enc, new TextOptions { Zip = true }, doc.SubtitleKind, key: key);
    await FragmentSaver.SaveAsync(plan, doc.State, doc.Pcm, enc, null, null, default);
    var openPlan = FragmentSaver.Plan(doc.State, R, 2000L * R, 2030L * R, "Обычный", doc.Title, lockDir, lockDir, enc, new TextOptions { Zip = true }, doc.SubtitleKind);
    await FragmentSaver.SaveAsync(openPlan, doc.State, doc.Pcm, enc, null, null, default);
    var bytes = File.ReadAllBytes(plan.ZipPath!);
    string asText = Encoding.UTF8.GetString(bytes);
    // ключ вычисляется здесь независимо от программы
    var secretKey = System.Security.Cryptography.HKDF.Expand(System.Security.Cryptography.HashAlgorithmName.SHA256,
        System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(own, salt, TrackKey.DefaultIterations, System.Security.Cryptography.HashAlgorithmName.SHA256, 32), 32, Encoding.ASCII.GetBytes("AudioMark.Track/v2/data"));
    Check(asText.StartsWith("AMTRACK2") && !asText.Contains("Реплика") && !asText.Contains("Секретный") && !asText.Contains(own) && bytes.AsSpan().IndexOf(secretKey) < 0
          && File.ReadAllBytes(openPlan.ZipPath!).AsSpan().StartsWith("AMTRACK1"u8), "В файле нет ни текста, ни пароля, ни ключа; без пароля формат прежний", $"ключ вычислен за {keyMs} мс");

    TrackPasswords.Set([]);
    bool locked = false, lockedAudio = false;
    try { TrackPackage.ReadMeta(plan.ZipPath!); } catch (TrackLockedException) { locked = true; }
    try { TrackPackage.ExtractAudio(plan.ZipPath!, Path.Combine(outDir, "не должно появиться.m4a")); } catch (TrackLockedException) { lockedAudio = true; }
    var closed = TrackLibrary.Scan([lockDir]);
    var secret = closed.Single(t => t.Locked);
    bool noAudio = false;
    try { TrackLibrary.ResolveAudio(secret, Path.Combine(outDir, "кеш паролей")); } catch (TrackLockedException) { noAudio = true; }
    Check(locked && lockedAudio && noAudio && !File.Exists(Path.Combine(outDir, "не должно появиться.m4a")) && closed.Count == 2 && secret.Title.StartsWith("Секретный [") && secret.Cues.Count == 0 && secret.Files.Count == 1
          && closed.Single(t => !t.Locked).Title == "Обычный", "Без пароля в списке видно только имя файла; текст и звук недоступны; обычные файлы открываются как раньше");

    TrackPasswords.Set(["Мой длинный пароль ёй 2025"]);
    Check(TrackLibrary.TryReadPackage(plan.ZipPath!) is { Locked: true } && !TrackPackage.Opens(plan.ZipPath!, "Мой длинный пароль ёй 2025") && TrackPackage.Opens(plan.ZipPath!, own), "Неверный пароль не подходит, верный — подходит");

    // в сообщении пароль мог обрасти пробелами и переносом строки, а «ё» и «й» — прийти составными знаками
    TrackPasswords.Set(["другой пароль", "  " + own.Normalize(NormalizationForm.FormD)[..12] + "\r\n" + own.Normalize(NormalizationForm.FormD)[12..] + "\n"]);
    var opened = TrackLibrary.TryReadPackage(plan.ZipPath!);
    string sound = opened is null ? "" : TrackLibrary.ResolveAudio(opened, Path.Combine(outDir, "кеш паролей"));
    Check(opened is { Locked: false, Title: "Секретный", HasTimings: true } && Math.Abs((await MediaInfo.ProbeAsync(sound)).Duration - 30) < 0.1, "С паролем открываются название, текст и звук; лишние пробелы не мешают; можно хранить несколько паролей");

    var foreign = (byte[])bytes.Clone();
    foreign[8] ^= 1; // другое число повторов в заголовке
    string foreignPath = Path.Combine(outDir, "чужой заголовок.amtrack");
    File.WriteAllBytes(foreignPath, foreign);
    var bad = (byte[])bytes.Clone();
    bad[^50] ^= 0x55;
    string badPath = Path.Combine(outDir, "испорчен с паролем.amtrack");
    File.WriteAllBytes(badPath, bad);
    bool badRejected = false;
    try { TrackPackage.ExtractAudio(badPath, Path.Combine(outDir, "x.m4a")); } catch (InvalidDataException) { badRejected = true; }
    var huge = (byte[])bytes.Clone();
    BitConverter.GetBytes(int.MaxValue).CopyTo(huge, 8);
    string hugePath = Path.Combine(outDir, "огромное число.amtrack");
    File.WriteAllBytes(hugePath, huge);
    var swHuge = Stopwatch.StartNew();
    bool hugeRejected = TrackLibrary.TryReadPackage(hugePath) is null && swHuge.ElapsedMilliseconds < 500;
    Check(TrackLibrary.TryReadPackage(foreignPath) is { Locked: true } && badRejected && hugeRejected, "Изменённые файлы отвергаются; файл с огромным числом повторов не вешает программу");

    // «облако»: телефон получает файл, но без пароля не открывает
    TrackPasswords.Set([]);
    string cloudCode = Cloud.NewCode();
    using (var srv = new CloudServer(() => TrackLibrary.Scan([lockDir]), cloudCode, port: 0, discoverable: false))
    {
        srv.Start();
        var got = await CloudClient.SyncAsync(cloudCode, "127.0.0.1:" + srv.Port, copyDir, null, default, srv.Port);
        bool stillLocked = TrackLibrary.Scan([copyDir]).Count(t => t.Locked) == 1;
        TrackPasswords.Set([own]);
        Check(got.Downloaded == 2 && stillLocked && TrackLibrary.Scan([copyDir]).All(t => !t.Locked), "Синхронизация переносит закрытый файл как есть; открывается он только с паролем", got.Downloaded.ToString());
    }

    string qr = TrackPassword.Link(own);
    Check(TrackPassword.TryParseLink(qr, out var fromQr) && fromQr == own && !TrackPassword.TryParseLink(Cloud.PairingLink(cloudCode, []), out _) && !Cloud.TryParsePairing(qr, out _, out _)
          && !TrackPassword.TryParseLink("audiomark://key?p=abc", out _), "QR-код передаёт пароль и не путается с QR-кодом облака");
    TrackPasswords.Set([]);
}

// ---------- 7о ----------
Section("7о. Метка на ходу встаёт в паузу; в файл не попадает звук за меткой; следы экспорта");
{
    // речь (тон с дрожанием), паузы: 10.0–10.7 (между ответом и новым вопросом), 11.0–11.25 (короткая, после первого слова вопроса)
    string talk = Path.Combine(data, "Паузы.wav");
    await Gen(talk, "aevalsrc='(0.3*sin(2*PI*180*t)*(0.6+0.4*sin(2*PI*5*t))*(lt(t\\,10)+between(t\\,10.7\\,11)+gt(t\\,11.25)))+0.002*(random(0)-0.5)':s=22050:d=25", "-ac 1 -c:a pcm_s16le");
    using var td = await Document.ImportAsync(talk, null, SubtitleKind.None, null, default);
    int tr = td.SampleRate;
    double? At(double sec, bool end) => SpeechPause.Find(td.State, td.Pcm, (long)(sec * tr), end) is { } p ? (double)p / tr : null;
    double? late = At(10.9, true), later = At(11.4, true), start = At(11.5, false);
    Check(late is > 10.05 and < 10.65 && later is > 10.05 and < 10.65, "Конец нажат, когда новый вопрос уже начался: метка возвращается в паузу перед ним", $"10,9 → {late:0.00}; 11,4 → {later:0.00}");
    Check(start is > 10.3 and < 10.7, "Начало нажато с опозданием: метка встаёт перед первым словом", $"11,5 → {start:0.00}");
    Check(At(10.4, true) is null && At(10.4, false) is null && At(8, true) is null, "Нажали в самой паузе или паузы рядом нет: метка остаётся точно на месте");

    // в файле нет ничего из того, что за меткой: до 60 с тон 300 Гц, после — 2000 Гц
    string two = Path.Combine(data, "Два тона.wav");
    await Gen(two, "aevalsrc='0.4*sin(2*PI*t*if(lt(t\\,60)\\,300\\,2000))':s=44100:d=80", "-ac 1 -c:a pcm_s16le");
    using var twoDoc = await Document.ImportAsync(two, null, SubtitleKind.None, null, default);
    double Crossings(Document d, double from, double to)
    {
        var buf = new byte[(int)((to - from) * d.SampleRate) * d.Pcm.BytesPerFrame];
        d.Pcm.CopyRaw((long)(from * d.SampleRate), buf.Length / d.Pcm.BytesPerFrame, buf);
        var x = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(buf).ToArray();
        return Enumerable.Range(1, x.Length - 1).Count(i => x[i - 1] < 0 != x[i] < 0) / 2.0 / (to - from);
    }
    var twoPlan = FragmentSaver.Plan(twoDoc.State, 44100, 20 * 44100, 60 * 44100, "Первый тон", "Два тона", outDir, outDir, enc, new TextOptions { Zip = true }, SubtitleKind.None);
    await FragmentSaver.SaveAsync(twoPlan, twoDoc.State, twoDoc.Pcm, enc, null, null, default);
    string twoOut = Path.Combine(outDir, "первый тон.m4a");
    TrackPackage.ExtractAudio(twoPlan.ZipPath!, twoOut);
    using (var od = await Document.ImportAsync(twoOut, null, SubtitleKind.None, null, default))
        Check(Math.Abs(od.Pcm.Duration - 40) < 0.03 && Crossings(od, 39.8, 39.95) is > 290 and < 310, "Конец файла — ровно на метке: звука, который идёт после неё, в нём нет", $"длина {od.Pcm.Duration:0.000} с, у конца {Crossings(od, 39.8, 39.95):0} Гц");

    var s1 = EditEngine.MarkExported(original, null, 100L * R, 160L * R, "Готовый", ["C:\\a.amtrack"]);
    var s2 = EditEngine.MarkExported(s1, s1.Markers.Single().Id, 98L * R, 158L * R, "Переделан", ["C:\\b.amtrack"]);
    var s3 = EditEngine.AddRegions(s2, [new AiSegment(200L * R, 260L * R, "Новый")], true);
    var cutTrace = EditEngine.Delete(s2, 0, 10L * R).GetTracks().Single();
    Check(s1.GetTracks().Single() is { Done: true, Files.Count: 1 } && s2.GetTracks().Single() is { Name: "Переделан", Done: true } t2 && t2.Start == 98L * R && s3.GetTracks().Count == 2 && cutTrace.Start == 88L * R && cutTrace.Done && s1.Length == original.Length,
        "След экспорта обновляется при переделке, переживает новую разметку и едет вместе со звуком");
    string proj = Path.Combine(outDir, "следы.amproj");
    new ProjectData { Markers = s2.Markers.ToList() }.Save(proj);
    var again = ProjectData.Load(proj).Markers.Single();
    string old = Path.Combine(outDir, "старый проект.amproj");
    File.WriteAllText(old, """{ "Markers": [ { "Id": 3, "Pos": 5, "Name": "Из прежней версии", "End": 9 } ] }""");
    Check(again is { Done: true, Name: "Переделан", Files.Count: 1 } && ProjectData.Load(old).Markers.Single() is { Done: false, End: 9 }, "Следы сохраняются в проекте; проекты прежних версий читаются");
}

// ---------- 7п ----------
Section("7п. Готовый .amtrack открывается, подрезается, переименовывается и сохраняется");
{
    string dir = Path.Combine(outDir, "Правка готовых");
    Directory.CreateDirectory(dir);
    TrackPasswords.Set(["пароль для правки"]);
    var key = TrackKey.Derive("пароль для правки", TrackKey.NewSalt());
    var plan = FragmentSaver.Plan(doc.State, R, 2000L * R, 2060L * R, "Старое название", doc.Title, dir, dir, enc, new TextOptions { Zip = true }, doc.SubtitleKind, sourceUrl: "https://youtu.be/aqz-KE-bpKQ", key: key);
    await FragmentSaver.SaveAsync(plan, doc.State, doc.Pcm, enc, null, null, default);
    string path = plan.ZipPath!, soundA = Path.Combine(outDir, "звук до.m4a"), soundB = Path.Combine(outDir, "звук после.m4a"), renamed, trimmed;
    TrackPackage.ExtractAudio(path, soundA);
    using (var f = await TrackFile.OpenAsync(path, null, default))
    {
        Check(f.Title == "Старое название" && f.Doc.State.Cues.Length >= 10 && Math.Abs(f.Doc.Pcm.Duration - 60) < 0.05 && f.Key is not null && f.Ranges(0, f.Doc.State.Length).Single() is var r0 && Math.Abs(r0.Start - 2630L * R) < R / 100, "Открыт со звуком, текстом и временем в лекции");
        f.Doc.Apply(EditEngine.UpdateCueTexts(f.Doc.State, new Dictionary<int, string> { [f.Doc.State.Cues[1].Id] = "Исправленная вручную реплика" }), "правка");
        renamed = await f.SaveAsync(0, f.Doc.State.Length, "Новое: название", default);
    }
    TrackPackage.ExtractAudio(renamed, soundB);
    var item = TrackLibrary.TryReadPackage(renamed)!;
    Check(Path.GetFileName(renamed) == "Новое- название [00-43-50–00-44-50].amtrack" && !File.Exists(path) && item.Title == "Новое: название" && item.Cues[1].Text == "Исправленная вручную реплика" && Encoding.ASCII.GetString(File.ReadAllBytes(renamed), 0, 8) == "AMTRACK2",
        "Название и текст изменены, файл переименован, прежнего нет, пароль остался", Path.GetFileName(renamed));
    Check(File.ReadAllBytes(soundA).AsSpan().SequenceEqual(File.ReadAllBytes(soundB)), "Звук при этом не тронут ни на байт");
    string workRoot = AudioCache.Root;
    using (var f = await TrackFile.OpenAsync(renamed, null, default))
    {
        int r = f.Doc.SampleRate;
        trimmed = await f.SaveAsync(10L * r, 45L * r, f.Title, default);
    }
    item = TrackLibrary.TryReadPackage(trimmed)!;
    TrackPackage.ExtractAudio(trimmed, soundB);
    var probe = await MediaInfo.ProbeAsync(soundB);
    Check(Path.GetFileName(trimmed) == "Новое- название [00-44-00–00-44-35].amtrack" && Math.Abs(item.DurationSec - 35) < 0.001 && Math.Abs(probe.Duration - 35) < 0.05 && item.SourceStartSec is > 2639.99 and < 2640.01 && item.YoutubeUrl!.EndsWith("t=2640") && probe.Codec == "aac",
        "Подрезан с двух сторон: длительность, время в лекции, ссылка и имя файла пересчитаны", $"{Path.GetFileName(trimmed)}, {probe.Duration:0.000} с, {item.YoutubeUrl}");
    // подрезанный звук совпадает с тем же местом лекции (по огибающей громкости)
    using (var td = await Document.ImportAsync(soundB, null, SubtitleKind.None, null, default))
    {
        double[] Env(Document d, double from) => Enumerable.Range(0, 1200).Select(i => { double q = 0; var b = new byte[441 * d.Pcm.BytesPerFrame]; d.Pcm.CopyRaw((long)((from + i * 0.01) * d.SampleRate), 441, b); foreach (short v in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(b)) q += (double)v * v; return Math.Sqrt(q / 441); }).ToArray();
        var got = Env(td, 5);
        double best = Enumerable.Range(-20, 41).Select(k => (Off: k * 0.005, Err: Env(doc, 2015 + k * 0.005).Zip(got, (x, y) => Math.Abs(x - y)).Sum())).MinBy(v => v.Err).Off;
        Check(Math.Abs(best) <= 0.03, "Звук и текст после подрезки не разъехались", $"сдвиг {best * 1000:0} мс");
    }
    Check(!Directory.GetDirectories(workRoot, "track-*").Any(), "Расшифрованный звук после закрытия нигде не остаётся");
    string own = Path.Combine(dir, "Моё имя файла.amtrack");
    File.Move(trimmed, own);
    using (var f = await TrackFile.OpenAsync(own, null, default)) Check(f.TargetPath("Другое", 0, f.Doc.State.Length) == own, "Файл, названный по-своему, не переименовывается");
    TrackPasswords.Set([]);
    bool asks = false;
    try { using var f = await TrackFile.OpenAsync(own, null, default); } catch (TrackLockedException) { asks = true; }
    Check(asks && File.Exists(own), "Без пароля файл не открывается и не меняется");
    // MP3 и звук без потерь
    foreach (var fmt in new[] { AudioFormat.Mp3, AudioFormat.Flac, AudioFormat.Wav })
    {
        var e2 = new EncodeSettings { Format = fmt };
        var p2 = FragmentSaver.Plan(doc.State, R, 100L * R, 130L * R, "Формат " + fmt, doc.Title, dir, dir, e2, new TextOptions { Zip = true }, doc.SubtitleKind);
        await FragmentSaver.SaveAsync(p2, doc.State, doc.Pcm, e2, null, null, default);
        string cutPath;
        using (var f = await TrackFile.OpenAsync(p2.ZipPath!, null, default)) cutPath = await f.SaveAsync(5L * f.Doc.SampleRate, 25L * f.Doc.SampleRate, f.Title, default);
        using var back = await TrackFile.OpenAsync(cutPath, null, default);
        Check(Math.Abs(back.Doc.Pcm.Duration - 20) < 0.08, $"{fmt}: подрезан и открывается снова", $"{back.Doc.Pcm.Duration:0.000} с");
    }
}

// ---------- 7р ----------
Section("7р. Исходная лекция найдена: готовый отрезок можно удлинить");
{
    string dir = Path.Combine(outDir, "Удлинение");
    using var full = await Document.ImportAsync(lecture, null, SubtitleKind.None, null, default);
    var mono = new EncodeSettings { AacBitrate = 80 };
    var plan = FragmentSaver.Plan(full.State, R, 1000L * R, 1040L * R, "Удлинить", "Лекция 26.12.2026", dir, dir, mono, new TextOptions { Zip = true }, SubtitleKind.None, released: new DateOnly(2026, 12, 26));
    await FragmentSaver.SaveAsync(plan, full.State, full.Pcm, mono, null, null, default);
    using var f = await TrackFile.OpenAsync(plan.ZipPath!, null, default);
    Check(!await f.AttachAsync(pauseFile, null, null, default) && f.Whole is null, "Чужая запись не подключается: звук на этом месте другой");
    Check(await f.AttachAsync(lecture, null, null, default) && f.Saved == (1000L * R, 1040L * R) && f.View.State.Length == full.State.Length, "Своя лекция подключена, отрезок стоит на своём месте");
    string path = await f.SaveAsync(995L * R, 1050L * R, f.Title, default);
    var item = TrackLibrary.TryReadPackage(path)!;
    string snd = Path.Combine(outDir, "удлинённый.m4a");
    long was = f.Doc.Audio.Info.BitRate;
    TrackPackage.ExtractAudio(path, snd);
    var probe = await MediaInfo.ProbeAsync(snd);
    Check(Math.Abs(item.DurationSec - 55) < 0.001 && Math.Abs(probe.Duration - 55) < 0.05 && item.SourceStartSec is > 994.99 and < 995.01 && item.Released == new DateOnly(2026, 12, 26) && Path.GetFileName(path) == "Удлинить [00-16-35–00-17-30].amtrack" && probe.BitRate > 40000 && probe.Codec == "aac",
        "Удлинён с двух сторон: длина, время, имя и дата верны, качество прежнее", $"{Path.GetFileName(path)}, {probe.Duration:0.00} с, {was / 1000} → {probe.BitRate / 1000} кбит/с");
}
{
    string dir = Path.Combine(outDir, "Укоротить при лекции");
    using var full = await Document.ImportAsync(lecture, null, SubtitleKind.None, null, default);
    var plan = FragmentSaver.Plan(full.State, R, 1000L * R, 1040L * R, "Короче", "Лекция", dir, dir, enc, new TextOptions { Zip = true }, SubtitleKind.None);
    await FragmentSaver.SaveAsync(plan, full.State, full.Pcm, enc, null, null, default);
    string before = Path.Combine(outDir, "до.m4a"), after = Path.Combine(outDir, "после.m4a");
    TrackPackage.ExtractAudio(plan.ZipPath!, before);
    using (var f = await TrackFile.OpenAsync(plan.ZipPath!, null, default))
    {
        await f.AttachAsync(lecture, null, null, default);
        string same = await f.SaveAsync(f.Saved.A, f.Saved.B, f.Title, default);
        TrackPackage.ExtractAudio(same, after);
        Check(File.ReadAllBytes(before).AsSpan().SequenceEqual(File.ReadAllBytes(after)), "Границы не трогали — звук не изменился ни на байт");
        string cut = await f.SaveAsync(1005L * R, 1030L * R, f.Title, default);
        Check(Math.Abs(TrackLibrary.TryReadPackage(cut)!.DurationSec - 25) < 0.001, "Укорачивается по-прежнему без перекодирования");
    }
}

// ---------- 7с ----------
Section("7с. Дата выпуска и календарь");
{
    DateOnly D(int y, int m, int d) => new(y, m, d);
    Check(ReleaseDate.InText("Ответы на вопросы подписчиков Патреон 26.12.2026") == D(2026, 12, 26) && ReleaseDate.InText("2026-03-05 эфир") == D(2026, 3, 5) && ReleaseDate.InText("Встреча 7 марта 2025 г.") == D(2025, 3, 7)
          && ReleaseDate.InText("9 мая 2024") == D(2024, 5, 9) && ReleaseDate.InText("эфир 01.02.26") == D(2026, 2, 1), "Дата находится в названии в разных видах");
    Check(ReleaseDate.InText("Отрезок [00-48-54–00-51-23]") is null && ReleaseDate.InText("Глава 31.13.2026") is null && ReleaseDate.InText("Том 12, часть 3") is null && ReleaseDate.InText("") is null, "Время в имени файла и случайные числа датой не считаются");
    Check(ReleaseDate.TryParse(" ", out var none) && none is null && ReleaseDate.TryParse("26.12.2026", out var typed) && typed == D(2026, 12, 26) && !ReleaseDate.TryParse("завтра", out _), "Поле даты: пусто, дата, непонятное");
    var made = new DateTime(2026, 9, 5);
    TrackItem T(string title, string lec, double at, DateOnly? rel = null) => new() { Title = title, Lecture = lec, SourceStartSec = at, Released = rel, Modified = made };
    var items = new List<TrackItem> { T("в", "Эфир 19.12.2026", 50), T("б", "Эфир 26.12.2026", 900), T("а", "Эфир 26.12.2026", 100), T("г", "Без даты", 5), T("д", "Эфир 26.12.2026", 1, D(2026, 10, 1)) };
    Check(string.Concat(ReleaseCalendar.Sorted(items, t => t).Select(t => t.Title)) == "абвдг" && items[3].Day == D(2026, 9, 5) && items[4].Day == D(2026, 10, 1), "Порядок: свежие выпуски выше, внутри — как в лекции; дата из файла важнее названия");
    var days = ReleaseCalendar.Days(items);
    Check(days.Count == 4 && days[D(2026, 12, 26)] == 2 && string.Join(",", ReleaseCalendar.Months(days.Keys).Select(m => m.Month)) == "9,10,11,12" && ReleaseCalendar.Offset(D(2026, 12, 1)) == 1 && ReleaseCalendar.Offset(D(2026, 11, 1)) == 6
          && ReleaseCalendar.Months([D(1990, 1, 1), D(2026, 12, 1)]).Count == 2, "Месяцы идут подряд, недели начинаются с понедельника, старый файл не даёт сотен пустых месяцев");
    Check(TrackLibrary.ParseTxt(TextExport.BuildTxt("Л", "Ф", [new SourceRange(0, R)], R, R, [], SubtitleKind.None, null, D(2026, 12, 26)), "x").Released == D(2026, 12, 26), "Дата есть и в текстовом файле");
    string media = Path.Combine(outDir, "ролик.m4a");
    File.WriteAllText(Path.ChangeExtension(media, ".url.txt"), "https://youtu.be/x\n2026-11-03");
    File.WriteAllText(Path.Combine(outDir, "прежний.url.txt"), "https://youtu.be/y\n");
    Check(YtDlp.SavedUrlFor(media) == "https://youtu.be/x" && YtDlp.SavedDateFor(media) == D(2026, 11, 3) && YtDlp.SavedUrlFor(Path.Combine(outDir, "прежний.m4a")) == "https://youtu.be/y" && YtDlp.SavedDateFor(Path.Combine(outDir, "прежний.m4a")) is null, "День выхода ролика YouTube запоминается; прежние загрузки читаются");
}

// ---------- 7т ----------
Section("7т. Закрытая группа Telegram (учебный Telegram на этом компьютере, без интернета)");
{
    using var tg = new FakeTelegram(47931);
    BotApi.Server = tg.Address;
    string box = Path.Combine(outDir, "telegram"), lib = Path.Combine(box, "у владельца"), work = Path.Combine(box, "работа"), hers = Path.Combine(box, "у слушателя");
    Directory.CreateDirectory(lib);
    // файлы владельца: без пароля, с его собственным паролем и большой, который придётся делить
    TrackPasswords.Set(["личный пароль владельца"]);
    var ownKey = TrackKey.Derive("личный пароль владельца", TrackKey.NewSalt());
    async Task<string> Clip(string title, int from, int sec, TrackKey? key, EncodeSettings e)
    {
        var p = FragmentSaver.Plan(original, R, (long)from * R, (long)(from + sec) * R, title, "Эфир 26.12.2026", lib, lib, e, new TextOptions { Zip = true }, SubtitleKind.Manual, key: key, released: new DateOnly(2026, 12, 26));
        await FragmentSaver.SaveAsync(p, original, doc.Pcm, e, null, null, default);
        return p.ZipPath!;
    }
    string one = await Clip("Первый", 100, 20, null, enc), two = await Clip("Второй", 200, 20, ownKey, enc);
    string big = await Clip("Длинный", 300, 300, null, new EncodeSettings { Format = AudioFormat.Wav });
    List<TrackItem> Lib() => TrackLibrary.Scan([lib]).OrderBy(t => t.SourceStartSec).ToList();

    // ---------- вход ----------
    var td = new TdClient(tg);
    var steps = new List<SignInStep>();
    var account = new TelegramAccount(td, Path.Combine(box, "td"), new TelegramKeys(0, "", "ключ базы"), "1");
    account.Changed += st => { lock (steps) steps.Add(st.Step); };
    async Task Until(SignInStep step) { for (int i = 0; i < 300 && account.State.Step != step; i++) await Task.Delay(10); if (account.State.Step != step) throw new Exception($"ждали {step}, стоит {account.State}"); }
    async Task<string> Refused(Func<Task> act) { try { await act(); return ""; } catch (Exception e) { return TelegramText.Explain(e); } }
    await account.StartAsync();
    await Until(SignInStep.NeedKeys);
    await account.UseKeysAsync(new TelegramKeys(1, "bad", "ключ базы"));
    for (int i = 0; i < 200 && account.State is not { Step: SignInStep.NeedKeys, Detail.Length: > 0 }; i++) await Task.Delay(10);
    string badKeys = account.State.Detail;
    await account.UseKeysAsync(new TelegramKeys(12345, "0123456789abcdef", "ключ базы"));
    await Until(SignInStep.NeedPhone);
    string badPhone = await Refused(() => account.SendPhoneAsync("12"));
    await account.SendPhoneAsync("+79001234567");
    await Until(SignInStep.NeedCode);
    string badCode = await Refused(() => account.SendCodeAsync("00000"));
    await account.SendCodeAsync("12345");
    await Until(SignInStep.NeedPassword);
    string badPass = await Refused(() => account.SendPasswordAsync("0"));
    await account.SendPasswordAsync("1234");
    await Until(SignInStep.Ready);
    Check(badKeys.Contains("API ID") && badPhone.Contains("Номер") && badCode.Contains("Код неверный") && badPass.Contains("пароль неверный") && account.State.Detail == "Учебный аккаунт", "Вход по шагам: ключи, номер, код, облачный пароль; отказы объясняются словами", $"{badKeys} | {badCode}");

    // ---------- группа и бот ----------
    var state = new PublisherState();
    int saves = 0;
    string kept = System.Text.Json.JsonSerializer.Serialize(state); // пустое состояние тоже сохраняется
    var pub = new Publisher(td, state, work, () => { saves++; kept = System.Text.Json.JsonSerializer.Serialize(state); });
    await pub.CreateGroupAsync("AudioMark — выпуски");
    string badToken = await Refused(() => pub.ConnectBotAsync("не токен", default)), alien = await Refused(() => pub.ConnectBotAsync("7000000001:AAчужой".Replace("чужой", "ForeignToken_0123456789abcdefgh"), default));
    await pub.ConnectBotAsync("  " + FakeTelegram.BotToken + "\n", default);
    var rights = tg.RightsOf(state.ChatId)!;
    Check(badToken.Contains("BotFather") && alien.Contains("не узнал") && state.Ready && rights.Count(r => r.Key != "@type") == 1 && (bool)rights["can_manage_chat"]!, "Группа создана, бот добавлен без права писать и удалять; неверный токен отвергается", string.Join(", ", rights.Select(r => r.Key)));

    // ---------- ключ ----------
    string keyText = state.Key().Text();
    var broken = keyText.ToCharArray(); broken[20] = broken[20] == 'A' ? 'B' : 'A';
    var parsed = ListenerKey.Parse("  " + keyText.ToLowerInvariant().Replace("-", " - ") + "\r\n")!;
    Check(keyText.StartsWith("AM1-") && parsed.BotToken == FakeTelegram.BotToken && parsed.ChatId == state.ChatId && parsed.Secret.SequenceEqual(state.Key().Secret) && ListenerKey.Parse(state.Key().Link())!.ChatId == state.ChatId,
        "Ключ читается с пробелами, переносами и маленькими буквами", $"{keyText.Length} знаков");
    Check(ListenerKey.Parse(new string(broken)) is null && ListenerKey.Parse(keyText[..^6]) is null && ListenerKey.Parse("привет") is null && !keyText.Contains("12345") && !JsonForKey(state).Contains("0123456789abcdef"), "Испорченный или неполный ключ не принимается; API ID и Hash в нём нет");
    static string JsonForKey(PublisherState st) => Encoding.Latin1.GetString(Encoding.ASCII.GetBytes(st.Key().Text())) + st.Key().BotToken;
    Check(await ReleaseClient.SyncAsync(state.Key(), hers, null, default) is null, "Пока ничего не отправлено, слушателю нечего скачивать");

    // ---------- отправка ----------
    var progress = new List<double>();
    await pub.SendAsync(Lib(), new SyncSend(p => { lock (progress) progress.Add(p.Done + p.Fraction); }), default);
    var stored = tg.Files(state.ChatId);
    string everything = string.Concat(stored.Select(f => f.Name + Encoding.Latin1.GetString(f.Data)));
    Check(stored.Count == 5 && !everything.Contains("Первый") && !everything.Contains(Encoding.Latin1.GetString(Encoding.UTF8.GetBytes("Первый"))) && !everything.Contains(Encoding.Latin1.GetString(Encoding.UTF8.GetBytes("Эфир"))) && stored.All(f => f.Data.Length <= BotApi.MaxDownload) && !Directory.EnumerateFiles(work).Any(),
        "В группе только зашифрованные файлы со случайными именами; большой разделён; временных файлов не осталось", $"файлов {stored.Count}: {string.Join(", ", stored.Select(f => f.Data.Length))}");
    Check(progress.Count > 5 && progress.Zip(progress.Skip(1), (x, y) => y >= x).All(v => v) && saves > 5, "Ход отправки только растёт, состояние сохраняется после каждого файла");

    // ---------- слушатель ----------
    TrackPasswords.Set([]);
    var got = (await ReleaseClient.SyncAsync(ListenerKey.Parse(keyText)!, hers, null, default))!;
    bool lockedBefore = TrackLibrary.Scan([hers]).All(t => t.Locked);
    TrackPasswords.Set(got.Passwords);
    var items = TrackLibrary.Scan([hers]).OrderBy(t => t.SourceStartSec).ToList();
    string heard = Path.Combine(outDir, "услышано.wav"), sentWav = Path.Combine(outDir, "отправлено.wav");
    TrackPackage.ExtractAudio(items[2].AudioPath, heard);
    TrackPackage.ExtractAudio(big, sentWav);
    Check(got is { Added: 3, Removed: 0, Total: 3 } && lockedBefore && string.Join(",", items.Select(t => t.Title)) == "Первый,Второй,Длинный" && items.All(t => !t.Locked && t.Day == new DateOnly(2026, 12, 26) && t.Cues.Count > 0) && File.ReadAllBytes(heard).AsSpan().SequenceEqual(File.ReadAllBytes(sentWav)),
        "Слушатель по одному ключу получил все отрезки: текст, дата и звук на месте; на диске они зашифрованы", $"{new FileInfo(big).Length / 1_000_000} МБ собрано из частей без потерь");
    string alienFile = Path.Combine(hers, "чужая заметка.txt");
    File.WriteAllText(alienFile, "не трогать");
    int before = tg.Uploads;
    TrackPasswords.Set(["личный пароль владельца"]);
    await pub.SendAsync(Lib(), null, default);
    var again = (await ReleaseClient.SyncAsync(state.Key(), hers, null, default))!;
    Check(tg.Uploads == before && again is { Added: 0, Removed: 0 }, "Повторная отправка и проверка ничего лишнего не гоняют");

    var reread = System.Text.Json.JsonSerializer.Deserialize<PublisherState>(kept)!;
    Check(reread.Ready && reread.Key().Text() == keyText && reread.Index.Items.Count == 3 && reread.Password == state.Password && reread.IndexMessage == state.IndexMessage && !kept.Contains("HasBot"), "Состояние группы переживает перезапуск редактора");

    // ---------- правка, удаление, обрыв ----------
    using (var f = await TrackFile.OpenAsync(one, null, default)) one = await f.SaveAsync(0, 10L * f.Doc.SampleRate, "Первый исправлен", default);
    tg.FailUploads = 1;
    string refused = await Refused(() => pub.SendAsync(Lib(), null, default));
    await pub.SendAsync(Lib(), null, default);
    await pub.RemoveAsync([Publisher.IdOf(Lib().Single(t => t.Title == "Второй"))], default);
    var third = (await ReleaseClient.SyncAsync(state.Key(), hers, null, default))!;
    TrackPasswords.Set(third.Passwords);
    var left = TrackLibrary.Scan([hers]).OrderBy(t => t.SourceStartSec).ToList();
    Check(refused.Contains("Нет связи") && third is { Added: 1, Removed: 1, Total: 2 } && string.Join(",", left.Select(t => t.Title)) == "Первый исправлен,Длинный" && Math.Abs(left[0].DurationSec - 10) < 0.01 && File.Exists(alienFile) && tg.Files(state.ChatId).Count == 4,
        "После обрыва отправка продолжается; исправленный отрезок заменил прежний, удалённый исчез, чужие файлы не тронуты", $"в группе {tg.Files(state.ChatId).Count}");

    // ---------- восстановление и смена ключа ----------
    var fresh = new PublisherState();
    var second = new Publisher(td, fresh, work, () => { });
    await second.RestoreAsync(ListenerKey.Parse(keyText)!, default);
    Check(fresh.Ready && fresh.Index.Items.Count == 2 && fresh.ChatTitle == "AudioMark — выпуски" && fresh.IndexMessage == state.IndexMessage, "На новом компьютере группа подключается по ключу");
    var oldKey = state.Key();
    await pub.ChangeKeyAsync(default);
    TrackPasswords.Set(["личный пароль владельца"]);
    await pub.SendAsync(Lib(), null, default); // «Второй» снова в группе — уже под новым паролем
    string denied = await Refused(() => ReleaseClient.SyncAsync(oldKey, hers, null, default));
    string newcomer = Path.Combine(box, "новый слушатель");
    var all = (await ReleaseClient.SyncAsync(state.Key(), newcomer, null, default))!;
    TrackPasswords.Set(all.Passwords);
    Check(denied.Contains("сменил") && TrackLibrary.Scan([hers]).Count(t => !t.Locked) == 2 && all.Total == 3 && TrackLibrary.Scan([newcomer]).All(t => !t.Locked) && all.Passwords.Count == 2, "Ключ сменён: по старому нового не видно, скачанное осталось; по новому открывается всё, и старое, и новое");
    TrackPasswords.Set([all.Passwords[0]]);
    Check(TrackLibrary.Scan([newcomer]).Single(t => t.Locked).AudioPath.Contains("Второй"), "Прежним паролем новые файлы не открыть");
    tg.TokenRevoked = true;
    string dead = await Refused(() => ReleaseClient.SyncAsync(state.Key(), newcomer, null, default));
    tg.TokenRevoked = false;
    Check(dead.Contains("Ключ не действует") && Directory.GetFiles(newcomer, "*.amtrack").Length == 3, "Боту закрыли доступ: понятное сообщение, скачанное не удаляется");
    // злой список не может записать файл мимо папки
    state.Index = state.Index with { Items = [state.Index.Items[0] with { Id = "x", Name = "..\\..\\злой.amtrack" }, state.Index.Items[1] with { Id = "y", Name = "злой.exe" }] };
    state.Unpublished = true;
    await pub.PublishAsync(default);
    string trap = Path.Combine(box, "ловушка", "папка");
    var bad = (await ReleaseClient.SyncAsync(state.Key(), trap, null, default))!;
    Check(bad.Total == 0 && !Directory.EnumerateFiles(Path.Combine(box, "ловушка"), "злой*", SearchOption.AllDirectories).Any(), "Опасные имена файлов из списка отбрасываются");
    await account.CloseAsync(TimeSpan.FromSeconds(3));
    TrackPasswords.Set([]);
    BotApi.Server = "https://api.telegram.org";
}

// ---------- 7г ----------
Section("7г. Разметка вопросов: подготовка текста и сборка отрезков (без вызова модели)");
{
    var ls = AiSegmenter.BuildLines(original, R, 0, 600L * R);
    Check(ls.Count is > 30 and < 130 && ls[0].No == 1 && ls[0].Start == 0 && ls.Zip(ls.Skip(1), (x, y) => y.Start > x.Start && y.No == x.No + 1).All(v => v), "Реплики склеены в пронумерованные строки по порядку", ls.Count.ToString());
    var ws = AiSegmenter.BuildWindows(ls, 2000, 4);
    Check(ws.Count > 1 && ws[0].From == 0 && ws[^1].To == ls.Count && ws.Zip(ws.Skip(1), (x, y) => y.From < x.To && y.From > x.From).All(v => v), "Окна покрывают весь текст и перекрываются");
    var segs = AiSegmenter.ToSegments([(100L * R, "первый вопрос"), (105L * R, "дубль из соседнего окна"), (300L * R, ""), (9999L * R, "за пределами")], 0, 600L * R, R);
    Check(segs.Count == 3 && segs[0] is { Title: "Вступление", Start: 0 } && segs[0].End == 100L * R && segs[1].Title == "Первый вопрос" && segs[1].End == 300L * R &&
          segs[2].Title == "Вопрос 2" && segs[2].End == 600L * R, "Начала вопросов превращаются в отрезки встык; дубли и лишнее отброшены", string.Join(" | ", segs.Select(x => x.Title)));
    var stA = EditEngine.AddRegions(original, segs, true);
    Check(stA.GetTracks().Count == 3 && stA.Length == original.Length && stA.Segments.SequenceEqual(original.Segments), "Отрезки добавляются одной операцией, звук не изменяется");
    var stB = EditEngine.MoveRegionEdge(stA, stA.Markers[1].Id, false, 120L * R);
    Check(stB.GetTracks()[0].End == 120L * R && stB.GetTracks()[1].Start == 120L * R, "Общая граница двух отрезков двигается целиком");
}

// ---------- 7д ----------
Section("7д. Повторный импорт по ссылке: проект и расшифровки рядом со звуком не принимаются за скачанное");
{
    string[] folder = [@"D:\x\Доклад.amproj", @"D:\x\Доклад.gigaam.srt", @"D:\x\Доклад.m4a", @"D:\x\Доклад.parakeet.srt", @"D:\x\Доклад.ru-orig.vtt", @"D:\x\Доклад.url.txt", @"D:\x\Доклад.m4a.part"];
    Check(YtDlp.PickAudio(folder) == @"D:\x\Доклад.m4a", "Звук — именно .m4a, а не файл проекта", YtDlp.PickAudio(folder));
    Check(YtDlp.PickSubtitle(folder) == @"D:\x\Доклад.ru-orig.vtt", "Субтитры YouTube — .ru-orig.vtt, а не собственная расшифровка", YtDlp.PickSubtitle(folder));
    Check(YtDlp.PickAudio([@"D:\x\Доклад.amproj", @"D:\x\Доклад.url.txt"]) is null && YtDlp.PickSubtitle([@"D:\x\Доклад.parakeet.srt"]) is null, "Если звука или субтитров YouTube нет — так и сообщается");
    Check(YtDlp.PickAudio([@"D:\x\Доклад.webm", @"D:\x\Доклад.m4a"]) == @"D:\x\Доклад.m4a", "Из нескольких звуковых файлов выбирается M4A");
}

// ---------- 7е ----------
Section("7е. Автообновление: разбор ответа GitHub и проверка скачанного файла");
{
    string rel(string tag, string url, bool draft = false, bool pre = false, string name = "AudioMarkEditor-Setup.exe") =>
        $$"""{"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(pre ? "true" : "false")}},"body":"Что нового","assets":[{"name":"{{name}}","size":5,"digest":"sha256:2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824","browser_download_url":"{{url}}"}]}""";
    string good = "https://github.com/estread11-dot/AudioMark/releases/download/v9.9.9/AudioMarkEditor-Setup.exe";
    var u = Updater.ParseRelease(rel("v9.9.9", good));
    Check(u is { Size: 5 } && u.Version == new Version(9, 9, 9) && u.Sha256 is not null && u.Notes == "Что нового", "Релиз с установщиком разобран: версия, размер, контрольная сумма");
    Check(Updater.ParseRelease(rel("v9.9.9", "https://example.com/AudioMarkEditor-Setup.exe")) is null, "Установщик с постороннего адреса отвергается");
    Check(Updater.ParseRelease(rel("v9.9.9", "https://github.com/someone-else/AudioMark/releases/download/v9.9.9/AudioMarkEditor-Setup.exe")) is null, "Установщик из чужого репозитория отвергается");
    Check(Updater.ParseRelease(rel("v9.9.9", good, draft: true)) is null && Updater.ParseRelease(rel("v9.9.9", good, pre: true)) is null && Updater.ParseRelease(rel("v9.9.9", good, name: "Other.exe")) is null && Updater.ParseRelease(rel("мусор", good)) is null,
        "Черновики, предварительные версии, релизы без установщика редактора и без номера версии пропускаются");
    string playerUrl = good.Replace("AudioMarkEditor-Setup.exe", "AudioMarkPlayer-Setup.exe"), apkUrl = good.Replace("AudioMarkEditor-Setup.exe", "AudioMarkPlayer.apk");
    var up = Updater.ParseRelease(rel("v9.9.9", playerUrl, name: "AudioMarkPlayer-Setup.exe"), Updater.PlayerAsset);
    var ua = Updater.ParseRelease(rel("v9.9.9", apkUrl, name: "AudioMarkPlayer.apk"), Updater.AndroidAsset);
    Check(up?.Url == playerUrl && ua?.Url == apkUrl && Updater.ParseRelease(rel("v9.9.9", good), Updater.PlayerAsset) is null && Updater.ParseRelease(rel("v9.9.9", good), Updater.AndroidAsset) is null
          && Path.GetFileName(Updater.InstallerPath(u!)) == "AudioMarkEditor-Setup-9.9.9.exe" && Updater.InstallerPath(ua!, "x") == Path.Combine("x", "AudioMarkPlayer-9.9.9.apk"),
        "Каждая программа берёт из релиза только свой файл: редактор, плеер Windows, приложение Android");
    Check(Updater.ParseVersion("v1.3.0") == new Version(1, 3, 0) && Updater.ParseVersion("1.2") == new Version(1, 2, 0) && new Version(1, 3, 0) > new Version(1, 2, 9) && !(new Version(1, 3, 0) > new Version(1, 3, 0)), "Сравнение версий: 1.3.0 новее 1.2.9 и не новее самой себя");
    string f = Path.Combine(outDir, "upd.bin");
    File.WriteAllText(f, "hello", new UTF8Encoding(false));
    Check(await Updater.VerifyAsync(f, u!, default), "Файл с верным размером и суммой принимается");
    File.WriteAllText(f, "hellO", new UTF8Encoding(false));
    Check(!await Updater.VerifyAsync(f, u!, default), "Файл того же размера с другой суммой отвергается");
    File.WriteAllText(f, "hello!", new UTF8Encoding(false));
    Check(!await Updater.VerifyAsync(f, u!, default), "Файл другого размера отвергается");
}

// ---------- 7ж ----------
Section("7ж. Ссылка на YouTube с временем начала фрагмента в оригинале");
{
    Check(YoutubeLink.VideoId("https://youtu.be/1TaQ-m23m0U?t=505") == "1TaQ-m23m0U" && YoutubeLink.VideoId("https://www.youtube.com/watch?v=1TaQ-m23m0U&list=PL1") == "1TaQ-m23m0U" &&
          YoutubeLink.VideoId("https://www.youtube.com/live/1TaQ-m23m0U?si=abc") == "1TaQ-m23m0U" && YoutubeLink.VideoId("https://www.youtube.com/shorts/1TaQ-m23m0U") == "1TaQ-m23m0U",
          "Идентификатор ролика извлекается из разных видов ссылок");
    Check(YoutubeLink.VideoId("https://example.com/watch?v=1TaQ-m23m0U") is null && YoutubeLink.VideoId(null) is null && YoutubeLink.At("D:\\лекция.m4a", 10) is null, "Не ссылка YouTube — ссылки с временем нет");
    Check(YoutubeLink.At("https://www.youtube.com/watch?v=1TaQ-m23m0U", 505.9) == "https://youtu.be/1TaQ-m23m0U?t=505" && YoutubeLink.At("https://youtu.be/1TaQ-m23m0U?t=99", 0.4) == "https://youtu.be/1TaQ-m23m0U", "Ссылка с временем: секунды округляются вниз, прежняя отметка заменяется");
    // к этому моменту из лекции вырезано 630 с перед этим местом — ссылка должна вести на время ОРИГИНАЛА
    string url = "https://www.youtube.com/watch?v=1TaQ-m23m0U";
    var p1 = FragmentSaver.Plan(doc.State, R, (2831L - 630) * R, (2905L - 630) * R, "Вопросы", doc.Title, audioDir, textDir, enc, new TextOptions { Txt = true }, doc.SubtitleKind, sourceUrl: url);
    var p1z = FragmentSaver.Plan(doc.State, R, (2831L - 630) * R, (2905L - 630) * R, "Вопросы", doc.Title, audioDir, textDir, enc, new TextOptions { Zip = true }, doc.SubtitleKind, sourceUrl: url);
    Check(p1.TextFiles[0].Content.Contains("Ссылка на YouTube: https://youtu.be/1TaQ-m23m0U?t=2831"), "В TXT — ссылка на начало фрагмента по времени оригинала (47:11 = 2831 с), несмотря на вырезания");
    Check(p1z.ZipEntries.First(z => z.Name == "track.json").Content.Contains("\"youtubeUrl\": \"https://youtu.be/1TaQ-m23m0U?t=2831\"") && p1.Tags.Comment!.Contains("youtu.be/1TaQ-m23m0U?t=2831"), "Ссылка есть в track.json и в теге-комментарии аудио");
    long cut2 = 300L * R - 30L * R;
    var p2 = FragmentSaver.Plan(doc.State, R, cut2 - 20L * R, cut2 + 40L * R, "Составной", doc.Title, audioDir, textDir, enc, new TextOptions(), doc.SubtitleKind, sourceUrl: url);
    Check(p2.TextFiles[0].Content.Contains("?t=280") && p2.TextFiles[0].Content.Contains("?t=900"), "У составного фрагмента своя ссылка для каждого участка");
    var p3 = FragmentSaver.Plan(doc.State, R, 0, 60L * R, "Локальный", doc.Title, audioDir, textDir, enc, new TextOptions(), doc.SubtitleKind);
    Check(!p3.TextFiles[0].Content.Contains("YouTube"), "Для локальной записи без ссылки строка не добавляется");
}

// ---------- 7з ----------
Section("7з. Библиотека плеера: экспортированные отрезки находятся в папках и пакетах");
{
    string lib = Path.Combine(outDir, "Плеер"), la = Path.Combine(lib, "Аудио"), lt = Path.Combine(lib, "Текст");
    string url = "https://www.youtube.com/watch?v=1TaQ-m23m0U";
    var st0 = original;
    var plain = FragmentSaver.Plan(st0, R, 2831L * R, 2905L * R, "Вопросы слушателей", "Лекция о главном", la, lt, enc, new TextOptions { Txt = true, Vtt = true }, SubtitleKind.Manual, sourceUrl: url);
    await FragmentSaver.SaveAsync(plain, st0, doc.Pcm, enc, null, null, default);
    var noSubs = FragmentSaver.Plan(st0, R, 100L * R, 130L * R, "Без таймкодов", "Лекция о главном", la, lt, enc, new TextOptions { Txt = true }, SubtitleKind.Manual, sourceUrl: url);
    await FragmentSaver.SaveAsync(noSubs, st0, doc.Pcm, enc, null, null, default);
    var pack = FragmentSaver.Plan(st0, R, 600L * R, 640L * R, "Пакетный отрезок", "Лекция о главном", Path.Combine(lib, "Пакеты"), Path.Combine(lib, "Пакеты"), enc, new TextOptions { Txt = true, Zip = true }, SubtitleKind.Manual, sourceUrl: url);
    await FragmentSaver.SaveAsync(pack, st0, doc.Pcm, enc, null, null, default);
    File.WriteAllText(Path.Combine(la, "посторонняя музыка.mp3"), "не отрезок");

    var tracks = TrackLibrary.Scan([la, lt, Path.Combine(lib, "Пакеты"), Path.Combine(lib, "нет такой папки")]);
    Check(tracks.Count == 3, "Найдены три отрезка; пакет не задвоен своими же файлами, посторонний звук без текста пропущен", string.Join(" | ", tracks.Select(t => t.Title)));
    var a = tracks.First(t => t.Title == "Вопросы слушателей");
    Check(a.Lecture == "Лекция о главном" && a.Range == "00:47:11–00:48:25" && a.DurationSec == 74 && a.SourceStartSec == 2831 && a.YoutubeUrl == "https://youtu.be/1TaQ-m23m0U?t=2831",
        "Из TXT прочитаны лекция, диапазон, длительность и ссылка; звук и текст лежат в разных папках", $"{a.Range} {a.DurationSec} {a.YoutubeUrl}");
    Check(a.HasTimings && a.Cues.Count > 10 && a.Cues[0].Start < 5 && a.Cues[^1].End <= 74.01 && a.Cues[1].Text.StartsWith("Реплика 568:"), "Рядом лежит VTT — у фраз есть время для подсветки");
    Check(a.LinkAt(0) == "https://youtu.be/1TaQ-m23m0U?t=2831" && a.LinkAt(30.7) == "https://youtu.be/1TaQ-m23m0U?t=2861", "Ссылка на текущий момент: начало отрезка плюс позиция плеера");
    var b = tracks.First(t => t.Title == "Без таймкодов");
    Check(!b.HasTimings && b.Lines.Count >= 6 && b.Lines[0].StartsWith("Реплика 21:") && !b.FullText.Contains("Текст:"), "Без VTT текст показывается целиком, просто без подсветки");
    var c = tracks.First(t => t.Title == "Пакетный отрезок");
    string cache = Path.Combine(lib, "кеш");
    string extracted = TrackLibrary.ResolveAudio(c, cache);
    Check(c.ZipEntry is not null && c.HasTimings && c.SourceStartSec == 600 && c.YoutubeUrl!.EndsWith("?t=600") && File.Exists(extracted) && Math.Abs((await MediaInfo.ProbeAsync(extracted)).Duration - 40) < 0.1 && TrackLibrary.ResolveAudio(c, cache) == extracted,
        "Файл .amtrack в библиотеке: текст с таймкодами, ссылка, звук извлекается один раз и воспроизводим");
    Check(TrackLibrary.Matches(a, "вопросы") && TrackLibrary.Matches(a, "реплика 570") && TrackLibrary.Matches(a, "ГЛАВНОМ слушателей") && !TrackLibrary.Matches(a, "реплика 21:") && TrackLibrary.Matches(a, ""), "Поиск по названию, лекции и тексту");
}

// ---------- 7и ----------
Section("7и. Время каждого слова: от субтитров и расшифровки до монтажа и плеера");
{
    var yt = SubtitleParser.Parse("WEBVTT\n\n00:00:10.000 --> 00:00:13.000 align:start position:0%\n \nи<00:00:10.400><c> делайте</c><00:00:11.000><c> сами</c><00:00:12.100><c> секундочку</c>\n\n00:00:13.000 --> 00:00:13.010 align:start position:0%\nи делайте сами секундочку\n \n\n");
    Check(yt.Count == 1 && yt[0].Words is { Count: 4 } w0 && w0[0] == new RawWord(10, "и") && w0[1] == new RawWord(10.4, "делайте") && w0[3] == new RawWord(12.1, "секундочку"), "Автосубтитры YouTube: у каждого слова своё время");
    var spoken = new List<SpokenWord> { new(1000, 1300, "Уважаемый"), new(1350, 1900, "спонсор,"), new(2000, 2200, "я"), new(2250, 2900, "понимаю."), new(4000, 4500, "Секундочку.") };
    var built = Transcriber.BuildCues(spoken, minWordsBeforeSentenceBreak: 1);
    var round = SubtitleParser.Parse(SubtitleWriter.VttRaw(built));
    Check(round.Count == built.Count && round.Count == 2 && round[0].Text == "Уважаемый спонсор, я понимаю." && round[0].Words!.Select(x => x.Time).SequenceEqual([1.0, 1.35, 2.0, 2.25]) && round[1].Words!.Single() == new RawWord(4.0, "Секундочку."),
        "Расшифровка → VTT → чтение: слова и их время сохраняются, реплика из одного слова не теряется", string.Join(" | ", round.Select(r => r.Text)));

    // реплика 10,0–14,0 с: «раз два три четыре» по секунде на слово
    var cw = new Cue(1, 10L * R, 14L * R, "раз два три четыре", false, [new CueWord(0, "раз"), new CueWord(R, "два"), new CueWord(2L * R, "три"), new CueWord(3L * R, "четыре")]);
    var sw0 = new EditState([new Segment(0, 60L * R)], [cw], [], "Трек 1", 2);
    var cutIn = EditEngine.Delete(sw0, 11L * R, 13L * R); // вырезаны «два» и «три»
    Check(cutIn.Cues.Length == 1 && cutIn.Cues[0] is { Text: "раз четыре", NeedsReview: false } k1 && k1.End == 12L * R && k1.Words!.Select(x => x.Offset).SequenceEqual([0L, R]),
        "Вырезание внутри реплики: остались ровно звучащие слова, пометка «проверить» не нужна", cutIn.Cues.FirstOrDefault()?.Text);
    var cutTail = EditEngine.Delete(sw0, 12L * R, 20L * R);
    Check(cutTail.Cues.Single() is { Text: "раз два", NeedsReview: false }, "Обрезан конец реплики — текст укорочен по словам");
    var sp = EditEngine.Split(sw0, 12L * R);
    Check(sp.Cues.Length == 2 && sp.Cues[0].Text == "раз два" && sp.Cues[1].Text == "три четыре" && sp.Cues[1].Words![0].Offset == 0 && sp.Cues.All(c => !c.NeedsReview), "Ножницы делят реплику точно по словам");
    var clipW = EditEngine.Extract(sw0, 11L * R, 13L * R);
    Check(clipW.Cues.Single() is { Text: "два три", Start: 0 }, "Копирование участка берёт только его слова");
    var moved = EditEngine.Delete(sw0, 0, 5L * R).Cues.Single();
    Check(moved.Start == 5L * R && moved.Text == cw.Text && ReferenceEquals(moved.Words, cw.Words), "Простой сдвиг реплики не трогает время слов");
    Check(EditEngine.UpdateCue(sw0, 1, cw.Start, cw.End, "раз два три пять", false).Cues[0].Words is { Count: 4 } && EditEngine.UpdateCue(sw0, 1, cw.Start + R, cw.End, cw.Text, false).Cues[0].Words is null && EditEngine.UpdateCue(sw0, 1, cw.Start, cw.End, cw.Text, true).Cues[0].Words is not null,
        "Ручная правка текста переносит время слов на новый текст; сдвиг начала реплики его сбрасывает, пометка — нет");
    var noW = new EditState([new Segment(0, 60L * R)], [cw with { Words = null }], [], "Трек 1", 2);
    Check(EditEngine.Delete(noW, 11L * R, 13L * R).Cues.Single() is { NeedsReview: true, Text: "раз два три четыре" }, "Без времени слов по-прежнему: текст целиком и пометка для проверки");

    // правка текста не должна ломать время слов
    var w5 = new List<CueWord> { new(0, "раз"), new(R, "два"), new(2L * R, "три"), new(3L * R, "четыре"), new(4L * R, "пять") };
    var e1 = EditEngine.RealignWords(w5, "Раз, два, три, четыре, пять.", 5L * R)!;
    Check(e1.Count == 5 && e1.Select(w => w.Offset).SequenceEqual(w5.Select(w => w.Offset)) && e1[0].Text == "Раз," && e1[4].Text == "пять.", "Правка знаков и регистра: время всех слов сохранено");
    var e2 = EditEngine.RealignWords(w5, "раз два тридцать четыре пять", 5L * R)!;
    Check(e2.Count == 5 && e2[1].Offset == R && e2[3].Offset == 3L * R && e2[2].Offset > R && e2[2].Offset < 3L * R, "Заменено одно слово: соседние сохранили время, новое встало между ними", string.Join(" ", e2.Select(w => w.Offset / (double)R)));
    var e3 = EditEngine.RealignWords(w5, "раз два и ещё вот три четыре", 5L * R)!;
    Check(e3.Count == 7 && e3[5].Offset == 2L * R && e3[6].Offset == 3L * R && e3.Zip(e3.Skip(1), (x, y) => y.Offset > x.Offset).All(v => v), "Вставка слов и удаление последнего: порядок времени не нарушен", string.Join(" ", e3.Select(w => w.Offset / (double)R)));
    var e4 = EditEngine.RealignWords(w5, "совсем другой текст", 5L * R)!;
    Check(e4.Count == 3 && e4.Zip(e4.Skip(1), (x, y) => y.Offset > x.Offset).All(v => v) && e4[^1].Offset < 5L * R && EditEngine.RealignWords(null, "а б", R) is null, "Полностью новый текст распределяется по длине реплики; без времени слов оно не выдумывается");
    var stE = new EditState([new Segment(0, 60L * R)], [new Cue(1, 10L * R, 15L * R, "раз два три четыре пять", false, w5)], [], "Трек 1", 2);
    var stE2 = EditEngine.UpdateCueTexts(stE, new Dictionary<int, string> { [1] = "Раз, два, три, четыре, пять!" });
    Check(stE2.Cues[0].Words is { Count: 5 } && stE2.Cues[0].Words![2].Offset == 2L * R && EditEngine.UpdateCue(stE, 1, 10L * R, 15L * R, "раз два три", false).Cues[0].Words is { Count: 3 }, "Правка в окне отрезка и в окне реплики сохраняет время слов");

    // распознанный текст кладётся только на свой участок
    var stR = new EditState([new Segment(0, 100L * R)], [new Cue(1, 5L * R, 9L * R, "до"), new Cue(2, 21L * R, 24L * R, "старое"), new Cue(3, 50L * R, 52L * R, "после")], [], "Трек 1", 4);
    var rec = new List<RawCue> { new(0.5, 3.0, "Первая фраза.", [new RawWord(0.5, "Первая"), new RawWord(1.5, "фраза.")]), new(4.0, 9.5, "Вторая.", [new RawWord(4.0, "Вторая.")]) };
    var stR2 = EditEngine.ReplaceCuesInRange(stR, 20L * R, 30L * R, rec, R);
    Check(stR2.Cues.Length == 4 && stR2.Cues.Select(c => c.Text).SequenceEqual(["до", "Первая фраза.", "Вторая.", "после"]) && stR2.Cues[1].Start == 20L * R + R / 2 && stR2.Cues[1].Words![1].Offset == R && stR2.Cues[2].End == 29L * R + R / 2 && stR2.Cues.Select(c => c.Id).Distinct().Count() == 4,
        "Распознанный текст заменяет реплики только внутри отрезка и ложится на время монтажной шкалы");

    string wl = Path.Combine(outDir, "Слова");
    var planW = FragmentSaver.Plan(sw0, R, 9L * R, 15L * R, "Счёт", "Проверка", wl, wl, enc, new TextOptions { Txt = true, Vtt = true, Zip = true }, SubtitleKind.Manual);
    var planV = FragmentSaver.Plan(sw0, R, 9L * R, 15L * R, "Счёт", "Проверка", wl, wl, enc, new TextOptions { Txt = true, Vtt = true }, SubtitleKind.Manual);
    Check(planV.TextFiles.First(f => f.Path.EndsWith(".vtt")).Content.Contains("<c>раз</c><00:00:02.000><c> два</c>") && planW.ZipEntries.First(z => z.Name == "track.json").Content.Contains("\"t\": 2"),
        "При экспорте время слов попадает в VTT и в track.json (от начала файла)");
    var tc = new TrackCue(10, 14, "раз два три четыре");
    var est = tc.WordsOrEstimate();
    Check(est.Count == 4 && est[0].Time == 10 && est.Zip(est.Skip(1), (x, y) => y.Time > x.Time).All(v => v) && est[^1].Time < 14 && new TrackCue(0, 1, "a", [new TrackWord(0.5, "a")]).WordsOrEstimate()[0].Time == 0.5,
        "Плеер: без точного времени слова распределяются по длине фразы, с точным — берётся оно");
}

// ---------- 7к ----------
Section("7к. Плееры: каждое предложение с новой строки");
{
    var got = Sentences.Split("Итак, первый вопрос. Пишет Андрей: стоит ли? Да, т. е. стоит. Так писал А. С. Пушкин в г. Москве! «Зачем?» — спросил он. Всё");
    string[] want = ["Итак, первый вопрос.", "Пишет Андрей: стоит ли?", "Да, т. е. стоит.", "Так писал А. С. Пушкин в г. Москве!", "«Зачем?» — спросил он.", "Всё"];
    Check(got.SequenceEqual(want), "Сокращения, инициалы и прямая речь не разрывают предложение", string.Join(" | ", got));
    TrackCue Cue(double a, double b, string s) => new(a, b, s);
    var lines = Sentences.Lines([Cue(0, 2, "Сегодня мы поговорим"), Cue(4.5, 6, "о памяти. Память бывает"), Cue(6, 7, "разной."), Cue(10, 11, "Вот пример.")]);
    Check(lines.Count == 3 && string.Join(" ", lines[0].Words.Select(w => w.Text)) == "Сегодня мы поговорим о памяти." && lines[2].AfterPause && !lines[1].AfterPause,
        "Пауза внутри предложения строку не рвёт, после долгой паузы между предложениями — промежуток", string.Join(" | ", lines.Select(l => string.Join(" ", l.Words.Select(w => w.Text)))));
    var bare = Sentences.Lines([Cue(0, 2, "всем добрый вечер друзья"), Cue(4, 6, "сегодня вопросы слушателей")]);
    Check(bare.Count == 2, "Без пунктуации (автосубтитры) строки делятся по паузам", bare.Count.ToString());
}

// ---------- 7л ----------
Section("7л. Облако: телефон забирает отрезки с компьютера по зашифрованному соединению");
{
    string lib = Path.Combine(outDir, "Плеер"), phone = Path.Combine(outDir, "Телефон");
    string[] folders = [Path.Combine(lib, "Аудио"), Path.Combine(lib, "Текст"), Path.Combine(lib, "Пакеты")];
    string code = Cloud.NewCode();
    Check(Cloud.IsValidCode(code) && Cloud.IsValidCode(code.ToLowerInvariant().Replace("-", " ")) && !Cloud.IsValidCode("ABC"), "Код из 12 знаков; регистр и дефисы не важны", code);
    var journal = new List<string>();
    using var server = new CloudServer(() => TrackLibrary.Scan(folders), code, port: 0);
    server.Log += l => { lock (journal) journal.Add(l); };
    server.Start();
    string address = "127.0.0.1:" + server.Port;
    Task<CloudSyncResult> Sync(string c) => CloudClient.SyncAsync(c, address, phone, null, default, server.Port);

    var first = await Sync(code);
    var mirrored = TrackLibrary.Scan([phone]);
    Check(first.Total > 0 && first.Downloaded == first.Total && mirrored.Count == 3 && mirrored.All(t => t.HasTimings == TrackLibrary.Scan(folders).First(o => o.Title == t.Title).HasTimings),
        "Первая синхронизация переносит все три отрезка с текстом и таймкодами", $"{first.Downloaded} из {first.Total}; отрезков {mirrored.Count}");
    string pkg = Directory.GetFiles(phone, "*" + TrackPackage.Extension, SearchOption.AllDirectories).Single();
    Check(File.ReadAllBytes(pkg).AsSpan().SequenceEqual(File.ReadAllBytes(Directory.GetFiles(Path.Combine(lib, "Пакеты"), "*" + TrackPackage.Extension).Single())),
        "Защищённый .amtrack копируется байт в байт и остаётся зашифрованным");
    var second = await Sync(code);
    Check(second.Downloaded == 0 && second.Removed == 0, "Повторная синхронизация ничего не качает", $"{second.Downloaded}/{second.Removed}");

    string textFile = Directory.GetFiles(Path.Combine(lib, "Текст"), "*.txt").First(f => TrackLibrary.ParseTxt(File.ReadAllText(f), "").Title == "Без таймкодов");
    File.AppendAllText(textFile, "Дописанная строка.\n");
    var changed = await Sync(code);
    Check(changed.Downloaded == 1 && TrackLibrary.Scan([phone]).First(t => t.Title == "Без таймкодов").Lines.Contains("Дописанная строка."), "Исправленный текст докачивается один", changed.Downloaded.ToString());

    string kept = File.ReadAllText(textFile);
    File.Delete(textFile); // отрезок без текстового файла перестаёт быть отрезком — на телефоне он тоже исчезает
    var removed = await Sync(code);
    Check(removed.Removed >= 2 && TrackLibrary.Scan([phone]).Count == 2, "Удалённое на компьютере убирается с телефона", $"убрано {removed.Removed}");
    File.WriteAllText(textFile, kept);

    bool refused = false;
    try { await Sync(Cloud.NewCode()); } catch (CloudCodeException) { refused = true; }
    bool logged; lock (journal) logged = journal.Any(l => l.Contains("неверный код"));
    Check(refused && logged, "Чужой код отклоняется и попадает в журнал");
    var found = await CloudClient.DiscoverAsync(server.Port, TimeSpan.FromSeconds(2), default);
    Check(found.Any(e => e.Port == server.Port), "Компьютер находится в сети сам, без ввода адреса", string.Join(", ", found));

    string link = Cloud.PairingLink(code, ["192.168.1.50", "10.0.0.5"]);
    Check(Cloud.TryParsePairing(link, out var scanned, out var places) && scanned == code && places == $"192.168.1.50:{Cloud.Port}, 10.0.0.5:{Cloud.Port}",
        "QR-код передаёт телефону код и адреса компьютера", link.Replace(Cloud.NormalizeCode(code), "…"));
    Check(Cloud.TryParsePairing("audiomark://cloud?code=" + code + "&at=8.8.8.8:47815,192.168.1.2:47815", out _, out var home) && home == "192.168.1.2:47815"
          && !Cloud.TryParsePairing("https://example.com/?code=" + code, out _, out _) && !Cloud.TryParsePairing("audiomark://cloud?code=ABC&at=", out _, out _),
        "Чужой QR-код и адреса вне домашней сети не принимаются", home);
    var listed = await CloudClient.SyncAsync(code, "127.0.0.1:1, " + address, phone, null, default, server.Port);
    Check(listed.Address == address, "Из нескольких адресов берётся тот, что отвечает", listed.Address);
}

// ---------- 7м ----------
{
    // пароли к закрытым отрезкам телефон получает вместе с файлами
    string code = Cloud.NewCode(), box = Path.Combine(outDir, "телефон с паролем");
    using var server = new CloudServer(() => TrackLibrary.Scan([Path.Combine(outDir, "С паролем")]), code, 47911, false, System.Net.IPAddress.Loopback, () => ["пароль для телефона", "кор"]);
    server.Start();
    var r = await CloudClient.SyncAsync(code, "127.0.0.1:47911", box, null, default, 47911);
    using var older = new CloudServer(() => TrackLibrary.Scan([Path.Combine(outDir, "С паролем")]), code, 47912, false, System.Net.IPAddress.Loopback);
    older.Start();
    var r2 = await CloudClient.SyncAsync(code, "127.0.0.1:47912", box, null, default, 47912);
    Check(r.Downloaded > 0 && r.Passwords.SequenceEqual(["пароль для телефона"]) && r2.Passwords.Count == 0, "Компьютер передаёт телефону пароли вместе с отрезками; без них синхронизация работает как раньше");
}

Section("7м. Своя загрузка компонентов распознавания (на поддельном сервере, без интернета)");
{
    string dir = Path.Combine(outDir, "Компоненты"), src = Path.Combine(dir, "src"), target = Path.Combine(dir, "speech");
    Directory.CreateDirectory(Path.Combine(src, "pack", "lib"));
    var plainBytes = new byte[3 * 1024 * 1024 + 17];
    new Random(5).NextBytes(plainBytes);
    File.WriteAllText(Path.Combine(src, "pack", "lib", "nvidia_one.dll"), "one");
    File.WriteAllText(Path.Combine(src, "pack", "lib", "nvidia_two.dll"), "two");
    File.WriteAllText(Path.Combine(src, "pack", "lib", "readme.txt"), "лишнее");
    string zip = Path.Combine(src, "libs.zip"), tbz = Path.Combine(src, "model.tar.bz2");
    System.IO.Compression.ZipFile.CreateFromDirectory(Path.Combine(src, "pack"), zip);
    var tar = await ProcessRunner.RunAsync(Path.Combine(Environment.SystemDirectory, "tar.exe"), ["-cjf", tbz, "-C", Path.Combine(src, "pack"), "lib"], default);
    var served = new FakeFiles(new() { ["/model.bin"] = plainBytes, ["/libs.zip"] = File.ReadAllBytes(zip), ["/model.tar.bz2"] = File.ReadAllBytes(tbz) });
    SpeechDownload D(string name, SpeechArchive kind = SpeechArchive.None, params string[] pick)
    {
        var bytes = served.Files["/" + name];
        return new("https://example.invalid/" + name, bytes.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(), kind, pick);
    }
    SpeechPart[] parts =
    [
        new("Модель", "model", [D("model.bin")], ["model.bin"]),
        new("Архив zip", "runtime", [D("libs.zip", SpeechArchive.Zip, "nvidia*.dll")], ["nvidia_one.dll", "nvidia_two.dll"]),
        new("Архив tar.bz2", "tar", [D("model.tar.bz2", SpeechArchive.TarBz2, "nvidia_one.dll")], ["nvidia_one.dll"]),
    ];
    // половина файла уже скачана раньше — должна докачаться только вторая
    Directory.CreateDirectory(Path.Combine(target, ".download"));
    File.WriteAllBytes(Path.Combine(target, ".download", "model.bin.part"), plainBytes[..(plainBytes.Length / 2)]);
    using var http = new HttpClient(served);
    await SpeechSetup.InstallAsync(parts, target, http, null, default);
    Check(File.ReadAllBytes(Path.Combine(target, "model", "model.bin")).AsSpan().SequenceEqual(plainBytes) && served.Ranges.Contains(plainBytes.Length / 2),
        "Обычный файл докачивается с места обрыва и проверяется по SHA-256");
    Check(tar.ExitCode == 0 && File.ReadAllText(Path.Combine(target, "runtime", "nvidia_two.dll")) == "two" && File.ReadAllText(Path.Combine(target, "tar", "nvidia_one.dll")) == "one"
        && !File.Exists(Path.Combine(target, "runtime", "readme.txt")) && !File.Exists(Path.Combine(target, "tar", "nvidia_two.dll")),
        "Из архивов zip и tar.bz2 берутся только нужные файлы");
    Check(!Directory.Exists(Path.Combine(target, ".download")) && parts.All(p => SpeechSetup.IsPresent(p, target)), "Временная папка убрана, все компоненты на месте");
    served.Files["/bad.bin"] = [1, 2, 3, 4];
    bool damaged = false;
    var bad = new SpeechPart("Повреждённый", "bad", [new("https://example.invalid/bad.bin", 4, new string('0', 64))], ["bad.bin"]);
    try { await SpeechSetup.InstallAsync([bad], target, http, null, default); } catch (IOException) { damaged = true; }
    Check(damaged && !File.Exists(Path.Combine(target, "bad", "bad.bin")) && !File.Exists(Path.Combine(target, ".download", "bad.bin.part")), "Файл с чужой контрольной суммой не устанавливается");
    Check(SpeechSetup.PartsFor(Transcriber.Engines[0]).All(p => p.Downloads.All(d => d.Url.StartsWith("https://") && d.Sha256.Length == 64 && d.Size > 0)),
        "У всех настоящих загрузок есть адрес https, размер и контрольная сумма");
}

// ---------- 8 ----------
Section("8. Ошибка или отмена экспорта не приводит к потере фрагмента");
{
    var before = doc.State;
    string blocker = Path.Combine(outDir, "Занято");
    File.WriteAllText(blocker, "x"); // файл на месте папки «Текст» — запись текста невозможна
    var plan = FragmentSaver.Plan(doc.State, R, 1000L * R, 1060L * R, "Сбой", doc.Title, audioDir, blocker, enc, txt, doc.SubtitleKind);
    string? msg = null;
    try { await doc.CutAndSaveAsync(plan, enc, null, null, default); } catch (ExportException ex) { msg = ex.Message; }
    Check(msg is not null, "Ошибка записи текста сообщается", msg);
    Check(ReferenceEquals(doc.State, before), "Проект не изменён: фрагмент не вырезан");
    Check(!File.Exists(plan.AudioPath) && !File.Exists(plan.AudioPath + ".part"), "Неполная пара не оставлена: аудио удалено");

    using var cts = new CancellationTokenSource();
    var plan2 = FragmentSaver.Plan(doc.State, R, 0, doc.State.Length, "Отмена", doc.Title, audioDir, textDir, enc, txt, doc.SubtitleKind);
    bool cancelled = false;
    var prog = new SyncProgress(v => { if (v > 0.2) cts.Cancel(); });
    try { await doc.CutAndSaveAsync(plan2, enc, null, prog, cts.Token); } catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled && ReferenceEquals(doc.State, before), "Отмена: проект не изменён");
    Check(!plan2.AllPaths.Any(File.Exists) && !File.Exists(plan2.AudioPath + ".part"), "Отмена: файлов не осталось");

    var plan3 = FragmentSaver.Plan(doc.State, R, 1000L * R, 1060L * R, "Успех", doc.Title, audioDir, textDir, enc, txt, doc.SubtitleKind);
    await doc.CutAndSaveAsync(plan3, enc, null, null, default);
    Check(doc.State.Length == before.Length - 60L * R && plan3.AllPaths.All(File.Exists), "Успешное «Вырезать и сохранить»: пара записана, участок вырезан");
    doc.Undo();
    Check(ReferenceEquals(doc.State, before), "…и отменяется одним Ctrl+Z");
}

// ---------- 9 ----------
Section("9. Проект сохраняется, закрывается и открывается снова");
{
    doc.Apply(EditEngine.AddRegion(doc.State, 600L * R, 900L * R, "Основная часть"), "Отрезок");
    doc.Apply(EditEngine.Split(doc.State, 1203L * R), "Разделение");
    doc.Effects.GainEnabled = true;
    doc.Effects.GainDb = 3;
    var saved = doc.State;
    string proj = Path.Combine(outDir, "Тест" + Document.ProjectExtension);
    doc.SaveProject(proj, 12345);
    Check(!doc.Dirty, "После сохранения проект не помечен как изменённый");
    doc.Dispose();
    var (d2, cursor) = await Document.OpenProjectAsync(proj, null, null, default);
    Check(d2.State.Segments.SequenceEqual(saved.Segments), "Монтаж звука восстановлен");
    Check(d2.State.Cues.SequenceEqual(saved.Cues), "Субтитры (включая пометки) восстановлены");
    Check(d2.State.Markers.SequenceEqual(saved.Markers) && d2.State.FirstTrackName == saved.FirstTrackName, "Границы и названия треков восстановлены");
    Check(cursor == 12345 && d2.Effects.GainEnabled && d2.Effects.GainDb == 3 && d2.History.Journal.Count > 0 && d2.Title == "Тестовая лекция", "Курсор, эффекты, журнал операций и название восстановлены");
    doc = d2;
}

// ---------- 11 ----------
Section("11. Экспорт M4A / MP3 / FLAC / WAV: файлы открываются и имеют правильную длительность");
{
    long a = 500L * R, b = 620L * R;
    foreach (var (fmt, codec) in new[] { (AudioFormat.M4a, "aac"), (AudioFormat.Mp3, "mp3"), (AudioFormat.Flac, "flac"), (AudioFormat.Wav, "pcm_s16le") })
    {
        var e = new EncodeSettings { Format = fmt };
        string p = Path.Combine(outDir, "Форматы", "экспорт" + e.Extension);
        await Exporter.EncodeAsync(doc.State, doc.Pcm, a, b, e, null, p, new AudioTags("Проверка", doc.Title, null), null, default);
        var info = await MediaInfo.ProbeAsync(p);
        var dec = await ProcessRunner.RunAsync(Tools.Ffmpeg, ["-v", "error", "-i", p, "-f", "null", "-"], default);
        long est = e.EstimateBytes(120, R, doc.Pcm.Channels, doc.Pcm.IsFloat);
        long real = new FileInfo(p).Length;
        Check(info.Codec == codec && Math.Abs(info.Duration - 120) < 0.06 && dec.ExitCode == 0 && dec.StdErr.Trim().Length == 0,
            $"{fmt}: кодек {info.Codec}, {info.Duration:0.000} с, декодируется без ошибок; размер {real / 1024} КБ (оценка {est / 1024} КБ)");
    }
    // lossless-цепочка: WAV-экспорт побитно совпадает с рабочим PCM
    string wav = Path.Combine(outDir, "Форматы", "экспорт.wav");
    var raw = await File.ReadAllBytesAsync(wav);
    var expect = new byte[R * doc.Pcm.BytesPerFrame];
    doc.Pcm.CopyRaw(doc.State.TimelineToSource(a), R, expect);
    int dataPos = raw.AsSpan().IndexOf("data"u8) + 8;
    Check(raw.AsSpan(dataPos, expect.Length).SequenceEqual(expect), "WAV: отсчёты побитно совпадают с монтажом (без лишнего перекодирования)");

    var fx = new EffectSettings { GainEnabled = true, GainDb = -6, Normalize = NormalizeMode.Peak, FadeInEnabled = true, FadeOutEnabled = true, DenoiseEnabled = true, EqEnabled = true };
    string pfx = Path.Combine(outDir, "Форматы", "эффекты.flac");
    await Exporter.EncodeAsync(doc.State, doc.Pcm, a, b, new EncodeSettings { Format = AudioFormat.Flac }, fx, pfx, null, null, default);
    var vd = await ProcessRunner.RunAsync(Tools.Ffmpeg, ["-v", "info", "-i", pfx, "-af", "volumedetect", "-f", "null", "-"], default);
    var mv = System.Text.RegularExpressions.Regex.Match(vd.StdErr, @"max_volume:\s*(-?[\d.]+) dB");
    Check(mv.Success && Math.Abs(double.Parse(mv.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)) < 12, "Цепочка эффектов (EQ, шумоподавление, нормализация, фейды) отрабатывает", mv.Value);
    var mono = new EncodeSettings { Format = AudioFormat.Mp3, Mp3Vbr = 4 };
    await Exporter.EncodeAsync(doc.State, doc.Pcm, a, b, mono, null, Path.Combine(outDir, "Форматы", "vbr.mp3"), null, null, default);
    Check((await MediaInfo.ProbeAsync(Path.Combine(outDir, "Форматы", "vbr.mp3"))).Duration is > 119.9 and < 120.1, "MP3 VBR экспортируется");
}
doc.Dispose();

// ---------- 10 + скорость ----------
if (perf)
{
    Section("10. 90-минутная запись: скорость импорта, отрисовки и экспорта");
    string big = Path.Combine(data, "Лекция 90 минут.m4a");
    await Gen(big, Speechy(5400, 48000), "-ac 2 -c:a aac -b:a 96k");
    WriteSrt(Path.ChangeExtension(big, ".srt"), 5400, 4);
    var cacheKeyDirs = Directory.Exists(AudioCache.Root) ? Directory.GetDirectories(AudioCache.Root).ToHashSet() : new HashSet<string>();
    sw.Restart();
    var d = await Document.ImportAsync(big, null, SubtitleKind.None, null, default);
    long tImport = sw.ElapsedMilliseconds;
    bool cold = !cacheKeyDirs.Contains(d.Audio.CacheDir);
    Console.WriteLine($"  импорт ({(cold ? "первый, с декодированием" : "из кеша")}): {tImport} мс, {d.Audio.Info.Describe()}, {TimeFmt.Hms(d.Pcm.Duration)}, реплик: {d.State.Cues.Length}");
    Check(Math.Abs(d.Pcm.Duration - 5400) < 0.1, "Длительность 90:00");
    if (cold) Check(tImport < 60000, $"Первый импорт 90 минут занял {tImport / 1000.0:0.0} с");
    d.Dispose();
    sw.Restart();
    d = await Document.ImportAsync(big, null, SubtitleKind.None, null, default);
    Check(sw.ElapsedMilliseconds < 3000, $"Повторное открытие из кеша: {sw.ElapsedMilliseconds} мс");

    int rate = d.SampleRate;
    // имитируем монтаж: 300 разрезов и удалений
    var st = d.State;
    for (int i = 0; i < 300; i++) st = EditEngine.Delete(st, (10L + i * 17) * rate, (11L + i * 17) * rate);
    int w = 3840, h = 600;
    var px = new uint[w * h];
    double worst = 0, sum = 0;
    int count = 0;
    foreach (double fpp in new[] { st.Length / (double)w, 65536, 20000, 5000, 1024, 400, 256, 100, 20, 4, 1, 0.25 })
    {
        for (int k = 0; k < 20; k++)
        {
            double start = (st.Length - fpp * w) * k / 19.0;
            var t0 = Stopwatch.GetTimestamp();
            WaveformRasterizer.Render(px, w, h, st, d.Pcm, d.Peaks, Math.Max(0, start), fpp, 0xFFD98A4A, 0xFF553322, 3.0, 0xFFEEBB88);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            worst = Math.Max(worst, ms);
            sum += ms;
            count++;
        }
    }
    Console.WriteLine($"  отрисовка волны 3840×600 после 300 правок: в среднем {sum / count:0.00} мс, худший кадр {worst:0.00} мс ({count} кадров на 12 масштабах)");
    Check(worst < 16.7, "Любой кадр волны рисуется быстрее 16,7 мс (60 кадров/с)");
    sw.Restart();
    for (int i = 0; i < 1000; i++) { var s2 = EditEngine.Delete(st, 2000L * rate, 2010L * rate); if (s2.Length == 0) break; }
    Console.WriteLine($"  правка монтажа (вырезание, {st.Cues.Length} реплик, {st.Segments.Length} сегментов): {sw.ElapsedMilliseconds / 1000.0:0.000} мс на операцию");

    foreach (var e in new[] { new EncodeSettings { Format = AudioFormat.M4a }, new EncodeSettings { Format = AudioFormat.Mp3 }, new EncodeSettings { Format = AudioFormat.Flac }, new EncodeSettings { Format = AudioFormat.Wav } })
    {
        string p = Path.Combine(outDir, "90 минут" + e.Extension);
        sw.Restart();
        await Exporter.EncodeAsync(d.State, d.Pcm, 0, d.State.Length, e, null, p, null, null, default);
        long ms = sw.ElapsedMilliseconds;
        var info = await MediaInfo.ProbeAsync(p);
        Check(Math.Abs(info.Duration - 5400) < 0.2, $"Экспорт 90 минут в {e.Describe(d.Pcm.Channels)}: {ms / 1000.0:0.0} с (×{5400000.0 / ms:0} от реального времени), {new FileInfo(p).Length / 1048576.0:0.0} МБ");
        File.Delete(p);
    }

    // пакетный экспорт 12 треков параллельно
    var tracks = Enumerable.Range(0, 12).Select(i => (a: i * 450L * rate, b: (i + 1) * 450L * rate)).ToList();
    sw.Restart();
    await Parallel.ForEachAsync(tracks, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 8) }, async (t, ct) =>
    {
        var plan = FragmentSaver.Plan(d.State, rate, t.a, t.b, "Трек", d.Title, Path.Combine(outDir, "Треки"), Path.Combine(outDir, "Треки"), enc, txt, d.SubtitleKind, filePrefix: $"{t.a / (450L * rate) + 1:00} ");
        await FragmentSaver.SaveAsync(plan, d.State, d.Pcm, enc, null, null, ct);
    });
    Check(Directory.GetFiles(Path.Combine(outDir, "Треки"), "*.m4a").Length == 12, $"Пакетный экспорт 12 треков (многопоточно): {sw.ElapsedMilliseconds / 1000.0:0.0} с");
    d.Dispose();
}

// ---------- 7н ----------
Section("7н. Файлы .amtrack в Windows: значок всегда, двойной щелчок — по настройке (во временном разделе реестра)");
if (OperatingSystem.IsWindows())
{
    const string scratch = @"Software\AudioMarkTests";
    Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(scratch, false);
    string icon = Path.Combine(outDir, AudioMark.App.TrackFileType.IconFile), oldIcon = Path.Combine(outDir, "amtrack.ico");
    File.Copy(Path.Combine(root, "assets", "icon", AudioMark.App.TrackFileType.IconFile), icon, true);
    File.Copy(icon, oldIcon, true);
    const string player = @"C:\P\AudioMarkPlayer.exe", editor = @"C:\E\AudioMark.exe";
    using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratch))
    {
        string? Read(string path) { using var k = key.OpenSubKey(path); return k?.GetValue(null) as string; }
        bool Player(bool open) => AudioMark.App.TrackFileType.ApplyPlayer(key, key, player, icon, open);
        bool Editor(bool open, string exe = editor, bool own = true) => AudioMark.App.TrackFileType.ApplyEditor(key, key, exe, icon, open, own);
        const string open = @"AudioMark.Track\shell\open\command", edit = @"AudioMark.Track\shell\edit\command", first = @"AudioMark.Track\shell";
        // запись прежней версии: старый значок на месте, но рисунок с тех пор обновился
        using (var k = key.CreateSubKey(@"AudioMark.Track\DefaultIcon")) k.SetValue(null, oldIcon);
        Check(Player(false) && Read(".amtrack") == "AudioMark.Track" && Read(@"AudioMark.Track\DefaultIcon") == icon && Read(open) is null && !Player(false),
            "Плеер без галочки записывает только значок (прежний заменён новым); повторный запуск ничего не переписывает");
        Player(true);
        Check(Read(open) == $"\"{player}\" \"%1\"" && Read(first) is null, "Галочка включена, редактора нет: двойной щелчок открывает плеер");
        Check(Editor(true) && Read(first) == "edit" && Read(edit) == $"\"{editor}\" \"%1\"" && Read(open) is not null && !Editor(true) && !Player(true),
            "Появился редактор: двойной щелчок открывает его, плеер остаётся в меню правой кнопки, программы не перебивают друг друга");
        string build = Path.Combine(outDir, "другая копия.exe");
        File.WriteAllText(build, "");
        Editor(true, build);
        Check(!Editor(true, editor, own: false) && Read(edit)!.Contains("другая копия") && Editor(true) && Read(edit)!.Contains(editor), "Копия из папки сборки не отбирает файлы у рабочей, установленная — забирает");
        Player(false);
        Check(Read(open) is null && Read(first) == "edit" && Read(edit) is not null, "Плеер убирает только свою запись");
        Check(Editor(false) && Read(first) is null && Read(edit) is null && key.OpenSubKey(first) is null && Read(@"AudioMark.Track\DefaultIcon") == icon, "Редактор выключен: его записи убраны, значок остался");
    }
    Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(scratch, false);
}

Console.WriteLine($"\nИТОГО: пройдено {passed}, не пройдено {failed}");
return failed == 0 ? 0 : 1;

sealed class SyncSend(Action<SendProgress> a) : IProgress<SendProgress>
{
    public void Report(SendProgress value) => a(value);
}

sealed class SyncProgress2(Action<OpProgress> a) : IProgress<OpProgress>
{
    public void Report(OpProgress value) => a(value);
}

sealed class SyncProgress(Action<double> a) : IProgress<double>
{
    public void Report(double value) => a(value);
}

/// <summary>Поддельный сайт загрузок: отдаёт файлы из памяти и поддерживает докачку.</summary>
sealed class FakeFiles(Dictionary<string, byte[]> files) : HttpMessageHandler
{
    public Dictionary<string, byte[]> Files { get; } = files;
    public List<long> Ranges { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!Files.TryGetValue(request.RequestUri!.AbsolutePath, out var bytes)) return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        long from = request.Headers.Range?.Ranges.First().From ?? 0;
        if (from > 0) Ranges.Add(from);
        return Task.FromResult(new HttpResponseMessage(from > 0 ? System.Net.HttpStatusCode.PartialContent : System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes, (int)from, bytes.Length - (int)from)
        });
    }
}
