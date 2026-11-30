using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using ImageVisionApp.Models;
using ImageVisionApp.Services;
using ImageVisionApp.ViewModels;
using OpenCvSharp;

namespace ImageVisionApp.Views;

internal sealed partial class FaceRecognitionView {
    private readonly Button cameraAction = new() { Content = "Включить камеру" };
    private readonly Button cameraSaveFrame = new() { Content = "Сохранить кадр", IsVisible = false, IsEnabled = false };
    private readonly TextBlock cameraNotice = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly DispatcherTimer cameraClock = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private FaceCameraSession? cameraSession;
    private FaceVideoWork? cameraWork;
    private WriteableBitmap? cameraBitmap;
    private int cameraRevision;
    private Task cameraRecognition = Task.CompletedTask;
    private Task cameraRetirement = Task.CompletedTask;
    private Task cameraFrameSave = Task.CompletedTask;
    private CancellationTokenSource? cameraSaveStop;

    internal Func<long, FaceCameraSession> CameraSessionFactory { get; set; } = FaceCameraSession.Start;
    public event Action? CameraChanged;
    public event Action? CameraPhotoRequested;
    public bool CameraActive => cameraSession is not null;
    private bool HasCameraWork => CameraActive || !cameraRecognition.IsCompleted || !cameraRetirement.IsCompleted ||
        !cameraFrameSave.IsCompleted;

    // камера открывается только после команды, файловый плеер остается на подтвержденной паузе
    private void ToggleCamera() {
        if (cameraSession is not null) {
            EndCamera();
            return;
        }
        if (!active || closing || model is not { } media || !cameraRetirement.IsCompleted || cameraSaveStop is not null) {
            return;
        }
        media.PauseVideoPlayback(forAnalysis: true);
        ClearResult();
        ClearPhotoInput();
        cameraSession = CameraSessionFactory(media.PreviewSettings.FaceBudgetBytes);
        media.SetFaceVideoMode(null);
        cameraAction.Content = "Остановить камеру";
        cameraAction.IsEnabled = true;
        UpdateVisiblePane();
        UpdateInput();
        CameraChanged?.Invoke();
        cameraClock.Start();
        ReadCameraTick();
    }

    // снимаем право выдачи сразу, а повторный запуск ждет нативного закрытия
    private void EndCamera(string? notice = null) {
        if (cameraSession is not { } ending) {
            return;
        }
        cameraSession = null;
        cameraClock.Stop();
        ending.Stop();
        cameraWork = model?.SetCameraFaceMode(null, 0);
        ClearResult();
        WriteableBitmap? previous = cameraBitmap;
        cameraBitmap = null;
        UpdateVisiblePane();
        UpdateInput();
        previous?.Dispose();
        cameraAction.Content = "Включить камеру";
        cameraAction.IsEnabled = false;
        SetCameraNotice(notice ?? "Останавливаем камеру…");
        cameraRetirement = Task.WhenAll(ending.Completion, cameraRecognition, model?.DrainFaceVideoWorkAsync() ?? Task.CompletedTask);
        _ = FinishCameraStopAsync(cameraRetirement, notice);
        CameraChanged?.Invoke();
        QueueRefresh();
    }

    // только завершившийся владелец может снова разрешить запуск
    private async Task FinishCameraStopAsync(Task retirement, string? notice) {
        await retirement;
        if (ReferenceEquals(cameraRetirement, retirement)) {
            cameraAction.IsEnabled = !closing && cameraSaveStop is null;
            SetCameraNotice(notice ?? "");
        }
    }

    // выбираем исходную подложку вкладки, которую пользователь сейчас видит
    private Bitmap? VisibleCameraFrame {
        get {
            if (cameraSession is not { Completion.IsCompleted: false }) {
                return null;
            }
            if (!ShowsResult) {
                return input.Source as Bitmap;
            }
            return preview.IsVisible ? preview.CurrentBitmap : unprocessed.Source as Bitmap;
        }
    }

    // кнопка ждет первый кадр и доступна только для текущей камеры
    private void UpdateCameraSaveAvailability() {
        cameraSaveFrame.IsVisible = CameraActive;
        cameraSaveFrame.IsEnabled = cameraSaveStop is null && VisibleCameraFrame is not null;
    }

    // повторный щелчок не заменяет задачу, которую ждет закрытие окна
    internal Task SaveCameraFrameAsync(Func<byte[], CancellationToken, Task> publish) {
        if (cameraSaveStop is null && VisibleCameraFrame is { } bitmap && model is { } media) {
            cameraFrameSave = CaptureCameraFrameAsync(bitmap, media, publish);
        }
        return cameraFrameSave;
    }

