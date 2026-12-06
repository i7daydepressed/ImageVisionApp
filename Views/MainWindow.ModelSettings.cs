using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

public partial class MainWindow {
    private static readonly SemaphoreSlim DinoSetupGate = new(1, 1);
    private static readonly Uri DinoModelFiles = new(
        "https://huggingface.co/IDEA-Research/grounding-dino-tiny/tree/a2bb814dd30d776dcf7e30523b00659f4f141c71");

    private static readonly FaceModelInstaller FaceModels = new(new HttpClient());
    private static readonly SemaphoreSlim FaceModelSetupGate = new(1, 1);
    private static readonly Uri FaceModelSources = new(
        "https://github.com/opencv/opencv_zoo/tree/ba91a3b91d00d76e86540d4013f944bd6b514e39/models");

    private static readonly Uri BanknoteModelSources = new("https://github.com/i7daydepressed/ImageVisionApp/releases");

    // карточки открывают окна модели и переносятся при узких настройках
    private Control BuildModelSettingsCards(Window owner) {
        Button banknotes = ModelSettingsCard("OpenBanknoteModelSettings", "Купюры", "ResNet-18");
        Button faces = ModelSettingsCard("OpenFaceModelSettings", "Лица", "YuNet и SFace");
        Button dino = ModelSettingsCard("OpenDinoModelSettings", "Поиск купюр", "Grounding DINO");
        Button check = CreateModelCheckButton(owner);
        check.VerticalAlignment = VerticalAlignment.Center;
        check.VerticalContentAlignment = VerticalAlignment.Center;
        banknotes.Click += (_, _) => ShowModelPicker(owner, initial: null, banknotesOnly: true);
        faces.Click += async (_, _) => await ShowModelSettingsDialogAsync(owner, "FaceModelSetup",
            "Модели лиц · YuNet и SFace", BuildFaceSetupControls);
        dino.Click += async (_, _) => await ShowModelSettingsDialogAsync(owner, "DinoModelSetup",
            "Предварительный поиск · Grounding DINO", BuildDinoSetupControls);

        return new WrapPanel {
            Name = "ModelSettingsCards", ItemSpacing = 8, LineSpacing = 6,
            Children = { banknotes, faces, dino, check }
        };
    }

    // короткая подпись связывает назначение с именем модели
    private static Button ModelSettingsCard(string name, string title, string model) {
        Button button = new() {
            Name = name, Width = 108, MinHeight = 46,
            Padding = new Thickness(7, 4), HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = new StackPanel {
                Children = {
                    new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock { Text = model, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center }
                }
            }
        };
        AutomationProperties.SetName(button, $"{title}. {model}");
        return button;
    }

