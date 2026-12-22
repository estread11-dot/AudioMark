using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using AudioMark.Core;
using Microsoft.Win32;

namespace AudioMark.App;

public partial class MainWindow
{
    private sealed class Relay<T>(Action<T> a) : IProgress<T>
    {
        public void Report(T value) => a(value);
    }

    private const string MediaFilter = "Аудио, видео и проекты|*.m4a;*.aac;*.mp3;*.wav;*.flac;*.mp4;*.mkv;*.ogg;*.opus;*.webm;*.mka;*.m4b;*.amproj|Проекты AudioMark|*.amproj|Все файлы|*.*";

    // ================= Фоновые операции =================

    private async Task<bool> RunOp(string title, Func<IProgress<OpProgress>, CancellationToken, Task> work)
    {
        if (_busy) return false;
        _busy = true;
        _opCts = new CancellationTokenSource();
        OpPanel.Visibility = Visibility.Visible;
        OpTitle.Text = title;
        OpBar.Value = 0;
        OpPercent.Text = "0%";
        OpEta.Text = "";
        SetStatus(title + "…");
        RefreshCommands();
        var sw = Stopwatch.StartNew();
        long last = -100;
        var progress = new Progress<OpProgress>(p =>
        {
            if (!_busy) return;
            long now = sw.ElapsedMilliseconds;
            if (now - last < 40 && p.Fraction < 1) return;
            last = now;
            double f = Math.Clamp(p.Fraction, 0, 1);
            OpBar.Value = f;
            OpPercent.Text = $"{f * 100:0}%";
            if (p.Message is not null) OpTitle.Text = p.Message;
            if (f > 0.04 && f < 1 && now > 1500)
            {
                double remain = now / 1000.0 * (1 - f) / f;
                OpEta.Text = remain >= 60 ? $"осталось ≈ {remain / 60:0} мин {remain % 60:0} с" : $"осталось ≈ {Math.Max(1, remain):0} с";
            }
            else OpEta.Text = "";
        });
        try
        {
            await work(progress, _opCts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            _busy = false;
            Notify(title + ": отменено. Неполные файлы удалены, проект не изменён.");
            return false;
        }
        catch (Exception ex)
        {
            _busy = false;
            Notify(title + ": ошибка.");
            Dialogs.Error(this, title, ex.Message);
            return false;
        }
        finally
        {
            _busy = false;
            _opCts = null;
            OpPanel.Visibility = Visibility.Collapsed;
            RefreshCommands();
        }
    }

    // ================= Открытие и импорт =================

    private void OpenDialog()
    {
        var dlg = new OpenFileDialog { Title = "Открыть лекцию или проект", Filter = MediaFilter };
        if (Directory.Exists(App.Settings.LastOpenDir)) dlg.InitialDirectory = App.Settings.LastOpenDir;
        if (dlg.ShowDialog(this) == true) OpenPath(dlg.FileName);
    }

    private async void OpenPath(string path)
    {
        if (_busy || !ConfirmDiscard()) return;
        if (!File.Exists(path)) { Dialogs.Error(this, "Открытие", "Файл не найден:\n" + path); return; }
        App.Settings.LastOpenDir = Path.GetDirectoryName(path);
        if (Path.GetExtension(path).Equals(Document.ProjectExtension, StringComparison.OrdinalIgnoreCase)) await OpenProject(path);
        else await OpenMedia(path, null, SubtitleKind.None);
    }

    private async Task OpenMedia(string path, string? subtitles, SubtitleKind kind, bool findSidecar = true)
    {
        // файл проекта никогда не открывается как звук, откуда бы ни пришёл путь
        if (Path.GetExtension(path).Equals(Document.ProjectExtension, StringComparison.OrdinalIgnoreCase)) { await OpenProject(path); return; }
        StopPlayback();
        Document? doc = null;
        var sw = Stopwatch.StartNew();
        bool ok = await RunOp("Импорт: " + Path.GetFileName(path), async (p, ct) =>
        {
            doc = await Task.Run(() => Document.ImportAsync(path, subtitles, kind, p, ct, findSidecar), ct);
        });
        if (!ok || doc is null) return;
        SetDocument(doc);
        App.Settings.AddRecent(path);
        App.Settings.Save();
        Notify(doc.SubtitleKind == SubtitleKind.None
            ? $"Импорт завершён за {sw.Elapsed.TotalSeconds:0.0} с. Субтитры не найдены — звук можно редактировать без текста (Субтитры → Импортировать SRT/VTT)."
            : $"Импорт завершён за {sw.Elapsed.TotalSeconds:0.0} с. Субтитры: {doc.State.Cues.Length} реплик из «{Path.GetFileName(doc.SubtitlePath)}»" +
              (doc.SubtitleKind is SubtitleKind.Auto or SubtitleKind.AutoTranslated ? " — АВТОМАТИЧЕСКИЕ, возможны ошибки." : "."));
    }

    private async Task OpenProject(string path)
    {
        StopPlayback();
        string? sourceOverride = null;
        while (true)
        {
            Document? doc = null;
            long cursor = 0;
            SourceMissingException? missing = null;
            bool ok = await RunOp("Открытие проекта", async (p, ct) =>
            {
                try
                {
                    (doc, cursor) = await Task.Run(() => Document.OpenProjectAsync(path, sourceOverride, p, ct), ct);
                }
                catch (SourceMissingException ex) { missing = ex; }
            });
            if (missing is not null)
            {
                if (!Dialogs.Confirm(this, "Исходник не найден", $"Не найден исходный файл лекции:\n{missing.SourcePath}\n\nУказать его новое расположение?", "Указать файл")) return;
                var dlg = new OpenFileDialog { Title = "Где находится исходный файл лекции?", Filter = MediaFilter, FileName = Path.GetFileName(missing.SourcePath) };
                if (dlg.ShowDialog(this) != true) return;
                sourceOverride = dlg.FileName;
                continue;
            }
            if (!ok || doc is null) return;
            SetDocument(doc);
            if (sourceOverride is not null) doc.MarkDirty();
            Timeline.SetCursor(cursor);
            App.Settings.AddRecent(path);
            App.Settings.Save();
            Notify($"Проект открыт: {Path.GetFileName(path)}. Монтаж, субтитры и границы треков восстановлены.");
            return;
        }
    }

    private async void ImportUrl()
    {
        if (!ConfirmDiscard()) return;
        var dlg = new YoutubeDialog(this);
        dlg.ShowDialog();
        App.Settings.Save();
        if (dlg.Result is not { } r) return;
        // без галочки «Скачать также субтитры YouTube» запись открывается без текста, даже если рядом лежит старый файл субтитров
        await OpenMedia(r.AudioPath, r.SubtitlePath, r.Kind, findSidecar: App.Settings.YoutubeSubtitles);
        if (r.Warning is not null) Dialogs.Info(this, "Импорт по ссылке", "Звук загружен и открыт.\n\n" + r.Warning);
    }

    /// <summary>Дозагрузка субтитров по ссылке для уже открытой лекции (звук заново не скачивается).</summary>
    private async void FetchSubtitlesByUrl()
    {
        if (_doc is null) return;
        var doc = _doc;
        var audioPath = doc.Audio.Info.Path;
        var url = Dialogs.Input(this, "Загрузить субтитры по ссылке", "Ссылка на видео, к которому относится эта запись:", YtDlp.SavedUrlFor(audioPath) ?? "https://");
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        if (doc.State.Cues.Length > 0 && !Dialogs.Confirm(this, "Загрузить субтитры", "Текущие субтитры будут заменены загруженными. Операцию можно отменить (Ctrl+Z). Продолжить?", "Заменить")) return;
        string? path = null, warning = null;
        var kind = SubtitleKind.None;
        App.Settings.ApplyYoutubeAuth(true);
        bool ok = await RunOp("Загрузка субтитров", (p, ct) => Task.Run(async () =>
        {
            p.Report(new OpProgress(0.1, "Получение сведений по ссылке"));
            var info = await YtDlp.FetchInfoAsync(url, ct);
            if (info.BestSubtitleKind == SubtitleKind.None) { warning = info.SubtitleSummary; return; }
            var dir = Path.Combine(Path.GetDirectoryName(audioPath)!, "Субтитры");
            Directory.CreateDirectory(dir);
            (path, kind, warning) = await YtDlp.DownloadSubtitlesAsync(info, dir, Path.GetFileNameWithoutExtension(audioPath) + $" [{info.Id}]", p, ct);
        }, ct));
        YoutubeAuthStore.CleanupTemp();
        if (!ok) return;
        if (path is null) { Dialogs.Info(this, "Загрузка субтитров", warning ?? "Субтитры получить не удалось."); return; }
        try
        {
            StopPlayback();
            int n = doc.ImportSubtitles(path, kind);
            Notify($"Субтитры загружены: {n} реплик" + (kind is SubtitleKind.Auto or SubtitleKind.AutoTranslated ? " — АВТОМАТИЧЕСКИЕ, возможны ошибки." : "."));
        }
        catch (Exception ex) { Dialogs.Error(this, "Загрузка субтитров", ex.Message); }
    }

    /// <summary>Расшифровка звука локальной моделью (Parakeet v3 / GigaAM v4); результат заменяет субтитры (отменяется Ctrl+Z).</summary>
    private async void TranscribeAudio()
    {
        if (_doc is null || _busy) return;
        var doc = _doc;
        var dlg = new TranscribeDialog(this, doc);
        dlg.ShowDialog();
        App.Settings.Save();
        if (dlg.Engine is not { } engine) return;
        StopPlayback();
        var info = doc.Audio.Info;
        string name = Path.GetFileNameWithoutExtension(info.Path) + $".{engine.Key}.vtt";
        string outPath = Path.Combine(Path.GetDirectoryName(info.Path)!, name);
        try { using (File.Create(outPath + ".probe", 1, FileOptions.DeleteOnClose)) { } }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { outPath = Path.Combine(doc.Audio.CacheDir, name); }
        var sw = Stopwatch.StartNew();
        bool ok = await RunOp("Расшифровка речи", async (p, ct) =>
        {
            await Task.Run(() => Transcriber.TranscribeAsync(info, engine, outPath, doc.Audio.CacheDir, p, ct), ct);
        });
        if (!ok) return;
        try
        {
            int n = doc.ImportSubtitles(outPath);
            Notify($"Расшифровка готова за {sw.Elapsed.TotalSeconds:0} с: {n} фраз. Текст заменил прежние субтитры (Ctrl+Z вернёт их). Файл: {outPath}");
        }
        catch (Exception ex) { Dialogs.Error(this, "Расшифровка речи", ex.Message); }
    }

    private void ImportSubtitles()
    {
        var dlg = new OpenFileDialog { Title = "Импортировать субтитры", Filter = "Субтитры SRT и VTT|*.srt;*.vtt|Все файлы|*.*" };
        var dir = Path.GetDirectoryName(_doc!.Audio.Info.Path);
        if (Directory.Exists(dir)) dlg.InitialDirectory = dir;
        if (dlg.ShowDialog(this) == true) ImportSubtitlesFrom(dlg.FileName);
    }

    private void ImportSubtitlesFrom(string path)
    {
        if (_doc is null) return;
        if (_doc.State.Cues.Length > 0 && !Dialogs.Confirm(this, "Импорт субтитров", "Текущие субтитры будут заменены содержимым файла. Операцию можно отменить (Ctrl+Z). Продолжить?", "Заменить")) return;
        try
        {
            StopPlayback();
            int n = _doc.ImportSubtitles(path);
            Notify($"Импортировано реплик: {n}. Если текст расходится со звуком, используйте «Субтитры → Общее смещение».");
        }
        catch (Exception ex) { Dialogs.Error(this, "Импорт субтитров", ex.Message); }
    }

    private PreviewHost MakePreviewHost() => new()
    {
        Play = (x, y) => { if (_doc is not null && y > x) BeginPlayback(() => _player.Play(_doc.State, _doc.Pcm, x, y)); },
        Stop = StopPlayback,
        Position = () => _player.IsActive && !_player.IsFilePreview ? _player.Position : -1,
        ApplyText = edits =>
        {
            if (_doc is null) return false;
            StopPlayback();
            _doc.Apply(EditEngine.UpdateCueTexts(_doc.State, edits), $"Правка текста: {edits.Count} репл.");
            return true;
        },
        RecognizeMissing = () => string.Join("; ", Transcriber.Missing(CurrentSpeechEngine())),
        SetupSpeech = owner => new SpeechSetupDialog(owner, CurrentSpeechEngine()).ShowDialog(),
        Recognize = async (x, y, progress, ct) =>
        {
            if (_doc is null) return 0;
            var doc = _doc;
            var state = doc.State;
            var engine = CurrentSpeechEngine();
            var raw = await Task.Run(() => doc.RecognizeRangeAsync(state, x, y, engine, progress, ct), ct);
            if (!ReferenceEquals(doc, _doc) || !ReferenceEquals(state, doc.State)) throw new InvalidOperationException("Проект изменился во время распознавания — повторите.");
            return doc.ApplyRecognized(x, y, raw);
        }
    };

    /// <summary>Модель распознавания из настроек (по умолчанию Parakeet TDT 0.6B v3).</summary>
    private static SpeechEngine CurrentSpeechEngine() =>
        Transcriber.Engines.FirstOrDefault(e => e.Key == App.Settings.SpeechEngine) ?? Transcriber.Engines[0];

    private bool SaveProject(bool saveAs)
    {
        if (_doc is null) return false;
        var path = _doc.ProjectPath;
        if (path is null || saveAs)
        {
            var dlg = new SaveFileDialog
            {
                Title = "Сохранить проект", Filter = "Проект AudioMark|*.amproj", AddExtension = true, DefaultExt = Document.ProjectExtension,
                FileName = FileNaming.Sanitize(_doc.Title) + Document.ProjectExtension
            };
            var dir = path is not null ? Path.GetDirectoryName(path) : Path.GetDirectoryName(_doc.Audio.Info.Path);
            if (Directory.Exists(dir)) dlg.InitialDirectory = dir;
            if (dlg.ShowDialog(this) != true) return false;
            path = dlg.FileName;
        }
        try
        {
            _doc.SaveProject(path, Timeline.CursorPos);
            App.Settings.AddRecent(path);
            App.Settings.Save();
            Notify("Проект сохранён: " + path);
            return true;
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Сохранение проекта", ex.Message);
            return false;
        }
    }

    // ================= Сохранение фрагментов и экспорт =================

    private void SaveFragment(bool cut)
    {
        if (_doc is null || !Timeline.HasSelection) return;
        long a = Timeline.SelStart, b = Timeline.SelEnd;
        string name = _doc.State.GetTracks().Where(t => t.Start <= a && a < t.End).OrderBy(t => t.Length).FirstOrDefault()?.Name ?? "Фрагмент";
        SaveFragmentRange(a, b, name, cut);
    }

    private async void SaveFragmentRange(long a, long b, string name, bool cut, bool clearMarks = false)
    {
        if (_doc is null || b <= a) return;
        var doc = _doc;
        var st = doc.State;
        StopPlayback();
        var dlg = new ExportDialog(this, doc, cut ? ExportMode.CutFragment : ExportMode.Fragment, a, b, name, null, MakePreviewHost());
        dlg.ShowDialog();
        StopPlayback();
        if (clearMarks)
        {
            // метки начала и конца сделали своё дело — на шкале их больше нет
            Timeline.MarkIn = -1;
            Timeline.SetCursor(b, true, false);
        }
        if (dlg.Result is not { } req)
        {
            if (clearMarks) Notify("Метки сняты. Поставьте курсор в начало следующего места и нажмите M.");
            return;
        }
        st = doc.State; // текст мог быть исправлен в окне фрагмента
        var plan = req.Plans[0];
        string title = cut ? "Вырезать и сохранить" : "Сохранение фрагмента";
        bool ok = await RunOp(title, async (p, ct) =>
        {
            var prog = new Relay<double>(v => p.Report(new OpProgress(v, $"{title}: «{plan.DisplayName}»")));
            if (cut) await doc.CutAndSaveAsync(plan, req.Encode, req.Effects, prog, ct);
            else await Task.Run(() => FragmentSaver.SaveAsync(plan, st, doc.Pcm, req.Encode, req.Effects, prog, ct), ct);
        });
        if (!ok)
        {
            if (cut) Notify("Фрагмент НЕ вырезан: запись файлов не завершилась. Проект не изменён.");
            return;
        }
        if (cut) Timeline.SetCursor(plan.Start);
        Notify((cut ? "Сохранено и вырезано: " : "Сохранено: ") + Path.GetFileName(plan.ResultPath) + (plan.TextFiles.Count > 0 ? " + " + string.Join(", ", plan.TextFiles.Select(t => Path.GetExtension(t.Path).TrimStart('.').ToUpperInvariant())) : "") +
               (cut ? ". Ctrl+Z вернёт участок в проект (файлы останутся)." : "."));
    }

    private async void Export()
    {
        if (_doc is null) return;
        var doc = _doc;
        var dlg = new ExportDialog(this, doc, ExportMode.Export, Timeline.SelStart, Timeline.SelEnd, "Фрагмент", w => EditTextRange(w, 0, doc.State.Length));
        dlg.ShowDialog();
        if (dlg.Result is not { } req) return;
        StopPlayback();
        var st = doc.State;
        var plans = req.Plans;
        var fractions = new double[plans.Count];
        int done = 0;
        var sw = Stopwatch.StartNew();
        bool ok = await RunOp("Экспорт", (p, ct) => Task.Run(async () =>
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, plans.Count),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8), CancellationToken = ct },
                async (i, c) =>
                {
                    var prog = new Relay<double>(v =>
                    {
                        fractions[i] = v;
                        p.Report(new OpProgress(fractions.Sum() / plans.Count,
                            plans.Count == 1 ? $"Экспорт: «{plans[0].DisplayName}»" : $"Экспорт треков: готово {Volatile.Read(ref done)} из {plans.Count}"));
                    });
                    await FragmentSaver.SaveAsync(plans[i], st, doc.Pcm, req.Encode, req.Effects, prog, c);
                    Interlocked.Increment(ref done);
                });
        }, ct));
        if (!ok)
        {
            if (done > 0) Notify($"Экспорт прерван. Полностью записано файлов: {done} из {plans.Count}; незавершённые удалены.");
            return;
        }
        long bytes = plans.Sum(pl => new FileInfo(pl.ResultPath).Length);
        string msg = $"Экспорт завершён за {sw.Elapsed.TotalSeconds:0.0} с.\nАудиофайлов: {plans.Count} ({Ui.Size(bytes)}), формат: {req.Encode.Describe(doc.Pcm.Channels)}.\n\nАудио: {Path.GetDirectoryName(plans[0].ResultPath)}" +
                     (plans[0].TextFiles.Count > 0 ? $"\nТекст: {Path.GetDirectoryName(plans[0].TextFiles[0].Path)}" : "");
        Notify($"Экспорт завершён: {plans.Count} файл(ов), {Ui.Size(bytes)}.");
        if (Dialogs.Confirm(this, "Экспорт завершён", msg, "Открыть папку", "Закрыть"))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{plans[0].ResultPath}\"") { UseShellExecute = true });
    }

    // ================= Правка =================

    private bool Apply(EditState newState, string name)
    {
        if (_doc is null || _busy) return false;
        StopPlayback();
        return _doc.Apply(newState, name);
    }

    private string Dur(long frames) => TimeFmt.HmsMs(_doc!.ToSec(frames));

    private void ReportReview(EditState before, string done)
    {
        int added = _doc!.State.Cues.Count(c => c.NeedsReview) - before.Cues.Count(c => c.NeedsReview);
        Notify(done + (added > 0 ? $" Реплик на границе помечено для ручной проверки: {added} (F8 — перейти)." : ""));
    }

    private void Undo()
    {
        if (_doc is null) return;
        StopPlayback();
        var name = _doc.History.UndoName;
        if (_doc.Undo()) Notify("Отменено: " + name + " (звук и текст восстановлены вместе).");
    }

    private void Redo()
    {
        if (_doc is null) return;
        StopPlayback();
        var name = _doc.History.RedoName;
        if (_doc.Redo()) Notify("Повторено: " + name);
    }

    private void Cut()
    {
        if (_doc is null || !Timeline.HasSelection) return;
        long a = Timeline.SelStart, b = Timeline.SelEnd;
        var before = _doc.State;
        _clipboard = EditEngine.Extract(before, a, b);
        if (Apply(EditEngine.Delete(before, a, b), $"Вырезание {Dur(b - a)}"))
        {
            Timeline.SetCursor(a);
            ReportReview(before, $"Вырезано {Dur(b - a)} звука и {_clipboard.Cues.Length} реплик; последующий текст сдвинут.");
        }
    }

    private void Copy()
    {
        if (_doc is null || !Timeline.HasSelection) return;
        _clipboard = EditEngine.Extract(_doc.State, Timeline.SelStart, Timeline.SelEnd);
        Notify($"Скопировано: {Dur(_clipboard.Length)} звука и {_clipboard.Cues.Length} реплик.");
        RefreshCommands();
    }

    private void Paste()
    {
        if (_doc is null || _clipboard is null) return;
        if (Timeline.HasSelection)
        {
            long a = Timeline.SelStart, b = Timeline.SelEnd;
            var before = _doc.State;
            var st = EditEngine.Insert(EditEngine.Delete(before, a, b), a, _clipboard);
            if (Apply(st, $"Вставка с заменой {Dur(_clipboard.Length)}"))
            {
                Timeline.SetSelection(a, a + _clipboard.Length);
                ReportReview(before, "Выделение заменено содержимым буфера (звук и текст).");
            }
        }
        else PasteAt(Timeline.CursorPos);
    }

    private void PasteAt(long pos)
    {
        if (_doc is null || _clipboard is null) return;
        var before = _doc.State;
        if (Apply(EditEngine.Insert(before, pos, _clipboard), $"Вставка {Dur(_clipboard.Length)}"))
        {
            Timeline.SetSelection(pos, pos + _clipboard.Length);
            ReportReview(before, $"Вставлено {Dur(_clipboard.Length)} звука и {_clipboard.Cues.Length} реплик; таймкоды пересчитаны.");
        }
    }

    private void DeleteSelection()
    {
        if (_doc is null || !Timeline.HasSelection) return;
        long a = Timeline.SelStart, b = Timeline.SelEnd;
        var before = _doc.State;
        if (Apply(EditEngine.Delete(before, a, b), $"Удаление {Dur(b - a)}"))
        {
            Timeline.SetCursor(a);
            ReportReview(before, $"Удалено {Dur(b - a)}; последующие субтитры сдвинуты ровно на эту длительность.");
        }
    }

    private void SplitAt(long pos)
    {
        if (_doc is null) return;
        var before = _doc.State;
        if (pos <= 0 || pos >= before.Length) { Notify("Разделить можно только внутри записи."); return; }
        if (EditEngine.HasSplitAt(before, pos) && before.CueAt(pos) is not { } c0) { Notify("В этой точке уже есть разрез."); return; }
        if (Apply(EditEngine.Split(before, pos), $"Разделение в {TimeFmt.Hms(_doc.ToSec(pos))}"))
        {
            Timeline.SetCursor(pos, true, false);
            ReportReview(before, $"Разрез в {Dur(pos)}.");
        }
    }

    private void MarkIn()
    {
        if (_doc is null) return;
        long pos = CurrentPos();
        if (Timeline.HasSelection && pos < Timeline.SelEnd && !_player.IsActive) { Timeline.SetSelection(pos, Timeline.SelEnd); Notify($"Начало участка перенесено в {Dur(pos)}."); return; }
        if (Timeline.HasSelection) Timeline.ClearSelection();
        Timeline.MarkIn = pos;
        Notify($"Метка начала: {Dur(pos)}. Слушайте дальше и нажмите W там, где участок заканчивается.");
    }

    private void MarkOut()
    {
        if (_doc is null) return;
        long pos = CurrentPos();
        long start = Timeline.MarkIn >= 0 ? Timeline.MarkIn : Timeline.HasSelection ? Timeline.SelStart : -1;
        if (start < 0) { Notify("Сначала поставьте метку начала (Q)."); return; }
        if (pos <= start) { Notify("Метка конца должна быть правее метки начала."); return; }
        bool playing = _player.IsPlaying && !_player.IsFilePreview;
        if (playing) StopPlayback();
        Timeline.MarkIn = -1;
        Timeline.SetSelection(start, pos, false);
        Notify($"Участок {Dur(start)} – {Dur(pos)} выделен ({Dur(pos - start)}). Пробел — прослушать; «Сохранить фрагмент» или «Вырезать и сохранить» — открыть окно фрагмента.");
    }

    private void SelectCueRange()
    {
        if (CueAtCursor() is { } c) Timeline.SetSelection(c.Start, c.End);
        else Notify("Под курсором нет реплики.");
    }

    private void EditCue(Cue cue)
    {
        if (_doc is null || _busy) return;
        var current = _doc.State.Cues.FirstOrDefault(c => c.Id == cue.Id);
        if (current is null) return;
        StopPlayback();
        var dlg = new CueDialog(this, _doc, current, (a, b) => PlayRange(a, b));
        dlg.ShowDialog();
        StopPlayback();
        if (dlg.Delete) Apply(EditEngine.RemoveCue(_doc.State, current.Id), "Удаление реплики");
        else if (dlg.Result is { } r && (r.Start != current.Start || r.End != current.End || r.Text != current.Text || r.Review != current.NeedsReview))
            Apply(EditEngine.UpdateCue(_doc.State, current.Id, r.Start, r.End, r.Text, r.Review), "Правка реплики");
    }

    /// <summary>Редактор текста участка (выделения или всей лекции). Возвращает true, если текст изменён.</summary>
    public bool EditTextRange(Window owner, long a, long b)
    {
        if (_doc is null || _busy) return false;
        StopPlayback();
        var dlg = new TextEditorDialog(owner, _doc, a, b, (x, y) => PlayRange(x, y), StopPlayback);
        dlg.ShowDialog();
        StopPlayback();
        if (dlg.Result is not { Count: > 0 } r) return false;
        bool ok = Apply(EditEngine.UpdateCueTexts(_doc.State, r), $"Правка текста: {r.Count} репл.");
        if (ok) Notify($"Текст исправлен в {r.Count} репликах. Теперь участок можно сохранить или экспортировать вместе с текстом.");
        return ok;
    }

    private void EditText()
    {
        if (_doc is null) return;
        if (Timeline.HasSelection) EditTextRange(this, Timeline.SelStart, Timeline.SelEnd);
        else if (CurrentTrack() is { } t) EditTextRange(this, t.Start, t.End);
        else EditTextRange(this, 0, _doc.State.Length);
    }

    private void AddCue()
    {
        if (_doc is null || !Timeline.HasSelection) return;
        var text = Dialogs.Input(this, "Новая реплика", $"Текст для участка {Dur(Timeline.SelStart)} – {Dur(Timeline.SelEnd)}:", "");
        if (text is not null) Apply(EditEngine.AddCue(_doc.State, Timeline.SelStart, Timeline.SelEnd, text), "Добавление реплики");
    }

    private void GoToReview(int dir)
    {
        if (_doc is null) return;
        var list = _doc.State.Cues.Where(c => c.NeedsReview).ToList();
        if (list.Count == 0) return;
        long pos = Timeline.CursorPos;
        var cue = dir > 0 ? list.FirstOrDefault(c => c.Start > pos) ?? list[0] : list.LastOrDefault(c => c.Start < pos) ?? list[^1];
        if ((cue.End - cue.Start) / Timeline.Fpp < 160)
        {
            double fpp = Math.Max(1, (cue.End - cue.Start) / 320.0);
            Timeline.SetView(cue.Start - Timeline.ActualWidth * 0.35 * fpp, fpp);
        }
        Timeline.SetCursor(cue.Start);
        Notify($"Реплика для проверки {list.IndexOf(cue) + 1} из {list.Count}. F2 — исправить текст и время, Пробел — прослушать.");
    }

    private void ShiftSubtitles()
    {
        if (_doc is null) return;
        var dlg = new OffsetDialog(this);
        dlg.ShowDialog();
        if (dlg.Seconds is not { } sec || sec == 0) return;
        if (Apply(EditEngine.ShiftAllCues(_doc.State, _doc.ToFrames(sec)), $"Смещение субтитров на {sec:+0.###;-0.###} с"))
            Notify($"Все субтитры сдвинуты на {sec:+0.###;-0.###} с.");
    }

    private void GoToTime()
    {
        if (_doc is null) return;
        var text = Dialogs.Input(this, "Перейти к времени", "Время (например 47:11 или 00:47:11.500):", TimeFmt.HmsMs(_doc.ToSec(Timeline.CursorPos)));
        if (text is null) return;
        if (TimeFmt.TryParse(text, out double sec)) Seek(_doc.ToFrames(sec));
        else Notify("Не удалось разобрать время.");
    }

    // ================= Треки =================

    /// <summary>Метка отрезка: первая — начало, вторая — конец; между ними создаётся отрезок.</summary>
    private void MarkSegmentAt(long pos)
    {
        if (_doc is null) return;
        var st = _doc.State;
        pos = Math.Clamp(pos, 0, st.Length);
        if (Timeline.MarkIn < 0)
        {
            if (Timeline.HasSelection && !_player.IsActive) Timeline.ClearSelection();
            Timeline.MarkIn = pos;
            Notify($"Первая метка — начало отрезка: {Dur(pos)}. Перейдите в конец нужного места (можно слушать) и нажмите M ещё раз — отрезок откроется в отдельном окне.");
            return;
        }
        long a = Math.Min(Timeline.MarkIn, pos), b = Math.Max(Timeline.MarkIn, pos);
        if (b - a < Sec(0.2)) { Notify("Вторая метка стоит на том же месте, что и первая. Поставьте её там, где отрезок заканчивается."); return; }
        // Вторая метка: отрезок сразу открывается в отдельном окне. После закрытия окна метки стираются.
        StopPlayback();
        Timeline.MarkIn = -1;
        Timeline.SetSelection(a, b);
        SaveFragmentRange(a, b, "Отрезок", false, clearMarks: true);
    }

    /// <summary>Разметка вопросов локальной моделью: результат — обычные редактируемые отрезки.</summary>
    private async void AiMarkQuestions()
    {
        if (_doc is null || _busy) return;
        var doc = _doc;
        bool hasSel = Timeline.HasSelection;
        long sa = Timeline.SelStart, sb = Timeline.SelEnd;
        var dlg = new AiDialog(this, doc, hasSel, hasSel ? $"({Dur(sa)} – {Dur(sb)})" : "(нет выделения)");
        dlg.ShowDialog();
        if (dlg.Model is not { } model) return;
        App.Settings.Save();
        StopPlayback();
        var st = doc.State;
        long a = dlg.SelectionOnly ? sa : 0, b = dlg.SelectionOnly ? sb : st.Length;
        List<AiSegment>? found = null;
        var sw = Stopwatch.StartNew();
        bool ok = await RunOp("Разметка вопросов", async (p, ct) =>
        {
            found = await Task.Run(() => AiSegmenter.FindQuestionsAsync(st, doc.SampleRate, a, b, model, p, ct), ct);
        });
        if (!ok || found is null) return;
        if (found.Count == 0)
        {
            Dialogs.Info(this, "Разметка с помощью ИИ", "Модель не нашла на этом участке начал новых вопросов. Разметку можно сделать вручную: M — начало, M — конец.");
            return;
        }
        if (!ReferenceEquals(doc.State, st)) { Notify("Проект изменился во время разметки — результат не применён."); return; }
        if (!Apply(EditEngine.AddRegions(st, found, dlg.ReplaceExisting), $"Разметка вопросов ИИ: {found.Count} отрезков")) return;
        Timeline.MarkIn = -1;
        Timeline.ClearSelection();
        if (TracksPanel.Visibility != Visibility.Visible) { TracksPanel.Visibility = Visibility.Visible; UpdateTracksPanel(); }
        Notify($"Модель предложила отрезков: {found.Count} (за {sw.Elapsed.TotalSeconds:0} с). Проверьте границы на слух и поправьте флажки мышью; правая кнопка по отрезку — «Открыть в отдельном окне». Ctrl+Z отменяет всю разметку.");
    }

    /// <summary>Копирует ссылку на ролик YouTube с отметкой времени, соответствующей позиции в ОРИГИНАЛЬНОЙ записи.</summary>
    private void CopyYoutubeLink(long timelinePos)
    {
        if (_doc is null) return;
        if (YoutubeLink.VideoId(_doc.SourceUrl) is null)
        {
            if (!Dialogs.Confirm(this, "Ссылка на YouTube", "Для этой записи не указана ссылка на ролик YouTube (запись открыта как локальный файл).\n\nУказать ссылку сейчас?", "Указать")) return;
            SetSourceUrl();
            if (YoutubeLink.VideoId(_doc.SourceUrl) is null) return;
        }
        double sec = _doc.ToSec(_doc.State.TimelineToSource(Math.Clamp(timelinePos, 0, _doc.State.Length)));
        string link = YoutubeLink.At(_doc.SourceUrl, sec)!;
        try
        {
            Clipboard.SetText(link);
            Notify($"Скопировано: {link}  (время в оригинальном ролике {TimeFmt.Hms(sec)})");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Dialogs.Info(this, "Ссылка на YouTube", "Буфер обмена сейчас занят другой программой. Ссылка:\n\n" + link);
        }
    }

    private void SetSourceUrl()
    {
        if (_doc is null) return;
        var text = Dialogs.Input(this, "Ссылка на ролик YouTube", "Ссылка на ролик, из которого взята эта запись (нужна для ссылок с отметкой времени):", _doc.SourceUrl ?? "https://");
        if (text is null) return;
        if (YoutubeLink.VideoId(text) is null)
        {
            Dialogs.Info(this, "Ссылка на ролик YouTube", "Это не похоже на ссылку YouTube. Пример: https://www.youtube.com/watch?v=… или https://youtu.be/…");
            return;
        }
        _doc.SourceUrl = YoutubeLink.At(text, 0);
        _doc.MarkDirty();
        Notify("Ссылка на ролик сохранена в проекте: " + _doc.SourceUrl);
    }

    private void RegionFromSelection()
    {
        if (_doc is null || !Timeline.HasSelection) return;
        CreateRegion(Timeline.SelStart, Timeline.SelEnd);
    }

    private void CreateRegion(long a, long b)
    {
        if (_doc is null) return;
        if (!Apply(EditEngine.AddRegion(_doc.State, a, b), $"Отрезок {TimeFmt.Hms(_doc.ToSec(a))}–{TimeFmt.Hms(_doc.ToSec(b))}")) return;
        Timeline.MarkIn = -1;
        Timeline.SetSelection(a, b);
        if (TracksPanel.Visibility != Visibility.Visible) { TracksPanel.Visibility = Visibility.Visible; UpdateTracksPanel(); }
        Notify($"Отрезок {Dur(a)} – {Dur(b)} ({Dur(b - a)}) добавлен в список справа. Пробел — прослушать, «Экспорт…» — открыть его с текстом. Звук лекции не изменён.");
    }

    /// <summary>Открывает отрезок: волна, текст с правкой, прослушивание и экспорт.</summary>
    private void ExportRegion(Track t)
    {
        if (_doc is null || _busy) return;
        Timeline.SetSelection(t.Start, t.End);
        SaveFragmentRange(t.Start, t.End, t.Name, false);
    }

    private void RemoveMarkerAtCursor()
    {
        if (_doc is null || CurrentTrack()?.MarkerId is not int id) return;
        Apply(EditEngine.RemoveMarker(_doc.State, id), "Удаление отрезка");
    }

    private void RenameTrack(int? markerId)
    {
        if (_doc is null || _busy) return;
        var track = _doc.State.GetTracks().FirstOrDefault(t => t.MarkerId == markerId);
        if (track is null) return;
        var name = Dialogs.Input(this, "Название отрезка", $"Смысловое название отрезка {track.Index} ({TimeFmt.Hms(_doc.ToSec(track.Start))} – {TimeFmt.Hms(_doc.ToSec(track.End))}):", track.Name);
        if (name is not null && name != track.Name) Apply(EditEngine.RenameTrack(_doc.State, markerId, name), "Переименование отрезка");
    }

    private void JumpTrack(int dir)
    {
        if (_doc is null) return;
        var tracks = _doc.State.GetTracks();
        if (tracks.Count == 0) { Notify("Отрезков пока нет."); return; }
        long pos = CurrentPos();
        var target = dir > 0 ? tracks.FirstOrDefault(t => t.Start > pos) : tracks.LastOrDefault(t => t.Start < pos - Sec(1));
        if (target is not null) { Seek(target.Start); Timeline.SetSelection(target.Start, target.End, true); }
    }

    private void JumpCue(int dir)
    {
        if (_doc is null) return;
        long pos = CurrentPos();
        var cues = _doc.State.Cues;
        var cue = dir > 0 ? cues.FirstOrDefault(c => c.Start > pos) : cues.LastOrDefault(c => c.Start < pos - Sec(0.3));
        if (cue is not null) Seek(cue.Start);
    }

    // ================= Воспроизведение =================

    private void PlayPause()
    {
        if (_doc is null) return;
        if (_player.IsPlaying) { _player.Pause(); RefreshCommands(); return; }
        if (_player.IsPaused) { _player.Resume(); RefreshCommands(); return; }
        long from = Timeline.CursorPos;
        if (from >= _doc.State.Length - 1) from = 0;
        StartPlay(from);
    }

    private void StartPlay(long from)
    {
        if (_doc is null) return;
        long to = _doc.State.Length, loopStart = 0;
        // Пока есть выделение, Play проигрывает именно его (и останавливается на его конце).
        if (Timeline.HasSelection)
        {
            loopStart = Timeline.SelStart;
            to = Timeline.SelEnd;
            if (from < loopStart || from >= to) from = loopStart;
        }
        BeginPlayback(() => _player.Play(_doc.State, _doc.Pcm, from, to, _loop, loopStart));
    }

    private void PlayRange(long a, long b)
    {
        if (_doc is null || b <= a) return;
        BeginPlayback(() => _player.Play(_doc.State, _doc.Pcm, a, b, _loop, a));
    }

    private void BeginPlayback(Action start)
    {
        try
        {
            start();
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Воспроизведение", "Не удалось открыть устройство вывода звука.\n" + ex.Message);
            return;
        }
        if (!_rendering)
        {
            CompositionTarget.Rendering += OnRenderTick;
            _rendering = true;
        }
        RefreshCommands();
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (_doc is null || !_player.IsActive) { DetachRender(); return; }
        long pos = _player.IsFilePreview ? Math.Min(_doc.State.Length, _previewOffset + _player.Position) : _player.Position;
        Timeline.SetPlayPosition(pos, !_player.IsPaused);
        TimeNow.Text = TimeFmt.HmsMs(_doc.ToSec(pos));
        var cue = _doc.State.CueAt(pos);
        if (!ReferenceEquals(cue, _stripCue)) UpdateCueStrip(false);
    }

    private void DetachRender()
    {
        if (!_rendering) return;
        CompositionTarget.Rendering -= OnRenderTick;
        _rendering = false;
    }

    private void StopPlayback()
    {
        bool was = _player.IsActive;
        _player.Stop();
        DetachRender();
        Timeline.SetPlayPosition(-1, false);
        if (_doc is not null) TimeNow.Text = TimeFmt.HmsMs(_doc.ToSec(Timeline.CursorPos));
        if (was) { UpdateCueStrip(false); RefreshCommands(); }
    }

    private void OnPlaybackFinished()
    {
        DetachRender();
        Timeline.SetPlayPosition(-1, false);
        if (_doc is not null) TimeNow.Text = TimeFmt.HmsMs(_doc.ToSec(Timeline.CursorPos));
        UpdateCueStrip(false);
        RefreshCommands();
    }

    private void Seek(long pos)
    {
        if (_doc is null) return;
        pos = Math.Clamp(pos, 0, _doc.State.Length);
        bool playing = _player.IsPlaying && !_player.IsFilePreview;
        Timeline.SetCursor(pos);
        if (playing) StartPlay(pos); else if (_player.IsActive) StopPlayback();
    }

    private void OnUserSeek(long pos)
    {
        if (_doc is null) return;
        if (_player.IsPlaying && !_player.IsFilePreview) StartPlay(pos);
        else if (_player.IsActive) StopPlayback();
    }

    // ================= Эффекты и справка =================

    private async Task PreviewEffects(EffectSettings? fx)
    {
        if (_doc is null) return;
        StopPlayback();
        var st = _doc.State;
        long a, b;
        if (Timeline.HasSelection) { a = Timeline.SelStart; b = Math.Min(Timeline.SelEnd, a + Sec(60)); }
        else { a = Timeline.CursorPos; b = Math.Min(st.Length, a + Sec(20)); }
        if (b - a < Sec(0.2)) { a = Math.Max(0, st.Length - Sec(20)); b = st.Length; }
        if (fx is null || !fx.Any)
        {
            PlayRange(a, b);
            return;
        }
        var dir = Path.Combine(Path.GetTempPath(), "AudioMark");
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $"preview-{Environment.ProcessId}.wav");
        var pcm = _doc.Pcm;
        await Task.Run(() => Exporter.EncodeAsync(st, pcm, a, b, new EncodeSettings { Format = AudioFormat.Wav, WavBits = 16 }, fx, tmp, null, null, default));
        _previewOffset = a;
        BeginPlayback(() => _player.PlayFile(tmp));
    }

    private void ShowEffects()
    {
        if (_doc is null) return;
        var dlg = new EffectsDialog(this, _doc.Effects, PreviewEffects, StopPlayback);
        dlg.ShowDialog();
        StopPlayback();
        if (dlg.Result is not { } fx) return;
        _doc.Effects = fx;
        _doc.MarkDirty();
        Notify(fx.Any ? $"Обработка при экспорте: {fx.Summary()}. Исходник и монтаж не изменены." : "Обработка звука выключена.");
    }

    /// <summary>Раздел удаления, который создаёт установщик плеера (идентификатор из installer\AudioMarkPlayer.iss).</summary>
    private const string PlayerUninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{3E7B9D52-6A1C-4F08-B2D4-91C5A7E0F3B6}_is1";

    /// <summary>Где лежит «AudioMark Плеер»: рядом с программой (сборка из папки) или там, куда его поставил свой установщик.</summary>
    private static string? FindPlayer()
    {
        string b = AppContext.BaseDirectory;
        List<string> candidates = [Path.Combine(b, "player", "AudioMarkPlayer.exe"), Path.Combine(b, "AudioMarkPlayer.exe")];
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey(PlayerUninstallKey);
            if (key?.GetValue("InstallLocation") is string { Length: > 0 } dir) candidates.Add(Path.Combine(dir, "AudioMarkPlayer.exe"));
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Запускает «AudioMark Плеер» — отдельную программу для прослушивания экспортированных отрезков.</summary>
    private void OpenPlayer()
    {
        var exe = FindPlayer();
        if (exe is null)
        {
            if (Dialogs.Confirm(this, "Плеер отрезков", "«AudioMark Плеер» ставится отдельно: скачайте AudioMarkPlayer-Setup.exe со страницы загрузки и установите.\n\nОткрыть эту страницу в браузере?", "Открыть страницу"))
                Process.Start(new ProcessStartInfo($"https://github.com/{Updater.Repository}/releases/latest") { UseShellExecute = true });
            return;
        }
        try
        {
            App.Settings.Save(); // плеер берёт папки «Аудио» и «Текст» из настроек AudioMark
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        }
        catch (Exception ex) { Dialogs.Error(this, "Плеер отрезков", ex.Message); }
    }

    private void OpenManual()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "docs", "Инструкция.html"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "Инструкция.html"))
        ];
        var path = candidates.FirstOrDefault(File.Exists);
        if (path is null) { Dialogs.Info(this, "Инструкция", "Файл инструкции не найден рядом с программой (docs\\Инструкция.html)."); return; }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Dialogs.Error(this, "Инструкция", ex.Message); }
    }

    private void ShowJournal()
    {
        if (_doc is null) return;
        var lines = _doc.History.Journal;
        Dialogs.Info(this, "Журнал операций", lines.Count == 0 ? "Операций пока не было." :
            $"Операций: {lines.Count}. Монтаж неразрушающий: проект хранит только ссылки на участки исходника.\n\n" + string.Join("\n", lines.TakeLast(300).Reverse()));
    }

    private void ClearCache()
    {
        long size = AudioCache.CacheSizeBytes();
        if (!Dialogs.Confirm(this, "Кеш волны", $"Рабочий кеш (декодированный звук и пики) занимает {Ui.Size(size)}.\nПапка: {AudioCache.Root}\n\nУдалить кеш закрытых лекций? Исходные файлы и проекты не затрагиваются; при следующем открытии кеш будет построен заново.", "Очистить")) return;
        AudioCache.Clear(_doc?.Audio.CacheDir);
        Notify($"Кеш очищен. Сейчас занято: {Ui.Size(AudioCache.CacheSizeBytes())}.");
    }
}