    // копируем подложку до очистки камеры и передаем PNG после освобождения захвата
    private async Task CaptureCameraFrameAsync(Bitmap bitmap, MainViewModel media, Func<byte[], CancellationToken, Task> publish) {
        MediaDocument? document = media.CurrentDocument;
        using CancellationTokenSource stop = new();
        cameraSaveStop = stop;
        UpdateCameraSaveAvailability();
        try {
            using VideoEditorFrame frame = VideoEditorFrame.Capture(bitmap);
            EndCamera();
            await cameraRetirement;
            if (!IsCurrent()) {
                return;
            }
            byte[] png = await Task.Run(() => EncodeCameraFrame(frame), stop.Token);
            if (IsCurrent()) {
                await publish(png, stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) {
        }
        catch (Exception error) {
            if (IsCurrent()) {
                media.ShowError($"Не удалось сохранить кадр камеры. {error.Message}");
            }
        }
        finally {
            cameraSaveStop = null;
            cameraAction.IsEnabled = !closing && cameraRetirement.IsCompleted;
            UpdateCameraSaveAvailability();
        }

        bool IsCurrent() => active && !closing && !stop.IsCancellationRequested &&
            ReferenceEquals(model, media) && ReferenceEquals(media.CurrentDocument, document);
    }

    // кодируем скопированные пиксели в PNG без рамок и временного файла
    private static byte[] EncodeCameraFrame(VideoEditorFrame frame) {
        using Mat pixels = frame.BorrowBgra();
        if (!Cv2.ImEncode(".png", pixels, out byte[] png) || png.Length == 0) {
            throw new InvalidDataException("Не удалось подготовить PNG.");
        }
        return png;
    }

    // таймер забирает только последнее значение, кадры не ставятся в очередь интерфейса
    private void ReadCameraTick() {
        if (!active || cameraSession is not { } session) {
            return;
        }
        if (session.Completion.IsCompleted) {
            EndCamera(session.Notice);
            return;
        }
        SyncCameraWork();
        SetCameraNotice(session.Notice);
        if (session.TakeLatest() is not { } frame) {
            return;
        }
        bool transferred = false;
        try {
            UpdateCameraBitmap(frame.Pixels);
            SyncCameraWork();
            if (!ShowsResult || InferenceMode is null) {
                SetStatus("");
                UpdateHighlightStatus(null);
                return;
            }
            if (cameraWork is not { } worker || !cameraRecognition.IsCompleted) {
                return;
            }
            if (worker.WorkerCapacity(frame.Pixels.Size, live: true) == 0) {
                SetStatus(FaceVideoWork.BudgetError);
                return;
            }
            if (worker.TryReserve(frame.Pixels.Size, live: true, out _) is not { } lease) {
                return;
            }
            if (previewHasNoResult) {
                SetStatus("Распознаем кадр камеры…");
            }
            cameraRecognition = RecognizeCameraAsync(session, frame, worker, lease);
            transferred = true;
        }
        catch (Exception error) {
            EndCamera($"Не удалось показать кадр камеры. {error.Message}");
        }
        finally {
            if (!transferred) {
                frame.Pixels.Dispose();
            }
        }
    }

    // подложка входа копируется из того же BGRA, который при свободном слоте берет распознавание
    private void UpdateCameraBitmap(VideoEditorFrame pixels) {
        WriteableBitmap? previous = cameraBitmap;
        WriteableBitmap next = previous?.PixelSize == pixels.Size ? previous : new(pixels.Size, new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Opaque);
        try {
            using ILockedFramebuffer target = next.Lock();
            pixels.CopyTo(target);
        }
        catch {
            if (!ReferenceEquals(next, previous)) {
                next.Dispose();
            }
            throw;
        }
        cameraBitmap = next;
        cameraRevision++;
        UpdateInput();
        if (!ReferenceEquals(next, previous)) {
            previous?.Dispose();
        }
    }

    // параметры окна ограничивают единственного работника камеры и ее собственные буферы
    private void SyncCameraWork() {
        if (cameraSession is not { } session || model is not { } media) {
            return;
        }
        long budget = media.PreviewSettings.FaceBudgetBytes;
        session.SetBudget(budget);
        long reserve = cameraBitmap is { } image
            ? FaceCameraSession.PreviewBufferCount * VideoEditorFrame.GetBufferBytes(image.PixelSize) : 0;
        if (reserve > budget) {
            WriteableBitmap? old = cameraBitmap;
            cameraBitmap = null;
            reserve = 0;
            UpdateInput();
            old?.Dispose();
        }
        FaceVideoWork? next = media.SetCameraFaceMode(ShowsResult && reserve > 0 ? InferenceMode : null, reserve);
        if (!ReferenceEquals(cameraWork, next)) {
            cameraWork = next;
            ClearResult();
            UpdateVisiblePane();
            UpdateInput();
        }
    }

    // результат показывается только целиком для своего сеанса, режима и исходных пикселей
    private async Task RecognizeCameraAsync(FaceCameraSession session, CameraPreviewFrame frame,
        FaceVideoWork worker, FaceVideoLease lease) {
        using (lease)
        using (frame.Pixels) {
            try {
                var (result, pixels) = await Task.Run(() => {
                    FaceVideoResult recognized = worker.Process(frame.Pixels, default, out var original);
                    return (recognized, original);
                });
                if (IsCurrentCamera(session, worker)) {
                    if (pixels is not null) {
                        preview.ShowImage(pixels, result);
                        previewHasNoResult = false;
                        worker.Budget.Presented(frame.ReceivedAt);
                        UpdateVisiblePane();
                        UpdateInput();
                    }
                    ShowResultStatus(result);
                    lease.Finish(result.Delay);
                }
            }
            catch (Exception error) {
                if (IsCurrentCamera(session, worker)) {
                    SetStatus($"Не удалось обработать кадр камеры. {error.Message}");
                }
            }
        }
    }

    // вход, смена режима и уход исключают завершения прежнего владельца
    private bool IsCurrentCamera(FaceCameraSession session, FaceVideoWork worker) =>
        active && ShowsResult && !session.Completion.IsCompleted && ReferenceEquals(session, cameraSession) &&
        ReferenceEquals(worker, cameraWork);

    // состояние камеры отдельно от подсказок обычного распознавания
    private void SetCameraNotice(string notice) {
        cameraNotice.Text = notice;
        cameraNotice.IsVisible = notice.Length > 0;
    }
}
