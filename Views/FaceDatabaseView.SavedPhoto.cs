using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using ImageVisionApp.Models;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

internal sealed partial class FaceDatabaseView {
    private const string MissingSavedPhoto = "Исходное фото не найдено";
    private readonly TextBox savedPhotoPath = new() {
        IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, AcceptsReturn = false
    };
    private readonly TextBlock savedPhotoStatus = new() {
        TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White, IsVisible = false
    };
    private readonly FaceImportPreview savedPhotoPreview = new() { ClipToBounds = true };
    private readonly Button revealSavedPhoto = new() {
        Content = OperatingSystem.IsMacOS() ? "Показать в Finder" : "Открыть папку", IsEnabled = false
    };
    private TabStrip? sampleDetailsTabs;
    private Control? savedPhotoLocation;
    private FaceProfileSample? savedPhotoWanted;
    private CancellationTokenSource? savedPhotoReadStop;
    private Task savedPhotoRead = Task.CompletedTask;

    // вписываем только фото, состояние читаем поверх той же области без перестройки ее высоты
    private Border CreateSavedPhotoArea() {
        AutomationProperties.SetName(savedPhotoPreview, "Исходное фото выбранного образца");
        Border feedback = new() {
            Background = new SolidColorBrush(Color.Parse("#E61D1D1D")),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(8), Margin = new Thickness(8),
            VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center,
            Child = savedPhotoStatus, IsHitTestVisible = false
        };
        feedback.Bind(IsVisibleProperty, new Binding(nameof(IsVisible)) { Source = savedPhotoStatus });
        return new Border {
            Background = new SolidColorBrush(Color.Parse("#242424")), CornerRadius = new CornerRadius(4),
            ClipToBounds = true, Child = new Grid { Children = { savedPhotoPreview, feedback } }
        };
    }

