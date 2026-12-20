using System.Windows;
using System.Windows.Controls;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>Параметры разметки вопросов локальной моделью. Окно открывается сразу; список моделей догружается в фоне.</summary>
public sealed class AiDialog : ThemedWindow
{
    public AiModel? Model { get; private set; }
    public bool SelectionOnly { get; private set; }
    public bool ReplaceExisting { get; private set; }

    private readonly ComboBox _combo = new() { IsEnabled = false };
    private readonly TextBlock _status = Ui.Text("Ищу локальные модели…", 12, true);
    private readonly TextBlock _lmNote;
    private readonly Button _ok;
    private readonly CancellationTokenSource _cts = new();

    public AiDialog(Window owner, Document doc, bool hasSelection, string selectionText)
    {
        SetupDialog(owner, "Разметить вопросы с помощью ИИ", 660);
        var body = new StackPanel();
        body.Children.Add(Ui.Text(
            "Локальная модель читает текст субтитров и находит, где начинается каждый новый вопрос. От вопроса до следующего вопроса получается отрезок с названием. " +
            "Это только предложение: звук не изменяется, метки можно двигать мышью, отрезки — переименовывать и удалять, а всю разметку — отменить одним Ctrl+Z.", 13, true).Margin(0, 0, 0, 10));

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(_combo);
        row.Children.Add(Ui.Button("Обновить", () => _ = LoadModelsAsync()).At(0, 1));
        body.Children.Add(Ui.Row("Локальная модель", row, 150));
        body.Children.Add(_status.Margin(150, 2, 0, 0));
        _lmNote = Ui.Text("Модель LM Studio, которая не помещается в память видеокарты целиком, считает в основном на процессоре: часовая лекция может занять десятки минут. Длину контекста при загрузке модели задайте не меньше 8192.", 12, true).Margin(150, 4, 0, 0);
        _lmNote.Visibility = Visibility.Collapsed;
        body.Children.Add(_lmNote);
        _combo.SelectionChanged += (_, _) => UpdateSelection();

        var all = new RadioButton { Content = $"Вся лекция ({TimeFmt.Hms(doc.ToSec(doc.State.Length))})", IsChecked = !hasSelection };
        var sel = new RadioButton { Content = "Только выделенный участок " + selectionText, IsEnabled = hasSelection, IsChecked = hasSelection };
        body.Children.Add(Ui.Header("Что размечать"));
        body.Children.Add(all);
        body.Children.Add(sel);

        int existing = doc.State.GetTracks().Count;
        var replace = new CheckBox { Content = $"Заменить уже имеющиеся отрезки ({existing})", IsChecked = existing > 0, IsEnabled = existing > 0, Margin = new Thickness(0, 10, 0, 0) };
        body.Children.Add(replace);

        body.Children.Add(Ui.Text(
            "Модель работает на этом компьютере (сервер Ollama или LM Studio) — текст лекции никуда не отправляется. " +
            "Точность границы — около 5 секунд, поэтому начало вопроса стоит проверить на слух. Чем сильнее модель, тем точнее разметка и тем дольше она считает.", 12, true).Margin(0, 12, 0, 0));

        _ok = Ui.Button("Разметить", () =>
        {
            Model = _combo.SelectedItem as AiModel;
            if (Model is null) return;
            App.Settings.AiModel = Model.Key;
            SelectionOnly = sel.IsChecked == true;
            ReplaceExisting = replace.IsChecked == true;
            Close();
        }, true);
        _ok.IsDefault = true;
        _ok.IsEnabled = false;
        SetBody(body, _ok, Ui.Button("Отмена", () => { Model = null; Close(); }));
        Loaded += (_, _) => _ = LoadModelsAsync();
        Closed += (_, _) => _cts.Cancel();
    }

    private void UpdateSelection()
    {
        var m = _combo.SelectedItem as AiModel;
        _ok.IsEnabled = m is not null;
        _lmNote.Visibility = m?.Provider == AiModel.LmStudio ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Fill(List<AiModel> models)
    {
        var keep = (_combo.SelectedItem as AiModel)?.Key ?? App.Settings.AiModel;
        _combo.Items.Clear();
        foreach (var m in models) _combo.Items.Add(m);
        int idx = models.FindIndex(m => m.Key == keep);
        _combo.SelectedIndex = models.Count == 0 ? -1 : Math.Max(0, idx);
        _combo.IsEnabled = models.Count > 0;
        UpdateSelection();
    }

    private async Task LoadModelsAsync()
    {
        var ct = _cts.Token;
        try
        {
            _status.Text = "Ищу локальные модели…";
            var models = await Task.Run(() => LocalAi.ListModelsAsync(ct), ct);
            Fill(models);
            bool lm = await LocalAi.IsLmStudioRunningAsync(ct);
            if (!lm && LocalAi.LmsPath is not null)
            {
                // сервер LM Studio выключен — включаем его сами, чтобы его модели появились в списке
                _status.Text = (models.Count > 0 ? $"Найдено моделей: {models.Count}. " : "") + "Включаю сервер LM Studio…";
                lm = await Task.Run(() => LocalAi.StartLmStudioAsync(ct), ct);
                if (lm)
                {
                    models = await Task.Run(() => LocalAi.ListModelsAsync(ct), ct);
                    Fill(models);
                }
            }
            bool ollama = await LocalAi.IsOllamaRunningAsync(ct);
            _status.Text = models.Count == 0
                ? "Локальные модели не найдены. Запустите Ollama или LM Studio и нажмите «Обновить»."
                : $"Найдено моделей: {models.Count}. Ollama: {(ollama ? "работает" : "не запущен")}; LM Studio: {(lm ? "сервер работает" : LocalAi.LmsPath is null ? "не установлен" : "сервер не удалось включить — включите его во вкладке Developer")}.";
        }
        catch (OperationCanceledException) { /* окно закрыто */ }
        catch (Exception ex) { _status.Text = "Не удалось получить список моделей: " + ex.Message; }
    }
}
