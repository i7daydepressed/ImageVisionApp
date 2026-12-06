using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

internal sealed partial class BanknoteRecognitionView {
    private static readonly BanknoteModelInstaller ModelInstaller = new(new HttpClient());
    private static readonly Uri ModelReleases = new("https://github.com/i7daydepressed/ImageVisionApp/releases");

    private readonly Button downloadModels = new() {
        Name = "BanknoteDownloadModels", Content = "Скачать модели", IsVisible = false
    };
    private readonly Button cancelDownload = new() {
        Name = "BanknoteCancelDownload", Content = "Отменить загрузку", IsVisible = false
    };
    private readonly Button modelSetupGuide = new() {
        Name = "BanknoteModelSetupGuide", Content = "Как установить модели", IsVisible = false
    };
    private readonly ProgressBar modelDownloadProgress = new() {
        Name = "BanknoteModelDownloadProgress", IsVisible = false
    };
    private readonly TextBlock modelDownloadStatus = new() {
        Name = "BanknoteModelDownloadStatus", TextWrapping = TextWrapping.Wrap, IsVisible = false
    };
    private BanknoteCheckpointInfo[] modelsToDownload = [];
    private CancellationTokenSource? modelDownload;

    private void ConfigureModelInstallation() {
        downloadModels.Click += async (_, _) => await DownloadModelsAsync();
        cancelDownload.Click += (_, _) => modelDownload?.Cancel();
        modelSetupGuide.Click += async (_, _) => await OpenModelSetupGuideAsync();
        AutomationProperties.SetLiveSetting(modelDownloadStatus, AutomationLiveSetting.Polite);
    }

    private Control CreateModelInstallationControls() => new StackPanel {
        Spacing = 4,
        Children = {
            new WrapPanel { ItemSpacing = 8, LineSpacing = 4, Children = { downloadModels, cancelDownload, modelSetupGuide } },
            modelDownloadProgress,
            modelDownloadStatus
        }
    };

    private void UpdateModelInstallationControls() {
        bool busy = modelDownload is not null;
        downloadModels.IsVisible = modelsToDownload.Length > 0 && !busy;
        cancelDownload.IsVisible = busy;
        modelDownloadProgress.IsVisible = busy;
        modelSetupGuide.IsVisible = selectedCheckpoint is null || modelsToDownload.Length > 0;
    }

    private async Task DownloadModelsAsync() {
        if (ownerClosed || modelDownload is not null ||
            RefreshCheckpoints() is not { } paths || modelsToDownload.Length == 0) {
            return;
        }

        BanknoteCheckpointInfo[] requested = modelsToDownload;
        using CancellationTokenSource operation = new();
        modelDownload = operation;
        modelDownloadProgress.Value = 0;
        ShowInstallStatus("Подготавливаем загрузку моделей…");
        UpdateModelInstallationControls();

        var progress = new Progress<BanknoteDownloadProgress>(update => {
            if (!ownerClosed && ReferenceEquals(modelDownload, operation)) {
                modelDownloadProgress.Value = 100d * update.DownloadedBytes / update.TotalBytes;
                ShowInstallStatus($"Загружаем чекпоинт «{update.Checkpoint}»");
            }
        });
        try {
            await ModelInstaller.InstallAsync(paths, requested, progress, operation.Token);
            ShowInstallStatus("Модели установлены.");
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) {
            ShowInstallStatus("Загрузка отменена. Установленные файлы сохранены.");
        }
        catch (Exception error) {
            ShowInstallStatus($"Не удалось скачать модели. {error.Message}");
        }
        finally {
            modelDownload = null;
            if (!ownerClosed) {
                RefreshAndStartPendingRecognition();
            }
        }
    }

    private async Task OpenModelSetupGuideAsync() {
        try {
            if (BanknoteWorkspacePaths.Resolve().ModelsSetupGuidePath is { } path &&
                await owner.Launcher.LaunchFileInfoAsync(new FileInfo(path))) {
                return;
            }
        }
        catch (Exception) {
            // при отсутствии локальной инструкции открываем страницу выпусков
        }

        try {
            if (await owner.Launcher.LaunchUriAsync(ModelReleases)) {
                return;
            }
        }
        catch (Exception) {
            // инструкция остается доступна по пути в проекте
        }
        ShowInstallStatus("Инструкция по установке находится в banknote-models/README.md.");
    }

    private void ShowInstallStatus(string message) {
        if (!ownerClosed) {
            modelDownloadStatus.Text = message;
            modelDownloadStatus.IsVisible = true;
        }
    }
}