    // ссылку на выбранный образец показываем под общим списком, отдельно от области изображения
    private StackPanel CreateSavedPhotoLocation() {
        AutomationProperties.SetName(savedPhotoPath, "Путь к исходному фото");
        revealSavedPhoto.Click += async (_, _) => await RevealSavedPhotoAsync();
        TextBlock explanation = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13,
            Text = "В JSON базы хранится путь к исходному фото. Предпросмотр открывает файл по этому пути. Если его переместить или удалить, фото станет недоступно." };
        return new StackPanel { Spacing = 6, IsVisible = false, Children = { savedPhotoPath, revealSavedPhoto, explanation } };
    }

    // отзываем старое изображение сразу при уходе или выборе другого сохраненного образца
    private void UpdateSavedPhotoPreview() {
        bool showsPhoto = savedSampleControls is { SelectedIndex: 0, IsVisible: true } &&
            sampleDetailsTabs is { SelectedIndex: 1 };
        if (savedPhotoLocation is not null) {
            savedPhotoLocation.IsVisible = showsPhoto;
        }
        FaceProfileSample? sample = showsPhoto ? SelectedSample : null;
        if (ReferenceEquals(savedPhotoWanted, sample)) {
            return;
        }

        savedPhotoWanted = sample;
        savedPhotoReadStop?.Cancel();
        savedPhotoPreview.ShowSavedPhoto(null, null);
        savedPhotoPath.Text = sample?.SourcePhoto?.Path ?? "";
        revealSavedPhoto.IsEnabled = false;
        SetSavedPhotoStatus(sample switch {
            null => "",
            { SourcePhoto: null } => "Путь к фото не сохранен",
            { SourcePhoto.Path: var path } when !FaceSamplePhoto.CanOpenPath(path) => MissingSavedPhoto,
            _ => "Читаем исходное фото…"
        });
        StartSavedPhotoRead();
    }

    // одновременно читаем один файл, после отмены берем только последний выбранный образец
    private void StartSavedPhotoRead() {
        if (savedPhotoReadStop is null && savedPhotoWanted is { SourcePhoto: { } source } sample &&
            FaceSamplePhoto.CanOpenPath(source.Path)) {
            var stop = new CancellationTokenSource();
            savedPhotoReadStop = stop;
            savedPhotoRead = ReadSavedPhotoAsync(sample, source, stop);
        }
    }

    // читаем фото без детекции, bitmap создаем только для еще актуального выбора
    private async Task ReadSavedPhotoAsync(FaceProfileSample sample, FaceSamplePhoto source, CancellationTokenSource stop) {
        using (stop) {
            try {
                var (png, matches) = await Task.Run(() => {
                    stop.Token.ThrowIfCancellationRequested();
                    using FileStream stream = File.OpenRead(source.Path);
                    FaceImage photo = FacePhotoDecoder.Decode(stream, stop.Token);
                    return (FaceImportPreview.EncodePreview(photo, stop.Token),
                        photo.Width == source.Width && photo.Height == source.Height);
                }, stop.Token);
                if (stop.IsCancellationRequested || !ReferenceEquals(savedPhotoWanted, sample)) {
                    return;
                }
                using MemoryStream stream = new(png);
                savedPhotoPreview.ShowSavedPhoto(new Bitmap(stream), matches ? source : null);
                revealSavedPhoto.IsEnabled = true;
                SetSavedPhotoStatus(matches ? "" : "Размер исходного фото изменился. Рамка образца недоступна.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) {
                // у прежнего выбора больше нет права показывать фото
            }
            catch (Exception error) {
                if (!stop.IsCancellationRequested && ReferenceEquals(savedPhotoWanted, sample)) {
                    bool missing = error is FileNotFoundException or DirectoryNotFoundException;
                    revealSavedPhoto.IsEnabled = !missing && File.Exists(source.Path);
                    SetSavedPhotoStatus(missing ? MissingSavedPhoto : $"Не удалось прочитать исходное фото. {error.Message}");
                }
            }
            finally {
                savedPhotoReadStop = null;
                if (stop.IsCancellationRequested) {
                    StartSavedPhotoRead();
                }
            }
        }
    }

    // обновляем подпись состояния, пустая строка не занимает место под изображением
    private void SetSavedPhotoStatus(string message) {
        savedPhotoStatus.Text = message;
        savedPhotoStatus.IsVisible = message.Length != 0;
    }

    // раскрываем путь только по явной команде, аргумент не передаем через оболочку
    private async Task RevealSavedPhotoAsync() {
        if (!revealSavedPhoto.IsEnabled || savedPhotoWanted is not { SourcePhoto: { } source } sample) {
            return;
        }
        try {
            FileAttributes attributes = File.GetAttributes(source.Path);
            if ((attributes & FileAttributes.Directory) != 0) {
                throw new FileNotFoundException(MissingSavedPhoto);
            }
            if (OperatingSystem.IsMacOS()) {
                var command = new ProcessStartInfo("/usr/bin/open") { ArgumentList = { "-R", source.Path } };
                using Process finder = Process.Start(command) ?? throw new IOException("Finder не запустился.");
                await finder.WaitForExitAsync();
                if (finder.ExitCode != 0) {
                    throw new IOException("Finder не смог показать исходное фото.");
                }
            }
            else if (!await owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(Path.GetDirectoryName(source.Path)!))) {
                throw new IOException("Не удалось запустить файловый менеджер.");
            }
        }
        catch (Exception error) {
            if (ReferenceEquals(savedPhotoWanted, sample)) {
                if (error is FileNotFoundException or DirectoryNotFoundException) {
                    savedPhotoPreview.ShowSavedPhoto(null, null);
                    revealSavedPhoto.IsEnabled = false;
                    SetSavedPhotoStatus(MissingSavedPhoto);
                }
                else {
                    SetSavedPhotoStatus($"Не удалось показать исходное фото. {error.Message}");
                }
            }
        }
    }
}