    // настройки остаются владельцем, поэтому закрытие дочернего окна сохраняет черновик
    private static Task ShowModelSettingsDialogAsync(Window owner, string name, string title, Func<Window, Control> build) {
        Window dialog = new() {
            Name = name, Title = title, Width = 520, CanResize = false,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        Button close = new() { Name = "CloseModelSettingsDialog", Content = "Закрыть" };
        close.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel {
            Margin = new Thickness(16), Spacing = 12,
            Children = { new ScrollViewer { Content = build(dialog), MaxHeight = 480 }, ModelSetupActions(close) }
        };
        return dialog.ShowDialog(owner);
    }

    // для ручной установки сначала открываем локальную инструкцию, если она есть
    private static async Task<bool> OpenBanknoteSetupGuideAsync(Window dialog) {
        string? guide = null;
        try {
            guide = BanknoteWorkspacePaths.Resolve().ModelsSetupGuidePath;
        }
        catch (InvalidOperationException) {
            // при недоступном каталоге остается страница выпусков
        }
        return await OpenModelSetupGuideAsync(dialog, guide, BanknoteModelSources);
    }

    // модели лиц можно скачать или проверить до открытия фото, видео и камеры
    private static Control BuildFaceSetupControls(Window dialog) {
        FaceWorkspacePaths? paths = null;
        try {
            paths = FaceWorkspacePaths.Resolve();
        }
        catch (InvalidOperationException) {
            // если папка не найдена, оставляем ссылку на ручную установку
        }

        Button install = new() { Name = "FaceModelInstall", Content = "Скачать модели лиц", IsEnabled = paths is not null };
        Button check = new() { Name = "FaceModelCheck", Content = "Проверить модели лиц", IsEnabled = paths is not null };
        Button guide = new() { Name = "FaceModelGuide", Content = "Как установить модели лиц" };
        Button cancel = new() { Name = "FaceModelCancel", Content = "Отменить операцию", IsVisible = false };
        TextBlock availability = new() { Name = "FaceModelAvailability", TextWrapping = TextWrapping.Wrap };
        TextBlock status = new() { Name = "FaceModelStatus", TextWrapping = TextWrapping.Wrap, IsVisible = false };
        ProgressBar progressBar = new() { IsVisible = false };
        CancellationTokenSource? operation = null;
        bool closed = false;

        RefreshAvailability();
        dialog.Activated += (_, _) => RefreshAvailability();
        dialog.Closed += (_, _) => {
            closed = true;
            operation?.Cancel();
        };
        install.Click += async (_, _) => await RunAsync(download: true);
        check.Click += async (_, _) => await RunAsync(download: false);
        cancel.Click += (_, _) => {
            if (operation is { IsCancellationRequested: false } active) {
                cancel.IsEnabled = false;
                ShowStatus("Отменяем операцию…");
                active.Cancel();
            }
        };
        guide.Click += async (_, _) => {
            guide.IsEnabled = false;
            try {
                if (!await OpenModelSetupGuideAsync(dialog, paths?.FaceSetupGuidePath, FaceModelSources) && !closed) {
                    ShowStatus("Не удалось открыть инструкцию по установке моделей лиц.");
                }
            }
            catch (Exception) {
                if (!closed) {
                    ShowStatus("Не удалось открыть инструкцию по установке моделей лиц.");
                }
            }
            finally {
                guide.IsEnabled = true;
            }
        };

        return new StackPanel {
            Spacing = 8,
            Children = {
                new TextBlock { Text = "YuNet находит лица, SFace сравнивает их с базой.",
                    TextWrapping = TextWrapping.Wrap },
                availability,
                new SelectableTextBlock {
                    Text = paths?.UserModelsDirectory,
                    TextWrapping = TextWrapping.Wrap,
                    IsVisible = paths is not null
                },
                new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { install, check, cancel, guide } },
                progressBar,
                status
            }
        };

        void RefreshAvailability() {
            availability.Text = paths is null ? "Не удалось определить папку моделей лиц." :
                $"YuNet: {FindFileStatus(paths, FaceModelInstaller.YuNet)}. " +
                $"SFace: {FindFileStatus(paths, FaceModelInstaller.SFace)}.";
        }

        void ShowStatus(string text) {
            status.Text = text;
            status.IsVisible = true;
        }

        async Task RunAsync(bool download) {
            if (closed || paths is null || operation is not null) {
                return;
            }
            if (!FaceModelSetupGate.Wait(0)) {
                ShowStatus("Предыдущая операция с моделями лиц ещё выполняется.");
                return;
            }

            using CancellationTokenSource current = new();
            operation = current;
            install.IsEnabled = false;
            check.IsEnabled = false;
            cancel.IsVisible = true;
            cancel.IsEnabled = true;
            progressBar.Value = 0;
            progressBar.IsIndeterminate = !download;
            progressBar.IsVisible = true;
            ShowStatus("Проверяем файлы YuNet и SFace…");
            try {
                if (download) {
                    IProgress<FaceModelDownloadProgress> progress = new Progress<FaceModelDownloadProgress>(
                        update => Dispatcher.UIThread.Post(() => {
                            if (!closed && ReferenceEquals(operation, current) && !current.IsCancellationRequested) {
                                progressBar.Value = 100d * update.DownloadedBytes / update.TotalBytes;
                                ShowStatus($"Скачиваем {update.Model}…");
                            }
                        }));
                    await Task.Run(() => FaceModels.InstallAsync(paths, progress, current.Token), current.Token);
                }
                else {
                    await Task.Run(() => FaceModelInstaller.Check(paths, current.Token), current.Token);
                }
                if (!closed) {
                    ShowStatus("Модели YuNet и SFace проверены и готовы к работе.");
                }
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) {
                if (!closed) {
                    ShowStatus("Операция отменена. Проверенные файлы сохранены.");
                }
            }
            catch (Exception error) {
                if (!closed) {
                    string message = download ? "Не удалось скачать модели лиц." : "Не удалось проверить модели лиц.";
                    ShowStatus($"{message} {error.Message}");
                }
            }
            finally {
                operation = null;
                FaceModelSetupGate.Release();
                if (!closed) {
                    install.IsEnabled = true;
                    check.IsEnabled = true;
                    cancel.IsVisible = false;
                    progressBar.IsVisible = false;
                    RefreshAvailability();
                }
            }
        }
    }

