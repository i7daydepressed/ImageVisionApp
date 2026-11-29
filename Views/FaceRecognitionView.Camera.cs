using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

internal sealed partial class FaceRecognitionView {
    private readonly Button cameraAction = new() { Content = "Включить камеру" };
    private readonly TextBlock cameraNotice = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly DispatcherTimer cameraClock = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private FaceCameraSession? cameraSession;
    private FaceVideoWork? cameraWork;
    private WriteableBitmap? cameraBitmap;
    private int cameraRevision;
    private Task cameraRecognition = Task.CompletedTask;
    private Task cameraRetirement = Task.CompletedTask;

    internal Func<long, FaceCameraSession> CameraSessionFactory { get; set; } = FaceCameraSession.Start;
    public event Action? CameraChanged;
    public bool CameraActive => cameraSession is not null;
    private bool HasCameraWork => CameraActive || !cameraRecognition.IsCompleted || !cameraRetirement.IsCompleted;

    // камера открывается только после команды, файловый плеер остается на подтвержденной паузе
    private void ToggleCamera() {
        if (cameraSession is not null) {
            EndCamera();
            return;
        }
        if (!active || closing || model is not { } media || !cameraRetirement.IsCompleted) {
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
            cameraAction.IsEnabled = !closing;
            SetCameraNotice(notice ?? "");
        }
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
