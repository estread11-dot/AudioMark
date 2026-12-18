using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>
/// Служебный режим самопроверки интерфейса: AudioMark.exe файл --shots папка.
/// Выполняет сценарий через те же команды, что и пользователь, и сохраняет снимки окна в PNG.
/// </summary>
public partial class MainWindow
{
    private static void Snap(Window w, string path)
    {
        if (w.Content is not FrameworkElement root) return;
        root.UpdateLayout();
        var m = root.Margin;
        int pw = Math.Max(1, (int)Math.Ceiling(root.ActualWidth + m.Left + m.Right)), ph = Math.Max(1, (int)Math.Ceiling(root.ActualHeight + m.Top + m.Bottom));
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(w.Background, null, new Rect(0, 0, pw, ph));
            dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None }, null, new Rect(m.Left, m.Top, root.ActualWidth, root.ActualHeight));
        }
        var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static async Task SnapDialog(Window dlg, string path)
    {
        dlg.Show();
        await Task.Delay(350);
        Snap(dlg, path);
        dlg.Close();
    }

    public async Task RunDevScenario(string dir)
    {
        Directory.CreateDirectory(dir);
        var log = new List<string>();
        void Log(string s) { log.Add(s); File.WriteAllLines(Path.Combine(dir, "log.txt"), log); }
        string startTheme = App.Settings.Theme;
        try
        {
            Snap(this, Path.Combine(dir, "00-empty.png"));
            for (int i = 0; i < 600 && (_doc is null || _busy); i++) await Task.Delay(100);
            if (_doc is null) { Log("FAIL: документ не открылся"); return; }
            var doc = _doc;
            int R = doc.SampleRate;
            await Task.Delay(400);
            Log($"OK: открыт «{doc.Title}», {doc.State.Cues.Length} реплик, {TimeFmt.Hms(doc.Pcm.Duration)}");
            Snap(this, Path.Combine(dir, "01-overview.png"));

            // масштаб и прокрутка: 200 шагов, замер времени кадра
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double worst = 0;
            for (int i = 0; i < 200; i++)
            {
                var t0 = sw.Elapsed.TotalMilliseconds;
                if (i < 60) Timeline.ZoomAt(1.18, Timeline.ActualWidth * 0.4);
                else if (i < 140) Timeline.ScrollBy(i % 2 == 0 ? 320 : 180);
                else Timeline.ZoomAt(1 / 1.18, Timeline.ActualWidth * 0.6);
                Timeline.UpdateLayout();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                worst = Math.Max(worst, sw.Elapsed.TotalMilliseconds - t0);
            }
            Log($"OK: 200 шагов масштаба/прокрутки за {sw.ElapsedMilliseconds} мс, худший шаг {worst:0.0} мс");

            Timeline.SetSelection(2831L * R, 2905L * R);
            Timeline.ZoomToRange(2826L * R, 2866L * R);
            await Task.Delay(200);
            Snap(this, Path.Combine(dir, "02-selection-zoom.png"));
            Log($"OK: выделение {SelStartBox.Text} – {SelEndBox.Text}, длительность {SelLen.Text}");

            int cuesBefore = doc.State.Cues.Length;
            long lenBefore = doc.State.Length;
            Timeline.SetSelection(2833L * R, 2843L * R);
            _cmds["cut"].Run();
            await Task.Delay(200);
            Snap(this, Path.Combine(dir, "03-after-cut.png"));
            Log($"OK: вырезано 10 с: длина {lenBefore - doc.State.Length} кадров (ожидалось {10L * R}), реплик {cuesBefore}→{doc.State.Cues.Length}, для проверки {doc.State.Cues.Count(c => c.NeedsReview)}; статус: {StatusText.Text}");
            _cmds["paste"].Run();
            Log($"OK: вставка: длина {doc.State.Length} (исходная {lenBefore}), реплик {doc.State.Cues.Length}");
            _cmds["undo"].Run();
            _cmds["undo"].Run();
            Log($"OK: две отмены: длина {(doc.State.Length == lenBefore ? "восстановлена" : "НЕ восстановлена")}, реплик {doc.State.Cues.Length}, для проверки {doc.State.Cues.Count(c => c.NeedsReview)}");

            Timeline.SetCursor(2838L * R + R / 2);
            _cmds["split"].Run();
            await Task.Delay(150);
            Snap(this, Path.Combine(dir, "04-split-review.png"));
            Log($"OK: разрез внутри реплики: помечено {doc.State.Cues.Count(c => c.NeedsReview)}");
            var reviewCue = doc.State.Cues.First(c => c.NeedsReview);
            await SnapDialog(new CueDialog(this, doc, reviewCue, (_, _) => { }), Path.Combine(dir, "05-cue-dialog.png"));
            _cmds["undo"].Run();

            foreach (var (sec, name) in new[] { (600, "Введение"), (1500, "Основная часть"), (2831, "Вопросы слушателей") })
            {
                Timeline.SetCursor((long)sec * R);
                _cmds["marker"].Run();
                var m = doc.State.Markers.First(x => x.Pos == (long)sec * R);
                Apply(EditEngine.RenameTrack(doc.State, m.Id, name), "Переименование трека");
            }
            Timeline.ZoomAll();
            await Task.Delay(250);
            Snap(this, Path.Combine(dir, "06-tracks.png"));
            Log($"OK: границ {doc.State.Markers.Length}, треков {doc.State.GetTracks().Count}, длина не изменилась: {doc.State.Length == lenBefore}");

            SearchBox.Text = "номер 57";
            await Task.Delay(250);
            Snap(this, Path.Combine(dir, "07-search.png"));
            Log($"OK: поиск «номер 57»: {SearchCount.Text}, курсор {TimeNow.Text}");
            SearchBox.Text = "";

            Timeline.SetSelection(2831L * R, 2905L * R);
            await SnapDialog(new ExportDialog(this, doc, ExportMode.CutFragment, 2831L * R, 2905L * R, "Вопросы слушателей", null, MakePreviewHost()), Path.Combine(dir, "08-cut-save-dialog.png"));
            await SnapDialog(new ExportDialog(this, doc, ExportMode.Export, 2831L * R, 2905L * R, "Фрагмент"), Path.Combine(dir, "09-export-dialog.png"));
            await SnapDialog(new EffectsDialog(this, doc.Effects, _ => Task.CompletedTask, () => { }), Path.Combine(dir, "10-effects-dialog.png"));
            await SnapDialog(new TextEditorDialog(this, doc, 2831L * R, 2905L * R, (_, _) => { }, () => { }), Path.Combine(dir, "19-text-editor.png"));
            await SnapDialog(new AboutDialog(this), Path.Combine(dir, "11-about.png"));
            await SnapDialog(new YoutubeDialog(this), Path.Combine(dir, "12-youtube-dialog.png"));

            // воспроизведение: проверяем, что устройство открывается и позиция движется
            Timeline.SetCursor(2831L * R);
            _cmds["play"].Run();
            await Task.Delay(1500);
            long p1 = _player.Position;
            Timeline.ZoomToRange(2826L * R, 2866L * R);
            await Task.Delay(300);
            Snap(this, Path.Combine(dir, "13-playing.png"));
            Log(_player.IsPlaying ? $"OK: воспроизведение идёт, позиция +{(p1 - 2831L * R) / (double)R:0.00} с за 1,5 с" : "FAIL: воспроизведение не запустилось");
            _cmds["stop"].Run();

            SetTheme("Spruce");
            await Task.Delay(300);
            Snap(this, Path.Combine(dir, "14-theme-spruce.png"));
            await SnapDialog(new ExportDialog(this, doc, ExportMode.Fragment, 2831L * R, 2905L * R, "Вопросы слушателей"), Path.Combine(dir, "15-fragment-dialog-spruce.png"));
            foreach (var th in new[] { "Midnight", "Claude", "Paper" })
            {
                SetTheme(th);
                Timeline.SetSelection(2836L * R, 2849L * R);
                await Task.Delay(300);
                Snap(this, Path.Combine(dir, $"16-theme-{th}.png"));
            }
            await SnapDialog(new ExportDialog(this, doc, ExportMode.Fragment, 2831L * R, 2905L * R, "Вопросы слушателей"), Path.Combine(dir, "17-fragment-dialog-paper.png"));
            SetTheme("Claude");
            await SnapDialog(new EffectsDialog(this, doc.Effects, _ => Task.CompletedTask, () => { }), Path.Combine(dir, "18-effects-claude.png"));
            SetTheme(startTheme);
            Log("OK: сценарий завершён");
        }
        catch (Exception ex)
        {
            Log("FAIL: " + ex);
        }
        finally
        {
            _doc?.SaveProject(Path.Combine(dir, "dev.amproj"));
            Application.Current.Shutdown();
        }
    }
}
