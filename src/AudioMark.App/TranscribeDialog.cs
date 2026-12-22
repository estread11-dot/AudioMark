using System.Windows;
using System.Windows.Controls;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>Расшифровка звука локальной моделью (Parakeet v3 или GigaAM v4): выбор движка и запуск.</summary>
public sealed class TranscribeDialog : ThemedWindow
{
    public SpeechEngine? Engine { get; private set; }

    public TranscribeDialog(Window owner, Document doc)
    {
        SetupDialog(owner, "Расшифровать звук локальной моделью", 680);
        var body = new StackPanel();
        body.Children.Add(Ui.Text(
            "Модель распознавания речи слушает запись и пишет текст с пунктуацией и точным временем каждого слова — заметно точнее автоматических субтитров YouTube. " +
            "Всё выполняется на этом компьютере, на видеокарте NVIDIA: звук никуда не отправляется.", 13, true).Margin(0, 0, 0, 10));
        body.Children.Add(Ui.Header("Модель").Margin(0, 0, 0, 6));
        var radios = new List<(RadioButton Radio, SpeechEngine Engine)>();
        string saved = App.Settings.SpeechEngine ?? Transcriber.Engines[0].Key;
        foreach (var e in Transcriber.Engines)
        {
            var rb = new RadioButton { IsChecked = e.Key == saved, GroupName = "speech" };
            radios.Add((rb, e));
            body.Children.Add(rb);
        }
        if (radios.All(r => r.Radio.IsChecked != true)) radios[0].Radio.IsChecked = true;

        body.Children.Add(Ui.Text(
            $"Запись: {TimeFmt.Hms(doc.Pcm.Duration)}. Расшифровывается оригинальная запись целиком; текущие субтитры будут заменены (Ctrl+Z вернёт прежние), " +
            "а текст ляжет на звук с учётом уже сделанного монтажа. Файл расшифровки сохраняется рядом с записью.", 12, true).Margin(0, 10, 0, 0));

        var status = Ui.Text("", 12.5, true).Margin(0, 8, 0, 0);
        body.Children.Add(status);
        var ok = Ui.Button("Расшифровать", () =>
        {
            Engine = radios.FirstOrDefault(r => r.Radio.IsChecked == true).Engine;
            if (Engine is null) return;
            App.Settings.SpeechEngine = Engine.Key;
            Close();
        }, true);
        Button setup = null!;
        SpeechEngine Selected() => radios.First(r => r.Radio.IsChecked == true).Engine;
        void Refresh()
        {
            foreach (var (rb, e) in radios) rb.Content = e.Title + (Transcriber.IsInstalled(e) ? "" : "  ·  не скачана");
            var missing = Transcriber.Missing(Selected());
            ok.IsEnabled = missing.Count == 0;
            setup.Visibility = missing.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            status.Text = missing.Count == 0
                ? "Всё готово к распознаванию."
                : "Не хватает: " + string.Join("; ", missing) + ". Программа скачает это сама: «Скачать компоненты…». Нужна видеокарта NVIDIA.";
            if (missing.Count > 0) status.SetResourceReference(TextBlock.ForegroundProperty, "Review");
            else status.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        }
        setup = Ui.Button("Скачать компоненты…", () => { new SpeechSetupDialog(this, Selected()).ShowDialog(); Refresh(); });
        foreach (var (rb, _) in radios) rb.Checked += (_, _) => Refresh();
        SetBody(body, setup, ok, Ui.Button("Отмена", () => { Engine = null; Close(); }));
        Refresh();
    }
}
