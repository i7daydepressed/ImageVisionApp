using System;
using System.Collections.Generic;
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
    private readonly ComboBox modelSelector = new() {
        Name = "BanknoteModelSelection", PlaceholderText = "Нет моделей", IsEnabled = false,
        ItemTemplate = new FuncDataTemplate<BanknoteModelInfo>((model, _) => new TextBlock {
            Text = model?.DisplayName, TextWrapping = TextWrapping.Wrap
        }),
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly ComboBox checkpointSelector = new() {
        Name = "BanknoteCheckpointSelection", PlaceholderText = "Нет чекпоинтов", IsEnabled = false,
        ItemTemplate = new FuncDataTemplate<BanknoteCheckpointInfo>((checkpoint, _) => new TextBlock {
            Text = checkpoint is null
                ? null
                : $"{checkpoint.DisplayName} · эпоха {checkpoint.Epoch}\n{FormatExportDate(checkpoint)}",
            TextWrapping = TextWrapping.Wrap
        }),
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly CheckBox autoRecognize = new() {
        Name = "BanknoteAutoRecognition", Content = "Автораспознавание", IsChecked = true,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly CheckBox preliminarySearch = new() {
        Name = "BanknotePreliminarySearch", Content = "Предварительный поиск",
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly CheckBox rotationAveraging = new() {
        Name = "BanknoteRotationAveraging", Content = "Усреднение по поворотам",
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
    private readonly TextBlock designCaption = new() {
        Name = "BanknoteDesignCaption", Text = "Среди изученных версий", TextWrapping = TextWrapping.Wrap,
        Opacity = 0.8, IsVisible = false
    };
    private readonly StackPanel designScores = new() { Name = "BanknoteDesignScores", Spacing = 8 };
    private readonly TextBlock resultSummary = new() {
        Name = "BanknoteResultSummary", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, IsVisible = false
    };
    private readonly Grid modelDetails = new() {
        Name = "BanknoteModelDetails", ColumnDefinitions = new ColumnDefinitions("100,*"),
        ColumnSpacing = 12, RowSpacing = 6
    };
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
    private bool? preliminarySearchPreference;
    private bool? rotationAveragingPreference;
    private bool updatingRecognitionOptions;
    private BanknoteDinoPaths? availableDino;
    private readonly TextBlock dinoSetupStatus = new() {
        Name = "BanknoteDinoSetupStatus", Text = "Для предварительного поиска подключите DINO в настройках.",
        TextWrapping = TextWrapping.Wrap, IsVisible = false
    };
    private string? recognitionFailure;
    private string? checkpointAvailabilityError;
    private bool refreshingCheckpoints;

    // подключаем оба режима и обновляем список весов при возвращении к экрану
    private void ConfigureRecognition() {
        UpdateRecognitionOptions();
        recognize.Click += async (_, _) => await RecognizeAsync();
        autoRecognize.IsCheckedChanged += (_, _) => ChangeAutomaticRecognition();
        preliminarySearch.IsCheckedChanged += (_, _) => {
            if (!updatingRecognitionOptions) {
                preliminarySearchPreference = preliminarySearch.IsChecked == true;
                InvalidateRecognition();
                RefreshAndStartPendingRecognition();
            }
        };
        rotationAveraging.IsCheckedChanged += (_, _) => {
            if (!updatingRecognitionOptions) {
                rotationAveragingPreference = rotationAveraging.IsChecked == true;
                InvalidateRecognition();
                RefreshAndStartPendingRecognition();
            }
        };
        checkpointSelector.SelectionChanged += (_, _) => {
            if (!refreshingCheckpoints && UpdateSelectedCheckpoint()) {
                RefreshAndStartPendingRecognition();
            }
        };
        modelSelector.SelectionChanged += (_, _) => {
            if (!refreshingCheckpoints) {
                RefreshAndStartPendingRecognition();
            }
        };
        modelSelector.DropDownOpened += (_, _) => RefreshAndStartPendingRecognition();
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
        ConfigureModelInstallation();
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
        UpdateRecognitionOptions();
        InvalidateRecognition();
        return true;
    }

    // ручной выбор сохраняется, пока переключатель временно недоступен
    private bool UpdateRecognitionOptions() {
        bool canSearch = !ownerClosed && selectedCheckpoint is not null && availableDino is not null;
        bool search = canSearch && (preliminarySearchPreference ?? selectedCheckpoint?.PreliminarySearchByDefault ?? false);
        bool canAverage = search && selectedCheckpoint?.RotationEnsemble == true;
        bool average = canAverage && (rotationAveragingPreference ?? true);
        bool changed = preliminarySearch.IsChecked != search || rotationAveraging.IsChecked != average;
        updatingRecognitionOptions = true;
        preliminarySearch.IsChecked = search;
        rotationAveraging.IsChecked = average;
        updatingRecognitionOptions = false;
        preliminarySearch.IsEnabled = canSearch;
        rotationAveraging.IsEnabled = canAverage;
        dinoSetupStatus.IsVisible = !ownerClosed && selectedCheckpoint is not null && availableDino is null;
        return changed;
    }

    // снимаем прежний ответ сразу, но оставляем занятым слот до выхода старого вызова из DNN
    private void InvalidateRecognition() {
        recognitionRun?.Cancel();
        photoOutline.ShowBox(null);
        automaticRecognitionPending = autoRecognize.IsChecked == true && photoBytes is not null;
        currencyScores.Children.Clear();
        denominationScores.Children.Clear();
        designResult.IsVisible = false;
        designCaption.IsVisible = false;
        designScores.Children.Clear();
        resultSummary.IsVisible = false;
        recognitionFailure = null;
        recognitionStatus.Text = "Завершается предыдущий расчёт…";
        recognitionStatus.IsVisible = recognitionRun is not null;
        if (selectedCheckpoint is { } selected) {
            ShowCheckpointDetails(selected, applied: false);
        }
        else {
            SetModelDetails(("Состояние", "Нет выбранной модели и чекпоинта."));
            ToolTip.SetTip(modelDetails, null);
        }
        UpdateRecognitionControls();
    }

    // за одно обновление подбираем установленную модель и чекпоинт, не меняя выбор без причины
    private BanknoteWorkspacePaths? RefreshCheckpoints() {
        if (ownerClosed) {
            return null;
        }

        BanknoteWorkspacePaths? paths = null;
        BanknoteDinoPaths? previousDino = availableDino;
        availableDino = null;
        BanknoteCheckpointInfo[] installed = [];
        modelsToDownload = [];
        try {
            paths = BanknoteWorkspacePaths.Resolve();
            availableDino = paths.FindDino();
            var catalog = BanknoteModelCatalog.Read(paths.ModelsDirectory);
            installed = catalog.Where(checkpoint => paths.FindCheckpointDirectory(checkpoint) is not null).ToArray();
            modelsToDownload = catalog.Where(checkpoint => checkpoint.DownloadUri is not null && !installed.Contains(checkpoint))
                .ToArray();
            checkpointAvailabilityError = installed.Length == 0
                ? "Нет установленных чекпоинтов. Сверьте каталог и пользовательскую папку моделей."
                : null;
        }
        catch (InvalidOperationException error) {
            checkpointAvailabilityError = $"Модели купюр недоступны. {error.Message}";
        }

        var models = installed.Select(checkpoint => checkpoint.Model).Distinct().ToArray();
        var model = modelSelector.SelectedItem as BanknoteModelInfo;
        if (model is null || !models.Contains(model)) {
            model = models.FirstOrDefault();
        }
        var checkpoints = installed.Where(checkpoint => Equals(checkpoint.Model, model)).ToArray();
        var selected = checkpoints.FirstOrDefault(checkpoint =>
            string.Equals(checkpoint.Id, selectedCheckpoint?.Id, StringComparison.OrdinalIgnoreCase))
            ?? checkpoints.FirstOrDefault();

        refreshingCheckpoints = true;
        try {
            if (modelSelector.ItemsSource is not BanknoteModelInfo[] currentModels || !currentModels.SequenceEqual(models)) {
                modelSelector.ItemsSource = models;
            }
            modelSelector.SelectedItem = model;
            if (checkpointSelector.ItemsSource is not BanknoteCheckpointInfo[] current || !current.SequenceEqual(checkpoints)) {
                checkpointSelector.ItemsSource = checkpoints;
            }
            checkpointSelector.SelectedItem = selected;
        }
        finally {
            refreshingCheckpoints = false;
        }
        if (!UpdateSelectedCheckpoint() &&
            (UpdateRecognitionOptions() || (preliminarySearch.IsChecked == true && previousDino != availableDino))) {
            InvalidateRecognition();
        }
        modelSelector.IsEnabled = models.Length > 0;
        checkpointSelector.IsEnabled = checkpoints.Length > 0;
        UpdateRecognitionControls();
        UpdateModelInstallationControls();
        return paths;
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
    private void StartPendingRecognition(BanknoteWorkspacePaths? paths) {
        if (automaticRecognitionPending && recognitionRun is null &&
            photoBytes is { } input && selectedCheckpoint is { } selected &&
            paths?.FindCheckpointDirectory(selected) is { } directory) {
            _ = CalculateRecognitionAsync(input, selected, directory);
        }
    }

    // нажатие относится к выбранному состоянию, которое пользователь видел перед обновлением списка
    private Task RecognizeAsync() {
        if (ownerClosed || recognitionRun is not null || photoBytes is not { } input || selectedCheckpoint is not { } selected) {
            return Task.CompletedTask;
        }

        BanknoteWorkspacePaths? paths = RefreshCheckpoints();
        if (Equals(selectedCheckpoint, selected) && paths?.FindCheckpointDirectory(selected) is { } directory) {
            return CalculateRecognitionAsync(input, selected, directory);
        }
        StartPendingRecognition(paths);
        return Task.CompletedTask;
    }

    // ручной и автоматический режимы фиксируют фото, чекпоинт и способ подготовки
    private async Task CalculateRecognitionAsync(byte[] input, BanknoteCheckpointInfo selected, string directory) {
        BanknoteDinoPaths? detector = preliminarySearch.IsChecked == true ? availableDino : null;
        bool averageRotations = rotationAveraging.IsChecked == true;
        using CancellationTokenSource run = new();
        recognitionRun = run;
        automaticRecognitionPending = false;
        recognitionFailure = null;
        UpdateRecognitionControls();
        recognitionStatus.Text = detector is not null ? "Ищем купюру и распознаём изображение…" : "Распознаём изображение…";
        recognitionStatus.IsVisible = true;
        try {
            var (checkpoint, result, box) = await Task.Run(
                () => RunRecognition(input, directory, selected, detector, averageRotations, run.Token), run.Token);
            if (IsCurrent()) {
                photoOutline.ShowBox(box, photoPreview.Source as Avalonia.Media.Imaging.Bitmap);
                ShowRecognition(checkpoint, result);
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
            Equals(selectedCheckpoint, selected) && detector == (preliminarySearch.IsChecked == true ? availableDino : null) &&
            averageRotations == (rotationAveraging.IsChecked == true);
    }

    // подготовка снимка и ResNet занимают один фоновый слот
    private static (BanknoteCheckpointInfo Checkpoint, BanknoteRecognitionResult Result, BanknoteBox? Box) RunRecognition(
        byte[] photo, string directory, BanknoteCheckpointInfo selected, BanknoteDinoPaths? detector, bool averageRotations,
        CancellationToken token) {
        token.ThrowIfCancellationRequested();
        if (averageRotations && detector is not null && selected.RotationEnsemble) {
            var (inputs, cropBox) = BanknotePhotoPreparation.PrepareRotationsWithSearch(photo, detector, token);
            token.ThrowIfCancellationRequested();
            using BanknoteRecognitionService rotationService = new(directory, selected);
            return (rotationService.Checkpoint, rotationService.RecognizeRotationsWithDesign(inputs, token), cropBox);
        }

        var (tensor, box) = detector is not null
            ? BanknotePhotoPreparation.PrepareWithSearch(photo, detector, token)
            : (BanknotePhotoPreparation.Prepare(photo, token), null);
        token.ThrowIfCancellationRequested();
        using BanknoteRecognitionService service = new(directory, selected);
        return (service.Checkpoint, service.RecognizeTensorWithDesign(tensor, token), box);
    }

    // выводим независимые оценки валюты и номинала, а дизайн относится только к итоговой паре
    private void ShowRecognition(BanknoteCheckpointInfo checkpoint, BanknoteRecognitionResult result) {
        SetScores(currencyScores, result.ClassScores.GroupBy(score => score.Class.CurrencyName)
            .Select(group => (group.Key, group.Sum(score => score.Probability))));
        SetScores(denominationScores, result.ClassScores.GroupBy(score => score.Class.Nominal)
            .Select(group => (group.Key.ToString(CultureInfo.CurrentCulture), group.Sum(score => score.Probability))));
        SetScores(designScores, result.DesignScores.Select(score => (score.Label, score.Probability)));

        designCaption.IsVisible = result.DesignScores.Length > 0;
        designResult.IsVisible = !designCaption.IsVisible;
        resultSummary.Text = $"Итог: {result.TopClass.CurrencyName}, {result.TopClass.Nominal}";
        resultSummary.IsVisible = true;

        ShowCheckpointDetails(checkpoint, applied: true);
    }

    // показываем отдельный список признака по убыванию суммарной вероятности
    private static void SetScores(StackPanel panel, IEnumerable<(string Label, double Probability)> scores) {
        panel.Children.Clear();
        foreach (var score in scores.OrderByDescending(score => score.Probability)) {
            panel.Children.Add(CreateScore(score.Label, score.Probability));
        }
    }

    // указываем статус чекпоинта и показываем хеш только после успешного расчета
    private void ShowCheckpointDetails(BanknoteCheckpointInfo checkpoint, bool applied) {
        string state = applied ? "применён" : "выбран";
        var training = checkpoint.DesignEpoch is { } designEpoch
            ? ("Этап и эпохи", $"{checkpoint.Stage}\nПара — эпоха {checkpoint.Epoch}\nДизайн — эпоха {designEpoch}")
            : ("Этап и эпоха", $"{checkpoint.Stage} · эпоха {checkpoint.Epoch}");
        SetModelDetails(
            ("Модель", checkpoint.Model.DisplayName),
            ("Назначение", checkpoint.Model.Purpose),
            ("Чекпоинт", $"{checkpoint.DisplayName} · {state}"),
            training,
            ("Экспорт ONNX", $"{FormatExportDate(checkpoint)} ({checkpoint.ExportedAt:zzz})"),
            ("Файл", checkpoint.RelativePath),
            ("Метрика", $"{checkpoint.ValidationMetric}: {FormatProbability(checkpoint.ValidationValue)}"));
        ToolTip.SetTip(modelDetails, applied ? $"SHA-256: {checkpoint.Sha256}" : null);
    }

    // подписи занимают одну колонку, длинные значения переносятся в пределах карточки
    private void SetModelDetails(params (string Label, string Value)[] rows) {
        modelDetails.Children.Clear();
        modelDetails.RowDefinitions.Clear();
        for (int row = 0; row < rows.Length; row++) {
            modelDetails.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var (label, value) = rows[row];
            TextBlock name = new() { Text = label, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
            TextBlock detail = new() { Text = value, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(name, row);
            Grid.SetRow(detail, row);
            Grid.SetColumn(detail, 1);
            modelDetails.Children.Add(name);
            modelDetails.Children.Add(detail);
        }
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
