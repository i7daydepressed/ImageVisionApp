using System;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using ImageVisionApp.Models;
using ImageVisionApp.Services;
using ImageVisionApp.ViewModels;

namespace ImageVisionApp.Views;

internal sealed partial class FaceRecognitionView {
    private readonly Button savePhoto = new() { Content = "Сохранить результат", IsVisible = false, IsEnabled = false };
    private (FaceVideoPreview Frame, FaceVideoWork Owner)? shownLive;

    public event Action? SavePhotoRequested;
    public event Action? OutputChanged;
    public bool CanSaveVideoResult => ReadPausedVideoResult() is not null;

    // выгружаем снимок выбранного вида, пока его исходные пиксели и слой на месте
    public byte[]? CapturePhotoResultPng() => ReadPhotoResult() is { } shown
        ? FaceOverlayRenderer.CapturePng(shown.Bitmap, shown.Result, preview.Appearance.Capture()) : null;

    // готовый точный кадр не требует повторного вызова детектора или декодера
    public byte[]? CaptureVideoResultPng() => ReadPausedVideoResult() is { } shown
        ? FaceOverlayRenderer.CapturePng(shown.Bitmap, shown.Result, preview.Appearance.Capture()) : null;

    // оформление фиксируется на UI до чтения замороженного каталога для фоновой задачи
    public (FaceRecognitionMode? Mode, FaceAppearanceSnapshot Appearance) CaptureExportStyle() =>
        (InferenceMode, preview.Appearance.Capture());

    // фото сохраняется только из результата с ориентированной подложкой текущего документа
    private (Bitmap Bitmap, FaceVideoResult? Result)? ReadPhotoResult() {
        if (!active || CameraActive || !ShowsResult || model?.CurrentDocument is not { Kind: MediaKind.Image } document ||
            !ReferenceEquals(document, observedDocument) || orientedPhoto is not { } original) {
            return null;
        }
        if (InferenceMode is null) {
            return ReferenceEquals(unprocessed.Source, original) ? (original, null) : null;
        }
        return ReferenceEquals(preview.CurrentBitmap, original) && IsReadyLayer(preview.CurrentResult)
            ? (original, preview.CurrentResult) : null;
    }

    // видео сверяем с физическим курсором Prepared или со штампом фактически показанного Live
    private (Bitmap Bitmap, FaceVideoResult? Result)? ReadPausedVideoResult() {
        if (!active || CameraActive || !ShowsResult || model?.ReadPausedFacesOriginal() is not { } original ||
            !ReferenceEquals(model.CurrentDocument, observedDocument)) {
            return null;
        }
        if (InferenceMode is null) {
            return ReferenceEquals(unprocessed.Source, original) ? (original, null) : null;
        }
        if (preview.CurrentBitmap is not { } shown || preview.CurrentResult is not { } result || !IsReadyLayer(result)) {
            return null;
        }
        if (presentingPrepared) {
            return model.PreparedFaceVideo is { } prepared && ReferenceEquals(prepared.Result, result) &&
                ReferenceEquals(prepared.Bitmap, shown) && ReferenceEquals(original, shown) ? (shown, result) : null;
        }
        return !model.IsFaceVideoPrepared && shownLive is { } live &&
            ReferenceEquals(live.Owner, model.CurrentFaceVideoWork) &&
            model.ReadFaceVideoPreview() is { IsPlaying: false } current && live.Frame.SameFrame(current) &&
            ReferenceEquals(current.Bitmap, original) ? (shown, result) : null;
    }

    // пустой слой готов, ошибка профилей допустима при совместной детекции
    private bool IsReadyLayer(FaceVideoResult? result) => result is { Error: null } &&
        (result.ProfileError is null || methodEnabled && recognitionMode == FaceRecognitionMode.DetectOnly);

    // событие нужно и уже открытому меню выбора команды видеокадра
    private void RefreshSaveAvailability() {
        savePhoto.IsVisible = active && !CameraActive && ShowsResult && model?.CurrentDocument?.Kind == MediaKind.Image;
        savePhoto.IsEnabled = ReadPhotoResult() is not null;
        OutputChanged?.Invoke();
    }
}
