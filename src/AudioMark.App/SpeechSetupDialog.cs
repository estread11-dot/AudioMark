using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>Однократное скачивание модели и библиотек распознавания в папку AudioMark.</summary>
public sealed class SpeechSetupDialog : ThemedWindow
{
    private CancellationTokenSource? _cts;

    public SpeechSetupDialog(Window? owner, SpeechEngine engine)
    {
        SetupDialog(owner, "Компоненты распознавания речи", 660);
        string root = Transcriber.SpeechRoot;
        var parts = SpeechSetup.PartsFor(engine).ToList();
        long need = parts.Where(p => !SpeechSetup.IsPresent(p, root)).Sum(p => p.Size);

        var body = new StackPanel();
        body.Children.Add(Ui.Text(
            "Чтобы преобразовывать речь в текст, AudioMark один раз скачивает модель и библиотеки NVIDIA с официальных сайтов. " +
            "После этого распознавание работает без интернета: звук никуда не отправляется.", 13, true).Margin(0, 0, 0, 10));
        var list = new StackPanel();
        body.Children.Add(list);
        void FillList()
        {
            list.Children.Clear();
            foreach (var p in parts)
                list.Children.Add(Ui.Text((SpeechSetup.IsPresent(p, root) ? "✓  " : "•  ") + p.Title + (SpeechSetup.IsPresent(p, root) ? " — есть" : $" — {Ui.Size(p.Size)}"), 13.5).Margin(0, 2, 0, 2));
            if (Transcriber.CudaToolkitBin is not null)
                list.Children.Add(Ui.Text("cuBLAS берётся из установленного на компьютере CUDA Toolkit 13.", 12, true).Margin(0, 2, 0, 2));
        }
        FillList();

        long free = 0;
        try { free = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace; } catch (Exception) { /* неизвестно — не мешаем */ free = long.MaxValue; }
        bool enough = need == 0 || free > need * 2;
        body.Children.Add(Ui.Text($"Скачать: {Ui.Size(need)}. Папка: {root}" + (free == long.MaxValue ? "" : $" (свободно {Ui.Size(free)})."), 12, true).Margin(0, 10, 0, 0));
        body.Children.Add(Ui.Text("Модель NVIDIA Parakeet распространяется по лицензии CC BY 4.0, библиотеки cuDNN и cuBLAS — по лицензии NVIDIA.", 12, true).Margin(0, 2, 0, 0));

        string? problem = !SpeechSetup.HasNvidia
            ? "Видеокарта NVIDIA не найдена. Распознавание на этом компьютере работать не будет, скачивать компоненты незачем. Остальные возможности программы доступны."
            : !enough ? "Мало места на диске: освободите место и откройте это окно снова." : null;
        var status = Ui.Text(problem ?? "", 12.5, true).Margin(0, 10, 0, 0);
        if (problem is not null) status.SetResourceReference(TextBlock.ForegroundProperty, "Review");
        body.Children.Add(status);
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 8, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        body.Children.Add(bar);

        Button download = null!, close = null!;
        download = Ui.Button(need > 0 ? "Скачать" : "Всё установлено", async () =>
        {
            if (_cts is not null) return;
            _cts = new CancellationTokenSource();
            download.IsEnabled = false;
            close.Content = "Прервать";
            bar.Visibility = Visibility.Visible;
            status.ClearValue(TextBlock.ForegroundProperty);
            status.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            try
            {
                using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("AudioMark");
                var progress = new Progress<SpeechSetupProgress>(p =>
                {
                    bar.Value = p.Total > 0 ? (double)p.Received / p.Total : 0;
                    status.Text = $"{p.Message} — {Ui.Size(p.Received)} из {Ui.Size(p.Total)}";
                });
                var token = _cts.Token;
                await Task.Run(() => SpeechSetup.InstallAsync(parts, root, http, progress, token), token);
                await System.Windows.Threading.Dispatcher.Yield(); // дать дойти последнему сообщению о ходе
                status.Text = "Готово: распознавание речи можно запускать.";
                bar.Value = 1;
                download.Content = "Всё установлено";
            }
            catch (OperationCanceledException) { status.Text = "Скачивание прервано. Уже скачанное сохранено: кнопка «Скачать» продолжит с этого места."; download.IsEnabled = true; }
            catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or InvalidDataException)
            {
                status.Text = "Не получилось: " + ex.Message;
                status.SetResourceReference(TextBlock.ForegroundProperty, "Review");
                download.IsEnabled = true;
            }
            finally
            {
                _cts.Dispose();
                _cts = null;
                close.Content = "Закрыть";
                FillList();
            }
        }, true);
        download.IsEnabled = need > 0 && problem is null;
        close = Ui.Button("Закрыть", () => { if (_cts is not null) _cts.Cancel(); else Close(); });
        SetBody(body, download, close);
        Closing += (_, _) => _cts?.Cancel();
    }
}