    // до явной проверки показываем наличие файлов без чтения весов на UI-потоке
    private static string FindFileStatus(FaceWorkspacePaths paths, FaceModelArtifact model) =>
        paths.HasModelFile(model.FileName) ? "файл найден" : "файл отсутствует";

    // отдельное окно показывает состояние Python и весов и запускает проверку по кнопке
    private static Control BuildDinoSetupControls(Window dialog) {
        BanknoteWorkspacePaths? paths = null;
        try {
            paths = BanknoteWorkspacePaths.Resolve();
        }
        catch (Exception) {
            // расположение папки остается в инструкции, если ресурсы не найдены
        }
        string installFolder = paths is null
            ? "Папка установки для готовой .app указана в README комплекта."
            : $"Для готовой .app используйте папку пользователя.\n{Path.Combine(paths.UserModelsDirectory, "grounding-dino")}";
        Button install = new() { Name = "DinoModelInstall", Content = "Установить DINO", IsEnabled = paths is not null };
        Button check = new() { Name = "DinoModelCheck", Content = "Проверить DINO", IsEnabled = paths is not null };
        Button cancel = new() { Name = "DinoModelCancel", Content = "Отменить операцию", IsVisible = false };
        Button openGuide = new() { Name = "DinoModelGuide", Content = "Открыть инструкцию" };
        TextBlock availability = new() { Name = "DinoModelAvailability", TextWrapping = TextWrapping.Wrap };
        ProgressBar setupProgress = new() { IsIndeterminate = true, IsVisible = false };
        TextBlock setupStatus = new() { Name = "DinoModelStatus", IsVisible = false, TextWrapping = TextWrapping.Wrap };
        TextBlock guideStatus = new() {
            Text = "Не удалось открыть инструкцию.", IsVisible = false, TextWrapping = TextWrapping.Wrap
        };
        CancellationTokenSource? operation = null;
        bool closed = false;
        RefreshAvailability();
        dialog.Activated += (_, _) => RefreshAvailability();
        dialog.Closed += (_, _) => {
            closed = true;
            operation?.Cancel();
        };
        install.Click += async (_, _) => await RunSetupAsync(installing: true);
        check.Click += async (_, _) => await RunSetupAsync(installing: false);
        cancel.Click += (_, _) => {
            if (operation is { IsCancellationRequested: false } active) {
                cancel.IsEnabled = false;
                ShowSetupStatus("Отменяем операцию…");
                active.Cancel();
            }
        };
        openGuide.Click += async (_, _) => {
            openGuide.IsEnabled = false;
            guideStatus.IsVisible = false;
            try {
                guideStatus.IsVisible = !await OpenModelSetupGuideAsync(dialog, paths?.DinoSetupGuidePath, DinoModelFiles);
            }
            catch (Exception) {
                guideStatus.IsVisible = true;
            }
            finally {
                openGuide.IsEnabled = true;
            }
        };

        return new StackPanel {
            Spacing = 8,
            Children = {
                new SelectableTextBlock { Text = installFolder, TextWrapping = TextWrapping.Wrap },
                availability,
                new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { install, check, cancel, openGuide } },
                setupProgress,
                setupStatus,
                guideStatus,
                new TextBlock {
                    Text = "Для macOS arm64 установите Python 3.12. В папке детектора создайте " +
                        "локальное окружение командой python3.12 -m venv .venv.",
                    TextWrapping = TextWrapping.Wrap
                },
                new TextBlock {
                    Text = "Установите в .venv закреплённые версии torch, torchvision, transformers, " +
                        "Pillow и huggingface_hub по инструкции.",
                    TextWrapping = TextWrapping.Wrap
                },
                new TextBlock {
                    Text = "Поместите в папку weights восемь файлов из закреплённой ревизии: веса " +
                        "model.safetensors, конфигурацию модели, настройки обработки изображений и файлы токенизатора. " +
                        "Сверьте SHA-256 файла model.safetensors по инструкции.",
                    TextWrapping = TextWrapping.Wrap
                },
            }
        };

