using System;
using System.IO;
using Avalonia.Platform.Storage;
using ImageVisionApp.Models;
using ImageVisionApp.ViewModels;

namespace ImageVisionApp.Views;

public partial class MainWindow {
    private bool savingFacePhoto;

    // берем готовый PNG до диалога, нажатый вид не изменится вместе с настройками
    private async void SaveFacesPhoto() {
        if (savingFacePhoto || !IsFacesPageVisible || IsFacesDatabaseVisible ||
            DataContext is not MainViewModel { CurrentDocument: { Kind: MediaKind.Image } document } viewModel) {
            return;
        }
        savingFacePhoto = true;
        try {
            if (facesPage!.Recognition.CapturePhotoResultPng() is not { } png) {
                return;
            }
            FilePickerFileType pngType = new("PNG") { Patterns = ["*.png"] };
            using IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions {
                Title = "Сохранить результат лиц",
                SuggestedFileName = $"{Path.GetFileNameWithoutExtension(document.FileName)}_faces_result",
                DefaultExtension = "png", FileTypeChoices = [pngType], SuggestedFileType = pngType
            });
            if (file is null || !IsCurrentDocument()) {
                return;
            }
            string destination = file.TryGetLocalPath() ?? throw new IOException("Выберите локальную папку для сохранения PNG.");
            await WriteMediaPngAsync(png, document.SourcePath, Path.GetFullPath(destination));
            if (IsCurrentDocument()) {
                viewModel.StatusMessage = $"Результат лиц сохранен: {file.Name}";
            }
        }
        catch (Exception error) {
            if (IsCurrentDocument()) {
                viewModel.ShowError($"Не удалось сохранить результат лиц. {error.Message}");
            }
        }
        finally {
            savingFacePhoto = false;
        }

        // не публикуем запись и ее статус для подмененного документа
        bool IsCurrentDocument() => !mediaWindowClosed && ReferenceEquals(DataContext, viewModel) &&
            ReferenceEquals(viewModel.CurrentDocument, document);
    }
}
