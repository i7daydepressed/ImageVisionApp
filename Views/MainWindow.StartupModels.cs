using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

public partial class MainWindow {
    private Window? modelSetupWindow;
    private Task<ModelSetupStatus>? modelCheck;
    internal event Action? StartupModelsUpdated;

    // запускаем локальную проверку после первого показа главного окна
    private async void CheckModelsOnOpened(object? sender, EventArgs args) {
        Opened -= CheckModelsOnOpened;
        await CheckAndOfferModelsAsync(this, reportReady: false);
    }

    // настройки повторяют ту же проверку и сообщают о готовом комплекте
    private Button CreateModelCheckButton(Window owner) {
        TextBlock label = new() {
            Text = "Проверить модели…", FontSize = 12,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center
        };
        Button check = new() {
            Name = "CheckRecognitionModels", Content = label, Width = 148, MinHeight = 46,
            Padding = new Thickness(8, 4), HorizontalContentAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetName(check, label.Text);
        check.Click += async (_, _) => {
            check.IsEnabled = false;
            label.Text = "Проверяем модели…";
            try {
                await CheckAndOfferModelsAsync(owner, reportReady: true);
            }
            finally {
                label.Text = "Проверить модели…";
                check.IsEnabled = true;
            }
        };
        return check;
    }

    // два запроса переиспользуют текущую проверку, корректные файлы не открывают окно при старте
    private async Task CheckAndOfferModelsAsync(Window owner, bool reportReady) {
        if (modelSetupWindow is { } existing) {
            existing.Activate();
            return;
        }

        Task<ModelSetupStatus> check = modelCheck ??= Task.Run(ModelSetupService.Check);
        ModelSetupStatus? result = null;
        string? error = null;
        try {
            result = await check;
        }
        catch (Exception exception) {
            error = $"Не удалось проверить модели. {exception.Message}";
        }
        finally {
            if (ReferenceEquals(modelCheck, check)) {
                modelCheck = null;
            }
        }

        if (!mediaWindowClosed && owner.IsVisible && modelSetupWindow is null &&
            (reportReady || result is not { RequiredModelsReady: true, DinoAvailable: true })) {
            ShowModelNotice(owner, result, error);
        }
    }

    // уведомление показывает только недостающие группы, отдельное окно дает выбор загрузки
    private void ShowModelNotice(Window owner, ModelSetupStatus? status, string? error) {
        Window notice = new() { Title = "Модели распознавания", Width = 520, CanResize = false,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        notice.Name = "StartupModelNotice";
        var missing = new StackPanel { Name = "StartupModelMissing", Spacing = 6 };
        if (status is null) {
            missing.Children.Add(ModelSetupText(error ?? "Не удалось проверить модели."));
        }
        else {
            if (status.MissingBanknotes.Count > 0) {
                int available = status.MissingBanknotes.Count(checkpoint => checkpoint.DownloadUri is not null);
                int withoutUrl = status.MissingBanknotes.Count - available;
                string summary = $"ResNet-18 для купюр. Файлов не хватает: {status.MissingBanknotes.Count}.";
                if (available > 0) {
                    summary += $" Доступно для скачивания: {available}.";
                }
                if (withoutUrl > 0) {
                    summary += $" Без ссылки для скачивания: {withoutUrl}.";
                }
                missing.Children.Add(ModelSetupText(summary));
            }
            if (status.CatalogError is not null) {
                missing.Children.Add(ModelSetupText($"Модели купюр. {status.CatalogError}"));
            }
            if (status.MissingFaceModels.Count > 0) {
                missing.Children.Add(ModelSetupText($"Для работы с лицами не хватает {string.Join(", ", status.MissingFaceModels)}."));
            }
            if (status.FaceError is not null) {
                missing.Children.Add(ModelSetupText($"Модели лиц. {status.FaceError}"));
            }
            if (!status.DinoAvailable) {
                missing.Children.Add(ModelSetupText("Grounding DINO нужен для необязательного предварительного поиска купюр."));
            }
            if (missing.Children.Count == 0) {
                missing.Children.Add(ModelSetupText("Все модели готовы к использованию."));
            }
        }

        Button close = new() { Name = "CloseModelNotice", Content = "Закрыть" };
        close.Click += (_, _) => notice.Close();
        Button choose = new() {
            Name = "ChooseRecognitionWeights", Content = "Установить веса",
            IsVisible = status is not null && (!status.RequiredModelsReady || !status.DinoAvailable)
        };
        choose.Click += (_, _) => {
            if (status is not null && !mediaWindowClosed && owner.IsVisible) {
                notice.Close();
                ShowModelPicker(owner, status);
            }
        };

        notice.Content = new StackPanel {
            Margin = new Thickness(16), Spacing = 12, Children = {
                new ScrollViewer { Content = missing, MaxHeight = 250 },
                ModelSetupActions(close, choose)
            }
        };
        ShowModelSetupWindow(notice, owner);
    }

    // общий выбор и настройки ResNet используют одну установку, отдельное окно ограничивает выбор купюрами
    private void ShowModelPicker(Window owner, ModelSetupStatus? initial, bool banknotesOnly = false) {
        Window picker = new() {
            Name = banknotesOnly ? "BanknoteModelSetup" : "StartupModelPicker",
            Title = banknotesOnly ? "Модели купюр · ResNet-18" : "Какие веса установить",
            Width = banknotesOnly ? 520 : 560, CanResize = false, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var options = new StackPanel { Name = banknotesOnly ? "BanknoteModelOptions" : "StartupModelOptions", Spacing = 8 };
        var banknotes = new Dictionary<string, CheckBox>();
        var faces = new Dictionary<string, CheckBox>();
        CheckBox? dino = null;
        Button install = new() { Name = "InstallSelectedWeights", Content = "Установить выбранные" };
        Button cancel = new() { Name = "CancelSelectedWeights", Content = "Отменить установку", IsVisible = false };
        Button close = new() { Name = "CloseModelPicker", Content = "Закрыть" };
        Button? check = banknotesOnly ? new() { Name = "CheckBanknoteModels", Content = "Проверить модели купюр" } : null;
        Button? guide = banknotesOnly ? new() { Name = "BanknoteModelSettingsGuide", Content = "Как установить модели" } : null;
        TextBlock? banknoteAvailability = banknotesOnly ? ModelSetupText("") : null;
        if (banknoteAvailability is not null) {
            banknoteAvailability.Name = "BanknoteModelAvailability";
        }
        TextBlock message = ModelSetupText("");
        message.Name = "StartupModelInstallationStatus";
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        ScrollViewer messages = new() { Content = message, MaxHeight = 90, IsVisible = false };
        ProgressBar progressBar = new() { IsIndeterminate = true, IsVisible = false, Name = "StartupModelInstallationProgress" };
        bool closed = false;
        bool checking = false;
        CancellationTokenSource? operation = null;

        void ShowStatus(string text) {
            message.Text = text;
            messages.IsVisible = text.Length > 0;
        }

        void UpdateButtons() {
            bool installing = operation is not null;
            bool busy = checking || installing;
            options.IsEnabled = !busy;
            cancel.IsVisible = installing;
            progressBar.IsVisible = busy;
            install.IsEnabled = !busy && (banknotes.Values.Any(choice => choice.IsChecked == true) ||
                faces.Values.Any(choice => choice.IsChecked == true) || dino?.IsChecked == true);
            if (check is not null) {
                check.IsEnabled = !busy;
            }
        }

        CheckBox AddChoice(string key, string title, string description, bool enabled = true, bool selected = false) {
            CheckBox choice = new() { Name = key, Content = ModelSetupText(title), IsChecked = enabled && selected, IsEnabled = enabled };
            choice.IsCheckedChanged += (_, _) => UpdateButtons();
            options.Children.Add(new StackPanel {
                Children = { choice, new TextBlock { Text = description,
                    Margin = new Thickness(28, 0, 0, 0), TextWrapping = TextWrapping.Wrap } }
            });
            return choice;
        }

        void SetModelOptions(ModelSetupStatus status, bool first = false) {
            if (banknoteAvailability is not null) {
                banknoteAvailability.Text = status.CatalogError is not null ? "Чекпоинты выпуска недоступны."
                    : status.MissingBanknotes.Count == 0 ? "Чекпоинты выпуска установлены и прошли проверку."
                    : $"Чекпоинтов выпуска к установке или восстановлению: {status.MissingBanknotes.Count}.";
                status = status with { MissingFaceModels = [], FaceError = null, DinoAvailable = true };
            }
            string[] keepBanknotes = SelectedModelIds(banknotes);
            string[] keepFaces = SelectedModelIds(faces);
            bool keepDino = dino?.IsChecked == true;
            options.Children.Clear();
            banknotes.Clear();
            faces.Clear();
            dino = null;
            foreach (BanknoteCheckpointInfo checkpoint in status.MissingBanknotes) {
                bool available = checkpoint.DownloadUri is not null;
                string title = $"{checkpoint.Model.DisplayName} · {checkpoint.DisplayName}";
                string purpose = checkpoint.Model.Purpose;
                if (!available) {
                    purpose += banknotesOnly
                        ? " В каталоге нет ссылки для скачивания. Откройте «Как установить модели»."
                        : " В каталоге нет ссылки для скачивания. Инструкция доступна на экране «Распознавание купюр».";
                }
                banknotes.Add(checkpoint.Id, AddChoice($"InstallBanknote-{checkpoint.Id}", title, purpose,
                    enabled: available, selected: first || keepBanknotes.Contains(checkpoint.Id, StringComparer.OrdinalIgnoreCase)));
            }
            if (status.CatalogError is not null) {
                options.Children.Add(ModelSetupText($"Раздел купюр. {status.CatalogError}"));
            }
            foreach (string model in status.MissingFaceModels) {
                string purpose = model == "YuNet"
                    ? "Находит лица на фото, видео и кадрах камеры."
                    : "Сравнивает обнаруженные лица с сохранёнными профилями.";
                faces.Add(model, AddChoice($"InstallFace-{model}", model, purpose, enabled: status.FaceError is null,
                    selected: first || keepFaces.Contains(model, StringComparer.OrdinalIgnoreCase)));
            }
            if (status.FaceError is not null) {
                options.Children.Add(ModelSetupText($"Раздел лиц. {status.FaceError}"));
            }
            if (!status.DinoAvailable) {
                dino = AddChoice("InstallOptionalDino", "Grounding DINO (необязательно)",
                    "Ищет купюру перед распознаванием. Установка подготовит Python, библиотеки и веса, " +
                    "затем проверит детектор.",
                    selected: keepDino);
            }
            if (options.Children.Count == 0 && !banknotesOnly) {
                options.Children.Add(ModelSetupText("Все модели готовы к использованию."));
            }
            UpdateButtons();
        }

        // проверяем размер и SHA через тот же сервис, чтобы поврежденные файлы можно было восстановить
        async Task CheckBanknotesAsync(bool first = false) {
            if (closed || checking || operation is not null) {
                return;
            }
            checking = true;
            UpdateButtons();
            ShowStatus("Проверяем чекпоинты выпуска…");
            try {
                ModelSetupStatus latest = await Task.Run(ModelSetupService.Check);
                if (!closed) {
                    SetModelOptions(latest, first);
                    ShowStatus("");
                }
            }
            catch (Exception error) {
                if (!closed) {
                    ShowStatus($"Не удалось проверить модели купюр. {error.Message}");
                }
            }
            finally {
                checking = false;
                if (!closed) {
                    UpdateButtons();
                }
            }
        }

        async Task InstallSelectionAsync() {
            if (closed || operation is not null || !install.IsEnabled) {
                return;
            }
            string[] requestBanknotes = SelectedModelIds(banknotes);
            string[] requestFaces = SelectedModelIds(faces);
            bool requestDino = dino?.IsChecked == true;
            using CancellationTokenSource current = new();
            operation = current;
            cancel.IsEnabled = true;
            UpdateButtons();
            ShowStatus("Подготавливаем установку…");
            bool installing = true;
            var progress = new Progress<string>(text => {
                if (installing && !closed && ReferenceEquals(operation, current) && !current.IsCancellationRequested) {
                    ShowStatus(text);
                }
            });
            string outcome;
            try {
                IReadOnlyList<string> failures = await Task.Run(
                    () => ModelSetupService.InstallAsync(requestBanknotes, requestFaces, requestDino, progress, current.Token));
                outcome = failures.Count == 0 ? "Выбранные модели установлены." : string.Join(Environment.NewLine, failures);
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) {
                outcome = "Установка отменена. Проверенные файлы сохранены.";
            }
            catch (Exception error) {
                outcome = $"Не удалось установить выбранные модели. {error.Message}";
            }

            installing = false;
            if (!closed) {
                cancel.IsEnabled = false;
                ShowStatus("Проверяем установленные файлы…");
                try {
                    ModelSetupStatus latest = await Task.Run(ModelSetupService.Check);
                    if (!closed) {
                        SetModelOptions(latest);
                        StartupModelsUpdated?.Invoke();
                    }
                }
                catch (Exception error) {
                    outcome += $"{Environment.NewLine}Не удалось обновить сведения о моделях. {error.Message}";
                }
            }
            operation = null;
            if (!closed) {
                ShowStatus(outcome);
                UpdateButtons();
            }
        }

        install.Click += async (_, _) => await InstallSelectionAsync();
        cancel.Click += (_, _) => {
            cancel.IsEnabled = false;
            operation?.Cancel();
            ShowStatus("Отменяем установку…");
        };
        close.Click += (_, _) => picker.Close();
        picker.Closed += (_, _) => {
            closed = true;
            operation?.Cancel();
        };

        var content = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
        if (check is not null && guide is not null && banknoteAvailability is not null) {
            check.Click += async (_, _) => await CheckBanknotesAsync();
            guide.Click += async (_, _) => {
                guide.IsEnabled = false;
                try {
                    if (!await OpenBanknoteSetupGuideAsync(picker) && !closed) {
                        ShowStatus("Не удалось открыть инструкцию по установке моделей купюр.");
                    }
                }
                catch (Exception) {
                    if (!closed) {
                        ShowStatus("Не удалось открыть инструкцию по установке моделей купюр.");
                    }
                }
                finally {
                    guide.IsEnabled = true;
                }
            };
            content.Children.Add(banknoteAvailability);
            content.Children.Add(new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { check, guide } });
        }
        content.Children.Add(new ScrollViewer { Content = options, MaxHeight = 350 });
        content.Children.Add(progressBar);
        content.Children.Add(messages);
        content.Children.Add(ModelSetupActions(close, cancel, install));
        picker.Content = content;

        if (initial is not null) {
            SetModelOptions(initial, first: true);
        }
        if (banknotesOnly) {
            picker.Opened += async (_, _) => await CheckBanknotesAsync(first: true);
            _ = picker.ShowDialog(owner);
        }
        else {
            ShowModelSetupWindow(picker, owner);
        }
    }

    // дочернее окно учитывает закрытие владельца, но не блокирует основное окно
    private void ShowModelSetupWindow(Window window, Window owner) {
        modelSetupWindow = window;
        window.Closed += (_, _) => {
            if (ReferenceEquals(modelSetupWindow, window)) {
                modelSetupWindow = null;
            }
        };
        window.Show(owner);
    }

    // недоступные пункты не отправляем в установщик
    private static string[] SelectedModelIds(Dictionary<string, CheckBox> options) =>
        options.Where(item => item.Value.IsChecked == true).Select(item => item.Key).ToArray();

    // описания переносятся так же, как основной текст настроек
    private static TextBlock ModelSetupText(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    // кнопки остаются под прокруткой списка файлов
    private static StackPanel ModelSetupActions(params Button[] buttons) {
        var group = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        foreach (Button button in buttons) {
            group.Children.Add(button);
        }
        return group;
    }
}