        void RefreshAvailability() {
            if (paths is null) {
                availability.Text = "Не удалось определить папку моделей DINO.";
                return;
            }
            if (paths.FindDino() is not null) {
                availability.Text = "Локальные файлы DINO найдены. Их работоспособность можно проверить.";
                return;
            }

            BanknoteDinoPaths local = paths.UserDinoPaths;
            string python = local.HasEnvironment ? "Локальный Python найден." : "Локальное окружение Python отсутствует.";
            string weights = local.HasWeights ? "Файл весов найден." : "Файл весов отсутствует.";
            availability.Text = $"{python} {weights}";
        }

        void ShowSetupStatus(string text) {
            setupStatus.Text = text;
            setupStatus.IsVisible = true;
        }

        // одна операция занимает общий слот до завершения, даже если открыли новое окно настроек
        async Task RunSetupAsync(bool installing) {
            if (closed || paths is null || operation is not null) {
                return;
            }
            if (!DinoSetupGate.Wait(0)) {
                ShowSetupStatus("Предыдущая операция DINO ещё выполняется.");
                return;
            }

            using CancellationTokenSource current = new();
            operation = current;
            install.IsEnabled = false;
            check.IsEnabled = false;
            cancel.IsVisible = true;
            cancel.IsEnabled = true;
            setupProgress.IsVisible = true;
            ShowSetupStatus(installing ? "Устанавливаем DINO…" : "Проверяем DINO…");
            try {
                if (installing) {
                    IProgress<string> progress = new Progress<string>(message => Dispatcher.UIThread.Post(() => {
                        if (!closed && ReferenceEquals(operation, current) && !current.IsCancellationRequested) {
                            ShowSetupStatus(message);
                        }
                    }));
                    await Task.Run(() => BanknoteDinoSetupService.InstallAsync(paths, progress, current.Token), current.Token);
                }
                else {
                    await Task.Run(() => BanknoteDinoSetupService.CheckAsync(paths, current.Token), current.Token);
                }
                if (!closed) {
                    ShowSetupStatus(installing ? "DINO установлен. Запустите «Проверить DINO», чтобы проверить работу."
                        : "Проверка DINO прошла.");
                }
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) {
                if (!closed) {
                    ShowSetupStatus("Операция отменена.");
                }
            }
            catch (Exception error) {
                if (!closed) {
                    string message = installing ? "Не удалось установить DINO." : "Не удалось проверить DINO.";
                    ShowSetupStatus($"{message} {error.Message}");
                }
            }
            finally {
                operation = null;
                DinoSetupGate.Release();
                if (!closed) {
                    install.IsEnabled = true;
                    check.IsEnabled = true;
                    cancel.IsVisible = false;
                    setupProgress.IsVisible = false;
                    RefreshAvailability();
                }
            }
        }
    }

    private static async Task<bool> OpenModelSetupGuideAsync(Window dialog, string? guide, Uri sources) {
        try {
            if (guide is not null &&
                await dialog.Launcher.LaunchFileInfoAsync(new FileInfo(guide))) {
                return true;
            }
        }
        catch (Exception) {
            // если локальная инструкция недоступна, открываем источник выбранных моделей
        }
        return await dialog.Launcher.LaunchUriAsync(sources);
    }
}
