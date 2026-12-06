using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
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

    // инструкция доступна из того же окна, что и настройки видео
    private static Expander BuildDinoSetupSection(Window dialog) {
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
        Button install = new() { Content = "Установить DINO", IsEnabled = paths is not null };
        Button check = new() { Content = "Проверить DINO", IsEnabled = paths is not null };
        Button cancel = new() { Content = "Отменить операцию", IsVisible = false };
        Button openGuide = new() { Content = "Открыть инструкцию" };
        TextBlock availability = new() { TextWrapping = TextWrapping.Wrap };
        ProgressBar setupProgress = new() { IsIndeterminate = true, IsVisible = false };
        TextBlock setupStatus = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap };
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
                guideStatus.IsVisible = !await OpenDinoSetupGuideAsync(dialog, paths);
            }
            catch (Exception) {
                guideStatus.IsVisible = true;
            }
            finally {
                openGuide.IsEnabled = true;
            }
        };

        return new Expander {
            Header = "Установка DINO…",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel {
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

    private static async Task<bool> OpenDinoSetupGuideAsync(Window dialog, BanknoteWorkspacePaths? paths) {
        try {
            if (paths?.DinoSetupGuidePath is { } guide &&
                await dialog.Launcher.LaunchFileInfoAsync(new FileInfo(guide))) {
                return true;
            }
        }
        catch (Exception) {
            // если локальная инструкция недоступна, открываем файлы закрепленной ревизии
        }
        return await dialog.Launcher.LaunchUriAsync(DinoModelFiles);
    }
}
