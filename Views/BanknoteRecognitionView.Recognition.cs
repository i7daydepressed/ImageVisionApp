using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

internal sealed partial class BanknoteRecognitionView {
    private const string CurrencyName = "Российский рубль";
    private const string ModelPurpose = "Пилот для российских банкнот 50 и 100 рублей.";
    private static readonly BanknoteCheckpointInfo[] KnownCheckpoints = [
        BanknoteRecognitionService.DescribeCheckpoint(BanknoteCheckpoint.Head),
        BanknoteRecognitionService.DescribeCheckpoint(BanknoteCheckpoint.Finetuned)
    ];
    private static string ModelName => KnownCheckpoints[0].ModelName;

    private readonly ComboBox modelSelector = new() {
        Name = "BanknoteModelSelection", ItemsSource = new[] { ModelName }, SelectedIndex = 0,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly ComboBox checkpointSelector = new() {
        Name = "BanknoteCheckpointSelection", PlaceholderText = "Нет чекпоинтов", IsEnabled = false,
        ItemTemplate = new FuncDataTemplate<BanknoteCheckpointInfo>((checkpoint, _) => new TextBlock {
            Text = checkpoint is null
                ? null
                : $"{checkpoint.Id} · эпоха {checkpoint.Epoch}\n{FormatExportDate(checkpoint)}"
        }),
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly CheckBox autoRecognize = new() {
        Name = "BanknoteAutoRecognition", Content = "Автораспознавание", IsChecked = true,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button recognize = new() {
        Name = "BanknoteRecognize", Content = "Распознать", IsEnabled = false, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly StackPanel currencyScores = new() { Name = "BanknoteCurrencyScores", Spacing = 8 };
    private readonly StackPanel denominationScores = new() { Name = "BanknoteDenominationScores", Spacing = 8 };
    private readonly TextBlock designResult = new() {
        Name = "BanknoteDesignResult", Text = "Версия не определена", TextWrapping = TextWrapping.Wrap, IsVisible = false
    };
    private readonly TextBlock resultSummary = new() {
        Name = "BanknoteResultSummary", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, IsVisible = false
    };
    private readonly TextBlock modelDetails = new() { Name = "BanknoteModelDetails", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock recognitionStatus = new() {
        Name = "BanknoteRecognitionStatus", IsVisible = false, Margin = new Thickness(0, 4, 0, 0),
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock recognitionError = new() {
        Name = "BanknoteRecognitionError", IsVisible = false, Margin = new Thickness(0, 4, 0, 0),
        TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 3
    };
    private byte[]? photoBytes;
    private BanknoteCheckpointInfo? selectedCheckpoint;
    private CancellationTokenSource? recognitionRun;
    private bool automaticRecognitionPending;
    private string? recognitionFailure;
    private string? checkpointAvailabilityError;
    private bool refreshingCheckpoints;

    // подключаем оба режима и обновляем список весов при возвращении к экрану
    private void ConfigureRecognition() {
        recognize.Click += async (_, _) => await RecognizeAsync();
        autoRecognize.IsCheckedChanged += (_, _) => ChangeAutomaticRecognition();
        checkpointSelector.SelectionChanged += (_, _) => {
            if (!refreshingCheckpoints && UpdateSelectedCheckpoint()) {
                RefreshAndStartPendingRecognition();
            }
        };
        checkpointSelector.DropDownOpened += (_, _) => RefreshAndStartPendingRecognition();
        PropertyChanged += (_, args) => {
            if (args.Property == IsVisibleProperty && IsVisible) {
                RefreshAndStartPendingRecognition();
            }
        };
        AttachedToVisualTree += (_, _) => {
            if (IsVisible) {
                RefreshAndStartPendingRecognition();
            }
        };
        owner.Activated += (_, _) => {
            if (IsEffectivelyVisible) {
                RefreshAndStartPendingRecognition();
            }
        };
        AutomationProperties.SetLiveSetting(recognitionStatus, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(recognitionError, AutomationLiveSetting.Assertive);
        InvalidateRecognition();
        RefreshAndStartPendingRecognition();
    }

    // включение может поставить один запрос, а выключение не отзывает действующий результат или расчет
    private void ChangeAutomaticRecognition() {
        if (autoRecognize.IsChecked != true) {
            automaticRecognitionPending = false;
            return;
        }
        if (photoBytes is not null && !resultSummary.IsVisible &&
            recognitionRun is not { IsCancellationRequested: false }) {
            automaticRecognitionPending = true;
        }
        RefreshAndStartPendingRecognition();
    }

    // переустановка того же выбранного чекпоинта не меняет вход расчета
    private bool UpdateSelectedCheckpoint() {
        var next = checkpointSelector.SelectedItem as BanknoteCheckpointInfo;
        if (Equals(selectedCheckpoint, next)) {
            return false;
        }

        selectedCheckpoint = next;
        InvalidateRecognition();
        return true;
    }

    // снимаем прежний ответ сразу, но оставляем занятым слот до выхода старого вызова из DNN
    private void InvalidateRecognition() {
        recognitionRun?.Cancel();
        automaticRecognitionPending = autoRecognize.IsChecked == true && photoBytes is not null;
        currencyScores.Children.Clear();
        denominationScores.Children.Clear();
        designResult.IsVisible = false;
        resultSummary.IsVisible = false;
        recognitionFailure = null;
        recognitionStatus.Text = "Завершается предыдущий расчёт…";
        recognitionStatus.IsVisible = recognitionRun is not null;
        if (selectedCheckpoint is { } selected) {
            ShowCheckpointDetails(selected, applied: false);
        }
        else {
            modelDetails.Text = $"{ModelName}\n{ModelPurpose}\nЧекпоинт не выбран.";
            ToolTip.SetTip(modelDetails, null);
        }
        UpdateRecognitionControls();
    }

    // показываем только поддерживаемые файлы и сохраняем текущий выбор, пока файл доступен
    private string? RefreshCheckpoints() {
        if (ownerClosed) {
            return null;
        }

        string? directory = null;
        BanknoteCheckpointInfo[] available = [];
        try {
            string root = FaceWorkspacePaths.Resolve(AppContext.BaseDirectory,
                Environment.GetEnvironmentVariable(FaceWorkspacePaths.RootVariable)).CheckoutRoot;
            directory = Path.Combine(root, "banknote-models");
            available = KnownCheckpoints.Where(checkpoint => File.Exists(Path.Combine(directory, checkpoint.FileName))).ToArray();
            checkpointAvailabilityError = available.Length == 0
                ? "В папке banknote-models нет поддерживаемых чекпоинтов."
                : null;
        }
        catch (InvalidOperationException error) {
            checkpointAvailabilityError = $"Модели купюр недоступны. {error.Message}";
        }

        if (checkpointSelector.ItemsSource is not BanknoteCheckpointInfo[] current || !current.SequenceEqual(available)) {
            var previous = selectedCheckpoint;
            var selected = previous is not null && available.Contains(previous) ? previous : available.FirstOrDefault();
            refreshingCheckpoints = true;
            try {
                checkpointSelector.ItemsSource = available;
                checkpointSelector.SelectedItem = selected;
            }
            finally {
                refreshingCheckpoints = false;
            }
        }
        UpdateSelectedCheckpoint();
        checkpointSelector.IsEnabled = available.Length > 0;
        UpdateRecognitionControls();
        return directory;
    }

    // наличие фото и свободного слота определяет доступность ручного запуска в обоих режимах
    private void UpdateRecognitionControls() {
        recognize.IsEnabled = !ownerClosed && photoBytes is not null && recognitionRun is null &&
            selectedCheckpoint is not null;
        recognitionError.Text = checkpointAvailabilityError ?? recognitionFailure;
        recognitionError.IsVisible = recognitionError.Text is not null;
    }

    // при обновлении списка можно запустить только уже запрошенный расчет для действующего выбора
    private void RefreshAndStartPendingRecognition() => StartPendingRecognition(RefreshCheckpoints());

    // одну ожидающую автокоманду забирает свободный слот, как только готовы вход и веса
    private void StartPendingRecognition(string? directory) {
        if (automaticRecognitionPending && recognitionRun is null && directory is not null &&
            photoBytes is { } input && selectedCheckpoint is { } selected) {
            _ = CalculateRecognitionAsync(input, selected, directory);
        }
    }

    // нажатие относится к выбранному состоянию, которое пользователь видел перед обновлением списка
    private Task RecognizeAsync() {
        if (ownerClosed || recognitionRun is not null || photoBytes is not { } input || selectedCheckpoint is not { } selected) {
            return Task.CompletedTask;
        }

        string? directory = RefreshCheckpoints();
        if (directory is not null && Equals(selectedCheckpoint, selected)) {
            return CalculateRecognitionAsync(input, selected, directory);
        }
        StartPendingRecognition(directory);
        return Task.CompletedTask;
    }

    // оба режима занимают один слот и выполняют расчет для зафиксированной пары фото и чекпоинта
    private async Task CalculateRecognitionAsync(byte[] input, BanknoteCheckpointInfo selected, string directory) {
        using CancellationTokenSource run = new();
        recognitionRun = run;
        automaticRecognitionPending = false;
        recognitionFailure = null;
        UpdateRecognitionControls();
        recognitionStatus.Text = "Распознаём изображение…";
        recognitionStatus.IsVisible = true;
        try {
            var (checkpoint, scores) = await Task.Run(() => RunRecognition(input, directory, selected.Id, run.Token), run.Token);
            if (IsCurrent()) {
                ShowRecognition(checkpoint, scores);
            }
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) {
            // результат отмененного снимка не возвращаем в текущий экран
        }
        catch (Exception error) {
            if (IsCurrent()) {
                recognitionFailure = $"Не удалось распознать изображение. {error.Message}";
            }
        }
        finally {
            recognitionRun = null;
            if (!ownerClosed) {
                recognitionStatus.IsVisible = false;
                RefreshAndStartPendingRecognition();
            }
        }

        // сравниваем данные на входе и при публикации, включая возврат к прежнему выбору
        bool IsCurrent() => !ownerClosed && !run.IsCancellationRequested && ReferenceEquals(input, photoBytes) &&
            Equals(selectedCheckpoint, selected);
    }

    // загружаем проверенный ONNX и освобождаем его в том же фоновом вызове
    private static (BanknoteCheckpointInfo Checkpoint, BanknoteClassScore[] Scores) RunRecognition(
        byte[] photo, string directory, BanknoteCheckpoint selected, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        using BanknoteRecognitionService service = new(directory, selected);
        return (service.Checkpoint, service.RecognizePhoto(photo, token));
    }

    // суммируем оценки валюты отдельно от номиналов и берем итог из допустимых классов пилота
    private void ShowRecognition(BanknoteCheckpointInfo checkpoint, BanknoteClassScore[] scores) {
        var ranked = scores.OrderByDescending(score => score.Probability)
            .Select(score => (Nominal: score.Label switch {
                "RUB_0050" => 50,
                "RUB_0100" => 100,
                _ => throw new InvalidDataException($"Неизвестная метка пилота: {score.Label}.")
            }, score.Probability)).ToArray();

        currencyScores.Children.Clear();
        denominationScores.Children.Clear();
        currencyScores.Children.Add(CreateScore(CurrencyName, ranked.Sum(score => score.Probability)));
        foreach (var score in ranked) {
            denominationScores.Children.Add(CreateScore(score.Nominal.ToString(CultureInfo.CurrentCulture), score.Probability));
        }
        designResult.IsVisible = true;
        resultSummary.Text = $"Итог: {CurrencyName}, {ranked[0].Nominal}";
        resultSummary.IsVisible = true;

        ShowCheckpointDetails(checkpoint, applied: true);
    }

    // указываем статус чекпоинта и показываем хеш только после успешного расчета
    private void ShowCheckpointDetails(BanknoteCheckpointInfo checkpoint, bool applied) {
        string state = applied ? "Применён" : "Выбран";
        modelDetails.Text = $"{checkpoint.ModelName}\n{ModelPurpose}\n" +
            $"{state} чекпоинт {checkpoint.Id}, этап {checkpoint.Stage}, эпоха {checkpoint.Epoch}.\n" +
            $"Экспорт ONNX {FormatExportDate(checkpoint)} ({checkpoint.ExportedAt:zzz}).\n" +
            $"Файл {checkpoint.FileName}.\n" +
            $"Сбалансированная точность на валидационной выборке пилота: {FormatProbability(checkpoint.PilotValidationBalancedAccuracy)}.";
        ToolTip.SetTip(modelDetails, applied ? $"SHA-256: {checkpoint.Sha256}" : null);
    }

    private static string FormatExportDate(BanknoteCheckpointInfo checkpoint) =>
        checkpoint.ExportedAt.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);

    // шкала показывает действительную оценку, а цвет соответствует диапазонам макета
    private static StackPanel CreateScore(string label, double probability) {
        string percent = FormatProbability(probability);
        ProgressBar bar = new() {
            Minimum = 0, Maximum = 100, Value = probability * 100, Height = 5, Focusable = false,
            MinWidth = 0, Width = double.NaN, ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Stretch,
            Foreground = new SolidColorBrush(Color.Parse(probability >= 0.70 ? "#62c98b" : probability >= 0.40 ? "#e7bd62" : "#f18487"))
        };
        AutomationProperties.SetName(bar, $"{label}, {percent}");
        return new StackPanel {
            Spacing = 3,
            Children = {
                new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = percent, FontWeight = FontWeight.SemiBold },
                bar
            }
        };
    }

    // отличаем округленные крайние оценки от ровно нуля и единицы
    private static string FormatProbability(double probability) {
        CultureInfo culture = CultureInfo.CurrentCulture;
        const double precision = 0.0001;
        if (probability > 0 && probability < precision / 2) {
            return $"< {precision.ToString("P2", culture)}";
        }
        if (probability > 1 - precision / 2 && probability < 1 - 1e-15) {
            return $"> {(1 - precision).ToString("P2", culture)}";
        }
        return probability.ToString("P2", culture);
    }
}
